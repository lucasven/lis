# Media Handling

Lis processes images, stickers, audio and file attachments from WhatsApp (Gowa), Telegram and Mattermost.
A message can carry several files. Today only the Mattermost mapper reports more than one per message
(every file of the post); the WhatsApp and Telegram mappers report one.

## Supported Media Types

| File | Processing | AI sees |
|------|-----------|---------|
| `image` / `sticker` | Download → store | Image content block, one per image, in file order |
| `audio` / `ptt` | Download → store → transcribe | `<Audio transcript: ...>` or `<Audio message>` in the message text |
| PDF | Download → store | Document content block, plus `[attached PDF: name]` in the text |
| Text attachment (txt, csv, tsv, md, json, log, yaml, xml) | Download → store | The file content inside the message text |
| Anything else (video, docx, xlsx, zip, ...) | Download → store | One line: `[file: name (type), content not shown to the model]` |

A PDF is only sent as a document when its bytes start with `%PDF-`. A text attachment is only inlined
when it has no NUL byte in its first 8 KB. Files that fail these checks are treated as "anything else".

## Limits

| Limit | Value | Where |
|-------|-------|-------|
| Size of one file | 10 MB | `MediaProcessor.MaxMediaSizeBytes` |
| Size of all files of a message | 25 MB | `MediaProcessor.MaxMessageMediaBytes` |
| Files per message | 10 (the first ones) | `MediaProcessor.MaxFilesPerMessage` |
| Attachment text added to the context by one message | 100,000 characters | `MessageMediaContent.MaxAttachmentTextChars` |

A file over a size limit is skipped and logged; the other files of the message are kept. Attachment text
over the limit is cut, and the cut is stated in the text the model receives.

## Architecture

```
Channel (webhook / websocket) → IncomingMessage (AllMedia: every file of the message)
  └─ ConversationService.IngestMessageAsync
       ├─ MediaProcessor.ProcessAsync
       │    ├─ Download each file via IChannelClient.DownloadMediaAsync
       │    ├─ Apply the size and count limits
       │    └─ Audio: transcribe via ITranscriptionService
       └─ ConversationService.ApplyMedia → one message_media row per file

ConversationService (each turn)
  ├─ Load the messages of the session
  ├─ MessageMediaContent.LoadForSessionAsync → rows of message_media, audio excluded
  └─ ContextWindowBuilder.Build → MessageMediaContent.Build for messages with files
```

## Gowa Webhook Payload

Gowa sends media as nested objects, not flat fields:

```json
// Auto-download ON — file path
{"image": "statics/media/1234-uuid.jpg"}
{"image": {"path": "statics/media/1234-uuid.jpg", "caption": "photo"}}
{"audio": "statics/media/1234-uuid.ogg"}

// Auto-download OFF — WhatsApp CDN URL
{"image": {"url": "https://media-cdn.whatsapp.net/...", "caption": "photo"}}
```

Lis uses `JsonExtensionData` on `WebhookPayload` to capture these dynamically and derives `MediaType`, `MediaPath`, and `MediaCaption` via computed properties.

## Storage

- `message_media` table: one row per file (`message_id`, `position`, `media_type`, `mime_type` varchar(128),
  `file_name` varchar(256), `data` bytea). Rows are deleted with their message.
- `media_data` / `media_mime_type` columns of `message`: the single file of messages stored before
  `message_media` existed. New messages still get a copy of their first file here, so the first file of a
  message is stored twice.
- `JsonIgnore` on the data properties prevents accidental serialization in API responses.

## Context Window

`ContextWindowBuilder` hands messages with files to `MessageMediaContent`, which builds one user message:
the text first (body, attachment text and file lines, as a single `TextContent`), then one `ImageContent`
per image and one `BinaryContent` per PDF. Messages without `message_media` rows fall back to the image in
the `media_*` columns.

Files stay in the context on every turn until the message is compacted away. The compaction summary is
built from message bodies only, so attachment content is not carried into it.

`ChatHistorySerializer` serializes `ImageContent` as `image` blocks and PDF `BinaryContent` as `document`
blocks for token counting via the `count_tokens` endpoint.

Provider notes:

- Text attachments are inlined as text because Anthropic.SDK drops `text/plain` and `text/csv` binary
  items without an error.
- The Codex converter only sends images. Any other binary item becomes a text note saying the file was
  not sent to the model.

## Audio Transcription

Optional. `OPENROUTER_API_KEY` enables transcription through OpenRouter; without it, `OPENAI_API_KEY`
enables the OpenAI Whisper connector. When both are set, OpenRouter is used.

Without either key, `ITranscriptionService` is not registered and audio messages fall back to the
`<Audio message>` placeholder text. Audio is transcribed in any position of the message; text typed
together with the audio is kept, with the transcript on the line below.

### Configuration

| Env Var | Default | Description |
|---------|---------|-------------|
| `OPENROUTER_API_KEY` | — | Enables transcription through OpenRouter |
| `OPENROUTER_TRANSCRIPTION_MODEL` | `openai/whisper-large-v3-turbo` | OpenRouter model for audio-to-text |
| `OPENROUTER_TRANSCRIPTION_LANGUAGE` | — | Optional language hint |
| `OPENAI_API_KEY` | — | Enables Whisper transcription when no OpenRouter key is set |
| `OPENAI_WHISPER_MODEL` | `whisper-1` | OpenAI model for audio-to-text |
