using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>
/// The page with the recordings: what is recorded, and below it every recording and file with its text. The view exists as
/// long as the app, because recordings also run without the page. What it shows is only built when the user opens it.
/// </summary>
public sealed partial class RecorderView : UserControl
{
    private static readonly TimeSpan RecordingInterval = TimeSpan.FromMilliseconds(30), ShownInterval = TimeSpan.FromMilliseconds(60), HiddenInterval = TimeSpan.FromMilliseconds(500);
    private RecorderController? _recorder;
    private RecorderCaptureAdapter? _capture;
    private TimeSpan ActiveDuration => (_recorder?.Duration ?? TimeSpan.Zero)
        + (_recorder?.State == RecorderState.Recording ? _capture?.SegmentElapsed ?? TimeSpan.Zero : TimeSpan.Zero);
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private bool _presented;
    private long _shownSecond, _refreshedAt;
    private bool _automaticStop;
    // Set when the recorder stopped at its limit; its notice shows until the next recording starts.
    private bool _limitReached;
    // When a source of the running recording went missing, and whether the tray already said so.
    private long? _missingSince;
    private bool _missingAnnounced;
    // The name of the running recording. It can change until the recording is saved.
    private string _recordingTitle = "";
    private string? _savedPath;
    private RecorderPreferencesStore? _recorderPreferences;
    private RecorderPreferences _preferencesAtStart = new();
    internal bool NeedsSaveRetry => _recorder?.State == RecorderState.SaveFailed || _recorder?.State is (RecorderState.Recording or RecorderState.Paused) && _recorder.Error is not null;

    public RecorderView()
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch; VerticalContentAlignment = VerticalAlignment.Stretch;
        _timer = DispatcherQueue.CreateTimer();
        _timer.OnTick(async () =>
        {
            ShowLevels();
            // The rest of the page changes with the seconds, and about twice in one to notice anything else.
            var second = (long)ActiveDuration.TotalSeconds;
            if (second == _shownSecond && Environment.TickCount64 - _refreshedAt < HiddenInterval.TotalMilliseconds) return;
            _shownSecond = second; _refreshedAt = Environment.TickCount64;
            if (_recorder?.State != RecorderState.Recording) { FollowLevels(active: false, _recorder?.Busy == true); return; }
            Refresh();
            AnnounceMissingSource();
            if (_recorder.Busy || ActiveDuration < RecorderController.MaximumDuration || _automaticStop) return;
            _automaticStop = true;
            try { await _recorder.StopAtLimitAsync(ActiveDuration); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.auto-stop.failed", ex); }
            ReportLimitReached();
            Refresh();
        });
    }

    internal void Connect(LocalDictationSession session)
    {
        if (_recorder is not null) return;
        _recorderPreferences = session.RecorderPreferences;
        _recorderPreferences.Changed += OnRecorderPreferencesChanged;
        _folders = new(WinUIProfile.DataPath("recordings"), _recorderPreferences);
        _capture = session.CreateRecorderCapture();
        var unpublished = FindUnpublishedRecordings();
        _recorder = new(() => session.BeginRecording(_preferencesAtStart.SystemAudioEnabled), () => _spool = new RecorderSpool(SpoolDirectory, _startedByApi),
            async (spool, microphone, system) =>
            {
                await session.SilenceSpeechAsync();
                await _capture.StartAsync(spool, microphone, system);
            }, _capture.StopAsync, SaveRecordingAsync);
        _recorder.Changed += Refresh;
        ConnectTexts(session);
        ConnectFiles();
        session.MicrophonesChanged += FindMicrophone;
        // Another model can turn the service on this page into another one.
        session.Changed += () => DispatcherQueue.Enqueue(() => { if (_presented) RefreshCard(); });
        Refresh();
        if (unpublished.Count > 0) _ = PublishUnpublishedRecordingsAsync(unpublished);
    }

    // Track files of recordings in progress live beside the recordings, where the library does not list them.
    private static string SpoolDirectory => Path.Combine(WinUIProfile.DataPath("recordings"), "unsaved");
    private static IReadOnlyList<RecorderSpool> FindUnpublishedRecordings()
    {
        try { return RecorderSpool.FindUnpublished(SpoolDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { AppDiagnostics.WriteFailure("recorder.unsaved.find-failed", ex); return []; }
    }
    // A recording the app could not finish, because it ended or crashed, is still on disk; it is saved and transcribed like any other.
    private async Task PublishUnpublishedRecordingsAsync(IReadOnlyList<RecorderSpool> recordings)
    {
        var saved = new List<(string Path, bool AudioOnly)>();
        foreach (var recording in recordings)
        {
            try
            {
                // The app may have ended after publishing but before removing the track files; then only they go.
                if (recording.SampleCount > 0 && !await _folders!.IsPublishedAsync(recording))
                    saved.Add((await RecorderWavStore.SaveAsync(_folders.Default, recording, "recovered", _recorderPreferences?.Current.SeparateTracks == true), recording.AudioOnly));
                recording.Delete();
                AppDiagnostics.Write("recorder.unsaved.recovered");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                recording.Dispose();
                AppDiagnostics.WriteFailure("recorder.unsaved.recover-failed", ex);
            }
        }
        if (_presented) BeginLibraryRefresh();
        if (saved.Count == 0) return;
        // Which service would receive them, and so whether the user has to be asked, is only known once the models are.
        await _modelsKnown.Task;
        if (!_libraryClosing) foreach (var (path, audioOnly) in saved) TranscribeStopped(path, audioOnly);
    }
    // The limit is announced on screen and in the tray, because a meeting usually hides the window.
    private void ReportLimitReached()
    {
        // A stop that could not release a source keeps recording; its error says so instead.
        if (_recorder is null || _recorder.State is RecorderState.Recording or RecorderState.Paused) return;
        _limitReached = true;
        if (LimitNotice() is not { } notice) return;
        try { RecordingLimitReached?.Invoke(notice); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.limit.notice-failed", ex); }
    }
    // A meeting usually hides or minimizes the window, so a source that stays away is also announced in the tray, once per interruption.
    private void AnnounceMissingSource()
    {
        if (_recorder?.State != RecorderState.Recording || _capture?.Missing is not { } missing)
        {
            _missingSince = null;
            _missingAnnounced = false;
            return;
        }
        _missingSince ??= Environment.TickCount64;
        // Headphones that move the sound to the speakers are back within a second or two; that needs no notification.
        if (_missingAnnounced || _presented && XamlRoot?.IsHostVisible == true || Environment.TickCount64 - _missingSince < 4000) return;
        _missingAnnounced = true;
        try { RecordingSourceMissing?.Invoke(missing); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.source.notice-failed", ex); }
    }
    // Follows the state, so a save retried after the limit replaces the request to retry with the saved notice.
    private string? LimitNotice()
    {
        if (!_limitReached || _recorder is null) return null;
        var hours = (int)RecorderController.MaximumDuration.TotalHours;
        return _recorder.State switch
        {
            RecorderState.Recording or RecorderState.Paused or RecorderState.Saving => null,
            RecorderState.Saved => Loc.T("The recording reached the {0}-hour limit and was saved. Start a new recording to continue.", hours),
            // A new recording cannot start until this one is saved.
            RecorderState.SaveFailed => Loc.T("The recording reached the {0}-hour limit and stopped, but could not be saved. Retry the save under Recordings.", hours),
            _ => Loc.T("The recording reached the {0}-hour limit and stopped. Start a new recording to continue.", hours)
        };
    }
    /// <summary>The page was opened or left.</summary>
    internal void SetPresented(bool presented)
    {
        if (presented) Build();
        _presented = presented;
        if (!presented) { StopAudioPlayback(); _meter.Stop(); _session?.StopLivePart(); }
        Refresh();
        if (!presented) return;
        BeginLibraryRefresh();
        FindMicrophone();
        if (_session is { Recovery.Busy: false } session) _ = session.Recovery.RefreshAsync();
        _ = AskAboutServiceAsync();
    }

    internal void FocusEntry() => (_running ? _stop : _record)?.Focus(FocusState.Programmatic);

    internal bool IsRecording { get; private set; }
    internal bool CanToggleRecording { get; private set; }
    internal event Action? RecordingStateChanged;
    /// <summary>The sources of the running recording, for the tray while it lasts.</summary>
    internal (bool Microphone, bool SystemAudio) RecordingSources => (_preferencesAtStart.MicrophoneEnabled, _preferencesAtStart.SystemAudioEnabled);
    /// <summary>Raised after another app started a recording through the local API, with its sources.</summary>
    internal event Action<bool, bool>? ApiRecordingStarted;
    /// <summary>Raised after the recorder stopped at its limit, with the message to show.</summary>
    internal event Action<string>? RecordingLimitReached;
    /// <summary>Raised when a source of the running recording stays away while this page is not shown, with the message to show.</summary>
    internal event Action<string>? RecordingSourceMissing;

    // The tray's primary action, as in the macOS menu bar: starts with the saved sources or stops and saves.
    internal async Task<bool> ToggleRecordingAsync()
    {
        if (_recorder is null || _recorder.Busy || !CanToggleRecording) return false;
        try
        {
            if (_recorder.State is RecorderState.Recording or RecorderState.Paused) await StopAsync();
            else await StartRecordingAsync(_recorderPreferences?.Current ?? new RecorderPreferences());
            return _recorder.Error is null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.toggle.failed", ex); return false; }
        finally { Refresh(); }
    }
    private static readonly TimeSpan ExportLimit = TimeSpan.FromSeconds(10);

    /// <summary>Ends the work on texts and files. It does not wait for a recording, which may need another attempt to be saved.</summary>
    internal Task ShutdownFilesAsync()
    {
        _libraryClosing = true;
        IsEnabled = false;
        StopAudioPlayback();
        EndLiveText();
        _confirmation?.Hide();
        // A drive that does not answer must not keep the app open. The text itself stays in the app.
        return Task.WhenAll(ShutdownWatchAsync(), _queue.ShutdownAsync(), Task.WhenAny(_export, Task.Delay(ExportLimit)), _texts?.ShutdownAsync() ?? Task.CompletedTask);
    }

    internal async Task ShutdownAsync()
    {
        if (_recorder is null) return;
        await _recorder.ShutdownAsync();
        await ShutdownFilesAsync();
        _libraryCancellation?.Cancel();
        await Task.WhenAll(_libraryPending, _libraryMutation);
        if (_recorderPreferences is not null) _recorderPreferences.Changed -= OnRecorderPreferencesChanged;
        _timer.Stop(); _meter.Dispose(); _capture?.Dispose();
    }

    private void Refresh()
    {
        UpdateApiRecorderSession();
        var state = _recorder?.State ?? RecorderState.Ready;
        var busy = _recorder?.Busy == true;
        var active = state is RecorderState.Recording or RecorderState.Paused;
        if (state == RecorderState.Saved && _recorder is { Error: null, FilePath: { } saved } && _savedPath != saved)
        {
            _savedPath = saved;
            _recordingTitle = "";
            TranscribeStopped(saved, _startedByApi);
            if (_presented) BeginLibraryRefresh();
        }
        RefreshCard();
        var preferences = _recorderPreferences?.Current;
        var toggle = (active, _recorder is not null && !busy && (active || state != RecorderState.SaveFailed && preferences is { MicrophoneEnabled: true } or { SystemAudioEnabled: true }));
        if (toggle != (IsRecording, CanToggleRecording))
        {
            (IsRecording, CanToggleRecording) = toggle;
            RecordingStateChanged?.Invoke();
        }
        FollowLevels(active, busy);
    }

    // The levels move while the page is on the screen. Without it only the running recording needs a look from time to time.
    private void FollowLevels(bool active, bool busy)
    {
        // During a pause it only tells which device the recording goes on with.
        var listens = _presented && !busy && (!active || _recorder?.State == RecorderState.Paused) && _recorderPreferences?.Current.SystemAudioEnabled == true;
        // A minimized window keeps the timer, which finds out when it is back.
        if (listens && Seen) _meter.Start(_recorderPreferences!.Current.OutputDeviceId); else _meter.Stop();
        var interval = !Seen ? HiddenInterval : _recorder?.State == RecorderState.Recording ? RecordingInterval : ShownInterval;
        if (_timer.Interval != interval) _timer.Interval = interval;
        if (!listens && _recorder?.State != RecorderState.Recording) _timer.Stop();
        else if (!_timer.IsRunning) _timer.Start();
    }

    // The button on the page: starts, stops, or tries again to save.
    private async Task RunRecorderAsync()
    {
        if (_recorder is not { } recorder) return;
        try
        {
            if (recorder.State is RecorderState.Recording or RecorderState.Paused)
            {
                await StopAsync();
            }
            else if (recorder.State == RecorderState.SaveFailed) await recorder.RetrySaveAsync();
            else
            {
                await StartRecordingAsync(_recorderPreferences?.Current ?? new RecorderPreferences());
                Refresh();
                // The name is what the user has time for now.
                if (_running) _name?.Focus(FocusState.Programmatic);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.action.failed", ex); }
        finally { Refresh(); }
    }

    private bool _startedByApi;

    private async Task StartRecordingAsync(RecorderPreferences preferences, bool startedByApi = false)
    {
        if (_recorder is null) throw new InvalidOperationException("The recorder is unavailable.");
        // A new UI recording must not overwrite the previous API session's polling result.
        if (_apiRecorderSession is { Started: true }) _apiRecorderSession = null;
        _recordingTitle = "";
        _name?.Text = "";
        _limitReached = false;
        _startedByApi = startedByApi;
        _preferencesAtStart = preferences;
        _capture?.BeginSession();
        await _recorder.StartAsync(preferences.MicrophoneEnabled, preferences.SystemAudioEnabled);
        _automaticStop = false;
        FollowLevels(active: true, busy: false);
        // The recording already runs; the answer only decides about its text.
        if (!startedByApi) _ = AskAboutServiceAsync(starting: true);
    }

    private async Task StopAsync()
    {
        if (_recorder is null) return;
        // What had the focus goes away with the recording. Until there is something to press again the page keeps it, or it would
        // jump into the list.
        var focused = _built && Look.HasFocus(_sessionRow);
        if (focused) { IsTabStop = true; Focus(FocusState.Programmatic); }
        try { await _recorder.StopAndSaveAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.save.failed", ex); }
        Refresh();
        if (!focused) return;
        if (FocusState != FocusState.Unfocused) FocusEntry();
        IsTabStop = false;
    }

    private async Task PauseOrResumeAsync()
    {
        if (_recorder is null || _recorder.Busy) return;
        try
        {
            if (_recorder.State == RecorderState.Recording) await _recorder.PauseAsync();
            else if (_recorder.State == RecorderState.Paused) await _recorder.ResumeAsync();
            if (_recorder.State == RecorderState.Paused && _recorder.Duration >= RecorderController.MaximumDuration)
            { _automaticStop = true; await StopAsync(); ReportLimitReached(); }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.pause.failed", ex); }
        finally { Refresh(); }
    }

    partial void ReportApiFailure(string stage, Exception error) => AppDiagnostics.WriteFailure(stage, error);
    partial void ReportApiRecordingStarted(bool microphone, bool systemAudio)
    {
        AppDiagnostics.Write("recorder.api.started");
        ApiRecordingStarted?.Invoke(microphone, systemAudio);
    }
    private void OnRecorderPreferencesChanged()
    {
        if (DispatcherQueue.HasThreadAccess) Refresh();
        else DispatcherQueue.Enqueue(Refresh);
    }
}
