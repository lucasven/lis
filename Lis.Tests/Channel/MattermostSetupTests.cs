using Lis.Channels.Mattermost;
using Lis.Core.Channel;

using Microsoft.Extensions.DependencyInjection;

namespace Lis.Tests.Channel;

/// <summary>
/// Container wiring only: the services are resolved but the hosted service is never started,
/// so no connection to a Mattermost server is opened.
/// </summary>
public class MattermostSetupTests {
	[Fact]
	public void AddMattermost_resolves_the_websocket_service_and_the_channel_client() {
		ServiceCollection services = new();
		services.AddLogging();
		services.AddSingleton<IConversationService, NoopConversationService>();
		services.AddMattermost();

		using ServiceProvider provider = services.BuildServiceProvider();

		Assert.NotNull(provider.GetRequiredService<IHttpClientFactory>());
		Assert.NotNull(provider.GetRequiredService<MattermostWebSocketService>());

		using IServiceScope scope = provider.CreateScope();
		Assert.IsType<MattermostClient>(scope.ServiceProvider.GetRequiredKeyedService<IChannelClient>("mattermost"));
	}

	private sealed class NoopConversationService : IConversationService {
		public Task HandleIncomingAsync(IncomingMessage message, CancellationToken ct) => Task.CompletedTask;
		public Task HandleTypingAsync(string chatId, CancellationToken ct) => Task.CompletedTask;
		public Task HandleSentEchoAsync(IncomingMessage echo, CancellationToken ct) => Task.CompletedTask;

		public Task HandleReactionAsync(string messageId, string chatId, string emoji, string senderId, CancellationToken ct) =>
			Task.CompletedTask;

		public Task<string?> ResolvePhoneToNameAsync(string chatId, string phone, CancellationToken ct) =>
			Task.FromResult<string?>(null);

		public Task<string?> ResolveNameToPhoneAsync(string chatId, string name, string? preferSenderId, CancellationToken ct) =>
			Task.FromResult<string?>(null);
	}
}
