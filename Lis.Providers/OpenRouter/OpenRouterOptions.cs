namespace Lis.Providers.OpenRouter;

public sealed class OpenRouterOptions {
	public required string ApiKey                { get; init; }
	public string          BaseUrl               { get; init; } = "https://openrouter.ai/api/v1";
	public string          ChatModel             { get; init; } = "openrouter/auto"; // only used when a request carries no model id
	public string          TranscriptionModel    { get; init; } = "openai/whisper-large-v3-turbo";
	public string?         TranscriptionLanguage { get; init; } // ISO-639-1 hint (e.g. "pt"); null = auto-detect
}
