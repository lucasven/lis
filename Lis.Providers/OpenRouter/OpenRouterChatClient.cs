using System.ClientModel;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.AI;

namespace Lis.Providers.OpenRouter;

/// <summary>
/// Wraps the OpenAI SDK chat client so API errors reach the agent loop as an
/// <see cref="HttpRequestException"/> carrying the status code and OpenRouter's own error message.
/// The SDK's <see cref="ClientResultException"/> only says "Service request failed", which leaves
/// the user without a reason when a model id is wrong or the account is out of credits.
/// </summary>
internal sealed class OpenRouterChatClient(IChatClient inner) : DelegatingChatClient(inner) {
	internal const string ErrorPrefix = "OpenRouter request failed";

	private const int MaxErrorChars = 300;

	public override async Task<ChatResponse> GetResponseAsync(
		IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) {
		try {
			return await base.GetResponseAsync(messages, options, cancellationToken);
		} catch (ClientResultException ex) {
			throw Translate(ex);
		}
	}

	public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
		IEnumerable<ChatMessage> messages, ChatOptions? options = null,
		[EnumeratorCancellation] CancellationToken cancellationToken = default) {

		await using IAsyncEnumerator<ChatResponseUpdate> updates =
			base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);

		while (true) {
			ChatResponseUpdate update;
			try {
				if (!await updates.MoveNextAsync()) break;
				update = updates.Current;
			} catch (ClientResultException ex) {
				throw Translate(ex);
			}

			yield return update;
		}
	}

	internal static HttpRequestException Translate(ClientResultException ex) {
		string? detail = ReadErrorMessage(ex);
		string  status = ex.Status > 0 ? $" ({ex.Status})" : "";
		string  text   = detail is { Length: > 0 } ? $"{ErrorPrefix}{status}: {detail}" : $"{ErrorPrefix}{status}";

		return new HttpRequestException(text, ex, ex.Status > 0 ? (HttpStatusCode)ex.Status : null);
	}

	private static string? ReadErrorMessage(ClientResultException ex) {
		try {
			string? body = ex.GetRawResponse()?.Content.ToString();
			if (string.IsNullOrWhiteSpace(body)) return null;

			string? message = JsonNode.Parse(body)?["error"]?["message"]?.GetValue<string>();
			if (string.IsNullOrWhiteSpace(message)) return null;

			return message.Length > MaxErrorChars ? message[..MaxErrorChars] : message;
		} catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) {
			// Body missing, not buffered or not JSON: the status code alone still goes out
			return null;
		}
	}
}
