using System.Text.Json;

using Lis.Channels.Mattermost.Schemas;
using Lis.Core.Channel;

using Microsoft.Extensions.Logging;

namespace Lis.Channels.Mattermost;

/// <summary>Maps a Mattermost post and its files to the channel-neutral types.</summary>
internal static class MattermostMessageMapper {
	/// <summary>
	/// Reads the file infos a post carries in <c>metadata.files</c>, keyed by file id.
	/// Returns an empty map when the metadata is missing or has another shape.
	/// </summary>
	internal static Dictionary<string, MattermostFileInfo> ReadFileInfos(JsonElement metadata) {
		Dictionary<string, MattermostFileInfo> infos = new(StringComparer.Ordinal);

		if (metadata.ValueKind != JsonValueKind.Object) return infos;
		if (!metadata.TryGetProperty("files", out JsonElement files)) return infos;
		if (files.ValueKind != JsonValueKind.Array) return infos;

		foreach (JsonElement file in files.EnumerateArray()) {
			if (file.ValueKind != JsonValueKind.Object) continue;
			if (ReadString(file, "id") is not { Length: > 0 } id) continue;

			infos[id] = new MattermostFileInfo {
				Id       = id,
				Name     = ReadString(file, "name"),
				MimeType = ReadString(file, "mime_type")
			};
		}

		return infos;
	}

	/// <summary>
	/// Asks the server for the info of every file id that <paramref name="infos"/> does not
	/// have yet. A lookup that fails is logged and skipped: the file is still delivered,
	/// just without name and MIME type.
	/// </summary>
	internal static async Task FillMissingFileInfosAsync(
		MattermostApiClient api, IReadOnlyList<string> fileIds,
		Dictionary<string, MattermostFileInfo> infos, ILogger logger, CancellationToken ct) {

		foreach (string fileId in fileIds) {
			if (infos.ContainsKey(fileId)) continue;

			try {
				MattermostFileInfo? info = await api.GetFileInfoAsync(fileId, ct);
				if (info is not null) infos[fileId] = info;
			} catch (Exception ex) when (ex is not OperationCanceledException) {
				logger.LogWarning(ex, "Could not read Mattermost file info for {FileId}", fileId);
			}
		}
	}

	/// <summary>
	/// Media kind for a MIME type. Only the image formats models accept count as "image":
	/// the context builder sends every "image" to the model, and one in another format
	/// (SVG, HEIC, TIFF) would be refused on every turn while the message is in the window.
	/// </summary>
	internal static string ClassifyMedia(string? mimeType) {
		string mime = (mimeType ?? "").Split(';')[0].Trim().ToLowerInvariant();

		if (mime is "image/jpeg" or "image/png" or "image/gif" or "image/webp") return "image";
		if (mime.StartsWith("audio/", StringComparison.Ordinal) || mime is "application/ogg") return "audio";
		if (mime.StartsWith("video/", StringComparison.Ordinal)) return "video";

		return "document";
	}

	/// <summary>
	/// One <see cref="IncomingMedia"/> per file of the post, in the order of <paramref name="fileIds"/>.
	/// A file without a known info becomes a "document" with no name and no MIME type.
	/// </summary>
	internal static IReadOnlyList<IncomingMedia> BuildMedia(
		IReadOnlyList<string> fileIds, IReadOnlyDictionary<string, MattermostFileInfo> infos) {

		List<IncomingMedia> media = new(fileIds.Count);
		foreach (string fileId in fileIds) {
			infos.TryGetValue(fileId, out MattermostFileInfo? info);

			string? mimeType = info?.MimeType is { Length: > 0 } mime ? mime : null;
			string? fileName = info?.Name is { Length: > 0 } name ? name : null;

			media.Add(new IncomingMedia(ClassifyMedia(mimeType), fileId, fileName, mimeType));
		}

		return media;
	}

	internal static IncomingMessage ToIncoming(
		WsPost post, string agentName, bool isGroup, bool isBotMentioned,
		string? senderName, string? channelName, IReadOnlyList<IncomingMedia> media) {

		// The single-file fields describe the first file, for the code that reads only those.
		IncomingMedia? first = media.Count > 0 ? media[0] : null;

		return new IncomingMessage {
			ExternalId     = post.Id,
			ChatId         = post.ChannelId,
			SenderId       = post.UserId,
			SenderName     = senderName,
			Timestamp      = DateTimeOffset.FromUnixTimeMilliseconds(post.CreateAt),
			IsFromMe       = false,
			IsGroup        = isGroup,
			Body           = post.Message,
			RepliedId      = string.IsNullOrEmpty(post.RootId) ? null : post.RootId,
			IsBotMentioned = isBotMentioned,
			ChatName       = channelName,
			MediaType      = first?.Type,
			MediaPath      = first?.Path,
			Media          = media,
			Channel        = "mattermost",
			AgentName      = agentName
		};
	}

	private static string? ReadString(JsonElement obj, string name) =>
		obj.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;
}
