using System.Text;
using System.Text.Json.Nodes;

using Lis.Agent;
using Lis.Persistence;
using Lis.Persistence.Entities;
using Lis.Providers.OpenAi.Codex;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

using ChatMessage = Microsoft.Extensions.AI.ChatMessage;
using SkTextContent = Microsoft.SemanticKernel.TextContent;

namespace Lis.Tests.Conversation;

#pragma warning disable SKEXP0001 // BinaryContent

public class MessageMediaContextTests {
	private static readonly DateTimeOffset Now = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
	private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7 fake");

	private readonly ContextWindowBuilder _builder = new();

	// ── What the model receives ──────────────────────────────────────

	[Fact]
	public void Every_image_of_the_message_is_sent_in_file_order_after_the_text() {
		MessageEntity message = Message(id: 7, body: "compare");
		message.Media = [
			Row(2, "image", "image/webp", null, [3]),
			Row(0, "image", "image/png", "a.png", [1]),
			Row(1, "image", "image/jpeg", "b.jpg", [2])
		];

		ChatMessageContent sent = this.Single(message);

		Assert.Equal(AuthorRole.User, sent.Role);
		Assert.Equal(4, sent.Items.Count);
		Assert.Equal("[7] Ana: compare", Assert.IsType<SkTextContent>(sent.Items[0]).Text);
		Assert.Equal("[7] Ana: compare", sent.Content);

		List<ImageContent> images = sent.Items.OfType<ImageContent>().ToList();
		Assert.Equal(["image/png", "image/jpeg", "image/webp"], images.Select(i => i.MimeType));
		Assert.Equal([1, 2, 3], images.Select(i => i.Data!.Value.ToArray()[0]));
	}

	[Fact]
	public void A_message_stored_before_the_table_still_sends_its_single_image() {
		MessageEntity message = Message(id: 7, body: null, mediaType: "sticker");
		message.MediaData = [9];
		message.MediaMimeType = "image/webp";

		ChatMessageContent sent = this.Single(message);

		Assert.Equal("[7] Ana: [image]", sent.Content);
		ImageContent image = Assert.Single(sent.Items.OfType<ImageContent>());
		Assert.Equal("image/webp", image.MimeType);
		Assert.Equal([9], image.Data!.Value.ToArray());
	}

	[Fact]
	public void The_first_file_is_not_sent_twice_when_it_is_in_the_columns_and_in_the_table() {
		MessageEntity message = Message(id: 7, body: "look");
		message.MediaData = [1];
		message.MediaMimeType = "image/png";
		message.Media = [Row(0, "image", "image/png", null, [1])];

		ChatMessageContent sent = this.Single(message);

		Assert.Single(sent.Items.OfType<ImageContent>());
	}

	[Fact]
	public void An_old_message_whose_file_is_not_an_image_stays_as_plain_text() {
		MessageEntity message = Message(id: 7, body: "the report", mediaType: "document");
		message.MediaData = Pdf;
		message.MediaMimeType = "application/pdf";

		ChatMessageContent sent = this.Single(message);

		Assert.Equal("[7] Ana: the report", sent.Content);
		Assert.Empty(sent.Items.OfType<BinaryContent>());
	}

	[Fact]
	public void A_pdf_is_sent_as_a_binary_item_and_named_in_the_text() {
		MessageEntity message = Message(id: 7, body: "read this", mediaType: "document");
		message.Media = [Row(0, "document", "application/pdf", "contrato.pdf", Pdf)];

		ChatMessageContent sent = this.Single(message);

		Assert.Equal("[7] Ana: read this\n\n[attached PDF: contrato.pdf]", sent.Content);
		BinaryContent pdf = Assert.Single(sent.Items.OfType<BinaryContent>());
		Assert.IsNotType<ImageContent>(pdf);
		Assert.Equal("application/pdf", pdf.MimeType);
		Assert.Equal(Pdf, pdf.Data!.Value.ToArray());
	}

	[Fact]
	public void A_pdf_whose_download_only_said_octet_stream_is_recognised_by_its_name() {
		MessageEntity message = Message(id: 7, body: null, mediaType: "document");
		message.Media = [Row(0, "document", "application/octet-stream", "Contrato.PDF", Pdf)];

		ChatMessageContent sent = this.Single(message);

		Assert.Equal("application/pdf", Assert.Single(sent.Items.OfType<BinaryContent>()).MimeType);
		Assert.StartsWith("[7] Ana: [file]", sent.Content, StringComparison.Ordinal);
	}

	[Fact]
	public void A_file_that_claims_to_be_a_pdf_but_does_not_start_like_one_is_only_named() {
		MessageEntity message = Message(id: 7, body: "read this", mediaType: "document");
		message.Media = [Row(0, "document", "application/pdf", "x.pdf", [1, 2, 3])];

		ChatMessageContent sent = this.Single(message);

		Assert.Empty(sent.Items.OfType<BinaryContent>());
		Assert.Equal("[7] Ana: read this\n\n[file: x.pdf (application/pdf), content not shown to the model]", sent.Content);
	}

	[Theory]
	[InlineData("text/plain", "notas.txt")]
	[InlineData("text/csv; charset=utf-8", "dados.csv")]
	[InlineData("application/json", "cfg.json")]
	[InlineData("application/octet-stream", "LEIAME.md")]
	public void A_text_attachment_goes_into_the_text_of_the_message(string mimeType, string fileName) {
		MessageEntity message = Message(id: 7, body: "segue", mediaType: "document");
		message.Media = [Row(0, "document", mimeType, fileName, Encoding.UTF8.GetBytes("\uFEFFlinha 1\nação"))];

		ChatMessageContent sent = this.Single(message);

		Assert.Empty(sent.Items.OfType<BinaryContent>());
		Assert.StartsWith($"[7] Ana: segue\n\n[file: {fileName} (", sent.Content, StringComparison.Ordinal);
		Assert.EndsWith(")]\nlinha 1\nação\n[end of file]", sent.Content, StringComparison.Ordinal);
	}

	[Fact]
	public void A_text_attachment_with_binary_content_is_only_named() {
		MessageEntity message = Message(id: 7, body: null, mediaType: "document");
		message.Media = [Row(0, "document", "text/plain", "x.txt", [65, 0, 66])];

		ChatMessageContent sent = this.Single(message);

		Assert.Equal("[7] Ana: [file]\n\n[file: x.txt (text/plain), content not shown to the model]", sent.Content);
	}

	[Fact]
	public void Attachment_text_is_cut_at_the_limit_of_the_message() {
		int limit = MessageMediaContent.MaxAttachmentTextChars;
		byte[] big = Encoding.ASCII.GetBytes(new string('a', limit + 5));
		MessageEntity message = Message(id: 7, body: "big", mediaType: "document");
		message.Media = [
			Row(0, "document", "text/plain", "a.txt", big),
			Row(1, "document", "text/plain", "b.txt", Encoding.ASCII.GetBytes("zzz"))
		];

		string sent = this.Single(message).Content!;

		Assert.Contains($"[end of file: cut, first {limit} of {limit + 5} characters shown]", sent, StringComparison.Ordinal);
		Assert.Contains("[file: b.txt (text/plain), not shown: the attachment text limit of the message was reached]", sent, StringComparison.Ordinal);
		Assert.DoesNotContain("zzz", sent, StringComparison.Ordinal);
		Assert.Contains(new string('a', limit) + "\n[end of file: cut", sent, StringComparison.Ordinal);
		Assert.DoesNotContain(new string('a', limit + 1), sent, StringComparison.Ordinal);
	}

	[Fact]
	public void Any_other_file_becomes_one_line_with_its_name_and_type() {
		string docx = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
		MessageEntity message = Message(id: 7, body: "files", mediaType: "document");
		message.Media = [
			Row(0, "document", docx, "ata.docx", [1]),
			Row(1, "video", "video/mp4", null, [2])
		];

		ChatMessageContent sent = this.Single(message);

		Assert.Empty(sent.Items.OfType<BinaryContent>());
		Assert.Equal(
			$"[7] Ana: files\n\n[file: ata.docx ({docx}), content not shown to the model]"
			+ "\n\n[file: unnamed (video/mp4), content not shown to the model]",
			sent.Content);
	}

	[Fact]
	public void Audio_is_not_sent_because_its_transcript_is_already_the_body() {
		MessageEntity message = Message(id: 7, body: "<Audio transcript: oi>", mediaType: "audio");
		message.MediaData = [1];
		message.MediaMimeType = "audio/ogg";
		message.Media = [Row(0, "audio", "audio/ogg", null, [1])];

		ChatMessageContent sent = this.Single(message);

		Assert.Equal("[7] Ana: <Audio transcript: oi>", sent.Content);
		Assert.Empty(sent.Items.OfType<BinaryContent>());
	}

	[Fact]
	public void Images_a_pdf_and_a_text_file_can_come_in_the_same_message() {
		MessageEntity message = Message(id: 7, body: "tudo");
		message.Media = [
			Row(0, "image", "image/png", "a.png", [1]),
			Row(1, "document", "application/pdf", "b.pdf", Pdf),
			Row(2, "document", "text/plain", "c.txt", Encoding.ASCII.GetBytes("hello")),
			Row(3, "image", "image/jpeg", "d.jpg", [4])
		];

		ChatMessageContent sent = this.Single(message);

		Assert.Equal("[7] Ana: tudo\n\n[attached PDF: b.pdf]\n\n[file: c.txt (text/plain)]\nhello\n[end of file]", sent.Content);
		Assert.Equal(
			["image/png", "application/pdf", "image/jpeg"],
			sent.Items.OfType<BinaryContent>().Select(b => b.MimeType));
	}

	// ── Loading the rows ─────────────────────────────────────────────

	[Fact]
	public async Task LoadForSessionAsync_fills_the_files_of_the_messages_already_loaded() {
		DbContextOptions<LisDbContext> options = new DbContextOptionsBuilder<LisDbContext>()
			.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
			.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
			.Options;

		await using (LisDbContext db = new TestDbContext(options)) {
			MessageEntity mine = Message(id: 0, body: "a", sessionId: 1);
			MessageEntity other = Message(id: 0, body: "b", sessionId: 2);
			db.Messages.AddRange(mine, other);
			await db.SaveChangesAsync();

			db.MessageMedia.AddRange(
				Row(0, "image", "image/png", null, [1], mine.Id),
				Row(1, "audio", "audio/ogg", null, [2], mine.Id),
				Row(2, "document", "application/pdf", "b.pdf", Pdf, mine.Id),
				Row(0, "image", "image/png", null, [3], other.Id));
			await db.SaveChangesAsync();
		}

		await using (LisDbContext db = new TestDbContext(options)) {
			List<MessageEntity> messages = await db.Messages.Where(m => m.SessionId == 1).ToListAsync();
			Assert.Empty(Assert.Single(messages).Media);

			await MessageMediaContent.LoadForSessionAsync(db, 1, CancellationToken.None);

			Assert.Equal([0, 2], messages[0].Media.OrderBy(m => m.Position).Select(m => m.Position));
			Assert.Equal(2, db.ChangeTracker.Entries<MessageMediaEntity>().Count());

			ChatMessageContent sent = this._builder.Build("System", messages)[1];
			Assert.Equal(["image/png", "application/pdf"], sent.Items.OfType<BinaryContent>().Select(b => b.MimeType));
		}
	}

	// ── Token counting and the Codex path ────────────────────────────

	[Fact]
	public void Token_counting_json_carries_images_and_pdfs() {
		MessageEntity message = Message(id: 7, body: "tudo");
		message.Media = [
			Row(0, "image", "image/png", null, [1]),
			Row(1, "document", "application/pdf", "b.pdf", Pdf)
		];
		ChatHistory history = this._builder.Build("System", [message]);

		JsonNode root = JsonNode.Parse(ChatHistorySerializer.ToAnthropicJson(history, "model-x"))!;
		JsonArray blocks = root["messages"]![0]!["content"]!.AsArray();

		Assert.Equal(["text", "image", "document"], blocks.Select(b => b!["type"]!.GetValue<string>()));
		Assert.Equal("image/png", blocks[1]!["source"]!["media_type"]!.GetValue<string>());
		Assert.Equal("application/pdf", blocks[2]!["source"]!["media_type"]!.GetValue<string>());
		Assert.Equal(Convert.ToBase64String(Pdf), blocks[2]!["source"]!["data"]!.GetValue<string>());
	}

	[Fact]
	public void Codex_sends_images_and_only_mentions_a_pdf() {
		List<ChatMessage> messages = [
			new(ChatRole.User, [
				new Microsoft.Extensions.AI.TextContent("tudo"),
				new DataContent(new byte[] { 1 }, "image/png"),
				new DataContent(Pdf, "application/pdf")
			])
		];

		(_, JsonArray input) = CodexMessageConverter.ConvertToResponsesApi(messages);
		JsonArray parts = input[0]!["content"]!.AsArray();

		Assert.Equal(["input_text", "input_image", "input_text"], parts.Select(p => p!["type"]!.GetValue<string>()));
		Assert.StartsWith("data:image/png;base64,", parts[1]!["image_url"]!.GetValue<string>(), StringComparison.Ordinal);
		Assert.Equal(
			"[attached file of type application/pdf was not sent to the model]",
			parts[2]!["text"]!.GetValue<string>());
	}

	// ── Helpers ──────────────────────────────────────────────────────

	private ChatMessageContent Single(MessageEntity message) {
		ChatHistory history = this._builder.Build("System", [message]);
		Assert.Equal(2, history.Count);
		return history[1];
	}

	private static MessageEntity Message(long id, string? body, string? mediaType = "image", long sessionId = 1) => new() {
		Id = id,
		ChatId = 1,
		SessionId = sessionId,
		SenderId = "sender-1",
		SenderName = "Ana",
		Body = body,
		MediaType = mediaType,
		Timestamp = Now,
		CreatedAt = Now
	};

	private static MessageMediaEntity Row(
		int position, string type, string mimeType, string? fileName, byte[] data, long messageId = 7) => new() {
		MessageId = messageId,
		Position = position,
		MediaType = type,
		MimeType = mimeType,
		FileName = fileName,
		Data = data,
		CreatedAt = Now
	};

	private sealed class TestDbContext(DbContextOptions<LisDbContext> options) : LisDbContext(options) {
		protected override void OnModelCreating(ModelBuilder modelBuilder) {
			base.OnModelCreating(modelBuilder);
			modelBuilder.Entity<MemoryEntity>().Ignore(e => e.Embedding);
			modelBuilder.Entity<SessionEntity>().Ignore(e => e.SummaryEmbedding);
		}
	}
}
