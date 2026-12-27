using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class RecorderView : UserControl
{
    private RecorderController? _recorder;
    private readonly HandCursorButton _audioSourceHelp = SettingsHelp.Button(Loc.T("Audio source"), Loc.T("Choose a source, then start your session. Up to 5 hours per recording."));
    private string? _audioSourceHelpText;
    private RecorderCaptureAdapter? _capture;
    private TimeSpan ActiveDuration => (_recorder?.Duration ?? TimeSpan.Zero)
        + (_recorder?.State == RecorderState.Recording ? _capture?.SegmentElapsed ?? TimeSpan.Zero : TimeSpan.Zero);
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private bool _initialized;
    private bool _presented;
    private bool _automaticStop;
    // Set when the recorder stopped at its limit; its notice shows until the next recording starts.
    private bool _limitReached;
    // When a source of the running recording went missing, and whether the tray already said so.
    private long? _missingSince;
    private bool _missingAnnounced;
    private string _recordingTitle = "";
    private bool _recordingDeleted;
    private RecorderPreferencesStore? _recorderPreferences;
    private RecorderPreferences _preferencesAtStart = new();
    private readonly TextBlock _sentence = SentenceBlock.Create("OnStageBrush");
    private readonly StageWave _wave = new();
    private readonly Border _mark = new() { Width = 14, Height = 14, Background = Look.Brush("RecordBrush"), VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _action = new() { Foreground = Look.Brush("OnStageButtonBrush"), VerticalAlignment = VerticalAlignment.Center };
    internal string SessionTitle { get; set; } = "";
    internal bool NeedsSaveRetry => _recorder?.State == RecorderState.SaveFailed || _recorder?.State is (RecorderState.Recording or RecorderState.Paused) && _recorder.Error is not null;

    public RecorderView()
    {
        InitializeComponent();
        OngoingWorkBar.KeepClear(LibraryPlaybackPanel, ContextActionsFooter);
        RecordingName.Header = Loc.T("Recording name (optional)");
        RecordingName.PlaceholderText = Loc.T("Untitled recording");
        AutomationProperties.SetName(RecordingName, Loc.T("Recording name"));
        LibraryStatus.Text = Loc.T("Saved recordings");
        LibraryRefreshButton.Content = Loc.T("Refresh");
        LibraryStopPlaybackButton.Content = Loc.T("Stop playback");
        LibraryQueueButton.Content = Loc.T("Transcribe · T");
        LibraryCopyButton.Content = Loc.T("Copy text · C");
        LibraryFolderButton.Content = Loc.T("Folder · F");
        LibraryDeleteButton.Content = Loc.T("Delete · Del");
        AutomationProperties.SetName(PauseButton, Loc.T("Pause or resume this recording"));
        AutomationProperties.SetName(LibraryPauseButton, Loc.T("Pause or resume this recording"));
        EntryActionMenu.Attach(this, () => EntryActionMenu.FromButtons(_libraryOpen ? ContextActionsFooter : SessionActions));
        ((TypeWhisperGlyph)_audioSourceHelp.Content).Foreground = Look.Brush("OnStageBrush");
        AudioSourceHelp.Child = _audioSourceHelp;
        SentenceHost.Child = _sentence; SentenceHost.Tag = SettingsPlaces.RecorderSources;
        // The search can lead to a setting while the list of recordings is open.
        RecordingContent.Tag = (Action)(() => { if (_libraryOpen) ShowLibrary(false); });
        WaveHost.Child = _wave;
        Stage.BorderThickness = new Thickness(Look.HighContrast ? 1 : 0);
        PrimaryButton.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { _mark, _action } };
        ToolTipService.SetToolTip(PrimaryButton, Loc.T("Enter"));
        RecorderTabs.SetItems([new("record", Loc.T("Record")), new("recordings", Loc.T("Recordings"))], "record");
        RecorderTabs.SelectionChanged += id => ShowLibrary(id == "recordings");
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.OnTick(async () =>
        {
            Refresh();
            AnnounceMissingSource();
            if (_recorder?.State == RecorderState.Recording && _presented) _wave.Add(Math.Min(1, _capture?.Level ?? 0));
            if (_recorder?.State == RecorderState.Recording && !_recorder.Busy && ActiveDuration >= RecorderController.MaximumDuration && !_automaticStop)
            {
                _automaticStop = true; _timer.Stop();
                try { await _recorder.StopAtLimitAsync(ActiveDuration); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.auto-stop.failed", ex); }
                ReportLimitReached();
                Refresh();
            }
        });
        _initialized = true;
        Refresh();
    }
    internal void Connect(LocalDictationSession session)
    {
        if (_recorder is not null) return;
        _recorderPreferences = session.RecorderPreferences;
        _recorderPreferences.Changed += OnRecorderPreferencesChanged;
        _capture = session.CreateRecorderCapture();
        var unpublished = FindUnpublishedRecordings();
        _recorder = new(session.ReserveRecording, () => new RecorderSpool(SpoolDirectory),
            (spool, microphone, system) => _capture.StartAsync(spool, microphone, system, _preferencesAtStart.OutputDeviceId), _capture.StopAsync,
            spool => RecorderWavStore.SaveAsync(WinUIProfile.DataPath("recordings"), spool, _recordingTitle));
        _recorder.Changed += Refresh;
        ConnectTexts(session);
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
    // A recording the app could not finish, because it ended or crashed, is still on disk; it is saved like any other.
    private async Task PublishUnpublishedRecordingsAsync(IReadOnlyList<RecorderSpool> recordings)
    {
        foreach (var recording in recordings)
        {
            try
            {
                // The app may have ended after publishing but before removing the track files; then only they go.
                var library = WinUIProfile.DataPath("recordings");
                if (recording.SampleCount > 0 && !RecorderWavStore.IsPublished(library, recording))
                    await RecorderWavStore.SaveAsync(library, recording, "recovered");
                recording.Delete();
                AppDiagnostics.Write("recorder.unsaved.recovered");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                recording.Dispose();
                AppDiagnostics.WriteFailure("recorder.unsaved.recover-failed", ex);
            }
        }
        if (_libraryOpen && _presented) BeginLibraryRefresh();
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
            RecorderState.SaveFailed => Loc.T("The recording reached the {0}-hour limit and stopped, but could not be saved. Retry the save in Recorder.", hours),
            _ => Loc.T("The recording reached the {0}-hour limit and stopped. Start a new recording to continue.", hours)
        };
    }
    // Settings render the saved recorder defaults below the session controls, as on macOS.
    internal StackPanel DefaultsPanel => RecorderDefaults;
    internal void SetPresented(bool presented) { _presented = presented; if (!presented) StopAudioPlayback(); Refresh(); if (presented) { if (_libraryOpen) BeginLibraryRefresh(); _ = AskAboutServiceAsync(); } }
    internal void FocusEntry() { if (_libraryOpen) LibraryEntries.Focus(FocusState.Programmatic); else PrimaryButton.Focus(FocusState.Programmatic); }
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
    internal async Task ShutdownAsync()
    {
        if (_recorder is null) return;
        await _recorder.ShutdownAsync();
        await ShutdownLibraryAsync();
        if (_texts is not null) await _texts.ShutdownAsync();
        if (_recorderPreferences is not null) _recorderPreferences.Changed -= OnRecorderPreferencesChanged;
        _timer.Stop(); _capture?.Dispose();
    }
    private void Refresh()
    {
        if (!_initialized) return;
        UpdateApiRecorderSession();
        var state = _recorder?.State ?? RecorderState.Ready;
        var busy = _recorder?.Busy == true;
        var active = state is RecorderState.Recording or RecorderState.Paused;
        var saved = state == RecorderState.Saved && _recorder?.Error is null;
        if (saved && _librarySavedPath != _recorder?.FilePath)
        {
            _librarySavedPath = _recorder?.FilePath;
            _selectRecordingPath = _librarySavedPath;
            ShowLibrary(true);
            if (_librarySavedPath is { } stopped) TranscribeStopped(stopped);
        }
        RecorderStatus.Text = _recorder?.Error ?? (state == RecorderState.Ready && _recordingDeleted ? Loc.T("Recording deleted") : state switch
        {
            RecorderState.Recording => Loc.T("Recording"), RecorderState.Paused => Loc.T("Paused · sources stopped"), RecorderState.Saving => Loc.T("Saving recording…"),
            RecorderState.SaveFailed => Loc.T("Could not save. Audio is retained for retry."), RecorderState.Saved => Loc.T("Recording saved"), _ => Loc.T("Ready to record")
        });
        RecorderDuration.Text = (active ? ActiveDuration : _recorder?.Duration ?? TimeSpan.Zero).ToString(@"hh\:mm\:ss");
        var idle = !busy && !active && state != RecorderState.SaveFailed;
        var selectedPreferences = idle ? _recorderPreferences?.Current : _preferencesAtStart;
        var (microphone, system) = (selectedPreferences?.MicrophoneEnabled ?? true, selectedPreferences?.SystemAudioEnabled ?? false);
        SentenceBlock.Show(_sentence, PageSentences.Recording(microphone, system), _ => idle, (link, _) => ChooseSources(link), "OnStageBrush");
        var sourceHelp = selectedPreferences?.OutputDeviceId is null
            ? Loc.T("Choose a source, then start your session. Up to 5 hours per recording · default system output.")
            : Loc.T("Choose a source, then start your session. Up to 5 hours per recording · selected system output (Recorder settings).");
        if (_audioSourceHelpText != sourceHelp)
        {
            _audioSourceHelpText = sourceHelp;
            SettingsHelp.Update(_audioSourceHelp, sourceHelp);
        }
        var remaining = RecorderController.MaximumDuration - ActiveDuration;
        var limitWarning = active && remaining <= RecorderController.LimitWarning
            ? Loc.T("This recording stops and is saved automatically in {0} min, at the {1}-hour limit.",
                Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes)), (int)RecorderController.MaximumDuration.TotalHours)
            : null;
        var sessionHint = _recorderPreferences?.Error ?? string.Join(" ", new[] { limitWarning ?? LimitNotice(), _capture?.Warning }
            .Where(message => !string.IsNullOrWhiteSpace(message)));
        SessionHint.Text = sessionHint;
        SessionHint.Visibility = string.IsNullOrEmpty(SessionHint.Text) ? Visibility.Collapsed : Visibility.Visible;
        RecordingName.IsEnabled = idle;
        _action.Text = active ? Loc.T("Stop and save") : state == RecorderState.SaveFailed ? Loc.T("Retry save") : Loc.T("Start recording");
        AutomationProperties.SetName(PrimaryButton, _action.Text);
        // A dot to record, a square to stop.
        _mark.CornerRadius = new CornerRadius(active ? 2 : 7);
        _mark.Visibility = state == RecorderState.SaveFailed ? Visibility.Collapsed : Visibility.Visible;
        PrimaryButton.IsEnabled = LibraryPrimaryButton.IsEnabled = _recorder is not null && !busy && (active || state == RecorderState.SaveFailed || microphone || system);
        LibraryPrimaryButton.Content = state == RecorderState.SaveFailed ? Loc.T("Retry save · Enter") : Loc.T("Stop and save · Enter");
        LibraryPrimaryButton.Visibility = active || state == RecorderState.SaveFailed ? Visibility.Visible : Visibility.Collapsed;
        _wave.Running = active;
        LibraryRecordingStatus.Visibility = _libraryOpen && (active || busy || state == RecorderState.SaveFailed) ? Visibility.Visible : Visibility.Collapsed;
        LibraryRecordingStatus.Text = $"{RecorderStatus.Text} · {RecorderDuration.Text}";
        PauseButton.Visibility = LibraryPauseButton.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        PauseButton.Content = LibraryPauseButton.Content = state == RecorderState.Paused ? Loc.T("Resume") : Loc.T("Pause");
        PauseButton.IsEnabled = LibraryPauseButton.IsEnabled = active && !busy && !_automaticStop;
        if (saved) { RecorderStatus.Text = Loc.T("Ready for a new recording"); RecorderDuration.Text = "00:00:00"; }
        RefreshLibraryActions();
        var toggle = (active, _recorder is not null && !busy && (active || state != RecorderState.SaveFailed
            && (microphone || system)));
        if (toggle != (IsRecording, CanToggleRecording))
        {
            (IsRecording, CanToggleRecording) = toggle;
            RecordingStateChanged?.Invoke();
        }
    }
    private async void Primary_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is null) return;
        var button = _libraryOpen ? LibraryPrimaryButton : PrimaryButton;
        using var focus = new FocusReturn(button);
        if (_libraryOpen && _recorder.State is not (RecorderState.Recording or RecorderState.Paused or RecorderState.SaveFailed)) return;
        try
        {
            if (_recorder.State is RecorderState.Recording or RecorderState.Paused) { await StopAsync(); return; }
            if (_recorder.State == RecorderState.SaveFailed) await _recorder.RetrySaveAsync();
            else
            {
                await StartRecordingAsync(_recorderPreferences?.Current ?? new RecorderPreferences());
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.action.failed", ex); }
        finally
        {
            Refresh();
            focus.Return();
        }
    }
    private async Task StartRecordingAsync(RecorderPreferences preferences)
    {
        if (_recorder is null) throw new InvalidOperationException("The recorder is unavailable.");
        // A new UI recording must not overwrite the previous API session's polling result.
        if (_apiRecorderSession is { Started: true }) _apiRecorderSession = null;
        _recordingTitle = RecorderWavStore.NormalizeTitle(SessionTitle);
        _recordingDeleted = false;
        _limitReached = false;
        _preferencesAtStart = preferences;
        _capture?.BeginSession();
        await _recorder.StartAsync(preferences.MicrophoneEnabled, preferences.SystemAudioEnabled);
        _automaticStop = false; _timer.Start();
        // The recording already runs; the answer only decides about its text.
        _ = AskAboutServiceAsync(starting: true);
    }
    private async Task StopAsync()
    {
        if (_recorder is null) return;
        _timer.Stop();
        try { await _recorder.StopAndSaveAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.save.failed", ex); }
        Refresh();
    }
    partial void ReportApiFailure(string stage, Exception error) => AppDiagnostics.WriteFailure(stage, error);
    partial void ReportApiRecordingStarted(bool microphone, bool systemAudio)
    {
        AppDiagnostics.Write("recorder.api.started");
        ApiRecordingStarted?.Invoke(microphone, systemAudio);
    }
    private void RecordingName_Changed(object sender, TextChangedEventArgs e) => SessionTitle = RecordingName.Text;
    // The choice is kept for the next recordings.
    private void ChooseSources(Microsoft.UI.Xaml.Documents.Hyperlink link)
    {
        if (_recorderPreferences is not { } preferences) return;
        var picker = new ChoicePicker();
        picker.Configure(Loc.T("Audio source"), "microphone", Loc.T("Audio source"));
        picker.SetOptions([
            new("microphone", Loc.T("Microphone"), Loc.T("Only what you say")),
            new("system", Loc.T("System audio"), Loc.T("What you hear, for example a video")),
            new("both", Loc.T("Both"), Loc.T("For example an online meeting"))
        ], (preferences.Current.MicrophoneEnabled, preferences.Current.SystemAudioEnabled) switch { (true, true) => "both", (true, false) => "microphone", (false, true) => "system", _ => "" });
        picker.SelectionChanged += id =>
        {
            preferences.Save(preferences.Current with { MicrophoneEnabled = id != "system", SystemAudioEnabled = id != "microphone" });
            Refresh();
        };
        picker.OpenAt(_sentence, SentenceBlock.Below(link), link.FocusState == FocusState.Keyboard);
    }
    private void OnRecorderPreferencesChanged()
    {
        if (DispatcherQueue.HasThreadAccess) Refresh();
        else DispatcherQueue.Enqueue(Refresh);
    }
    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_recorder is null || _recorder.Busy) return;
        using var focus = new FocusReturn((Control)sender);
        try
        {
            if (_recorder.State == RecorderState.Recording) await _recorder.PauseAsync();
            else if (_recorder.State == RecorderState.Paused) await _recorder.ResumeAsync();
            if (_recorder.State == RecorderState.Paused && _recorder.Duration >= RecorderController.MaximumDuration)
            { _automaticStop = true; await StopAsync(); ReportLimitReached(); }
            else if (_recorder.State == RecorderState.Recording) _timer.Start();
            else _timer.Stop();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { AppDiagnostics.WriteFailure("recorder.pause.failed", ex); }
        finally { Refresh(); focus.Return(); }
    }
}
