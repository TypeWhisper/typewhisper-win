# Windows 1.1 capability map

This describes the current source, not a claim that every combination of device,
provider and package has passed native acceptance.

| Area | Current behavior | Important boundary |
| --- | --- | --- |
| Dictation | Global shortcuts, configured recording modes, text processing, optional History and automatic insertion. | Target restoration and clipboard delivery can fail; the result explains the manual next step. |
| Result handling | Explicit insertion/processing/action reasons, copy feedback and optional plugin actions. | A storage warning does not prevent successful text delivery. See [dictation results](DICTATION-RESULTS.md). |
| Settings and tray | One window for everything. A narrow bar leads to History, Workflows, Words, Recordings, Statistics, Models, Plugins and Settings, and the search field in the title bar searches the open page. The window keeps its size and place. A click on the tray icon opens a small window with search, the dictation button, workflow, language, microphone and the latest dictations; a right click opens the menu. | Starting TypeWhisper by hand opens the small window, also while it already runs and when the tray icon is hidden. A start with Windows and the restart after an app update open nothing. Notices appear in a card at the overlay position. |
| Workflow palette | Runs a workflow on the selected text and replaces the selection, or inserts a recent transcription. | The selection is copied with Ctrl+C; if the app does not provide it, the clipboard text is used. If insertion fails, the result is copied. |
| Recorder | Microphone/system capture and saved recording management. While a recording runs, the tray icon turns into a red record button and its tooltip names the sources; a recording started through the local API also shows a notification. | Meeting automation and calendar sign-in are not available. |
| Files | Queue, result actions, exports and watched folders. | SRT/VTT require actual provider timings; failed exports and interrupted jobs have distinct recovery paths. |
| Workflows | A list of sentences whose blue words change apps, processing and output directly, with the full editor behind each. Templates, app/site matching, dedicated shortcuts, explicit LLM selection/defaults, plugin destinations and a target app that receives dictated text instead of the window in front. | A missing provider is reported; it is not silently replaced with another service. A target app closed to the notification area is started again so it opens its window, and goes back there afterwards; one that is not running leaves the text on the clipboard. Only processes of the same Windows session and user, at TypeWhisper's integrity level or above, receive the text. After inserting, TypeWhisper returns to the window you were in. |
| Dictionary and snippets | Terms, corrections, packs and spoken text expansion. | Provider-level vocabulary support and local text replacement are different mechanisms. |
| History | Inbox, smart mailboxes, devices and sources; inserted and spoken text with marked changes, audio, another workflow, teaching a word; search, edit, copy/export, retention and optional retained audio. | History-off output can remain available in memory for the running session; that is not durable storage. |
| Models | Two tabs, for dictation and for workflows. The model in use on top with its language, the others below by where they work: on this PC, in the cloud, more to download. Measured errors, size, download with progress, use, removal, missing keys. | Provider specific options such as acceleration stay in the settings of the plugin. |
| Plugins | Portable package installation, settings, models, updates and explicit capabilities. | Packages must use the portable SDK. A capability still needs a host consumer. |
| Memory | Explicit workflow memory sources and action-based storage. | Context is opt-in per workflow; see [File Memory](../plugins/TypeWhisper.Plugin.FileMemory/README.md). |
| Premium and sync | License/account access, correction learning and configured cloud-folder synchronization of dictionary, snippets, History, Inbox and new audio with macOS. | Local tests do not establish complete cross-platform or cloud-provider acceptance. |
| API and CLI | Local authenticated automation, transcription, model control, History, workflows and backups. | Follow the [API](WINUI-HTTP-API.md) and [CLI](WINDOWS-CLI.md) references. |
| Updates and migration | Architecture/channel-specific packages and copy-based 1.0 profile import. | Installed upgrade acceptance gates the original Daily rollout. Stable is separate. |

## Known release boundaries

- Confirm first-dictation insertion after a fresh start on the selected candidate,
  including Chromium/Electron targets with cold accessibility trees.
- Package builds do not replace older-Windows acceptance. TypeWhisper is built for x64 only; running it on Windows 11 on Arm through emulation is untested.
- Calendar adapters and research prototypes do not establish available calendar sign-in or meeting automation.
- Plugins published after an application Daily can have different source and validation revisions.
- Local translation supporting code is not a promise of an automatic Marian fallback in the WinUI workflow path.

See [release readiness](WINUI-PROGRESS.md), [platform scope](PLATFORM_PARITY.md),
[Premium/cloud evidence](windows-premium-cloud-parity.md) and the
[test guide](../TESTING_GUIDE.md) for the appropriate checks.
