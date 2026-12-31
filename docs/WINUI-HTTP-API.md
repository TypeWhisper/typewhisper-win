# Windows 1.1 HTTP API

Enable the server under **Settings > Advanced > HTTP API**, choose a port (default 8978), and select **Apply**. The server is off by default. Settings persist across restarts. A port collision leaves it stopped with a visible error. Select **Open documentation** to read the built-in reference at `/docs` in your browser while the server is running. Use **Copy address** and **Copy API token** for clients.

The Windows host shares 34 method/path pairs with the Mac API and adds `/docs` and `/v1/capabilities`. The Raycast extension reads port and token from the Windows discovery file, so it works with **Require API token** on.

Advanced also offers the Raycast extension link: an installed `raycast:` handler opens `raycast://extensions/SeoFood/typewhisper`; otherwise it opens the extension's Store page.

## Discovery and authentication

The active profile publishes both Mac-compatible files:

- api-port: decimal listening port.
- api-discovery.json: version (1), port and token, plus host, base_url, pid, api_version and requires_authentication.

The normal development profile is %LOCALAPPDATA%/TypeWhisper-WinUI-DevUserData. Named Debug test profiles are under %TEMP%/TypeWhisper-WinUI-TestProfiles/<name>. Discovery files are replaced atomically and removed on disable, clean shutdown and invalid configuration at startup. After a forced termination the file stays until the next startup replaces or removes it. Clients should check that the pid in the file is still the TypeWhisper app of the current user before they send the token; the CLI does this and refuses to connect otherwise.

The discovery token is plaintext for local client compatibility, protected by a Windows ACL allowing only the current user. Its persistent backing secret is protected by DPAPI. The token survives restart. Never put it in a URL or log it.

Send Authorization: Bearer <token> or X-TypeWhisper-API-Token: <token>. **Require API token** is on by default: authentication is mandatory except for GET /v1/status and the static documentation at GET /docs (also /docs/). The discovery requires_authentication field reports the active mode. Documentation contains no credentials and makes no API calls.

If the server was turned on without a token before this default, it keeps running without one until **Require API token** is turned on, and Settings shows a warning. A server that was off asks for the token once it is turned on.

Only loopback connections are accepted. Independent of the token, requests that browsers send on behalf of web pages get 403: an Origin header from a web page (including `null`), and a Sec-Fetch-Site header other than `none` or `same-origin`, which images, links and form navigations from other pages carry even without an Origin. Browser extensions send their own Origin scheme and are admitted only while the token is required, and then only with it; paste the token into the extension's settings. No CORS access is enabled. Requests from scripts and tools that send neither header are not affected.

Loopback alone does not identify the caller, so every request, including GET /v1/status and /docs and regardless of the token mode, is also checked against the process that owns the client socket: the server looks it up in the Windows TCP connection table and admits it only when that process runs under the same Windows user as TypeWhisper. The Windows session is not compared, because another session of the same account can already read the discovery token. Requests from another user's session on a shared PC or RDP host, from WSL2 in mirrored networking mode, from host-network containers, and from any peer whose process cannot be resolved get 403 with a generic error. The CLI and the Raycast extension are unaffected because they run as the signed-in user.

## Endpoints

| Method and path | Result |
| --- | --- |
| GET /v1/status | Ready/no-model state, active engine/model, API version and streaming/translation capabilities; no authentication |
| GET /v1/models | Actual models, active engine/model and ready/busy/no-model state |
| GET /v1/capabilities | Supported endpoints, formats and limits |
| POST /v1/transcribe | Raw WAV/octet-stream or multipart file upload |
| POST /v1/transcribe/local-file | JSON with an absolute local Windows path |
| POST /v1/models/load | JSON engine/model; load a downloaded model through its plugin |
| POST /v1/models/unload | JSON engine; unload without disabling the plugin |
| DELETE /v1/models | Query engine/model; remove downloaded assets if the plugin permits it |
| GET /v1/history | Query q, limit (default 50/max 200), offset; entries/total/limit/offset |
| DELETE /v1/history | Query id; delete the entry and its associated audio; with History sync on, also on the synced devices |
| GET /v1/rules, GET /v1/profiles | Workflow rule lists; both aliases return rules and profiles |
| PUT /v1/rules/toggle, PUT /v1/profiles/toggle | Query id; persist enablement and refresh UI/shortcuts |
| GET /v1/workflows | Every workflow with id, name and template; see [Workflows](#workflows) |
| DELETE /v1/workflows/{id} | Delete one workflow and release its shortcuts; returns the deleted id |
| POST /v1/dictation/start | Optional JSON workflow_id, including its transcription task; 409 if the workflow is unsupported or the model cannot translate; returns recording session id |
| POST /v1/dictation/stop | Returns stopped plus id; processing continues asynchronously |
| GET /v1/dictation/status | Current state and is_recording |
| GET /v1/dictation/transcription | Query id; recording/processing/completed/failed with transcript/error |
| POST /v1/recorder/start | Optional query mic/system_audio booleans |
| POST /v1/recorder/stop | Returns finalizing and session id |
| GET /v1/recorder/status | recording boolean |
| GET /v1/recorder/session | Query id; session state and saved output_file/error |
| GET /v1/dictionary/terms | terms, term_entries and count |
| PUT /v1/dictionary/terms | JSON terms or term_entries array, optional replace |
| DELETE /v1/dictionary/terms | JSON term |
| GET /v1/dictionary/corrections | corrections and count |
| PUT /v1/dictionary/corrections | JSON original/replacement, optional caseSensitive |
| DELETE /v1/dictionary/corrections | JSON original |
| GET /v1/settings/export | Windows portable profile backup JSON |
| POST /v1/settings/import | Validate and merge backup; changed import returns 202, then drains and restarts the app. `warnings` names what is left out, for example fields of a newer version |
| GET /v1/settings/audio | Connected input devices, saved microphone priority, the active input and the audio preferences below |
| PATCH /v1/settings/audio | JSON subset of the writable audio settings; applies and saves immediately and returns the full GET state |

All errors use `error.code` and `error.message`. Unknown routes return 404 and incorrect methods return 405. Local OPTIONS returns 204; browser Origin restrictions still apply. The complete route inventory is `LocalApiRouteCatalog`.

Endpoint parity does not make platform-specific assets or all Mac transcription options interchangeable. Engine identifiers come from installed Windows plugins. Explicit model operations return 409 when unsupported or busy; selected model deletion remains protected. Windows backup archives cover dictionary, snippets, workflows and History, excluding credentials/device settings; invalid or unsupported archives return 400. Changed imports are asynchronous (202/restoring/restart_required) because live profile writers must stop before applying the merge. Unchanged imports return 200. Concurrent imports are rejected. Recorder sessions save WAV files; they do not automatically transcribe them.

## Workflows

`GET /v1/workflows` returns the same shape as the Mac API:

```json
{"workflows": [{"id": "0f0a4c5e-6d0c-4a55-9f0e-3c8a1f1f2b7d", "name": "Clean up", "template": "cleanedText"}]}
```

`template` is one of `cleanedText`, `translation`, `emailReply`, `meetingNotes`, `checklist`, `json`, `summary`, `dictation` and `custom`. The list is in the order of the Workflows page. Windows lists every workflow, including disabled ones, those that only dictate and those this version cannot edit. The last group cannot be deleted either (409). The Mac lists only workflows it can run on text. `GET /v1/rules` returns enablement, app and website matches and languages for the same IDs.

`DELETE /v1/workflows/{id}` deletes one workflow the way the Workflows page does, without asking for confirmation. Its shortcuts are released and an open Workflows page is updated. It takes no body or query parameters.

| Status | Meaning |
| --- | --- |
| 200 | Deleted; the response is `{"id": "…"}` with the ID as it was stored |
| 400 | The ID is not a UUID and no workflow has it |
| 404 | The ID is a UUID, but no workflow has it |
| 409 | This version of TypeWhisper does not support the workflow and cannot edit or delete it |
| 500 | The workflow could not be deleted; `error.message` says whether its shortcuts still apply |

Workflows that TypeWhisper creates or imports have UUIDs. The storage format also allows other IDs, which are accepted while a workflow has them. Send every ID exactly as `GET /v1/workflows` returns it: a different case or missing hyphens count as another ID and get 404. Percent-encode characters that are not allowed in a URL path.

A script that creates workflows with `POST /v1/settings/import` can list them after the restart, find them by name and delete them.

## Audio settings

`GET /v1/settings/audio` returns:

```json
{
  "input_devices": [{"id": "{0.0.1.00000000}.{…}", "name": "SteelSeries Sonar - Microphone (SteelSeries Sonar Virtual Audio Device)", "is_system_default": true}],
  "input_priority": [{"id": "…", "name": "Microphone (HyperX QuadCast 2)"}],
  "active_input": {"id": "…", "name": "Microphone (HyperX QuadCast 2)"},
  "audio_ducking_enabled": true,
  "audio_ducking_level": 0.1,
  "pause_media_during_recording": false,
  "sound_feedback_enabled": true
}
```

- `input_devices`: the input devices connected now.
- `input_priority`: the saved microphone priority (`microphone.json`), including microphones that are not connected. The first connected entry is recorded from, matched by ID and then by name. An empty list uses the Windows default input.
- `active_input`: the microphone the next recording would open, or `null` when no listed microphone or default input is available.

`PATCH /v1/settings/audio` takes a JSON object (`Content-Type: application/json`) with any subset of `input_priority`, `audio_ducking_enabled`, `audio_ducking_level` (number from 0 to 1), `pause_media_during_recording` and `sound_feedback_enabled`. Priority entries need a non-empty `id` and a `name` and are stored exactly as sent. Changes take effect immediately through the same session calls as the Audio settings page and are saved to `microphone.json` and `audio.json`; no restart or backup restore is involved. An open Audio page is redrawn with the new values. The response is the full GET state.

The whole body is validated before anything changes. Unknown fields, the read-only `input_devices` and `active_input`, duplicate fields, duplicate device IDs and invalid values return 400. A PATCH during recording, processing or another session operation returns 409. If a save fails after the priority was applied, the previous priority is put back and the request returns 500; the error message says so if that restore also failed.

Windows supports every field above. A field that exists only on another platform is omitted from the Windows GET response and rejected by PATCH with 400.

To change settings temporarily, keep the GET response, PATCH the temporary values, and afterwards PATCH the saved `input_priority`, `audio_ducking_enabled`, `audio_ducking_level`, `pause_media_during_recording` and `sound_feedback_enabled` back. This restores both files exactly; `audio_ducking_level` round-trips without rounding.


## Transcription options

Raw uploads accept query parameters. Multipart accepts fields; local-file requests accept JSON fields. Use these options with either transcription route:

| Option | Behavior |
| --- | --- |
| `language` | Explicit source language. Omitted language uses the Dictation selection. |
| `language_hint` / `language_hints` | Repeat `language_hint` multipart fields, or send a JSON `language_hints` array. Any number of language codes in order of preference; do not combine with `language`. The selected provider must support language hints. |
| `task` | `transcribe` or `translate`; omission uses the Dictation selection. Unsupported language/task returns 422. |
| `response_format` | `json` (default), `text`, `srt` or `vtt`. |
| `engine`, `model` | Request-scoped overrides using IDs from `/v1/models`. The backend loads the requested model and restores the previous selection afterward. When machine policy enforces a transcription provider and model, a request for another engine or model is refused with 403 `forbidden` (see [managed settings](enterprise/windows-managed-settings.md)). |
| `await_download` | Boolean, commonly query `?await_download=1`; permits downloading required model assets before loading. Without it, required assets must already be available. Returns 507 with the required and available space when the model's drive is too full. |
| `apply_corrections` | Defaults to `true`. Set JSON `false` or multipart `false` to bypass dictionary corrections. API file transcription does not run snippets or post-processors. |
| `target_language` | Translate the transcript through the Windows default workflow LLM configuration. Missing default LLM configuration returns 422. This uses Windows providers, not the macOS Translation framework. |

JSON boolean fields must be actual booleans. Multipart/query booleans accept `true`/`false`, `1`/`0`, `yes`/`no` and `on`/`off`. Duplicate and unknown options remain errors; repeated multipart `language_hint` is the supported exception. Options such as `prompt` and `normalize_numbers` are still unsupported.

Example local-file request:

```json
{"path":"C:/Audio/sample.wav","language_hints":["de","en"],"task":"transcribe","apply_corrections":false}
```

Language hints and translation tasks remain subject to provider capabilities. An explicit model override can load a model even when none is currently ready. The app must be idle, and requested engines must be installed, enabled and configured. Portable plugin providers need an initial model selection before request-scoped overrides so the previous selection can be restored; otherwise the request returns 409.

JSON contains `text`, `language` (the actual output language), `engine`, `model`, `duration`, `warnings` and `segments` with text/start/end. Text responses are UTF-8. Subtitle output requires real provider segment timestamps; missing/invalid timestamps return 422. Subtitle segments retain provider text, while the main transcript can include dictionary corrections and target-language translation.

File-transcription endpoints do not paste into another application, read clipboard placeholders, save History/audio or increment snippet usage. Dictation and recorder control follow the normal application capture/output settings. Cloud transcription and requested LLM translation make their normal provider calls.

## Limits and lifecycle

Uploads are bounded to 32 MiB, including multipart framing. Decoding retains the application's 60-minute audio limit. Network/UNC/device paths are rejected with 400. A local file that is missing, linked through a reparse point, unreadable or not decodable gets the same 422 answer, so callers cannot tell which files exist. Temporary uploads are removed after success, cancellation and failure.

Up to four HTTP requests are admitted; excess traffic returns 429. The shared transcription gate allows one decode at a time and returns 409 when dictation, recording, training, file processing or another API request owns the engine. Without a usable current model or loadable request override, transcription returns a readiness/configuration error (409 or 503). Undecodable audio returns 422. A request must arrive within five minutes and other requests must also finish within five minutes; once a transcription body has arrived, processing may take up to two hours, so long recordings fit the 60-minute audio limit. Timeouts return 408 and cancel processing; native work is still drained before the engine is released. Shutdown/profile restore closes admission, cancels requests and awaits active work.

## Tests

Headless host and parser tests run in the existing Presentation suite:

    dotnet test tests/TypeWhisper.Presentation.Tests --filter "FullyQualifiedName~LocalApi|FullyQualifiedName~LocalHttpApi"

They exercise real loopback HTTP, authentication-before-body, body limits, multipart, UTF-8, duplicate/unknown options, port conflicts, concurrent admission, request timeout and cancellation/drain. No cloud credentials or microphone are required.

For native acceptance, prepare `http-api-20260908` as an isolated Debug profile with a ready local model and synthetic speech at `artifacts/ui-fixtures/file-speech-en.wav`. These fixture names are used by the native scripts. Use only test data and local model assets:

    ./tests/native/test-winui-http-api-lifecycle.ps1 -SourcePath (Get-Location).Path

The prescribed-build script verifies startup/disable, Mac discovery and owner-only ACL, stale discovery cleanup after corrupt settings, token persistence, and real raw/multipart/local-file recognition through the running app. It restores the normal development launch in finally.

Standalone native HTTP checks:

    python tests/native/test_winui_http_api.py --profile "$env:TEMP/TypeWhisper-WinUI-TestProfiles/http-api-20260908" --audio artifacts/ui-fixtures/file-speech-en.wav

The script refuses an active cloud model and checks successful text, segment shape, wrong credentials/options, concurrent 200/409 responses, unchanged History/source bytes and an empty upload directory. Authenticated cloud-provider acceptance and unimplemented control endpoints are outside this run.

## Raycast and Mac-route acceptance

`tests/native/test_winui_http_api_parity.py` prepares and exercises the isolated `http-api-parity-20260908` profile. It checks supported method/path pairs, incorrect methods, legacy token-free calls, History paging/deletion, Dictionary CRUD, profile toggles, workflow listing and deletion, local model unload/load, real recorder capture/save and dictation session polling. Model removal uses a missing model; installed model assets are not deleted.

File-transcription and authenticated lifecycle acceptance are covered by `test-winui-http-api-lifecycle.ps1`, with RequireAuthentication explicitly enabled in that fixture. Full spoken dictation accuracy and cloud-provider inference are not asserted by the parity script.
