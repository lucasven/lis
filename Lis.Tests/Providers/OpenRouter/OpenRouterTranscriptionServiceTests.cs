using System.Net;
using System.Text;
using System.Text.Json.Nodes;

using Lis.Providers.OpenRouter;

namespace Lis.Tests.Providers.OpenRouter;

public sealed class OpenRouterTranscriptionServiceTests {
	private static readonly byte[] OggBytes = [.. "OggS"u8, 0, 2, 0, 0, 0, 0, 0, 0];

	private sealed class StubHandler(HttpStatusCode status, string responseBody) : HttpMessageHandler {
		public int     Calls;
		public string? Url;
		public string? AuthScheme;
		public string? AuthParameter;
		public string? Body;

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) {
			this.Calls++;
			this.Url           = request.RequestUri?.ToString();
			this.AuthScheme    = request.Headers.Authorization?.Scheme;
			this.AuthParameter = request.Headers.Authorization?.Parameter;
			this.Body          = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);

			return new HttpResponseMessage(status) {
				Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
			};
		}
	}

	private static (OpenRouterTranscriptionService Service, StubHandler Handler) Build(
		string         responseBody,
		HttpStatusCode status   = HttpStatusCode.OK,
		string?        language = null,
		string         baseUrl  = "https://openrouter.test/api/v1") {

		StubHandler handler = new(status, responseBody);
		OpenRouterOptions options = new() {
			ApiKey                = "sk-or-test",
			BaseUrl               = baseUrl,
			TranscriptionModel    = "vendor/stt-model",
			TranscriptionLanguage = language
		};

		return (new OpenRouterTranscriptionService(new HttpClient(handler), options), handler);
	}

	[Fact]
	public async Task Sends_base64_audio_with_model_and_format_and_returns_trimmed_text() {
		(OpenRouterTranscriptionService service, StubHandler handler) =
			Build("""{"text":" ola mundo ","usage":{"seconds":1.2,"cost":0.00001}}""");

		string? text = await service.TranscribeAsync(OggBytes, "audio/ogg");

		Assert.Equal("ola mundo", text);
		Assert.Equal("https://openrouter.test/api/v1/audio/transcriptions", handler.Url);
		Assert.Equal("Bearer", handler.AuthScheme);
		Assert.Equal("sk-or-test", handler.AuthParameter);

		JsonNode body = JsonNode.Parse(handler.Body!)!;
		Assert.Equal("vendor/stt-model", body["model"]!.GetValue<string>());
		Assert.Equal("ogg", body["input_audio"]!["format"]!.GetValue<string>());
		Assert.Equal(Convert.ToBase64String(OggBytes), body["input_audio"]!["data"]!.GetValue<string>());
		Assert.Null(body["language"]);
	}

	[Fact]
	public async Task Sends_language_hint_when_configured() {
		(OpenRouterTranscriptionService service, StubHandler handler) = Build("""{"text":"oi"}""", language: "pt");

		await service.TranscribeAsync(OggBytes, "audio/ogg");

		Assert.Equal("pt", JsonNode.Parse(handler.Body!)!["language"]!.GetValue<string>());
	}

	[Fact]
	public async Task Tolerates_trailing_slash_in_base_url() {
		(OpenRouterTranscriptionService service, StubHandler handler) =
			Build("""{"text":"oi"}""", baseUrl: "https://openrouter.test/api/v1/");

		await service.TranscribeAsync(OggBytes, "audio/ogg");

		Assert.Equal("https://openrouter.test/api/v1/audio/transcriptions", handler.Url);
	}

	[Fact]
	public async Task Uses_container_signature_when_mime_type_is_generic() {
		(OpenRouterTranscriptionService service, StubHandler handler) = Build("""{"text":"oi"}""");

		await service.TranscribeAsync(OggBytes, "application/octet-stream");

		Assert.Equal("ogg", JsonNode.Parse(handler.Body!)!["input_audio"]!["format"]!.GetValue<string>());
	}

	[Fact]
	public async Task Empty_audio_returns_null_without_calling_the_api() {
		(OpenRouterTranscriptionService service, StubHandler handler) = Build("""{"text":"oi"}""");

		Assert.Null(await service.TranscribeAsync([], "audio/ogg"));
		Assert.Equal(0, handler.Calls);
	}

	[Fact]
	public async Task Unknown_format_throws_without_calling_the_api() {
		(OpenRouterTranscriptionService service, StubHandler handler) = Build("""{"text":"oi"}""");

		await Assert.ThrowsAsync<NotSupportedException>(
			() => service.TranscribeAsync([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], "application/octet-stream"));
		Assert.Equal(0, handler.Calls);
	}

	[Theory]
	[InlineData("""{"text":""}""")]
	[InlineData("""{"text":"   "}""")]
	[InlineData("""{"usage":{"seconds":1}}""")]
	public async Task Blank_or_missing_text_returns_null(string responseBody) {
		(OpenRouterTranscriptionService service, _) = Build(responseBody);

		Assert.Null(await service.TranscribeAsync(OggBytes, "audio/ogg"));
	}

	[Fact]
	public async Task Error_status_throws_with_status_code_and_truncated_body() {
		string longError = """{"error":{"message":"invalid key""" + new string('x', 1000) + "\"}}";
		(OpenRouterTranscriptionService service, _) = Build(longError, HttpStatusCode.Unauthorized);

		HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(
			() => service.TranscribeAsync(OggBytes, "audio/ogg"));

		Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
		Assert.Contains("401", ex.Message, StringComparison.Ordinal);
		Assert.Contains("invalid key", ex.Message, StringComparison.Ordinal);
		Assert.True(ex.Message.Length < 400, $"error body was not truncated ({ex.Message.Length} chars)");
		Assert.DoesNotContain("sk-or-test", ex.Message, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("audio/ogg", "ogg")]
	[InlineData("audio/ogg; codecs=opus", "ogg")]
	[InlineData("AUDIO/OGG", "ogg")]
	[InlineData("audio/opus", "ogg")]
	[InlineData("audio/mpeg", "mp3")]
	[InlineData("audio/mp4", "m4a")]
	[InlineData("audio/x-m4a", "m4a")]
	[InlineData("audio/wav", "wav")]
	[InlineData("audio/webm", "webm")]
	[InlineData("audio/flac", "flac")]
	[InlineData("audio/aac", "aac")]
	public void ResolveFormat_maps_known_mime_types(string mimeType, string expected) {
		Assert.Equal(expected, OpenRouterTranscriptionService.ResolveFormat([], mimeType));
	}

	public static TheoryData<byte[], string?> Signatures => new() {
		{ [.. "OggS"u8, 0, 0, 0, 0], "ogg" },
		{ [.. "fLaC"u8, 0, 0, 0, 0], "flac" },
		{ [.. "ID3"u8, 4, 0, 0, 0, 0], "mp3" },
		{ [.. "RIFF"u8, 1, 2, 3, 4, .. "WAVE"u8], "wav" },
		{ [.. "RIFF"u8, 1, 2, 3, 4, .. "AVI "u8], null },
		{ [0, 0, 0, 0x1C, .. "ftyp"u8, .. "M4A "u8], "m4a" },
		{ [0x1A, 0x45, 0xDF, 0xA3, 0, 0, 0, 0], "webm" },
		{ [1, 2, 3], null },
		{ [], null }
	};

	[Theory]
	[MemberData(nameof(Signatures))]
	public void ResolveFormat_falls_back_to_container_signature(byte[] data, string? expected) {
		Assert.Equal(expected, OpenRouterTranscriptionService.ResolveFormat(data, "application/octet-stream"));
		Assert.Equal(expected, OpenRouterTranscriptionService.ResolveFormat(data, null));
	}
}
