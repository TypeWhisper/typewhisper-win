using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal sealed record LocalTranscriptionLease(IPcmTranscriptionEnginePlugin Engine, IAsyncDisposable Lifetime);
internal sealed record LocalModelState(PluginModelInfo Model, bool Downloaded)
{
    /// <summary>How many bytes a newer version takes to download, or null when there is none.</summary>
    internal long? UpdateBytes { get; init; }
    /// <summary>What the newer version does better, in the plugin's own words.</summary>
    internal string? UpdateSummary { get; init; }
}

// The dictation owner drains inference before switching models. Downloads may run
// alongside inference; this gate prevents package disposal or a competing model operation.
internal sealed class LocalTranscriptionPlugin : IAsyncDisposable
{
    internal const string PluginId = "com.typewhisper.sherpa-onnx";
    internal const string ModelId = "parakeet-tdt-0.6b";
    internal const string AccelerationSetting = "Acceleration";
    // Automatic uses the graphics card once its files are installed and the CPU otherwise. Plugin 1.3 reaches the
    // graphics card through Vulkan, earlier versions through NVIDIA CUDA, so the choice follows what the plugin offers.
    internal IReadOnlyList<TranscriptionAccelerationPreference> AccelerationChoices => GpuChoice is { } gpu
        ? [TranscriptionAccelerationPreference.Auto, TranscriptionAccelerationPreference.Cpu, gpu]
        : [TranscriptionAccelerationPreference.Auto, TranscriptionAccelerationPreference.Cpu];
    internal TranscriptionAccelerationPreference? GpuChoice =>
        _lease?.Engine.SupportedAccelerationBackends is not { } backends ? null
        : backends.Contains(TranscriptionAccelerationBackend.AmdVulkan) ? TranscriptionAccelerationPreference.AmdVulkan
        : backends.Contains(TranscriptionAccelerationBackend.NvidiaCuda) && CudaArchitecture ? TranscriptionAccelerationPreference.NvidiaCuda
        : null;
    private LocalTranscriptionLease? _lease;
    private readonly IPluginHostServices _host;
    private readonly Func<Task<LocalTranscriptionLease>> _load;
    private readonly Func<string> _packageDirectory;
    private readonly TranscriptionIsolation? _isolation;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private CancellationTokenSource? _download;
    private readonly CancellationTokenSource _startCancellation = new();
    private bool _disposed;
    internal event Action? Changed;
    internal bool Enabled => _lease is not null;
    internal bool Ready => Enabled && ActiveModelId is not null;
    internal bool SupportsLocalLivePreview => Ready && _lease?.Engine.SupportsLocalLivePreview == true;
    internal bool SupportsTranslation => Ready && _lease?.Engine.SupportsTranslation == true;
    // An operation of the user's. The model load a start left in the background does not count: operations wait for it.
    internal bool Busy { get; private set; }
    /// <summary>The model load <see cref="InitializeAsync"/> left in the background; completed when there is none.</summary>
    internal Task StartLoad { get; private set; } = Task.CompletedTask;
    internal string? ActiveModelId { get; private set; }
    internal string? SelectedModelId => _lease?.Engine.SelectedModelId;
    internal IReadOnlyList<string> SupportedLanguages => _lease?.Engine.SupportedLanguages ?? [];
    internal bool AcceptsLanguageHints => Ready && _lease is { } lease && LanguageHintTranscription.AcceptsLanguageHints(lease.Engine);
    // A model that takes no language detects it itself. Its choice only drives text processing and is kept apart from
    // the model language, so a language saved for Canary does not silently apply to Parakeet.
    private const string TextLanguageSetting = "TextLanguage";
    private bool TakesLanguage => SupportedLanguages.Count > 0 || AcceptsLanguageHints;
    /// <summary>The ordered languages the user selected; several only from a model that accepts them.</summary>
    internal IReadOnlyList<string> SelectedLanguages
    {
        get
        {
            var supported = SupportedLanguages;
            if (!TakesLanguage) return AppSettings.NormalizeLanguageHints([SpokenLanguageChoices.Resolve(supported, _host.GetSetting<string>(TextLanguageSetting))]);
            var saved = SpokenLanguageSelection.Read(_host);
            // A model that lists its languages does not detect them, so it always gets one of them.
            return supported.Count == 0 || saved.Any(supported.Contains) ? saved : [SpokenLanguageChoices.Resolve(supported, null)];
        }
    }
    /// <summary>What a transcription asks the active model for.</summary>
    internal SpokenLanguageRequest LanguageRequest => TakesLanguage
        ? SpokenLanguageSelection.Resolve(SelectedLanguages, SupportedLanguages, AcceptsLanguageHints)
        : SelectedLanguages is [var text] ? new(text, []) : SpokenLanguageRequest.Automatic;
    internal string Language => LanguageRequest.Language;
    internal void SelectLanguage(string language) => SelectLanguages(AppSettings.NormalizeLanguageHints([language]));
    internal void SelectLanguages(IReadOnlyList<string> languages)
    {
        // A saved language the model does not list may stay in the selection; only new ones are judged.
        if (!Ready || languages.Count == 0 && SupportedLanguages.Count > 0 || languages.Count > 1 && !AcceptsLanguageHints
            || languages.Except(SelectedLanguages).Any(language => !SpokenLanguageChoices.CanSelect(SupportedLanguages, language)))
            throw new ArgumentException(Loc.T("This model does not support that language."));
        if (TakesLanguage) SpokenLanguageSelection.Save(_host, languages);
        else _host.SetSetting(TextLanguageSetting, languages is [var text] ? text : "auto");
        Changed?.Invoke();
    }
    internal string ActiveModelName => Models.FirstOrDefault(m => m.Model.Id == ActiveModelId)?.Model.DisplayName ?? Loc.T("No model loaded");
    internal string? DownloadingModelId { get; private set; }
    internal string? RemovingModelId { get; private set; }
    internal long Generation { get; private set; }
    internal bool SupportsModelRemoval => _lease?.Engine.SupportsModelRemoval == true;
    // The active or plugin-selected model is unloaded before its files are removed.
    internal bool CanRemoveModel(string modelId) => Enabled && SupportsModelRemoval;
    /// <summary>Whether removing this model leaves dictation without its loaded or saved local model.</summary>
    internal bool IsModelInUse(string modelId) => ActiveModelId == modelId || SavedModelId == modelId;
    // A choice the plugin no longer offers reads as Automatic: NVIDIA CUDA after the switch to Vulkan, which would
    // otherwise download the graphics card files unasked at startup.
    internal TranscriptionAccelerationPreference Acceleration =>
        Enum.TryParse<TranscriptionAccelerationPreference>(_host.GetSetting<string>(AccelerationSetting), out var saved)
            && AccelerationChoices.Contains(saved)
            ? saved : TranscriptionAccelerationPreference.Auto;
    // The CUDA runtime exists only for 64-bit Windows.
    private static bool CudaArchitecture => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64;
    internal bool SupportsDeviceChoice => GpuChoice is not null;
    // How the loaded model runs; null while no model is loaded.
    private TranscriptionAccelerationStatus? ActiveStatus => !Ready ? null
        : _lease!.Engine is IsolatedTranscriptionEngine isolated ? isolated.ReportedAccelerationStatus : _lease.Engine.AccelerationStatus;
    internal TranscriptionAccelerationBackend? ActiveBackend => ActiveStatus?.ActiveBackend;
    /// <summary>Why the model does not run on the graphics card the user chose; otherwise null.</summary>
    internal string? DeviceNote => Ready && _lease!.Engine is IsolatedTranscriptionEngine isolated ? isolated.DeviceNote : null;
    /// <summary>The device in use, with the reason when it is not the chosen one; null while no model is loaded.</summary>
    internal string? DeviceInUse => ActiveStatus is { } status ? TranscriptionDeviceText.InUse(status, DeviceNote) : null;
    internal double Progress { get; private set; }
    internal string? Error { get; private set; }
    internal string? Feedback { get; private set; }
    internal IReadOnlyList<LocalModelState> Models
    {
        get
        {
            var engine = _lease?.Engine;
            return engine?.TranscriptionModels.Select(m => new LocalModelState(m, engine.IsModelDownloaded(m.Id))
                { UpdateBytes = engine.ModelUpdateBytes(m.Id), UpdateSummary = engine.ModelUpdateSummary(m.Id) }).ToArray() ?? [];
        }
    }

    internal LocalTranscriptionPlugin(IPluginHostServices? host = null, Func<Task<LocalTranscriptionLease>>? load = null, Func<string>? packageDirectory = null,
        TranscriptionIsolation? isolation = null)
    {
        _isolation = isolation;
        _packageDirectory = packageDirectory ?? (() => Path.Combine(AppContext.BaseDirectory, "Plugins", PluginId));
        _host = host ?? new VocabularyHostServices(WinUIProfile.DataPath("PluginData", PluginId),
            assetDirectory: WinUIProfile.PluginAssetPath(PluginId));
        _load = load ?? LoadPackageAsync;
    }

    private async Task<LocalTranscriptionLease> LoadPackageAsync()
    {
        var directory = _packageDirectory();
        var package = await PortablePluginPackage.LoadAsync(directory, _host, LocalCtcVocabulary.HostVersion);
        if (package.Plugin is IPcmTranscriptionEnginePlugin engine)
            return _isolation?.TryIsolate(engine, directory, _host) is { } isolated
                ? new(isolated, new IsolatedLifetime(isolated, package))
                : new(engine, package);
        await package.DisposeAsync();
        throw new NotSupportedException("The local plugin does not provide PCM transcription.");
    }

    // loadInBackground: returns once the engine and its model list are available and loads the model afterwards.
    internal async Task InitializeAsync(bool loadInBackground = false)
    {
        if (_host.GetSetting<bool?>("Enabled") != false) await SetEnabledAsync(true, loadInBackground, _startCancellation.Token);
    }

    /// <summary>Ends the model load of the start, for example because the app closes; no model is active then.</summary>
    internal void CancelStartLoad()
    {
        // Callbacks are plugin code and may throw; they do not stop what ends the load.
        try { _startCancellation.Cancel(); }
        catch (AggregateException ex) { _host.Log(PluginLogLevel.Warning, "Could not cancel the model load cleanly: " + ex.Message); }
    }

    // Takes the slot for one model operation. A load the start left in the background is waited for, so an operation
    // never meets a half-loaded engine and finds the model it asks for already active.
    private async Task<bool> EnterAsync(CancellationToken ct = default)
    {
        if (!await _operations.WaitAsync(0, ct)) return false;
        if (StartLoad.IsCompleted) return true;
        Busy = true; Changed?.Invoke();
        try { await StartLoad.WaitAsync(ct); return true; }
        catch { Busy = false; _operations.Release(); Changed?.Invoke(); throw; }
    }

    internal Task SetEnabledAsync(bool enabled) => SetEnabledAsync(enabled, false, CancellationToken.None);

    private async Task SetEnabledAsync(bool enabled, bool loadInBackground, CancellationToken loadCancellation)
    {
        if (!enabled) CancelStartLoad();
        if (!await EnterAsync()) throw new InvalidOperationException(Loc.T("Finish or cancel the current model operation first."));
        Busy = true; Changed?.Invoke();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!enabled)
            {
                _host.SetSetting("Enabled", false);
                await ReleaseAsync();
                Error = null;
                return;
            }
            if (Enabled) return;
            // Policy is checked before the engine's assembly loads; the saved preference stays as it is.
            if (PackageRefusal?.Invoke() is { } refused) { _policyRefused = true; Error = refused; return; }
            _policyRefused = false;
            Error = null; Feedback = null;
            _lease = await LoadLeaseAsync();
            // Judged once more after activation: a policy that changed during the load releases the engine.
            if (PackageRefusal?.Invoke() is { } refusedAfterLoad) { await ReleaseAsync(); _policyRefused = true; Error = refusedAfterLoad; return; }
            Generation++;
            _lease.Engine.SetAccelerationPreference(Acceleration);
            try { _host.SetSetting("Enabled", true); }
            catch { await ReleaseAsync(); throw; }
            var policy = PolicyModels?.Invoke() ?? default;
            // Policy IDs compare case-insensitively; the engine compares exactly, so the catalog's own spelling is used.
            policy = (Canonical(policy.Enforced), Canonical(policy.Recommended));
            // Policy and the saved choice stay as they are; without them, the first downloaded fallback loads, so removing
            // the active model leaves another downloaded one in use on the next start.
            var downloaded = new[] { _lease.Engine.SelectedModelId, Models.FirstOrDefault(model => model.Model.IsRecommended)?.Model.Id }
                .Concat(Models.Select(model => model.Model.Id))
                .FirstOrDefault(id => id is not null && Models.Any(m => m.Model.Id == id && m.Downloaded));
            var selected = policy.Enforced ?? _host.GetSetting<string>("SelectedModelId") ?? policy.Recommended ?? downloaded
                ?? Models.FirstOrDefault(model => model.Model.IsRecommended)?.Model.Id
                ?? Models.FirstOrDefault()?.Model.Id;
            if (selected is null || !Models.Any(m => m.Model.Id == selected && m.Downloaded))
            {
                Feedback = Loc.T("Choose a downloaded model or download one below.");
                return;
            }
            // An enforced model is never saved as the user's choice.
            var load = LoadSelectedAsync(selected, persistSelection: policy.Enforced is null, loadCancellation);
            if (loadInBackground) StartLoad = load;
            else await load;
        }
        finally { Busy = false; _operations.Release(); Changed?.Invoke(); }
    }

    // An activation failure keeps the package available for download/retry; a policy refusal after the
    // load already released the engine and recorded its reason.
    private async Task LoadSelectedAsync(string modelId, bool persistSelection, CancellationToken ct)
    {
        try { await ActivateCoreAsync(modelId, ct, persistSelection); }
        catch (TypeWhisper.Core.Models.ManagedPolicyDeniedException ex) when (!IsDownloadRefusal(ex)) { }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Error = Loc.T("Could not load model: {0}", ex.Message); }
        Changed?.Invoke();
    }

    // A refused package was released and its reason recorded; a refused download fails like any other load and is reported there.
    private static bool IsDownloadRefusal(TypeWhisper.Core.Models.ManagedPolicyDeniedException ex) => ex.PolicyKey == "model-download";

    /// <summary>Why machine policy refuses this package as a whole, or null; the engine never loads while refused.</summary>
    internal static Func<string?>? PackageRefusal { get; set; }
    private bool _policyRefused;

    /// <summary>
    /// Re-applies the package policy after it changed: a loaded engine the policy now refuses is released without
    /// recording a preference, and one the policy no longer refuses loads again when its preference enables it.
    /// Returns whether the engine was released or loaded.
    /// </summary>
    private string? Canonical(string? modelId) => modelId is null ? null
        : Models.FirstOrDefault(model => string.Equals(model.Model.Id, modelId, StringComparison.OrdinalIgnoreCase))?.Model.Id ?? modelId;

    internal async Task<bool> ReapplyPolicyAsync()
    {
        var refused = PackageRefusal?.Invoke();
        if (refused is not null)
        {
            if (!Enabled)
            {
                if (Error == refused) return false;
                _policyRefused = true; Error = refused; Changed?.Invoke();
                return false;
            }
            CancelDownload();
            CancelStartLoad();
            await _operations.WaitAsync();
            Busy = true; Changed?.Invoke();
            try
            {
                await StartLoad;
                ObjectDisposedException.ThrowIf(_disposed, this);
                // Judged again under the gate: a policy that relaxed during the wait keeps the engine loaded.
                if (PackageRefusal?.Invoke() is not { } refusedNow) return false;
                await ReleaseAsync();
                _policyRefused = true; Error = refusedNow; Feedback = null;
            }
            finally { Busy = false; _operations.Release(); Changed?.Invoke(); }
            return true;
        }
        if (!_policyRefused) return false;
        _policyRefused = false; Error = null;
        if (Enabled || _host.GetSetting<bool?>("Enabled") == false) { Changed?.Invoke(); return false; }
        await SetEnabledAsync(true);
        return true;
    }

    internal async Task ActivateAsync(string modelId, CancellationToken ct = default, bool persistSelection = true, bool forRequest = false)
    {
        if (!await EnterAsync(ct)) throw new InvalidOperationException(Loc.T("A model operation is already in progress."));
        Busy = true; Error = null; Feedback = null; Changed?.Invoke();
        try { ObjectDisposedException.ThrowIf(_disposed, this); await ActivateCoreAsync(modelId, ct, persistSelection, forRequest); }
        catch (TypeWhisper.Core.Models.ManagedPolicyDeniedException ex) when (!IsDownloadRefusal(ex)) { throw; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Error = Loc.T("Could not load model: {0}", ex.Message); throw; }
        finally { Busy = false; _operations.Release(); Changed?.Invoke(); }
    }

    private CancellationTokenSource? _switching;
    // A loaded model is loaded again in a worker with the new device. The graphics card downloads its files on the
    // first load, while the previous worker goes on. If that load fails, the previous device and model are restored.
    internal async Task SetAccelerationAsync(TranscriptionAccelerationPreference preference, CancellationToken ct = default)
    {
        if (!AccelerationChoices.Contains(preference)) throw new ArgumentOutOfRangeException(nameof(preference));
        if (Acceleration == preference) return;
        if (!await EnterAsync(ct)) throw new InvalidOperationException(Loc.T("A model operation is already in progress."));
        Busy = true; Error = null;
        Feedback = preference switch
        {
            _ when ModelDownloadRefusal?.Invoke() is not null => Loc.T("Switching the processing device… Wait until the model is ready before dictating."),
            TranscriptionAccelerationPreference.AmdVulkan => Loc.T("Switching to the graphics card… The first switch downloads about 760 MB."),
            TranscriptionAccelerationPreference.NvidiaCuda => Loc.T("Switching to NVIDIA CUDA… The first switch downloads about 2 GB."),
            _ => null
        };
        Changed?.Invoke();
        string? model = null;
        using var switching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _switching = switching;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var engine = _lease?.Engine ?? throw new InvalidOperationException(Loc.T("Enable the local plugin in Plugins first."));
            var previous = Acceleration;
            model = ActiveModelId;
            _host.SetSetting(AccelerationSetting, preference.ToString());
            engine.SetAccelerationPreference(preference);
            if (model is null) { Feedback = null; return; }
            try
            {
                // Dictations go on with the previous device while the graphics card is set up in a worker of its own.
                await TellLoadAsync(model, true, async () =>
                {
                    if (engine is IsolatedTranscriptionEngine isolated) await isolated.SwitchDeviceAsync(model, switching.Token);
                    else
                    {
                        ActiveModelId = null;
                        await engine.LoadModelAsync(model, switching.Token);
                    }
                });
                ActiveModelId = model;
                Feedback = Loc.T("Model ready for dictation.");
            }
            catch
            {
                // TypeWhisper is closing: the choice stays, and the next start sets the graphics card up.
                if (_disposed) throw;
                // A package the policy refuses by now is released instead of rolled back: the rollback would run its code.
                if (PackageRefusal?.Invoke() is { } refusedDuringSwitch)
                {
                    // The host setting is not package code: the failed device is not kept for the next activation.
                    _host.SetSetting(AccelerationSetting, previous.ToString());
                    await ReleaseAsync();
                    _policyRefused = true; Error = refusedDuringSwitch; Feedback = null;
                    throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("plugin", refusedDuringSwitch);
                }
                ActiveModelId = null;
                _host.SetSetting(AccelerationSetting, previous.ToString());
                engine.SetAccelerationPreference(previous);
                try { await engine.LoadModelAsync(model, CancellationToken.None); ActiveModelId = model; }
                catch (Exception rollback) when (rollback is not OutOfMemoryException)
                { _host.Log(PluginLogLevel.Error, "Could not restore the previous processing device: " + rollback.Message); }
                throw;
            }
            // Judged once more after the load: a policy that changed during the switch releases the engine.
            if (PackageRefusal?.Invoke() is { } refusedAfterSwitch)
            {
                await ReleaseAsync();
                _policyRefused = true; Error = refusedAfterSwitch; Feedback = null;
                throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("plugin", refusedAfterSwitch);
            }
        }
        catch (TypeWhisper.Core.Models.ManagedPolicyDeniedException ex) when (!IsDownloadRefusal(ex)) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Feedback = null;
            // When the previous model could not be loaded again either, no model is ready for dictation.
            Error = model is not null && ActiveModelId is null
                ? Loc.T("Could not change the processing device: {0} The model is not loaded. Press Use to load it again.", ex.Message)
                : Loc.T("Could not change the processing device: {0}", ex.Message);
            throw;
        }
        finally { _switching = null; Busy = false; _operations.Release(); Changed?.Invoke(); }
    }

    /// <summary>
    /// Told on any thread when a model begins to load, with its ID and whether that is for another processing device.
    /// What it returns is told how the load ended.
    /// </summary>
    internal Func<string, bool, Action<Exception?>>? LoadStarting { get; set; }

    private async Task TellLoadAsync(string modelId, bool device, Func<Task> load)
    {
        var ended = LoadStarting?.Invoke(modelId, device);
        try { await load(); }
        catch (Exception ex) { ended?.Invoke(ex); throw; }
        ended?.Invoke(null);
    }

    /// <summary>What the engine itself threw when a model did not load. Its words are not TypeWhisper's own.</summary>
    internal Exception? LoadFailure { get; private set; }

    private async Task ActivateCoreAsync(string modelId, CancellationToken ct, bool persistSelection = true, bool forRequest = false)
    {
        var engine = _lease?.Engine ?? throw new InvalidOperationException(Loc.T("Enable the local plugin in Plugins first."));
        if (!Models.Any(m => m.Model.Id == modelId && m.Downloaded)) throw new InvalidOperationException(Loc.T("Download this model before selecting it."));
        if (ActiveModelId == modelId) return;
        // What another app asks for is not the user's to follow.
        if (forRequest) await LoadAndPublishAsync(engine, modelId, ct, persistSelection, forRequest);
        else await TellLoadAsync(modelId, false, () => LoadAndPublishAsync(engine, modelId, ct, persistSelection, forRequest));
    }

    private async Task LoadAndPublishAsync(IPcmTranscriptionEnginePlugin engine, string modelId, CancellationToken ct, bool persistSelection, bool forRequest)
    {
        // A model one request asks for sets up no graphics card, and neither does the request itself.
        Task Load(string id, CancellationToken token) => forRequest && engine is IsolatedTranscriptionEngine isolated
            ? isolated.LoadModelForRequestAsync(id, token) : engine.LoadModelAsync(id, token);
        var previous = ActiveModelId;
        ActiveModelId = null; LoadFailure = null;
        try
        {
            await Load(modelId, ct);
            ct.ThrowIfCancellationRequested();
            if (persistSelection) _host.SetSetting("SelectedModelId", modelId);
            ActiveModelId = modelId;
            Feedback = Loc.T("Model ready for dictation.");
        }
        catch (Exception error)
        {
            LoadFailure = error;
            // A package the policy refuses by now is released instead of rolled back: the rollback would run its code.
            if (PackageRefusal?.Invoke() is { } refusedDuringLoad)
            {
                await ReleaseAsync();
                _policyRefused = true; Error = refusedDuringLoad; Feedback = null;
                throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("plugin", refusedDuringLoad);
            }
            try
            {
                if (previous is not null) { await Load(previous, CancellationToken.None); ActiveModelId = previous; }
                else await engine.UnloadModelAsync();
            }
            catch (Exception rollback) when (rollback is not OutOfMemoryException)
            { _host.Log(PluginLogLevel.Error, "Could not restore previous model: " + rollback.Message); }
            throw;
        }
        // Judged once more after the load, for every operation that loads a model: a policy that changed during the
        // await releases the engine instead of publishing the model.
        if (PackageRefusal?.Invoke() is { } refusedAfterLoad)
        {
            await ReleaseAsync();
            _policyRefused = true; Error = refusedAfterLoad; Feedback = null;
            throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("plugin", refusedAfterLoad);
        }
    }

    internal async Task<string?> UnloadAsync(CancellationToken ct)
    {
        if (!await EnterAsync(ct)) throw new InvalidOperationException(Loc.T("A model operation is already in progress."));
        Busy = true; Error = null; Changed?.Invoke();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var engine = _lease?.Engine ?? throw new InvalidOperationException(Loc.T("Enable the local plugin first."));
            ct.ThrowIfCancellationRequested();
            var previous = ActiveModelId;
            await engine.UnloadModelAsync();
            ActiveModelId = null;
            Feedback = Loc.T("Model unloaded. Select a downloaded model to use it again.");
            ct.ThrowIfCancellationRequested();
            return previous;
        }
        finally { Busy = false; _operations.Release(); Changed?.Invoke(); }
    }

    internal async Task RestoreRequestModelAsync(string? activeModel, string? selectedModel)
    {
        await _operations.WaitAsync();
        Busy = true;
        try
        {
            await StartLoad;
            if (activeModel is not null) await ActivateCoreAsync(activeModel, CancellationToken.None, persistSelection: false, forRequest: true);
            else
            {
                // A package the policy refuses by now restores nothing: the engine is released and the reason recorded.
                if (PackageRefusal?.Invoke() is { } refusedBeforeRestore)
                {
                    await ReleaseAsync();
                    _policyRefused = true; Error = refusedBeforeRestore; Feedback = null;
                    throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("plugin", refusedBeforeRestore);
                }
                await _lease!.Engine.UnloadModelAsync();
                ActiveModelId = null;
                if (selectedModel is not null) await _lease.Engine.SelectModelAsync(selectedModel, CancellationToken.None);
                else if (_lease.Engine.SelectedModelId is not null)
                {
                    // SDK SelectModel cannot clear selection; a fresh package
                    // restores the original unselected state without host writes.
                    await ReleaseAsync();
                    _lease = await LoadLeaseAsync();
                    Generation++;
                    // Judged once more after the reload: a policy that changed meanwhile releases the fresh package.
                    if (PackageRefusal?.Invoke() is { } refusedAfterReload)
                    {
                        await ReleaseAsync();
                        _policyRefused = true; Error = refusedAfterReload; Feedback = null;
                        throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("plugin", refusedAfterReload);
                    }
                    _lease.Engine.SetAccelerationPreference(Acceleration);
                    if (_lease.Engine.SelectedModelId is not null)
                        throw new InvalidOperationException("The local plugin did not restore its unselected state.");
                }
            }
        }
        finally { Busy = false; _operations.Release(); Changed?.Invoke(); }
    }

    /// <summary>Set by the host: why machine policy refuses model downloads, or null. Absent in tests.</summary>
    internal static Func<string?>? ModelDownloadRefusal { get; set; }

    /// <summary>Set by the host: the model policy enforces or recommends for this engine, or nulls. Absent in tests.</summary>
    internal static Func<(string? Enforced, string? Recommended)>? PolicyModels { get; set; }

    /// <summary>The model the user saved as their selection, independent of what policy loaded.</summary>
    internal string? SavedModelId => _host.GetSetting<string>("SelectedModelId");

    /// <summary>Saves the user's model choice after a load that did not persist it.</summary>
    internal void SaveSelectedModel(string modelId) => _host.SetSetting("SelectedModelId", modelId);

    internal async Task DownloadAsync(string modelId, CancellationToken ct = default, bool propagateErrors = false)
    {
        if (!await EnterAsync(ct)) throw new InvalidOperationException(Loc.T("A model operation is already in progress."));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _download = cancellation;
        Busy = true; Progress = 0; Error = null; Feedback = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var engine = _lease?.Engine ?? throw new InvalidOperationException(Loc.T("Enable the local plugin in Plugins first."));
            if (!engine.TranscriptionModels.Any(m => m.Id == modelId)) throw new ArgumentException(Loc.T("Unknown model."));
            if (!engine.SupportsModelDownload) throw new NotSupportedException(Loc.T("This plugin does not support downloads."));
            // A refused package downloads nothing, whatever the download rule says.
            if ((PackageRefusal?.Invoke() ?? ModelDownloadRefusal?.Invoke()) is { } refused) throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("model-download", refused);
            DownloadingModelId = modelId; Changed?.Invoke();
            await engine.DownloadModelAsync(modelId, new InlineProgress(value =>
            {
                if (!ReferenceEquals(_download, cancellation) || !double.IsFinite(value)) return;
                Progress = Math.Max(Progress, Math.Clamp(value, 0, 1)); Changed?.Invoke();
            }), cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (!engine.IsModelDownloaded(modelId)) throw new IOException(Loc.T("The download did not produce a complete model."));
            Feedback = Loc.T("Download complete. Press Use to dictate with it.");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { Feedback = Loc.T("Download canceled. Your active model is unchanged."); if (propagateErrors) throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Error = ModelDownloadFailure.Describe(ex) ?? Loc.T("Download failed: {0}", TypeWhisper.Presentation.DownloadFailure.Text(ex)); if (propagateErrors) throw; }
        finally { _download = null; DownloadingModelId = null; Busy = false; _operations.Release(); Changed?.Invoke(); }
    }
    internal void CancelDownload() => _download?.Cancel();

    private readonly Lock _updateSync = new();
    private CancellationTokenSource? _updateCancellation;
    private Task _update = Task.CompletedTask;
    /// <summary>The model whose newer version is being downloaded.</summary>
    internal string? UpdatingModelId { get; private set; }

    /// <summary>
    /// Downloads the newer version of a model without taking the slot for a model operation: dictations, the choice of
    /// another model and the end of the app do not wait for it. Releasing the engine cancels it and waits until the
    /// plugin returned. <see cref="FinishUpdateAsync"/> takes the new version into use.
    /// </summary>
    internal async Task DownloadUpdateAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IPcmTranscriptionEnginePlugin engine;
        lock (_updateSync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (UpdatingModelId is not null || RemovingModelId == modelId) throw new InvalidOperationException(Loc.T("A model operation is already in progress."));
            // ReleaseAsync takes the engine away before it asks for this download, so one of the two sees the other.
            engine = _lease?.Engine ?? throw new InvalidOperationException(Loc.T("Enable the local plugin in Plugins first."));
            (UpdatingModelId, _updateCancellation, _update) = (modelId, cancellation, ended.Task);
        }
        try
        {
            if ((PackageRefusal?.Invoke() ?? ModelDownloadRefusal?.Invoke()) is { } refused) throw new ManagedPolicyDeniedException("model-download", refused);
            try { await Task.Run(() => engine.DownloadModelUpdateAsync(modelId, progress, cancellation.Token), cancellation.Token); }
            // HttpClient reports a timeout as a cancellation nobody asked for.
            catch (OperationCanceledException ex) when (!cancellation.IsCancellationRequested) { throw new TimeoutException(ex.Message, ex); }
            cancellation.Token.ThrowIfCancellationRequested();
            if (engine.ModelUpdateBytes(modelId) is not null) throw new IOException(Loc.T("The download did not produce a complete model."));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && ModelDownloadRefusal?.Invoke() is { } refused)
        { throw new ManagedPolicyDeniedException("model-download", refused); }
        finally
        {
            lock (_updateSync) (UpdatingModelId, _updateCancellation) = (null, null);
            ended.SetResult();
            Changed?.Invoke();
        }
    }

    /// <summary>Loads the newer version if the model is loaded, and deletes the files it replaces.</summary>
    internal async Task FinishUpdateAsync(string modelId, CancellationToken ct = default)
    {
        if (!await EnterAsync(ct)) throw new InvalidOperationException(Loc.T("A model operation is already in progress."));
        Busy = true; Error = null; Changed?.Invoke();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_lease?.Engine is { } engine) await engine.FinishModelUpdateAsync(modelId, ct);
        }
        finally { Busy = false; _operations.Release(); Changed?.Invoke(); }
    }

    // Cancellation callbacks are plugin code and may throw.
    private void CancelUpdate()
    {
        lock (_updateSync)
            try { _updateCancellation?.Cancel(); }
            catch (AggregateException ex) { _host.Log(PluginLogLevel.Warning, "Could not cancel the download of a newer model cleanly: " + ex.Message); }
    }
    /// <summary>
    /// Ends what the organization refuses to download now: a model download, and files a running load fetches for its
    /// device. Once downloads are allowed again, a graphics card that had to wait is set up.
    /// </summary>
    internal void ApplyDownloadRule()
    {
        if (ModelDownloadRefusal?.Invoke() is not null) { CancelDownload(); CancelUpdate(); }
        if (_lease?.Engine is IsolatedTranscriptionEngine isolated) isolated.ApplyDownloadRule(PackageRefusal?.Invoke() is not null);
    }
    private void OnDeviceChanged() => Changed?.Invoke();

    internal async Task RemoveAsync(string modelId, long expectedGeneration, CancellationToken ct)
    {
        if (!await EnterAsync(ct)) throw new InvalidOperationException(Loc.T("A model operation is already in progress."));
        Busy = true; Error = null; Feedback = null;
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Generation != expectedGeneration) throw new InvalidOperationException(Loc.T("The plugin changed. Reopen its settings before removing a model."));
            var engine = _lease?.Engine ?? throw new InvalidOperationException(Loc.T("Enable the plugin before managing its models."));
            if (!engine.TranscriptionModels.Any(m => m.Id == modelId)) throw new ArgumentException(Loc.T("Unknown model."), nameof(modelId));
            if (!engine.SupportsModelRemoval) throw new NotSupportedException(Loc.T("This plugin does not support model removal."));
            ct.ThrowIfCancellationRequested();
            lock (_updateSync)
            {
                if (UpdatingModelId == modelId) throw new InvalidOperationException(Loc.T("Finish or cancel the current model operation first."));
                RemovingModelId = modelId;
            }
            Changed?.Invoke();
            // The engine holds the active model's files open; with nothing active, its selected model would load
            // again on the next dictation.
            if (ActiveModelId == modelId || ActiveModelId is null && engine.SelectedModelId == modelId)
            {
                await engine.UnloadModelAsync();
                ActiveModelId = null;
            }
            try
            {
                if (engine.IsModelDownloaded(modelId))
                    await engine.RemoveModelAsync(modelId, ct);
            }
            finally
            {
                // Also after a cancellation or failure that already deleted the files: the next start then loads
                // another downloaded model instead of looking for this one.
                if (SavedModelId == modelId && !engine.IsModelDownloaded(modelId)) _host.SetSetting<string?>("SelectedModelId", null);
            }
            ct.ThrowIfCancellationRequested();
            if (engine.IsModelDownloaded(modelId)) throw new IOException(Loc.T("The plugin still reports this model as downloaded."));
            Feedback = Loc.T("Model removed. Download it again to use it.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { Feedback = Loc.T("Removal canceled. Refresh model status; some files may already have been removed."); throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { Error = Loc.T("Could not remove model: {0}", ex.Message); throw; }
        finally { RemovingModelId = null; Busy = false; _operations.Release(); Changed?.Invoke(); }
    }
    // Starts a worker that was released after inactivity, so the model loads while the user speaks.
    internal void PrepareForDictation()
    {
        if (Ready && _lease?.Engine is IsolatedTranscriptionEngine isolated) _ = PrepareAsync(isolated);
    }

    // Failures surface on the transcription itself.
    private async Task PrepareAsync(IsolatedTranscriptionEngine engine)
    {
        try { await engine.PrepareAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _host.Log(PluginLogLevel.Warning, "Could not prepare the model: " + ex.Message); }
    }
    private sealed class InlineProgress(Action<double> report) : IProgress<double> { public void Report(double value) => report(value); }

    // Ends the worker before the in-process plugin instance is deactivated.
    private sealed class IsolatedLifetime(IsolatedTranscriptionEngine engine, IAsyncDisposable package) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try { await engine.DisposeAsync(); }
            finally { await package.DisposeAsync(); }
        }
    }

    internal async Task<(string Text, VocabularyTokenTiming[] Timings, string? DetectedLanguage, float? NoSpeechProbability)> DecodeAsync(float[] samples, bool includeTimings, bool translate = false, CancellationToken ct = default, SpokenLanguageRequest? language = null)
    {
        language ??= LanguageRequest;
        var result = await DecodeResultAsync(samples, language.Language, translate, ct, language.Hints);
        return (result.Text, includeTimings ? result.TokenTimings.ToArray() : [], result.DetectedLanguage, result.NoSpeechProbability);
    }

    internal async Task<TypeWhisper.PluginSDK.Models.PluginTranscriptionResult> DecodeResultAsync(float[] samples,
        string? language, bool translate, CancellationToken ct, IReadOnlyList<string>? languageHints = null)
    {
        if (!Ready) throw new InvalidOperationException(Loc.T("Choose and load a model before dictating."));
        if (translate && !SupportsTranslation)
            throw new NotSupportedException(Loc.T("The selected local model cannot translate audio to English. Choose a translation-capable model or switch to Transcribe."));
        ct.ThrowIfCancellationRequested();
        var engine = _lease!.Engine;
        var result = await LanguageHintTranscription.DecodeAsync(engine, samples, () => PcmWaveEncoder.Encode(samples, engine.MaximumAudioUploadBytes),
            EngineLanguage(language), languageHints ?? [], translate, ct);
        ct.ThrowIfCancellationRequested();
        return result;
    }

    // A model without a language list gets the language only if it accepts hints; otherwise the choice is for text processing.
    private string? EngineLanguage(string? language) => SupportedLanguages.Count == 0 && AcceptsLanguageHints
        ? language == "auto" ? null : language : SpokenLanguageChoices.ForEngine(SupportedLanguages, language);

    private async Task<LocalTranscriptionLease> LoadLeaseAsync()
    {
        var lease = await _load();
        if (lease.Engine is IsolatedTranscriptionEngine isolated) isolated.DeviceChanged += OnDeviceChanged;
        return lease;
    }
    private async Task ReleaseAsync()
    {
        Generation++;
        ActiveModelId = null;
        var lease = _lease; _lease = null;
        CancelUpdate();
        await _update;
        if (lease is not null) await lease.Lifetime.DisposeAsync();
    }
    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        CancelDownload();
        CancelUpdate();
        try { _switching?.Cancel(); } catch (ObjectDisposedException) { }
        CancelStartLoad();
        await _operations.WaitAsync();
        try { await StartLoad; await ReleaseAsync(); }
        finally { _operations.Release(); }
    }
}
