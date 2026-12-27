using Microsoft.UI.Dispatching;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// Captured audio goes to the recording's spool on disk about once a second while the sources run, so a
// recording of several hours never sits in memory (issue #859). The sources keep only what was not yet
// drained, and their stop returns that remainder.
// A source whose device goes away does not end the recording: the same pass that drains the sources opens it again as soon
// as a device is there, and its track holds silence for the time in between.
internal sealed class RecorderCaptureAdapter : IDisposable
{
    private static readonly TimeSpan DrainInterval = TimeSpan.FromSeconds(1);
    // Its own capture of the microphone, so a dictation can begin and end beside a recording without touching it. Windows
    // gives both the same sound. It is opened with the recording and released after it.
    private readonly AudioRecordingService _microphone = new() { ReleaseCaptureBetweenRecordings = () => true };
    private readonly Func<IReadOnlyList<MicrophonePriorityItem>> _microphones;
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
    private readonly RecorderSourceMonitor _microphoneSource = new();
    private readonly RecorderSourceMonitor _systemSource = new();
    private CancellationTokenSource? _drainStop;
    private Task _drain = Task.CompletedTask;
    private volatile string? _writeWarning;
    internal TimeSpan SegmentElapsed => _stopAt ?? _timeline.Elapsed;
    internal float Level => Math.Max(Microphone.Level, ComputerSound.Level);
    /// <summary>What the user should know about the running recording. A problem costs sound, the rest is only news.</summary>
    internal IReadOnlyList<(string Text, bool Problem)> Notices
    {
        get
        {
            var notices = new List<(string, bool)>(4);
            if (!string.IsNullOrWhiteSpace(_moved)) notices.Add((_moved, false));
            foreach (var problem in new[] { _missing, _writeWarning, _warning }) if (!string.IsNullOrWhiteSpace(problem)) notices.Add((problem, true));
            return notices;
        }
    }
    /// <summary>How the sources of the running recording are doing. A lost source keeps its last level, which is not shown.</summary>
    internal RecorderSourceStatus Microphone => _microphoneStatus with { Level = _microphoneStatus.Missing ? 0 : _micLevel };
    /// <inheritdoc cref="Microphone" />
    internal RecorderSourceStatus ComputerSound => _systemStatus with { Level = _systemStatus.Missing ? 0 : _systemLevel };
    /// <summary>What is missing from the running recording right now, or null while every source delivers.</summary>
    internal string? Missing => _missing;
    private string? _warning;
    // Written by the drain pass, read by the UI thread.
    private volatile string? _missing;
    private volatile string? _moved;
    private volatile RecorderSourceStatus _microphoneStatus = new(null, false, false, 0), _systemStatus = new(null, false, false, 0);
    internal void BeginSession() { _warning = null; _writeWarning = null; _missing = null; _moved = null; }
    /// <param name="microphones">The microphones to use, the first one that is connected.</param>
    /// <param name="dispatcher">Where the levels are kept.</param>
    internal RecorderCaptureAdapter(Func<IReadOnlyList<MicrophonePriorityItem>> microphones, DispatcherQueue dispatcher)
    {
        _microphones = microphones; _dispatcher = dispatcher;
        _sources = new(() =>
        {
            StartMicrophone();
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
                _pendingMicrophone ??= await _microphone.StopRecordingAsync() ?? [];
                _microphone.RetryFailedCaptureCleanup();
                var samples = _pendingMicrophone; _pendingMicrophone = null;
                return samples;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException && (_microphone.IsRecording || _microphone.HasUnreleasedCapture))
            { throw new RecorderCleanupException(Loc.T("Microphone cleanup failed. Retry stopping before starting another recording."), ex); }
        }, () =>
        {
            try { return Task.FromResult(_system.StopCapture(_stopAt)); }
            catch (Exception ex) when (ex is not OutOfMemoryException && _system.HasCaptureResources)
            { throw new RecorderCleanupException(Loc.T("System audio cleanup failed. Retry stopping before starting another recording."), ex); }
        });
    }
    private void StartMicrophone()
    {
        _microphone.SetMicrophonePriorityList(_microphones());
        // The spool normalizes the whole microphone track when it is published.
        _microphone.StartRecording(enableRecovery: false, normalize: false);
        if (!_microphone.IsRecording) throw new InvalidOperationException(Loc.T("The microphone could not start. Check microphone access and your input device."));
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
        _microphoneSource.Begin(microphone, !_sources.MicrophoneFailed, _microphone.ActiveDeviceName);
        _systemSource.Begin(system, !_sources.SystemFailed, _system.DeviceName);
        UpdateSourceNotices();
        if (_microphoneSource.Missing) AppDiagnostics.Write("recorder.source.microphone.missing-at-start");
        if (_systemSource.Missing) AppDiagnostics.Write("recorder.source.system.missing-at-start");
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
        _microphoneSource.End();
        _systemSource.End();
        UpdateSourceNotices();
    }
    private async Task DrainAsync(RecorderSpool spool, CancellationToken ct)
    {
        await Task.Yield();
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(DrainInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            Drain(spool);
            KeepSourcesRunning(spool);
        }
        Drain(spool);
    }
    private void Drain(RecorderSpool spool)
    {
        if (_microphoneSource.Wanted) spool.Append(RecorderTrack.Microphone, _microphone.TakeRecordedSamples());
        if (_systemSource.Wanted && _system.HasCaptureResources) spool.Append(RecorderTrack.System, _system.TakeFinalSamples());
        TryFlush(spool);
    }
    // Runs on the drain pass, so neither the UI nor the other source waits for a device that opens slowly.
    private void KeepSourcesRunning(RecorderSpool spool)
    {
        if (_microphoneSource.Wanted && !_microphone.IsRecording) Lost(_microphoneSource, "microphone");
        if (_microphoneSource.RetryDue(_timeline.Elapsed))
            Retry(_microphoneSource, "microphone", () =>
            {
                // What came in after the last drain, before the device went away.
                spool.Append(RecorderTrack.Microphone, _microphone.TakeRecordedSamples());
                // A capture that could not be released yet would refuse every new start.
                _microphone.RetryFailedCaptureCleanup();
                StartMicrophone();
                spool.AlignTrack(RecorderTrack.Microphone, _timeline.Elapsed);
                return _microphone.ActiveDeviceName;
            });

        if (_systemSource.Wanted && _system.IsInterrupted) Lost(_systemSource, "system");
        var moved = _systemSource is { Wanted: true, Missing: false } && _system.DefaultDeviceMoved;
        if (_systemSource.RetryDue(_timeline.Elapsed) || moved)
        {
            var reconnected = Retry(_systemSource, "system", () =>
            {
                if (_system.HasCaptureResources) _system.Reconnect();
                else
                {
                    var joinedAt = _timeline.Elapsed;
                    // First, so the track is in place also when the capture starts only at a later reconnect.
                    spool.AlignTrack(RecorderTrack.System, joinedAt);
                    _system.StartCapture(_outputDeviceId, joinedAt, offsetIsTaken: true);
                }
                return _system.DeviceName;
            });
            // The old output is still captured, but what is playing now is not.
            if (moved && !reconnected) Lost(_systemSource, "system");
        }
        UpdateSourceNotices();
    }
    private void Lost(RecorderSourceMonitor source, string name)
    {
        if (source.Missing) return;
        source.Lost(_timeline.Elapsed);
        AppDiagnostics.Write($"recorder.source.{name}.lost");
    }
    private bool Retry(RecorderSourceMonitor source, string name, Func<string?> start)
    {
        try
        {
            source.Resumed(start());
            AppDiagnostics.Write($"recorder.source.{name}.resumed");
            return true;
        }
        // Missing devices fail in many ways; the recording goes on without this source and tries again.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (source.FirstFailure) AppDiagnostics.WriteFailure($"recorder.source.{name}.unavailable", ex);
            source.RetryFailed(_timeline.Elapsed);
            return false;
        }
    }
    private void UpdateSourceNotices()
    {
        _missing = RecorderSourceMonitor.DescribeMissing(_microphoneSource, _systemSource);
        _moved = RecorderSourceMonitor.DescribeMoved(_microphoneSource, _systemSource);
        _microphoneStatus = new(_microphoneSource.Device, _microphoneSource.Missing, _microphoneSource.MovedTo is not null, 0);
        _systemStatus = new(_systemSource.Device, _systemSource.Missing, _systemSource.MovedTo is not null, 0);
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
        _dispatcher.Enqueue(() => { if (generation == _generation) _micLevel = Math.Clamp(value.PeakLevel, 0, 1); });
    }
    private void SystemLevel(float value)
    {
        var generation = _generation;
        _dispatcher.Enqueue(() => { if (generation == _generation) _systemLevel = Math.Clamp(value, 0, 1); });
    }
    public void Dispose()
    {
        _drainStop?.Cancel();
        Unsubscribe();
        _system.Dispose();
        _microphone.Dispose();
    }
}

/// <summary>A source of the running recording.</summary>
/// <param name="Device">The device it uses, when known.</param>
/// <param name="Missing">Whether it does not deliver.</param>
/// <param name="Moved">Whether it moved to this device while the recording ran.</param>
/// <param name="Level">How loud it is, from 0 to 1.</param>
internal sealed record RecorderSourceStatus(string? Device, bool Missing, bool Moved, float Level);
