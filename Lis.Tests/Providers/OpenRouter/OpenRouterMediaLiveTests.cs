using Lis.Agent;
using Lis.Core.Channel;
using Lis.Persistence.Entities;
using Lis.Providers.OpenRouter;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

using Xunit.Abstractions;

namespace Lis.Tests.Providers.OpenRouter;

#pragma warning disable SKEXP0001 // BinaryContent

/// <summary>
/// Live test of a message with several files, against the real OpenRouter API. The message goes
/// through the same code a stored message does: <see cref="ContextWindowBuilder"/> builds the
/// history from <c>message_media</c> rows and the production AddOpenRouter() wiring sends it.
/// Opt-in only (costs a fraction of a cent per run):
/// <c>LIS_E2E_OPENROUTER=true OPENROUTER_API_KEY=... dotnet test --filter FullyQualifiedName~OpenRouterMediaLiveTests</c>
/// The key is read from the process environment only, never from a .env file.
/// </summary>
public class OpenRouterMediaLiveTests(ITestOutputHelper output) {
	private static readonly bool Enabled =
		Environment.GetEnvironmentVariable("LIS_E2E_OPENROUTER") == "true";

	private static readonly DateTimeOffset Now = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);

	// Fixtures: a PNG showing "ZEBRA 4417", a JPEG showing "MANGO 9052" and a one-page PDF
	// with a text layer saying "Codigo secreto do documento: KIWI-7731".
	[Theory]
	[InlineData("openai/gpt-5.4-nano")]
	[InlineData("google/gemini-3.5-flash-lite")]
	public async Task Live_two_images_a_pdf_and_a_text_file_in_one_message_are_all_read(string model) {
		if (!Enabled) return;

		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")))
			throw new InvalidOperationException("LIS_E2E_OPENROUTER=true but OPENROUTER_API_KEY is not set");

		MessageEntity message = new() {
			Id = 7,
			ChatId = 1,
			SessionId = 1,
			SenderId = "sender-1",
			SenderName = "Ana",
			Body = "Each attachment holds one code made of a word and a number. List the four codes, one per line.",
			MediaType = "image",
			Timestamp = Now,
			CreatedAt = Now
		};
		message.Media = [
			Row(0, "image", "image/png", "code-zebra.png", await Fixture("code-zebra.png")),
			Row(1, "image", "image/jpeg", "code-mango.jpg", await Fixture("code-mango.jpg")),
			Row(2, "document", "application/pdf", "code-kiwi.pdf", await Fixture("code-kiwi.pdf")),
			Row(3, "document", "text/plain", "code-papaya.txt", "The code of this file is PAPAYA 3306."u8.ToArray())
		];

		ChatHistory history = new ContextWindowBuilder().Build("You read attachments carefully and answer briefly.", [message]);

		// What leaves the builder: one text item, two images and one PDF.
		ChatMessageContent user = history[1];
		Assert.Equal(4, user.Items.Count);
		Assert.Equal(2, user.Items.OfType<ImageContent>().Count());
		Assert.Single(user.Items.OfType<BinaryContent>(), b => b is not ImageContent);
		Assert.Contains("PAPAYA 3306", user.Content, StringComparison.Ordinal);

		ServiceCollection services = new();
		services.AddOpenRouter();
		await using ServiceProvider provider = services.BuildServiceProvider();

		IChatCompletionService chatService = provider.GetRequiredKeyedService<IChatClient>(OpenRouterSetup.ProviderKey).AsChatCompletionService();
		IUsageExtractor usageExtractor = provider.GetRequiredKeyedService<IUsageExtractor>(OpenRouterSetup.ProviderKey);

		Kernel kernel = Kernel.CreateBuilder().Build();
		ToolAuthRegistry authRegistry = new();
		authRegistry.Build(kernel);
		ToolRunner toolRunner = new(authRegistry, new LiveFakeApprovalService(), NullLogger<ToolRunner>.Instance);

		PromptExecutionSettings settings = new() {
			ModelId = model,
			ExtensionData = new Dictionary<string, object> { ["max_tokens"] = 512 }
		};

		List<ChatMessageContent> messages = [];
		await foreach (ChatMessageContent msg in toolRunner.RunAsync(chatService, history, kernel, settings, usageExtractor))
			messages.Add(msg);

		ChatMessageContent assistant = Assert.Single(messages);
		string answer = assistant.Content ?? "";
		TokenUsage? usage = ToolRunner.GetUsage(assistant);
		output.WriteLine($"{model}: input={usage?.TotalInputTokens} output={usage?.OutputTokens}");
		output.WriteLine(answer);

		// Word and number are checked apart: the PDF says "KIWI-7731" and models answer "KIWI 7731".
		AssertCode(answer, "ZEBRA", "4417");
		AssertCode(answer, "MANGO", "9052");
		AssertCode(answer, "KIWI", "7731");
		AssertCode(answer, "PAPAYA", "3306");
	}

	private static void AssertCode(string answer, string word, string number) {
		Assert.Contains(word, answer, StringComparison.OrdinalIgnoreCase);
		Assert.Contains(number, answer, StringComparison.Ordinal);
	}

	private static Task<byte[]> Fixture(string name) =>
		File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Providers", "OpenRouter", "Fixtures", name));

	private static MessageMediaEntity Row(int position, string type, string mimeType, string fileName, byte[] data) => new() {
		MessageId = 7,
		Position = position,
		MediaType = type,
		MimeType = mimeType,
		FileName = fileName,
		Data = data,
		CreatedAt = Now
	};

	private sealed class LiveFakeApprovalService : IApprovalService {
		public Task<ApprovalResult> RequestApprovalAsync(ApprovalRequest request, CancellationToken ct) =>
			Task.FromResult(new ApprovalResult(ApprovalDecision.Once, "auto"));

		public Task<bool> ResolveAsync(string approvalId, ApprovalDecision decision, string senderJid) =>
			Task.FromResult(true);

		public Task<bool> ResolveByMessageAsync(string messageExternalId, ApprovalDecision decision, string senderJid) =>
			Task.FromResult(true);
	}
}
