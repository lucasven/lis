using System.Text;

using Lis.Persistence;
using Lis.Persistence.Entities;

using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace Lis.Agent;

#pragma warning disable SKEXP0001 // BinaryContent (PDF attachments) is still marked experimental in SK

/// <summary>
/// Turns the files of a stored user message into what the model receives: images and PDFs
/// as binary items, text attachments as text, and one line of name and type for the rest.
/// Audio is left out, because its transcript is already in the body of the message.
/// </summary>
internal static class MessageMediaContent {
	/// <summary>Characters of attachment text one message can add to the context, all files together.</summary>
	internal const int MaxAttachmentTextChars = 100_000;

	private const string GenericMimeType = "application/octet-stream";

	private static readonly HashSet<string> ImageMimeTypes = new(StringComparer.OrdinalIgnoreCase) {
		"image/jpeg", "image/png", "image/gif", "image/webp"
	};

	private static readonly HashSet<string> TextMimeTypes = new(StringComparer.OrdinalIgnoreCase) {
		"application/json", "application/xml", "application/yaml", "application/x-yaml",
		"application/x-ndjson", "application/csv"
	};

	private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase) {
		".txt", ".csv", ".tsv", ".md", ".json", ".log", ".yaml", ".yml", ".xml"
	};

	internal enum FileKind { Image, Pdf, Text, Other }

	/// <summary>One file of a message, from <c>message_media</c> or from the old <c>media_*</c> columns.</summary>
	/// <param name="Type">Kind of media the channel reported (e.g. "image", "document").</param>
	/// <param name="MimeType">MIME type stored with the file.</param>
	/// <param name="FileName">Original file name, when known.</param>
	/// <param name="Data">Bytes of the file.</param>
	internal sealed record MediaFile(string Type, string MimeType, string? FileName, byte[] Data);

	/// <summary>
	/// Loads the files of the session's messages into <paramref name="db"/>, which fills
	/// <see cref="MessageEntity.Media"/> of the messages the same context tracks. A separate
	/// query on purpose: joining it to the message query would repeat the message's own
	/// <c>media_data</c> once per file. Audio is not loaded, since it never goes to the model.
	/// </summary>
	internal static Task LoadForSessionAsync(LisDbContext db, long sessionId, CancellationToken ct) =>
		db.MessageMedia
		  .Where(f => f.Message.SessionId == sessionId && f.MediaType != "audio" && f.MediaType != "ptt")
		  .LoadAsync(ct);

	/// <summary>
	/// Files of the message the model should hear about, in message order. Rows of
	/// <c>message_media</c> win; a message stored before that table existed falls back to the
	/// single image in its <c>media_*</c> columns. The rows are only there when the query that
	/// loaded the message included <see cref="MessageEntity.Media"/>.
	/// </summary>
	internal static IReadOnlyList<MediaFile> FilesFor(MessageEntity msg) {
		if (msg.Media.Count > 0)
			return msg.Media
					  .Where(m => m.MediaType is not ("audio" or "ptt") && m.Data.Length > 0)
					  .OrderBy(m => m.Position)
					  .Select(m => new MediaFile(m.MediaType, m.MimeType, m.FileName, m.Data))
					  .ToList();

		if (msg.MediaData is { Length: > 0 } data && msg.MediaType is "image" or "sticker")
			return [new MediaFile(msg.MediaType, msg.MediaMimeType ?? "image/jpeg", null, data)];

		return [];
	}

	/// <summary>
	/// Builds the user message for <paramref name="files"/>. The text always comes first, as a
	/// single item, so everything that reads <see cref="ChatMessageContent.Content"/> sees all of it.
	/// </summary>
	internal static ChatMessageContent Build(MessageEntity msg, IReadOnlyList<MediaFile> files, string prefix) {
		List<KernelContent> binaries = [];
		StringBuilder notes = new();
		int textBudget = MaxAttachmentTextChars;
		bool anyImage = false;

		foreach (MediaFile file in files) {
			switch (Classify(file)) {
				case FileKind.Image:
					binaries.Add(new ImageContent(file.Data, ImageMimeType(file.MimeType)));
					anyImage = true;
					break;

				case FileKind.Pdf:
					binaries.Add(new BinaryContent(file.Data, "application/pdf"));
					if (file.FileName is { Length: > 0 } pdfName)
						notes.Append($"\n\n[attached PDF: {pdfName}]");
					break;

				case FileKind.Text:
					textBudget -= AppendText(notes, file, textBudget);
					break;

				default:
					notes.Append($"\n\n[file: {Label(file)}, content not shown to the model]");
					break;
			}
		}

		string head = msg.Body is { Length: > 0 } body ? body
			: msg.MediaCaption is { Length: > 0 } caption ? caption
			: anyImage ? "[image]"
			: "[file]";
		string text = prefix + head + notes;

		if (binaries.Count == 0)
			return new ChatMessageContent(AuthorRole.User, text);

		ChatMessageContent result = new(AuthorRole.User, content: (string?)null);
		result.Items.Add(new TextContent(text));
		foreach (KernelContent binary in binaries)
			result.Items.Add(binary);

		return result;
	}

	internal static FileKind Classify(MediaFile file) {
		string mime = BaseMimeType(file.MimeType);
		string extension = Path.GetExtension(file.FileName ?? "");
		bool generic = mime.Length == 0 || mime.Equals(GenericMimeType, StringComparison.OrdinalIgnoreCase);

		if (file.Type is "image" or "sticker" || ImageMimeTypes.Contains(mime))
			return FileKind.Image;

		// Only a file that starts like a PDF is sent as one; the rest is just named.
		if (mime.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
		    || (generic && extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)))
			return file.Data.AsSpan().StartsWith("%PDF-"u8) ? FileKind.Pdf : FileKind.Other;

		if (mime.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
		    || TextMimeTypes.Contains(mime)
		    || (generic && TextExtensions.Contains(extension)))
			return LooksLikeText(file.Data) ? FileKind.Text : FileKind.Other;

		return FileKind.Other;
	}

	/// <summary>Appends the text of the file, cut to the budget, and returns how many characters it used.</summary>
	private static int AppendText(StringBuilder notes, MediaFile file, int budget) {
		if (budget <= 0) {
			notes.Append($"\n\n[file: {Label(file)}, not shown: the attachment text limit of the message was reached]");
			return 0;
		}

		string content = Encoding.UTF8.GetString(file.Data).TrimStart('\uFEFF');
		int total = content.Length;
		int shown = Math.Min(total, budget);

		// Do not cut a surrogate pair in half.
		if (shown < total && shown > 0 && char.IsHighSurrogate(content[shown - 1])) shown--;

		notes.Append($"\n\n[file: {Label(file)}]\n");
		notes.Append(content, 0, shown);
		notes.Append(shown < total
			? $"\n[end of file: cut, first {shown} of {total} characters shown]"
			: "\n[end of file]");

		return shown;
	}

	/// <summary>The stored type when it is an image type; JPEG when the download could not tell.</summary>
	private static string ImageMimeType(string mimeType) {
		string mime = BaseMimeType(mimeType);
		return mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? mime : "image/jpeg";
	}

	private static string BaseMimeType(string? mimeType) {
		if (string.IsNullOrWhiteSpace(mimeType)) return "";
		int parameters = mimeType.IndexOf(';', StringComparison.Ordinal);
		return (parameters >= 0 ? mimeType[..parameters] : mimeType).Trim();
	}

	private static bool LooksLikeText(byte[] data) =>
		data.AsSpan(0, Math.Min(data.Length, 8192)).IndexOf((byte)0) < 0;

	private static string Label(MediaFile file) {
		string name = file.FileName is { Length: > 0 } fileName ? fileName : "unnamed";
		string mime = BaseMimeType(file.MimeType);
		return mime.Length > 0 ? $"{name} ({mime})" : name;
	}
}
