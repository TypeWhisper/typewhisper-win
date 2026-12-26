using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.WinUI;

internal sealed class LocalCtcVocabulary : IAsyncDisposable
{
    internal const string PluginId = "com.typewhisper.parakeet-ctc";
    // The plugin API this host offers. 1.1.7: dictation target plugins and the default LLM status.
    // 1.1.8: request models that the plugin does not save (ITranscriptionModelOverride).
    // 1.3.0: the host runs on .NET 11. Plugins built for net11.0 declare this minimum so older hosts,
    // which run on .NET 10 and cannot load them, refuse to install them.
    // 1.3.1: the purpose of a transcription (TranscriptionRequestContext), former model IDs (PluginModelInfo.FormerIds)
    // and settings hidden with the setting their condition reads.
    // 1.3.2: masked secret text settings (PluginTextSettingKind.Secret), such as a backup endpoint's API key.
    // 1.4.0: Premium access (IPluginHostServices.HasPremiumAccess and the members beside it) and catalog entries that
    // only Premium can download.
    // 1.4.1: several spoken languages for local engines (IPcmTranscriptionEnginePlugin.SupportsPcmLanguageHints).
    // 1.4.2: a connection opened before the transcription (ITranscriptionEnginePlugin.PrepareConnectionAsync).
    internal static readonly Version HostVersion = new(1, 4, 2);
    internal event Action? Changed;
    internal bool Busy { get; private set; }
    internal string? Status { get; private set; }
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly object _activationLock = new();
    private CancellationTokenSource? _pendingActivation;
    private Task _activationCallbacks = Task.CompletedTask;
    private static readonly string DataDirectory = WinUIProfile.DataPath("PluginData", "com.typewhisper.parakeet-ctc");
    private readonly VocabularyDiagnosticLog _diagnostics;
    private readonly VocabularyHostServices _host;
    private readonly VocabularyPluginSession _session;
    internal bool Enabled => _session.Enabled;
    // False after an idle release; the session stays enabled and loads the model again when it is needed.
    internal bool Loaded => _session.Loaded;
    internal string? Error { get; private set; }
    /// <summary>Set by the host: why the organization refuses the boosting files, or null. Absent in tests.</summary>
    internal static Func<string?>? ModelDownloadRefusal { get; set; }
    // Whether the load that runs now may fetch the files; the plugin does that inside its activation.
    private volatile bool _loadMayDownload;
    // Completes once the load that runs now downloads files. The plugin alone knows that its files are missing or
    // damaged, and says so with this message before it asks for the first one.
    private const string DownloadMessage = "Downloading ";
    private readonly object _downloadLock = new();
    private TaskCompletionSource _download = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _loading;
    private readonly InstalledBoostingFiles _installedFiles = new();
    // Raised off the UI thread when a released model could not load again for a rescoring.
    internal event Action<Exception>? LoadFailed;

    internal LocalCtcVocabulary(string? dataDirectory = null, Func<IPluginHostServices, Task<IVocabularyPluginLease>>? load = null, Func<string>? packageDirectory = null,
        ModelIdleUnloadPolicy? idlePolicy = null)
    {
        dataDirectory ??= DataDirectory;
        _diagnostics = new(Path.Combine(dataDirectory, "ctc-diagnostics.jsonl"));
        _host = new(dataDirectory, message =>
        {
            _diagnostics.Write(message);
            lock (_downloadLock) if (_loading && message.StartsWith(DownloadMessage, StringComparison.Ordinal)) _download.TrySetResult();
            if (!Busy) return;
            void Publish() { if (!Busy) return; Status = message; Changed?.Invoke(); }
            if (_uiContext is not null) _uiContext.Post(_ => Publish(), null);
            else Publish();
        });
        _session = new(ct => LoadAsync(services => load is not null ? load(services) : VocabularyPluginLease.LoadAsync(
            packageDirectory?.Invoke() ?? Path.Combine(AppContext.BaseDirectory, "Plugins", PluginId), services, HostVersion, ct), ct), idlePolicy);
        // The journal shows whether the model was in memory when a dictation was rescored.
        _session.Changed += () =>
        {
            Trace("model " + (_session.Loaded ? "loaded" : "released"));
            if (_session.Loaded && !Busy && Error is not null) Publish(null);
        };
        _session.LoadFailed += ex =>
        {
            Trace("model load-failed error=" + ex.GetType().Name);
            LoadFailed?.Invoke(ex);
            if (ex is ManagedPolicyDeniedException && !Busy) Publish(Unavailable(ex.Message));
        };
        void Publish(string? error)
        {
            Error = error;
            if (_uiContext is not null) _uiContext.Post(_ => Changed?.Invoke(), null);
            else Changed?.Invoke();
        }
    }

    // The plugin downloads missing or damaged files while it activates, unless it is told which folder to use. While the
    // organization refuses downloads it is told to use the installed files, or it does not load at all. It does not check
    // a folder it was told, so the host does.
    private async Task<IVocabularyPluginLease> LoadAsync(Func<IPluginHostServices, Task<IVocabularyPluginLease>> load, CancellationToken ct)
    {
        // Set before the rule is read, so a refusal that arrives in between still stops this load.
        _loadMayDownload = true;
        lock (_downloadLock) _loading = true;
        try
        {
            if (ModelDownloadRefusal?.Invoke() is not { } refused || _host.GetSetting<string>(ModelDirectorySetting) is not null) return await load(_host);
            _loadMayDownload = false;
            var installed = Path.Combine(_host.PluginAssetDirectory, "model");
            if (!await _installedFiles.AreIntactAsync(installed, ct).ConfigureAwait(false))
                throw new ManagedPolicyDeniedException("model-download", refused);
            return await load(new InstalledFilesHost(_host, installed));
        }
        finally
        {
            _loadMayDownload = false;
            lock (_downloadLock)
            {
                _loading = false;
                if (_download.Task.IsCompleted) _download = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    // Waits for the released model, but not for a download. The load runs on its own, so a dictation that goes on
    // without boosting leaves it running for the next one.
    private async Task<VocabularyOutcome?> SkipWhileDownloadingAsync(Guid recording, string text, CancellationToken ct)
    {
        Task download;
        lock (_downloadLock) download = _download.Task;
        Exception? failure = null;
        void Failed(Exception ex) => failure = ex;
        _session.LoadFailed += Failed;
        try
        {
            var load = Task.Run(() => _session.PrepareAsync(), CancellationToken.None);
            await Task.WhenAny(load, download).WaitAsync(ct);
            if (!load.IsCompleted)
            {
                Trace($"{recording} host-skipped reason=downloading");
                return new(text, false);
            }
            await load;
            // This load was the second try, as before.
            return !Loaded && failure is not null ? new(text, false, "Vocabulary model load failed: " + failure.GetType().Name) : null;
        }
        finally { _session.LoadFailed -= Failed; }
    }

    /// <summary>
    /// Ends a load that may be downloading files once the organization refuses them, and waits until it ended. The
    /// add-on is off then; the policy pass enables it again, now without a download.
    /// </summary>
    internal async Task StopRefusedDownloadAsync()
    {
        if (!_loadMayDownload || ModelDownloadRefusal?.Invoke() is null) return;
        RequestCancelActivation();
        await _settingsGate.WaitAsync();
        _settingsGate.Release();
    }

    // Where downloads are refused, trying again meets the same refusal, so no text offers it.
    private static string Unavailable(string reason) => ModelDownloadRefusal?.Invoke() is { } refused
        ? Loc.T("Dictionary boosting unavailable: {0}", reason.Contains(refused, StringComparison.Ordinal) ? reason : reason + " " + refused)
        : Loc.T("Dictionary boosting unavailable: {0} Choose Retry setup to try again.", reason);
    private static string Canceled() => ModelDownloadRefusal?.Invoke() is { } refused
        ? Loc.T("Dictionary boosting unavailable: {0}", refused)
        : Loc.T("Dictionary boosting setup was canceled. Choose Retry setup in plugin settings.");
    internal void Trace(string message) => _diagnostics.Write(message);

    // A model released after inactivity loads while the user speaks instead of at the final rescoring.
    internal void PrepareForDictation()
    {
        if (Enabled && !Loaded) _ = PrepareAsync();
    }

    // Load failures are reported through LoadFailed; the rescoring tries once more and keeps its text otherwise.
    private async Task PrepareAsync()
    {
        try { await _session.PrepareAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Trace("model prepare-failed error=" + ex.GetType().Name); }
    }

    internal void RequestCancelActivation()
    {
        lock (_activationLock)
            if (_pendingActivation is { IsCancellationRequested: false } activation)
                _activationCallbacks = ObserveCancellationAsync(activation.CancelAsync());
        _session.RequestCancelActivation();
    }

    internal Task<string?> SetEnabledAsync(bool enabled) => SetEnabledAsync(enabled, CancellationToken.None);

    // load: false enables the add-on with its model released, as after an idle release; it loads when terms need it.
    internal async Task<string?> SetEnabledAsync(bool enabled, CancellationToken ct, bool load = true)
    {
        if (!enabled) RequestCancelActivation();
        if (enabled && !await _settingsGate.WaitAsync(0, ct)) return Loc.T("A plugin operation is already in progress.");
        if (!enabled) await _settingsGate.WaitAsync(ct);
        using var activation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lock (_activationLock) _pendingActivation = activation;
        Busy = true; Error = null; Status = enabled ? Loc.T("Preparing NVIDIA dictionary boosting…") : Loc.T("Stopping dictionary boosting…"); Changed?.Invoke();
        try
        {
            // Enablement is owned by the parent transcription plugin, never a separate preference.
            await Task.Run(() => _session.SetEnabledAsync(enabled, load, activation.Token));
            activation.Token.ThrowIfCancellationRequested();
            return Error = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) when (activation.IsCancellationRequested) { return Error = Canceled(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await _session.SetEnabledAsync(false);
            return Error = Unavailable(ex.Message);
        }
        finally
        {
            Task callbacks;
            lock (_activationLock) { _pendingActivation = null; callbacks = _activationCallbacks; _activationCallbacks = Task.CompletedTask; }
            await callbacks;
            _settingsGate.Release(); Busy = false; Status = null; Changed?.Invoke();
        }
    }

    // Loads the model of an add-on enabled with load: false. A rescoring that comes first waits for this load. As with
    // SetEnabledAsync, a failure turns the add-on off and keeps the reason, so the settings offer Retry setup.
    internal async Task LoadReleasedAsync()
    {
        if (!Enabled || Loaded || !await _settingsGate.WaitAsync(0)) return;
        Exception? failure = null;
        void Failed(Exception ex) => failure = ex;
        _session.LoadFailed += Failed;
        Busy = true; Error = null; Status = Loc.T("Preparing NVIDIA dictionary boosting…"); Changed?.Invoke();
        try
        {
            await Task.Run(() => _session.PrepareAsync());
            if (failure is not null)
            {
                await _session.SetEnabledAsync(false);
                Error = Unavailable(failure.Message);
            }
            else if (!Enabled) Error = Canceled();
        }
        finally { _session.LoadFailed -= Failed; _settingsGate.Release(); Busy = false; Status = null; Changed?.Invoke(); }
    }

    /// <summary>
    /// Rescores a transcript against the dictionary. While missing or damaged files are being downloaded, the transcript
    /// comes back unchanged at once, unless <paramref name="waitForDownload"/> is set.
    /// </summary>
    internal async Task<VocabularyOutcome> RefineAsync(Guid recording, string text, float[] audio,
        IReadOnlyList<VocabularyTokenTiming> timings, IReadOnlyList<TypeWhisper.Core.Models.DictionaryEntry> terms, CancellationToken ct = default,
        bool waitForDownload = false)
    {
        timings = FitTimingsToAudio(timings, audio.Length / 16000d);
        Trace($"{recording} host-start enabled={Enabled} samples={audio.Length} timings={timings.Count} terms={terms.Count}");
        if (timings.Count == 0 || terms.Count == 0 || audio.Length == 0)
            Trace($"{recording} pipeline-skipped reason={(timings.Count == 0 ? "no-token-timings" : terms.Count == 0 ? "no-terms" : "no-audio")}");
        try
        {
            if (!waitForDownload && Enabled && !Loaded && timings.Count > 0 && terms.Count > 0 && audio.Length > 0
                && await SkipWhileDownloadingAsync(recording, text, ct) is { } skipped) return skipped;
            var result = await _session.RefineAsync(recording, text, audio, 16000, timings, terms.Select(t => new VocabularyTermHint(t.Original, t.CtcMinSimilarity)).ToArray(), ct);
            Trace($"{recording} host-finish modified={result.Modified} error={result.Error ?? "none"}");
            return result;
        }
        // Disabling the optional add-on must not discard an already decoded dictation.
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { Trace($"{recording} cancelled"); return new(text, false); }
        catch (ObjectDisposedException) { Trace($"{recording} disposed"); return new(text, false); }
    }
    /// <summary>
    /// The final decode appends silence (ShortClipCapturePolicy.PadForFinalDecode), so the last tokens can end
    /// after the captured audio, which the rescorer rejects. Pulls them back inside it.
    /// </summary>
    internal static IReadOnlyList<VocabularyTokenTiming> FitTimingsToAudio(IReadOnlyList<VocabularyTokenTiming> timings, double audioSeconds)
    {
        const double minimumTokenSeconds = 0.01;
        if (timings.Count == 0 || timings[^1].EndSeconds <= audioSeconds || audioSeconds <= minimumTokenSeconds) return timings;
        return timings.Select(timing =>
        {
            if (timing.EndSeconds <= audioSeconds) return timing;
            return timing with { StartSeconds = Math.Min(timing.StartSeconds, audioSeconds - minimumTokenSeconds), EndSeconds = audioSeconds };
        }).ToArray();
    }
    private const string ModelDirectorySetting = "ModelDirectory";

    // Answers the folder for this load only; the setting itself stays the user's.
    private sealed class InstalledFilesHost(IPluginHostServices inner, string directory) : IPluginHostServices
    {
        public T? GetSetting<T>(string key) => key == ModelDirectorySetting ? directory is T value ? value : default : inner.GetSetting<T>(key);
        public void SetSetting<T>(string key, T value) => inner.SetSetting(key, value);
        public Task StoreSecretAsync(string key, string value) => inner.StoreSecretAsync(key, value);
        public Task<string?> LoadSecretAsync(string key) => inner.LoadSecretAsync(key);
        public Task DeleteSecretAsync(string key) => inner.DeleteSecretAsync(key);
        public string PluginDataDirectory => inner.PluginDataDirectory;
        public string PluginAssetDirectory => inner.PluginAssetDirectory;
        public bool AllowLegacyDataMigration => inner.AllowLegacyDataMigration;
        public string? ActiveAppProcessName => inner.ActiveAppProcessName;
        public string? ActiveAppName => inner.ActiveAppName;
        public IPluginEventBus EventBus => inner.EventBus;
        public IReadOnlyList<string> AvailableProfileNames => inner.AvailableProfileNames;
        public void Log(TypeWhisper.PluginSDK.Models.PluginLogLevel level, string message) => inner.Log(level, message);
        public void NotifyCapabilitiesChanged() => inner.NotifyCapabilitiesChanged();
        public IPluginLocalization Localization => inner.Localization;
    }

    private static async Task ObserveCancellationAsync(Task callbacks)
    {
        try { await callbacks.ConfigureAwait(false); }
        catch (AggregateException) { }
    }
    public async ValueTask DisposeAsync()
    {
        RequestCancelActivation();
        await _settingsGate.WaitAsync().ConfigureAwait(false);
        try { await _session.DisposeAsync().ConfigureAwait(false); }
        finally { _settingsGate.Release(); }
    }
}
