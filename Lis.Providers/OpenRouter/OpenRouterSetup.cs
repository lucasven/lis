using System.ClientModel;
using System.ClientModel.Primitives;

using Lis.Core.Channel;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

using OpenAI;

namespace Lis.Providers.OpenRouter;

public static class OpenRouterSetup {
	public const string ProviderKey = "openrouter";

	private static readonly TimeSpan TranscriptionTimeout = TimeSpan.FromSeconds(90);

	/// <summary>
	/// Registers OpenRouter as a chat provider selectable per agent (<c>/model openrouter/vendor/model</c>).
	/// </summary>
	public static IServiceCollection AddOpenRouter(this IServiceCollection services) =>
		services.AddOpenRouter(BuildOptions());

	internal static IServiceCollection AddOpenRouter(this IServiceCollection services, OpenRouterOptions opts) {
		services.TryAddSingleton(Options.Create(opts));

		// Register as keyed services only — Anthropic remains the unkeyed default (INV-19)
		services.AddKeyedSingleton(ProviderKey, CreateChatClient(opts));
		services.AddKeyedSingleton<IUsageExtractor>(ProviderKey, new OpenRouterUsageExtractor());

		return services;
	}

	public static IServiceCollection AddOpenRouterTranscription(this IServiceCollection services) {
		OpenRouterOptions opts = BuildOptions();

		// Upstream STT providers give up after ~60s of processing; don't inherit HttpClient's 100s default blindly
		HttpClient http = new() { Timeout = TranscriptionTimeout };

		services.TryAddSingleton(Options.Create(opts));
		services.AddSingleton<ITranscriptionService>(new OpenRouterTranscriptionService(http, opts));

		return services;
	}

	/// <summary>
	/// OpenRouter speaks the OpenAI chat completions protocol, so the OpenAI SDK client is pointed at it.
	/// The model is chosen per request (ModelId); <see cref="OpenRouterOptions.ChatModel"/> is only the fallback.
	/// </summary>
	internal static IChatClient CreateChatClient(OpenRouterOptions opts, HttpMessageHandler? handler = null) {
		OpenAIClientOptions clientOptions = new() { Endpoint = new Uri(opts.BaseUrl) };
		if (handler is not null) clientOptions.Transport = new HttpClientPipelineTransport(new HttpClient(handler));

		OpenAIClient client = new(new ApiKeyCredential(opts.ApiKey), clientOptions);

		return new OpenRouterChatClient(client.GetChatClient(opts.ChatModel).AsIChatClient());
	}

	private static OpenRouterOptions BuildOptions() => new() {
		ApiKey                = Env("OPENROUTER_API_KEY"),
		BaseUrl               = Env("OPENROUTER_BASE_URL") is { Length: > 0 } url ? url : "https://openrouter.ai/api/v1",
		ChatModel             = Env("OPENROUTER_MODEL") is { Length: > 0 } cm ? cm : "openrouter/auto",
		TranscriptionModel    = Env("OPENROUTER_TRANSCRIPTION_MODEL") is { Length: > 0 } tm
			? tm : "openai/whisper-large-v3-turbo",
		TranscriptionLanguage = Env("OPENROUTER_TRANSCRIPTION_LANGUAGE") is { Length: > 0 } lang ? lang : null
	};

	private static string Env(string key) => Environment.GetEnvironmentVariable(key) ?? "";
}
