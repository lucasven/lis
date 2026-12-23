using Lis.Core.Channel;
using Lis.Core.Util;

using Microsoft.Extensions.Logging;

namespace Lis.Agent;

public interface IMediaProcessor {
	Task<ProcessedMedia?> ProcessAsync(IncomingMessage message, CancellationToken ct);
}

public sealed record ProcessedMedia(byte[] Data, string MimeType, string? Transcription);

public sealed class MediaProcessor(
	IChannelClientProvider  channelProvider,
	ILogger<MediaProcessor> logger,
	ITranscriptionService?  transcriptionService = null) : IMediaProcessor {

	private const int MaxMediaSizeBytes = 10 * 1024 * 1024;

	[Trace("MediaProcessor > ProcessAsync")]
	public async Task<ProcessedMedia?> ProcessAsync(IncomingMessage message, CancellationToken ct) {
		if (message.MediaType is null) return null;

		IChannelClient channel = channelProvider.Get(message.Channel);
		MediaDownload? download = await channel.DownloadMediaAsync(
			message.ExternalId, message.ChatId, message.MediaPath, ct);

		if (download is null) return null;
		if (download.Data.Length == 0) return null;

		if (download.Data.Length > MaxMediaSizeBytes) {
			logger.LogWarning("Media too large ({Size} bytes), skipping {Id}",
				download.Data.Length, message.ExternalId);
			return null;
		}

		IReadOnlyList<IncomingMedia> reported = message.AllMedia;
		string mimeType = PickMimeType(download.MimeType, reported.Count > 0 ? reported[0].MimeType : null);

		string? transcription = message.MediaType is "audio" or "ptt"
			? await this.TranscribeAsync(download.Data, mimeType, ct)
			: null;

		return new ProcessedMedia(download.Data, mimeType, transcription);
	}

	/// <summary>
	/// MIME type to store: the one from the download, unless the download could not tell
	/// (<c>application/octet-stream</c>) and the channel had already reported one for the file.
	/// An image stored as octet-stream would be refused by the model on every turn.
	/// </summary>
	internal static string PickMimeType(string downloaded, string? reported) {
		bool generic = string.IsNullOrWhiteSpace(downloaded)
		        || downloaded.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase);

		return generic && reported is { Length: > 0 } ? reported : downloaded;
	}

	private async Task<string?> TranscribeAsync(byte[] data, string mimeType, CancellationToken ct) {
		if (transcriptionService is null) return null;
		try {
			return await transcriptionService.TranscribeAsync(data, mimeType, ct);
		} catch (Exception ex) {
			logger.LogWarning(ex, "Audio transcription failed");
			return null;
		}
	}
}
