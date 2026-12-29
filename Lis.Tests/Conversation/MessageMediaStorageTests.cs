using Lis.Core.Channel;
using Lis.Persistence;
using Lis.Persistence.Entities;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Lis.Tests.Conversation;

public class MessageMediaStorageTests {
	private readonly DbContextOptions<LisDbContext> _options = new DbContextOptionsBuilder<LisDbContext>()
		.UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
		.ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
		.Options;

	// ── IncomingMessage.AllMedia ─────────────────────────────────────

	[Fact]
	public void AllMedia_is_empty_for_a_text_message() {
		IncomingMessage message = Incoming();

		Assert.Empty(message.Media);
		Assert.Empty(message.AllMedia);
	}

	[Fact]
	public void AllMedia_wraps_the_single_file_of_channels_that_send_one() {
		IncomingMessage message = Incoming(mediaType: "image", mediaPath: "file-1");

		IncomingMedia media = Assert.Single(message.AllMedia);
		Assert.Equal("image", media.Type);
		Assert.Equal("file-1", media.Path);
		Assert.Null(media.FileName);
		Assert.Null(media.MimeType);
	}

	[Fact]
	public void AllMedia_uses_the_list_when_the_channel_filled_it() {
		IncomingMedia[] files = [
			new("image", "a", "a.png", "image/png"),
			new("document", "b", "b.pdf", "application/pdf")
		];
		IncomingMessage message = Incoming(mediaType: "image", mediaPath: "a", media: files);

		Assert.Equal(files, message.AllMedia);
	}

	// ── message_media ────────────────────────────────────────────────

	[Fact]
	public void A_message_keeps_several_files_and_their_order() {
		long messageId;
		using (LisDbContext db = new TestDbContext(this._options)) {
			MessageEntity message = Message();
			message.Media.Add(Media(position: 2, "document", "application/pdf", "c.pdf", [3]));
			message.Media.Add(Media(position: 0, "image", "image/png", "a.png", [1]));
			message.Media.Add(Media(position: 1, "image", "image/jpeg", null, [2, 2]));
			db.Messages.Add(message);
			db.SaveChanges();
			messageId = message.Id;
		}

		using (LisDbContext db = new TestDbContext(this._options)) {
			MessageEntity loaded = db.Messages.Include(m => m.Media).Single(m => m.Id == messageId);
			List<MessageMediaEntity> files = loaded.Media.OrderBy(m => m.Position).ToList();

			Assert.Equal(3, files.Count);
			Assert.Equal(["image", "image", "document"], files.Select(f => f.MediaType));
			Assert.Equal(["image/png", "image/jpeg", "application/pdf"], files.Select(f => f.MimeType));
			Assert.Equal(["a.png", null, "c.pdf"], files.Select(f => f.FileName));
			Assert.Equal([2, 2], files[1].Data);
			Assert.All(files, f => Assert.Equal(messageId, f.MessageId));
		}
	}

	[Fact]
	public void A_message_stored_with_the_old_columns_has_no_media_rows() {
		long messageId;
		using (LisDbContext db = new TestDbContext(this._options)) {
			MessageEntity message = Message();
			message.MediaType     = "image";
			message.MediaMimeType = "image/jpeg";
			message.MediaData     = [9];
			db.Messages.Add(message);
			db.SaveChanges();
			messageId = message.Id;
		}

		using (LisDbContext db = new TestDbContext(this._options)) {
			MessageEntity loaded = db.Messages.Include(m => m.Media).Single(m => m.Id == messageId);

			Assert.Empty(loaded.Media);
			Assert.Equal([9], loaded.MediaData);
		}
	}

	[Fact]
	public void Media_rows_are_deleted_with_their_message_and_positions_are_unique_per_message() {
		using LisDbContext db = new TestDbContext(this._options);
		IEntityType entity = db.Model.FindEntityType(typeof(MessageMediaEntity))!;

		IForeignKey toMessage = Assert.Single(entity.GetForeignKeys());
		Assert.Equal(typeof(MessageEntity), toMessage.PrincipalEntityType.ClrType);
		Assert.Equal(DeleteBehavior.Cascade, toMessage.DeleteBehavior);
		Assert.True(toMessage.IsRequired);

		IIndex index = Assert.Single(entity.GetIndexes());
		Assert.True(index.IsUnique);
		Assert.Equal(
			[nameof(MessageMediaEntity.MessageId), nameof(MessageMediaEntity.Position)],
			index.Properties.Select(p => p.Name));
	}

	// ── Helpers ──────────────────────────────────────────────────────

	private static IncomingMessage Incoming(
		string? mediaType = null, string? mediaPath = null, IReadOnlyList<IncomingMedia>? media = null) => new() {
		ExternalId = "ext-1",
		ChatId     = "chat-1",
		SenderId   = "sender-1",
		Channel    = "mattermost",
		MediaType  = mediaType,
		MediaPath  = mediaPath,
		Media      = media ?? []
	};

	private static MessageEntity Message() => new() {
		ChatId    = 1,
		SessionId = 1,
		SenderId  = "sender-1",
		Timestamp = DateTimeOffset.UtcNow,
		CreatedAt = DateTimeOffset.UtcNow
	};

	private static MessageMediaEntity Media(int position, string type, string mimeType, string? fileName, byte[] data) => new() {
		Position  = position,
		MediaType = type,
		MimeType  = mimeType,
		FileName  = fileName,
		Data      = data,
		CreatedAt = DateTimeOffset.UtcNow
	};

	private sealed class TestDbContext(DbContextOptions<LisDbContext> options) : LisDbContext(options) {
		protected override void OnModelCreating(ModelBuilder modelBuilder) {
			base.OnModelCreating(modelBuilder);
			modelBuilder.Entity<MemoryEntity>().Ignore(e => e.Embedding);
			modelBuilder.Entity<SessionEntity>().Ignore(e => e.SummaryEmbedding);
		}
	}
}
