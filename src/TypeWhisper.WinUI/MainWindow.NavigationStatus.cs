using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What the large window says about how things stand: whether dictation works, and what needs a look on its pages.
public sealed partial class MainWindow
{
    // Asking Windows for the microphones takes a moment and can wait for a recording that starts, so it happens in the
    // background and the last answer is shown.
    private sealed record MicrophoneState(bool Blocked, string? Name);

    private MicrophoneState _microphone = new(false, "");
    private readonly Lock _microphoneLock = new();
    private int _microphoneAsked, _microphoneAnswered;
    private int _navigationStatusQueued;
    private bool _dictationStarted;
    private ReadinessView? _readiness;

    private void InitializeNavigationStatus()
    {
        _dictation.Changed += QueueNavigationStatus;
        _dictation.Models.Changed += QueueNavigationStatus;
        _dictation.RegistryModelDownload.Changed += QueueNavigationStatus;
        _dictation.Packages.Updates.Changed += QueueNavigationStatus;
        _dictation.MicrophonesChanged += LookForMicrophone;
        _dictation.AudioSettingsChanged += LookForMicrophone;
        SetupInstallation.LatestChanged += QueueNavigationStatus;
        PremiumView.Access.Changed += QueueNavigationStatus;
        ApplicationUpdates.Changed += QueueNavigationStatus;
        TrayActionsChanged += QueueNavigationStatus;
    }

    private bool ShowsStatus => _settingsWindow is not null || _flyout?.IsOpen == true || OverlayPreferences.Visibility == OverlayVisibility.Always;

    private void DictationStarted()
    {
        _dictationStarted = true;
        LookForMicrophone();
    }

    // Several things change at once, and a download reports many times a second. The window draws the outcome once.
    private void QueueNavigationStatus()
    {
        if (!ShowsStatus || Interlocked.Exchange(ref _navigationStatusQueued, 1) == 1) return;
        if (!DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _navigationStatusQueued = 0;
            ShowNavigationStatus();
        })) _navigationStatusQueued = 0;
    }

    private void LookForMicrophone()
    {
        if (!ShowsStatus) return;
        var turn = Interlocked.Increment(ref _microphoneAsked);
        _ = Task.Run(() =>
        {
            try
            {
                var found = new MicrophoneState(SetupWizard.MicrophoneAccessBlocked, _dictation.ActiveMicrophone?.Name);
                lock (_microphoneLock)
                {
                    // Windows can answer an earlier question last.
                    if (turn < _microphoneAnswered) return;
                    (_microphoneAnswered, _microphone) = (turn, found);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("navigation.microphone.failed", ex); return; }
            QueueNavigationStatus();
        });
    }

    private void ShowNavigationStatus()
    {
        if (!ShowsStatus || _closing) return;
        var phase = _dictation.OverlayState.Phase;
        var ready = _dictation.IsReady;
        var setup = SetupInstallation.Latest is { Running: true } running ? running : null;
        var microphone = _microphone;
        var busy = !_dictationStarted || phase is DictationPhase.LoadingModel or DictationPhase.Configuring;
        var main = _dictationHotkey?.Value ?? "";
        var shortcut = Shortcuts(main).Concat(_recordingShortcuts.Values.SelectMany(entry => Shortcuts(entry.Registration.Value))).FirstOrDefault() ?? "";
        var facts = new DictationFacts
        {
            Recording = phase == DictationPhase.Recording, Writing = phase == DictationPhase.Processing, Busy = busy, Changing = phase == DictationPhase.Configuring, Installing = setup is not null,
            MicrophoneBlocked = microphone.Blocked, HasMicrophone = microphone.Name is not null,
            // The model can be loaded before startup has read the shortcut, and then nothing starts a dictation yet.
            ModelReady = _dictationStarted && DictationFacts.HasModel(ready, LocalDictationSession.TranscriptionSelectionLocked,
                ready ? null : NextWorkflow()?.Snapshot.TranscriptionModel), HasShortcut = shortcut.Length > 0,
            ShortcutRefused = _shortcutProblems.Blocking is not null, Paused = DictationHotkeysPaused
        };
        _readiness = new(facts.Readiness, shortcut, facts.Readiness switch
        {
            DictationReadiness.Installing => SetupWizard.InstallationText(setup!),
            DictationReadiness.ShortcutUnavailable => _shortcutProblems.Blocking!.Reason,
            // Dictation worked until now, so it says what it waits for.
            DictationReadiness.Starting when facts.Changing && facts.ModelReady => _dictation.Status,
            _ => ""
        }, setup?.Progress);
#if DEBUG
        // Opt-in visual fixture: shows a state without a model or a microphone.
        if (WinUIProfile.IsTestProfile && Enum.TryParse<DictationReadiness>(Environment.GetEnvironmentVariable("TYPEWHISPER_WINUI_READINESS_FIXTURE"), out var shown))
            _readiness = new(shown, "Ctrl+Shift+Space");
#endif
        if (_liveOverlay is { Resting: true } waiting) waiting.RestingText = ReadinessTexts.Waiting(_readiness.State, _dictation.LoadsModel);
        _history?.ShowReadiness(_readiness);
        RefreshFlyoutStatus();
        _settingsWindow?.ShowStatus(new(_readiness, facts, main, _shortcutProblems.ForStart(facts.HasShortcut), microphone.Name, Notices()));
    }

    private static string[] Shortcuts(string value) => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // Does exactly what is missing.
    private async void TakeMissingStep(DictationReadiness missing)
    {
        switch (missing)
        {
            case DictationReadiness.MicrophoneBlocked:
                await global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-microphone"));
                break;
            case DictationReadiness.NoMicrophone: _settingsWindow?.ShowSetting(SettingsPlaces.Start, "SelectedMicrophoneDevice"); break;
            case DictationReadiness.NoShortcut: _settingsWindow?.ShowSetting(SettingsPlaces.Start, "MainDictationHotkeys"); break;
            case DictationReadiness.ShortcutUnavailable when _shortcutProblems.Blocking is { Key: not GlobalShortcuts.MainDictation } other: _settingsWindow?.ShowSetting("Shortcuts", other.Key); break;
            case DictationReadiness.ShortcutUnavailable: _settingsWindow?.ShowSetting(SettingsPlaces.Start, "MainDictationHotkeys"); break;
            case DictationReadiness.Paused: ToggleDictationHotkeyPause(); break;
            case DictationReadiness.NoSpeechRecognition:
                // A cloud service that lacks its key gets it on its own page. Everything else is what setup does anyway.
                var chosen = _dictation.DictationProviders.FirstOrDefault(item => item.Id == _dictation.ActiveProviderId);
                if (chosen is { Cloud: true, Enabled: true, Configured: false }) OpenProviderSettings(chosen.PluginId);
                else _settingsWindow?.ShowSetup(step: SetupState.Engine);
                break;
        }
    }
}
