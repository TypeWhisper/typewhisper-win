# Speechify for the portable host

Portable .NET 11 implementation of `com.typewhisper.speechify`, version `1.0.0`, requiring host `1.3.1` or later. It follows the macOS plugin of the same version. Users sign in with an API key from [platform.speechify.ai](https://platform.speechify.ai) with the `audio:dictation` or `audio:all` scope; Speechify bills each second of audio it receives.

## Features

| Capability | Portable implementation |
| --- | --- |
| Model | **Homer 1** (`homer-1.0`), English only. A dictation language such as `en-GB`, automatic detection or no language passes; any other language fails at once with a message that says so, and a translation request is refused. |
| Text style | **Formal** (default), **Casual** and **Very casual** are Speechify's `formatting_style`: Homer removes filler words and false starts and formats numbers and lists, with less punctuation and capitalization the more casual the style. **Word for word** dictates with the formal style and inserts Speechify's verbatim `transcript` instead of the formatted `text`. Recordings, files, watch folders, the HTTP API and training always get the verbatim transcript (`TranscriptionPurpose.Verbatim`); macOS gives files the formatted text. |
| Live text | Speechify offers dictation only as a WebSocket: `wss://api.speechify.ai/v1/audio/dictation/ws?input_format=pcm_16000&model=homer-1.0&formatting_style=…` with the key as a bearer token. The plugin waits for `dictation.started`, sends `input.context`, then streams PCM16 in frames of 100 ms to one second. `dictation.partial` updates the preview. Speechify sends one only about every nine seconds of speech (at 9.8 s and 18.1 s of a 21-second test) and has no setting for it; its documentation notes that a short dictation may send none, so short dictations show their text only at the stop. The settings say so. At the stop the plugin sends `input.close`; `dictation.done` with reason `closed` arrives 0.15 to 0.35 s later and its text becomes one final event. |
| Long dictations | Speechify ends a dictation after five minutes of audio. A longer recording moves on to a new dictation at the first pause Speechify reports (`dictation.speech_ended`) after four minutes, and after 4:40 at the latest; the earlier dictation finishes while the recording goes on, and the texts join with spaces. |
| Recorded audio | Recordings and files go through the same WebSocket: the plugin opens a dictation, sends the audio in four-second frames and closes it. It splits audio into pieces of at most 270 seconds itself, opens them one after another and joins the texts. The finish timeout is 30 seconds plus a quarter of the piece's length; in tests 270 seconds of audio returned 3.2 s after the close. |
| Dictionary | Up to 200 terms of up to 100 characters go out as `input.context.dictionary`, for live and recorded audio. |
| Text around the cursor | Off by default. When the user turns it on, each live dictation also sends the app's name, the kind of field (`email`, `chat`, `search`, `code` or `document`, from UI Automation's search role or a list of known apps) and up to 2,000 characters before and after the cursor. The host reads them through `TranscriptionRequestContext.DictationField` (plugin API 1.4.0) only for dictations that insert into the focused field: never for recordings, files, previews, workflows that send their text to another app or an action, or prompts the host refuses. In a password field the dictation sends the app's name and the kind of field, never the field's text. The read takes at most two seconds and runs while the connection opens; a failed read sends the dictionary alone. On hosts before 1.4.0 the setting has no effect. Nothing of this text is logged or stored. |
| Settings | Encrypted key storage and removal, connection check, text style and the text around the cursor; English, German and Russian copy. |

The connection check opens a dictation and closes it without audio, which Speechify does not bill. Opening settings performs no requests. All configuration fields and the encrypted-key reference commit together; failed writes keep the preceding configuration. Credentials and settings remain after uninstall.

Errors keep Speechify's `code` and leave out its free-text message, so no request content reaches logs. A refused key (401, `unauthorized`), a missing scope or plan (403, `forbidden`, `insufficient_scope`) and a used-up balance (402, `payment_required`, `spend_cap_exceeded`) are reported once and not retried. 429 (`rate_limited`, `concurrency_limit_reached`: three parallel dictations on the free plan) and 5xx go through the host's retry policy. A refused WebSocket upgrade reports the same kinds. A live session that fails, closes, or does not finish within 12 seconds of the stop fails without a final text, and the host transcribes the complete recording instead. A cancelled dictation closes its connections at once, since Speechify bills the audio it received.

## Verification

```powershell
dotnet test plugins/TypeWhisper.Plugin.Speechify/Tests/TypeWhisper.Plugin.Speechify.Portable.Tests.csproj -c Release
dotnet msbuild plugins/TypeWhisper.Plugin.Speechify/portable.proj '-t:Build;CopyPackage' -p:Configuration=Release -p:PluginDestination=<staging-directory>
```

Tests run against a fake WebSocket and cover the start, context and close messages, frame sizes, partials and the single final event, text styles and the verbatim transcript, the move to a new dictation at a pause or the limit, failed and refused dictations, error kinds without Speechify's message, cancellation, the dictionary budget, field kinds and clipping at the cursor, the setting that turns the field text on and off, a failing field reader, the language check, WAV parsing, splitting recorded audio, the connection check and settings commits. The package test covers ZIP contents, installation, configuration, restart, duplicate-install rejection, uninstall and reinstall with retained credentials and settings, and refusal by hosts before 1.3.1.

## Protocol references

- [Dictation guide](https://docs.speechify.ai/build/guides/dictation)
