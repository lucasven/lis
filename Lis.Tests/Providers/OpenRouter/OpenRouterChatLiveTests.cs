using Lis.Agent;
using Lis.Core.Channel;
using Lis.Providers.OpenRouter;
using Lis.Tools;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace Lis.Tests.Providers.OpenRouter;

/// <summary>
/// Live tests against the real OpenRouter API using the production AddOpenRouter() wiring.
/// Opt-in only (costs a fraction of a cent per run):
/// <c>LIS_E2E_OPENROUTER=true OPENROUTER_API_KEY=... dotnet test --filter FullyQualifiedName~OpenRouterChatLiveTests</c>
/// The key is read from the process environment only, never from a .env file.
/// </summary>
public class OpenRouterChatLiveTests {
	private static readonly bool Enabled =
		Environment.GetEnvironmentVariable("LIS_E2E_OPENROUTER") == "true";

	[Theory]
	[InlineData("openai/gpt-5.4-nano")]
	[InlineData("google/gemini-3.5-flash-lite")]
	public async Task Live_streams_an_answer_with_usage(string model) {
		if (!Enabled) return;

		(IChatCompletionService chatService, ToolRunner toolRunner, Kernel kernel, IUsageExtractor usageExtractor) = BuildLiveStack();

		ChatHistory history = [];
		history.AddUserMessage("Reply with exactly this word and nothing else: PINEAPPLE");

		List<ChatMessageContent> messages = [];
		await foreach (ChatMessageContent msg in toolRunner.RunAsync(chatService, history, kernel, Settings(model), usageExtractor))
			messages.Add(msg);

		ChatMessageContent assistant = Assert.Single(messages);
		Assert.Contains("PINEAPPLE", assistant.Content, StringComparison.OrdinalIgnoreCase);

		TokenUsage? usage = ToolRunner.GetUsage(assistant);
		Assert.NotNull(usage);
		Assert.True(usage.TotalInputTokens > 0, "no input tokens reported");
		Assert.True(usage.OutputTokens > 0, "no output tokens reported");
	}

	[Theory]
	[InlineData("openai/gpt-5.4-nano")]
	[InlineData("google/gemini-3.5-flash-lite")]
	public async Task Live_tool_use_completes_the_loop(string model) {
		if (!Enabled) return;

		(IChatCompletionService chatService, ToolRunner toolRunner, Kernel kernel, IUsageExtractor usageExtractor) =
			BuildLiveStack(withDateTimePlugin: true);

		ChatHistory history = [];
		history.AddUserMessage("Use the available tool to get the current date and time, then tell me the year.");

		List<ChatMessageContent> messages = [];
		await foreach (ChatMessageContent msg in toolRunner.RunAsync(chatService, history, kernel, Settings(model), usageExtractor))
			messages.Add(msg);

		Assert.Contains(messages, m => m.Role == AuthorRole.Tool);
		ChatMessageContent final = messages.Last(m => m.Role == AuthorRole.Assistant);
		Assert.False(string.IsNullOrWhiteSpace(final.Content));
		Assert.Contains(DateTime.UtcNow.Year.ToString(System.Globalization.CultureInfo.InvariantCulture), final.Content, StringComparison.Ordinal);
	}

	private static PromptExecutionSettings Settings(string model) => new() {
		ModelId                = model,
		FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(autoInvoke: false),
		ExtensionData          = new Dictionary<string, object> { ["max_tokens"] = 1024 }
	};

	private static (IChatCompletionService, ToolRunner, Kernel, IUsageExtractor) BuildLiveStack(bool withDateTimePlugin = false) {
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")))
			throw new InvalidOperationException("LIS_E2E_OPENROUTER=true but OPENROUTER_API_KEY is not set");

		ServiceCollection services = new();
		services.AddOpenRouter();
		ServiceProvider sp = services.BuildServiceProvider();

		IChatCompletionService chatService = sp.GetRequiredKeyedService<IChatClient>(OpenRouterSetup.ProviderKey).AsChatCompletionService();
		IUsageExtractor usageExtractor     = sp.GetRequiredKeyedService<IUsageExtractor>(OpenRouterSetup.ProviderKey);

		Kernel kernel = Kernel.CreateBuilder().Build();
		if (withDateTimePlugin) kernel.Plugins.AddFromType<DateTimePlugin>(pluginName: "dt");

		ToolAuthRegistry authRegistry = new();
		authRegistry.Build(kernel);
		ToolRunner toolRunner = new(authRegistry, new LiveFakeApprovalService(), NullLogger<ToolRunner>.Instance);

		return (chatService, toolRunner, kernel, usageExtractor);
	}

	private sealed class LiveFakeApprovalService : IApprovalService {
		public Task<ApprovalResult> RequestApprovalAsync(ApprovalRequest request, CancellationToken ct) =>
			Task.FromResult(new ApprovalResult(ApprovalDecision.Once, "auto"));

		public Task<bool> ResolveAsync(string approvalId, ApprovalDecision decision, string senderJid) =>
			Task.FromResult(true);

		public Task<bool> ResolveByMessageAsync(string messageExternalId, ApprovalDecision decision, string senderJid) =>
			Task.FromResult(true);
	}
}
