using System.Runtime.InteropServices;
using TypeWhisper.Core;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

/// <summary>Recognition is paused after repeated worker crashes; an explicit model load retries at once.</summary>
public sealed class TranscriptionWorkerFaultedException(string message, Exception? inner = null) : InvalidOperationException(message, inner);

/// <summary>
/// Presents a local engine to the host while its model loading and inference run in a worker process.
/// Metadata, downloads, removal and settings stay with the in-process plugin instance, which never loads
/// a model. A crashed worker is restarted and the request retried; repeated crashes on an accelerated
/// backend switch the engine to its CPU variant, and further crashes pause it instead of looping.
/// With an idle policy, an unused worker ends after the idle delay; the next request starts a new one,
/// which loads the selected model again.
/// Engines download files a device misses while they load. While the organization refuses downloads, a device that
/// would need them runs as Automatic, and a model without files for its device does not load; the saved choice stays.
/// </summary>
public sealed class IsolatedTranscriptionEngine : IPcmTranscriptionEnginePlugin, ITranscriptionEngineSelectionIdentity, ITranscriptionModelOverride, IAsyncDisposable
{
    internal const int CrashesBeforeCpuFallback = 2;
    internal const int CrashesBeforePause = 3;
    internal const int MaximumAttempts = 3;
    internal static readonly TimeSpan PauseAfterRepeatedCrashes = TimeSpan.FromSeconds(30);
    private readonly ITranscriptionEnginePlugin _inner;
    private readonly Func<TranscriptionAccelerationPreference, CancellationToken, Task<ITranscriptionWorkerConnection>> _start;
    private readonly Action<PluginLogLevel, string> _log;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ModelIdleTimer? _idle;
    private readonly Func<string?>? _modelDownloadRefusal;
    private ITranscriptionWorkerConnection? _worker;
    private TranscriptionWorkerState? _state;
    // Cancels the request that holds the gate, so a stop does not wait behind a hung worker.
    private CancellationTokenSource? _running;
    // Cancels only the load inside that request, which starts again under the current download rule.
    private CancellationTokenSource? _loading;
    // How the last worker failure is described to the user: the process ended, or the host ended it for silence.
    private string _failure = "stopped unexpectedly";
    private int _consecutiveCrashes;
    private bool _cpuFallback;
    private TranscriptionAccelerationPreference _fallbackFrom;
    private DateTimeOffset _pausedUntil;
    private bool _disposed;

    /// <summary>Raised when the engine changed how it runs in a way the user should know about.</summary>
    public event Action<string>? Notice;

    internal IsolatedTranscriptionEngine(ITranscriptionEnginePlugin inner,
        Func<TranscriptionAccelerationPreference, CancellationToken, Task<ITranscriptionWorkerConnection>> start,
        Action<PluginLogLevel, string> log, TimeProvider? time = null, ModelIdleUnloadPolicy? idlePolicy = null,
        Func<string?>? modelDownloadRefusal = null)
    {
        _inner = inner; _start = start; _log = log; _time = time ?? TimeProvider.System;
        _modelDownloadRefusal = modelDownloadRefusal;
        if (idlePolicy is not null) _idle = new(idlePolicy, ReleaseIdleWorkerAsync);
    }

    /// <summary>Whether crashes switched this engine to the CPU until its acceleration preference changes.</summary>
    public bool UsesCpuFallback => FallbackActive();
    /// <summary>How the worker actually runs the engine, or null before a worker has started.</summary>
    public TranscriptionAccelerationStatus? ReportedAccelerationStatus => FallbackActive() || _state is not null ? AccelerationStatus : null;
    /// <summary>The process id of the running worker, or null when none runs.</summary>
    public int? WorkerProcessId => _worker is { IsAlive: true } worker ? worker.ProcessId : null;

    public string PluginId => _inner.PluginId;
    public string PluginName => _inner.PluginName;
    public string PluginVersion => _inner.PluginVersion;
    public string TranscriptionSelectionId => _inner.GetTranscriptionSelectionId();
    public string ProviderId => _inner.ProviderId;
    public int MaximumAudioUploadBytes => _inner.MaximumAudioUploadBytes;
    public string ProviderDisplayName => _inner.ProviderDisplayName;
    public bool IsConfigured => _inner.IsConfigured;
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => _inner.TranscriptionModels;
    public string? SelectedModelId => _inner.SelectedModelId;
    public bool SupportsTranslation => _inner.SupportsTranslation;
    public bool SupportsLanguageHints => _inner.SupportsLanguageHints;
    public bool SupportsPcmLanguageHints => _inner is IPcmTranscriptionEnginePlugin { SupportsPcmLanguageHints: true };
    public bool SupportsModelDownload => _inner.SupportsModelDownload;
    public bool SupportsModelRemoval => _inner.SupportsModelRemoval;
    public bool SupportsLocalLivePreview => _inner.SupportsLocalLivePreview;
    public bool SupportsDictionaryTerms => _inner.SupportsDictionaryTerms;
    public DictionaryTermsBudget DictionaryTermsBudget => _inner.DictionaryTermsBudget;
    public bool SupportsStructuredDictionaryTerms => _inner.SupportsStructuredDictionaryTerms;
    public IReadOnlyList<string> SupportedLanguages => _inner.SupportedLanguages;
    public IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends => _inner.SupportedAccelerationBackends;
    public TranscriptionAccelerationPreference AccelerationPreference => _inner.AccelerationPreference;
    public TranscriptionAccelerationStatus AccelerationStatus => FallbackActive()
        ? new(TranscriptionAccelerationBackend.Cpu, "Using CPU",
            $"The graphics card engine {_failure}, so TypeWhisper switched to the CPU. Change the acceleration setting to try the graphics card again.")
        : _state?.Status is not { } status ? _inner.AccelerationStatus
        : DownloadRefusalNote is { } note ? status with { Detail = status.Detail is { } detail ? note + " " + detail : note } : status;

    /// <summary>
    /// Why the chosen graphics card is not in use: the engine runs on the CPU while the organization refuses the files
    /// that choice downloads. Null otherwise.
    /// </summary>
    public string? DownloadRefusalNote => !FallbackActive() && _state?.Status.ActiveBackend == TranscriptionAccelerationBackend.Cpu
        && _modelDownloadRefusal?.Invoke() is { } refusal && EffectivePreference(refusal) != _inner.AccelerationPreference
        ? Loc.T("TypeWhisper downloads no files for the graphics card. {0}", refusal) : null;

    // The wrapper is created for an already activated package; activation belongs to the package.
    public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
    public async Task DeactivateAsync() => await StopWorkerAsync().ConfigureAwait(false);
    public void SelectModel(string modelId) => _inner.SelectModel(modelId);
    public Task SelectModelAsync(string modelId, CancellationToken ct) => _inner.SelectModelAsync(modelId, ct);
    /// <summary>Whether the plugin's own engine can use a model for one request without saving it.</summary>
    public bool SupportsModelOverride => _inner is ITranscriptionModelOverride;
    // Each worker request names the in-process instance's model, so the override reaches the worker unchanged.
    public Task SetModelOverrideAsync(string? modelId, CancellationToken ct) => _inner is ITranscriptionModelOverride inner
        ? inner.SetModelOverrideAsync(modelId, ct)
        : throw new NotSupportedException("This transcription engine cannot use a model without saving it.");
    public void SetAccelerationPreference(TranscriptionAccelerationPreference preference) => _inner.SetAccelerationPreference(preference);
    public bool IsModelDownloaded(string modelId) => _inner.IsModelDownloaded(modelId);
    public Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct) => _inner.DownloadModelAsync(modelId, progress, ct);

    public async Task RemoveModelAsync(string modelId, CancellationToken ct)
    {
        // The worker may hold the model's files open.
        await StopWorkerAsync().ConfigureAwait(false);
        await _inner.RemoveModelAsync(modelId, ct).ConfigureAwait(false);
    }

    /// <summary>Loads the model in the worker. An explicit load also ends a crash pause.</summary>
    public async Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        var response = await RunAsync(new() { Command = TranscriptionWorkerCommands.Load, ModelId = modelId }, default, ct, explicitLoad: true).ConfigureAwait(false);
        // Some engines select the model they load. Mirror that on the in-process instance, whose
        // selection drives metadata such as translation support and the next request's model.
        if (response.State?.SelectedModelId == modelId && _inner.SelectedModelId != modelId)
            await _inner.SelectModelAsync(modelId, ct).ConfigureAwait(false);
    }

    /// <summary>Ends the worker, which releases the model and all native memory.</summary>
    public Task UnloadModelAsync() => StopWorkerAsync();

    /// <summary>
    /// Starts a stopped worker and loads the selected model before audio arrives, for example when a recording
    /// begins after an idle release. A running worker is left unchanged.
    /// </summary>
    public async Task PrepareAsync(CancellationToken ct = default)
    {
        if (_inner.SelectedModelId is not { } modelId) return;
        await RunAsync(new() { Command = TranscriptionWorkerCommands.Load, ModelId = modelId }, default, ct, onlyIfStopped: true).ConfigureAwait(false);
    }

    public Task<PluginTranscriptionResult> TranscribePcmAsync(ReadOnlyMemory<float> samples, string? language, bool translate, CancellationToken cancellationToken) =>
        TranscribePcmWithPromptAsync(samples, language, translate, null, cancellationToken);

    public Task<PluginTranscriptionResult> TranscribePcmWithPromptAsync(ReadOnlyMemory<float> samples, string? language, bool translate, string? prompt,
        CancellationToken cancellationToken) =>
        TranscribeCoreAsync(new() { AudioFormat = TranscriptionWorkerAudioFormats.Pcm, Language = language, Translate = translate, Prompt = prompt },
            MemoryMarshal.AsBytes(samples.Span).ToArray(), cancellationToken);

    public Task<PluginTranscriptionResult> TranscribePcmWithLanguageHintsAsync(ReadOnlyMemory<float> samples, IReadOnlyList<string> languageHints,
        bool translate, string? prompt, CancellationToken cancellationToken) =>
        TranscribeCoreAsync(new() { AudioFormat = TranscriptionWorkerAudioFormats.Pcm, LanguageHints = languageHints.ToArray(), Translate = translate, Prompt = prompt },
            MemoryMarshal.AsBytes(samples.Span).ToArray(), cancellationToken);

    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeCoreAsync(new() { AudioFormat = TranscriptionWorkerAudioFormats.Wav, Language = language, Translate = translate, Prompt = prompt }, wavAudio, ct);

    public Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeCoreAsync(new() { AudioFormat = TranscriptionWorkerAudioFormats.Wav, LanguageHints = languageHints.ToArray(), Translate = translate, Prompt = prompt }, wavAudio, ct);

    // Progress callbacks cannot cross the process boundary; the final result is unchanged.
    public Task<PluginTranscriptionResult> TranscribeStreamingAsync(byte[] wavAudio, string? language, bool translate, string? prompt,
        Func<string, bool> onProgress, CancellationToken ct) => TranscribeAsync(wavAudio, language, translate, prompt, ct);

    public Task<PluginTranscriptionResult> TranscribeStreamingWithLanguageHintsAsync(byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate,
        string? prompt, Func<string, bool> onProgress, CancellationToken ct) => TranscribeWithLanguageHintsAsync(wavAudio, languageHints, translate, prompt, ct);

    private async Task<PluginTranscriptionResult> TranscribeCoreAsync(TranscriptionWorkerMessage request, byte[] audio, CancellationToken ct)
    {
        // The worker sets the request's purpose again for the engine; Verbatim stays out of the message.
        var purpose = TranscriptionRequestContext.Purpose == TranscriptionPurpose.Dictation ? TranscriptionWorkerPurposes.Dictation : null;
        var response = await RunAsync(request with { Command = TranscriptionWorkerCommands.Transcribe, ModelId = _inner.SelectedModelId, Purpose = purpose },
            audio, ct).ConfigureAwait(false);
        return TranscriptionWorkerProtocol.FromResult(response.Result ?? throw new InvalidDataException("The transcription worker returned no result."));
    }

    private async Task<TranscriptionWorkerMessage> RunAsync(TranscriptionWorkerMessage request, ReadOnlyMemory<byte> payload, CancellationToken ct,
        bool explicitLoad = false, bool onlyIfStopped = false)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = running.Token;
        Volatile.Write(ref _running, running);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (onlyIfStopped && _worker is { IsAlive: true } alive && alive.Acceleration == EffectivePreference(_modelDownloadRefusal?.Invoke())) return new();
            if (explicitLoad) { _pausedUntil = default; _consecutiveCrashes = 0; }
            if (_time.GetUtcNow() < _pausedUntil)
                throw new TranscriptionWorkerFaultedException(PausedMessage());
            var runtimeRestarted = false;
            for (var attempt = 1; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                using var loading = CancellationTokenSource.CreateLinkedTokenSource(token);
                // Published before the rule is read, so a refusal that arrives in between still stops this load.
                Volatile.Write(ref _loading, loading);
                var downloadRefusal = _modelDownloadRefusal?.Invoke();
                var acceleration = EffectivePreference(downloadRefusal);
                TranscriptionWorkerMessage response;
                try
                {
                    var worker = await EnsureWorkerAsync(acceleration, token).ConfigureAwait(false);
                    // File/API/recovery requests may arrive without PrepareAsync; crash retries also
                    // start cold. Loading gets its own budget before the audio deadline starts.
                    TranscriptionWorkerMessage? load = null;
                    if (request.Command == TranscriptionWorkerCommands.Transcribe && request.ModelId is { } modelId
                        && worker.State?.LoadedModelId != modelId)
                        load = await worker.SendAsync(new() { Command = TranscriptionWorkerCommands.Load, ModelId = modelId, ModelDownloadRefusal = downloadRefusal },
                            default, loading.Token).ConfigureAwait(false);
                    var loads = request.Command == TranscriptionWorkerCommands.Load;
                    if (!loads) Volatile.Write(ref _loading, null);
                    response = load?.Error is not null ? load : await worker.SendAsync(request with { ModelDownloadRefusal = downloadRefusal }, payload,
                        loads ? loading.Token : token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (loading.IsCancellationRequested && !token.IsCancellationRequested)
                {
                    // Stopped by StopRefusedDownload, not by the caller or a crash.
                    await DiscardWorkerAsync().ConfigureAwait(false);
                    attempt--;
                    continue;
                }
                catch (TranscriptionWorkerRequestTimeoutException)
                {
                    // A deadline is not evidence of a bad GPU. Do not repeat an expensive request
                    // or change acceleration; the next explicit attempt gets a fresh worker.
                    await DiscardWorkerAsync().ConfigureAwait(false);
                    throw;
                }
                catch (TranscriptionWorkerCrashedException crash)
                {
                    await DiscardWorkerAsync().ConfigureAwait(false);
                    RecordCrash(crash, acceleration);
                    token.ThrowIfCancellationRequested();
                    if (_time.GetUtcNow() < _pausedUntil) throw new TranscriptionWorkerFaultedException(PausedMessage(), crash);
                    if (attempt >= MaximumAttempts)
                        throw new InvalidOperationException($"{ProviderDisplayName} {_failure} again. Your recording is kept; try again in a moment or choose another model.", crash);
                    continue;
                }
                finally { Volatile.Write(ref _loading, null); }
                if (response.State is { } state) _state = state;
                if (response.Error is { } error)
                {
                    // An engine that installed a native runtime may need a fresh process to load it. That used
                    // to mean restarting TypeWhisper; here a new worker is enough, once.
                    if (!runtimeRestarted && response.State?.Status.RequiresRestart == true && error.Kind != "canceled")
                    {
                        runtimeRestarted = true;
                        await DiscardWorkerAsync().ConfigureAwait(false);
                        attempt--;
                        continue;
                    }
                    // The CPU lacks its files too, so the next request tries the graphics card again.
                    if (error.Kind == TranscriptionWorkerProtocol.ModelDownloadRefused) _cpuFallback = false;
                    // The user sees why Windows did not load the plugin's file; the log keeps which file it was.
                    if (TranscriptionWorkerProtocol.LogText(error) is { } text) _log(PluginLogLevel.Warning, $"{ProviderDisplayName}: {text}");
                    throw TranscriptionWorkerProtocol.ToException(error);
                }
                _consecutiveCrashes = 0;
                return response;
            }
        }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Ended by a stop, not by the caller, who should not take this for its own cancellation.
            throw new InvalidOperationException(ProviderDisplayName + " was stopped before it finished. Your recording is kept; try again.", ex);
        }
        finally
        {
            Volatile.Write(ref _running, null);
            if (_worker is not null && !_disposed) _idle?.Touch();
            _gate.Release();
        }
    }

    // Ends an idle worker unless a request is running; the model stays selected for the next request.
    private async Task<bool> ReleaseIdleWorkerAsync()
    {
        if (!_gate.Wait(0)) return false;
        try
        {
            if (_disposed || _worker is null) return true;
            _log(PluginLogLevel.Info, ProviderDisplayName + " released its model after inactivity. The next transcription loads it again.");
            await DiscardWorkerAsync().ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    private void RecordCrash(TranscriptionWorkerCrashedException crash, TranscriptionAccelerationPreference acceleration)
    {
        var hung = crash is TranscriptionWorkerUnresponsiveException;
        _failure = hung ? "stopped answering" : "stopped unexpectedly";
        _consecutiveCrashes++;
        _log(PluginLogLevel.Error, $"{ProviderDisplayName} worker {(hung ? "stopped answering" : "crashed")} ({_consecutiveCrashes} in a row, acceleration {acceleration}): {crash.Message}"
            + (string.IsNullOrWhiteSpace(crash.Diagnostics) ? "" : Environment.NewLine + crash.Diagnostics));
        if (!FallbackActive() && CanFallBackToCpu(acceleration) && _consecutiveCrashes >= CrashesBeforeCpuFallback)
        {
            _cpuFallback = true;
            _fallbackFrom = _inner.AccelerationPreference;
            _consecutiveCrashes = 0;
            _log(PluginLogLevel.Warning, $"{ProviderDisplayName} switched to the CPU after repeated crashes with {_fallbackFrom} acceleration.");
            RaiseNotice($"{ProviderDisplayName} {_failure} on the graphics card, so TypeWhisper switched it to the CPU. Transcription may be slower.");
        }
        else if (_consecutiveCrashes >= CrashesBeforePause)
        {
            _pausedUntil = _time.GetUtcNow() + PauseAfterRepeatedCrashes;
            _consecutiveCrashes = 0;
            RaiseNotice(PausedMessage());
        }
    }

    private string PausedMessage() => $"{ProviderDisplayName} {_failure} several times, so TypeWhisper paused it briefly. " +
        $"Your recording is kept. Try again in {PauseAfterRepeatedCrashes.TotalSeconds:0} seconds, select the model again, or choose another model.";

    private void RaiseNotice(string message)
    {
        foreach (var subscriber in Notice?.GetInvocationList() ?? [])
            try { ((Action<string>)subscriber)(message); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    // With Auto on a machine without a supported graphics card the engine already runs on the CPU.
    private bool CanFallBackToCpu(TranscriptionAccelerationPreference acceleration) => acceleration != TranscriptionAccelerationPreference.Cpu
        && _state?.Status.ActiveBackend != TranscriptionAccelerationBackend.Cpu
        && _inner.SupportedAccelerationBackends.Contains(TranscriptionAccelerationBackend.Cpu)
        && _inner.SupportedAccelerationBackends.Any(backend => backend != TranscriptionAccelerationBackend.Cpu);

    // The fallback holds until the user changes the acceleration preference, which is a new explicit choice.
    private bool FallbackActive()
    {
        if (_cpuFallback && _inner.AccelerationPreference != _fallbackFrom) _cpuFallback = false;
        return _cpuFallback;
    }

    // Automatic uses a graphics card whose files are present and the CPU otherwise, and downloads neither.
    private TranscriptionAccelerationPreference EffectivePreference(string? downloadRefusal) =>
        FallbackActive() ? TranscriptionAccelerationPreference.Cpu
        : downloadRefusal is not null && DownloadsFilesFor(_inner.AccelerationPreference) ? TranscriptionAccelerationPreference.Auto
        : _inner.AccelerationPreference;

    // Vulkan comes with whisper.cpp and Voxtral; only Parakeet downloads its runtime and a model of its own for it.
    private bool DownloadsFilesFor(TranscriptionAccelerationPreference preference) => preference switch
    {
        TranscriptionAccelerationPreference.NvidiaCuda => true,
        TranscriptionAccelerationPreference.AmdVulkan => PluginId == "com.typewhisper.sherpa-onnx",
        _ => false
    };

    /// <summary>
    /// Stops a running model load once the organization refuses downloads, since the load may be downloading files. The
    /// request behind it goes on: the model loads again without a download. A running transcription is left alone.
    /// </summary>
    public void StopRefusedDownload()
    {
        if (_modelDownloadRefusal?.Invoke() is null) return;
        try { Volatile.Read(ref _loading)?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task<ITranscriptionWorkerConnection> EnsureWorkerAsync(TranscriptionAccelerationPreference preference, CancellationToken ct)
    {
        if (_worker is { IsAlive: true } running && running.Acceleration == preference) return running;
        await DiscardWorkerAsync().ConfigureAwait(false);
        _worker = await _start(preference, ct).ConfigureAwait(false);
        if (_worker.State is { } state) _state = state;
        return _worker;
    }

    private async Task DiscardWorkerAsync()
    {
        var worker = _worker;
        _worker = null;
        if (worker is not null) await worker.DisposeAsync().ConfigureAwait(false);
    }

    private async Task StopWorkerAsync()
    {
        await EnterGateToStopAsync().ConfigureAwait(false);
        try { _idle?.Cancel(); await DiscardWorkerAsync().ConfigureAwait(false); _state = null; }
        finally { _gate.Release(); }
    }

    // A request whose worker hangs holds the gate until the worker is ended, and the watchdog may be far
    // away. A stop is a decision against the worker, so it cancels the running request instead of queueing
    // behind it: the worker gets its cancellation grace, is ended if it stays silent, and the gate opens.
    private async Task EnterGateToStopAsync()
    {
        if (_gate.Wait(0)) return;
        try { Volatile.Read(ref _running)?.Cancel(); } catch (ObjectDisposedException) { }
        await _gate.WaitAsync().ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Ends the worker. The in-process plugin belongs to its package and is not disposed here.</summary>
    public async ValueTask DisposeAsync()
    {
        await EnterGateToStopAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _idle?.Dispose();
            await DiscardWorkerAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
