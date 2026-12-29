using Lis.Agent;
using Lis.Persistence;
using Lis.Persistence.Entities;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Lis.Tests.Conversation;

public class MessageMediaWriteTests {
	private static readonly DateTimeOffset Now = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);

	private readonly DbContextOptions<LisDbContext> _options = new DbContextOptionsBuilder<LisDbContext>()
		.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
		.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
		.Options;

	// ── ApplyMedia ───────────────────────────────────────────────────

	[Fact]
	public void Every_file_becomes_a_row_and_the_first_one_also_fills_the_message_columns() {
		MessageEntity message = Message(id: 7, body: "look");

		List<MessageMediaEntity> rows = ConversationService.ApplyMedia(message, [
			new ProcessedMedia(0, "image", [1], "image/png", "a.png", null),
			new ProcessedMedia(1, "document", [2, 2], "application/pdf", "b.pdf", null),
			new ProcessedMedia(2, "image", [3], "image/webp", null, null)
		], Now);

		Assert.Equal(3, rows.Count);
		Assert.All(rows, r => Assert.Equal(7, r.MessageId));
		Assert.All(rows, r => Assert.Equal(Now, r.CreatedAt));
		Assert.Equal([0, 1, 2], rows.Select(r => r.Position));
		Assert.Equal(["image", "document", "image"], rows.Select(r => r.MediaType));
		Assert.Equal(["image/png", "application/pdf", "image/webp"], rows.Select(r => r.MimeType));
		Assert.Equal(["a.png", "b.pdf", null], rows.Select(r => r.FileName));
		Assert.Equal([2, 2], rows[1].Data);

		Assert.Equal([1], message.MediaData);
		Assert.Equal("image/png", message.MediaMimeType);
		Assert.Equal("look", message.Body);
	}

	[Fact]
	public void When_the_first_file_was_not_downloaded_the_message_columns_stay_empty() {
		MessageEntity message = Message(id: 7);

		List<MessageMediaEntity> rows = ConversationService.ApplyMedia(
			message, [new ProcessedMedia(1, "document", [2], "application/pdf", "b.pdf", null)], Now);

		Assert.Equal(1, Assert.Single(rows).Position);
		Assert.Null(message.MediaData);
		Assert.Null(message.MediaMimeType);
	}

	[Fact]
	public void Audio_files_add_their_transcript_or_a_marker_to_the_body_in_file_order() {
		MessageEntity message = Message(id: 7, body: "segue");

		ConversationService.ApplyMedia(message, [
			new ProcessedMedia(0, "image", [1], "image/png", null, null),
			new ProcessedMedia(1, "audio", [2], "audio/ogg", null, "primeiro"),
			new ProcessedMedia(2, "audio", [3], "audio/ogg", null, null)
		], Now);

		Assert.Equal("segue\n<Audio transcript: primeiro>\n<Audio message>", message.Body);
	}

	[Fact]
	public void An_audio_only_message_gets_the_transcript_as_its_body() {
		MessageEntity message = Message(id: 7);

		ConversationService.ApplyMedia(message, [new ProcessedMedia(0, "ptt", [2], "audio/ogg", null, "oi")], Now);

		Assert.Equal("<Audio transcript: oi>", message.Body);
		Assert.Equal("audio/ogg", message.MediaMimeType);
	}

	[Fact]
	public void Values_longer_than_their_columns_are_fitted_instead_of_failing_the_save() {
		string docx     = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
		string tooLong  = "application/" + new string('x', 130);
		string longName = new string('n', 300) + ".docx";
		MessageEntity message = Message(id: 7);

		List<MessageMediaEntity> rows = ConversationService.ApplyMedia(message, [
			new ProcessedMedia(0, "document", [1], docx, longName, null),
			new ProcessedMedia(1, "document", [2], tooLong, null, null)
		], Now);

		Assert.True(docx.Length is > 64 and <= 128);
		Assert.Equal(docx, rows[0].MimeType);
		Assert.Equal("application/octet-stream", message.MediaMimeType);
		Assert.Equal("application/octet-stream", rows[1].MimeType);
		Assert.Equal(256, rows[0].FileName!.Length);
	}

	// ── through the context ──────────────────────────────────────────

	[Fact]
	public void The_rows_are_saved_with_the_message() {
		long messageId;
		using (LisDbContext db = new TestDbContext(this._options)) {
			MessageEntity message = Message(id: 0);
			db.Messages.Add(message);
			db.SaveChanges();
			messageId = message.Id;

			db.MessageMedia.AddRange(ConversationService.ApplyMedia(message, [
				new ProcessedMedia(0, "image", [1], "image/png", "a.png", null),
				new ProcessedMedia(1, "document", [2], "application/pdf", "b.pdf", null)
			], Now));
			db.SaveChanges();
		}

		using (LisDbContext db = new TestDbContext(this._options)) {
			MessageEntity loaded = db.Messages.Include(m => m.Media).Single(m => m.Id == messageId);

			Assert.Equal(["a.png", "b.pdf"], loaded.Media.OrderBy(m => m.Position).Select(m => m.FileName));
			Assert.Equal([1], loaded.MediaData);
		}
	}

	[Fact]
	public void DiscardPendingMedia_leaves_nothing_of_a_failed_save_for_the_next_one() {
		using LisDbContext db = new TestDbContext(this._options);
		MessageEntity message = Message(id: 0, body: "original");
		MessageEntity other   = Message(id: 0, body: "other");
		db.Messages.AddRange(message, other);
		db.SaveChanges();

		db.MessageMedia.AddRange(ConversationService.ApplyMedia(
			message, [new ProcessedMedia(0, "audio", [1], "audio/ogg", null, "oi")], Now));
		other.Body = "edited";

		ConversationService.DiscardPendingMedia(db, message.Id);

		Assert.Empty(db.ChangeTracker.Entries<MessageMediaEntity>());
		Assert.Equal(EntityState.Unchanged, db.Entry(message).State);
		Assert.Equal("original", message.Body);
		Assert.Null(message.MediaData);
		Assert.Null(message.MediaMimeType);

		// A pending change to another message is not this method's to drop.
		Assert.Equal(EntityState.Modified, db.Entry(other).State);

		db.SaveChanges();
		Assert.Empty(db.MessageMedia);
		Assert.Equal("edited", db.Messages.Single(m => m.Id == other.Id).Body);
	}

	// ── Helpers ──────────────────────────────────────────────────────

	private static MessageEntity Message(long id, string? body = null) => new() {
		Id        = id,
		ChatId    = 1,
		SessionId = 1,
		SenderId  = "sender-1",
		Body      = body,
		MediaType = "image",
		Timestamp = Now,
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
