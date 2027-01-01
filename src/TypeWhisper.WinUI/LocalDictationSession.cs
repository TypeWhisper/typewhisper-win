using TypeWhisper.Core.Interfaces;
using TypeWhisper.Presentation;
using RecordingMode = TypeWhisper.Presentation.RecordingMode;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.WinUI.Platform;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.PluginHost;

namespace TypeWhisper.WinUI;

// Initial local vertical slice: reuses the existing capture implementation and
// Parakeet configuration. Uses portable providers and host-rendered settings.
internal sealed partial class LocalDictationSession : IAsyncDisposable
{
    private readonly AudioRecordingService _audio;
    private readonly SoundService _sounds = new();
    private readonly AudioDuckingService _ducking = new(WinUIProfile.DataPath("audio-ducking.json"));
    private readonly RecordingAudioEffects _effects;
    private readonly LocalLivePreview _livePreview = new();
    private StreamingDictation? _cloudStream;
    private readonly DictationPluginServices _plugins;
    internal WinUIPluginPackages Packages => _plugins.Packages;
    internal LocalCtcVocabulary CtcVocabulary => _plugins.Vocabulary;
    internal event Action<string> EngineNotice
    {
        add => _plugins.EngineNotice += value;
        remove => _plugins.EngineNotice -= value;
    }
    private bool _ctcAtStart;
    private Task<DictationDictionarySnapshot>? _dictionarySnapshot;
    private Task<DictationSnippetSnapshot>? _snippetSnapshot;
    private bool _boostVocabulary;
    internal DictationOutputPreferencesStore OutputPreferences { get; } = new(WinUIProfile.DataPath("dictation-output.json"));
    internal RecordingModePreferencesStore RecordingModePreferences { get; } = new(WinUIProfile.DataPath("recording-mode.json"));
    internal string? SelectRecordingMode(RecordingMode mode)
    {
        if (!CanChangeProvider || !_gate.Wait(0)) return Loc.T("Finish dictation before changing recording mode.");
        try { return RecordingModePreferences.Save(mode); }
        finally { _gate.Release(); Changed?.Invoke(); }
    }
    internal DictationTextPreferencesStore TextPreferences { get; } = new(WinUIProfile.DataPath("dictation-text.json"));
    /// <summary>Whether the active model takes several spoken languages at once.</summary>
    internal bool AcceptsLanguageHints => UsesRegistryProvider ? ActiveRegistryProvider?.SupportsLanguageHints == true : Models.AcceptsLanguageHints;
    internal TranscriptionTaskPreferencesStore TranscriptionTaskPreferences { get; } = new(WinUIProfile.DataPath("transcription-task.json"));
    internal bool SupportsTranslation => UsesRegistryProvider ? ActiveRegistryProvider?.SupportsTranslation == true : Models.SupportsTranslation;
    private TranscriptionTask _taskAtStart;
    private string _engineAtStart = "";
    private string? _modelAtStart;
    internal string? SelectTranscriptionTask(TranscriptionTask task)
    {
        if (!CanChangeProvider || !_gate.Wait(0)) return Loc.T("Finish dictation before changing the task.");
        try
        {
            if (task == TranscriptionTask.Translate && !SupportsTranslation)
                return Loc.T("This model does not support translation to English. Choose a compatible model first.");
            return TranscriptionTaskPreferences.Save(task);
        }
        finally { _gate.Release(); Changed?.Invoke(); }
    }
    private DictationTextPreferences _textAtStart = new();
    private DictationOutputPreferences _outputAtStart = new();
    internal event Action<DictationOutputResult, WorkflowHelp?>? ReviewRequested;
    internal event Action<string>? OutputWarning;
    internal event Action<Guid>? OutputCompleted;
    internal bool LivePreviewEnabled { get; set; } = true;
    // Availability describes the host's connected preview path, not just an SDK streaming declaration.
    private bool ModelSupportsLiveTranscription => UsesRegistryProvider
        ? ActiveRegistryProvider is { SupportsStreaming: true } || (ActiveRegistryProvider is { SupportsPcm: true, SupportsLocalLivePreview: true } preview && PackageIsLocal(preview.PluginId))
        : Models.SupportsLocalLivePreview;
    // The captured task applies from recording through processing and its error state.
    internal bool SupportsLiveTranscription => ModelSupportsLiveTranscription &&
        (_audio.IsRecording || _phase is DictationPhase.Processing or DictationPhase.Error ? _taskAtStart : TranscriptionTaskPreferences.Current)
            == TranscriptionTask.Transcribe;
    internal string LivePreviewText { get; private set; } = "";
    internal event Action? LivePreviewChanged;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _silenceTimer;
    private volatile SilenceAutoStop? _silence;
    private readonly System.Diagnostics.Stopwatch _silenceClock = new();
    internal DictationAudioPreferences AudioPreferences { get; private set; } = new();
    internal string? AudioPreferencesError { get; private set; }
    private static readonly string AudioPreferencesPath = WinUIProfile.DataPath("audio.json");

    internal string? SaveAudioPreferences(DictationAudioPreferences preferences)
    {
        if (_disposed) return Loc.T("Audio preferences are unavailable during shutdown.");
        try
        {
            preferences = preferences.Validated();
            AtomicFileWriter.WriteAllText(AudioPreferencesPath, System.Text.Json.JsonSerializer.Serialize(preferences));
            AudioPreferences = preferences;
            // The setter waits for the capture lock, which the microphone warm-up holds while the app starts.
            if (_audio.MicrophonePrerollEnabled != preferences.MicrophonePrerollEnabled)
                _audio.MicrophonePrerollEnabled = preferences.MicrophonePrerollEnabled;
            AudioPreferencesError = null;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return AudioPreferencesError = Loc.T("Could not save audio preferences: {0}", ex.Message); }
    }
    internal HistoryRetentionController HistoryRetention { get; }
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _retentionTimer;
    private bool _applyingRetention;
    private async Task ApplyHistoryRetentionAsync()
    {
        if (_disposed || _applyingRetention) return;
        _applyingRetention = true;
        try
        {
            var error = await Task.Run(HistoryRetention.ApplyAsync);
            if (!_disposed && error is not null && _phase == DictationPhase.Idle) SetStatus(error, DictationPhase.Idle);
        }
        finally { _applyingRetention = false; }
    }
    private readonly IHistoryService _history;
    internal HistoryReader HistoryReader => new(_history);
    /// <summary>History edits and deletions for the History window and the local API; deletions reach History sync.</summary>
    internal HistoryActions HistoryActions => WinUICloudSync.CreateHistoryActions(_history);
    private readonly ClipboardTextInserter _inserter;
    private readonly OperationGate _gate = new();
    private LocalTranscriptionPlugin _transcriptionPlugin => _plugins.Models;
    internal LocalTranscriptionPlugin Models => _transcriptionPlugin;
    internal PortablePluginRuntimeRegistry PluginRuntime => _plugins.Runtime;
    internal IReadOnlyList<PortableLlmProvider> LlmProviders => PluginRuntime.LlmProviders;
    internal Task<string> ProcessLlmAsync(string selectionId, string systemPrompt, string text, string model, CancellationToken ct) =>
        ProcessLlmAsync(selectionId, systemPrompt, text, model, ct, null);
    /// <param name="limit">How long a dictation waits for the answer. It counts once the model is loaded, which can take longer the first time.</param>
    private async Task<string> ProcessLlmAsync(string selectionId, string systemPrompt, string text, string model, CancellationToken ct, TimeSpan? limit)
    {
        ct.ThrowIfCancellationRequested();
        // Give foreground workflows priority over cancellable settings downloads.
        await LocalLlmDownload.CancelAndDrainAsync();
        // The registry checks the provider; the model is known only here, so an enforced pair is completed here.
        if (PluginRuntime.LlmRefusal(selectionId, model) is { } refused) throw new ManagedPolicyDeniedException("llm", refused);
        // A chat completion has no side effects, so a rate limit or server error is retried before the workflow fails.
        // Judged again inside the lease before every attempt: a pair enforced meanwhile wins over a queued request or a
        // retry. The registry cancels the running attempt once the pair no longer allows this model.
        return await PluginRuntime.UseLlmAsync(selectionId, (provider, token) =>
        {
            return limit is { } allowed ? WorkflowRequests.RunAsync(allowed, Request, token) : Request(token);
            Task<string> Request(CancellationToken requested) => PluginRequestRetry.RunAsync(provider.PluginId, attempt =>
            {
                if (PluginRuntime.LlmRefusal(selectionId, model) is { } refusedNow) throw new ManagedPolicyDeniedException("llm", refusedNow);
                return provider.ProcessAsync(systemPrompt, text, model, attempt);
            }, requested);
        }, ct, model);
    }
    private string _providerId = "local";
    internal bool UsesRegistryProvider => _providerId != "local";
    private static string RegistrySelectionId(string id) => id == "groq" ? CloudTranscriptionPlugin.PluginId : id;
    private PortableTranscriptionProvider? ActiveRegistryProvider => _shownDuringLoan is { Provider: { } shown } ? shown : PluginRuntime.TranscriptionProviders.FirstOrDefault(provider => provider.SelectionId == RegistrySelectionId(_providerId));
    private readonly Dictionary<string, bool> _packageLocality = new(StringComparer.Ordinal);
    private bool PackageIsLocal(string id)
    {
        if (PluginRuntime.IsBuiltIn(id)) return ModuleEngine(id) is not null;
        if (!_packageLocality.TryGetValue(id, out var local))
            _packageLocality[id] = local = PortablePluginPackage.ReadManifest(Packages.Store.Resolve(id)).ResolvedLocality == TypeWhisper.PluginSDK.Models.PluginLocality.Local;
        return local;
    }
    private readonly VocabularyHostServices _selection = new(WinUIProfile.DataPath("Dictation"));
    internal string ActiveModelName => _shownDuringLoan is { } shown ? shown.ModelName : UsesRegistryProvider ? ActiveRegistryProvider is { } provider
        ? provider.ModelsAreLanguagePacks ? provider.Name : provider.Name + " · " + (provider.Models.FirstOrDefault(model => model.Id == provider.SelectedModelId)?.DisplayName ?? Loc.T("No model selected"))
        : Loc.T("Selected provider unavailable") : Models.ActiveModelName;
    internal string? ActiveModelId => _shownDuringLoan is { } shown ? shown.ModelId : UsesRegistryProvider ? ActiveRegistryProvider?.SelectedModelId : Models.ActiveModelId;
    internal string ActiveChoiceId => UsesRegistryProvider ? _providerId + ":" + ActiveModelId : Models.ActiveModelId ?? "";
    internal string ActiveProviderId => _providerId;
    internal string ActiveEngineId => UsesRegistryProvider ? ActiveRegistryProvider?.EngineId ?? RegistrySelectionId(_providerId) : "sherpa-onnx";
    internal IReadOnlyList<DictationProviderOption> DictationProviders
    {
        get
        {
            var providers = new DictationProviderOption[]
            {
                new("local", LocalTranscriptionPlugin.PluginId, "NVIDIA Parakeet", Models.Enabled, true, false,
                    Models.ActiveModelId, Models.Models.Select(model => new DictationModelOption(model.Model.Id, model.Model.DisplayName, model.Downloaded)).ToArray())
                    { Refusal = LocalTranscriptionRefusal() }
            }.Where(provider => Packages.Store.IsInstalled(provider.PluginId)).Concat(PluginRuntime.TranscriptionProviders
                .Select(provider => new DictationProviderOption(SessionProviderId(provider.SelectionId), provider.PluginId, provider.Name, true, provider.Ready, !PackageIsLocal(provider.PluginId),
                    provider.SelectedModelId, provider.ModelsAreLanguagePacks ? OnePack(provider) : provider.ModelStates.Select(model => new DictationModelOption(model.ModelId, model.DisplayName,
                        model.SupportsDownload ? model.Downloaded : provider.Ready)
                    { FormerIds = provider.Models.FirstOrDefault(info => info.Id == model.ModelId)?.FormerIds ?? [] }).ToArray())
                    { Refusal = PluginRuntime.TranscriptionRefusal(provider.SelectionId) })).ToList();
            // A saved selection whose package the policy unloaded stays listed, disabled, with the reason, instead
            // of vanishing from the pickers.
            if (UsesRegistryProvider && providers.All(provider => provider.Id != _providerId) && SelectedPackageRefusal() is { } refused)
                providers.Add(new(_providerId, _selection.GetSetting<string>("ProviderPluginId") ?? RegistrySelectionId(_providerId),
                    _selection.GetSetting<string>("ProviderName") ?? RegistrySelectionId(_providerId), false, false, true, null, []) { Refusal = refused });
            return providers;
        }
    }
    // Language packs work together, so they are one model to choose. Whichever pack was saved somewhere means the same.
    private static DictationModelOption[] OnePack(PortableTranscriptionProvider provider) =>
        (provider.ModelStates.FirstOrDefault(model => model.Downloaded && model.ModelId == provider.SelectedModelId) ?? provider.ModelStates.FirstOrDefault(model => model.Downloaded) ?? provider.ModelStates.FirstOrDefault()) is { } pack
            ? [new(pack.ModelId, provider.Name, pack.Downloaded) { FormerIds = [.. provider.ModelStates.Select(model => model.ModelId)] }] : [];
    internal async Task<string?> SelectProviderModelAsync(string providerId, string modelId)
    {
        await YieldLivePartAsync();
        if (providerId == "local") return await SelectModelAsync(modelId);
        return await SelectRegistryModelAsync(providerId, modelId);
    }
    internal IReadOnlyList<string> SupportedLanguages => UsesRegistryProvider ? ActiveRegistryProvider?.SupportedLanguages ?? [] : Models.SupportedLanguages;
    /// <summary>Whether the spoken-language picker offers automatic detection for the active model.</summary>
    internal bool DetectsLanguage => UsesRegistryProvider || SupportedLanguages.Count == 0;
    /// <summary>Languages a workflow can ask the active model for; a local model without its own list offers every language.</summary>
    internal IReadOnlyList<string> LanguageChoices => UsesRegistryProvider ? SupportedLanguages : SpokenLanguageChoices.For(SupportedLanguages);
    /// <summary>Languages the user can select; a provider without its own list offers every language if it accepts hints.</summary>
    internal IReadOnlyList<string> SelectableLanguages => AcceptsLanguageHints ? SpokenLanguageChoices.For(SupportedLanguages) : LanguageChoices;
    /// <summary>The ordered spoken languages selected for the active provider; empty for automatic detection.</summary>
    internal IReadOnlyList<string> SelectedLanguages => _shownDuringLoan is { } shown ? shown.Languages : !UsesRegistryProvider ? Models.SelectedLanguages : ActiveRegistryProvider is { } provider
        ? LanguagesOf(provider) : [];
    // The languages the active model listens for: those selected, or with automatic detection those of the language packs
    // on this PC. Empty when the model decides among all it knows.
    internal IReadOnlyList<string> SpokenLanguages => SelectedLanguages is { Count: > 0 } selected ? selected
        : UsesRegistryProvider && ActiveRegistryProvider is { ModelsAreLanguagePacks: true } provider ? LivePortableModelSettings.SpokenLanguages(this, provider) : [];

    /// <summary>The ordered spoken languages selected for a provider, whether it dictates or not. Until the user selects
    /// some for one with language packs, the languages of this PC among those of its packs.</summary>
    internal IReadOnlyList<string> LanguagesOf(PortableTranscriptionProvider provider)
    {
        var settings = WinUIPluginPackages.CreateServices(provider.PluginId);
        var hints = provider.SupportsLanguageHints ? EarlierLanguageHints : null;
        return SpokenLanguageSelection.Read(settings, !provider.ModelsAreLanguagePacks || SpokenLanguageSelection.IsSaved(settings) ? hints
            : LanguagePacks.Preset(hints ?? [], LanguagesOfThisPc.Value, LivePortableModelSettings.Packs(provider)));
    }
    private static readonly Lazy<IReadOnlyList<string>> LanguagesOfThisPc = new(() =>
    {
        var profile = (Languages: (IEnumerable<string>)[], Region: "");
        try { profile = (global::Windows.System.UserProfile.GlobalizationPreferences.Languages, global::Windows.System.UserProfile.GlobalizationPreferences.HomeGeographicRegion); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("languages.profile.failed", ex); }
        return LanguagePacks.Likely(profile.Languages.Append(Loc.Language).Append(System.Globalization.CultureInfo.CurrentUICulture.Name), profile.Region);
    });
    /// <summary>Whether the models of the active provider are language packs, which have a list of languages of their own.</summary>
    internal bool UsesLanguagePacks => UsesRegistryProvider && ActiveRegistryProvider is { ModelsAreLanguagePacks: true };
    // Preferred languages saved before each provider had its own selection. They applied only to providers that accept hints.
    private IReadOnlyList<string> EarlierLanguageHints => TextPreferences.Current.PreferredLanguageHints.Split(',', StringSplitOptions.RemoveEmptyEntries);
    /// <summary>What a transcription asks the active model for.</summary>
    internal SpokenLanguageRequest LanguageRequest => UsesRegistryProvider
        ? SpokenLanguageSelection.Resolve(SelectedLanguages, SupportedLanguages, AcceptsLanguageHints) : Models.LanguageRequest;
    /// <summary>The single language a transcription asks for, or "auto", also when several are selected.</summary>
    internal string Language => LanguageRequest.Language;
    private bool CanStartSessionOperation => SessionOperationRefusal() is null;
    internal bool CanChangeProvider => CanStartSessionOperation && !RuntimeIsTaken;
    // Settings use the plugins without the session gate, so nothing gives way to them.
    internal bool CanStartPluginSettingsAction => CanChangeProvider && !PluginRuntime.IsBusy && _gate.CurrentCount > 0;
    internal bool HasActiveUserWork => _fileBusy || _transcribingRecording || RecorderRuns || _recorderReserved || _workflowReserved || IsRecording || _phase == DictationPhase.Processing;
    internal event Action? DictationRequested;
    internal event Action? RecordingStarting;
    /// <summary>Raised with what to do when the user asks for a dictation and no other app is in front to get the text.</summary>
    internal event Action<string>? TargetMissing;
    /// <summary>Raised when the model download policy turned downloads off; running downloads stop.</summary>
    internal event Action? ModelDownloadsRefused;
    internal bool CanSelectModel => !_disposed && !_fileBusy && !_transcribingRecording && !_recorderReserved && !_workflowReserved && !IsRecording && _phase is not (DictationPhase.Processing or DictationPhase.Configuring or DictationPhase.LoadingModel) && !Models.Busy && Models.Enabled && !PluginRuntime.IsBusy;
    private IntPtr _target;
    private OriginalDictationField? _originalField;
    // Setup alone can accept dictation inside this process, while its test field has focus.
    internal Func<IntPtr, Action<string>?>? SetupTestTarget { get; set; }
    private Action<string>? _setupOutputAtStart;
    private DateTime _started;
    private bool _disposed;
    private DictationPhase _phase;
    private TimeSpan _lastDuration;
    private bool _hasConfirmedPreviewText;
    private bool _previewHeardSpeech;
    private string _targetApp = "";
    private uint _targetProcessId;
    private bool _showModelLoadingForDictation;
    internal void ShowLoadingForDictationAttempt()
    {
        // An attempt that can capture right away shows its recording instead.
        if (_phase != DictationPhase.LoadingModel || _disposed || CanCaptureWhileModelLoads) return;
        _showModelLoadingForDictation = true;
        Changed?.Invoke();
    }
    private static string MicrophoneLostText => Loc.T("Microphone disconnected · recording stopped");
    // What to say about the microphone of the dictation being finished when it went away, otherwise empty. Lasts until its
    // outcome is replaced; see SetStatus.
    private string _microphoneLossNotice = "";
    // Set with the Completed phase when Copy to clipboard was chosen, cleared by any other phase.
    private bool _copyChosen;
    // Set with the same phase when a workflow could not tidy up the text.
    private bool _notTidiedUp;
    internal DictationOverlayState OverlayState => new(
        DictationOverlayState.VisiblePhase(_phase, _showModelLoadingForDictation, _earlyCapture, _earlyStopSamples is not null),
        _audio.IsRecording ? _audio.RecordingDuration : _lastDuration, Status, _targetApp, _targetProcessId, RecordingModePreferences.Current, CancelWarning, Cancelled, _copyChosen, WorkflowNameAtStart ?? "", _notTidiedUp, _microphoneLossNotice);
    internal string Status { get; private set; } = Loc.T("Loading local transcription plugin…");
    internal const string DefaultShortcut = "Ctrl+Shift";
    internal string Shortcut { get; set; } = DefaultShortcut;
    // As printed on the keys, for the messages. There can be more than one shortcut.
    private string ShownShortcut => string.Join(", ", ShortcutRules.Split(Shortcut).Select(chord => ShortcutKeys.Display(chord, ShortcutKeys.LayoutCharacter)));
    internal bool IsRecording => !_recorderReserved && _audio.IsRecording;
    // A provider the policy refuses is not ready even while its package stays loaded: file transcription, the API
    // status and the model snapshot report it like a missing model instead of admitting work that the policy rejects.
    internal bool IsReady => TranscriptionPolicyRefusal() is null && (UsesRegistryProvider ? ActiveRegistryProvider?.Ready == true : _transcriptionPlugin.Ready);
    internal bool LoadsModel => _phase == DictationPhase.LoadingModel;
    internal string? LocalPluginError { get; private set; }

    internal async Task<string?> SetLocalPluginEnabledAsync(bool enabled)
    {
        if (enabled && !Packages.Store.IsInstalled(LocalTranscriptionPlugin.PluginId)) return Loc.T("Install NVIDIA Parakeet under Plugins first.");
        if (_disposed || !await _gate.WaitAsync(0)) return Loc.T("Wait until dictation is ready before changing the plugin.");
        try
        {
            if (_audio.IsRecording) return Loc.T("Finish recording before changing the plugin.");
            SetStatus(enabled ? Loc.T("Loading local transcription plugin…") : Loc.T("Unloading local transcription plugin…"), DictationPhase.Configuring);
            await _livePreview.StopAsync();
            await _transcriptionPlugin.SetEnabledAsync(enabled);
            if (_disposed) return Loc.T("The application is shutting down.");
            var vocabularyError = await CtcVocabulary.SetEnabledAsync(Models.Enabled && CtcAllowed);
            LocalPluginError = Models.Error ?? vocabularyError;
            SetStatus(enabled ? IsReady ? ModelReadyStatus() : Models.Error ?? Loc.T("Download a model in plugin settings, then select it under All models.") : Loc.T("Local transcription plugin disabled"), DictationPhase.Idle);
            return LocalPluginError;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LocalPluginError = Loc.T("Could not update local transcription plugin: {0}", ex.Message);
            SetStatus(LocalPluginError, DictationPhase.Idle);
            return LocalPluginError;
        }
        finally { _gate.Release(); }
    }
    internal async Task<string?> SelectModelAsync(string modelId, CancellationToken ct = default)
    {
        if (SelectionRefusal("local", modelId) is { } refused) return refused;
        if (!CanSelectModel || !await _gate.WaitAsync(0)) return Loc.T("Finish recording or the current model operation before changing models.");
        try
        {
            SetStatus(Loc.T("Loading model… Wait until the model is ready before dictating."), DictationPhase.LoadingModel);
            // The local provider the policy refuses for transcription is not selected; judged again after the load,
            // before the selection is saved.
            DenyLocalTranscriptionIfRefused();
            await _livePreview.StopAsync();
            await Models.ActivateAsync(modelId, ct, persistSelection: false);
            DenyLocalTranscriptionIfRefused();
            DenySelectionIfRefused("local", modelId);
            Models.SaveSelectedModel(modelId);
            _selection.SetSetting("Provider", "local");
            _selection.SetSetting("ProviderPluginId", LocalTranscriptionPlugin.PluginId);
            _providerId = "local";
            LocalPluginError = null;
            SetStatus(ModelReadyStatus(), DictationPhase.Idle);
            return null;
        }
        // Stopped on purpose: the model before it is in use again, and the plugin needs no attention.
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose and configure a transcription provider under All models."), DictationPhase.Idle);
            return ModelTexts.NotStarted(ex, modelId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("model.select.failed", ex);
            LocalPluginError = Loc.T("Could not select model: {0}", ex.Message);
            // The plugin's page and the support report keep what the engine said.
            var message = ReferenceEquals(ex, Models.LoadFailure)
                ? ModelTexts.NotStarted(ex, Models.Models.FirstOrDefault(item => item.Model.Id == modelId)?.Model.DisplayName ?? modelId) : LocalPluginError;
            SetStatus(message, DictationPhase.Idle);
            return message;
        }
        finally { _gate.Release(); }
    }
    internal async Task<string?> SetLocalAccelerationAsync(TypeWhisper.PluginSDK.Models.TranscriptionAccelerationPreference preference)
    {
        await YieldLivePartAsync();
        if (!CanSelectModel || !await _gate.WaitAsync(0)) return Loc.T("Finish recording or the current model operation before changing the processing device.");
        try
        {
            SetStatus(Loc.T("Switching the processing device… Wait until the model is ready before dictating."), DictationPhase.LoadingModel);
            await _livePreview.StopAsync();
            await Models.SetAccelerationAsync(preference);
            LocalPluginError = null;
            return null;
        }
        // Like a failed model selection, the plugin needs attention in Integrations.
        catch (Exception ex) when (ex is not OutOfMemoryException) { return LocalPluginError = Models.Error ?? ex.Message; }
        finally
        {
            _gate.Release();
            if (!_disposed) SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose a downloaded model under All models."), DictationPhase.Idle);
        }
    }
    internal Task<string?> SelectDictationModelAsync(string id)
    {
        foreach (var provider in DictationProviders)
            foreach (var model in provider.Models)
                if (id == provider.Id + ":" + model.Id) return SelectProviderModelAsync(provider.Id, model.Id);
        return SelectProviderModelAsync("local", id);
    }
    internal async Task<string?> UninstallPluginAsync(string id, IProgress<PluginInstallationProgress>? progress = null)
    {
        // A module's engine is part of TypeWhisper; it can be turned off but not removed.
        if (PluginRuntime.IsBuiltIn(id)) return Loc.T("This engine is part of TypeWhisper. Turn it off instead.");
        if (!CanChangeProvider || Models.Busy || CtcVocabulary.Busy || !await _gate.WaitAsync(0))
            return Loc.T("Finish dictation and model operations before uninstalling a plugin.");
        try
        {
            SetStatus(Loc.T("Uninstalling plugin…"), DictationPhase.Configuring);
            progress?.Report(new(Loc.T("Finishing running plugin operations…")));
            await _livePreview.StopAsync();
            progress?.Report(new(Loc.T("Unloading plugin resources…")));
            if (id == LocalTranscriptionPlugin.PluginId)
            {
                await Models.SetEnabledAsync(false);
                var error = await CtcVocabulary.SetEnabledAsync(false);
                if (error is not null) return error;
                LocalPluginError = null;
            }
            else if (await PluginRuntime.SetEnabledAsync(id, false) is { } runtimeError) return runtimeError;
            await Packages.Store.UninstallAsync(id, progress);
            // Keep the selected provider explicit; removing it never switches audio to a cloud service.
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Loc.T("Could not uninstall plugin: {0}", ex.Message); }
        finally
        {
            SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose an installed provider under All models."), DictationPhase.Idle);
            _gate.Release(); Changed?.Invoke();
        }
    }
    internal string? SelectLanguages(IReadOnlyList<string> languages)
    {
        if (!(UsesRegistryProvider ? CanChangeProvider && IsReady : CanSelectModel) || !_gate.Wait(0)) return Loc.T("Finish dictation before changing the language.");
        try
        {
            if (UsesRegistryProvider)
            {
                // A saved language that the current model does not list may stay; only new ones are judged.
                if (languages.Count > 1 && !AcceptsLanguageHints || languages.Except(SelectedLanguages).Any(language => !SelectableLanguages.Contains(language))) return Loc.T("This provider does not support that language.");
                if (ActiveRegistryProvider is not { } provider) return Loc.T("The selected provider is unavailable.");
                SpokenLanguageSelection.Save(WinUIPluginPackages.CreateServices(provider.PluginId), languages);
            }
            else Models.SelectLanguages(languages);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Loc.T("Could not save language: {0}", ex.Message); }
        finally { _gate.Release(); }
    }
    /// <summary>Saves the spoken languages of a provider whose models are language packs, also of one that does not dictate or has no pack yet.</summary>
    internal string? SelectPackLanguages(PortableTranscriptionProvider provider, IReadOnlyList<string> languages)
    {
        if (!CanChangeProvider || !_gate.Wait(0)) return Loc.T("Finish dictation before changing the language.");
        try { SpokenLanguageSelection.Save(WinUIPluginPackages.CreateServices(provider.PluginId), languages); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Loc.T("Could not save language: {0}", ex.Message); }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return null;
    }
    internal float CurrentLevel => _audio.CurrentRmsLevel;
    internal ManagedPluginBinding? GetPluginBinding(string id) => id switch
    {
        LocalTranscriptionPlugin.PluginId => new(id, () => Models.Enabled, () => Models.Busy || CtcVocabulary.Busy,
            () => LocalPluginError ?? CtcVocabulary.Error, SetLocalPluginEnabledAsync),
        LocalCtcVocabulary.PluginId => null,
        _ => new(id, () => PluginRuntime.Snapshot().Any(state => state.PluginId == id && state.Enabled), () => PluginRuntime.IsBusy,
            () => PluginRuntime.Snapshot().FirstOrDefault(state => state.PluginId == id)?.Error, enabled => SetRegistryPluginEnabledAsync(id, enabled))
    };
    internal Task<string?> SetRegistryPluginEnabledAsync(string id, bool enabled) => ChangeRegistryPluginAsync(id, async () =>
    {
        if (await PluginRuntime.SetEnabledAsync(id, enabled) is { } error) throw new InvalidOperationException(error);
    });
    internal Task<string?> SaveRegistryKeyAsync(string id, string key) => ChangeRegistryPluginAsync(id, async () =>
    {
        if (!PluginRuntime.Snapshot().Any(state => state.PluginId == id && state.Enabled))
            if (await PluginRuntime.SetEnabledAsync(id, true) is { } error) throw new InvalidOperationException(error);
        await PluginRuntime.UseConfigurationAsync(id, async (plugin, _) =>
        {
            if (plugin is not IApiKeyPlugin settings) throw new NotSupportedException("This plugin does not expose API-key settings.");
            await settings.SetApiKeyAsync(key); return true;
        });
        await PluginRuntime.RefreshCapabilitiesAsync();
    });
    internal Task<string?> ValidateRegistryKeyAsync(string id) => ChangeRegistryPluginAsync(id, async () =>
    {
        await PluginRuntime.UseConfigurationAsync(id, async (plugin, ct) =>
        {
            if (plugin is not IApiKeyPlugin settings) throw new NotSupportedException("This plugin does not expose API-key settings.");
            await settings.ValidateConfigurationAsync(ct); return true;
        });
        await PluginRuntime.RefreshCapabilitiesAsync();
    });
    private Task<string?> SelectRegistryModelAsync(string providerId, string modelId)
    {
        if (SelectionRefusal(providerId, modelId) is { } refused) return Task.FromResult<string?>(refused);
        if (_disposed || !CanChangeProvider || Models.Busy)
            return Task.FromResult<string?>(Loc.T("Finish dictation and model operations before selecting a model."));
        var model = PluginRuntime.TranscriptionProviders
            .FirstOrDefault(provider => provider.SelectionId == RegistrySelectionId(providerId))?
            .ModelStates.FirstOrDefault(model => model.ModelId == modelId);
        return model is null ? Task.FromResult<string?>(Loc.T("This model is no longer available. Refresh its provider settings."))
            : UseRegistryModelAsync(model);
    }
    private async Task<string?> ChangeRegistryPluginAsync(string id, Func<Task> action, string? loadingModel = null)
    {
        if (!IsPluginPresent(id)) return Loc.T("Install this plugin under Plugins first.");
        if (!CanChangeProvider || Models.Busy || !await _gate.WaitAsync(0)) return Loc.T("Finish dictation and model operations before changing plugins.");
        try
        {
            SetStatus(loadingModel is not null ? Loc.T("Loading model…") : Loc.T("Updating plugin…"), loadingModel is not null ? DictationPhase.LoadingModel : DictationPhase.Configuring);
            await _livePreview.StopAsync();
            await action();
            SetStatus(IsReady ? ModelReadyStatus() : Loc.T("Choose and configure a transcription provider under All models."), DictationPhase.Idle);
            return null;
        }
        // A policy refusal carries its own safe message; it is the status and the result.
        catch (TypeWhisper.Core.Models.ManagedPolicyDeniedException denied) { SetStatus(denied.Message, DictationPhase.Idle); return denied.Message; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure(AppDiagnostics.PluginStage("plugin.change.failed", id), ex);
            // A plugin's own error text may hold private data; the app's explanation of a file Windows did not load does not.
            var message = loadingModel is not null ? ModelTexts.NotStarted(ex, loadingModel)
                : ex is PluginFileNotLoadedException ? ex.Message
                : Loc.T("Plugin operation could not be completed ({0}). Check the plugin's configuration and try again.", ex.GetType().Name);
            SetStatus(message, DictationPhase.Idle); return message;
        }
        finally { _gate.Release(); Changed?.Invoke(); }
    }
    private async Task<(string Text, VocabularyTokenTiming[] Timings, string? DetectedLanguage, float? NoSpeechProbability)> DecodeRegistryAsync(float[] samples, CancellationToken cancellation)
    {
        var dictionary = _dictionarySnapshot is null ? null : await _dictionarySnapshot;
        var language = _languageAtStart == "auto" ? null : _languageAtStart;
        var translate = _taskAtStart == TranscriptionTask.Translate;
        var result = await PluginRuntime.UseTranscriptionAsync(RegistrySelectionId(_providerId), (engine, ct) =>
        {
            return LanguageHintTranscription.DecodeAsync(engine, samples,
                () => PcmWaveEncoder.Encode(samples, engine.MaximumAudioUploadBytes), language, _hintsAtStart, translate, ct,
                PromptTermsFor(RegistrySelectionId(_providerId), dictionary?.EnabledTerms));
        }, cancellation);
        return (result.Text, result.TokenTimings.ToArray(), result.DetectedLanguage, result.NoSpeechProbability);
    }
    internal event Action? Changed;
    private List<MicrophonePriorityItem> _microphones = [];
    private static readonly string MicrophonePath = WinUIProfile.DataPath("microphone.json");
    internal IReadOnlyList<MicrophonePriorityItem> MicrophonePriority => _microphones.AsReadOnly();
    internal string SelectedMicrophoneId => _microphones.FirstOrDefault()?.Id ?? "default";
    internal string SelectedMicrophoneName => _microphones.FirstOrDefault()?.Name ?? Loc.T("System default");
    internal IReadOnlyList<AudioInputDeviceInfo> GetMicrophones() => _audio.GetAvailableInputDeviceInfos();
    // The microphone the next recording would open; null when no listed or default microphone is connected.
    internal MicrophonePriorityItem? ActiveMicrophone => _audio.PreferredInputDevice is { } device ? new(device.Id, device.Name) : null;
    // A held gate means a recording start, paste or other session operation is in progress.
    internal bool CanChangeAudioSettings => CanStartSessionOperation && _gate.CurrentCount > 0;
    // Raised after the HTTP API changes audio settings, so an open Audio page shows the saved values.
    internal event Action? AudioSettingsChanged;
    internal void NotifyAudioSettingsChanged() => AudioSettingsChanged?.Invoke();
    internal MicrophoneTestSnapshot? MicrophoneTest => _audio.MicrophoneTest;
    internal string? StartMicrophoneTest()
    {
        if (!_gate.Wait(0)) return Loc.T("Please wait until dictation is ready.");
        try
        {
            if (!CanStartSessionOperation) return Loc.T("Finish the current operation before testing the microphone.");
            if (_audio.IsPreviewing) return Loc.T("A microphone test is already running.");
            _audio.StartPreview(null);
            var error = _audio.MicrophoneTest?.Error;
            if (error is not null) _audio.StopPreview();
            return error;
        }
        catch (Exception ex) when (NonFatalExceptionFilter.IsNonFatal(ex)) { return MicrophoneFailure.Describe(ex); }
        finally { _gate.Release(); }
    }
    internal void StopMicrophoneTest() => _audio.StopPreview();
    // Raised on the UI thread when microphones are connected, removed or switched.
    internal event Action? MicrophonesChanged;
    // The notice last reflected in a status. A change that could not be shown yet still differs from it.
    private string? _microphoneNotice;
    // The last idle status built from the microphone state; other idle messages, such as operation errors, are kept.
    private string? _microphoneStatus;

    // Why dictation cannot use the preferred microphone right now; null when it can.
    internal string? MicrophoneNotice()
    {
        if (!_audio.HasDevice) return Loc.T("No microphone connected. Connect one to dictate.");
        if (_audio.CaptureFailure is { } failure) return failure;
        return MicrophoneFailure.PriorityNotice(_microphones, GetMicrophones());
    }

    private string ReadyStatus(bool prepared)
    {
        _microphoneNotice = MicrophoneNotice();
        return _microphoneStatus = !IsReady ? SelectionLockReason() ?? (UsesRegistryProvider ? Loc.T("The selected provider is unavailable or not configured. Open Plugins, then select a ready model under All models.") : !Models.Enabled ? Loc.T("Local transcription plugin disabled") : Models.Error ?? Loc.T("Download a model in plugin settings, then select it under All models."))
            : _microphoneNotice is { } notice ? Loc.T("{0} ready · {1}", ActiveModelName, notice)
            : prepared ? Loc.T("{0} ready · {1} to dictate", ActiveModelName, ShownShortcut) : Loc.T("{0} ready · microphone preparation failed; check the device", ActiveModelName);
    }

    // Every idle "ready" status keeps a current microphone warning visible.
    private string ModelReadyStatus() => _microphoneStatus = (_microphoneNotice = MicrophoneNotice()) is { } notice ? Loc.T("{0} ready · {1}", ActiveModelName, notice) : Loc.T("{0} ready", ActiveModelName);

    // Resume may recreate the capture without a device-list change, so publish its result explicitly.
    internal void RefreshMicrophoneAfterResume() =>
        Task.Run(_audio.RefreshAfterDisplayOrPowerChange).ContinueWith(_ => _fileDispatcher.Enqueue(OnMicrophonesChanged), TaskScheduler.Default);

    private void OnMicrophonesChanged()
    {
        if (_disposed) return;
        MicrophonesChanged?.Invoke();
        RefreshMicrophoneStatus();
    }

    private void RefreshMicrophoneStatus()
    {
        var notice = MicrophoneNotice();
        if (notice == _microphoneNotice || _audio.IsRecording) return;
        // An error or review outcome with an appended notice keeps the outcome and only updates the notice.
        // A completed dictation follows the microphone like before, whether or not a notice was appended.
        if (_phase != DictationPhase.Completed && _noticeOutcome is { } outcome && Status == _noticeStatus)
        {
            _microphoneNotice = notice;
            SetStatus(_noticeStatus = notice is null ? outcome : outcome + " · " + notice, _phase);
        }
        // Recording, processing, errors and other idle messages stay; a microphone-derived idle status follows the microphone.
        else if (_phase == DictationPhase.Completed || (_phase == DictationPhase.Idle && Status == _microphoneStatus))
            SetStatus(ReadyStatus(prepared: true));
    }

    // The dictation outcome a notice was appended to, and the status that shows both.
    private string? _noticeOutcome;
    private string? _noticeStatus;

    // A change during recording or processing is not shown over the dictation's own status.
    // Once the dictation settles, add it to the outcome so it does not wait for another device event.
    private void PublishMicrophoneNoticeAfterDictation()
    {
        if (_disposed || _audio.IsRecording) return;
        var notice = MicrophoneNotice();
        if (notice == _microphoneNotice) return;
        _microphoneNotice = notice;
        // A notice that has cleared needs no mention; the outcome never showed the old one.
        if (notice is null) return;
        _noticeOutcome = Status;
        SetStatus(_noticeStatus = Status + " · " + notice, _phase);
    }

    internal string? SelectMicrophone(string id)
    {
        var device = GetMicrophones().FirstOrDefault(item => item.Id == id);
        if (id != "default" && device is null) return Loc.T("This microphone is no longer available. Choose another one.");
        return SetMicrophonePriority(device is null ? [] :
            new[] { new MicrophonePriorityItem(device.Id, device.Name) }.Concat(_microphones.Where(item => item.Id != id)).ToArray());
    }

    internal string? SetMicrophonePriority(IReadOnlyList<MicrophonePriorityItem> devices)
    {
        if (!_gate.Wait(0)) return Loc.T("Please wait until dictation is ready.");
        try
        {
            if (_audio.IsRecording) return Loc.T("Finish the current recording before changing microphones.");
            _audio.StopPreview();
            var selected = devices.DistinctBy(item => item.Id).ToList();
            AtomicFileWriter.WriteAllText(MicrophonePath, System.Text.Json.JsonSerializer.Serialize(selected));
            _microphones = selected;
            _audio.SetMicrophonePriorityList(selected);
            RefreshMicrophoneStatus();
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Loc.T("Could not apply microphone: {0}", ex.Message); }
        finally { _gate.Release(); }
    }

    internal LocalDictationSession(IHistoryService history, IntPtr owner)
    {
        _audio = new(_recoveryAudio) { ReleaseCaptureBetweenRecordings = Platform.RemoteSession.IsActive };
        Recovery = new(_recoveryAudio, DecodeRecoveryAudioAsync);
        _plugins = new(() => CanStartSessionOperation);
        // The registry publishes an engine's new readiness after the engine reported it, so the fallback looks again then.
        _plugins.Changed += () => { Changed?.Invoke(); OnModuleEngineChanged(); };
        _history = history;
        HistoryRetention = new(history, new HistoryRetentionPreferencesStore(WinUIProfile.DataPath("history-retention.json")));
        _inserter = new(owner);
        _effects = new(_ducking, new MediaPauseService());
        var dispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        _recoveryAudio.Changed += () => dispatcher.Enqueue(ReportRecoveryStorageError);
        _fileDispatcher = dispatcher;
        FollowAvailability();
        _retentionTimer = dispatcher.CreateTimer();
        _retentionTimer.Interval = TimeSpan.FromMinutes(1);
        _retentionTimer.OnTick(async () => await ApplyHistoryRetentionAsync());
        CreateTargetIndicatorTimer(dispatcher);
        // Plugins may ask for the shared workflow LLM from their own threads; its store is created here, once.
        _ = WorkflowDefaults;
        WinUIPluginPackages.DefaultLlm = DefaultLlmStatus;
        // Before plugins activate, so they read the current Premium access while they do.
        WinUIPluginPremiumAccess.Shared.Start(dispatcher);
        // Updates of plugins only Premium can download count only while this PC can download them.
        PremiumView.Access.Changed += Packages.Updates.Reevaluate;
        _silenceTimer = dispatcher.CreateTimer();
        _silenceTimer.Interval = TimeSpan.FromMilliseconds(100);
        _silenceTimer.OnTick(async () =>
        {
            if (_disposed || !_audio.IsRecording) { StopSilenceMonitoring(); return; }
            if (_silence?.ShouldStop(_silenceClock.Elapsed, ModifiersHeld()) == true)
                await StopAsync();
        });
        _audio.SamplesAvailable += (_, args) => _streamAudio.Append(args.Samples);
        _audio.AudioLevelChanged += (_, level) => _silence?.Observe(_silenceClock.Elapsed, level.RmsLevel);
        _audio.DevicesChanged += (_, _) => dispatcher.Enqueue(OnMicrophonesChanged);
        _audio.DeviceAvailable += (_, _) => dispatcher.Enqueue(OnMicrophonesChanged);
        _audio.DeviceLost += (_, _) => dispatcher.Enqueue(OnMicrophonesChanged);
        _audio.DeviceLost += (_, _) => dispatcher.Enqueue(() =>
        {
            if (_disposed) return;
            if (_audio.HasKeptRecording)
            {
                // The dictation ends as if the user had stopped it, and what was said until then is transcribed. Other
                // apps are heard again at once, also while the stop still waits for a loading model.
                AppDiagnostics.Write("dictation.microphone-lost");
                _effects.End();
                _ = StopAsync();
                return;
            }
            // A stop under way already takes care of everything, including a microphone that went away meanwhile.
            if (_audio.IsRecording || _stopPending) return;
            StopSilenceMonitoring();
            _livePreview.Cancel();
            _cloudStream?.Cancel();
            _effects.End();
            if (_phase == DictationPhase.Recording) SetStatus(MicrophoneLostText, DictationPhase.Error);
            _ = RestoreAfterCaptureLossAsync();
        });
        try
        {
            if (File.Exists(AudioPreferencesPath))
                AudioPreferences = (System.Text.Json.JsonSerializer.Deserialize<DictationAudioPreferences>(File.ReadAllText(AudioPreferencesPath)) ?? new()).Validated();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { AudioPreferencesError = Loc.T("Audio preferences could not be loaded. Defaults are in use: {0}", ex.Message); }
        _audio.SuspendMicrophonePreroll(!PrerollDesktop.IsInteractive());
        _audio.MicrophonePrerollEnabled = AudioPreferences.MicrophonePrerollEnabled;
        FollowDownloads();
    }

    internal async Task InitializeAsync()
    {
        if (_disposed) return;
        // The windows and the tray exist; the steps below are marked so a slow start shows which one took the time.
        AppDiagnostics.Write("startup.windows-created");
        // Retention loads the whole history; the model load need not wait for it.
        _ = ApplyHistoryRetentionAsync();
        _retentionTimer.Start();
        // Before the first wait: a Recovery page opened meanwhile refreshes the list, which deletes by retention,
        // so the store must not keep its default of 30 days until then.
        var recoveryRetention = _recoveryAudio.SetRetentionAsync(RecoveryPreferences.Current.Enabled ? RecoveryPreferences.Current.RetentionDays : 0);
        await _gate.WaitAsync();
        try
        {
            await Task.WhenAll(_recoveryAudio.InitializeAsync(), recoveryRetention);
            if (_disposed) return;
            ReportRecoveryStorageError();
            AppDiagnostics.Write("startup.recovery-ready");
            await Packages.InitializeAsync();
            if (_disposed) return;
            AppDiagnostics.Write("startup.packages-read");
            if (File.Exists(MicrophonePath))
            {
                var json = File.ReadAllText(MicrophonePath);
                using var document = System.Text.Json.JsonDocument.Parse(json);
                // Preserve the previous single-device preference on upgrade.
                _microphones = document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? System.Text.Json.JsonSerializer.Deserialize<List<MicrophonePriorityItem>>(json) ?? []
                    : System.Text.Json.JsonSerializer.Deserialize<MicrophonePriorityItem>(json) is { } previous ? [previous] : [];
                _audio.SetMicrophonePriorityList(_microphones);
                // Audio settings and setup can be open already; they show the saved order instead of an empty one.
                MicrophonesChanged?.Invoke();
            }
            _providerId = StartupProviderId();
            // Prepare the device without starting capture, so key-down need not initialize it. It is opened
            // beside the model load, so a dictation started meanwhile does not wait for the device either.
            var warmUp = Task.Run(_audio.WarmUp);
            SetStatus(Loc.T("Loading model…"), DictationPhase.LoadingModel);
            // Activation loads every enabled package and runs its code. On the thread pool it no longer holds up this
            // thread, which also serves the keyboard hooks; the steps below still follow it here, in order.
            await Task.Run(PluginRuntime.InitializeAsync);
            if (_disposed) return;
            _pluginsStarted = true;
            AppDiagnostics.Write("startup.plugins-active");
            await EndLoanOfLastSessionAsync();
            if (_disposed) return;
            // With another engine selected, dictation does not need the local model: only its list of models is awaited,
            // and the model loads beside the first dictations, so workflows and a later switch find it ready.
            try { if (Packages.Store.IsInstalled(LocalTranscriptionPlugin.PluginId)) await _transcriptionPlugin.InitializeAsync(loadInBackground: UsesRegistryProvider); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { LocalPluginError = ex.Message; }
            if (_disposed) return;
            // While the model still loads beside the start, its own event follows when it is done.
            AppDiagnostics.Write(Models.StartLoad.IsCompleted ? "startup.model-loaded" : "startup.models-listed");
            _ = FollowLocalStartLoadAsync();
            var prepared = await warmUp;
            AppDiagnostics.Write("startup.microphone-prepared");
            // The rescoring model starts released, as after an idle release. The first dictation can start and even
            // finish without it: its rescoring waits for the load below, or for the one a later recording starts.
            await CtcVocabulary.SetEnabledAsync(Models.Enabled && CtcAllowed, CancellationToken.None, load: false);
            if (_disposed) return;
            // An enforced pair for a registry provider selects its model here; the local engine applied its own above.
            _moduleFallbackLive = true;
            await ApplySelectionPolicyCoreAsync();
            LocalPluginError ??= Models.Error;
            SetStatus(ReadyStatus(prepared));
            AppDiagnostics.Write("startup.dictation-ready");
            _ = LoadCtcAtStartAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LocalPluginError = ex.Message;
            SetStatus(Loc.T("Local transcription unavailable: {0}", ex.Message));
        }
        finally { _gate.Release(); }
    }

    internal Task ToggleAsync() => SetRecordingAsync(null);
    // Why a dictation shortcut cannot start now, as a short diagnostic reason, or null when it can.
    internal string? ShortcutStartRefusal => ShortcutRefusal(IsReady);
    // A workflow with its own model can start while the selected model is unavailable; its model loads at the start.
    internal string? WorkflowModelShortcutStartRefusal(string? model) =>
        ShortcutRefusal(IsReady || (!TranscriptionSelectionLocked && !string.IsNullOrWhiteSpace(model)));
    private string? ShortcutRefusal(bool ready)
    {
        if (CanCaptureWhileModelLoads) return null;
        if (SessionOperationRefusal(besideRecordingText: true) is { } busy) return busy;
        // Interactive settings actions and spoken feedback are cancellable at recording startup. Admit the hotkey while
        // one is active so it can reach that cancellation before using a provider. An LLM request, such as a module's
        // answer, ends on its own, so a dictation that needs a plugin only waits for it. A streaming provider is the
        // exception: its stream opens under the runtime queue while the microphone already records, and a stop in
        // that wait would not end the recording, so it still waits for every runtime operation.
        var streams = UsesRegistryProvider && ActiveRegistryProvider is { SupportsStreaming: true };
        if ((streams ? PluginRuntime.IsBusy : PluginRuntime.IsBusyBeyondLlmRequest)
            && RecordingStarting is null && !SpokenFeedback.IsBusy && !LocalLlmDownload.State.IsBusy)
            return "plugins-busy";
#if DEBUG
        if (CorrectionProbeEnabled) return null;
#endif
        return ready ? null : "not-ready";
    }
    // Why no recording, transcription or model operation can start now, or null.
    // A dictation and a recording can start beside a recording that is being transcribed, between two of its parts.
    private string? SessionOperationRefusal(bool besideRecordingText = false) =>
        _disposed ? "closing"
        : _fileBusy ? "file-transcription"
        : _recorderReserved ? "recorder"
        : _workflowReserved ? "workflow"
        : IsRecording ? "recording"
        : _phase is DictationPhase.Processing or DictationPhase.Configuring or DictationPhase.LoadingModel ? "phase-" + _phase.ToString().ToLowerInvariant()
        : _transcribingRecording && !besideRecordingText ? "recording-text"
        : null;
#if DEBUG
    internal static bool CorrectionProbeEnabled => WinUIProfile.IsTestProfile && Environment.GetEnvironmentVariable("TYPEWHISPER_WINUI_CORRECTION_PROBE") == "1";
#endif
    internal nint TrayMenuHandle { get; set; }
    // Each start returns only its own task rejection; a concurrent or ignored start cannot see or erase another's.
    /// <summary>Why a start was rejected, and whether machine policy was the reason.</summary>
    internal sealed record DictationStartRejection(string Message, bool PolicyRefusal);
    internal Task<DictationStartRejection?> StartForApiAsync(AutomaticWorkflowSnapshot? workflow, Action<long> captureStarted) => StartWithRejectionAsync(workflow, captureStarted);
    internal async Task<string?> StartAsync() => (await StartWithRejectionAsync(null, null))?.Message;
    internal async Task<string?> StartAsync(AutomaticWorkflowSnapshot workflow) => (await StartWithRejectionAsync(workflow, null))?.Message;
    private async Task<DictationStartRejection?> StartWithRejectionAsync(AutomaticWorkflowSnapshot? workflow, Action<long>? captureStarted)
    {
        DictationRequested?.Invoke();
        DictationStartRejection? rejection = null;
        // The rejection says itself whether policy was the reason, so a workflow's own provider that was restored
        // meanwhile changes nothing. The result stays with this start, so concurrent starts keep their own.
        await SetRecordingAsync(true, workflow, captureStarted, (error, policy) => rejection = new(error, policy));
        return rejection;
    }
    private bool _stopPending;
    // The stop itself waits for the model; remember where the user finished speaking.
    internal void MarkEarlyStop()
    {
        // A stop that arrives while the start is still running decides this recording: a later Enter only reaches the app.
        if (!_disposed && _audio.IsRecording) _submit.Close();
        if (_disposed || !_audio.IsRecording || !_earlyCapture || _earlyStopSamples is not null) return;
        _earlyStopSamples = _audio.LimitRecoveryAfterStopDrain();
        AppDiagnostics.Write("dictation.early-stop");
        Changed?.Invoke();
    }
    internal async Task StopAsync()
    {
        if (_disposed || !_audio.IsRecording || _stopPending) return;
        MarkEarlyStop();
        _stopPending = true;
        try { await SetRecordingAsync(false); }
        finally { _stopPending = false; }
    }
    internal async Task CancelAsync()
    {
        RequestCancel();
        if (_disposed) return;
        await _gate.WaitAsync();
        try
        {
            if (_disposed) return;
            StopSilenceMonitoring();
            _livePreview.Cancel();
            _cloudStream?.Cancel();
            if (_audio.IsRecording)
            {
                // Nothing of a canceled dictation is kept, so its last word is not waited for either.
                await _audio.StopRecordingAsync(new CancellationToken(canceled: true));
                AppDiagnostics.Write("dictation.canceled");
            }
            if (!_audio.IsRecording) _submit.Reset();
            await StopCloudStreamAsync();
            _effects.End();
            await _livePreview.StopAsync();
            if (!_audio.IsRecording) await RestoreWorkflowModelAsync();
            // Like every ready status, the cancellation keeps the current microphone notice visible.
            SetStatus(_microphoneStatus = (_microphoneNotice = MicrophoneNotice()) is { } notice
                ? Loc.T("Shortcut cancelled · {0} ready · {1}", ActiveModelName, notice) : Loc.T("Shortcut cancelled · {0} ready", ActiveModelName));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { SetStatus(Loc.T("Could not cancel recording: {0}", ex.Message)); }
        finally
        {
            // A canceled recording never reaches the stop path that ends its dictation context.
            if (!_audio.IsRecording) AppDiagnostics.EndDictation();
            _effects.End(); _gate.Release();
            ApplySelectionDeferredByRecording();
        }
    }

    private async Task SetRecordingAsync(bool? recording, AutomaticWorkflowSnapshot? workflow = null, Action<long>? captureStarted = null,
        Action<string, bool>? rejected = null, bool adoptEarlyCapture = false)
    {
        // Shutdown stops a capture that is never adopted.
        if (_disposed) { if (adoptEarlyCapture) { _earlyCapture = false; _gate.Release(); } return; }
        // An API-started capture can bypass the input coordinator. Preserve explicit
        // stop intent while its setup holds the gate; never queue a new start.
        if (adoptEarlyCapture) { }
        else if (recording == false)
        {
            await _gate.WaitAsync();
            if (_disposed) { _gate.Release(); return; }
        }
        // An API start reports to its caller, so it waits for the part of a recording that is being transcribed.
        else if (_recordingPart && captureStarted is not null)
        {
            // A recording can have been started meanwhile. It keeps the microphone.
            if (!await EnterBesideRecordingTextAsync(CancellationToken.None)) return;
        }
        else if (!await _gate.WaitAsync(0))
        {
            // Return once the microphone is open, so a stop or cancel reaches the capture while the model
            // loads. API starts report their outcome to the caller and are not deferred.
            if (captureStarted is null && BeginEarlyCapture(workflow)) _ = AdoptEarlyCaptureAsync(workflow);
            return;
        }
#if DEBUG
        if (CorrectionProbeEnabled && !_audio.IsRecording)
        {
            try
            {
                await CorrectionLearning.Cancel();
                var target = NativeMethods.GetForegroundWindow();
                const string sample = "We use teh tool every day.";
                for (var attempt = 0; attempt < 80 && ModifiersHeld(); attempt++) await Task.Delay(25);
                var inserted = (await _inserter.InsertAsync(sample, target)).Inserted;
                File.WriteAllText(WinUIProfile.DataPath("correction-probe.txt"), inserted ? "inserted" : "paste_failed");
                await _inserter.Restored;
                if (inserted) CorrectionLearning.Observe(sample, target);
            }
            finally { _gate.Release(); }
            return;
        }
        if (WorkflowProbeEnabled && !_audio.IsRecording)
        {
            try { if (recording != false) await RunWorkflowProbeAsync(); }
            finally { _gate.Release(); }
            return;
        }
#endif
        TypeWhisper.Core.Services.RecoveryRecordingLease? recoveryLease = null;
        var preserveRecovery = false;
        var preparingRecording = false;
        var finishingRecording = false;
        Task previousRecordingWork = Task.CompletedTask;
        try
        {
            if (adoptEarlyCapture)
            {
                // Every exit before startup completes discards the capture, like any other aborted start.
                preparingRecording = true;
                if (_earlyCancelled) return;
                if (!_audio.IsRecording)
                {
                    _microphoneNotice = MicrophoneNotice() ?? MicrophoneFailure.Generic;
                    SetStatus(_microphoneStatus = _microphoneNotice);
                    return;
                }
            }
            else if (recording.HasValue && recording.Value == _audio.IsRecording) return;
            // A recording stops also when the provider it started with became unavailable meanwhile: it keeps that
            // provider until the dictation ends (see ApplySelectionDeferredByRecording). A provider the policy refuses
            // meanwhile gets nothing: the recording ends all the same and is judged below.
            var stopping = _audio.IsRecording && !adoptEarlyCapture;
            if (!stopping && !IsReady && !SwitchesWorkflowModel(WorkflowTranscriptionModel(workflow)))
            {
                // A provider the policy refuses is not ready; the attempt reports the policy reason, not a missing model.
                if (TranscriptionPolicyRefusal() is { } deniedEarly)
                {
                    AppDiagnostics.Write("dictation.policy-refused");
                    rejected?.Invoke(deniedEarly, true);
                    SetStatus(deniedEarly);
                    return;
                }
                AppDiagnostics.Write("dictation.not-ready");
                SetStatus(Loc.T("No model is ready. Download a model or configure a cloud provider in plugin settings, then select it under All models."));
                return;
            }
            if (!_audio.IsRecording || adoptEarlyCapture)
            {
                if (!adoptEarlyCapture) _earlyStopSamples = null;
                _reviewAfterTargetChange = false;
                // A workflow model left over from a capture that ended elsewhere never outlives the next start.
                if (_workflowModelOverride is not null) await RestoreWorkflowModelAsync();
                // A dictation workflow's own model applies before its task and language are checked against it.
                // API starts are registered once capture begins, so they load the model before the microphone opens.
                if (!adoptEarlyCapture && captureStarted is null && SwitchesWorkflowModel(WorkflowTranscriptionModel(workflow)) && BeginWorkflowModelCapture(workflow!))
                {
                    adoptEarlyCapture = true;
                    preparingRecording = true;
                }
                if (await RejectWorkflowModelAsync(WorkflowTranscriptionModel(workflow), rejected)) return;
                // Machine policy is checked before the microphone opens, with the provider a workflow may have switched to.
                if (TranscriptionPolicyRefusal() is { } denied)
                {
                    AppDiagnostics.Write("dictation.policy-refused");
                    rejected?.Invoke(denied, true);
                    // The notice carries the reason; a start that never captured does not flash the overlay's error state.
                    SetStatus(denied);
                    return;
                }
                var globalTaskAtStart = TranscriptionTaskPreferences.Current;
                _taskAtStart = globalTaskAtStart;
                // Unsupported tasks fail before microphone capture. When the model cannot translate
                // and an automatic rule decides the task, that rule is matched before capture too.
                // Otherwise matching follows capture, and its task is resolved below, before any
                // preview, streaming connection or final decoding.
                var matchRuleBeforeCapture = workflow is null && AutomaticRuleDecidesTask(globalTaskAtStart);
                var ruleMatched = false;
                if (!matchRuleBeforeCapture && (RejectTask(workflow?.SelectedTask, globalTaskAtStart, rejected)
                    || RejectLanguage(workflow?.InputLanguage, rejected))) return;
                _engineAtStart = ActiveEngineId;
                _modelAtStart = ActiveModelId;
                if (_originalField is not null) await _originalField.DisposeAsync(); _originalField = null;
                ResetDictationTarget();
                _targetChecked = false;
                _target = adoptEarlyCapture ? _earlyTarget : NativeMethods.GetForegroundWindow();
                NativeMethods.GetWindowThreadProcessId(_target, out var processId);
                _setupOutputAtStart = processId == Environment.ProcessId ? SetupTestTarget?.Invoke(_target) : null;
                _pageOutputAtStart = adoptEarlyCapture ? _earlyPageOutput : PageOutputFor(_target);
                if (_target == IntPtr.Zero || (processId == Environment.ProcessId && !StaysInTypeWhisper))
                {
                    AppDiagnostics.Write("dictation.no-target");
                    // A workflow can have been started with keys of its own.
                    var hint = NoTargetHint.Text(workflow is null && Shortcut != "No shortcut assigned" ? ShownShortcut : "");
                    SetStatus(hint);
                    // A start through the API tells its caller.
                    if (captureStarted is null) TargetMissing?.Invoke(hint);
                    return;
                }
                // Capture the microphone before field inspection, workflow lookup or provider setup.
                // Signal prior work to stop now; only audible feedback must drain before capture.
                _operationCancellation.Begin();
                var downloadStopped = LocalLlmDownload.CancelAndDrainAsync();
                RecordingStarting?.Invoke();
                var correctionStopped = CorrectionLearning.Cancel();
                StopHistoryPlayback?.Invoke();
                var speechStopped = SpokenFeedback.CancelAndDrainAsync();
                var previewStopped = _livePreview.StopAsync();
                // An adopted capture has no earlier stream, and its buffered beginning must survive.
                var streamStopped = adoptEarlyCapture ? Task.CompletedTask : StopCloudStreamAsync();
                previousRecordingWork = Task.WhenAll(downloadStopped, correctionStopped, speechStopped, previewStopped, streamStopped);
                // A canceled TTS backend can still be playing until its drain completes.
                // Avoid recording its tail; model, provider and other cleanup remain deferred.
                await speechStopped;
                _operationCancellation.Token.ThrowIfCancellationRequested();
                if (_disposed) return;
                if (matchRuleBeforeCapture)
                {
                    _targetProcessId = processId;
                    _targetApp = TargetProcessName(processId);
                    if (_setupOutputAtStart is null) { await CaptureWorkflowAtStartAsync(); ruleMatched = true; }
                    if (_disposed) return;
                    if (RejectTask(ruleMatched ? WorkflowTranscriptionTask.SelectedTaskFor(_workflowAtStart) : null, globalTaskAtStart, rejected))
                    {
                        await previousRecordingWork;
                        return;
                    }
                }
                var preferences = AudioPreferences;
                _spokenFeedbackAtStart = preferences;
                _audio.WhisperModeEnabled = preferences.WhisperModeEnabled;
                _outputAtStart = OutputPreferences.Current;
                _textAtStart = TextPreferences.Current;
                _processorsAtStart = PluginRuntime.PostProcessors.ToArray();
                (_languageAtStart, _hintsAtStart) = InheritedLanguage();
                _recoveryAtStart = RecoveryPreferences.Current;
                LivePreviewText = "";
                _hasConfirmedPreviewText = false;
                _previewHeardSpeech = false;
                preparingRecording = true;
                // Buffer locally while context matching is pending, even if the global task
                // is Translate: the matched workflow may explicitly request Transcribe.
                if (!(LivePreviewEnabled && ModelSupportsLiveTranscription && UsesRegistryProvider &&
                    ActiveRegistryProvider is { SupportsStreaming: true })) _streamAudio.Reset();
                else if (!adoptEarlyCapture) _streamAudio.Begin();
                if (preferences.SilenceAutoStopEnabled)
                {
                    _silenceClock.Restart();
                    _silence = new(TimeSpan.FromSeconds(preferences.SilenceAutoStopSeconds));
                    _silenceTimer.Start();
                }
                if (!adoptEarlyCapture) AppDiagnostics.BeginDictation();
                AppDiagnostics.Write($"dictation.capture.{(adoptEarlyCapture ? "adopted" : "start")} engine={_engineAtStart} model={_modelAtStart} task={_taskAtStart} setup={_setupOutputAtStart is not null}");
                if (!adoptEarlyCapture) _audio.StartRecording(enableRecovery: _recoveryAtStart.Enabled && _recoveryAtStart.IsValid, keepAfterLoss: true);
                if (!_audio.IsRecording)
                {
                    AppDiagnostics.Write("dictation.capture.failed");
                    await previousRecordingWork;
                    // Cache what is shown so a later recovery rewrites this failure.
                    _microphoneNotice = MicrophoneNotice() ?? MicrophoneFailure.Generic;
                    SetStatus(_microphoneStatus = _microphoneNotice);
                    return;
                }
                AppDiagnostics.Write("dictation.capture.active");
                // An adopted capture keeps an Enter pressed while the model loaded.
                if (adoptEarlyCapture) _submit.Continue(SubmitArmingAtCapture(workflow, ruleMatched));
                else _submit.Begin(SubmitArmingAtCapture(workflow, ruleMatched));
                AppDiagnostics.Write($"dictation.submit.arming decision={_submit.Arming}");
                PrepareTranscriptionModel();
                _targetProcessId = processId;
                _targetApp = TargetProcessName(processId);
                BeginDictationTarget();
                BeginApiDictationGeneration();
                captureStarted?.Invoke(ApiDictationGeneration);
                _started = DateTime.UtcNow - _audio.RecordingDuration;
                _lastDuration = TimeSpan.Zero;
                if (!adoptEarlyCapture) BeginRecordingFeedback(preferences);
                SetStatus(Loc.T("Recording · {0} to finish", ShownShortcut));
                await previousRecordingWork;
                _operationCancellation.Token.ThrowIfCancellationRequested();
                if (_disposed) return;
                AppDiagnostics.Write("dictation.start");
                // A plugin that delivers the dictation itself has no field to lock: a game's chat field only exists once
                // the chat is open, and UI Automation queries against games only fail slowly.
                // Neither does a workflow known by now that sends the text to another app.
                if (OutputPreferences.Current is { AutoPaste: true, LockPasteToFocusedField: true } && !StaysInTypeWhisper
                    && (workflow ?? (ruleMatched ? _workflowAtStart : null))?.TargetApp is null
                    && await DictationTargetPlanAsync() is null)
                    _originalField = await OriginalDictationField.CaptureAsync(_target, processId, _operationCancellation.Token);
                if (_setupOutputAtStart is not null) { _targetHostAtStart = null; _workflowAtStart = null; }
                else if (workflow is null) { if (!ruleMatched) await CaptureWorkflowAtStartAsync(); }
                else { _targetHostAtStart = null; _workflowAtStart = workflow; }
                var resolvedTask = WorkflowTranscriptionTask.Resolve(WorkflowTranscriptionTask.SelectedTaskFor(_workflowAtStart), globalTaskAtStart, SupportsTranslation);
                // The overlay configured live preview for the global task when recording began.
                if (resolvedTask != _taskAtStart)
                {
                    _taskAtStart = resolvedTask; Changed?.Invoke();
                    AppDiagnostics.Write($"dictation.task-resolved task={resolvedTask}");
                }
                // The spoken language follows the same rule, before any streaming connection or preview decodes.
                string resolvedLanguage;
                try { resolvedLanguage = WorkflowSpokenLanguage.Resolve(WorkflowSpokenLanguage.SelectedLanguageFor(_workflowAtStart), _languageAtStart, LanguageChoices, DetectsLanguage); }
                catch (NotSupportedException) when (workflow is null && _workflowAtStart is { Error: null })
                {
                    // An automatic rule matched after capture began: keep the speech for review in the global language.
                    _workflowAtStart = AutomaticWorkflowSnapshot.Rejected(Loc.T("This workflow's spoken language is not supported by the current transcription model. Review your transcript; nothing was pasted."));
                    resolvedLanguage = _languageAtStart;
                    // None of the rejected rule's settings apply, including its task. A global translation the
                    // model cannot run falls back to the original-language transcript.
                    var reviewTask = globalTaskAtStart == TranscriptionTask.Translate && !SupportsTranslation ? TranscriptionTask.Transcribe : globalTaskAtStart;
                    if (reviewTask != _taskAtStart) { _taskAtStart = reviewTask; Changed?.Invoke(); }
                    AppDiagnostics.Write("dictation.language-rejected");
                }
                // A workflow's own language, also automatic detection, replaces every language selected in Dictation.
                if (!WorkflowSpokenLanguage.Inherits(WorkflowSpokenLanguage.SelectedLanguageFor(_workflowAtStart))) _hintsAtStart = [];
                if (resolvedLanguage != _languageAtStart)
                {
                    _languageAtStart = resolvedLanguage;
                    AppDiagnostics.Write($"dictation.language-resolved language={resolvedLanguage}");
                }
                _workflowActionAtStart = FindWorkflowAction(_workflowAtStart?.TargetActionPluginId);
                _submit.Resolve(AutoEnterModeAtStart == WorkflowAutoEnterMode.DuringDictation);
                AppDiagnostics.Write($"dictation.submit.resolved decision={_submit.Arming}");
                _workflowMemoryAtStart = FindWorkflowMemory(_workflowAtStart?.MemoryPluginId);
                _operationCancellation.Token.ThrowIfCancellationRequested();
                if (_disposed) return;
                NativeMethods.GetWindowThreadProcessId(_target, out var currentTargetProcessId);
                if (!DictationStartupTarget.IsValid(_target, FrontDuringStart(), TrayMenuHandle, processId, currentTargetProcessId)
                    && !KeepForReviewAfterTargetChange(adoptEarlyCapture))
                {
                    AppDiagnostics.Write("dictation.target-changed");
                    SetStatus(Loc.T("The target changed during recording setup. Focus your text field and try again."), DictationPhase.Idle);
                    return;
                }
                _dictionarySnapshot = Task.Run(() => DictationDictionarySnapshot.Load(DictationDictionarySnapshot.StoragePath));
                // A recording the user already finished needs neither a live stream nor a preview, and its transcription
                // starts right away.
                if (_earlyStopSamples is null && !await StartCloudStreamAsync()) PrepareTranscriptionConnection();
                _operationCancellation.Token.ThrowIfCancellationRequested();
                if (_disposed) return;
                NativeMethods.GetWindowThreadProcessId(_target, out currentTargetProcessId);
                if (!DictationStartupTarget.IsValid(_target, FrontDuringStart(), TrayMenuHandle, processId, currentTargetProcessId)
                    && !KeepForReviewAfterTargetChange(adoptEarlyCapture))
                {
                    await StopCloudStreamAsync();
                    AppDiagnostics.Write("dictation.target-changed");
                    SetStatus(Loc.T("The target changed during recording setup. Focus your text field and try again."), DictationPhase.Idle);
                    return;
                }
                _snippetSnapshot = Task.Run(() => DictationSnippetSnapshot.Load(DictationSnippetSnapshot.StoragePath));
                _boostVocabulary = DictionaryBoostingPreferences.Load();
                _ctcAtStart = RescoresWithCtc && CtcVocabulary.Enabled;
                if (_cloudStream is null && _earlyStopSamples is null && LivePreviewEnabled && SupportsLiveTranscription &&
                    (!UsesRegistryProvider || ActiveRegistryProvider is { SupportsPcm: true, SupportsLocalLivePreview: true } preview && PackageIsLocal(preview.PluginId)))
                    _livePreview.Start(() => _audio.HasSpeechEnergy ? _audio.GetCurrentBuffer(LocalLivePreview.MaximumPreviewSamples) : null,
                        DecodePreviewAsync,
                        text => { _hasConfirmedPreviewText |= !string.IsNullOrWhiteSpace(text); LivePreviewText = text; LivePreviewChanged?.Invoke(); },
                        _ => { LivePreviewText = TranscriptionPolicyRefusal() ?? Loc.T("Live preview unavailable · final transcription will continue."); LivePreviewChanged?.Invoke(); AppDiagnostics.Write("dictation.live-preview.failed"); });
                OfferWorkflows();
                AppDiagnostics.Write("dictation.startup.complete");
                preparingRecording = false;
                return;
            }

            finishingRecording = true;
            // Enter after this point reaches the app; the decision belongs to the recording that just ended.
            _submit.Close();
            var submitRequested = _submit.Requested;
            AppDiagnostics.Write($"dictation.stop decision={(submitRequested ? "submit" : "insert")}");
            StopSilenceMonitoring();
            _livePreview.Cancel();
            _lastDuration = _audio.RecordingDuration;
            var preGainPeakRms = _audio.PreGainPeakRmsLevel;
            SetStatus(Loc.T("Finishing recording…"), DictationPhase.Processing);
            if (TranscriptionPolicyRefusal() is not null) _cloudStream?.Cancel();
            var captured = await _audio.StopRecordingWithRecoveryAsync();
            recoveryLease = captured.RecoveryLease;
            var samples = captured.Samples;
            var microphoneLost = captured.MicrophoneLost;
            // The recording ended with its microphone, not when a loading model let the stop through.
            _microphoneLossNotice = microphoneLost ? MicrophoneLostText : "";
            if (microphoneLost) _lastDuration = TimeSpan.FromSeconds((samples?.Length ?? 0) / 16000.0);
            if (_earlyStopSamples is { } spoken)
            {
                _earlyStopSamples = null;
                // The microphone stayed open until the model was ready; keep only what was dictated.
                if (samples?.Length > spoken)
                {
                    samples = samples[..spoken];
                    AppDiagnostics.Write("dictation.early-trim");
                    _lastDuration = TimeSpan.FromSeconds(spoken / 16000.0);
                    await StopCloudStreamAsync();
                }
            }
            _effects.End();
            _sounds.PlayStopSound();
            // Cancel and drain the preview before the final decode uses the same recognizer.
            // Isolated native engines have a bounded cancellation grace period.
            await _livePreview.StopAsync();
            // The policy decides now, not when the recording began. A refusal is the reason shown even for a recording too
            // short to keep; any other one ends as a failed dictation, which keeps the audio where recovery is on.
            _operationCancellation.Judge(TranscriptionPolicyRefusal());
            if (_operationCancellation.Refusal is null) _operationCancellation.Token.ThrowIfCancellationRequested();
            // Use captured samples for the policy and history, never decoder padding or elapsed stop time.
            var rawDuration = (samples?.Length ?? 0) / 16000.0;
            var recognizeQuietClips = _textAtStart.TranscribeShortQuietClipsAggressively;
            var speechChecked = samples is not null && ShortClipCapturePolicy.NeedsSpeechCheck(rawDuration, _hasConfirmedPreviewText, recognizeQuietClips);
            var speech = speechChecked
                ? await Task.Run(() => SpeechCheck.Check(samples, _operationCancellation.Token), _operationCancellation.Token) : SpeechVerdict.Unknown;
            var captureDecision = ShortClipCapturePolicy.Classify(rawDuration, preGainPeakRms,
                _hasConfirmedPreviewText, recognizeQuietClips, speech);
            AppDiagnostics.Write($"dictation.captured {ShortClipCapturePolicy.Describe(captureDecision, rawDuration, preGainPeakRms, speech)} streaming={_cloudStream is not null} previewOnly={_cloudStream?.IsPreviewOnly == true}");
            // Advice about holding the shortcut or speaking up does not help when the microphone went away.
            void EndWithoutText(string reason)
            {
                if (KeepDictationRefusal() is { } refused) SetStatus(refused);
                else if (microphoneLost) SetStatus(MicrophoneLostText, DictationPhase.Error);
                else SetStatus(reason);
            }
            if (samples is null || captureDecision == ShortClipCaptureDecision.TooShort)
            { EndWithoutText(Loc.T("Recording was too short. Hold the shortcut a little longer.")); return; }
            // The recovery audio goes only once it is certain that nobody spoke, so a recording that skipped the check gets it now.
            async Task<bool> MayHoldSpeechAsync()
            {
                if (!speechChecked && !_hasConfirmedPreviewText && _recoveryAtStart.Enabled)
                    speech = await Task.Run(() => SpeechCheck.Check(samples, _operationCancellation.Token), _operationCancellation.Token);
                return ShortClipCapturePolicy.MayHoldSpeech(_hasConfirmedPreviewText, speech);
            }
            if (captureDecision == ShortClipCaptureDecision.NoSpeech)
            { preserveRecovery = await MayHoldSpeechAsync(); EndWithoutText(Loc.T("No speech energy detected. Speak closer to the microphone or enable Recognize short, quiet clips.")); return; }
            _operationCancellation.Token.ThrowIfCancellationRequested();
            SetStatus(Loc.T("Transcribing with {0}…", ActiveModelName), DictationPhase.Processing);
            var transcriptionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            var streamedText = _cloudStream is null ? null : await _cloudStream.FinishAsync(samples.Length);
            _operationCancellation.Token.ThrowIfCancellationRequested();
            var decoded = streamedText is null
                ? await DecodeFinalAsync(ShortClipCapturePolicy.PadForFinalDecode(samples))
                : (Text: streamedText, Timings: Array.Empty<VocabularyTokenTiming>(), DetectedLanguage: _cloudStream?.DetectedLanguage, NoSpeechProbability: (float?)null);
            var transcriptionSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(transcriptionStarted).TotalSeconds;
            _operationCancellation.Token.ThrowIfCancellationRequested();
            var rawText = decoded.Text;
            AppDiagnostics.Write($"dictation.transcribed empty={string.IsNullOrWhiteSpace(rawText)}");
            if (FinalSpeechPolicy.ShouldReject(rawText, decoded.NoSpeechProbability,
                _hasConfirmedPreviewText, _textAtStart.TranscribeShortQuietClipsAggressively))
            { AppDiagnostics.Write("dictation.no-speech"); preserveRecovery = await MayHoldSpeechAsync(); EndWithoutText(Loc.T("No speech recognized. Ready to try again.")); return; }
            // Empty final output does not reuse preview text or its unrelated token timings.
            if (string.IsNullOrWhiteSpace(rawText)) { preserveRecovery = await MayHoldSpeechAsync(); EndWithoutText(Loc.T("No speech recognized. Ready to try again.")); return; }
            if (_setupOutputAtStart is { } setupOutput)
            {
                // A setup sample never pastes into another app or creates a history entry.
                _operationCancellation.Token.ThrowIfCancellationRequested();
                if (_disposed) return;
                setupOutput(rawText);
                _microphoneLossNotice = "";
                SetStatus(Loc.T("Setup dictation completed.") + (microphoneLost ? " · " + MicrophoneLostText : ""), DictationPhase.Completed);
                return;
            }
            var dictionary = _dictionarySnapshot is null ? null : await _dictionarySnapshot;
            var refinedText = rawText;
            var recordingId = Guid.NewGuid();
            if (_ctcAtStart && dictionary is not null && CtcVocabulary.Enabled)
            {
                SetStatus(Loc.T("Checking vocabulary with CTC…"), DictationPhase.Processing);
                var refined = await CtcVocabulary.RefineAsync(recordingId, rawText, samples, decoded.Timings, dictionary.EnabledCtcEntries, _operationCancellation.Token);
                refinedText = refined.Text;
                if (refined.Error is not null) System.Diagnostics.Debug.WriteLine(refined.Error);
            }
            else CtcVocabulary.Trace($"{recordingId} host-skipped enabledAtStart={_ctcAtStart} enabledNow={CtcVocabulary.Enabled} dictionaryLoaded={dictionary is not null}");
            // A spoken "press enter" is removed before post-processing, as on macOS.
            var autoEnterMode = submitRequested ? WorkflowAutoEnterMode.DuringDictation : AutoEnterModeAtStart;
            var autoEnter = WorkflowAutoEnterResolver.Resolve(refinedText, autoEnterMode, submitRequested);
            refinedText = autoEnter.Text;
            var boostVocabulary = _boostVocabulary && !_ctcAtStart;
            var snippets = _snippetSnapshot is null ? null : await _snippetSnapshot;
            var llmUsage = new WorkflowLlmUsage(LlmDisplayNames);
            var processed = await new DictationLexiconSnapshot(dictionary, snippets).ProcessAsync(refinedText, _textAtStart, _languageAtStart,
                DictationProvenance.ResolveLanguage(decoded.DetectedLanguage, _languageAtStart), boostVocabulary,
                ReadSnippetClipboardAsync, _operationCancellation.Token, _taskAtStart, _targetApp, _engineAtStart, _modelAtStart,
                WorkflowProcessor(_languageAtStart, decoded.DetectedLanguage, llmUsage),
                BindTextProcessors(_processorsAtStart, DictationProvenance.ResolveLanguage(decoded.DetectedLanguage, _languageAtStart),
                    _targetApp, _workflowAtStart?.Name, rawDuration), LogWorkflowProblem);
            var notices = processed.Warnings.ToList();
            // A workflow that only tidies up leaves a text that is good enough to insert. Every other one promised
            // something else, so its text waits for the user.
            var problem = processed.WorkflowProblem;
            var untidied = problem is not null && _workflowAtStart?.OnlyTidiesUp == true;
            var heldBack = problem is not null && !untidied;
            var text = processed.Text;
            _operationCancellation.Token.ThrowIfCancellationRequested();
            if (_disposed) return;
            // Rewrites and flushes the snippet file, so the count is saved while the text is delivered.
            var usageSave = DictationLexiconSnapshot.RecordUsageAsync(DictationSnippetSnapshot.StoragePath, processed.AppliedSnippetIds);
            var record = new TranscriptionRecord
            {
                Id = recordingId.ToString(), Timestamp = _started, CreatedAt = DateTime.UtcNow,
                SourceKind = "dictation",
                WorkflowId = _workflowAtStart?.Id, ProfileName = _workflowAtStart?.Name,
                Status = heldBack ? TranscriptionRecordStatus.WorkflowPostProcessingFailed
                    : processed.TextProcessors?.Any(item => item.Status == "failed") == true ? TranscriptionRecordStatus.TextProcessorFailed : TranscriptionRecordStatus.Succeeded,
                TextProcessors = processed.TextProcessors?.ToArray(),
                WorkflowFailureMessage = problem?.Message,
                RawText = rawText, FinalText = text, DurationSeconds = rawDuration,
                EngineUsed = _engineAtStart, ModelUsed = _modelAtStart, TranscriptionTaskUsed = _taskAtStart == TranscriptionTask.Translate ? "translate" : "transcribe",
                TranscriptionSeconds = transcriptionSeconds,
                LlmProvider = llmUsage.Provider, LlmModel = llmUsage.Model, LlmSeconds = llmUsage.Seconds,
                Language = DictationProvenance.ResolveLanguage(decoded.DetectedLanguage, _languageAtStart),
                AppName = _targetApp == "Target app" ? null : _targetApp,
                AppProcessName = _targetApp == "Target app" ? null : _targetApp,
                AppUrl = _targetHostAtStart
            };
            var submitSkipped = false;
            var submitWithheld = false;
            var enterWithheldAfterLoss = false;
            ClipboardInsertion? unconfirmed = null;
            var uncheckedPaste = false;
            var delivery = new DictationOutputDelivery(_history);
            _targetAppMissing = null;
            AppDiagnostics.Write("delivery.begin");
            var outcome = PageOutput is { } page ? await DeliverToPageAsync(page, delivery, record, samples)
                : await delivery.DeliverAsync(record, !heldBack && !_reviewAfterTargetChange ? _outputAtStart : _outputAtStart with { AutoPaste = false },
                () => OutputPreferences.Current, async () =>
                {
                    // Recheck after waiting: settings can change while modifiers are held.
                    var keysHeld = System.Diagnostics.Stopwatch.StartNew();
                    var waitedForKeys = false;
                    // Whoever holds the shortcut to speak still holds it when the microphone goes away, so the text waits
                    // up to half a minute for the release. The overlay says meanwhile that the recording has ended.
                    for (var attempt = 0; attempt < (microphoneLost ? 1200 : 40) && ModifiersHeld(); attempt++) { waitedForKeys = true; await Task.Delay(25, _operationCancellation.Token); }
                    if (waitedForKeys) AppDiagnostics.Write($"delivery.waited-for-keys delayMs={keysHeld.ElapsedMilliseconds}");
                    _operationCancellation.Token.ThrowIfCancellationRequested();
                    if (_disposed || !_outputAtStart.RestrictedBy(OutputPreferences.Current).AutoPaste ||
                        ModifiersHeld()) { AppDiagnostics.Write("delivery.blocked-settings-modifiers-or-disposed"); return false; }
                    // Restoring the field or opening another app would also bring a window to the front.
                    if (!await ReturnToTargetAsync()) { AppDiagnostics.Write("delivery.blocked-key-held"); return false; }
                    _operationCancellation.Token.ThrowIfCancellationRequested();
                    // A workflow can send the text to another app; the window the dictation started in and its field
                    // lock then play no part, and neither does a plugin that handles that window.
                    var targetApp = TargetAppAtStart;
                    var targetDelivers = targetApp is null && await DictationTargetPlanAsync() is not null && _targetPlugin is not null;
                    var lockField = targetApp is null && !targetDelivers && _outputAtStart.RestrictedBy(OutputPreferences.Current).LockPasteToFocusedField;
                    if (lockField)
                    {
                        if (_originalField is null) { AppDiagnostics.Write("delivery.no-captured-field"); return false; }
                        if (OutputPreferences.Current.LockPasteToFocusedField &&
                            !await _originalField.RestoreAsync(_operationCancellation.Token)) { AppDiagnostics.Write("delivery.restore-failed"); return false; }
                        if (!await _originalField.IsCurrentAsync(_operationCancellation.Token)) { AppDiagnostics.Write("delivery.field-not-current"); return false; }
                    }
                    TargetAppDelivery? sent = null;
                    if (targetApp is not null)
                    {
                        if (await ActivateTargetAppAsync(targetApp) is not { } activated) return false;
                        sent = activated;
                    }
                    else if (NativeMethods.GetForegroundWindow() is var front && front != _target) { AppDiagnostics.Write($"delivery.target-not-foreground {WindowKind(front)}"); return false; }
                    var window = sent?.Window ?? _target;
                    // A canceled or failed paste still returns to the window the user came from.
                    try
                    {
                        // The plugin delivers into its app itself, such as a game's chat with its own Enter per message.
                        // It would send a text that was not tidied up just the same, which nobody can take back.
                        // So would a message that ends where the microphone went away, unless the user ended it with Enter.
                        if (targetDelivers) return !untidied && (!microphoneLost || submitRequested) && await DeliverToTargetAsync(text);
                        // Spacing and casing for the cursor position only reach the target field; history, API and
                        // actions keep the final text. A field without readable context gets the text unchanged.
                        var context = _textAtStart.AppAwareFormattingEnabled ? await InsertionContextReader.ReadAsync(window) : null;
                        _operationCancellation.Token.ThrowIfCancellationRequested();
                        AppDiagnostics.Write($"delivery.context available={context is not null}");
                        // Casing follows the language of the pasted text: English after native translation, unknown
                        // after a translation workflow, otherwise the dictated language.
                        var outputLanguage = _workflowAtStart?.Translates == true ? null
                            : _taskAtStart == TranscriptionTask.Translate ? "en" : record.Language;
                        var pasted = DictationInsertionText.ForPaste(text, context, _textAtStart.StripFinalPeriodFromStandaloneValues, outputLanguage);
                        // A dictation of only a spoken line break must still insert it.
                        if (pasted.Length == 0) pasted = text;
                        var submit = WorkflowAutoEnterResolver.ShouldPressEnterAfterInsertion(autoEnterMode, autoEnter, pasted,
                            record.Status != TranscriptionRecordStatus.Succeeded, cutShort: microphoneLost);
                        // A text that was not tidied up is for the user to check before it is sent.
                        submitWithheld = untidied && submit;
                        submit &= !untidied;
                        var insertion = await _inserter.InsertAsync(pasted, window, () =>
                            !_disposed && !_operationCancellation.Token.IsCancellationRequested &&
                            _outputAtStart.RestrictedBy(OutputPreferences.Current).AutoPaste &&
                            (targetApp is not null || !_outputAtStart.RestrictedBy(OutputPreferences.Current).LockPasteToFocusedField || _originalField?.RecentlyVerified == true),
                            // The target app is not the window the user looks at, so its password fields are refused whatever
                            // the paste lock says; the text then stays on the clipboard and in review.
                            async () => sent is { } target ? !await FocusedPasswordFieldAsync(target.Window)
                                : !_outputAtStart.RestrictedBy(OutputPreferences.Current).LockPasteToFocusedField ||
                                (_originalField is not null && await _originalField.IsCurrentAsync(_operationCancellation.Token)), submit,
                            () => _outputAtStart.RestrictedBy(OutputPreferences.Current).PreserveClipboard,
                            // A chat app moves a paste on a button into its message field; Enter may follow it there.
                            followPasteRedirect: sent is not null,
                            // Only an Enter the user pressed follows a paste that could not be confirmed in its field.
                            submitUnconfirmed: ClipboardPasteOperation.SubmitsUnconfirmed(autoEnterMode)
                                || autoEnterMode == AutoEnterModeAtStart && _workflowAtStart?.SubmitWithoutFieldCheck == true);
                        var inserted = insertion.Inserted;
                        if (insertion.Sent && !inserted) unconfirmed = insertion;
                        uncheckedPaste = insertion.Unchecked;
                        enterWithheldAfterLoss = microphoneLost && insertion.Sent && !submit && !submitWithheld
                            && WorkflowAutoEnterResolver.ShouldPressEnterAfterInsertion(autoEnterMode, autoEnter, pasted, record.Status != TranscriptionRecordStatus.Succeeded);
                        submitSkipped = insertion.Sent && submit && !insertion.Submitted;
                        // Corrections are learned in the field the user keeps working in, which the target app is not.
                        if (sent is null && inserted && !_disposed && !_operationCancellation.Token.IsCancellationRequested && record.Status == TranscriptionRecordStatus.Succeeded)
                            _ = ObserveCorrectionsAfterPasteAsync(pasted, _target, _operationCancellation.Token);
                        return inserted;
                    }
                    finally { if (sent is { } delivered) await ReturnFromTargetAppAsync(delivered); }
                }, _operationCancellation.Token, samples, 16000,
                _reviewAfterTargetChange || string.IsNullOrWhiteSpace(_workflowAtStart?.TargetActionPluginId) ? null : ct => ExecuteWorkflowActionAsync(
                    _workflowActionAtStart, text, new TypeWhisper.PluginSDK.Models.ActionContext(record.AppName, record.AppProcessName,
                        record.AppUrl, record.Language, rawText), ct),
                () => ClipboardText.TrySet(record.FinalText), () => unconfirmed is not null);
            if (_reviewAfterTargetChange && outcome.ReviewReason == DictationReviewReason.AutomaticPasteDisabled)
                outcome = outcome with { Message = Loc.T("The window changed while the model was loading, so nothing was inserted. Copy the text, then paste it where you want it.") };
            // Ctrl+V was sent, but nothing shows that the text arrived. It may be there, so this neither claims success nor
            // failure, and no window comes to the front while the text is at hand on the clipboard or in the history.
            var arrivalUnknown = outcome.ArrivalUnknown;
            if (arrivalUnknown) outcome = outcome with
            {
                CopiedToClipboard = unconfirmed!.Value.TextOnClipboard, NeedsReview = !unconfirmed.Value.TextOnClipboard && !outcome.Saved,
                Failed = outcome.StorageWarning is not null || !unconfirmed.Value.TextOnClipboard && !outcome.Saved
            };
            preserveRecovery = outcome.Failed || record.Status != TranscriptionRecordStatus.Succeeded;
            AppDiagnostics.Write(arrivalUnknown ? "delivery.unconfirmed" : outcome.NeedsReview ? "delivery.review"
                : uncheckedPaste ? "delivery.unchecked" : "delivery.completed");
            if (await usageSave is { } usageError) notices.Add(usageError);
            var snippetError = notices.Count == 0 ? null : string.Join(" · ", notices);
            if (_disposed) return;
            if (!outcome.Committed) _operationCancellation.Token.ThrowIfCancellationRequested();
            if (_lastCompletedDictation.TryPublish(outcome, outcome.Committed ? CancellationToken.None : _operationCancellation.Token)) PublishApiDictationRecord(outcome.Record);
            LastUnsavedText = outcome.Saved ? null : text;
            if (!outcome.NeedsReview) LivePreviewText = text;
            // A blocked or failed paste leaves the text on the clipboard, as on macOS, and says so where the
            // user looks while dictating. The overlay only claims a copy that succeeded.
            var pasteFailed = outcome.ReviewReason == DictationReviewReason.PasteFailed;
            if (pasteFailed && !arrivalUnknown) outcome = outcome with { CopiedToClipboard = ClipboardText.TrySet(outcome.Record.FinalText, excludeFromHistory: true) };
            // The review names the workflow's target app that was not open, instead of a field to check.
            if (pasteFailed && _targetAppMissing is { } closedApp)
                outcome = outcome with { Message = Loc.T("{0} is not open, so nothing was inserted. Open {0}, then paste the text there.", closedApp) };
            var help = problem is null ? null : HelpWith(problem);
            if (heldBack) outcome = outcome with
            {
                Title = WorkflowProblemTexts.Title(_workflowAtStart?.Template, _workflowAtStart?.Name), Message = WorkflowProblemTexts.HeldBack(problem!)
            };
            else if (untidied && outcome.NeedsReview)
                outcome = outcome with { Message = WorkflowProblemTexts.NotTidiedUp(problem!, false, false) + " " + outcome.Message };
            var message = !pasteFailed ? outcome.Message
                : arrivalUnknown ? outcome.CopiedToClipboard ? Loc.T("Check whether the text arrived. It is also on the clipboard.")
                    : outcome.Saved ? Loc.T("Check whether the text arrived. It is also in the history.")
                    : Loc.T("Check whether the text arrived. You can copy it from the review window.")
                : _targetAppMissing is { } missingApp ? outcome.CopiedToClipboard
                    ? Loc.T("{0} is not open, so nothing was inserted. The text is on the clipboard.", missingApp)
                    : Loc.T("{0} is not open, so nothing was inserted. Copy the text from the review window.", missingApp)
                : outcome.CopiedToClipboard
                ? Loc.T("Not inserted. The text is on the clipboard.") : Loc.T("Not inserted. Copy the text from the review window.");
            if (submitSkipped) message += " · " + Loc.T("Enter was not pressed.");
            if (untidied && !outcome.NeedsReview)
            {
                var untidiedText = WorkflowProblemTexts.NotTidiedUp(problem!, outcome.Inserted && PageOutput is null, submitWithheld);
                message = pasteFailed ? untidiedText + " " + message : untidiedText;
                if (_tidyUpNotices.Failed(_workflowAtStart!.Id ?? "", problem!)) TidyUpSkipped?.Invoke(untidiedText, help!);
            }
            else if (problem is null && _workflowAtStart is { OnlyTidiesUp: true, Id: { } tidied }) _tidyUpNotices.Succeeded(tidied);
            // The text ends where the microphone went away, which the user has to hear about wherever the text went.
            if (microphoneLost)
            {
                if (enterWithheldAfterLoss) _microphoneLossNotice += " · " + Loc.T("Enter was not pressed.");
                message += " · " + _microphoneLossNotice;
                if (outcome.NeedsReview) outcome = outcome with { Message = outcome.Message + " · " + _microphoneLossNotice };
            }
            _copyChosen = !pasteFailed && !outcome.NeedsReview && outcome.CopiedToClipboard;
            _notTidiedUp = untidied && !pasteFailed && !outcome.NeedsReview;
            SetStatus(snippetError is null ? message : message + " · " + snippetError,
                pasteFailed ? outcome.CopiedToClipboard ? DictationPhase.Copied : DictationPhase.Error
                    : outcome.NeedsReview ? DictationPhase.Idle : DictationPhase.Completed);
            if (outcome.NeedsReview) ReviewRequested?.Invoke(outcome, heldBack ? help : null);
            else
            {
                OutputCompleted?.Invoke(recordingId);
                if (outcome.StorageWarning is not null) OutputWarning?.Invoke(outcome.Message);
            }
            ReadCompletedDictation(record, outcome, processed.Warnings.Count == 0);

        }
        catch (Exception ex) when (ex is not OutOfMemoryException && _operationCancellation.Token.IsCancellationRequested && _operationCancellation.Refusal is null)
        {
            AppDiagnostics.Write("dictation.canceled");
            preserveRecovery = _disposed && !preparingRecording;
            StopSilenceMonitoring();
            await StopRecoveryCaptureAsync(preserve: preserveRecovery);
            _effects.End();
            await _livePreview.StopAsync();
            if (!_disposed) SetStatus(Loc.T("Dictation canceled. Ready to try again."));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var refusal = KeepDictationRefusal() ?? (_dictationRefusal = (ex as ManagedPolicyDeniedException)?.Message);
            if (refusal is not null) AppDiagnostics.Write("dictation.policy-refused");
            else AppDiagnostics.Write("dictation.failed", ex);
            preserveRecovery = !preparingRecording;
            StopSilenceMonitoring();
            _livePreview.Cancel();
            try { await StopRecoveryCaptureAsync(preserve: preserveRecovery); }
            catch (Exception stopError) when (stopError is not OutOfMemoryException)
            { AppDiagnostics.Write("dictation.recovery-stop.failed", stopError); }
            finally { _effects.End(); await _livePreview.StopAsync(); }
            _sounds.PlayErrorSound();
            SetStatus(Loc.T("Dictation failed: {0}", refusal ?? ex.Message), DictationPhase.Error);
        }
        finally
        {
            try
            {
                if (adoptEarlyCapture) _earlyCapture = false;
                if (preparingRecording)
                {
                    StopSilenceMonitoring();
                    await StopRecoveryCaptureAsync(preserve: false);
                    _effects.End();
                    try { await previousRecordingWork; }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { if (ex is not OperationCanceledException) AppDiagnostics.Write("dictation.previous-work.failed", ex); }
                    // Status may have been published while early capture was still active.
                    // Refresh the tray and overlay after discarding an aborted startup.
                    if (!_disposed) Changed?.Invoke();
                }
                await FinishRecoveryLeaseAsync(recoveryLease, preserveRecovery || _disposed);
                if (!_audio.IsRecording) { _submit.Reset(); _workflowChoice.End(); if (_originalField is not null) await _originalField.DisposeAsync(); _originalField = null; _setupOutputAtStart = null; _effects.End(); await StopCloudStreamAsync(); await RestoreWorkflowModelAsync(); }
                if (finishingRecording) PublishMicrophoneNoticeAfterDictation();
                if (!_audio.IsRecording) AppDiagnostics.EndDictation();
            }
            finally { _gate.Release(); ApplySelectionDeferredByRecording(); }
        }
    }

    // The reason outlives the operation it ended, for the caller of the API that asks about this dictation later.
    private string? KeepDictationRefusal()
    {
        if (_operationCancellation.Refusal is { } refused) _dictationRefusal = refused;
        return _operationCancellation.Refusal;
    }

    internal string? LastUnsavedText { get; private set; }
    // Observation needs the pasted text in the field, which the target has consumed once
    // the clipboard is restored. A newer dictation replaces the operation token and wins.
    private async Task ObserveCorrectionsAfterPasteAsync(string text, IntPtr target, CancellationToken operation)
    {
        await _inserter.Restored;
        if (_disposed || _operationCancellation.Token != operation || operation.IsCancellationRequested) return;
        try { CorrectionLearning.Observe(text, target); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { AppDiagnostics.Write("correction.observe.start-failed", ex); }
    }
    private async Task<string> DecodePreviewAsync(float[] samples, CancellationToken cancellation)
    {
        using var dictation = TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _operationCancellation.Token);
        if (!UsesRegistryProvider) DenyLocalTranscriptionIfRefused();
        // An engine writes text for a noise in the preview too, and preview text counts as proof of speech at the stop.
        if (!_previewHeardSpeech && !_textAtStart.TranscribeShortQuietClipsAggressively)
        {
            if (await Task.Run(() => SpeechCheck.Check(samples, linked.Token), linked.Token) == SpeechVerdict.NoSpeech) return "";
            _previewHeardSpeech = true;
        }
        return (UsesRegistryProvider ? await DecodeRegistryAsync(samples, linked.Token)
            : await _transcriptionPlugin.DecodeAsync(samples, false, _taskAtStart == TranscriptionTask.Translate, linked.Token, new(_languageAtStart, _hintsAtStart))).Text;
    }
    // A dictation's text: the provider may clean it up and leaves speaker labels out (TranscriptionPurpose.Dictation).
    private async Task<(string Text, VocabularyTokenTiming[] Timings, string? DetectedLanguage, float? NoSpeechProbability)> DecodeFinalAsync(float[] samples, bool includeTimings = true)
    {
        using var dictation = TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation);
        if (UsesRegistryProvider) return await DecodeRegistryAsync(samples, _operationCancellation.Token);
        // The registry enforces policy for its roles; the local engine is checked here.
        DenyLocalTranscriptionIfRefused();
        return await _transcriptionPlugin.DecodeAsync(samples, includeTimings, _taskAtStart == TranscriptionTask.Translate, _operationCancellation.Token, new(_languageAtStart, _hintsAtStart));
    }
    private void StopSilenceMonitoring()
    {
        _silence = null;
        _silenceTimer.Stop();
        _silenceClock.Stop();
    }
    private void SetStatus(string status, DictationPhase? phase = null)
    {
        if (_disposed) return;
        if (phase != DictationPhase.LoadingModel) _showModelLoadingForDictation = false;
        Status = status;
        var finishing = _phase == DictationPhase.Processing;
        _phase = phase ?? (_audio.IsRecording ? DictationPhase.Recording : DictationPhase.Idle);
        if (_phase != DictationPhase.Completed) _copyChosen = _notTidiedUp = false;
        // Any other processing, such as that of a file, is not about the dictation before it.
        if (_phase != DictationPhase.Completed && !(finishing && _phase == DictationPhase.Processing)) _microphoneLossNotice = "";
        ObserveDictationTarget();
        Changed?.Invoke();
    }

    // For the diagnostic log: whose window is in front instead of the target, without naming the app.
    private string WindowKind(IntPtr window)
    {
        NativeMethods.GetWindowThreadProcessId(window, out var process);
        return $"foreground={window != IntPtr.Zero} targetProcess={process != 0 && process == _targetProcessId} ownProcess={process == Environment.ProcessId}";
    }
    private static bool ModifiersHeld() => new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(key => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0);

    public ValueTask DisposeAsync() => new(ShutdownAsync());
}
