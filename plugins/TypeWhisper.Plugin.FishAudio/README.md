# Fish Audio for the portable host

Portable .NET 11 implementation of `com.typewhisper.fish-audio`, version `1.0.0`, requiring host `1.3.0` or later. It follows the macOS plugin of the same version. Users sign in with an API key from [fish.audio](https://fish.audio); Fish Audio bills transcription from the account's API credit.

In TypeWhisper's benchmark ([TypeWhisper/typewhisper-benchmark#38](https://github.com/TypeWhisper/typewhisper-benchmark/pull/38)) Transcribe 2 Pro had 5.74 % WER in English and 7.64 % in German, third of 95 models. Transcribe Stream 2 showed its first draft 0.52 s after the audio started and the final text 0.21 s after the stop.

## Features

| Capability | Portable implementation |
| --- | --- |
| Model | **Transcribe 2 Pro** (`transcribe-2-pro`) for recordings and files, **Transcribe Stream 2** (`transcribe-stream-2`) for live dictation. The host shows one model; the transcription mode decides whether dictations stream. Both models are selected with the `model` header, because Fish Audio silently uses Transcribe 1 or Transcribe Stream 1 without it. |
| Languages | The 29 languages Fish Audio labels in its realtime reference: Arabic, Chinese, Czech, Danish, Dutch, English, Finnish, French, German, Greek, Hindi, Hungarian, Indonesian, Italian, Japanese, Korean, Macedonian, Malay, Persian, Polish, Portuguese, Romanian, Russian, Spanish, Swedish, Tagalog, Thai, Turkish and Vietnamese. A dictation language such as `de-DE` is sent as `de`; without one, or for a language outside the list, Fish Audio detects it. |
| Transcription mode | **Live** (default): dictations stream to Transcribe Stream 2. **After recording**: every recording goes to Transcribe 2 Pro when it stops, with no live preview from Fish Audio. |
| Recorded audio | Recordings, files, watch folders, the HTTP API and dictations without a live session go to `POST https://api.fish.audio/v1/asr` as multipart form data: the WAV as `audio`, `language`, `diarize=false` and `tag_audio_events=false` (without them the text carries markers such as `<\|speaker:0\|>` and cues such as `[typing sound]`), and one `keyterms` field per dictionary term. Transcribe 2 Pro takes up to an hour per request but states no size limit for WAV, so the plugin declares ten minutes of 16 kHz PCM16 WAV (19.2 MB) as its upload limit and the host splits longer audio at quiet points; macOS sends ten-minute M4A pieces. `text`, `language_code` and `duration` make up the result; the plugin asks for no timestamps, so it returns no segments. |
| Live text | `wss://api.fish.audio/v1/asr/realtime` with the key as a bearer token and the `model` header. Every message is a MessagePack map in a binary frame; the plugin has its own small codec. The session sends `config` with 16 kHz `pcm_s16le`, manual turn detection, drafts, `diarize: false`, `tag_audio_events: false`, the dictation languages as `language_hints` and the dictionary terms as `context.terms`, and waits for `session_started` before any audio. Audio goes out in 100 ms `audio` messages. Each `draft` and `committed` updates a preview of the whole transcript in turn order. At the stop the plugin sends `audio_done`; once `session_done` arrives, the whole text is one final event. The host joins final events with spaces, and Chinese and Japanese turns join without them, so the plugin joins the turns itself, as on macOS. |
| Dictionary | Transcribe 2 Pro takes up to 128 `keyterms` of up to 50 characters and 8 words; the plugin keeps the list within 1,000 characters so it stays under Fish Audio's 1,024 tokens also for Chinese and Japanese terms. Fish Audio refuses the whole request for one bad term, so terms with a comma, `\ < > [ ] { }`, control characters, a reserved prefix (`style:`, `format:`, `verbatim:`, `tags:`, `language hint:`, `glossary:`) or a repeat that differs only in case or width are left out. If Fish Audio still answers `invalid_parameter`, the request is sent once more without terms. Live sessions take up to 100 terms of up to 32 characters. A dictionary beyond that still gets live text from a session without terms, and the host transcribes the complete recording with all terms within the Transcribe 2 Pro budget above for the final text (`SupportsStreamingPreviewForPrompt`). Refused live settings (`invalid_config`) open the session once more without terms. |
| Settings | Encrypted key storage and removal, connection check and transcription mode; English/German copy. |

The connection check reads the account's API credit (`GET https://api.fish.audio/wallet/self/api-credit`), which needs a valid key and transcribes nothing. Opening settings performs no requests. All configuration fields and the encrypted-key reference commit together; failed writes keep the preceding configuration. Credentials and settings remain after uninstall.

Errors keep Fish Audio's identifier `code` (such as `invalid_audio`) and leave out Fish Audio's free-text message, so no request content reaches logs. 402 means the account has no API credit left; it is reported once and not retried. 429 is the account's limit of parallel requests (five) and, like 5xx, goes through the host's retry policy. A refused WebSocket upgrade reports the same kinds. A live session that fails, closes, or does not finish within 10 seconds of the stop fails without a final text, and the host transcribes the complete recording instead. Recoverable live errors such as `engine_error` are ignored; `server_restarting` ends the session, because a new one would miss the speech so far. A cancelled dictation closes the connection at once, since Fish Audio bills the time a session is open. Translation is not advertised.

Prices on docs.fish.audio in December 2026: Transcribe 2 Pro $0.06 per audio hour through December 31, 2026, then $0.16; Transcribe Stream 2 $0.12 per session hour, then $0.26. Both bill whole seconds, rounded up.

## Verification

```powershell
dotnet test plugins/TypeWhisper.Plugin.FishAudio/Tests/TypeWhisper.Plugin.FishAudio.Portable.Tests.csproj -c Release
dotnet msbuild plugins/TypeWhisper.Plugin.FishAudio/portable.proj '-t:Build;CopyPackage' -p:Configuration=Release -p:PluginDestination=<staging-directory>
```

Tests cover the MessagePack codec (integer, string, binary, array and map boundaries, malformed and deeply nested data), language mapping, the dictionary filters and budgets, the batch request and response, language detection, the retry without terms, error kinds without Fish Audio's message, the connection check, settings commits and their failures, and the live session's config, frames, previews, single final event and language, silence, refused settings, timeouts, sessions that end early, cancellation and joining Chinese and Japanese turns. The package test covers ZIP contents, installation, configuration, restart, duplicate-install rejection, uninstall and reinstall with retained credentials and settings.

## Protocol references

- [Speech to text](https://docs.fish.audio/api-reference/endpoint/openapi-v1/speech-to-text)
- [Realtime speech to text](https://docs.fish.audio/api-reference/endpoint/websocket/asr-realtime)
- [Errors](https://docs.fish.audio/api-reference/errors)
- [MessagePack specification](https://github.com/msgpack/msgpack/blob/master/spec.md)
