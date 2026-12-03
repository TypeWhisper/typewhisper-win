# Microsoft AI for the portable host

Portable .NET 11 implementation of `com.typewhisper.microsoft-ai`, version `1.1.0`, requiring host `1.3.2` or later. It follows the macOS plugin (1.1.0) and adds MAI-Transcribe-2.5. Users connect their own Azure Speech resource with its endpoint and API key; Azure bills the transcription to that resource.

## Features

| Capability | Portable implementation |
| --- | --- |
| Models | **MAI Transcribe 2.5** (`MAI-Transcribe-2.5`, default) and **MAI Transcribe 2** (`MAI-Transcribe-2`), the two models Microsoft documents for LLM speech in December 2026. MAI-Transcribe-1.5, which the macOS plugin still lists, is no longer documented and is not offered. |
| Languages | 65 for MAI Transcribe 2.5 and 60 for MAI Transcribe 2 (2.5 adds Welsh, Croatian, Javanese, Burmese and Serbian). A dictation language such as `de-DE`, `pt_BR` or `zh-Hans` is sent as its MAI code (`de`, `pt`, `zh`); `no` becomes `nb` and `tl` becomes `fil`. Without a language, with several language hints, or for a language the model does not know, MAI detects it, as on macOS. |
| Endpoint | The endpoint shown for the Speech resource, such as `https://westeurope.api.cognitive.microsoft.com`, or only the resource name, which becomes `https://<name>.cognitiveservices.azure.com`. Only https hosts of Azure AI services in the public, US government and China clouds are accepted, without path, query or credentials. MAI Transcribe runs in centralindia, centralus, eastus, northeurope, southeastasia, swedencentral, westeurope, westus and westus2 (the regions page lists the same regions for both models). |
| Request | `POST <endpoint>/speechtotext/transcriptions:transcribe?api-version=2025-10-15` with the key in `Ocp-Apim-Subscription-Key` and multipart form data: `definition` (JSON) and the 16 kHz WAV as `audio`. The definition sets `enhancedMode` with the model, `modelOptions` with segment timestamps and the transcript style, the language as `locales`, `diarization`, the dictionary terms as `phraseList` and `profanityFilterMode: None`. The macOS plugin sends FLAC to halve the upload; Windows sends the WAV, which Azure accepts as well. |
| Transcript style | **Clean** (default) leaves out filler words and repetitions; **Verbatim** keeps every word. |
| Speaker diarization | Off by default. When on, recordings, files, watch folders and the HTTP API get lines such as `Speaker 1: …`; dictations leave diarization out (`TranscriptionRequestContext.Purpose`), because dictated text never shows the labels. |
| Dictionary | Terms go out as a phrase list: up to 500 terms within 20,000 characters for MAI Transcribe 2.5 (Azure takes up to 10,000 words), up to 200 for MAI Transcribe 2 (Azure's keyword limit). |
| Long audio | The plugin declares one hour of WAV (115.2 MB) as its upload limit, so one request keeps one speaker numbering; the host splits longer audio at quiet points. Azure takes up to 250 MB and two hours per request. Each request has three minutes plus one second per 250 KB of upload. |
| Backup endpoint | Optional, with its own API key, for a Speech resource in another region. When the first endpoint answers 429, 408 or 5xx, does not answer in time or cannot be reached, the same request goes to the backup right away. Only when both refuse does the error reach the host's retry and automatic fallback. The backup key uses the host's masked secret field (plugin API 1.3.2), which is why the plugin needs host 1.3.2. Emptying the backup endpoint removes it and its key. |
| Settings | Endpoint, encrypted API key, model, transcript style, speaker diarization, backup endpoint and encrypted backup key; English/German copy. **Check connection** sends half a second of silence with the selected model to the entered endpoint, and to the backup endpoint when one is entered, without saving. That checks the key, the region and the model, and bills half a second of audio. |

All configuration fields and both encrypted-key references commit together; failed writes keep the preceding configuration. Opening settings performs no requests. Credentials and settings remain after uninstall.

Version 1.0.0 was the plugin of the former WPF app, released in September 2026, so this implementation starts at 1.1.0. A profile migrated from that app keeps the old plugin's settings and its key `api-key`; on first activation the plugin takes over the endpoint, model, transcript style and speaker diarization from them (MAI-Transcribe-1.5 becomes MAI Transcribe 2.5).

Errors keep Azure's error `code` when it is an identifier (such as `invalid_language`) and leave out Azure's free-text message, so no request content reaches logs. Azure answers with `{"error":{"code","message"}}`, with `{"code","message"}`, or with text followed by that JSON; all three are read. A 400 about enhanced mode names the regions that offer MAI Transcribe, and for a regional endpoint the region it was sent to. 401 means the key does not belong to the endpoint's resource. Free (F0) resources accepted about 20 requests a minute in a test on December 3, 2026 and answer 429 beyond that. Translation and live streaming are not advertised.

The macOS plugin refreshes its model list from the Foundry model catalog (`openai/v1/models`); Windows lists the documented models, because a new MAI model needs its languages and phrase list limit anyway.

## Verification

```powershell
dotnet test plugins/TypeWhisper.Plugin.MicrosoftAi/Tests/TypeWhisper.Plugin.MicrosoftAi.Portable.Tests.csproj -c Release
dotnet msbuild plugins/TypeWhisper.Plugin.MicrosoftAi/portable.proj '-t:Build;CopyPackage' -p:Configuration=Release -p:PluginDestination=<staging-directory>
```

Tests cover the models, languages and phrase list limits, endpoint normalization and regions, language mapping and hints, the request URL, headers, multipart parts and definition, dictations without diarization, the response with and without speakers, silence, Azure's error formats, the backup endpoint for 429, 408, 5xx, refused connections and timeouts (and not for other errors), the masked backup key, settings commits and their failures, and the connection check. The package test covers ZIP contents, installation, configuration, restart, duplicate-install rejection, uninstall and reinstall with retained credentials, and refusal by a host older than 1.3.2.

## Protocol references

- [MAI-Transcribe](https://learn.microsoft.com/azure/ai-services/speech-service/mai-transcribe?pivots=programming-language-rest)
- [Supported regions (LLM speech)](https://learn.microsoft.com/azure/ai-services/speech-service/regions?tabs=llmspeech)
