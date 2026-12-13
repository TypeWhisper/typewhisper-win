namespace TypeWhisper.Presentation;

/// <summary>State of a real recorder capture and its local file publication.</summary>
public enum RecorderState
{
    /// <summary>No capture is active.</summary>
    Ready,
    /// <summary>Audio sources are capturing.</summary>
    Recording,
    /// <summary>Sources are stopping or audio is being saved.</summary>
    Saving,
    /// <summary>Captured audio remains for another save attempt: on disk, or in memory while the disk cannot be written,
    /// in which case audio not yet written is lost if the app ends before a retry succeeds.</summary>
    SaveFailed,
    /// <summary>The WAV file was published successfully.</summary>
    Saved,
    /// <summary>All sources are stopped; retained segments can be resumed or saved.</summary>
    Paused
}

/// <summary>Serializes capture, retryable saving and shutdown on its owning UI thread.</summary>
/// <param name="reserve">Reserves capture exclusively for one recording.</param>
/// <param name="createSpool">Creates the on-disk store of a new recording.</param>
/// <param name="start">Starts the selected sources (microphone, system audio) of a segment, spooling into the recording.</param>
/// <param name="stop">Stops the sources and ends the segment in the spool.</param>
/// <param name="save">Publishes the spooled recording and returns the file.</param>
public sealed class RecorderController(Func<IDisposable> reserve, Func<RecorderSpool> createSpool, Func<RecorderSpool, bool, bool, Task> start,
    Func<Task> stop, Func<RecorderSpool, Task<string>> save)
{
    /// <summary>The longest recording; the recorder stops and saves when it is reached.</summary>
    public static TimeSpan MaximumDuration => RecorderSpool.MaximumDuration;
    /// <summary>How long before <see cref="MaximumDuration"/> the recorder warns that it will stop.</summary>
    public static TimeSpan LimitWarning { get; } = TimeSpan.FromMinutes(5);
    private IDisposable? _reservation;
    private RecorderSpool? _spool;
    private bool _unsaved;
    private Task _pending = Task.CompletedTask;
    private bool _closing;
    private bool _emptyCapture;
    private bool _microphone;
    private bool _systemAudio;
    /// <summary>The current recorder state.</summary>
    public RecorderState State { get; private set; }
    /// <summary>Whether an asynchronous transition is pending.</summary>
    public bool Busy { get; private set; }
    /// <summary>The published file, if saving succeeded.</summary>
    public string? FilePath { get; private set; }
    /// <summary>The duration of the original captured samples.</summary>
    public TimeSpan Duration { get; private set; }
    /// <summary>A capture or save failure, retained until the next successful action.</summary>
    public string? Error { get; private set; }
    /// <summary>Raised on the owner thread when state changes.</summary>
    public event Action? Changed;
    /// <summary>Clears the saved result after its file was deleted, without affecting an active capture or save.</summary>
    public bool ForgetDeletedFile(string path)
    {
        if (Busy || State != RecorderState.Saved || !string.Equals(FilePath, path,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return false;
        FilePath = null;
        Duration = TimeSpan.Zero;
        State = RecorderState.Ready;
        Error = null;
        NotifyChanged();
        return true;
    }
    /// <summary>Stops and saves at the recorder's <see cref="MaximumDuration"/>.</summary>
    public Task StopAtLimitAsync(TimeSpan elapsed) => State is (RecorderState.Recording or RecorderState.Paused) && elapsed >= MaximumDuration
        ? StopAndSaveAsync() : Task.CompletedTask;

    /// <summary>Reserves capture exclusively and starts the selected sources.</summary>
    public Task StartAsync(bool microphone, bool systemAudio) => Run(async () =>
    {
        if (_closing || State is RecorderState.Recording or RecorderState.Paused or RecorderState.SaveFailed) throw new InvalidOperationException(Loc.T("Finish or save the current recording first."));
        if (!microphone && !systemAudio) throw new InvalidOperationException(Loc.T("Select at least one audio source."));
        _reservation = reserve();
        _emptyCapture = false;
        Duration = TimeSpan.Zero;
        _microphone = microphone; _systemAudio = systemAudio;
        try { _spool = createSpool(); }
        catch { _reservation.Dispose(); _reservation = null; throw; }
        try { await start(_spool, microphone, systemAudio); State = RecorderState.Recording; FilePath = null; Duration = TimeSpan.Zero; }
        catch (RecorderCleanupException) { State = RecorderState.Recording; throw; }
        catch { DiscardSpool(); _reservation.Dispose(); _reservation = null; throw; }
    });

    /// <summary>Stops both sources while preserving audio and the exclusive session reservation.</summary>
    public Task PauseAsync() => Run(async () =>
    {
        if (_closing || State != RecorderState.Recording) return;
        await FinishSegmentAsync();
    });

    /// <summary>Resumes the frozen source choices without inserting pause time into the recording.</summary>
    public Task ResumeAsync() => Run(async () =>
    {
        if (_closing || State != RecorderState.Paused) return;
        if (_spool is null || _spool.Full)
            throw new InvalidOperationException(Loc.T("The active recording limit was reached. Stop and save this recording."));
        try { await start(_spool, _microphone, _systemAudio); State = RecorderState.Recording; }
        catch (RecorderCleanupException) { State = RecorderState.Recording; throw; }
    });

    private async Task FinishSegmentAsync()
    {
        try
        {
            await stop();
            Duration = _spool?.Duration ?? TimeSpan.Zero;
            State = RecorderState.Paused;
        }
        catch (RecorderCleanupException) { State = RecorderState.Recording; throw; }
        catch { State = RecorderState.Paused; throw; }
    }

    /// <summary>Stops capture and publishes all active segments; failed writes retain the complete recording for retry.</summary>
    public Task StopAndSaveAsync() => Run(async () =>
    {
        if (State is not (RecorderState.Recording or RecorderState.Paused)) return;
        var wasRecording = State == RecorderState.Recording;
        try
        {
            if (wasRecording) await FinishSegmentAsync();
            if (_spool is not { SampleCount: > 0 })
            {
                DiscardSpool();
                _emptyCapture = true; State = RecorderState.Ready;
                throw new InvalidOperationException(Loc.T("No usable audio was captured."));
            }
            Duration = _spool.Duration;
            _unsaved = true;
            await SaveAsync();
        }
        finally
        {
            if (State is not (RecorderState.Recording or RecorderState.Paused))
            { _reservation?.Dispose(); _reservation = null; }
        }
    });

    /// <summary>Retries publication without recording or decoding again.</summary>
    public Task RetrySaveAsync() => Run(SaveAsync);

    private async Task SaveAsync()
    {
        if (!_unsaved || _spool is null) throw new InvalidOperationException(Loc.T("No usable audio was captured."));
        State = RecorderState.Saving; NotifyChanged();
        try { FilePath = await save(_spool); }
        catch { State = RecorderState.SaveFailed; throw; }
        _unsaved = false;
        DiscardSpool();
        State = RecorderState.Saved;
    }

    // The published WAV holds the audio now; track files that cannot be removed only cost disk space.
    private void DiscardSpool()
    {
        var spool = _spool;
        _spool = null;
        try { spool?.Delete(); }
        catch (Exception ex) when (ex is AggregateException or IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.TraceError("Recorder track files could not be removed: {0}", ex); }
    }

    /// <summary>Drains transitions and saves an active recording before the session releases its resources.</summary>
    public async Task ShutdownAsync()
    {
        _closing = true;
        try { await _pending; } catch { /* Inspect retained state and retry below. */ }
        if (State is RecorderState.Recording or RecorderState.Paused)
        {
            try { await StopAndSaveAsync(); }
            catch when (_emptyCapture && State == RecorderState.Ready && _reservation is null)
            { /* Sources stopped cleanly and there is no audio to save. */ }
        }
        else if (State == RecorderState.SaveFailed) await RetrySaveAsync();
    }

    private Task Run(Func<Task> action)
    {
        if (Busy) return _pending;
        Busy = true; Error = null;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = completion.Task;
        _ = ExecuteAsync(action, completion);
        return completion.Task;
    }
    private async Task ExecuteAsync(Func<Task> action, TaskCompletionSource completion)
    {
        Exception? failure = null;
        try { NotifyChanged(); await action(); }
        catch (Exception ex) { Error = ex.Message; failure = ex; }
        finally
        {
            Busy = false;
            NotifyChanged();
        }
        if (failure is null) completion.TrySetResult(); else completion.TrySetException(failure);
    }

    private void NotifyChanged()
    {
        if (Changed is not { } changed) return;
        foreach (Action observer in changed.GetInvocationList())
            try { observer(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { System.Diagnostics.Trace.TraceError("Recorder state observer failed: {0}", ex); }
    }
}
