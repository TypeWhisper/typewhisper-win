# Cohere for the portable host

Portable .NET 11 package `com.typewhisper.cohere`, version `1.2.0`, requiring host `1.3.0`.

## Behavior

Provides Command text processing and cloud Cohere Transcribe with 14 supported language choices, a transcription model picker, a default language, text model selection and temperature. Connection validation uses `/v1/models`.

Transcription models, in picker order:

| Model ID | Name | Automatic language | Word times | Transcript mode |
| --- | --- | --- | --- | --- |
| `cohere-transcribe-2.0` (default) | Cohere Transcribe 2 | Sends `language=auto`; Cohere detects the language | Yes | `clean` |
| `cohere-transcribe-2.0-nano` | Cohere Transcribe 2 Nano | Sends `language=auto`; Cohere detects the language | Yes | `clean` |
| `cohere-transcribe-03-2026` | Cohere Transcribe 03-2026 | Sends the saved default transcription language | No | API default (`verbatim`) |

A missing or unknown saved model ID resolves to Cohere Transcribe 2. On the first start of 1.2.0, a `cohere-transcribe-03-2026` choice saved by an older version, such as in the Dictation model picker, moves to Cohere Transcribe 2 once; the saved configuration records that the move ran (`modelMigration`), so choosing Cohere Transcribe 03-2026 afterwards keeps it. Workflow model overrides are stored by the host, not by the plugin, and keep their model. All three models take the same 14 languages (ar, de, el, en, es, fr, it, ja, ko, nl, pl, pt, vi, zh); an explicit language is sent as its base ISO 639-1 code. With `language=auto` Cohere reports no detected language, so the result carries none. The default transcription language setting is shown only for Cohere Transcribe 03-2026.

Transcribe 2 and 2 Nano always send `transcript_mode=clean`, which drops fillers such as "um" and repetitions. Cohere Transcribe 03-2026 rejects that mode with HTTP 422, so it never gets the field and keeps the API default `verbatim`. The mode is fixed per model; there is no setting.

For Transcribe 2 and 2 Nano the request adds `response_format=verbose_json` and `timestamp_granularities[]=word`, and the answer's `words` (seconds) become the result's token timings. Cohere Transcribe 03-2026 rejects `verbose_json` with HTTP 400, so it never gets these fields. A missing or malformed `words` entry leaves the transcript unchanged. When the host splits a recording into several uploads, it offsets the word times of later parts.

The Mac `CoherePlugin` is now transcription-only. The separate local `CohereTranscribe`/macOS `CohereLocal` engine is not this cloud provider. Dictionary hints and real-time transcription are not advertised.

Setup: **API key; choose the transcription model, and for Cohere Transcribe 03-2026 the default transcription language**. Settings are rendered by the host in English/German. API keys use the host secret store, with a staged encrypted-key reference and one configuration commit. Failed writes keep the active configuration. Removing a key retains nonsecret preferences. Redirects are disabled and provider HTTP failures retain status/retry metadata. Opening the settings page sends no network request.

Invalid restored model IDs are excluded from the model list. Invalid fallback languages, overlong model IDs and invalid custom temperatures fail with typed configuration errors before HTTP requests.

## Verification

```powershell
dotnet test plugins/TypeWhisper.Plugin.Cohere/Tests/TypeWhisper.Plugin.Cohere.Portable.Tests.csproj -c Release
dotnet msbuild plugins/TypeWhisper.Plugin.Cohere/portable.proj '-t:Build;CopyPackage' -p:Configuration=Release -p:PluginDestination=<staging-directory>
```

The provider test suite covers the model catalog and default, saved model resolution, the one-time 1.2.0 model migration, the language, transcript mode and word-time fields per model, verbose_json parsing with and without words, word-time offsets of split uploads, protocol requests/responses, HTTP errors, malformed JSON, cancellation, key persistence/failure/removal, host settings rendering and independent ZIP installation/configuration/restart/uninstall/reinstall through the immutable portable store. The resulting package contains only the provider DLL, dependency manifest and plugin manifest.

The uploaded-audio API requires the `language` field: Transcribe 2 and 2 Nano get `auto` when the host requests Automatic, and Cohere Transcribe 03-2026 gets the configured default. Uploads larger than 25 MB are rejected locally. Multipart scalar fields precede the audio file, and Command A output is limited to 8,192 tokens. Realtime dictation is not advertised. Workflow UI and ARM64 execution need separate acceptance.

Reference: [provider documentation](https://docs.cohere.com/docs/audio-transcription-quickstart).

![Cohere settings](../../docs/screenshots/cohere/settings-dark.png)

![Cohere dictation in German](../../docs/screenshots/cohere/dictation-german.png)
