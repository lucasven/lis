namespace Lis.Core.Channel;

public sealed class IncomingMessage {
	public required string ExternalId { get; init; }
	public required string ChatId { get; init; }
	public required string SenderId { get; init; }
	public string? SenderName { get; init; }
	public DateTimeOffset Timestamp { get; init; }
	public bool IsFromMe { get; init; }
	public bool IsGroup { get; init; }
	public string? Body { get; init; }
	public string? RepliedId { get; init; }
	public string? RepliedContent { get; init; }
	public bool IsBotMentioned { get; set; }
	public string? ChatName { get; set; }
	public string? ChatTopic { get; set; }
	public string? MediaType { get; init; }
	public string? MediaCaption { get; init; }
	public string? MediaPath { get; init; }

	/// <summary>
	/// Files of the message, for channels that can deliver more than one per message.
	/// Channels that only know a single file keep using <see cref="MediaType"/> and
	/// <see cref="MediaPath"/> and leave this empty.
	/// </summary>
	public IReadOnlyList<IncomingMedia> Media { get; init; } = [];

	/// <summary>
	/// Every file of the message as one list: <see cref="Media"/> when the channel filled it,
	/// otherwise the single file described by <see cref="MediaType"/> and <see cref="MediaPath"/>.
	/// </summary>
	public IReadOnlyList<IncomingMedia> AllMedia {
		get {
			if (this.Media.Count > 0) return this.Media;
			if (this.MediaType is null) return [];
			return [new IncomingMedia(this.MediaType, this.MediaPath)];
		}
	}

	/// <summary>Channel this message came from (e.g. "whatsapp", "telegram", "discord", "mattermost").</summary>
	public required string Channel { get; init; }

	/// <summary>Hint for agent assignment on new chats (e.g., from multi-bot Mattermost).</summary>
	public string? AgentName { get; init; }

	/// <summary>Set after ingestion — the DB-generated primary key.</summary>
	public long DbId { get; set; }
}
