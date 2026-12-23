using Lis.Core.Channel;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lis.Providers.OpenRouter;

public static class OpenRouterSetup {
	private static readonly TimeSpan TranscriptionTimeout = TimeSpan.FromSeconds(90);

	public static IServiceCollection AddOpenRouterTranscription(this IServiceCollection services) {
		OpenRouterOptions opts = new() {
			ApiKey                = Env("OPENROUTER_API_KEY"),
			BaseUrl               = Env("OPENROUTER_BASE_URL") is { Length: > 0 } url ? url : "https://openrouter.ai/api/v1",
			TranscriptionModel    = Env("OPENROUTER_TRANSCRIPTION_MODEL") is { Length: > 0 } m
				? m : "openai/whisper-large-v3-turbo",
			TranscriptionLanguage = Env("OPENROUTER_TRANSCRIPTION_LANGUAGE") is { Length: > 0 } lang ? lang : null
		};

		// Upstream STT providers give up after ~60s of processing; don't inherit HttpClient's 100s default blindly
		HttpClient http = new() { Timeout = TranscriptionTimeout };

		services.AddSingleton(Options.Create(opts));
		services.AddSingleton<ITranscriptionService>(new OpenRouterTranscriptionService(http, opts));

		return services;
	}

	private static string Env(string key) => Environment.GetEnvironmentVariable(key) ?? "";
}
