using Microsoft.UI.Windowing;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

// The small window of the tray icon, and what its parts do.
public sealed partial class MainWindow
{
    private FlyoutWindow? _flyout;
    private readonly FlyoutToggle _flyoutToggle = new();
    // The app that was in front before the window opened: texts go there, and the focus goes back there.
    private PasteTarget? _flyoutTarget;
    private SpokenLanguageEditor? _flyoutLanguage;
    // Chosen in the small window for the next dictation, however that starts.
    private string? _nextWorkflowId;
    private Func<double, ScreenRect>? _flyoutPlace;

    /// <summary>Where the tray icon is, or null when Windows does not say.</summary>
    internal Func<ScreenRect?> TrayIconBounds { get; set; } = () => null;

    internal Action? ExitRequested { get; set; }

    /// <summary>The mouse went down on the tray icon; the click follows when it goes up.</summary>
    internal void TrayIconPressed() => _flyoutToggle.Pressed(_flyout?.IsOpen == true, Environment.TickCount64);

    /// <summary>A click or Enter on the tray icon opens the small window, and the next one closes it.</summary>
    internal void ToggleFlyoutFromTray()
    {
        var opens = _flyoutToggle.Opens(Environment.TickCount64);
        if (_flyout?.IsOpen == true) { CloseFlyout(); return; }
        // The dictation view stands at the same place and must not lose the app the text goes to.
        if (ShowsStage && _dictation.IsRecording) return;
        if (!opens) return;
        var icon = TrayIconBounds();
        var area = icon is { } bounds ? DisplayArea.GetFromPoint(new(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2), DisplayAreaFallback.Nearest)
            : ResolveInvocationDisplayArea();
        OpenFlyout(_foregroundHistory.LastTarget, area);
    }

    private void ToggleFlyout(PasteTarget? target)
    {
        if (_flyout?.IsOpen == true) CloseFlyout();
        else OpenFlyout(target, ResolveInvocationDisplayArea());
    }

    /// <summary>A start by hand opens the small window. News about this version still opens beside it.</summary>
    internal void OpenFlyoutAtStart() => OpenFlyout(_foregroundHistory.LastTarget, ResolveInvocationDisplayArea(), keepNews: true);

    private void OpenFlyout(PasteTarget? target, DisplayArea area, string? message = null, bool keepNews = false)
    {
        if (_closing || _profileRestoreClosing) return;
        if (!keepNews) SuppressStartupWhatsNewForNavigation();
        var flyout = _flyout ??= CreateFlyout();
        _flyoutTarget = target;
        _flyoutStartupRead = null;
        _stage?.Hide();
        _flyoutPlace = scale => PlaceAtIcon(area, FlyoutWindow.LogicalWidth, FlyoutWindow.LogicalHeight, scale);
        // What is known shows at once. The microphones are asked for in the background.
        _flyoutLanguage!.Refresh();
        ShowNextWorkflow();
        ShowFlyoutMicrophones(null);
        flyout.Open(_flyoutPlace, message ?? FlyoutNotice());
        ShowNavigationStatus();
        LookForMicrophone();
        ListFlyoutMicrophones();
    }

    private void CloseFlyout()
    {
        _flyout?.Hide();
        ReturnFocus();
        FlyoutLeft();
    }

    // The dictation view takes the place back while a dictation runs.
    private void FlyoutLeft() { if (ShowsStage && _dictation.IsRecording) UpdateLiveDictation(); }

    private void ReturnFocus()
    {
        if (_flyoutTarget is { IsCurrent: true } target) NativeMethods.SetForegroundWindow(target.Window);
    }

    private ScreenRect PlaceAtIcon(DisplayArea area, double width, double height, double scale) => FlyoutPlacement.Place(
        new(area.OuterBounds.X, area.OuterBounds.Y, area.OuterBounds.Width, area.OuterBounds.Height),
        new(area.WorkArea.X, area.WorkArea.Y, area.WorkArea.Width, area.WorkArea.Height), TrayIconBounds(), width, height, scale);

    private FlyoutWindow CreateFlyout()
    {
        _flyoutLanguage = new SpokenLanguageEditor(_dictation, "language", Loc.T("Spoken language"), () => true, error => _flyout?.ShowNotice(error ?? ""));
        var flyout = new FlyoutWindow(new()
        {
            Records = () => _historyService?.Records ?? [],
            Commands = FlyoutCommands,
            FindSettings = FindFlyoutSettings,
            Insert = InsertFromFlyout,
            Copy = record => ClipboardText.TrySet(record.DisplayText),
            OpenLarge = record => OpenHistory(record.Id),
            OpenSetting = entry => { OpenSettings(); _settingsWindow?.OpenSearchResult(entry); },
            Setting = FlyoutSettingOf,
            Failed = error => { if (!_closing) ShowNotice(new AppNotice(error)); },
            Stage = PressFlyoutStage,
            OpenWindow = () => { _flyout?.Hide(); OpenSettingsPage("Home"); },
            OpenSettings = () => { _flyout?.Hide(); OpenSettingsPage("General"); },
            Level = () => _dictation.CurrentLevel,
            Returned = () => { ReturnFocus(); FlyoutLeft(); },
            LostFocus = () => { _flyoutToggle.LostFocus(Environment.TickCount64); FlyoutLeft(); }
        }, _flyoutLanguage.Picker);
        flyout.Workflow.SelectionChanged += ChooseNextWorkflow;
        flyout.Microphone.SelectionChanged += id =>
        {
            flyout.ShowNotice(_dictation.SelectMicrophone(id) ?? "");
            ListFlyoutMicrophones(); LookForMicrophone();
        };
        // The end of loading a text model is no change of the dictation.
        _dictation.LocalLlmLoadChanged += QueueNavigationStatus;
        flyout.WhenClosed(() => { _dictation.LocalLlmLoadChanged -= QueueNavigationStatus; _flyout = null; });
        return flyout;
    }

    // What the user should know although it is no missing step: a recording by the Recorder and trouble with shortcuts.
    private string FlyoutNotice() => DictationHotkeyPauseError ?? (RecorderRecording ? RecorderIndicator.Status(RecorderSources.Microphone, RecorderSources.SystemAudio) : "");

    // Everything the tray menu offers and what else can run from here. Settings pages come from the settings search.
    private List<FlyoutCommand> FlyoutCommands()
    {
        var commands = new List<FlyoutCommand>
        {
            new(Loc.T("Settings"), "settings", OpenSettings),
            new(Loc.T("History"), "history", ShowHistoryFromTray)
        };
        foreach (var item in ModuleTrayItems()) commands.Add(new(item.Title, "plugin", item.Run));
        if (CanToggleRecorder) commands.Add(new(RecorderRecording ? Loc.T("Stop recorder") : Loc.T("Start recorder"), "recorder", ToggleRecorderFromTray));
        commands.Add(new(Loc.T("Transcribe file…"), "file", OpenFilesFromTray));
        if (CanChangeDictationHotkeyPause)
            commands.Add(new(DictationHotkeysPaused ? Loc.T("Resume dictation hotkeys") : Loc.T("Pause dictation hotkeys"), "pause", ToggleDictationHotkeyPause));
        commands.Add(new(Loc.T("Paste last transcription"), "paste", () => _ = PasteLastTranscriptionAsync(_flyoutTarget, activate: true)));
        commands.Add(new(Loc.T("Copy last transcription"), "copy", CopyLastTranscriptionFromTray));
        commands.Add(new(Loc.T("Read back last transcription"), "speaker", ReadLastTranscriptionFromTray));
        commands.Add(new(Loc.T("Recovery"), "restore", OpenRecoveryFromTray));
        commands.Add(new(Loc.T("Diagnostics"), "signal", ShowDiagnosticsFromTray));
        commands.Add(new(Loc.T("Check for updates…"), "sync", ShowApplicationUpdates));
        if (ExitRequested is { } exit) commands.Add(new(Loc.T("Exit"), "power", exit));
        return commands;
    }

    private async void PressFlyoutStage(DictationReadiness state)
    {
        try
        {
            switch (state)
            {
                case DictationReadiness.Recording:
                    if (_dictationInput is { } running) await running.SubmitAsync(DictationInputAction.Stop);
                    break;
                case DictationReadiness.Ready:
                    // The text goes to the app in use before, so that one comes to the front before the recording starts.
                    _flyout?.Hide();
                    if (_flyoutTarget is { IsCurrent: true } target)
                        await WindowActivation.ActivateAsync(target.Window, target.ProcessId, "flyout.start", CancellationToken.None, TimeSpan.FromSeconds(1));
                    if (!_closing && _dictationInput is { } input) await input.SubmitAsync(DictationInputAction.Start);
                    break;
                case DictationReadiness.Starting or DictationReadiness.Writing or DictationReadiness.Installing: break;
                case DictationReadiness.Paused: ToggleDictationHotkeyPause(); break;
                default:
                    _flyout?.Hide();
                    if (state != DictationReadiness.MicrophoneBlocked) OpenSettings();
                    TakeMissingStep(state);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("flyout.stage.failed", ex);
            if (!_closing) ShowNotice(new AppNotice(Loc.T("Dictation could not start. Try again.")));
        }
    }

    // The window stays until the keys that chose the text are up, so the app behind it never sees them.
    private async void InsertFromFlyout(TranscriptionRecord record)
    {
        if (_flyout is not { } flyout) return;
        var text = record.DisplayText;
        var target = _flyoutTarget;
        flyout.KeepOpen();
        if (target is { } destination)
        {
            try { if (await _dictation.InsertIntoAsync(text, destination, flyout.Hide)) return; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("flyout.insert.failed", ex); }
        }
        if (_closing || _profileRestoreClosing || _flyoutPlace is not { } place) return;
        var message = !ClipboardText.TrySet(text) ? Loc.T("The text could not be inserted or copied. Try again.")
            : target is null ? Loc.T("Copied to the clipboard.") : Loc.T("The text could not be inserted, so it was copied to the clipboard.");
        flyout.Open(place, message);
        ShowNavigationStatus();
    }

    // A dictation that starts while the window is open belongs to the app behind it, not to the window.
    private void LeaveFlyoutForDictation()
    {
        if (_flyout?.IsOpen == true) CloseFlyout();
    }

    private void RefreshFlyoutStatus()
    {
        if (_flyout is not { IsOpen: true } flyout || _readiness is not { } readiness) return;
        flyout.Show(readiness);
        flyout.RefreshSettings();
        _flyoutLanguage?.Refresh();
        flyout.Workflow.IsEnabled = flyout.Microphone.IsEnabled = !_dictation.IsRecording;
    }

    private void ShowFlyoutMicrophones(IReadOnlyList<Choice>? found)
    {
        if (_flyout is not { } flyout) return;
        var selected = _dictation.SelectedMicrophoneId;
        var automatic = new Choice("default", Loc.T("System default"), _microphone.Name ?? "");
        flyout.Microphone.SetOptions([automatic, .. found ?? []], selected,
            _dictation.SelectedMicrophoneName);
        // The device says more than that Windows chose it.
        if (selected == "default" && _microphone.Name is { Length: > 0 } name) flyout.Microphone.ShowValue(name);
    }

    // Asking Windows for the microphones takes a moment, longer than the window takes to open.
    private void ListFlyoutMicrophones() => _ = Task.Run(() =>
    {
        try
        {
            var found = _dictation.GetMicrophones().Select(device => new Choice(device.Id, device.Name, "")).ToArray();
            DispatcherQueue.TryEnqueue(() => { if (!_closing && _flyout?.IsOpen == true) ShowFlyoutMicrophones(found); });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("flyout.microphones.failed", ex); }
    });

    private static IReadOnlyList<Workflow> ReadWorkflows()
    {
        try { return new ManualWorkflowStore(WinUIProfile.DataPath("workflows.json")).Read(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("flyout.workflows.failed", ex); return []; }
    }

    // Null for a workflow that cannot handle a dictation.
    private AutomaticWorkflowSnapshot? DictationSnapshot(Workflow workflow)
    {
        try
        {
            workflow = _dictation.WorkflowDefaults.Resolve(workflow);
            var snapshot = ManualWorkflowStore.IsDictationShortcut(workflow) ? AutomaticWorkflowSnapshot.ForDictationShortcut(workflow) : AutomaticWorkflowSnapshot.ForApi(workflow);
            return snapshot.Error is null ? snapshot : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    private void ShowNextWorkflow()
    {
        if (_flyout is not { } flyout) return;
        var workflows = ReadWorkflows().Where(workflow => workflow.IsEnabled && DictationSnapshot(workflow) is not null).ToArray();
        if (workflows.All(workflow => workflow.Id != _nextWorkflowId)) _nextWorkflowId = null;
        flyout.Workflow.SetOptions([new("auto", Loc.T("Automatic"), Loc.T("Your rules for apps and websites decide")) { Icon = "sparkle" },
            .. workflows.Select(workflow => new Choice(workflow.Id, workflow.Name, "") { Icon = WorkflowIcons.Normalize(workflow.Icon) })], _nextWorkflowId ?? "auto");
    }

    private void ChooseNextWorkflow(string id)
    {
        _nextWorkflowId = id == "auto" ? null : id;
        var error = _nextWorkflowId is not null && ReadWorkflows().FirstOrDefault(workflow => workflow.Id == id) is { } workflow ? WorkflowProblem(workflow) : null;
        if (error is not null) { _nextWorkflowId = null; ShowNextWorkflow(); }
        _flyout?.ShowNotice(error ?? "");
        // The workflow can bring its own speech recognition along.
        ShowNavigationStatus();
    }

    // The same check as for a workflow shortcut, before anything is recorded.
    private string? WorkflowProblem(Workflow workflow)
    {
        try { workflow = _dictation.WorkflowDefaults.Resolve(workflow); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return Loc.T("Default LLM settings could not be loaded. Open Default LLM in Workflows and save the selection again."); }
        return workflow.Template == WorkflowTemplate.Dictation ? null : ManualWorkflowRunner.ConfigurationError(workflow.Behavior.ProviderOverride, workflow.Behavior.ModelOverride,
            (provider, model) => _dictation.LlmProviders.Any(p => p.SelectionId == provider && p.Ready && p.Models.Any(m => m.Id == model)));
    }

    private (Workflow Workflow, AutomaticWorkflowSnapshot Snapshot)? NextWorkflow() => _nextWorkflowId is { } id
        && ReadWorkflows().FirstOrDefault(item => item.Id == id && item.IsEnabled) is { } workflow && DictationSnapshot(workflow) is { } snapshot ? (workflow, snapshot) : null;

    // The choice counts for one dictation; after that the rules decide again.
    private async Task StartDictationAsync()
    {
        LeaveFlyoutForDictation();
        _dictation.LivePreviewEnabled = _transcriptPreviewEnabled;
        var next = NextWorkflow();
        _nextWorkflowId = null;
        QueueNavigationStatus();
        if (next is { } chosen) ShowTaskStartError(await _dictation.StartAsync(chosen.Snapshot), chosen.Workflow);
        else ShowTaskStartError(await _dictation.StartAsync());
    }

    private string? DictationStartRefusal() => NextWorkflow() is { } next
        ? _dictation.WorkflowModelShortcutStartRefusal(next.Snapshot.TranscriptionModel) : _dictation.ShortcutStartRefusal;

    /// <summary>Leaves a large window for the small one.</summary>
    private void ShowSmall(DisplayArea area) => DispatcherQueue.TryEnqueue(() => OpenFlyout(_foregroundHistory.LastTarget, area));
}
