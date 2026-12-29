using System.Net;
using System.Text;
using System.Text.Json;

using Lis.Agent;
using Lis.Channels.Mattermost;
using Lis.Channels.Mattermost.Schemas;
using Lis.Core.Channel;

using Microsoft.Extensions.Logging.Abstractions;

namespace Lis.Tests.Channel;

public class MattermostMessageMapperTests {
	private const string PostWithFiles = """
		{
		  "id": "post1", "channel_id": "chan1", "user_id": "user1", "message": "look at these",
		  "root_id": "", "create_at": 1766500000000,
		  "file_ids": ["f1", "f2", "f3"],
		  "metadata": {
		    "embeds": [{ "type": "opengraph", "url": "https://example.test" }],
		    "files": [
		      { "id": "f1", "name": "a.png", "extension": "png", "size": 10, "mime_type": "image/png", "width": 2, "height": 2 },
		      { "id": "f2", "name": "report.pdf", "extension": "pdf", "size": 20, "mime_type": "application/pdf" },
		      { "id": "f3", "name": "voice.ogg", "extension": "ogg", "size": 30, "mime_type": "audio/ogg" }
		    ]
		  }
		}
		""";

	private static WsPost Parse(string json) => JsonSerializer.Deserialize<WsPost>(json)!;

	// ── metadata.files ───────────────────────────────────────────────

	[Fact]
	public void ReadFileInfos_reads_name_and_mime_type_of_every_file() {
		Dictionary<string, MattermostFileInfo> infos = MattermostMessageMapper.ReadFileInfos(Parse(PostWithFiles).Metadata);

		Assert.Equal(["f1", "f2", "f3"], infos.Keys.Order());
		Assert.Equal("a.png", infos["f1"].Name);
		Assert.Equal("image/png", infos["f1"].MimeType);
		Assert.Equal("application/pdf", infos["f2"].MimeType);
		Assert.Equal("audio/ogg", infos["f3"].MimeType);
	}

	[Theory]
	[InlineData("""{ "id": "p", "file_ids": ["f1"] }""")]
	[InlineData("""{ "id": "p", "file_ids": ["f1"], "metadata": null }""")]
	[InlineData("""{ "id": "p", "file_ids": ["f1"], "metadata": {} }""")]
	[InlineData("""{ "id": "p", "file_ids": ["f1"], "metadata": { "files": null } }""")]
	[InlineData("""{ "id": "p", "file_ids": ["f1"], "metadata": { "files": "unexpected" } }""")]
	[InlineData("""{ "id": "p", "file_ids": ["f1"], "metadata": { "files": [42, { "name": "no-id.png" }] } }""")]
	public void ReadFileInfos_is_empty_when_the_metadata_has_no_usable_files(string postJson) {
		WsPost post = Parse(postJson);

		Assert.Empty(MattermostMessageMapper.ReadFileInfos(post.Metadata));
		Assert.NotNull(post.FileIds);
		Assert.Equal(["f1"], post.FileIds);
	}

	// ── classification ───────────────────────────────────────────────

	[Theory]
	[InlineData("image/png", "image")]
	[InlineData("image/jpeg", "image")]
	[InlineData("IMAGE/WEBP", "image")]
	[InlineData("image/gif; charset=binary", "image")]
	[InlineData("image/svg+xml", "document")]
	[InlineData("image/heic", "document")]
	[InlineData("audio/ogg", "audio")]
	[InlineData("audio/mpeg", "audio")]
	[InlineData("application/ogg", "audio")]
	[InlineData("video/mp4", "video")]
	[InlineData("application/pdf", "document")]
	[InlineData("text/plain", "document")]
	[InlineData("application/octet-stream", "document")]
	[InlineData("", "document")]
	[InlineData(null, "document")]
	public void ClassifyMedia_maps_the_mime_type_to_a_media_kind(string? mimeType, string expected) {
		Assert.Equal(expected, MattermostMessageMapper.ClassifyMedia(mimeType));
	}

	// ── post → IncomingMessage ───────────────────────────────────────

	[Fact]
	public void A_post_with_three_files_becomes_three_media_in_post_order() {
		WsPost post = Parse(PostWithFiles);
		IReadOnlyList<IncomingMedia> media = MattermostMessageMapper.BuildMedia(
			post.FileIds!, MattermostMessageMapper.ReadFileInfos(post.Metadata));

		Assert.Equal(
			[
				new IncomingMedia("image", "f1", "a.png", "image/png"),
				new IncomingMedia("document", "f2", "report.pdf", "application/pdf"),
				new IncomingMedia("audio", "f3", "voice.ogg", "audio/ogg")
			],
			media);
	}

	[Fact]
	public void A_file_without_info_is_kept_as_a_document_with_no_name_and_no_mime_type() {
		IReadOnlyList<IncomingMedia> media = MattermostMessageMapper.BuildMedia(
			["known", "unknown"],
			new Dictionary<string, MattermostFileInfo> {
				["known"] = new() { Id = "known", Name = "", MimeType = "image/jpeg" }
			});

		Assert.Equal(
			[new IncomingMedia("image", "known", null, "image/jpeg"), new IncomingMedia("document", "unknown")],
			media);
	}

	[Fact]
	public void ToIncoming_fills_the_list_and_points_the_single_file_fields_at_the_first_file() {
		WsPost post = Parse(PostWithFiles);
		IReadOnlyList<IncomingMedia> media = MattermostMessageMapper.BuildMedia(
			post.FileIds!, MattermostMessageMapper.ReadFileInfos(post.Metadata));

		IncomingMessage message = MattermostMessageMapper.ToIncoming(
			post, "alfred", isGroup: true, isBotMentioned: true, "lucas", "Town Square", media);

		Assert.Equal("post1", message.ExternalId);
		Assert.Equal("chan1", message.ChatId);
		Assert.Equal("user1", message.SenderId);
		Assert.Equal("lucas", message.SenderName);
		Assert.Equal("look at these", message.Body);
		Assert.Equal("Town Square", message.ChatName);
		Assert.Equal("alfred", message.AgentName);
		Assert.Equal("mattermost", message.Channel);
		Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1766500000000), message.Timestamp);
		Assert.True(message.IsGroup);
		Assert.True(message.IsBotMentioned);
		Assert.False(message.IsFromMe);
		Assert.Null(message.RepliedId);

		Assert.Equal("image", message.MediaType);
		Assert.Equal("f1", message.MediaPath);
		Assert.Equal(3, message.Media.Count);
		Assert.Same(media, message.AllMedia);
	}

	[Fact]
	public void ToIncoming_of_a_text_post_has_no_media() {
		WsPost post = Parse("""{ "id": "p", "channel_id": "c", "user_id": "u", "message": "hi", "root_id": "root9" }""");

		IncomingMessage message = MattermostMessageMapper.ToIncoming(
			post, "alfred", isGroup: false, isBotMentioned: false, null, null,
			MattermostMessageMapper.BuildMedia(post.FileIds ?? [], MattermostMessageMapper.ReadFileInfos(post.Metadata)));

		Assert.Null(message.MediaType);
		Assert.Null(message.MediaPath);
		Assert.Empty(message.Media);
		Assert.Empty(message.AllMedia);
		Assert.Equal("root9", message.RepliedId);
	}

	// ── file info lookup ─────────────────────────────────────────────

	[Fact]
	public async Task FillMissingFileInfos_asks_the_server_only_for_the_ids_it_does_not_have() {
		RouteHandler handler = new(new Dictionary<string, (HttpStatusCode, string)> {
			["/api/v4/files/f2/info"] = (HttpStatusCode.OK, """{ "id": "f2", "name": "b.pdf", "mime_type": "application/pdf" }""")
		});
		Dictionary<string, MattermostFileInfo> infos = new() {
			["f1"] = new() { Id = "f1", Name = "a.png", MimeType = "image/png" }
		};

		await MattermostMessageMapper.FillMissingFileInfosAsync(
			Api(handler), ["f1", "f2"], infos, NullLogger.Instance, CancellationToken.None);

		Assert.Equal(["/api/v4/files/f2/info"], handler.Paths);
		Assert.Equal("b.pdf", infos["f2"].Name);
		Assert.Equal("application/pdf", infos["f2"].MimeType);
		Assert.Equal("a.png", infos["f1"].Name);
	}

	[Fact]
	public async Task FillMissingFileInfos_skips_a_file_whose_lookup_fails_and_goes_on() {
		RouteHandler handler = new(new Dictionary<string, (HttpStatusCode, string)> {
			["/api/v4/files/gone/info"] = (HttpStatusCode.NotFound, """{ "id": "api.file.get_info.app_error" }"""),
			["/api/v4/files/ok/info"]   = (HttpStatusCode.OK, """{ "id": "ok", "name": "c.webp", "mime_type": "image/webp" }""")
		});
		Dictionary<string, MattermostFileInfo> infos = [];

		await MattermostMessageMapper.FillMissingFileInfosAsync(
			Api(handler), ["gone", "ok"], infos, NullLogger.Instance, CancellationToken.None);

		Assert.Equal(["/api/v4/files/gone/info", "/api/v4/files/ok/info"], handler.Paths);
		Assert.Equal(["ok"], infos.Keys);

		Assert.Equal(
			[new IncomingMedia("document", "gone"), new IncomingMedia("image", "ok", "c.webp", "image/webp")],
			MattermostMessageMapper.BuildMedia(["gone", "ok"], infos));
	}

	// ── shared media handling touched by this change ─────────────────

	[Theory]
	[InlineData("application/octet-stream", "image/png", "image/png")]
	[InlineData("APPLICATION/OCTET-STREAM", "audio/ogg", "audio/ogg")]
	[InlineData("", "image/png", "image/png")]
	[InlineData("application/octet-stream", null, "application/octet-stream")]
	[InlineData("application/octet-stream", "", "application/octet-stream")]
	[InlineData("image/jpeg", "image/png", "image/jpeg")]
	[InlineData("audio/ogg", null, "audio/ogg")]
	public void PickMimeType_prefers_the_download_unless_it_is_generic(string downloaded, string? reported, string expected) {
		Assert.Equal(expected, MediaProcessor.PickMimeType(downloaded, reported));
	}

	[Theory]
	[InlineData(null, "<Audio message>", "<Audio message>")]
	[InlineData("", "<Audio message>", "<Audio message>")]
	[InlineData("  ", "<Audio transcript: oi>", "<Audio transcript: oi>")]
	[InlineData("segue o áudio", "<Audio transcript: oi>", "segue o áudio\n<Audio transcript: oi>")]
	public void WithAudioText_keeps_the_text_sent_with_the_audio(string? body, string audioText, string expected) {
		Assert.Equal(expected, ConversationService.WithAudioText(body, audioText));
	}

	// ── Helpers ──────────────────────────────────────────────────────

	private static MattermostApiClient Api(HttpMessageHandler handler) =>
		new(new HttpClient(handler) { BaseAddress = new Uri("https://mattermost.test") });

	private sealed class RouteHandler(Dictionary<string, (HttpStatusCode Status, string Body)> routes) : HttpMessageHandler {
		public List<string> Paths { get; } = [];

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
			string path = request.RequestUri!.AbsolutePath;
			this.Paths.Add(path);

			(HttpStatusCode status, string body) = routes.TryGetValue(path, out (HttpStatusCode, string) route)
				? route
				: (HttpStatusCode.NotFound, "{}");

			return Task.FromResult(new HttpResponseMessage(status) {
				Content = new StringContent(body, Encoding.UTF8, "application/json")
			});
		}
	}
}
