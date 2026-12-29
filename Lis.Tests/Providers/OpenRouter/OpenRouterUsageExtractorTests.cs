using Lis.Core.Channel;
using Lis.Providers.OpenRouter;

using Microsoft.Extensions.AI;

namespace Lis.Tests.Providers.OpenRouter;

public class OpenRouterUsageExtractorTests {
	private readonly OpenRouterUsageExtractor _sut = new();

	private static Dictionary<string, object?> Metadata(long? input, long? output, long? cached = null, long? reasoning = null) => new() {
		["Usage"] = new UsageContent(new UsageDetails {
			InputTokenCount       = input,
			OutputTokenCount      = output,
			CachedInputTokenCount = cached,
			ReasoningTokenCount   = reasoning
		})
	};

	[Theory]
	[InlineData(500, 200, 0,   500, 200, 0)]
	[InlineData(500, 200, 300, 200, 200, 300)]
	[InlineData(500, 100, 500, 0,   100, 500)]
	public void Extract_splits_cached_tokens_out_of_the_prompt_count(
		int inputTokens, int outputTokens, int cachedTokens,
		int expectedInput, int expectedOutput, int expectedCached) {

		TokenUsage? result = this._sut.Extract(Metadata(inputTokens, outputTokens, cachedTokens));

		Assert.NotNull(result);
		Assert.Equal(expectedInput,  result.InputTokens);
		Assert.Equal(expectedOutput, result.OutputTokens);
		Assert.Equal(expectedCached, result.CacheReadTokens);
		Assert.Equal(0, result.CacheCreationTokens);

		// INV-7: InputTokens + CacheReadTokens == raw prompt_tokens
		Assert.Equal(inputTokens, result.InputTokens + result.CacheReadTokens);
	}

	[Fact]
	public void Extract_reports_reasoning_tokens() {
		TokenUsage? result = this._sut.Extract(Metadata(11, 7, cached: 3, reasoning: 5));

		Assert.NotNull(result);
		Assert.Equal(5, result.ThinkingTokens);
	}

	[Fact]
	public void Extract_never_reports_negative_input_when_cached_exceeds_prompt() {
		TokenUsage? result = this._sut.Extract(Metadata(100, 10, cached: 150));

		Assert.NotNull(result);
		Assert.Equal(0,   result.InputTokens);
		Assert.Equal(100, result.CacheReadTokens);
	}

	[Fact]
	public void Extract_returns_null_without_usable_metadata() {
		Assert.Null(this._sut.Extract(null));
		Assert.Null(this._sut.Extract(new Dictionary<string, object?>()));
		Assert.Null(this._sut.Extract(new Dictionary<string, object?> { ["Usage"] = "not usage" }));
		Assert.Null(this._sut.Extract(Metadata(0, 0)));
		Assert.Null(this._sut.Extract(Metadata(null, null)));
	}
}
