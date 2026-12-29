using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Lis.Persistence.Entities;

/// <summary>
/// One file attached to a message. A message can have several, ordered by <see cref="Position"/>.
/// Messages stored before this table existed keep their single file in the <c>media_*</c>
/// columns of <c>message</c> and have no rows here.
/// </summary>
[Table("message_media")]
public sealed class MessageMediaEntity {
	[Key]
	[Column("id")]
	[JsonPropertyName("id")]
	public long Id { get; set; }

	[Column("message_id")]
	[JsonPropertyName("message_id")]
	public long MessageId { get; set; }

	/// <summary>Zero-based order of the file inside the message.</summary>
	[Column("position")]
	[JsonPropertyName("position")]
	public int Position { get; set; }

	/// <summary>Kind of media (e.g. "image", "audio", "document").</summary>
	[Required]
	[MaxLength(32)]
	[Column("media_type", TypeName = "varchar(32)")]
	[JsonPropertyName("media_type")]
	public required string MediaType { get; set; }

	[Required]
	[MaxLength(128)]
	[Column("mime_type", TypeName = "varchar(128)")]
	[JsonPropertyName("mime_type")]
	public required string MimeType { get; set; }

	[MaxLength(256)]
	[Column("file_name", TypeName = "varchar(256)")]
	[JsonPropertyName("file_name")]
	public string? FileName { get; set; }

	[Required]
	[Column("data")]
	[JsonIgnore]
	public required byte[] Data { get; set; }

	[Column("created_at")]
	[JsonPropertyName("created_at")]
	public DateTimeOffset CreatedAt { get; set; }

	public MessageEntity Message { get; set; } = null!;
}

public class MessageMediaEntityConfiguration : IEntityTypeConfiguration<MessageMediaEntity> {
	public void Configure(EntityTypeBuilder<MessageMediaEntity> builder) {
		builder.HasIndex(e => new { e.MessageId, e.Position })
			   .IsUnique();

		builder.HasOne(e => e.Message)
			   .WithMany(m => m.Media)
			   .HasForeignKey(e => e.MessageId)
			   .OnDelete(DeleteBehavior.Cascade);
	}
}
