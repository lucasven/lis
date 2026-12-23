using Lis.Core.Channel;

using Microsoft.Extensions.AI;

namespace Lis.Providers.OpenRouter;

/// <summary>
/// Extracts <see cref="TokenUsage"/> from the OpenAI-compatible usage chunk OpenRouter sends at the
/// end of a stream. <c>prompt_tokens</c> includes cached tokens, so they are split out here.
/// <c>cache_write_tokens</c> is not surfaced by the OpenAI SDK, so cache creation is always 0.
/// </summary>
public sealed class OpenRouterUsageExtractor : IUsageExtractor {
	public TokenUsage? Extract(IReadOnlyDictionary<string, object?>? metadata) {
		if (metadata is null) return null;

		if (!metadata.TryGetValue("Usage", out object? usageObj) || usageObj is not UsageContent { Details: { } details })
			return null;

		int rawInputTokens = (int)(details.InputTokenCount  ?? 0);
		int outputTokens   = (int)(details.OutputTokenCount ?? 0);

		if (rawInputTokens == 0 && outputTokens == 0) return null;

		int cachedTokens   = (int)Math.Clamp(details.CachedInputTokenCount ?? 0, 0, rawInputTokens);
		int thinkingTokens = (int)(details.ReasoningTokenCount ?? 0);

		// INV-7: InputTokens + CacheReadTokens == raw prompt_tokens
		return new TokenUsage(
			InputTokens: rawInputTokens - cachedTokens,
			OutputTokens: outputTokens,
			CacheReadTokens: cachedTokens,
			CacheCreationTokens: 0,
			ThinkingTokens: thinkingTokens);
	}
}
