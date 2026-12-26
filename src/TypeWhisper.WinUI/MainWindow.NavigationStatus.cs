using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What the sidebar of the settings window says: whether dictation works, and how things stand on some of its pages.
public sealed partial class MainWindow
{
    // Asking Windows for the microphones takes a moment and can wait for a recording that starts, so it happens in the
    // background and the last answer is shown.
    private sealed record MicrophoneState(bool Blocked, string? Name);

    private MicrophoneState _microphone = new(false, "");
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

    // Several things change at once, and a download reports many times a second. The sidebar draws the outcome once.
    private void QueueNavigationStatus()
    {
        if (!ShowsStatus || Interlocked.Exchange(ref _navigationStatusQueued, 1) == 1) return;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _navigationStatusQueued = 0;
            ShowNavigationStatus();
        })) _navigationStatusQueued = 0;
    }

    private void LookForMicrophone()
    {
        if (!ShowsStatus) return;
        _ = Task.Run(() =>
        {
            try { _microphone = new(SetupWizard.MicrophoneAccessBlocked, _dictation.ActiveMicrophone?.Name); }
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
            Recording = phase == DictationPhase.Recording, Writing = phase == DictationPhase.Processing, Busy = busy, Installing = setup is not null,
            MicrophoneBlocked = microphone.Blocked, HasMicrophone = microphone.Name is not null,
            // The model can be loaded before startup has read the shortcut, and then nothing starts a dictation yet.
            ModelReady = _dictationStarted && DictationFacts.HasModel(ready, LocalDictationSession.TranscriptionSelectionLocked,
                ready ? null : NextWorkflow()?.Snapshot.TranscriptionModel), HasShortcut = shortcut.Length > 0, Paused = DictationHotkeysPaused
        };
        var updates = _dictation.Packages.Updates.Available.Count;
        _readiness = new(facts.Readiness, shortcut, facts.Readiness == DictationReadiness.Installing ? SetupWizard.InstallationText(setup!) : "", setup?.Progress);
#if DEBUG
        // Opt-in visual fixture: shows a state without a model or a microphone.
        if (WinUIProfile.IsTestProfile && Enum.TryParse<DictationReadiness>(Environment.GetEnvironmentVariable("TYPEWHISPER_WINUI_READINESS_FIXTURE"), out var shown))
            _readiness = new(shown, "Ctrl+Shift+Space");
#endif
        if (_liveOverlay is { Resting: true } waiting) waiting.RestingText = ReadinessTexts.Waiting(_readiness.State, _dictation.LoadsModel);
        _history?.ShowReadiness(_readiness);
        RefreshFlyoutStatus();
        _settingsWindow?.ShowStatus(new(
            _readiness,
            ready ? (_dictation.ActiveModelName, false) : setup is not null || busy ? (Loc.T("Getting ready…"), false) : (Loc.T("Not ready"), true),
            shortcut.Length == 0 ? _dictationStarted ? Loc.T("Not set") : "" : ShortcutKeys.Display(shortcut, ShortcutKeys.LayoutCharacter),
            microphone.Blocked ? (Loc.T("Blocked"), true) : microphone.Name is null ? (Loc.T("Not connected"), true)
                : (_dictation.SelectedMicrophoneId == "default" ? Loc.T("System default") : microphone.Name, false),
            updates == 0 ? "" : updates == 1 ? Loc.T("{0} update", updates) : Loc.T("{0} updates", updates),
            PremiumView.Access.Current.Any ? Loc.T("Active") : "",
            ApplicationUpdates.Offer is { IsDowngrade: false } ? Loc.T("Update available") : ""));
    }

    private static string[] Shortcuts(string value) => value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    // The button in the title bar starts and stops a dictation like the shortcut, or does what is missing.
    private async void PressDictationButton(DictationReadiness state)
    {
        try
        {
            if (state is not (DictationReadiness.Ready or DictationReadiness.Recording)) { TakeMissingStep(state); return; }
            // The text appears in the history, so that page comes first. An open question about changes keeps the other one.
            if (state == DictationReadiness.Ready)
            {
                if (_settingsWindow is not { } window || !await window.TryShowCategoryAsync("Home")) return;
                _history?.ShowEntries();
            }
            if (!_closing && _dictationInput is { } input) await input.SubmitAsync(DictationInputAction.Toggle);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("dictation.button.failed", ex); }
    }

    // Does exactly what is missing.
    private async void TakeMissingStep(DictationReadiness missing)
    {
        switch (missing)
        {
            case DictationReadiness.MicrophoneBlocked:
                await global::Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:privacy-microphone"));
                break;
            case DictationReadiness.NoMicrophone: _settingsWindow?.ShowSetting("Audio", "SelectedMicrophoneDevice"); break;
            case DictationReadiness.NoShortcut: _settingsWindow?.ShowSetting("Shortcuts", "MainDictationHotkeys"); break;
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
