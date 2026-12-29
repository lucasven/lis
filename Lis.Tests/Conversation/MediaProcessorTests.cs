using Lis.Agent;
using Lis.Core.Channel;

using Microsoft.Extensions.Logging.Abstractions;

namespace Lis.Tests.Conversation;

public class MediaProcessorTests {
	[Fact]
	public async Task A_text_message_downloads_nothing() {
		FakeChannel channel = new();

		IReadOnlyList<ProcessedMedia> files = await Processor(channel).ProcessAsync(Message(), CancellationToken.None);

		Assert.Empty(files);
		Assert.Empty(channel.Requested);
	}

	[Fact]
	public async Task Every_file_of_the_message_is_downloaded_in_order() {
		FakeChannel channel = new() {
			Files = {
				["a"] = new MediaDownload([1], "application/octet-stream"),
				["b"] = new MediaDownload([2, 2], "application/octet-stream"),
				["c"] = new MediaDownload([3], "image/webp")
			}
		};
		IncomingMessage message = Message(
			new IncomingMedia("image", "a", "a.png", "image/png"),
			new IncomingMedia("document", "b", "b.pdf", "application/pdf"),
			new IncomingMedia("image", "c"));

		IReadOnlyList<ProcessedMedia> files = await Processor(channel).ProcessAsync(message, CancellationToken.None);

		Assert.Equal(["a", "b", "c"], channel.Requested);
		Assert.Equal([0, 1, 2], files.Select(f => f.Position));
		Assert.Equal(["image", "document", "image"], files.Select(f => f.Type));
		Assert.Equal(["image/png", "application/pdf", "image/webp"], files.Select(f => f.MimeType));
		Assert.Equal(["a.png", "b.pdf", null], files.Select(f => f.FileName));
		Assert.Equal([2, 2], files[1].Data);
		Assert.All(files, f => Assert.Null(f.Transcription));
	}

	[Fact]
	public async Task A_channel_that_fills_only_the_single_file_fields_still_gets_its_file() {
		FakeChannel channel = new() { Files = { ["tg-file"] = new MediaDownload([9], "image/jpeg") } };
		IncomingMessage message = new() {
			ExternalId = "ext-1", ChatId = "chat-1", SenderId = "sender-1", Channel = "telegram",
			MediaType  = "image", MediaPath = "tg-file"
		};

		ProcessedMedia file = Assert.Single(await Processor(channel).ProcessAsync(message, CancellationToken.None));

		Assert.Equal(0, file.Position);
		Assert.Equal("image", file.Type);
		Assert.Equal("image/jpeg", file.MimeType);
		Assert.Null(file.FileName);
	}

	[Fact]
	public async Task A_file_that_fails_or_is_missing_or_empty_is_skipped_and_the_rest_keep_their_position() {
		FakeChannel channel = new() {
			Failing = { "boom" },
			Files   = { ["empty"] = new MediaDownload([], "image/png"), ["ok"] = new MediaDownload([7], "image/png") }
		};
		IncomingMessage message = Message(
			new IncomingMedia("image", "boom"), new IncomingMedia("image", "missing"),
			new IncomingMedia("image", "empty"), new IncomingMedia("image", "ok"));

		ProcessedMedia file = Assert.Single(await Processor(channel).ProcessAsync(message, CancellationToken.None));

		Assert.Equal(["boom", "missing", "empty", "ok"], channel.Requested);
		Assert.Equal(3, file.Position);
		Assert.Equal([7], file.Data);
	}

	[Fact]
	public async Task A_file_over_the_per_file_limit_is_skipped() {
		FakeChannel channel = new() {
			Files = {
				["big"]   = new MediaDownload(new byte[MediaProcessor.MaxMediaSizeBytes + 1], "application/pdf"),
				["small"] = new MediaDownload(new byte[MediaProcessor.MaxMediaSizeBytes], "application/pdf")
			}
		};

		IReadOnlyList<ProcessedMedia> files = await Processor(channel).ProcessAsync(
			Message(new IncomingMedia("document", "big"), new IncomingMedia("document", "small")), CancellationToken.None);

		Assert.Equal(1, Assert.Single(files).Position);
	}

	[Fact]
	public async Task Files_past_the_total_size_limit_are_skipped_but_a_later_one_that_fits_is_kept() {
		byte[] eightMb = new byte[8 * 1024 * 1024];
		FakeChannel channel = new() {
			Files = {
				["a"] = new MediaDownload(eightMb, "application/pdf"),
				["b"] = new MediaDownload(eightMb, "application/pdf"),
				["c"] = new MediaDownload(eightMb, "application/pdf"),
				["d"] = new MediaDownload(eightMb, "application/pdf"),
				["e"] = new MediaDownload([1], "image/png")
			}
		};
		IncomingMessage message = Message(
			new IncomingMedia("document", "a"), new IncomingMedia("document", "b"), new IncomingMedia("document", "c"),
			new IncomingMedia("document", "d"), new IncomingMedia("image", "e"));

		IReadOnlyList<ProcessedMedia> files = await Processor(channel).ProcessAsync(message, CancellationToken.None);

		Assert.Equal([0, 1, 2, 4], files.Select(f => f.Position));
		Assert.True(files.Sum(f => (long)f.Data.Length) <= MediaProcessor.MaxMessageMediaBytes);
	}

	[Fact]
	public async Task Only_the_first_files_up_to_the_count_limit_are_downloaded() {
		FakeChannel channel = new();
		List<IncomingMedia> media = [];
		for (int i = 0; i < MediaProcessor.MaxFilesPerMessage + 3; i++) {
			channel.Files[$"f{i}"] = new MediaDownload([(byte)i], "image/png");
			media.Add(new IncomingMedia("image", $"f{i}"));
		}

		IReadOnlyList<ProcessedMedia> files = await Processor(channel).ProcessAsync(Message([.. media]), CancellationToken.None);

		Assert.Equal(MediaProcessor.MaxFilesPerMessage, files.Count);
		Assert.Equal(MediaProcessor.MaxFilesPerMessage, channel.Requested.Count);
		Assert.Equal(MediaProcessor.MaxFilesPerMessage - 1, files[^1].Position);
	}

	[Fact]
	public async Task Audio_is_transcribed_at_any_position_with_the_resolved_mime_type() {
		FakeChannel channel = new() {
			Files = {
				["img"]   = new MediaDownload([1], "image/png"),
				["voice"] = new MediaDownload([2], "application/octet-stream")
			}
		};
		FakeTranscription transcription = new("olá");
		IncomingMessage message = Message(
			new IncomingMedia("image", "img"), new IncomingMedia("audio", "voice", "voice.ogg", "audio/ogg"));

		IReadOnlyList<ProcessedMedia> files = await Processor(channel, transcription).ProcessAsync(message, CancellationToken.None);

		Assert.Null(files[0].Transcription);
		Assert.Equal("olá", files[1].Transcription);
		Assert.Equal(["audio/ogg"], transcription.MimeTypes);
	}

	[Fact]
	public async Task A_failed_transcription_keeps_the_audio_file_without_a_transcript() {
		FakeChannel channel = new() { Files = { ["voice"] = new MediaDownload([2], "audio/ogg") } };

		ProcessedMedia file = Assert.Single(await Processor(channel, new FakeTranscription(null, fail: true))
			.ProcessAsync(Message(new IncomingMedia("audio", "voice")), CancellationToken.None));

		Assert.Equal("audio", file.Type);
		Assert.Null(file.Transcription);
	}

	[Fact]
	public async Task Without_a_transcription_service_audio_is_stored_without_a_transcript() {
		FakeChannel channel = new() { Files = { ["voice"] = new MediaDownload([2], "audio/ogg") } };

		ProcessedMedia file = Assert.Single(
			await Processor(channel).ProcessAsync(Message(new IncomingMedia("ptt", "voice")), CancellationToken.None));

		Assert.Null(file.Transcription);
	}

	// ── Helpers ──────────────────────────────────────────────────────

	private static MediaProcessor Processor(FakeChannel channel, ITranscriptionService? transcription = null) =>
		new(new FakeProvider(channel), NullLogger<MediaProcessor>.Instance, transcription);

	private static IncomingMessage Message(params IncomingMedia[] media) => new() {
		ExternalId = "ext-1",
		ChatId     = "chat-1",
		SenderId   = "sender-1",
		Channel    = "mattermost",
		MediaType  = media.Length > 0 ? media[0].Type : null,
		MediaPath  = media.Length > 0 ? media[0].Path : null,
		Media      = media
	};

	private sealed class FakeProvider(IChannelClient channel) : IChannelClientProvider {
		public IChannelClient Get(string channelName) => channel;
	}

	private sealed class FakeTranscription(string? text, bool fail = false) : ITranscriptionService {
		public List<string> MimeTypes { get; } = [];

		public Task<string?> TranscribeAsync(byte[] audioData, string mimeType, CancellationToken ct = default) {
			this.MimeTypes.Add(mimeType);
			return fail ? throw new InvalidOperationException("transcription down") : Task.FromResult(text);
		}
	}

	private sealed class FakeChannel : IChannelClient {
		public Dictionary<string, MediaDownload> Files     { get; } = [];
		public HashSet<string>            Failing   { get; } = [];
		public List<string?>       Requested { get; } = [];

		public Task<MediaDownload?> DownloadMediaAsync(
			string messageId, string chatId, string? mediaPath = null, CancellationToken ct = default) {
			this.Requested.Add(mediaPath);
			if (mediaPath is not null && this.Failing.Contains(mediaPath)) throw new HttpRequestException("download failed");

			return Task.FromResult(mediaPath is not null && this.Files.TryGetValue(mediaPath, out MediaDownload? file) ? file : null);
		}

		public Task<string?> SendMessageAsync(string chatId, string message, string? replyToId = null, CancellationToken ct = default) =>
			Task.FromResult<string?>(null);

		public Task SetTypingAsync(string chatId, CancellationToken ct = default) => Task.CompletedTask;
		public Task StopTypingAsync(string chatId, CancellationToken ct = default) => Task.CompletedTask;
		public Task MarkReadAsync(string messageId, string chatId, CancellationToken ct = default) => Task.CompletedTask;
		public Task ReactAsync(string messageId, string chatId, string emoji, CancellationToken ct = default) => Task.CompletedTask;

		public Task<string?> SendFileAsync(
			string chatId, MediaUpload media, string? caption = null, string? replyToId = null, CancellationToken ct = default) =>
			throw new NotSupportedException("File sending is not supported in tests.");
	}
}
