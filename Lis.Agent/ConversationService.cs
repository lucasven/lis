using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

using Lis.Agent.Commands;
using Lis.Core.Channel;
using Lis.Core.Configuration;
using Lis.Core.Util;
using Lis.Persistence;
using Lis.Persistence.Entities;
using Lis.Tools.Pinchtab;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

using FunctionCallContent = Microsoft.SemanticKernel.FunctionCallContent;
using FunctionResultContent = Microsoft.SemanticKernel.FunctionResultContent;

namespace Lis.Agent;

public sealed partial class ConversationService(
	IServiceScopeFactory         scopeFactory,
	IServiceProvider             serviceProvider,
	IChannelClientProvider       channelProvider,
	Kernel                       kernel,
	ToolRunner                   toolRunner,
	ContextWindowBuilder         contextWindowBuilder,
	PromptComposer               promptComposer,
	CompactionService            compactionService,
	DigestService                digestService,
	CommandRouter                commandRouter,
	AgentService                 agentService,
	IMediaProcessor              mediaProcessor,
	IApprovalService             approvalService,
	ToolPolicyService            toolPolicyService,
	ErrorSuppressionService      errorSuppression,
	PinchtabInstanceManager      pinchtabInstances,
	OpikTracer?                  opikTracer,
	IOptions<LisOptions>         lisOptions,
	ILogger<ConversationService> logger) : IConversationService {

	[Trace("ConversationService > HandleIncomingAsync")]
	public async Task HandleIncomingAsync(IncomingMessage message, CancellationToken ct) {
		// Skip echoes of our own messages (tool notifications, AI responses).
		// All AI messages are already persisted by PersistSkMessageAsync with sk_content.
		if (message.IsFromMe) return;

		(_, bool shouldRespond) = await this.IngestMessageAsync(message, queued: false, ct);
		if (shouldRespond)
			await this.RespondAsync(message, ct);
	}

	public Task HandleTypingAsync(string chatId, CancellationToken ct) => Task.CompletedTask;

	[Trace("ConversationService > HandleSentEchoAsync")]
	public async Task HandleSentEchoAsync(IncomingMessage echo, CancellationToken ct) {
		using IServiceScope scope = scopeFactory.CreateScope();
		LisDbContext        db    = scope.ServiceProvider.GetRequiredService<LisDbContext>();

		MessageEntity? msg = await db.Messages
			.FirstOrDefaultAsync(m => m.ExternalId == echo.ExternalId, ct);
		if (msg is null) return;

		msg.SenderId   = echo.SenderId;
		msg.SenderName = echo.SenderName;
		msg.Timestamp  = echo.Timestamp;
		await db.SaveChangesAsync(ct);
	}

	[Trace("ConversationService > HandleReactionAsync")]
	public async Task HandleReactionAsync(string messageId, string chatId, string emoji, string senderId, CancellationToken ct) {
		// Only owner reactions resolve approvals
		if (!lisOptions.Value.IsOwner(senderId)) return;

		ApprovalDecision? decision = emoji switch {
			"👍" => ApprovalDecision.Once,
			"✅" => ApprovalDecision.Always,
			"❌" => ApprovalDecision.Deny,
			_    => null
		};

		if (decision is null) return;

		await approvalService.ResolveByMessageAsync(messageId, decision.Value, senderId);
	}

	[Trace("ConversationService > IngestMessageAsync")]
	public async Task<(ChatEntity Chat, bool ShouldRespond)> IngestMessageAsync(
		IncomingMessage message, bool queued, CancellationToken ct) {
		Activity.Current?.SetTag("message.id", message.ExternalId);
		Activity.Current?.SetTag("chat.id",    message.ChatId);

		using IServiceScope scope = scopeFactory.CreateScope();
		LisDbContext        db    = scope.ServiceProvider.GetRequiredService<LisDbContext>();

		ChatEntity chat = await UpsertChatAsync(db, message, lisOptions.Value, ct);
		SessionEntity session = await this.EnsureSessionAsync(db, chat, ct);
		await PersistMessageAsync(db, session, message, queued, ct);

		if (message.AllMedia.Count > 0)
			await this.ProcessMediaAsync(db, message, ct);

		IChannelClient channel = channelProvider.Get(message.Channel);
		try {
			await channel.MarkReadAsync(message.ExternalId, message.ChatId, ct);
		} catch (Exception ex) {
			logger.LogWarning(ex, "Failed to mark message as read");
		}

		// Full auth: mention detection + gate check (single entry point)
		bool shouldRespond = await agentService.ShouldRespondAsync(db, chat, message, lisOptions.Value, ct);
		return (chat, shouldRespond);
	}

	[Trace("ConversationService > RespondAsync")]
	public async Task RespondAsync(IncomingMessage message, CancellationToken ct) {
		Activity.Current?.SetTag("message.id", message.ExternalId);
		Activity.Current?.SetTag("chat.id",    message.ChatId);

		using IServiceScope scope = scopeFactory.CreateScope();
		LisDbContext        db    = scope.ServiceProvider.GetRequiredService<LisDbContext>();

		ChatEntity? chat = await db.Chats
			.Include(c => c.CurrentSession)
			.Include(c => c.AllowedSenders)
			.Include(c => c.Agent)
			.FirstOrDefaultAsync(c => c.ExternalId == message.ChatId, ct);

		if (chat is null) {
			logger.LogWarning("Chat not found for {ChatId} during respond phase", message.ChatId);
			return;
		}

		AgentEntity    agent              = await agentService.ResolveForChatAsync(db, chat, ct);
		ModelSettings  agentModelSettings = AgentService.ToModelSettings(agent);
		SessionEntity  session            = chat.CurrentSession!;
		IChannelClient channel            = channelProvider.Get(message.Channel);

		// Resolve provider-specific services by agent.Provider key
		IChatClient          chatClient;
		IUsageExtractor      usageExtractor;
		ITokenCounter?       tokenCounter;
		IReasoningExtractor? reasoningExtractor;
		try {
			chatClient         = serviceProvider.GetRequiredKeyedService<IChatClient>(agent.Provider);
			usageExtractor     = serviceProvider.GetRequiredKeyedService<IUsageExtractor>(agent.Provider);
			tokenCounter       = serviceProvider.GetKeyedService<ITokenCounter>(agent.Provider);
			reasoningExtractor = serviceProvider.GetKeyedService<IReasoningExtractor>(agent.Provider);
		} catch (InvalidOperationException ex) {
			string errorKey = $"provider_not_configured:{agent.Provider}";
			if (errorSuppression.ShouldNotify(agent.Id, errorKey)) {
				errorSuppression.Suppress(agent.Id, errorKey);
				await channel.SendMessageAsync(message.ChatId,
					$"⚠️ Provider '{agent.Provider}' is not configured. Use /model to switch to an available provider.",
					message.ExternalId, ct);
			}
			Activity.Current?.SetStatus(ActivityStatusCode.Error, ex.Message);
			return;
		}

		if (chatClient is ISessionAware sessionAware)
			sessionAware.SessionId = session.Id.ToString();

		Activity.Current?.SetTag("gen_ai.system",  agent.Provider);
		Activity.Current?.SetTag("session.id",     session.Id.ToString());
		Activity.Current?.SetTag("agent.db_model", agent.Model);
		Activity.Current?.SetTag("agent.model_settings_model", agentModelSettings.Model);
		Activity.Current?.SetTag("agent.name",     agent.DisplayName ?? agent.Name);

		opikTracer?.StartTrace(message.ChatId, agent.DisplayName ?? agent.Name,
			agent.Provider, agentModelSettings.Model, session.Id, message);

		// Handle commands before AI processing
		if (commandRouter.Match(message.Body) is { } match) {
			if (match.Command.OwnerOnly && !lisOptions.Value.IsOwner(message.SenderId)) {
				string denied = "⛔ This command requires owner authorization.";
				await channel.SendMessageAsync(message.ChatId, denied, message.ExternalId, ct);

				db.Messages.Add(new MessageEntity {
					ChatId    = chat.Id,
					SessionId = session.Id,
					SenderId  = "me",
					IsFromMe  = true,
					Role      = "assistant",
					Body      = denied,
					Timestamp = DateTimeOffset.UtcNow,
					CreatedAt = DateTimeOffset.UtcNow
				});
				await db.SaveChangesAsync(ct);
				if (opikTracer is not null) await opikTracer.EndTraceAsync(null, null);
				return;
			}

			CommandContext ctx = new(message, chat, session, db, agent, match.Args);
			string response = await match.Command.ExecuteAsync(ctx, ct);
			await channel.SendMessageAsync(message.ChatId, response, message.ExternalId, ct);

			// Persist so AI sees the response in history
			db.Messages.Add(new MessageEntity {
				ChatId    = chat.Id,
				SessionId = session.Id,
				SenderId  = "me",
				IsFromMe  = true,
				Role      = "assistant",
				Body      = response,
				Timestamp = DateTimeOffset.UtcNow,
				CreatedAt = DateTimeOffset.UtcNow
			});
			await db.SaveChangesAsync(ct);
			if (opikTracer is not null) await opikTracer.EndTraceAsync(null, null);
			return;
		}

		await channel.SetTypingAsync(message.ChatId, ct);

		// Load messages from current session (exclude queued — they're not yet visible to AI)
		List<MessageEntity> recentMessages = await db.Messages
			.Where(m => m.SessionId == session.Id && !m.Queued)
			.OrderBy(m => m.Timestamp)
			.ToListAsync(ct);
		await MessageMediaContent.LoadForSessionAsync(db, session.Id, ct);

		string systemPrompt = await promptComposer.BuildAsync(db, agent.Id, ct, chat, agent);

		// Load parent session for continuity
		SessionEntity? parentSession = session.ParentSessionId is not null
			? await db.Sessions.FindAsync([session.ParentSessionId], ct)
			: null;

		ChatHistory chatHistory = contextWindowBuilder.Build(
			systemPrompt, recentMessages, session, parentSession, lisOptions.Value, chat);

		// Pre-send validation: count tokens when context is likely large
		if (tokenCounter is not null && session.ContextTokens > agentModelSettings.ContextBudget * 0.7) {
			try {
				string countJson = ChatHistorySerializer.ToAnthropicJson(chatHistory, agentModelSettings.Model);
				int? tokenCount = await tokenCounter.CountAsync(countJson, ct);
				if (tokenCount > agentModelSettings.ContextBudget)
					logger.LogWarning("Pre-send token count ({Tokens}) exceeds budget ({Budget})",
						tokenCount, agentModelSettings.ContextBudget);
			} catch (Exception ex) {
				logger.LogWarning(ex, "Pre-send token counting failed");
			}
		}

		ToolContext.ChatId               = message.ChatId;
		ToolContext.Channel              = channel;
		ToolContext.ChannelName          = message.Channel;
		ToolContext.MessageExternalId    = message.ExternalId;
		ToolContext.NotificationsEnabled = agent.ToolNotifications;
		ToolContext.AgentId              = agent.Id;
		ToolContext.SenderJid            = message.SenderId;
		ToolContext.IsOwner              = lisOptions.Value.IsOwner(message.SenderId);

		IChatCompletionService chatService = chatClient.AsChatCompletionService();

		// SK→M.E.AI does not forward ExtensionData["thinking"] to the wire — flow it via
		// AsyncLocal so the provider's HTTP handler can inject it into the request body.
		(JsonObject? thinkingFields, int maxTokens) = ResolveThinking(
			agent.Provider, agentModelSettings.Model, agentModelSettings.ThinkingEffort, agentModelSettings.MaxTokens, logger);
		ThinkingContext.Pending.Value = thinkingFields;

		Dictionary<string, object> extensionData = new() { ["max_tokens"] = maxTokens };

		// Clone kernel and strip plugins not in the agent's tool policy.
		// FunctionChoiceBehavior.Auto(functions:) breaks Anthropic SDK serialization,
		// so we filter at the kernel level instead — SK auto-discovers from plugins.
		Kernel agentKernel = kernel.Clone();
		HashSet<string> allowedPlugins = toolPolicyService.GetAllowedPluginNames(agent);
		foreach (KernelPlugin plugin in agentKernel.Plugins.ToList())
			if (!allowedPlugins.Contains(plugin.Name))
				agentKernel.Plugins.Remove(plugin);

		PromptExecutionSettings settings = new() {
			ModelId                = agentModelSettings.Model,
			FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(autoInvoke: false),
			ExtensionData          = extensionData
		};
		Activity.Current?.SetTag("agent.sk_settings_model_id", settings.ModelId);

		TokenUsage? lastUsage = null;
		TokenUsage? prevUsage = null;
		List<long>  pendingToolMsgIds = new();
		bool        sentAnyMessage    = false;
		string?     lastAssistantText = null;

		pinchtabInstances.BeginTurn(agent.Id);
		try {
			opikTracer?.StartLlmSpan(agentModelSettings.Model, agent.Provider, chatHistory);
			await foreach (ChatMessageContent msg in toolRunner.RunAsync(chatService, chatHistory, agentKernel, settings, usageExtractor, reasoningExtractor, ct)) {
				string? externalId = null;
				if (msg.Role == AuthorRole.Assistant && !string.IsNullOrWhiteSpace(msg.Content)) {
					(string? content, bool shouldQuote) = ResponseDirectives.Parse(msg.Content);
					if (content is not null) {
						content = await this.DenormalizeMentionsAsync(content, message.ChatId, message.SenderId, ct);
						externalId = await channel.SendMessageAsync(
							message.ChatId, content, shouldQuote ? message.ExternalId : null, ct);
						sentAnyMessage    = true;
						lastAssistantText = content;
					}
				}

				// Usage is attached per-message by ToolRunner (only on assistant messages)
				TokenUsage? msgUsage = ToolRunner.GetUsage(msg);

				// Opik: track LLM and tool spans
				if (msg.Role == AuthorRole.Assistant) {
					if (msgUsage is not null) opikTracer?.EndLlmSpan(msg, msgUsage);
					else opikTracer?.StartLlmSpan(agentModelSettings.Model, agent.Provider, chatHistory);
				}

				if (msg.Role == AuthorRole.Tool) {
					foreach (KernelContent item in msg.Items) {
						if (item is FunctionResultContent fr) {
							FunctionCallContent? matchingCall = null;
							foreach (ChatMessageContent prev in chatHistory.AsEnumerable().Reverse()) {
								matchingCall = prev.Items.OfType<FunctionCallContent>()
									.FirstOrDefault(c => c.Id == fr.CallId);
								if (matchingCall is not null) break;
							}
							if (matchingCall is not null) opikTracer?.RecordToolSpan(matchingCall, fr);
						}
					}
				}

				// Back-fill tool result token counts from the API input delta
				if (msgUsage is not null && prevUsage is not null && pendingToolMsgIds.Count > 0) {
					int contentOutput = prevUsage.OutputTokens - prevUsage.ThinkingTokens;
					int delta = msgUsage.TotalInputTokens - prevUsage.TotalInputTokens - contentOutput;
					if (delta > 0)
						await BackfillToolTokensAsync(db, pendingToolMsgIds, delta, ct);
					pendingToolMsgIds.Clear();
				}

				if (msgUsage is not null) { prevUsage = msgUsage; lastUsage = msgUsage; }

				long entityId = await PersistSkMessageAsync(db, chat, session, msg, msgUsage, externalId, ct);

				if (msg.Role == AuthorRole.Tool)
					pendingToolMsgIds.Add(entityId);
			}
		} catch (Exception ex) when (ex is not OperationCanceledException) {
			string? errorMsg = ClassifyAiError(ex, agent, agentModelSettings);
			if (errorMsg is not null) {
				logger.LogError(ex, "AI provider error in {ChatId}. Model: {Model}, provider: {Provider}, history size: {HistoryCount}. {UserMessage}",
					message.ChatId, agentModelSettings.Model, agent.Provider, chatHistory.Count, errorMsg);
				await channel.StopTypingAsync(message.ChatId, ct);
				string errorKey = errorMsg.GetHashCode().ToString();
				if (errorSuppression.ShouldNotify(agent.Id, errorKey)) {
					errorSuppression.Suppress(agent.Id, errorKey);
					await channel.SendMessageAsync(message.ChatId, errorMsg, message.ExternalId, ct);
				}
				Activity.Current?.SetStatus(ActivityStatusCode.Error, ex.Message);
				if (opikTracer is not null) await opikTracer.EndTraceAsync(null, lastUsage, ex);
				return;
			}
			if (opikTracer is not null) await opikTracer.EndTraceAsync(null, lastUsage, ex);
			throw;
		} catch (OperationCanceledException) {
			if (opikTracer is not null) await opikTracer.EndTraceAsync(null, lastUsage);
			throw;
		} finally {
			// Don't let thinking config leak into follow-up calls in this async flow
			// (compaction, digests) — they set their own max_tokens and would violate
			// the max_tokens > budget_tokens constraint.
			ThinkingContext.Pending.Value = null;

			// Close the agent's pinchtab browser instance at the end of the conversation turn
			// (reference-counted: only closes when no other turn for this agent is running)
			try { await pinchtabInstances.EndTurnAsync(agent.Id); }
			catch (Exception ex) { logger.LogWarning(ex, "Failed to close pinchtab instance for agent {AgentId}", agent.Id); }
		}

		// Clear typing indicator if no message was sent (NO_RESPONSE)
		if (!sentAnyMessage)
			await channel.StopTypingAsync(message.ChatId, ct);

		if (opikTracer is not null) await opikTracer.EndTraceAsync(lastAssistantText, lastUsage);

		// Update session token stats from last response
		if (lastUsage is not null) {
			// Reload session — compaction may have completed during the AI loop
			await db.Entry(session).ReloadAsync(ct);

			// If session was finalized by compaction, skip updates (new session is current)
			ChatEntity? reloadedChat = await db.Chats.FindAsync([chat.Id], ct);
			if (reloadedChat is not null && reloadedChat.CurrentSessionId != session.Id) return;

			session.TotalInputTokens         += lastUsage.InputTokens;
			session.TotalOutputTokens        += lastUsage.OutputTokens;
			session.TotalCacheReadTokens     += lastUsage.CacheReadTokens;
			session.TotalCacheCreationTokens += lastUsage.CacheCreationTokens;
			session.TotalThinkingTokens      += lastUsage.ThinkingTokens;
			session.ContextTokens             = lastUsage.TotalInputTokens;
			session.UpdatedAt                 = DateTimeOffset.UtcNow;
			await db.SaveChangesAsync(ct);

			await this.CheckCompactionTriggersAsync(db, session, agent, lastUsage, message.ChatId, message.Channel, ct);
		}
	}

	private async Task CheckCompactionTriggersAsync(
		LisDbContext db, SessionEntity session, AgentEntity agent, TokenUsage usage, string chatId, string channel, CancellationToken ct) {
		int totalInput = usage.TotalInputTokens;
		int thresholdPct = agent.CompactionThreshold > 0 ? agent.CompactionThreshold : 80;
		int compactionThreshold = (int)(agent.ContextBudget * (thresholdPct / 100.0));

		// Full compaction takes priority — calculate split point from recent messages
		if (totalInput > compactionThreshold && !session.IsCompacting) {
			// Safeguard: also set tool prune boundary so keep_all yields to auto
			if (session.ToolsPrunedThroughId is null) {
				long? lastMsgId = await db.Messages
					.Where(m => m.ChatId == session.ChatId && !m.Queued)
					.OrderByDescending(m => m.Id)
					.Select(m => (long?)m.Id)
					.FirstOrDefaultAsync(ct);
				session.ToolsPrunedThroughId = lastMsgId;
				await db.SaveChangesAsync(ct);
			}

			// Find split: walk backwards from newest, keep KeepRecentTokens
			List<MessageEntity> allMsgs = await db.Messages
				.Where(m => m.SessionId == session.Id && !m.Queued)
				.OrderByDescending(m => m.Id)
				.ToListAsync(ct);

			long splitId = CompactionService.CalculateSplitPoint(allMsgs, agent.KeepRecentTokens);

			if (splitId > 0)
				_ = Task.Run(() => compactionService.CompactAsync(chatId, splitId, channel, CancellationToken.None), CancellationToken.None);
			return;
		}

		// Tool pruning — count only tool result message tokens
		if (session.ToolsPrunedThroughId is null) {
			int toolTokens = await db.Messages
				.Where(m => m.SessionId == session.Id && !m.Queued && m.Role == "tool")
				.SumAsync(m => m.OutputTokens ?? 0, ct);

			if (toolTokens > agent.ToolPruneThreshold) {
				int toolCount = await db.Messages
					.Where(m => m.SessionId == session.Id && !m.Queued && m.Role == "tool")
					.CountAsync(ct);

				long? lastMsgId = await db.Messages
					.Where(m => m.ChatId == session.ChatId && !m.Queued)
					.OrderByDescending(m => m.Id)
					.Select(m => (long?)m.Id)
					.FirstOrDefaultAsync(ct);
				session.ToolsPrunedThroughId = lastMsgId;
				await db.SaveChangesAsync(ct);

				// Generate digests before context is lost
				if (lastMsgId is not null)
					_ = Task.Run(() => digestService.GenerateDigestsAsync(session.Id, lastMsgId.Value, CancellationToken.None), CancellationToken.None);

				if (lisOptions.Value.CompactionNotify) {
					int prunedEstimate = toolCount * 10; // ~10 tokens per pruned result
					int pct = totalInput > 0 ? (int)((long)(totalInput - toolTokens + prunedEstimate) * 100 / agent.ContextBudget) : 0;
					int savings = toolTokens > 0 ? (int)((long)(toolTokens - prunedEstimate) * 100 / toolTokens) : 0;
					await ToolContext.NotifyAsync(
						$"🔧 Tool outputs pruned ({Fmt(toolTokens)} → {Fmt(prunedEstimate)}, -{savings}%)"
						+ $"\n  📊 Context: {Fmt(totalInput - toolTokens + prunedEstimate)}/{Fmt(agent.ContextBudget)} ({pct}%)", ct);
				}
			}
		}
	}

	[Trace("ConversationService > EnsureSessionAsync")]
	private async Task<SessionEntity> EnsureSessionAsync(
		LisDbContext db, ChatEntity chat, CancellationToken ct) {
		if (chat.CurrentSession is not null) return chat.CurrentSession;

		SessionEntity session = new() {
			ChatId    = chat.Id,
			CreatedAt = DateTimeOffset.UtcNow,
			UpdatedAt = DateTimeOffset.UtcNow
		};
		db.Sessions.Add(session);
		await db.SaveChangesAsync(ct);

		chat.CurrentSessionId = session.Id;
		chat.CurrentSession   = session;
		await db.SaveChangesAsync(ct);

		return session;
	}

	private static async Task<ChatEntity> UpsertChatAsync(
		LisDbContext db, IncomingMessage message, LisOptions opts, CancellationToken ct) {
		ChatEntity? chat = await db.Chats
								   .Include(c => c.CurrentSession)
								   .Include(c => c.AllowedSenders)
								   .Include(c => c.Agent)
								   .FirstOrDefaultAsync(c => c.ExternalId == message.ChatId, ct);

		if (chat is null) {
			string? chatName = message.IsGroup ? message.ChatName : null;

			chat = new ChatEntity {
				ExternalId     = message.ChatId,
				Name           = chatName ?? message.SenderName,
				IsGroup        = message.IsGroup,
				RequireMention = message.IsGroup,
				GroupTopic     = message.IsGroup ? message.ChatTopic : null,
				Channel        = message.Channel,
				Enabled        = message.IsGroup || opts.IsOwner(message.SenderId),
				CreatedAt      = DateTimeOffset.UtcNow,
				UpdatedAt      = DateTimeOffset.UtcNow
			};

			// Assign agent from channel hint (e.g., multi-bot Mattermost)
			if (message.AgentName is { Length: > 0 } agentName) {
				AgentEntity? hintAgent = await db.Agents.FirstOrDefaultAsync(a => a.Name == agentName, ct);
				if (hintAgent is not null)
					chat.AgentId = hintAgent.Id;
			}

			db.Chats.Add(chat);
			await db.SaveChangesAsync(ct);
		} else {
			chat.UpdatedAt = DateTimeOffset.UtcNow;
			chat.Channel ??= message.Channel;

			if (message.IsGroup && message.ChatName is not null)
				chat.Name = message.ChatName;
			else if (message.SenderName is not null)
				chat.Name = message.SenderName;

			if (message.IsGroup && message.ChatTopic is not null)
				chat.GroupTopic = message.ChatTopic;

			await db.SaveChangesAsync(ct);
		}

		return chat;
	}

	private static async Task PersistMessageAsync(
		LisDbContext db, SessionEntity session, IncomingMessage message, bool queued, CancellationToken ct) {
		MessageEntity entity = new() {
			ExternalId   = message.ExternalId,
			ChatId       = session.ChatId,
			SessionId    = session.Id,
			SenderId     = message.SenderId,
			SenderName   = message.SenderName,
			IsFromMe     = message.IsFromMe,
			Body         = message.Body,
			MediaType    = message.MediaType,
			MediaCaption = message.MediaCaption,
			ReplyToId      = message.RepliedId,
			ReplyContent   = message.RepliedContent,
			Queued         = queued,
			Timestamp    = message.Timestamp,
			CreatedAt    = DateTimeOffset.UtcNow
		};

		db.Messages.Add(entity);
		await db.SaveChangesAsync(ct);
		message.DbId = entity.Id;
	}

	private static async Task<long> PersistSkMessageAsync(
		LisDbContext db, ChatEntity chat, SessionEntity session,
		ChatMessageContent msg, TokenUsage? usage, string? externalId, CancellationToken ct) {
		string? skContent;
		try {
			skContent = JsonSerializer.Serialize(msg);
		} catch (NotSupportedException) {
			skContent = JsonSerializer.Serialize(new { role = msg.Role.Label, content = msg.Content });
		}

		MessageEntity entity = new() {
			ExternalId          = externalId,
			ChatId              = chat.Id,
			SessionId           = session.Id,
			SenderId            = "me",
			IsFromMe            = msg.Role != AuthorRole.User,
			Role                = msg.Role.Label,
			Body                = msg.Content,
			SkContent           = skContent,
			InputTokens         = usage?.InputTokens,
			OutputTokens        = usage?.OutputTokens,
			CacheReadTokens     = usage?.CacheReadTokens,
			CacheCreationTokens = usage?.CacheCreationTokens,
			ThinkingTokens      = usage?.ThinkingTokens,
			Timestamp           = DateTimeOffset.UtcNow,
			CreatedAt           = DateTimeOffset.UtcNow
		};
		db.Messages.Add(entity);
		await db.SaveChangesAsync(ct);
		return entity.Id;
	}

	/// <summary>
	/// Distributes the API input token delta proportionally among tool result messages
	/// using a local BPE tokenizer for relative weights.
	/// </summary>
	private static async Task BackfillToolTokensAsync(
		LisDbContext db, List<long> toolMsgIds, int totalDelta, CancellationToken ct) {
		List<MessageEntity> toolMsgs = await db.Messages
			.Where(m => toolMsgIds.Contains(m.Id))
			.ToListAsync(ct);

		int[] rawCounts = toolMsgs
			.Select(m => TokenEstimator.Count(m.SkContent ?? m.Body))
			.ToArray();
		int rawTotal = rawCounts.Sum();

		for (int i = 0; i < toolMsgs.Count; i++) {
			toolMsgs[i].OutputTokens = rawTotal > 0
				? (int)((long)totalDelta * rawCounts[i] / rawTotal)
				: toolMsgs.Count > 0 ? totalDelta / toolMsgs.Count : totalDelta;
		}

		await db.SaveChangesAsync(ct);
	}

	private async Task ProcessMediaAsync(LisDbContext db, IncomingMessage message, CancellationToken ct) {
		try {
			IReadOnlyList<ProcessedMedia> files = await mediaProcessor.ProcessAsync(message, ct);
			if (files.Count == 0) return;

			MessageEntity? entity = await db.Messages.FindAsync([message.DbId], ct);
			if (entity is null) return;

			db.MessageMedia.AddRange(ApplyMedia(entity, files, DateTimeOffset.UtcNow));
			await db.SaveChangesAsync(ct);
		} catch (Exception ex) {
			logger.LogWarning(ex, "Failed to process media for {Id}", message.ExternalId);
			DiscardPendingMedia(db, message.DbId);
		}
	}

	/// <summary>
	/// Applies the downloaded files to the message and returns one <c>message_media</c> row per
	/// file. The file at position 0 is also kept in the <c>media_*</c> columns of the message,
	/// which is what the context builder still reads. Audio files add their transcript, or an
	/// audio marker, to the body in file order.
	/// </summary>
	internal static List<MessageMediaEntity> ApplyMedia(
		MessageEntity entity, IReadOnlyList<ProcessedMedia> files, DateTimeOffset now) {

		List<MessageMediaEntity> rows = new(files.Count);

		foreach (ProcessedMedia file in files) {
			rows.Add(new MessageMediaEntity {
				MessageId = entity.Id,
				Position  = file.Position,
				MediaType = file.Type,
				MimeType  = FitMimeType(file.MimeType, 128),
				FileName  = file.FileName is { Length: > 256 } longName ? longName[..256] : file.FileName,
				Data      = file.Data,
				CreatedAt = now
			});

			if (file.Position == 0) {
				entity.MediaData     = file.Data;
				entity.MediaMimeType = FitMimeType(file.MimeType, 64);
			}

			if (file.Transcription is { Length: > 0 } transcript)
				entity.Body = WithAudioText(entity.Body, $"<Audio transcript: {transcript}>");
			else if (file.Type is "audio" or "ptt")
				entity.Body = WithAudioText(entity.Body, "<Audio message>");
		}

		return rows;
	}

	/// <summary>
	/// The MIME columns are bounded (<c>media_mime_type</c> is varchar(64), <c>mime_type</c> is
	/// varchar(128)) and some real types are longer than 64 (the Office formats are). A type
	/// that does not fit is stored as <c>application/octet-stream</c> instead of failing the save.
	/// </summary>
	internal static string FitMimeType(string mimeType, int maxLength) =>
		mimeType.Length <= maxLength ? mimeType : "application/octet-stream";

	/// <summary>
	/// Drops what a failed media save left pending. The same context is used for the rest of
	/// the turn, and rows left in the Added state would make every later save fail too.
	/// </summary>
	internal static void DiscardPendingMedia(LisDbContext db, long messageId) {
		foreach (EntityEntry<MessageMediaEntity> row in db.ChangeTracker.Entries<MessageMediaEntity>().ToList())
			if (row.State == EntityState.Added && row.Entity.MessageId == messageId)
				row.State = EntityState.Detached;

		foreach (EntityEntry<MessageEntity> message in db.ChangeTracker.Entries<MessageEntity>().ToList()) {
			if (message.State != EntityState.Modified || message.Entity.Id != messageId) continue;

			message.CurrentValues.SetValues(message.OriginalValues);
			message.State = EntityState.Unchanged;
		}
	}

	/// <summary>
	/// Adds the audio marker to the text the user typed with the audio, instead of replacing it.
	/// A Mattermost post can carry both a message and an audio file.
	/// </summary>
	internal static string WithAudioText(string? body, string audioText) =>
		string.IsNullOrWhiteSpace(body) ? audioText : $"{body}\n{audioText}";

	internal static string? ClassifyAiError(Exception ex, AgentEntity agent, ModelSettings modelSettings) {
		string msg = ex.Message;

		// Model not found (Anthropic: "model: X was not found", Codex: similar pattern)
		if (msg.Contains("not_found", StringComparison.OrdinalIgnoreCase) && msg.Contains("model", StringComparison.OrdinalIgnoreCase)) {
			// Try to extract the API's suggestion (e.g. "Did you mean claude-opus-4-6?")
			int didIdx = msg.IndexOf("Did you mean", StringComparison.OrdinalIgnoreCase);
			string suggestion = didIdx >= 0
				? msg[didIdx..msg.IndexOf('?', didIdx + 1)] + "?"
				: "Check the model name and try again with /model.";
			return $"⚠️ Model '{modelSettings.Model}' was not found. {suggestion}";
		}

		// Auth failure (Codex provider)
		if (ex.GetType().Name == "CodexAuthException"
		    || (ex.InnerException?.GetType().Name == "CodexAuthException")) {
			return $"🔐 Authentication failed for provider '{agent.Provider}'. Use /auth codex to re-authenticate.";
		}

		// Generic provider errors that aren't transient
		if (ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden }) {
			return $"🔐 Authentication error for provider '{agent.Provider}'. Check your API credentials.";
		}

		// Codex stream/response errors (e.g. expired session, API-level failures)
		if (ex is InvalidOperationException && msg.StartsWith("Codex ", StringComparison.Ordinal)) {
			// Strip raw JSON payload from user-facing message (kept in logs via exception)
			int rawIdx = msg.IndexOf(" | raw:", StringComparison.Ordinal);
			string userMsg = rawIdx > 0 ? msg[..rawIdx] : msg;
			return $"⚠️ Something went wrong with provider '{agent.Provider}': {userMsg}. Try again or use /auth codex if the issue persists.";
		}

		// OpenRouter API errors (invalid model id, no credits, upstream provider failure).
		// The provider already put the status code and OpenRouter's own message in the text.
		if (ex is HttpRequestException && msg.StartsWith("OpenRouter request failed", StringComparison.Ordinal))
			return $"⚠️ Something went wrong with provider '{agent.Provider}': {msg}. Check the model with /model or try again.";

		// WebSocket transport errors (connection dropped, idle timeout, server closed unexpectedly)
		if (ex is WebSocketException)
			return $"⚠️ Connection to provider '{agent.Provider}' was lost. Try again.";

		return null;
	}

	// ── Extended thinking ───────────────────────────────────────────

	/// <summary>
	/// Resolves the thinking fields and the effective <c>max_tokens</c> for one LLM call.
	/// The fields are Anthropic Messages API fields and only reach the wire through the
	/// Anthropic HTTP handler. OpenRouter has no such handler, so the effort is not sent
	/// there; raising <c>max_tokens</c> for it would only ask for output budget the request
	/// does not need, which OpenRouter can refuse with 402 when the balance is short.
	/// </summary>
	internal static (JsonObject? Fields, int MaxTokens) ResolveThinking(
		string provider, string model, string? effort, int maxTokens, ILogger logger) {
		if (effort is not { Length: > 0 }) return (null, maxTokens);

		if (provider.Equals(OpenRouterProviderKey, StringComparison.OrdinalIgnoreCase)) {
			if (logger.IsEnabled(LogLevel.Debug))
				logger.LogDebug("Thinking effort '{Effort}' is not forwarded to OpenRouter; max_tokens stays at {MaxTokens}", effort, maxTokens);
			return (null, maxTokens);
		}

		(JsonObject? fields, int minMaxTokens) = BuildThinkingFields(model, effort, logger);
		// Anthropic requires max_tokens > thinking.budget_tokens; for adaptive
		// xhigh/max, the docs additionally require max_tokens ≥ 64000.
		return (fields, Math.Max(maxTokens, minMaxTokens));
	}

	/// <summary>Provider key of OpenRouter agents. Must match <c>OpenRouterSetup.ProviderKey</c>.</summary>
	internal const string OpenRouterProviderKey = "openrouter";

	/// <summary>
	/// Builds the top-level request fields ("thinking", "output_config") injected into
	/// the Anthropic request body via <see cref="ThinkingContext"/>, and reports the
	/// minimum <c>max_tokens</c> the API requires alongside them. Claude 4.6+ models use
	/// adaptive thinking (budget_tokens is deprecated on 4.6 and rejected on 4.7+);
	/// older models use a fixed budget. Returns <c>(null, 0)</c> when thinking should
	/// be disabled (e.g. xhigh on a model without adaptive support).
	/// </summary>
	internal static (JsonObject? Fields, int MinMaxTokens) BuildThinkingFields(string model, string effort, ILogger logger) {
		string e = effort.ToLowerInvariant();

		if (ModelSupportsAdaptive(model)) {
			string adaptiveEffort = e is "low" or "medium" or "high" or "xhigh" or "max" ? e : "high";
			JsonObject fields = new() {
				// "summarized" is required to see thinking text on Opus 4.7+ (default is omitted)
				["thinking"]      = new JsonObject { ["type"] = "adaptive", ["display"] = "summarized" },
				["output_config"] = new JsonObject { ["effort"] = adaptiveEffort }
			};
			int minMaxTokens = adaptiveEffort is "xhigh" or "max" ? 64000 : 0;
			return (fields, minMaxTokens);
		}

		// xhigh only exists as an adaptive effort level — disable rather than send an invalid budget
		if (e == "xhigh") {
			logger.LogWarning("xhigh effort requested on model '{Model}' which does not support adaptive thinking — disabling thinking", model);
			return (null, 0);
		}

		int budget = e switch {
			"low"    => 1024,
			"medium" => 4096,
			"high"   => 16000,
			"max"    => ModelMaxBudget(model),
			_        => int.TryParse(effort, out int t) ? t : 4096
		};
		JsonObject budgetFields = new() {
			["thinking"] = new JsonObject { ["type"] = "enabled", ["budget_tokens"] = budget }
		};
		// API constraint: max_tokens MUST be > budget_tokens. Leave headroom for the
		// non-thinking response: budget + 4096 keeps the visible answer ≥ 4096 tokens.
		return (budgetFields, budget + 4096);
	}

	private static bool ModelSupportsAdaptive(string model) {
		string m = model.ToLowerInvariant();
		return m.Contains("opus-4-6") || m.Contains("opus-4-7") || m.Contains("opus-4-8")
		    || m.Contains("sonnet-4-6") || m.Contains("fable") || m.Contains("mythos");
	}

	/// <summary>Fixed-budget ceiling for effort "max" — model-dependent, matches Claude Code's defaults.</summary>
	private static int ModelMaxBudget(string model) {
		string m = model.ToLowerInvariant();
		if (m.Contains("opus"))   return 64000;
		if (m.Contains("sonnet")) return 32000;
		if (m.Contains("haiku"))  return 8192;
		return 32000;
	}

	private static string Fmt(long tokens) =>
		tokens >= 1000 ? $"{tokens / 1000.0:0.#}k" : $"{tokens}";

	// ── Mention denormalization (outgoing) ──────────────────────────

	private async Task<string> DenormalizeMentionsAsync(string body, string chatId, string senderId, CancellationToken ct) {
		foreach (Match match in MentionNameRegex().Matches(body)) {
			string name = match.Groups[1].Value;
			if (DigitsOnlyRegex().IsMatch(name)) continue;

			string? phone = await this.ResolveNameToPhoneAsync(chatId, name, senderId, ct);
			if (phone is not null)
				body = body.Replace(match.Value, $"@{phone}");
		}

		return body;
	}

	// ── Mention resolution ──────────────────────────────────────────

	[Trace("ConversationService > ResolvePhoneToNameAsync")]
	public async Task<string?> ResolvePhoneToNameAsync(string chatId, string phone, CancellationToken ct) {
		using IServiceScope scope = scopeFactory.CreateScope();
		LisDbContext db = scope.ServiceProvider.GetRequiredService<LisDbContext>();

		return await db.Messages
			.Where(m => m.Session.Chat.ExternalId == chatId
			         && m.SenderId.StartsWith(phone)
			         && m.SenderName != null)
			.OrderByDescending(m => m.Id)
			.Select(m => m.SenderName)
			.FirstOrDefaultAsync(ct);
	}

	[Trace("ConversationService > ResolveNameToPhoneAsync")]
	public async Task<string?> ResolveNameToPhoneAsync(string chatId, string name, string? preferSenderId, CancellationToken ct) {
		using IServiceScope scope = scopeFactory.CreateScope();
		LisDbContext db = scope.ServiceProvider.GetRequiredService<LisDbContext>();

		// Prefer the specified sender if their name matches
		if (preferSenderId is { Length: > 0 }) {
			string? preferName = await db.Messages
				.Where(m => m.Session.Chat.ExternalId == chatId
				         && m.SenderId == preferSenderId
				         && m.SenderName != null)
				.OrderByDescending(m => m.Id)
				.Select(m => m.SenderName)
				.FirstOrDefaultAsync(ct);

			if (preferName is not null && preferName.Equals(name, StringComparison.OrdinalIgnoreCase))
				return ExtractPhone(preferSenderId);
		}

		// Fall back to most recent sender with this name in the chat
		string? senderId = await db.Messages
			.Where(m => m.Session.Chat.ExternalId == chatId
			         && m.SenderName != null
			         && EF.Functions.ILike(m.SenderName, name))
			.OrderByDescending(m => m.Id)
			.Select(m => m.SenderId)
			.FirstOrDefaultAsync(ct);

		return senderId is not null ? ExtractPhone(senderId) : null;
	}

	internal static string ExtractPhone(string jid) {
		int at = jid.IndexOf('@');
		string user = at > 0 ? jid[..at] : jid;
		int colon = user.IndexOf(':');
		return colon > 0 ? user[..colon] : user;
	}

	[GeneratedRegex(@"@(\w+)", RegexOptions.NonBacktracking)]
	private static partial Regex MentionNameRegex();

	[GeneratedRegex(@"^\d+$", RegexOptions.NonBacktracking)]
	private static partial Regex DigitsOnlyRegex();
}
