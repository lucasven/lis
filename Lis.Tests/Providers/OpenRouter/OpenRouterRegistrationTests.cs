using Lis.Agent.Commands;
using Lis.Core.Channel;
using Lis.Providers.OpenRouter;

using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Lis.Tests.Providers.OpenRouter;

public class OpenRouterRegistrationTests {
	private static readonly OpenRouterOptions Options = new() { ApiKey = "sk-or-test" };

	[Fact]
	public void AddOpenRouter_registers_keyed_services_only() {
		ServiceCollection services = new();
		services.AddOpenRouter(Options);
		using ServiceProvider sp = services.BuildServiceProvider();

		Assert.NotNull(sp.GetRequiredKeyedService<IChatClient>("openrouter"));
		Assert.IsType<OpenRouterUsageExtractor>(sp.GetRequiredKeyedService<IUsageExtractor>("openrouter"));

		// INV-19: the unkeyed default stays with Anthropic, so OpenRouter must not claim it
		Assert.Null(sp.GetService<IChatClient>());
		Assert.Null(sp.GetService<IUsageExtractor>());

		// No token counting endpoint and no reasoning bridge: both are optional for the agent loop
		Assert.Null(sp.GetKeyedService<ITokenCounter>("openrouter"));
		Assert.Null(sp.GetKeyedService<IReasoningExtractor>("openrouter"));
	}

	[Theory]
	[InlineData("openrouter/google/gemini-3-flash-preview", "openrouter", "google/gemini-3-flash-preview")]
	[InlineData("openrouter/anthropic/claude-opus-4.8", "openrouter", "anthropic/claude-opus-4.8")]
	[InlineData("openrouter/openrouter/auto", "openrouter", "openrouter/auto")]
	public void Model_command_keeps_the_vendor_prefix_in_the_model_id(string input, string provider, string model) {
		Assert.Equal((provider, model), ModelCommand.ParseModel(input, "anthropic"));
	}

	[Fact]
	public void Model_command_keeps_openrouter_for_a_bare_unknown_model_name() {
		Assert.Equal(("openrouter", "some-new-model"), ModelCommand.ParseModel("some-new-model", "openrouter"));
	}
}
