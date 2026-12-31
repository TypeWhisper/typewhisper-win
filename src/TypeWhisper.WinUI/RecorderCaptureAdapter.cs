using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// Captured audio goes to the recording's spool on disk about once a second while the sources run, so a
// recording of several hours never sits in memory (issue #859). The sources keep only what was not yet
// drained, and their stop returns that remainder.
// A source whose device goes away does not end the recording: the same pass that drains the sources opens it again as soon
// as a device is there, and its track holds silence for the time in between. A source moves to another device, because the
// user chose it or because the chosen one is back, without a gap: the old device delivers until the new one does.
internal sealed class RecorderCaptureAdapter : IDisposable
{
    private static readonly TimeSpan DrainInterval = TimeSpan.FromSeconds(1);
    // How long a source stays with its device before it tries again to move to one that could not be opened.
    private static readonly TimeSpan MoveAgain = TimeSpan.FromSeconds(10);
    // How long a new microphone gets to deliver its first sound before the old one is let go.
    private static readonly TimeSpan FirstSound = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(0.25);
    // Its own capture of the microphone, so a dictation can begin and end beside a recording without touching it. Windows
    // gives both the same sound. It is opened with the recording and released after it.
    private volatile AudioRecordingService _microphone = NewMicrophone();
    // Microphones a move left behind, until they are closed.
    private readonly List<AudioRecordingService> _replaced = [];
    private readonly Func<RecorderDevices> _devices;
    private readonly SystemAudioCaptureService _system = new() { FallsBack = true };
    // What the sources were last opened for.
    private IReadOnlyList<MicrophonePriorityItem> _microphonesUsed = [];
    private string? _outputUsed;
    private string? _microphoneInstead;
    private TimeSpan _moveMicrophoneAt, _moveOutputAt;
    private bool _microphoneMoves;
    // What to tell about a device that could not be opened while the source still has its old one.
    private string? _microphoneRefused, _outputRefused;
    private readonly RecorderSourceCoordinator _sources;
    private readonly SoundLevel _micLevel = new(), _systemLevel = new();
    private float[]? _pendingMicrophone;
    private readonly System.Diagnostics.Stopwatch _timeline = new();
    private TimeSpan? _stopAt;
    private RecorderSpool? _spool;
    private readonly RecorderSourceMonitor _microphoneSource = new();
    private readonly RecorderSourceMonitor _systemSource = new();
    private CancellationTokenSource? _drainStop;
    private Task _drain = Task.CompletedTask;
    private volatile string? _writeWarning;
    internal TimeSpan SegmentElapsed => _stopAt ?? _timeline.Elapsed;
    /// <summary>What the user should know about the running recording. A problem costs sound, the rest is only news.</summary>
    internal IReadOnlyList<(string Text, bool Problem)> Notices
    {
        get
        {
            var notices = new List<(string, bool)>(4);
            if (!string.IsNullOrWhiteSpace(_moved)) notices.Add((_moved, false));
            if (!string.IsNullOrWhiteSpace(_refused)) notices.Add((_refused, false));
            foreach (var problem in new[] { _missing, _writeWarning, _warning }) if (!string.IsNullOrWhiteSpace(problem)) notices.Add((problem, true));
            return notices;
        }
    }
    /// <summary>How the sources of the running recording are doing.</summary>
    internal RecorderSourceStatus Microphone => _microphoneStatus;
    /// <inheritdoc cref="Microphone" />
    internal RecorderSourceStatus ComputerSound => _systemStatus;
    /// <summary>The loudest moment of each source since the last look, from 0 to 1.</summary>
    internal (float Microphone, float ComputerSound) TakeLevels() => (_micLevel.Take(), _systemLevel.Take());
    /// <summary>What is missing from the running recording right now, or null while every source delivers.</summary>
    internal string? Missing => _missing;
    private string? _warning;
    // Written by the drain pass, read by the UI thread.
    private volatile string? _missing;
    private volatile string? _moved;
    private volatile string? _refused;
    private volatile RecorderSourceStatus _microphoneStatus = new(null, false, false), _systemStatus = new(null, false, false);
    internal void BeginSession() { _warning = null; _writeWarning = null; _missing = null; _moved = null; _refused = null; }
    /// <param name="devices">The devices to use. Asked again while a recording runs, so it follows the choice of the user.</param>
    internal RecorderCaptureAdapter(Func<RecorderDevices> devices)
    {
        _devices = devices;
        _sources = new(() =>
        {
            StartMicrophone();
            return Task.CompletedTask;
        }, () =>
        {
            _system.StartCapture(_outputUsed = _devices().OutputId, timelineOffset: _timeline.Elapsed);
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
    private static AudioRecordingService NewMicrophone() => new() { ReleaseCaptureBetweenRecordings = () => true };
    private void StartMicrophone()
    {
        _microphonesUsed = _devices().Microphones;
        _microphoneMoves = false; _microphoneRefused = null;
        _microphoneInstead = SelectMicrophone(_microphone, _microphonesUsed);
        Open(_microphone);
    }
    // The first microphone that is connected. When none is, the one of Windows takes its place, and the name of the missing one is returned.
    private static string? SelectMicrophone(AudioRecordingService service, IReadOnlyList<MicrophonePriorityItem> wanted)
    {
        var found = Connected(service, wanted);
        service.SetMicrophonePriorityList(found ? wanted : []);
        return found || wanted.Count == 0 ? null : wanted[0].Name;
    }
    private static bool Connected(AudioRecordingService service, IReadOnlyList<MicrophonePriorityItem> wanted)
    {
        if (wanted.Count == 0) return false;
        var devices = service.GetAvailableInputDeviceInfos(refresh: true);
        return wanted.Any(item => MicrophoneFailure.ResolvePriorityDevice(item, devices) is not null);
    }
    private static void Open(AudioRecordingService service)
    {
        // The spool normalizes the whole microphone track when it is published.
        service.StartRecording(enableRecovery: false, normalize: false);
        if (!service.IsRecording) throw new InvalidOperationException(Loc.T("The microphone could not start. Check microphone access and your input device."));
    }
    internal async Task StartAsync(RecorderSpool spool, bool microphone, bool system)
    {
        _spool = spool;
        _timeline.Restart();
        _stopAt = null;
        _moveMicrophoneAt = _moveOutputAt = TimeSpan.Zero;
        _microphoneRefused = _outputRefused = null;
        _microphone.AudioLevelChanged += MicLevel;
        _system.AudioLevelChanged += SystemLevel;
        try { await _sources.StartAsync(microphone, system); }
        catch { Unsubscribe(); throw; }
        _microphoneSource.Begin(microphone, !_sources.MicrophoneFailed, _microphone.ActiveDeviceName, _microphoneInstead);
        _systemSource.Begin(system, !_sources.SystemFailed, _system.DeviceName, OutputInstead(_devices()));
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
        finally { Unsubscribe(); _ = Task.Run(() => ReleaseReplaced()); }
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
        _microphoneRefused = _outputRefused = null;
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
        var devices = _devices();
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
                return (_microphone.ActiveDeviceName, _microphoneInstead);
            });
        else MoveMicrophone(spool, devices.Microphones);

        if (_systemSource.Wanted && _system.IsInterrupted) Lost(_systemSource, "system");
        var chosen = devices.OutputId != _outputUsed;
        if (chosen) { _system.Choose(devices.OutputId); _outputUsed = devices.OutputId; _moveOutputAt = TimeSpan.Zero; _outputRefused = null; }
        var moved = _systemSource is { Wanted: true, Missing: false } && _timeline.Elapsed >= _moveOutputAt && _system.DeviceMoved;
        if (moved && _outputUsed is not null) MoveOutput(devices, chosen);
        else if (_systemSource.RetryDue(_timeline.Elapsed) || moved)
        {
            var reconnected = Retry(_systemSource, "system", () =>
            {
                if (_system.HasCaptureResources) _system.Reconnect();
                else
                {
                    var joinedAt = _timeline.Elapsed;
                    // First, so the track is in place also when the capture starts only at a later reconnect.
                    spool.AlignTrack(RecorderTrack.System, joinedAt);
                    _system.StartCapture(_outputUsed, joinedAt, offsetIsTaken: true);
                }
                return (_system.DeviceName, OutputInstead(devices));
            }, chosen);
            // The old output is still captured, but what is playing now is not.
            if (moved && !reconnected) Lost(_systemSource, "system");
        }
        // The choice may name the device that is used already.
        else if (chosen && _systemSource is { Wanted: true, Missing: false }) _systemSource.Switched(_system.DeviceName, OutputInstead(devices));
        UpdateSourceNotices();
    }
    // Only a device that is chosen now, or that is back, is worth leaving one that delivers.
    private void MoveMicrophone(RecorderSpool spool, IReadOnlyList<MicrophonePriorityItem> wanted)
    {
        if (_microphoneSource is not { Wanted: true, Missing: false }) return;
        var chosen = !wanted.SequenceEqual(_microphonesUsed);
        if (chosen) { _microphonesUsed = wanted; _moveMicrophoneAt = TimeSpan.Zero; _microphoneRefused = null; _microphoneMoves = true; }
        else if (_microphoneSource.Instead is not null && Connected(_microphone, wanted)) _microphoneMoves = true;
        if (!_microphoneMoves || _timeline.Elapsed < _moveMicrophoneAt) return;
        var current = _microphone;
        var next = NewMicrophone();
        try
        {
            var instead = SelectMicrophone(next, wanted);
            if (next.PreferredInputDevice is { } target && string.Equals(target.Id, current.ActiveDeviceId, StringComparison.OrdinalIgnoreCase))
            {
                _microphoneSource.Switched(current.ActiveDeviceName, instead);
                Release(next);
            }
            else
            {
                Open(next);
                // Both run now. The track goes on with the old one until the new one is heard; one that stays mute is not used.
                var lead = new List<float>(next.TakeRecordedSamples(out var leadEnd));
                for (var until = _timeline.Elapsed + FirstSound; lead.Count == 0; lead.AddRange(next.TakeRecordedSamples(out leadEnd)))
                {
                    if (_timeline.Elapsed >= until || _drainStop?.IsCancellationRequested == true) throw new TimeoutException("The microphone delivers nothing.");
                    Thread.Sleep(10);
                }
                // The new one takes over where the old one ended, so the track neither loses nor repeats anything.
                spool.Append(RecorderTrack.Microphone, current.TakeRecordedSamples(out var oldEnd));
                for (var until = _timeline.Elapsed + FirstSound; leadEnd < oldEnd && _timeline.Elapsed < until; lead.AddRange(next.TakeRecordedSamples(out leadEnd))) Thread.Sleep(5);
                // Leaving now would lose what the old one still hears.
                if (leadEnd < oldEnd) throw new TimeoutException("The microphone stopped delivering.");
                var rest = (int)Math.Clamp((leadEnd - oldEnd).TotalSeconds * RecorderSpool.SampleRate, 0, lead.Count);
                // An old one that had already gone quiet leaves a gap, which stays a gap. Shorter ones are only how late the sound comes in.
                var leadStart = leadEnd - TimeSpan.FromSeconds((double)rest / RecorderSpool.SampleRate);
                if (leadStart - oldEnd > Gap) spool.AlignTrack(RecorderTrack.Microphone, _timeline.Elapsed - (DateTime.UtcNow - leadStart));
                spool.Append(RecorderTrack.Microphone, lead.GetRange(lead.Count - rest, rest).ToArray());
                next.AudioLevelChanged += MicLevel;
                current.AudioLevelChanged -= MicLevel;
                _microphone = next;
                if (chosen || _microphoneRefused is not null) _microphoneSource.Switched(next.ActiveDeviceName, instead);
                else _microphoneSource.Resumed(next.ActiveDeviceName, instead);
                AppDiagnostics.Write("recorder.source.microphone.moved");
                Release(current);
            }
            _microphoneMoves = false; _microphoneRefused = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_microphoneRefused is null) AppDiagnostics.WriteFailure("recorder.source.microphone.move-failed", ex);
            if (!ReferenceEquals(_microphone, next)) Release(next);
            // One notice about the device is enough, and this one says more.
            _microphoneSource.Switched(current.ActiveDeviceName);
            _microphoneRefused = Refused(wanted.Count == 0 ? null : wanted[0].Name, current.ActiveDeviceName);
            _moveMicrophoneAt = _timeline.Elapsed + MoveAgain;
        }
    }
    // Closing a device can take a moment, and nothing waits for it.
    private void Release(AudioRecordingService service) => _ = Task.Run(() => ReleaseReplaced(service));
    // One that cannot be closed is tried again with every later move, stop and at the end.
    private void ReleaseReplaced(AudioRecordingService? service = null)
    {
        lock (_replaced)
        {
            if (service is not null) _replaced.Add(service);
            _replaced.RemoveAll(replaced =>
            {
                try { replaced.StopRecording(); replaced.Dispose(); return true; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.source.microphone.release-failed", ex); return false; }
            });
        }
    }
    private void MoveOutput(RecorderDevices devices, bool chosen)
    {
        try
        {
            _system.Reconnect();
            if (chosen || _outputRefused is not null) _systemSource.Switched(_system.DeviceName, OutputInstead(devices));
            else _systemSource.Resumed(_system.DeviceName, OutputInstead(devices));
            _outputRefused = null;
            AppDiagnostics.Write("recorder.source.system.moved");
        }
        // The old output is still captured.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_outputRefused is null) AppDiagnostics.WriteFailure("recorder.source.system.move-failed", ex);
            _systemSource.Switched(_system.DeviceName);
            _outputRefused = Refused(devices.OutputName, _system.DeviceName);
            _moveOutputAt = _timeline.Elapsed + MoveAgain;
        }
    }
    // The name of the chosen output while the one of Windows takes its place, empty when it has no name.
    private string? OutputInstead(RecorderDevices devices) => _system.UsesFallback ? devices.OutputName ?? "" : null;
    private static string Refused(string? wanted, string? used) => string.IsNullOrWhiteSpace(wanted) || string.IsNullOrWhiteSpace(used)
        ? Loc.T("The chosen device could not be opened. The recording goes on with the one before.")
        : Loc.T("“{0}” could not be opened. The recording goes on with {1}.", wanted, used);
    private void Lost(RecorderSourceMonitor source, string name)
    {
        if (source.Missing) return;
        source.Lost(_timeline.Elapsed);
        AppDiagnostics.Write($"recorder.source.{name}.lost");
    }
    private bool Retry(RecorderSourceMonitor source, string name, Func<(string? Device, string? InsteadOf)> start, bool chosen = false)
    {
        try
        {
            var (device, insteadOf) = start();
            if (chosen) source.Switched(device, insteadOf);
            else source.Resumed(device, insteadOf);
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
        _refused = string.Join(" ", new[] { _outputRefused, _microphoneRefused }.Where(text => text is not null));
        _microphoneStatus = new(_microphoneSource.Device, _microphoneSource.Missing, _microphoneSource.MovedTo is not null);
        _systemStatus = new(_systemSource.Device, _systemSource.Missing, _systemSource.MovedTo is not null);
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
        _microphone.AudioLevelChanged -= MicLevel;
        _system.AudioLevelChanged -= SystemLevel;
    }
    // Straight from the threads that capture, many times a second. Whoever draws comes and looks.
    private void MicLevel(object? sender, AudioLevelEventArgs value) => _micLevel.Report(value.PeakLevel);
    private void SystemLevel(float value) => _systemLevel.Report(value);
    public void Dispose()
    {
        _drainStop?.Cancel();
        Unsubscribe();
        _system.Dispose();
        _microphone.Dispose();
        ReleaseReplaced();
    }
}

/// <summary>The devices of a recording.</summary>
/// <param name="Microphones">The microphones, of which the first one that is connected is used, or none for the one of Windows.</param>
/// <param name="OutputId">The output whose sound is recorded, or null for the one of Windows.</param>
/// <param name="OutputName">What that output was called when it was chosen.</param>
internal sealed record RecorderDevices(IReadOnlyList<MicrophonePriorityItem> Microphones, string? OutputId, string? OutputName);

/// <summary>A source of the running recording.</summary>
/// <param name="Device">The device it uses, when known.</param>
/// <param name="Missing">Whether it does not deliver.</param>
/// <param name="Moved">Whether it moved to this device while the recording ran.</param>
internal sealed record RecorderSourceStatus(string? Device, bool Missing, bool Moved);
