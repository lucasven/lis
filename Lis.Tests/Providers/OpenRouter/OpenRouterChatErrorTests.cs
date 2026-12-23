using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using Lis.Agent;
using Lis.Core.Configuration;
using Lis.Persistence.Entities;
using Lis.Providers.OpenRouter;

using Microsoft.Extensions.AI;

namespace Lis.Tests.Providers.OpenRouter;

public class OpenRouterChatErrorTests {
	private static readonly OpenRouterOptions Options = new() {
		ApiKey  = "sk-or-test",
		BaseUrl = "https://openrouter.test/api/v1"
	};

	private sealed class ErrorHandler(HttpStatusCode status, string body) : HttpMessageHandler {
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
			Task.FromResult(new HttpResponseMessage(status) {
				Content = new StringContent(body, Encoding.UTF8, "application/json")
			});
	}

	private static string ErrorBody(string message, int code) =>
		new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["code"] = code } }.ToJsonString();

	private static async Task<HttpRequestException> StreamAndCatchAsync(HttpStatusCode status, string body) {
		IChatClient client = OpenRouterSetup.CreateChatClient(Options, new ErrorHandler(status, body));

		return await Assert.ThrowsAsync<HttpRequestException>(async () => {
			await foreach (ChatResponseUpdate _ in client.GetStreamingResponseAsync("hi", new ChatOptions { ModelId = "x/y" })) { }
		});
	}

	[Theory]
	[InlineData(400, "vendor/nope is not a valid model ID")]
	[InlineData(401, "No auth credentials found")]
	[InlineData(402, "Insufficient credits")]
	public async Task Streaming_error_carries_status_code_and_api_message(int status, string apiMessage) {
		string body = ErrorBody(apiMessage, status);

		HttpRequestException ex = await StreamAndCatchAsync((HttpStatusCode)status, body);

		Assert.Equal((HttpStatusCode)status, ex.StatusCode);
		Assert.Equal($"OpenRouter request failed ({status}): {apiMessage}", ex.Message);
		Assert.DoesNotContain("sk-or-test", ex.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task Non_streaming_error_is_translated_too() {
		IChatClient client = OpenRouterSetup.CreateChatClient(
			Options, new ErrorHandler(HttpStatusCode.PaymentRequired, """{"error":{"message":"Insufficient credits","code":402}}"""));

		HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
			() => client.GetResponseAsync("hi", new ChatOptions { ModelId = "x/y" }));

		Assert.Equal(HttpStatusCode.PaymentRequired, ex.StatusCode);
		Assert.Contains("Insufficient credits", ex.Message, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("not json at all")]
	[InlineData("""{"unexpected":"shape"}""")]
	[InlineData("")]
	public async Task Unreadable_error_body_still_reports_the_status(string body) {
		HttpRequestException ex = await StreamAndCatchAsync(HttpStatusCode.BadRequest, body);

		Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
		Assert.Equal("OpenRouter request failed (400)", ex.Message);
	}

	[Fact]
	public async Task Long_api_message_is_truncated() {
		string body = ErrorBody("bad" + new string('x', 2000), 400);

		HttpRequestException ex = await StreamAndCatchAsync(HttpStatusCode.BadRequest, body);

		Assert.True(ex.Message.Length < 400, $"error message was not truncated ({ex.Message.Length} chars)");
	}

	// ── What the user sees ──────────────────────────────────────────

	private static readonly AgentEntity Agent = new() { Name = "test", Model = "vendor/nope", Provider = "openrouter" };

	[Fact]
	public async Task Invalid_model_reaches_the_user_with_the_api_reason() {
		HttpRequestException ex = await StreamAndCatchAsync(
			HttpStatusCode.BadRequest, """{"error":{"message":"vendor/nope is not a valid model ID","code":400}}""");

		string? userMessage = ConversationService.ClassifyAiError(ex, Agent, new ModelSettings { Model = "vendor/nope" });

		Assert.NotNull(userMessage);
		Assert.Contains("vendor/nope is not a valid model ID", userMessage, StringComparison.Ordinal);
		Assert.Contains("openrouter", userMessage, StringComparison.Ordinal);
	}

	[Fact]
	public async Task Auth_failure_reaches_the_user_as_a_credentials_error() {
		HttpRequestException ex = await StreamAndCatchAsync(
			HttpStatusCode.Unauthorized, """{"error":{"message":"No auth credentials found","code":401}}""");

		string? userMessage = ConversationService.ClassifyAiError(ex, Agent, new ModelSettings { Model = "vendor/nope" });

		Assert.NotNull(userMessage);
		Assert.Contains("Authentication error", userMessage, StringComparison.Ordinal);
	}
}
