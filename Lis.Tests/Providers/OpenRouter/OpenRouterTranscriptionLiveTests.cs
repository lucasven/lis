using Lis.Core.Channel;
using Lis.Providers.OpenRouter;

using Microsoft.Extensions.DependencyInjection;

namespace Lis.Tests.Providers.OpenRouter;

/// <summary>
/// Live test against the real OpenRouter API using the production AddOpenRouterTranscription() wiring.
/// Opt-in only (costs a fraction of a cent per run):
/// <c>LIS_E2E_OPENROUTER=true OPENROUTER_API_KEY=... dotnet test --filter FullyQualifiedName~OpenRouterTranscriptionLiveTests</c>
/// The key is read from the process environment only, never from a .env file.
/// </summary>
public class OpenRouterTranscriptionLiveTests {
	private static readonly bool Enabled =
		Environment.GetEnvironmentVariable("LIS_E2E_OPENROUTER") == "true";

	private static readonly string FixturePath = Path.Combine(
		AppContext.BaseDirectory, "Providers", "OpenRouter", "Fixtures", "voice-en.ogg");

	// Fixture: 5.6s OGG/Opus, synthetic English voice saying
	// "The quick brown fox jumps over the lazy dog. Testing transcription, one two three."
	[Theory]
	[InlineData("audio/ogg")]
	[InlineData("application/octet-stream")]
	public async Task Live_transcribes_ogg_opus_voice_note(string mimeType) {
		if (!Enabled) return;

		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENROUTER_API_KEY")))
			throw new InvalidOperationException("LIS_E2E_OPENROUTER=true but OPENROUTER_API_KEY is not set");

		ServiceCollection services = new();
		services.AddOpenRouterTranscription();
		await using ServiceProvider provider = services.BuildServiceProvider();
		ITranscriptionService transcription = provider.GetRequiredService<ITranscriptionService>();

		byte[] audio = await File.ReadAllBytesAsync(FixturePath);

		string? text = await transcription.TranscribeAsync(audio, mimeType);

		Assert.NotNull(text);
		Assert.Contains("quick brown fox", text, StringComparison.OrdinalIgnoreCase);
		Assert.Contains("lazy dog", text, StringComparison.OrdinalIgnoreCase);
	}
}
