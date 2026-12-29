using Lis.Core.Channel;
using Lis.Core.Util;

using Microsoft.Extensions.Logging;

namespace Lis.Agent;

public interface IMediaProcessor {
	/// <summary>
	/// Downloads every file of the message. Files that can't be downloaded or exceed a limit
	/// are left out, so the result can be shorter than the message's file list.
	/// </summary>
	Task<IReadOnlyList<ProcessedMedia>> ProcessAsync(IncomingMessage message, CancellationToken ct);
}

/// <summary>One downloaded file of a message.</summary>
/// <param name="Position">Zero-based index of the file in the message, as the channel reported it.</param>
/// <param name="Type">Kind of media (e.g. "image", "audio", "document").</param>
/// <param name="Data">Bytes of the file.</param>
/// <param name="MimeType">MIME type from the download, or the one the channel reported when the download could not tell.</param>
/// <param name="FileName">Original file name, when the channel knows it.</param>
/// <param name="Transcription">Transcript, for audio files when a transcription service is configured.</param>
public sealed record ProcessedMedia(
	int Position, string Type, byte[] Data, string MimeType, string? FileName, string? Transcription);

public sealed class MediaProcessor(
	IChannelClientProvider  channelProvider,
	ILogger<MediaProcessor> logger,
	ITranscriptionService?  transcriptionService = null) : IMediaProcessor {

	internal const int MaxMediaSizeBytes    = 10 * 1024 * 1024;
	internal const int MaxMessageMediaBytes = 25 * 1024 * 1024;
	internal const int MaxFilesPerMessage   = 10;

	[Trace("MediaProcessor > ProcessAsync")]
	public async Task<IReadOnlyList<ProcessedMedia>> ProcessAsync(IncomingMessage message, CancellationToken ct) {
		IReadOnlyList<IncomingMedia> files = message.AllMedia;
		if (files.Count == 0) return [];

		if (files.Count > MaxFilesPerMessage)
			logger.LogWarning("Message {Id} has {Count} files, only the first {Max} are processed",
				message.ExternalId, files.Count, MaxFilesPerMessage);

		IChannelClient       channel    = channelProvider.Get(message.Channel);
		List<ProcessedMedia> processed  = [];
		long          totalBytes = 0;

		for (int position = 0; position < files.Count && position < MaxFilesPerMessage; position++) {
			IncomingMedia file = files[position];

			MediaDownload? download = await this.DownloadAsync(channel, message, file, position, ct);
			if (download is null || download.Data.Length == 0) continue;

			if (download.Data.Length > MaxMediaSizeBytes) {
				logger.LogWarning("Media too large ({Size} bytes), skipping file {Position} of {Id}",
					download.Data.Length, position, message.ExternalId);
				continue;
			}

			if (totalBytes + download.Data.Length > MaxMessageMediaBytes) {
				logger.LogWarning("Media of {Id} exceeds {Max} bytes in total, skipping file {Position}",
					message.ExternalId, MaxMessageMediaBytes, position);
				continue;
			}

			totalBytes += download.Data.Length;

			string mimeType = PickMimeType(download.MimeType, file.MimeType);

			string? transcription = file.Type is "audio" or "ptt"
				? await this.TranscribeAsync(download.Data, mimeType, ct)
				: null;

			processed.Add(new ProcessedMedia(position, file.Type, download.Data, mimeType, file.FileName, transcription));
		}

		return processed;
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

	/// <summary>One file failing to download must not cost the message its other files.</summary>
	private async Task<MediaDownload?> DownloadAsync(
		IChannelClient channel, IncomingMessage message, IncomingMedia file, int position, CancellationToken ct) {
		try {
			return await channel.DownloadMediaAsync(message.ExternalId, message.ChatId, file.Path, ct);
		} catch (Exception ex) when (ex is not OperationCanceledException) {
			logger.LogWarning(ex, "Failed to download file {Position} of {Id}", position, message.ExternalId);
			return null;
		}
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
