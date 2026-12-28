using TypeWhisper.Core;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

// A graphics card that may download its files is set up in a worker of its own, beside the one that serves requests.
// The worker takes over between two requests once it has loaded the model, so nothing waits for a download.
public sealed partial class IsolatedTranscriptionEngine
{
    private sealed class DeviceSetup(TranscriptionAccelerationPreference device, string modelId)
    {
        private readonly CancellationTokenSource _cancellation = new();
        internal TranscriptionAccelerationPreference Device => device;
        internal string ModelId => modelId;
        internal CancellationToken Token => _cancellation.Token;
        /// <summary>Ends with why the graphics card could not be set up, or null.</summary>
        internal TaskCompletionSource<Exception?> Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Cancel() => _cancellation.Cancel();
    }

    /// <summary>Why a graphics card the user chose is not in use, until the next explicit load or another choice.</summary>
    /// <param name="Files">Its files could not be fetched; otherwise it could not load the model.</param>
    /// <param name="OnCpu">Requests ask for the CPU, because Automatic would not help or was already tried.</param>
    private sealed record DeviceProblem(TranscriptionAccelerationPreference Device, bool Files, bool OnCpu = false);

    private volatile DeviceSetup? _setup;
    private volatile DeviceProblem? _problem;
    private volatile bool _packageRefused;
    // The last choice a setup was considered for.
    private TranscriptionAccelerationPreference? _considered;
    // The model of one request, which downloads nothing: neither its load nor the transcription after it sets up a device.
    private volatile string? _requestModel;

    /// <summary>Raised off the UI thread when the device in use or the reason for it changed without a request.</summary>
    public event Action? DeviceChanged;

    private static string MissingFilesMessage => Loc.T("This model's files are missing. Download the model again.");

    /// <summary>Why the loaded model does not run on the graphics card the user chose, or null when it does.</summary>
    public string? DeviceNote
    {
        get
        {
            var device = _inner.AccelerationPreference;
            if (FallbackActive() || _state is not { LoadedModelId: { } modelId } state || BackendOf(device) is not { } backend
                || state.Status.ActiveBackend == backend) return null;
            var problem = _problem is { } known && known.Device == device ? known : null;
            // A device the plugin itself leaves for the CPU, as for a model without a graphics card version, is not explained here.
            if (problem is null && !SetsUp(device, modelId)) return null;
            if (DownloadsFilesFor(device) && _modelDownloadRefusal?.Invoke() is { } refusal)
                return Loc.T("TypeWhisper downloads no files for the graphics card. {0}", refusal);
            if (_setup is { } setup && setup.Device == device) return Loc.T("TypeWhisper is setting up the graphics card in the background.");
            // Chosen since the last request, which is what a setup waits for.
            if (problem is null && _considered != device) return Loc.T("TypeWhisper sets up the graphics card with the next dictation.");
            return problem?.Files == true
                ? Loc.T("The files for the graphics card could not be downloaded. TypeWhisper tries again the next time it starts.")
                : Loc.T("The graphics card could not be used. TypeWhisper tries again the next time it starts.");
        }
    }

    /// <summary>The device in use with <see cref="DeviceNote"/>, or null when the model runs on the chosen one.</summary>
    public string? DeviceInsteadOfChosen => DeviceNote is { } note && ReportedAccelerationStatus is { } status ? TranscriptionDeviceText.InUse(status, note) : null;

    // Vulkan comes with whisper.cpp and Voxtral; only Parakeet downloads its runtime and a model of its own for it.
    private bool DownloadsFilesFor(TranscriptionAccelerationPreference preference) => preference switch
    {
        TranscriptionAccelerationPreference.NvidiaCuda => true,
        TranscriptionAccelerationPreference.AmdVulkan => PluginId == "com.typewhisper.sherpa-onnx",
        _ => false
    };

    // Canary has no version for the graphics card.
    private bool SetsUp(TranscriptionAccelerationPreference device, string modelId) => DownloadsFilesFor(device)
        && !(PluginId == "com.typewhisper.sherpa-onnx" && modelId.StartsWith("canary", StringComparison.OrdinalIgnoreCase));

    private static TranscriptionAccelerationBackend? BackendOf(TranscriptionAccelerationPreference device) => device switch
    {
        TranscriptionAccelerationPreference.NvidiaCuda => TranscriptionAccelerationBackend.NvidiaCuda,
        TranscriptionAccelerationPreference.AmdVulkan => TranscriptionAccelerationBackend.AmdVulkan,
        TranscriptionAccelerationPreference.AmdRocm => TranscriptionAccelerationBackend.AmdRocm,
        _ => null
    };

    // Automatic falls back inside the engine; only a chosen graphics card leaves something to try.
    private bool FallsBackToCpu(TranscriptionAccelerationPreference acceleration) => acceleration != TranscriptionAccelerationPreference.Cpu
        && BackendOf(_inner.AccelerationPreference) is not null
        && _inner.SupportedAccelerationBackends.Contains(TranscriptionAccelerationBackend.Cpu);

    // Another choice has not failed yet.
    private bool FailedToLoad(TranscriptionAccelerationPreference device) => _problem is { OnCpu: true } problem && problem.Device == device;

    private static bool IsAboutFiles(TranscriptionWorkerError error) =>
        error.Kind is TranscriptionWorkerProtocol.ConnectionFailed or "timeout" or "io" or "invalid-data" or "unauthorized";

    /// <summary>
    /// Applies a changed download rule. Once the organization refuses downloads, a running model load, which may be
    /// downloading files, stops: the request behind it goes on, as the model loads again without a download. Once they
    /// are allowed again, a graphics card that had to wait is set up between requests. A running transcription is left alone.
    /// </summary>
    /// <param name="packageRefused">
    /// Whether the plugin itself may no longer run. Its unload may still wait for a request, and until then no graphics
    /// card is set up for it.
    /// </param>
    public void ApplyDownloadRule(bool packageRefused = false)
    {
        // Set before the setup is read, so one that starts in between sees it.
        _packageRefused = packageRefused;
        if (packageRefused) _setup?.Cancel();
        if (_modelDownloadRefusal?.Invoke() is not null)
        {
            _setup?.Cancel();
            try { Volatile.Read(ref _loading)?.Cancel(); } catch (ObjectDisposedException) { }
        }
        else if (!packageRefused && _state is { LoadedModelId: { } modelId } && SetsUp(_inner.AccelerationPreference, modelId))
            _ = Task.Run(async () =>
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try { StartDeviceSetup(); } finally { _gate.Release(); }
            });
        RaiseDeviceChanged();
    }

    /// <summary>
    /// Runs the loaded model on the chosen device. For a graphics card that downloads its files, requests go on as
    /// before until it is ready. Throws when it could not be set up; the device in use is then unchanged.
    /// </summary>
    public async Task SwitchDeviceAsync(string modelId, CancellationToken ct)
    {
        DeviceSetup? setup;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try { _problem = null; setup = _state?.LoadedModelId == modelId ? StartDeviceSetup() : null; }
        finally { _gate.Release(); }
        if (setup is null)
        {
            await LoadModelAsync(modelId, ct).ConfigureAwait(false);
            return;
        }
        using (ct.Register(setup.Cancel))
        {
            var error = await setup.Ended.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (error is not null) throw error;
        }
    }

    // Callers hold the gate. Returns the running setup, or null when the chosen device needs none or may not have one.
    private DeviceSetup? StartDeviceSetup()
    {
        var device = _inner.AccelerationPreference;
        _considered = device;
        var wanted = !_disposed && !_packageRefused && !FallbackActive() && _modelDownloadRefusal?.Invoke() is null
            // A graphics card this load has just tried would fail again.
            && !FailedToLoad(device)
            && _state is { LoadedModelId: { } modelId } state && SetsUp(device, modelId) && state.Status.ActiveBackend != BackendOf(device) ? modelId : null;
        var previous = _setup;
        if (previous is { } running)
        {
            if (running.Device == device && running.ModelId == wanted && !running.Token.IsCancellationRequested) return running;
            running.Cancel();
        }
        if (wanted is null) return null;
        var setup = new DeviceSetup(device, wanted);
        _setup = setup;
        _problem = null;
        _ = Task.Run(async () =>
        {
            Exception? failure = null;
            try
            {
                // Never two workers beside the one that serves requests.
                if (previous is not null) await previous.Ended.Task.ConfigureAwait(false);
                failure = await SetUpDeviceAsync(setup).ConfigureAwait(false);
            }
            finally { setup.Ended.SetResult(failure); }
        });
        RaiseDeviceChanged();
        return setup;
    }

    private async Task<Exception?> SetUpDeviceAsync(DeviceSetup setup)
    {
        ITranscriptionWorkerConnection? worker = null;
        DeviceProblem? problem = null;
        var ct = setup.Token;
        try
        {
            // A refusal that arrived before this setup could be canceled.
            if (_packageRefused || _modelDownloadRefusal?.Invoke() is not null) return null;
            worker = await _start(setup.Device, ct).ConfigureAwait(false);
            var load = new TranscriptionWorkerMessage { Command = TranscriptionWorkerCommands.Load, ModelId = setup.ModelId, InBackground = true };
            var response = await worker.SendAsync(load, default, ct).ConfigureAwait(false);
            // An engine that installed a native runtime may need a fresh process to load it.
            if (response.Error is { } restart && response.State?.Status.RequiresRestart == true && restart.Kind != "canceled")
            {
                await worker.DisposeAsync().ConfigureAwait(false);
                worker = await _start(setup.Device, ct).ConfigureAwait(false);
                response = await worker.SendAsync(load, default, ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (response.Error is { } error)
            {
                _log(PluginLogLevel.Warning, $"{ProviderDisplayName} could not set up the graphics card ({setup.Device}): {error.Message}");
                problem = new(setup.Device, IsAboutFiles(error));
                return TranscriptionWorkerProtocol.ToException(error);
            }
            if (response.State is not { } state || state.Status.ActiveBackend != BackendOf(setup.Device))
            {
                _log(PluginLogLevel.Warning, $"{ProviderDisplayName} does not use the graphics card ({setup.Device}): {response.State?.Status.DisplayText} {response.State?.Status.Detail}".TrimEnd());
                problem = new(setup.Device, Files: false);
                return null;
            }
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // A model or device chosen in the meantime has its own load.
                if (_disposed || ct.IsCancellationRequested || FallbackActive() || _inner.AccelerationPreference != setup.Device
                    || _state?.LoadedModelId != setup.ModelId) return null;
                await DiscardWorkerAsync().ConfigureAwait(false);
                (_worker, worker, _state) = (worker, null, state);
                _idle?.Touch();
                _log(PluginLogLevel.Info, $"{ProviderDisplayName} runs on the graphics card now ({state.Status.DisplayText}).");
            }
            finally { _gate.Release(); }
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The worker crashed, hung or did not start. Requests are not affected.
            _log(PluginLogLevel.Error, $"{ProviderDisplayName} could not set up the graphics card ({setup.Device}): {ex.Message}");
            problem = new(setup.Device, Files: false);
            return ex;
        }
        finally
        {
            if (worker is not null) await worker.DisposeAsync().ConfigureAwait(false);
            // After another choice the known problem is that one's.
            if (ReferenceEquals(Interlocked.CompareExchange(ref _setup, null, setup), setup) && _inner.AccelerationPreference == setup.Device) _problem = problem;
            RaiseDeviceChanged();
        }
    }

    private async Task EndDeviceSetupAsync()
    {
        if (_setup is not { } setup) return;
        setup.Cancel();
        await setup.Ended.Task.ConfigureAwait(false);
    }

    private void RaiseDeviceChanged()
    {
        foreach (var subscriber in DeviceChanged?.GetInvocationList() ?? [])
            try { ((Action)subscriber)(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
}
