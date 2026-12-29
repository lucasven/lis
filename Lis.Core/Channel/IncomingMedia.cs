namespace Lis.Core.Channel;

/// <summary>
/// One file of an incoming message, as reported by the channel before it is downloaded.
/// </summary>
/// <param name="Type">Kind of media (e.g. "image", "audio", "document").</param>
/// <param name="Path">Channel-specific handle passed to <see cref="IChannelClient.DownloadMediaAsync"/>.</param>
/// <param name="FileName">Original file name, when the channel knows it.</param>
/// <param name="MimeType">MIME type, when the channel knows it before the download.</param>
public sealed record IncomingMedia(string Type, string? Path, string? FileName = null, string? MimeType = null);
