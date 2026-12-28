namespace TypeWhisper.Presentation;

/// <summary>A native source may still own capture resources; its reservation must remain held until retry succeeds.</summary>
public sealed class RecorderCleanupException(string message, Exception inner) : Exception(message, inner);

/// <summary>Retains available samples and source-specific stop errors.</summary>
public sealed record RecorderSourceAudio(float[] Microphone, float[] System, IReadOnlyList<string> Warnings);

/// <summary>Starts the selected sources, keeps going with one when the other cannot start, and always attempts to stop both.</summary>
public sealed class RecorderSourceCoordinator(Func<Task> startMicrophone, Func<Task> startSystem,
    Func<Task<float[]>> stopMicrophone, Func<Task<float[]>> stopSystem)
{
    private bool _microphone;
    private bool _system;
    private float[] _microphoneSamples = [];
    private float[] _systemSamples = [];
    /// <summary>Whether the microphone was requested but could not start.</summary>
    public bool MicrophoneFailed { get; private set; }
    /// <summary>Whether system audio was requested but could not start.</summary>
    public bool SystemFailed { get; private set; }
    /// <summary>
    /// Starts requested sources. When only one of two cannot start, the recording goes on with the other and the failure is
    /// reported in <see cref="MicrophoneFailed"/> or <see cref="SystemFailed"/>; a later stop covers both, so the failed
    /// source may still join. When no source starts, every attempted source is drained and the first failure is thrown.
    /// </summary>
    public async Task StartAsync(bool microphone, bool system)
    {
        _microphoneSamples = []; _systemSamples = [];
        MicrophoneFailed = SystemFailed = false;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        if (microphone)
        {
            _microphone = true;
            try { await startMicrophone(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { MicrophoneFailed = true; failure = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
        }
        if (system)
        {
            _system = true;
            try { await startSystem(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { SystemFailed = true; failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
        }
        if (failure is null || microphone && !MicrophoneFailed || system && !SystemFailed) return;
        await StopAsync();
        failure.Throw();
    }
    /// <summary>Attempts both stops, retaining one source's audio even if the other fails.</summary>
    public async Task<RecorderSourceAudio> StopAsync()
    {
        var warnings = new List<string>();
        RecorderCleanupException? cleanupFailure = null;
        try
        {
            if (_microphone)
                try { _microphoneSamples = await stopMicrophone(); _microphone = false; }
                catch (RecorderCleanupException ex) { cleanupFailure = ex; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { _microphone = false; warnings.Add(Loc.T("Microphone capture did not finish cleanly.")); }
        }
        finally
        {
            if (_system)
                try { _systemSamples = await stopSystem(); _system = false; }
                catch (RecorderCleanupException ex) { cleanupFailure = ex; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { _system = false; warnings.Add(Loc.T("System audio capture did not finish cleanly.")); }
        }
        if (cleanupFailure is not null) throw cleanupFailure;
        return new(_microphoneSamples, _systemSamples, warnings);
    }
}
