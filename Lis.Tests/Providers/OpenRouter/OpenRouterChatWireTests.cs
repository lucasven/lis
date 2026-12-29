using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using Lis.Agent;
using Lis.Core.Channel;
using Lis.Providers.OpenRouter;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

using FunctionResultContent = Microsoft.SemanticKernel.FunctionResultContent;

namespace Lis.Tests.Providers.OpenRouter;

/// <summary>
/// Offline wire test: drives the production OpenRouter chat client through the SK adapter and
/// <see cref="ToolRunner"/> into a fake HTTP handler that captures request bodies and replays
/// canned OpenAI-style SSE streams. No network, no credentials.
/// </summary>
public class OpenRouterChatWireTests {
	private static readonly OpenRouterOptions Options = new() {
		ApiKey    = "sk-or-test",
		BaseUrl   = "https://openrouter.test/api/v1",
		ChatModel = "fallback/model"
	};

	[Fact]
	public async Task Streams_text_with_per_request_model_and_usage() {
		SseReplayHandler sse = new(TextSse);

		List<ChatMessageContent> messages = await RunAsync(sse, "google/gemini-3-flash-preview", "hi", withTool: false);

		Assert.Equal("https://openrouter.test/api/v1/chat/completions", sse.Urls[0]);
		Assert.Equal("Bearer sk-or-test", sse.Auths[0]);

		JsonNode body = JsonNode.Parse(sse.Bodies[0])!;
		Assert.Equal("google/gemini-3-flash-preview", body["model"]!.GetValue<string>());
		Assert.True(body["stream"]!.GetValue<bool>());
		Assert.Equal(1234, body["max_completion_tokens"]!.GetValue<int>());

		ChatMessageContent assistant = Assert.Single(messages);
		Assert.Equal("Hello there!", assistant.Content);

		TokenUsage? usage = ToolRunner.GetUsage(assistant);
		Assert.NotNull(usage);
		Assert.Equal(8, usage.InputTokens);
		Assert.Equal(7, usage.OutputTokens);
		Assert.Equal(3, usage.CacheReadTokens);
		Assert.Equal(5, usage.ThinkingTokens);
	}

	[Fact]
	public async Task Tool_call_round_trip_invokes_the_tool_and_sends_the_result_back() {
		SseReplayHandler sse = new(ToolCallSse, TextSse);

		List<ChatMessageContent> messages = await RunAsync(sse, "openai/gpt-5.4-nano", "what city?", withTool: true);

		// assistant (tool call) -> tool result -> assistant (final text)
		Assert.Equal(3, messages.Count);
		Assert.Equal(AuthorRole.Assistant, messages[0].Role);
		Assert.Equal(AuthorRole.Tool, messages[1].Role);
		Assert.Equal("Hello there!", messages[2].Content);

		FunctionResultContent result = Assert.Single(messages[1].Items.OfType<FunctionResultContent>());
		Assert.Equal("call_abc", result.CallId);
		Assert.Equal("sunny in Lisbon", result.Result?.ToString());

		Assert.Equal(2, sse.Bodies.Count);

		JsonArray firstTools = JsonNode.Parse(sse.Bodies[0])!["tools"]!.AsArray();
		Assert.Equal("probe_weather", Assert.Single(firstTools)!["function"]!["name"]!.GetValue<string>());

		JsonArray secondMessages = JsonNode.Parse(sse.Bodies[1])!["messages"]!.AsArray();
		JsonNode assistantMsg = secondMessages.Single(m => m!["role"]!.GetValue<string>() == "assistant")!;
		Assert.Equal("call_abc", assistantMsg["tool_calls"]![0]!["id"]!.GetValue<string>());
		Assert.Equal("probe_weather", assistantMsg["tool_calls"]![0]!["function"]!["name"]!.GetValue<string>());

		JsonNode toolMsg = secondMessages.Single(m => m!["role"]!.GetValue<string>() == "tool")!;
		Assert.Equal("call_abc", toolMsg["tool_call_id"]!.GetValue<string>());
		Assert.Contains("sunny in Lisbon", toolMsg["content"]!.ToJsonString(), StringComparison.Ordinal);
	}

	// ── Harness ─────────────────────────────────────────────────────

	private static async Task<List<ChatMessageContent>> RunAsync(SseReplayHandler sse, string model, string prompt, bool withTool) {
		IChatClient chatClient = OpenRouterSetup.CreateChatClient(Options, sse);
		IChatCompletionService chatService = chatClient.AsChatCompletionService();

		Kernel kernel = Kernel.CreateBuilder().Build();
		if (withTool) kernel.Plugins.AddFromType<WeatherPlugin>(pluginName: "probe");

		ToolAuthRegistry authRegistry = new();
		authRegistry.Build(kernel);
		ToolRunner toolRunner = new(authRegistry, new FakeApprovalService(), NullLogger<ToolRunner>.Instance);

		ChatHistory history = [];
		history.AddUserMessage(prompt);

		PromptExecutionSettings settings = new() {
			ModelId                = model,
			FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(autoInvoke: false),
			ExtensionData          = new Dictionary<string, object> { ["max_tokens"] = 1234 }
		};

		List<ChatMessageContent> messages = [];
		await foreach (ChatMessageContent msg in toolRunner.RunAsync(chatService, history, kernel, settings, new OpenRouterUsageExtractor()))
			messages.Add(msg);

		return messages;
	}

	private sealed class WeatherPlugin {
		[KernelFunction("weather")]
		[Description("Get weather")]
		public static string Weather(string city) => $"sunny in {city}";
	}

	/// <summary>Captures each request and replays the canned SSE streams in order.</summary>
	private sealed class SseReplayHandler(params string[] sseBodies) : HttpMessageHandler {
		public List<string> Urls   { get; } = [];
		public List<string> Auths  { get; } = [];
		public List<string> Bodies { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
			int index = this.Bodies.Count;
			this.Urls.Add(request.RequestUri?.ToString() ?? "");
			this.Auths.Add(request.Headers.Authorization?.ToString() ?? "");
			this.Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));

			if (index >= sseBodies.Length)
				throw new InvalidOperationException($"Unexpected request #{index + 1}; only {sseBodies.Length} canned responses");

			return new HttpResponseMessage(HttpStatusCode.OK) {
				Content = new StringContent(sseBodies[index], Encoding.UTF8, "text/event-stream")
			};
		}
	}

	private sealed class FakeApprovalService : IApprovalService {
		public Task<ApprovalResult> RequestApprovalAsync(ApprovalRequest request, CancellationToken ct) =>
			Task.FromResult(new ApprovalResult(ApprovalDecision.Once, "auto"));

		public Task<bool> ResolveAsync(string approvalId, ApprovalDecision decision, string senderJid) =>
			Task.FromResult(true);

		public Task<bool> ResolveByMessageAsync(string messageExternalId, ApprovalDecision decision, string senderJid) =>
			Task.FromResult(true);
	}

	private const string TextSse =
		"""
		data: {"id":"gen-1","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[{"index":0,"delta":{"role":"assistant","content":"Hello "},"finish_reason":null}]}

		data: {"id":"gen-1","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[{"index":0,"delta":{"content":"there!"},"finish_reason":null}]}

		data: {"id":"gen-1","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}

		data: {"id":"gen-1","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[],"usage":{"prompt_tokens":11,"completion_tokens":7,"total_tokens":18,"prompt_tokens_details":{"cached_tokens":3},"completion_tokens_details":{"reasoning_tokens":5}}}

		data: [DONE]

		""";

	private const string ToolCallSse =
		"""
		data: {"id":"gen-2","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[{"index":0,"delta":{"role":"assistant","content":null,"tool_calls":[{"index":0,"id":"call_abc","type":"function","function":{"name":"probe_weather","arguments":""}}]},"finish_reason":null}]}

		data: {"id":"gen-2","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"city\":"}}]},"finish_reason":null}]}

		data: {"id":"gen-2","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"\"Lisbon\"}"}}]},"finish_reason":null}]}

		data: {"id":"gen-2","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}

		data: {"id":"gen-2","object":"chat.completion.chunk","created":1,"model":"x/y","choices":[],"usage":{"prompt_tokens":20,"completion_tokens":9,"total_tokens":29}}

		data: [DONE]

		""";
}
