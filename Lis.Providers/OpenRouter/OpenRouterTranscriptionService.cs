using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

using Lis.Core.Channel;
using Lis.Core.Util;

namespace Lis.Providers.OpenRouter;

/// <summary>
/// Speech-to-text through OpenRouter's <c>/audio/transcriptions</c> endpoint (JSON body with
/// base64 audio). Independent from the chat provider: the agent can stay on any provider.
/// </summary>
public sealed class OpenRouterTranscriptionService(HttpClient http, OpenRouterOptions options) : ITranscriptionService {
	private const int MaxErrorChars = 300;

	[Trace("OpenRouterTranscriptionService > TranscribeAsync")]
	public async Task<string?> TranscribeAsync(byte[] audioData, string mimeType, CancellationToken ct = default) {
		if (audioData.Length == 0) return null;

		string format = ResolveFormat(audioData, mimeType)
		                ?? throw new NotSupportedException($"Unrecognized audio format (mime type '{mimeType}')");

		JsonObject body = new() {
			["model"] = options.TranscriptionModel,
			["input_audio"] = new JsonObject {
				["data"]   = Convert.ToBase64String(audioData),
				["format"] = format
			}
		};
		if (options.TranscriptionLanguage is { Length: > 0 } language) body["language"] = language;

		using HttpRequestMessage request = new(HttpMethod.Post, $"{options.BaseUrl.TrimEnd('/')}/audio/transcriptions");
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey);
		request.Content               = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

		using HttpResponseMessage response = await http.SendAsync(request, ct);
		string payload = await response.Content.ReadAsStringAsync(ct);

		if (!response.IsSuccessStatusCode) {
			string detail = payload.Length > MaxErrorChars ? payload[..MaxErrorChars] : payload;
			throw new HttpRequestException(
				$"OpenRouter transcription failed ({(int)response.StatusCode}): {detail}", null, response.StatusCode);
		}

		string? text = JsonNode.Parse(payload)?["text"]?.GetValue<string>().Trim();
		return string.IsNullOrWhiteSpace(text) ? null : text;
	}

	/// <summary>
	/// Maps the download's MIME type to the <c>format</c> the endpoint expects. Channels report
	/// <c>application/octet-stream</c> when they can't tell (Mattermost always does), so the
	/// container signature is checked when the MIME type is not conclusive.
	/// </summary>
	internal static string? ResolveFormat(ReadOnlySpan<byte> data, string? mimeType) {
		string mime = (mimeType ?? "").Split(';')[0].Trim().ToLowerInvariant();

		string? fromMime = mime switch {
			"audio/ogg" or "audio/opus" or "application/ogg" => "ogg",
			"audio/mpeg" or "audio/mp3"                      => "mp3",
			"audio/mp4" or "audio/m4a" or "audio/x-m4a"      => "m4a",
			"audio/wav" or "audio/x-wav" or "audio/wave"     => "wav",
			"audio/webm"                                     => "webm",
			"audio/flac" or "audio/x-flac"                   => "flac",
			"audio/aac"                                      => "aac",
			_                                                => null
		};
		if (fromMime is not null) return fromMime;

		if (data.StartsWith("OggS"u8)) return "ogg";
		if (data.StartsWith("fLaC"u8)) return "flac";
		if (data.StartsWith("ID3"u8)) return "mp3";
		if (data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..12].SequenceEqual("WAVE"u8)) return "wav";
		if (data.Length >= 8 && data[4..8].SequenceEqual("ftyp"u8)) return "m4a";
		if (data.StartsWith(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 })) return "webm";

		return null;
	}
}
