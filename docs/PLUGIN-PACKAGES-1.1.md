# Plugin packages for TypeWhisper 1.1

The WinUI catalog is shown to users as **Plugins**. Hosts from 1.3 read
`https://typewhisper.github.io/typewhisper-win/plugins-v3.json`, the only feed that
publication writes. `plugins-v2.json` serves 1.1 and 1.2 hosts and stays frozen: those
hosts run on .NET 10 and cannot load packages built for .NET 11. The older `plugins.json`
URL serves 1.0 clients and must not be overwritten with portable packages.
There is no community feed or fallback to the legacy catalog in the 1.1 host.
Previously published 1.0 plugin packages and the legacy feed remain unchanged for 1.0 users.

## Plugin-owned builds and tests

Each plugin owns its project, tests, manifest and complete output folder. The application
does not reference provider assemblies or copy provider-specific dependencies itself.
Portable build descriptors live under `plugins/*/portable.proj`.
Each descriptor builds and supplies its own folder. `eng/PortablePlugin.targets` copies that output
to the development bundle. Independently distributed plugins do not need a descriptor
in the application repository; they only need to provide the package described below.

NuGet package versions are not declared in plugin projects. `Directory.Packages.props` at the
repository root manages every version centrally, and a `PackageReference` in a plugin or test
project names the package only. A plugin that has to stay on another version sets
`VersionOverride` on its reference and says why, as `TypeWhisper.Plugin.GemmaLocal` does for LLamaSharp.

Providers have independent `Tests/*.csproj` suites where supplied. Run one suite directly
with `dotnet test`, or use `eng/Test-WinUIHeadless.ps1`, which discovers plugin-owned
test projects alongside the SDK/host and presentation checks. Tests do not require
Computer Use, a desktop, downloaded models, or live API credentials.

The Plugins workflow builds only packages with changes under their own directory
on pull requests and pushes to `main`. A changed source under `plugins/shared/`
counts for every package whose project links it (see `plugins/shared/README.md`).
Shared SDK, host and workflow edits do not expand that build matrix. For a full
cross-plugin compatibility sweep, start Plugins manually with **Run workflow**.
Manifest validation and the separate headless test suites still run normally.

A portable package is a folder containing:

```text
manifest.json
Provider.dll
Provider.deps.json
other managed dependencies
runtimes/win-x64/native/...
runtimes/win-arm64/native/...
Localization/...
```

The assembly and entry class are declared in `manifest.json`. The host supplies the SDK
assembly. Package the folder's **contents** at the ZIP root, without an additional wrapper
directory. Do not include model downloads, API keys, user settings, or test binaries.
NVIDIA Parakeet bundles its CTC component under
`Dependencies/com.typewhisper.parakeet-ctc/`; it is not a separate installable integration.

The package manager is provider-independent. WinUI connects portable transcription,
LLM, text-processing, speech, speaker diarization, explicit memory context and action capabilities.
NVIDIA Parakeet retains its dedicated local-model adapter. Installing a package
does not by itself implement an application UI for every possible SDK capability.

## Host-rendered settings and models

The host supplies `IPluginHostServices.Localization` from each package's
`Localization/<language-tag>.json` files. Lookup follows the selected UI culture and
its parents (`zh-CN` includes `zh-Hans`), then English, then the requested key.
Files may use literal English keys or symbolic keys with an `en.json` mapping.
Adding a language does not require changing provider code. Missing or malformed
optional translations retain the English fallback.

Settings with inline English/German fallbacks use the source-linked
`plugins/shared/PluginLocalization.cs` helper. It consumes package translations on
the current host and preserves those fallbacks on older hosts without requiring a
new SDK contract. Include the JSON files in both build output and the staged ZIP.
The resource path supports Japanese and Simplified Chinese; each package still
needs its own reviewed translations before it can claim complete coverage.

`IPluginTextSettings` supplies bounded text fields. A `PluginTextSetting` is single-line
by default; set `IsMultiline = true` for word lists or other multiline input. Credentials
belong in the plugin's credential settings rather than a text field.

Portable transcription engines that expose `SupportsModelDownload` use the SDK's
`IsModelDownloaded`, `DownloadModelAsync` and `LoadModelAsync` methods. Plugin settings
show actual asset state and reported progress, including when the provider is not yet
ready. Downloading does not select or load a model: the user chooses **Use model**
afterwards. Cancellation and shutdown wait for the plugin operation to finish.

Model commands are bound to the captured package activation and engine instance.
`IModelDownloadRequirementsProvider` prerequisites are displayed and rechecked before
download; unmet required prerequisites block the request. Generic credential/license
editors for these prerequisites remain future work. The host never assumes license
acceptance or invents a credential.

## Speaker diarization (plugin API 1.3.0)

`IAudioDiarizationProvider` tells who spoke when in a recording. It separates voices; it
does not identify people. Names and semantics follow the macOS Plugin SDK
(`SpeakerDiarizationProviderPlugin`):

- `DiarizationProviderId` and `DiarizationProviderDisplayName` identify the provider;
  the ID is unique among diarization providers.
- `AreDiarizationModelsInstalled`, `PrepareDiarizationModelsAsync(progress, ct)`,
  `DeleteDiarizationModelsAsync(ct)` and `UnloadDiarizationModelsAsync()` manage the
  provider's models. `DiarizationModel` names them and their size for the host's model
  card in the plugin settings.
- `DiarizeAsync(PluginDiarizationRequest, progress, ct)` receives mono PCM samples (16 kHz
  in this host), the source file path when there is one, an optional language and an
  optional fixed speaker count, and returns `PluginSpeakerTurn`s: a provider-local label
  such as `S1`, start and end in seconds, and an optional confidence. Turns of different
  speakers may overlap. `PluginDiarizationResult` may also carry one voice embedding per
  label and the model that produced them.
- `SupportedSpeakerCounts` lists the fixed counts the provider accepts; the default null
  means automatic detection only, and the host rejects a count outside the range before
  the call. Classified failures throw `PluginDiarizationException`.

The host applies the managed policy before audio reaches a provider. Diarization receives
the same audio as transcription, so a provider whose manifest declares a locality other
than `local` follows `AllowCloudTranscription`, and model downloads follow
`AllowModelDownloads`. A manifest category `diarization` counts as an audio capability
when the policy judges a remote package as a whole. Plugins that implement the interface
declare `minHostVersion` `1.3.0`.

## Transcription purpose and former model IDs (plugin API 1.3.1)

`TranscriptionRequestContext.Purpose` tells a transcription engine what the host transcribes,
like the macOS SDK's `PluginSpeakerLabels.areRequested` and `PluginVerbatimTranscript.isRequired`:

- `Dictation` for the final text of a dictation, also one started through a workflow shortcut
  or `POST /v1/dictation/start`, its local live preview, the start of its live stream and the
  retry of a failed dictation. A provider may return the text cleaned up, for example without
  filler words, and should leave speaker labels out. AssemblyAI 1.4.0 sends such dictations to
  its Dictation API in the Dictation mode.
- `Verbatim` for everything else: file transcriptions, watch folders, recordings, the HTTP
  API's transcription routes, dictionary training and module spoken input. Hosts before 1.3.1
  report `Verbatim` for every request.

The value flows with the call (an `AsyncLocal`), so chunked and retried requests keep it. A
plugin reads it in the call the host made. For engines the host runs in a worker process,
`IsolatedTranscriptionEngine` sends it with each request and the worker sets it again.

`PluginModelInfo.FormerIds` lists IDs a model had before, such as a retired cloud model it
replaces. A workflow's own transcription model or an HTTP API request's `model` that names a
former ID uses the current model, and the workflow editor shows and saves the current ID. The
plugin must still accept a former ID in `SelectModel`.

A setting with `VisibleWhen` is also hidden while the setting its condition reads is hidden, so
a choice that only applies to another choice hides with it.

Plugins that read the purpose or set `FormerIds` declare `minHostVersion` `1.3.1`; older hosts
lack these members.

## Downloads the organization refuses

Managed devices can turn off model and runtime downloads (`AllowModelDownloads`). The host then
refuses `DownloadModelAsync` itself. A plugin that also downloads while it loads, repairs or
switches something asks the host before each download:

```csharp
if (host.GetSetting<string>(PluginHostSettings.ModelDownloadRefusal) is { } refusal)
    throw new InvalidOperationException(refusal);
```

- The value is the reason to show, or null when downloads are allowed. The host answers this
  reserved name itself; a value saved under it is ignored, and `SetSetting` with it throws.
- Hosts that do not know the name answer null. The constant is compiled into the plugin, so a
  newer SDK does not raise `minHostVersion`.
- Use the text unchanged as the exception's message. The host then reports the organization's
  rule instead of a failed plugin.
- Ask again before every request of a longer download, because the rule can change at any time.
  Delete nothing that cannot be downloaded again, and use files that are already there.
- Engines in the transcription worker get the same answer. There the host also checks
  `IsModelDownloaded` and does not load a model with missing files.

## Get API key button

The host renders **Get API key** beside its API key field and opens
`https://app.typewhisper.com/go/api-key/<slug>`, which redirects to the provider. A plugin
needs no code for it: its ID and the slug of its add-on page on typewhisper.com are listed in
`src/TypeWhisper.Presentation/ApiKeyPages.cs`. A new plugin with `IApiKeyPlugin` is added there
once the redirect exists, or to the exceptions in `ApiKeyPagesTests` when its key has no single
provider, as with OpenAI Compatible.

Optional Hugging Face token fields of local models get **Get token** the same way. They are
listed there by plugin ID and the ID of the text setting or download requirement.

## Secret text settings (plugin API 1.3.2)

The host renders one masked API key field per plugin. A plugin that needs a second secret,
such as the API key of Microsoft AI's backup endpoint, returns a `PluginTextSetting` with
`Kind = PluginTextSettingKind.Secret`:

- The host shows a masked field that starts empty and never displays the setting's `Value`,
  so the plugin returns an empty value and keeps the secret with `StoreSecretAsync`.
- A save passes what the user typed. An empty value means the user typed nothing, and the
  stored secret stays; the plugin offers its own settings action to remove it.
- `Placeholder` can say that a secret is stored, for example "Saved securely".

Plugins that use it declare `minHostVersion` `1.3.2`, because older hosts show the field as
plain text.

## Premium access (plugin API 1.4.0)

A plugin that needs TypeWhisper Premium reads the access through `IPluginHostServices`:

- `HasPremiumAccess` is true with a commercial license or a Premium account, and
  `HasCommercialLicense` with a commercial license the host verified itself. This is what the
  Premium page shows. A plugin that gates a feature also checks the signed entitlement where it
  can, because a check only in the host is easy to bypass.
- `SignedPremiumAccountEntitlement` is the account entitlement exactly as the server signed it:
  the claims as JSON and their P-256 signature (IEEE P1363, SHA-256), both base64url without
  padding, joined by a dot. It is null while no account is signed in.
- `ShowPremiumAccess()` opens the Premium page.
- `PremiumAccessChanged` is raised on the UI thread after any of these values changed. The
  host drops the handlers of a package once it releases the package.

Older hosts report no access. Plugins that rely on it declare `minHostVersion` `1.4.0`.

## Several spoken languages (plugin API 1.4.1)

The user can select several spoken languages, in order of preference, for a model that accepts
them. What a transcription engine gets:

- **Automatic detection:** `TranscribeAsync` or `TranscribePcmAsync` with `language` null.
- **One language:** the same methods with that language.
- **Several languages:** the methods with language hints, with every selected language that
  `SupportedLanguages` lists, in the user's order. An engine without a language list gets all of
  them.

A regional selection such as `en-US` arrives as `en` at an engine that lists only `en`.

An engine opts in for the selected model and implements the matching methods:

| Audio | Property | Methods |
| --- | --- | --- |
| WAV, such as cloud providers | `ITranscriptionEnginePlugin.SupportsLanguageHints` | `TranscribeWithLanguageHintsAsync`, and `TranscribeStreamingWithLanguageHintsAsync` if it streams progress |
| Live stream | `ITranscriptionEnginePlugin.SupportsLanguageHints` | `StartStreamingWithLanguageHintsAsync`, or `StartStreamingWithLanguageHintsAndPromptAsync` with dictionary terms |
| PCM samples, such as local models | `IPcmTranscriptionEnginePlugin.SupportsPcmLanguageHints` | `TranscribePcmWithLanguageHintsAsync` |

Without the opt-in the spoken-language picker offers one language at a time, and an engine that
is asked for several, for example by a workflow that uses this model, gets the first one it
lists. Do not opt in for a model that only takes one language: use the default instead of sending
the first hint yourself, so the user sees what the model does. A streaming session gets an empty
list for automatic detection and one entry for one language. The local API can also send a single
hint through the hint methods.

Opting in does not raise `minHostVersion`:

- The WAV and streaming members are part of plugin API 1.1. Hosts before 1.4.1 offer at most two
  languages there.
- Hosts before 1.4.1 do not know the PCM members. They offer one language and pass it to
  `TranscribePcmAsync` or `TranscribePcmWithPromptAsync`. Implement `SupportsPcmLanguageHints` and
  `TranscribePcmWithLanguageHintsAsync` as public members: with explicit interface implementations
  (`bool IPcmTranscriptionEnginePlugin.SupportsPcmLanguageHints`) the plugin does not load in
  these hosts.

### Plugins only Premium can download

The catalog lists such plugins under `premiumPlugins` beside `plugins`, so hosts before 1.4,
which only read `plugins`, keep reading the catalog. An entry there must point to its own
archive on the account server, `https://app.typewhisper.com/v1/plugins/<id>/<version>/<file>.zip`,
and carry its `sha256` and `size` like every other entry. The host downloads it with the account
session while it grants Premium, otherwise with the commercial license and this PC's
activation, follows no redirect, and checks it against the catalog. Without access, Discover
offers the Premium page instead of an installation, and updates skip the plugin. Such an entry
in `plugins` makes the host reject the catalog.

## Dictation field (plugin API 1.4.0)

A cloud engine can fit the text to the field a dictation goes into, the way Speechify's Homer
uses the text around the cursor. `TranscriptionRequestContext.DictationField` holds an
`IDictationFieldReader` while the host starts the live stream of a dictation:

- `ReadAsync(maximumCharacters, ct)` reads the focused field of the app the user dictates into
  and returns a `DictationFieldContext`: `AppName`, `ProcessName`, `IsSearchField`, and up to
  `maximumCharacters` before and after the cursor, without a selection, which the dictation
  replaces. A password field and a field without readable text give the app with empty text.
  Null means the app is no longer in front or the read took longer than 500 ms.
- The host offers a reader only for a dictation into the window it started in, and only while
  the managed settings let the engine receive text. Recordings, files, the HTTP API, workflows
  that send the text to another app or an action, dictation target plugins and preview-only
  streams get null.
- The value flows with the call like the purpose. A plugin reads it in the streaming call,
  before its first await that may complete asynchronously, and keeps the reader for the session.

The text belongs to another app. A plugin reads it only when the user turned that on in the
plugin's settings, sends it only to its own service and neither logs nor stores it.

A plugin that declares a `minHostVersion` below `1.4.0` reads the property in a separate method
and treats `MissingMemberException` and `TypeLoadException` as null, since older hosts lack it.

## Lifecycle

`ITypeWhisperPlugin.ActivateAsync(host)` loads resources when the provider is enabled.
The host drains requests before `DeactivateAsync()` and then calls `Dispose()` and
releases the collectible assembly context. Native DLLs can remain mapped until process
exit; an unload request is not a guarantee of immediate file deletion.

A plugin may additionally implement `IPluginInstallationLifecycle`:

```csharp
public Task OnInstallAsync(PluginInstallationContext context, CancellationToken ct)
{
    context.Progress?.Report(new("Preparing plugin resources…", 0.25));
    // Prepare plugin-owned data. context.PreviousVersion identifies an update.
    // Be idempotent and cancellation-aware. Do not load transcription models here.
    return Task.CompletedTask;
}

public Task OnUninstallAsync(PluginInstallationContext context, CancellationToken ct)
{
    context.Progress?.Report(new("Releasing plugin registrations…"));
    // Clean up plugin-owned registrations. Preserve settings, secrets and model files.
    return Task.CompletedTask;
}
```

The host renders plugin-provided status as plain text during installation and uninstallation. Optional step progress is between zero and one; omit it when the duration is unknown. Reports must never include credentials. Download, verification, extraction and unloading also have host-provided status messages.

These methods default to no-ops and are independent of activation. Install hooks run
after download, size/hash checks, safe extraction and manifest validation, before the
installation is committed. No hook runs while browsing the catalog. An install-hook
failure keeps the previous installation registered. An uninstall-hook failure leaves
the plugin installed and disabled. Hook-created external side effects cannot be rolled
back by the host, so plugins must make preparation retryable and avoid modifying data
that the currently running version still needs. Hooks run as trusted in-process code.

Updates use immutable package directories and become active at the next launch.
Uninstallation unregisters the disabled package immediately; unused binaries are
collected at startup. Settings, secrets and downloaded models remain available for
reinstallation. Removing the selected provider never silently switches to another
provider or starts sending audio to a cloud service.

The isolated WinUI development profile stores an atomic `PluginPackages/installed.json`
index. Bundled providers are imported once; an empty index is intentional and must not
reinstall removed providers on the next dev build. Later provider changes must be
installed as package updates; copying new files into the dev bundle is not an update
of an already imported installation.

## Catalog contract

The feed accepts an array of entries, or an object with a `plugins` array. Each entry
uses these field names:

- `id`, `name`, `version`, `minHostVersion`, `author`, `description`, `categories`
- `downloadUrl`: absolute HTTPS URL of the ZIP
- `sha256`: hexadecimal SHA-256 of the exact ZIP bytes
- `size`: exact ZIP size in bytes, up to 1 GiB
- `platforms`: array containing `windows`
- `supportedArchitectures`: explicit array such as `["x64", "arm64"]`

IDs must be unique and match the package manifest. The manifest version must match
the catalog version. The host rejects incompatible architecture/host versions,
WPF assemblies, incomplete downloads, checksum mismatches and unsafe ZIP paths.
Packages built from this repository target `net11.0` and declare `minHostVersion`
`1.3.0`, the host contract of TypeWhisper 1.3. Hosts before 1.3 run on .NET 10 and
cannot load a `net11.0` assembly; that minimum makes them refuse the package before
loading it. Packages built for `net10.0` keep loading in 1.3 hosts. Staging refuses a
package whose minimum is lower than `1.3.0`. Each feed holds one entry per ID; new
versions go to `plugins-v3.json` only, so 1.2.x installations keep the last version
`plugins-v2.json` lists.
A checksum establishes consistency with this HTTPS feed; the UI does not present it
as a publisher signature or a sandbox. Production publishing/attestation policy remains
a separate release decision.

The v2 feed and portable archives are published. Discover shows a retryable state
when the feed is unavailable, while installed providers remain available.
See [Plugin releases](PLUGIN-RELEASES.md) for publication and public-download verification.

## Declarative package dependencies and preview (1.1)

Declare required package IDs in `bundledDependencies` and ship each complete child folder at
`Dependencies/<id>`. The store validates identity and compatibility without knowing provider names.
Mark internal component manifests with `isInternalDependency: true`; they cannot be installed as
standalone integrations. The parent owns their distribution/removal. This declaration does not
implicitly activate dependency capabilities or call their hooks; the parent integration still owns
runtime initialization and cleanup.

`ITranscriptionEnginePlugin.MaximumAudioUploadBytes` limits encoded WAV uploads, including the
header. `SupportsLocalLivePreview` explicitly permits repeated local PCM snapshots and defaults
to false. The WinUI host also requires PCM support and local package metadata for generic preview;
`SupportsStreaming` alone does not mean that a cloud streaming transport is connected.
Groq remains file-based. Deepgram supports the complete streaming contract described below.

Existing installations are not overwritten by development builds: use a package
update to adopt changed declarations. Resolve current versions from committed
manifests and the published feed rather than an old example version. Independent
package tests run without provider credentials and exercise generic installation APIs.

## Keep the legacy catalog and packages independent

Current portable providers use `manifest.json` in both source and package output.
Previously published legacy manifests and packages remain immutable;
portable packages, including Deepgram, evolve independently without replacing
those historical release assets.

Publishing portable plugins requires separate ZIP assets and entries containing their actual
URLs, sizes and SHA-256 hashes. Do not replace existing release assets or edit `plugins.json`
or `plugins-v2.json` when publishing `plugins-v3.json`. Local development installation is not publication.

## Catalog publication and updates

Read the public feed for the current inventory.

Publish through the **Release plugins** workflow described in
[Plugin releases](PLUGIN-RELEASES.md): one plugin version per run, released under the
tag `plugin-<ID suffix>-v<version>` as a plain, non-latest GitHub release. Do not create
new dated `plugins-winui-YYYYMMDD` bundles or prereleases.

`eng/Build-PortablePluginCatalog.py` remains the staging step underneath that workflow.
It builds the selected portable project in a clean Windows checkout and stages the ZIP
archive plus catalog JSON; `eng/Prepare-PluginRelease.py` wraps it with the tag-derived
selection and package tests. The current feed can use either supported top-level shape: a
plugin array or an object containing a `plugins` array. Keep the downloaded feed and
staging output outside the source checkout, which must have no uncommitted or untracked
files. A changed plugin must have a higher three-part numeric version than the published
entry; a plugin whose version already exists in the current feed is retained unchanged,
so bump its manifest version before publishing changed binaries. The `--exclude-id`
option exists for local catalog experiments only; publication rejects staged output that
removes entries.

Publication verifies every public download against its staged size and SHA-256, then
updates only `plugins-v3.json` on `gh-pages` and requests the GitHub Pages build.
Previous release assets, the frozen `plugins-v2.json` and the legacy `plugins.json` stay
intact. While `plugins-v3.json` does not exist yet, the first publication seeds it from
`plugins-v2.json`: every entry whose `minHostVersion` a 1.3 host accepts (all published
`net10.0` packages) carries over unchanged, so 1.3 hosts see the full catalog, and
already published versions count as published. The entry schema is the same in both feeds.

The 1.1 feed uses `categories`, an array of capability IDs. For example, Groq declares
`["transcription", "llm"]`. The staging script normalizes older singular `category`
metadata into this feed field. Published 1.0 packages retain their existing manifest contract.

## Live cloud transcription

Deepgram 1.1.2 supports live PCM16 mono 16 kHz audio in the WinUI host. The host
retains its runtime lease until the session is finalized or canceled, bounds its audio
queue, and uses the complete saved capture for batch fallback after a transport failure.
A successful live session supplies the final transcript directly, without a second upload.
Live text disabled keeps the existing post-recording request path. Groq remains file-based.

`SupportsStreamingCompletion` opts into the host's complete-result contract in addition to
`SupportsStreaming`: `FinalizeAsync` must await all final segments, and an interrupted stream
must fail. Older packages without this capability remain on the post-recording path.

When `SupportsStreamingForPrompt` rejects the dictionary prompt, a provider can still return
true from `SupportsStreamingPreviewForPrompt`. The host then opens the live session without
the prompt and uses it only for live text; after stopping it transcribes the complete
recording with the dictionary for the final text. ElevenLabs uses this because its realtime
API quotes transcripts with keyterms, and AssemblyAI for dictionaries beyond its streaming
limits. Hosts that predate the member never call it, so such dictations keep the
post-recording path without live text and no new minimum host version is needed.

Deepgram uses `language=multi` for Auto in streaming, and the explicit language otherwise.

Protocol references: [CloseStream](https://developers.deepgram.com/docs/close-stream),
[multilingual streaming](https://developers.deepgram.com/docs/language-detection).

Validate native restart and live microphone transcription for the selected package versions.

## Connection before the transcription (plugin API 1.4.2)

When a dictation starts recording, the host calls `ITranscriptionEnginePlugin.PrepareConnectionAsync`
of the selected engine, unless a live stream is to supply the final text. A cloud engine can open its
connection there, so that the transcription does not wait for DNS, TCP and TLS:

- Use the `HttpClient` that sends the transcription; another client has its own connections.
- Send no audio, text or API key, contact only the server the transcription goes to, and do nothing
  while the plugin is not configured.
- Return without an exception when the server cannot be reached. The transcription opens its own
  connection and reports the reason.

The call runs beside other calls to the plugin and is cancelled after 10 seconds or when the package
is disabled or unloaded. The plugins in this repository use `plugins/shared/ConnectionWarmup.cs`.

Implementing it does not raise `minHostVersion`: older hosts never call it. Implement it as a public
member, because the plugin does not load in these hosts with an explicit interface implementation.

## Newer versions of a model (plugin API 1.4.4)

A plugin update can bring better files for a model the user has already downloaded. Keep loading the
installed files, also offline, and let the host offer the new ones. `ITranscriptionEnginePlugin` has
these members for it:

- `ModelUpdateBytes` returns the download size while only the older files are installed, otherwise
  null. It is called often, so it reads only what is on this PC.
- `ModelUpdateSummary` says in one English sentence what the new files do better.
- `DownloadModelUpdateAsync` downloads and verifies the new files beside the installed ones. The host
  runs it beside other calls: a transcription with the same model must not wait for it, and the
  installed files stay untouched. Disabling or unloading the package cancels it.
- `FinishModelUpdateAsync` runs while the engine does nothing else. It loads the model again if it is
  loaded and deletes the files that were replaced. It can be missing after a download, when the app
  was closed, so the next load has to take the newer files by itself.

The host never downloads a newer version on its own. Implementing these members does not raise
`minHostVersion`. Implement them as public members, as for the connection above.

## Voices of speakers (plugin API 1.4.3)

A diarization provider can describe voices, so that the host recognizes somebody the user has named in a later
recording. `IAudioDiarizationProvider` has these members for it:

- `SpeakerVoiceFingerprint` names the model and how its prints are made, or is null when the provider
  cannot do it. Change it whenever new prints cannot be compared with older ones.
- `DescribeSpeakerVoicesAsync(request, turns, progress, ct)` returns one print per speaker label: an
  embedding that the host compares by cosine similarity. Leave out parts where several people speak at
  once, and speakers who say too little.
- `SpeakerVoiceModel`, `IsSpeakerVoiceModelInstalled` and `PrepareSpeakerVoiceModelAsync(progress, ct)`
  are for a model of its own. The host downloads it when a voice is to be recognized for the first time,
  not together with the diarization model. `DeleteDiarizationModelsAsync` removes it as well.

Voice prints are biometric data. The host asks only providers that are `local` and only when the user
wants a voice to be recognized, keeps the prints on the PC and logs nothing about them. Plugins neither
store nor log them.

Implementing the members does not raise `minHostVersion`: older hosts never call them. Implement them as
public members, because the plugin does not load in these hosts with explicit interface implementations.
