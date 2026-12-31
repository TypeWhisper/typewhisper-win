# Privacy Policy

TypeWhisper does not collect telemetry or analytics. Local transcription and text processing run on the user's device.

Audio, transcripts, prompts, or API keys leave the device only when the user explicitly configures and uses a cloud provider or integration.

When a dictation with a cloud provider starts recording, TypeWhisper can already open the connection to that provider, so that the transcription does not wait for it. That request carries no audio, text or API key and goes only to the provider selected for the dictation.

Local history and settings are stored on the user's machine and can be deleted by the user.

## Network connections

Besides the cloud providers and integrations you configure, the Windows app makes these connections:

- **Plugin catalog** (`typewhisper.github.io`): fetched about one minute after every start and then once a day while "Update plugins automatically" is on (the default), and when you open the settings for the first time after a start, open Plugins, Discover or Account & about, or choose "Check for updates". A plain download without account data; plugin packages are then downloaded from the GitHub release URLs listed in the catalog.
- **App update check** (`api.github.com`, `github.com`, `release-assets.githubusercontent.com`): about two minutes after every start (later while a recording or a plugin update is running) and then once a day, and when you choose "Check for updates" in Settings or the tray menu. Lists the releases of the `TypeWhisper/typewhisper-win` repository through the GitHub API and downloads the small release feed file of your update channel from the matching GitHub release. A newer version is announced with a Windows notification; the package itself is downloaded from GitHub only when you choose to install it. Microsoft Store builds do not use it; the Store delivers their updates. A machine-wide (MSI) installation does not check either, because your organization's deployment updates it, unless machine policy sets another `UpdateMode`. Machine policy can also turn the check off for any installation, for example with `UpdateMode` 0 or an `AllowedUpdateChannels` list that excludes the installation's update channel.
- **License activation and validation** (`api.polar.sh`): only if you enter a license key, or if your organization provisions one through machine policy (`ManagedLicenseKey`); a managed key is activated automatically at start and when the policy changes. Activation sends the key, the TypeWhisper organization ID, your computer name as the activation label, the platform (`windows`), the app version and whether this is the Store or direct build. Activations made before TypeWhisper 1.4 can also have your Windows user name in their label until you deactivate them. Validation and deactivation send the key, the organization ID and the activation ID; validation runs at start when due, every 7 days for commercial licenses and every 30 days for supporter licenses, unless your organization turned off automatic online checks.
- **Premium account** (`app.typewhisper.com`): only after you sign in. Sign-in opens your browser; afterwards each request carries your session and a random device ID that is generated locally and stored in the profile folder (`premium-account-device.txt`). While signed in, the entitlement is refreshed at start and then once a day while TypeWhisper runs; after a failed refresh, it is tried again every hour.
- **Model lists of cloud plugins** (the plugin's own provider): an enabled cloud plugin with an API key asks its provider for the available models when its saved list is older than a day, at start and then while TypeWhisper runs. The request carries your API key, but no audio or text. This applies to Cerebras, Claude, Fireworks, Gemini, Groq (only at start), Meta, OpenAI, OpenRouter, Reson8, Smallest.ai, Soniox, Voxtral (Mistral) and xAI; for some of them only in newer plugin versions. xAI and Smallest.ai also load their list of voices.
- **GitHub Copilot**: while the plugin is enabled and connected to an account, the Copilot runtime from GitHub that it contains loads the account's models at every start. It uses the sign-in of the GitHub Copilot CLI.
- **Model and runtime downloads**: when you download a model or choose a graphics card whose runtime is missing, and when a local model loads and some of its files are missing or damaged. The files for dictionary boosting (`github.com`, `huggingface.co`) are the exception: TypeWhisper downloads them by itself once, as soon as the local Parakeet model is on and your dictionary has entries. Machine policy can turn off all of these downloads with `AllowModelDownloads`; Cohere Transcribe follows it completely from plugin version 1.3.3, older versions can still fetch files while they load a model. Depending on the plugin, files come from `huggingface.co`, GitHub releases (`github.com`), `pypi.org`, `download.pytorch.org` and `developer.download.nvidia.com`. An optional Hugging Face token, if you enter one, is sent only to `huggingface.co`.

Your organization can turn off the plugin catalog, the app update check, automatic plugin updates, the model lists and recurring license checks as long as nobody asks for them, with the machine policy `AllowAutomaticOnlineChecks`. See [managed settings](enterprise/windows-managed-settings.md#automatic-online-checks).

## Local data

- **Profile folder**: `%LocalAppData%\TypeWhisper-WinUI` (the public Store beta uses `TypeWhisper-WinUI-StoreBeta`). Settings, dictionary, snippets, workflows, history, license data and plugin data live there.
- **History**: on by default and kept until you delete entries or choose a retention period in Settings; stored in `history.json`.
- **History search index**: not created by default. When an optional module uses History search, a full-text index of your history is kept in `HistorySearch` in the profile folder. It is rebuilt from History, follows its deletions at once, is not included in "Export all data" and is removed by "Delete all data".
- **History audio**: off by default. When on, the audio of eligible dictations is kept in `history-audio` next to the history.
- **Recovery audio**: off by default. When on, recordings are kept in `dictation-recovery` for 30 days by default.
- **Microphone pre-roll**: off by default. When enabled, the microphone stays active between dictations and the newest half-second is held in memory. Idle audio is not saved or uploaded. Starting a dictation includes that prefix in the recording; locking the screen, sleeping, disconnecting the session, or using Remote Desktop releases the idle microphone and clears the buffer.
- **Spoken input for optional modules**: when an optional module asks for a spoken input, the microphone records until the input ends. The audio is transcribed by your dictation transcription provider, as for a dictation, and is not saved. The text goes to the module, not to History.
- **License keys, the Premium account session and plugin API keys** are stored encrypted with Windows Data Protection for your Windows user account.

Settings > Advanced > Support diagnostics can export a local JSON support report.
It includes app and system details, microphone names and access status, model and
plugin state, workflow metadata, selected behavior settings, data counts,
machine policy names with their validation findings and non-sensitive values
(numbers and technical identifiers; a managed license key appears only as set,
unknown registry names only when they are plain identifiers), and retained
diagnostic log entries. Microphone names appear as shown in Windows and
may include the owner's name, for example for Bluetooth devices.
The report excludes API keys, audio, transcripts, workflow names and prompts,
app and website bindings, and file paths. Collection failures contain only the
affected section, exception type, and HRESULT.
Ambiguous identifiers containing directory separators or Windows drive prefixes
are omitted, including model IDs that use slash-separated namespaces.

The support report remains available when diagnostic logging is off; in that
case it contains no log entries. The separate JSON Lines log export remains
available while logging is on. Neither export is sent automatically.
