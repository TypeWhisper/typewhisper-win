using Microsoft.UI.Dispatching;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// Captured audio goes to the recording's spool on disk about once a second while the sources run, so a
// recording of several hours never sits in memory (issue #859). The sources keep only what was not yet
// drained, and their stop returns that remainder.
internal sealed class RecorderCaptureAdapter : IDisposable
{
    private static readonly TimeSpan DrainInterval = TimeSpan.FromSeconds(1);
    private readonly AudioRecordingService _microphone;
    private readonly DispatcherQueue _dispatcher;
    private readonly SystemAudioCaptureService _system = new();
    private readonly RecorderSourceCoordinator _sources;
    private float _micLevel;
    private float _systemLevel;
    private int _generation;
    private float[]? _pendingMicrophone;
    private readonly System.Diagnostics.Stopwatch _timeline = new();
    private TimeSpan? _stopAt;
    private string? _outputDeviceId;
    private RecorderSpool? _spool;
    private bool _microphoneActive;
    private bool _systemActive;
    private CancellationTokenSource? _drainStop;
    private Task _drain = Task.CompletedTask;
    private volatile string? _writeWarning;
    internal TimeSpan SegmentElapsed => _stopAt ?? _timeline.Elapsed;
    internal float Level => Math.Max(_micLevel, _systemLevel);
    internal string? Warning => _writeWarning is { } write ? string.Join(" ", new[] { _warning, write }.Where(message => !string.IsNullOrWhiteSpace(message))) : _warning;
    private string? _warning;
    internal void BeginSession() { _warning = null; _writeWarning = null; }
    internal RecorderCaptureAdapter(AudioRecordingService microphone, DispatcherQueue dispatcher)
    {
        _microphone = microphone; _dispatcher = dispatcher;
        _sources = new(() =>
        {
            microphone.WhisperModeEnabled = false;
            // The spool normalizes the whole microphone track when it is published.
            microphone.StartRecording(enableRecovery: false, normalize: false);
            if (!microphone.IsRecording) throw new InvalidOperationException(Loc.T("The microphone could not start. Check microphone access and your input device."));
            return Task.CompletedTask;
        }, () =>
        {
            _system.StartCapture(_outputDeviceId, timelineOffset: _timeline.Elapsed);
            if (!_system.IsRecording) throw new InvalidOperationException(Loc.T("System audio capture could not start."));
            return Task.CompletedTask;
        }, async () =>
        {
            try
            {
                _pendingMicrophone ??= await microphone.StopRecordingAsync() ?? [];
                microphone.RetryFailedCaptureCleanup();
                var samples = _pendingMicrophone; _pendingMicrophone = null;
                return samples;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && (microphone.IsRecording || microphone.HasUnreleasedCapture))
            { throw new RecorderCleanupException(Loc.T("Microphone cleanup failed. Retry stopping before starting another recording."), ex); }
        }, () =>
        {
            try { return Task.FromResult(_system.StopCapture(_stopAt)); }
            catch (Exception ex) when (ex is not OutOfMemoryException && _system.HasCaptureResources)
            { throw new RecorderCleanupException(Loc.T("System audio cleanup failed. Retry stopping before starting another recording."), ex); }
        });
    }
    internal async Task StartAsync(RecorderSpool spool, bool microphone, bool system, string? outputDeviceId)
    {
        _spool = spool;
        _outputDeviceId = outputDeviceId;
        _generation++;
        _timeline.Restart();
        _stopAt = null;
        _microphone.AudioLevelChanged += MicLevel;
        _system.AudioLevelChanged += SystemLevel;
        try { await _sources.StartAsync(microphone, system); }
        catch { Unsubscribe(); throw; }
        (_microphoneActive, _systemActive) = (microphone, system);
        _drainStop = new CancellationTokenSource();
        _drain = DrainAsync(spool, _drainStop.Token);
    }
    // Stopping ends the segment in the spool. A failed source cleanup throws before that, so the retry
    // drains the same segment again.
    internal async Task StopAsync()
    {
        _stopAt ??= _timeline.Elapsed;
        try
        {
            await StopDrainAsync();
            var captured = await _sources.StopAsync();
            if (captured.Warnings.Count > 0)
                _warning = string.Join(" ", new[] { _warning, Loc.T("{0} Available audio was retained.", string.Join(" ", captured.Warnings)) }
                    .Where(message => !string.IsNullOrWhiteSpace(message)));
            if (_spool is { } spool)
            {
                var stopAt = _stopAt.Value;
                await Task.Run(() =>
                {
                    spool.Append(RecorderTrack.Microphone, captured.Microphone);
                    spool.Append(RecorderTrack.System, captured.System);
                    spool.EndSegment(stopAt);
                    TryFlush(spool);
                });
            }
        }
        finally { Unsubscribe(); }
    }
    private async Task StopDrainAsync()
    {
        if (_drainStop is null) return;
        await _drainStop.CancelAsync();
        try { await _drain; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.drain.failed", ex); }
        _drainStop.Dispose();
        _drainStop = null;
        // The last pass after cancellation took everything the sources had finalized.
        (_microphoneActive, _systemActive) = (false, false);
    }
    private async Task DrainAsync(RecorderSpool spool, CancellationToken ct)
    {
        await Task.Yield();
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(DrainInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            Drain(spool);
        }
        Drain(spool);
    }
    private void Drain(RecorderSpool spool)
    {
        if (_microphoneActive) spool.Append(RecorderTrack.Microphone, _microphone.TakeRecordedSamples());
        if (_systemActive) spool.Append(RecorderTrack.System, _system.TakeFinalSamples());
        TryFlush(spool);
    }
    // A disk that cannot be written keeps the audio queued in memory; the next pass or the save retries it.
    private void TryFlush(RecorderSpool spool)
    {
        try
        {
            spool.Flush();
            _writeWarning = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (_writeWarning is null) AppDiagnostics.WriteFailure("recorder.spool.write-failed", ex);
            _writeWarning = Loc.T("The recording cannot be written to disk right now. Audio is kept in memory until writing works again.");
        }
    }
    private void Unsubscribe()
    {
        _generation++;
        _microphone.AudioLevelChanged -= MicLevel;
        _system.AudioLevelChanged -= SystemLevel;
        _micLevel = _systemLevel = 0;
    }
    private void MicLevel(object? sender, AudioLevelEventArgs value)
    {
        var generation = _generation;
        _dispatcher.TryEnqueue(() => { if (generation == _generation) _micLevel = Math.Clamp(value.PeakLevel, 0, 1); });
    }
    private void SystemLevel(float value)
    {
        var generation = _generation;
        _dispatcher.TryEnqueue(() => { if (generation == _generation) _systemLevel = Math.Clamp(value, 0, 1); });
    }
    public void Dispose()
    {
        _drainStop?.Cancel();
        Unsubscribe();
        _system.Dispose();
    }
}
