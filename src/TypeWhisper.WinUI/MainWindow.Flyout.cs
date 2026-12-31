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
    // Chosen in the small window for the next dictation, however that starts, or for the one that records.
    private readonly FlyoutWorkflow _flyoutWorkflow = new();
    // What the field says about the dictation that records, or null while it stands for the next one.
    private (string? Rule, string Workflows, string? ChosenId)? _flyoutRunning;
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
        _flyoutPlace = scale => PlaceAtIcon(area, FlyoutWindow.LogicalWidth, FlyoutWindow.LogicalHeight, scale);
        // What is known shows at once. The microphones are asked for in the background.
        _flyoutLanguage!.Refresh();
        _flyoutWorkflow.StandFor(_dictation.IsRecording);
        ShowFlyoutWorkflow();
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
    }

    // Something else that gets the focus closes the window, so an open one with the focus in this app is in front.
    private bool FlyoutInFront => _flyout is { IsOpen: true } && ForegroundWindowHistory.ProcessOf(NativeMethods.GetForegroundWindow()) == Environment.ProcessId;

    private void ReturnFocus()
    {
        if (_flyoutTarget is { IsCurrent: true } target) NativeMethods.SetForegroundWindow(target.Window);
    }

    private ScreenRect PlaceAtIcon(DisplayArea area, double width, double height, double scale) => FlyoutPlacement.Place(
        new(area.OuterBounds.X, area.OuterBounds.Y, area.OuterBounds.Width, area.OuterBounds.Height),
        new(area.WorkArea.X, area.WorkArea.Y, area.WorkArea.Width, area.WorkArea.Height), TrayIconBounds(), width, height, scale);

    private FlyoutWindow CreateFlyout()
    {
        _dictation.CoveredTarget ??= new(() => FlyoutInFront, () => _flyout?.Hide(),
            () => FlyoutKeys.Held(key => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0), () => Task.Delay(25));
        _flyoutLanguage = new SpokenLanguageEditor(_dictation, "language", Loc.T("Spoken language"), () => !_dictation.IsRecording, error => _flyout?.ShowNotice(error ?? ""));
        var flyout = new FlyoutWindow(new()
        {
            Records = () => _historyService?.Records ?? [],
            Commands = FlyoutCommands,
            FindSettings = FindFlyoutSettings,
            Insert = InsertFromFlyout,
            Copy = record => ClipboardText.TrySetAsync(record.DisplayText),
            OpenLarge = record => OpenHistory(record.Id),
            OpenSetting = entry => { OpenSettings(); _settingsWindow?.OpenSearchResult(entry); },
            Setting = FlyoutSettingOf,
            Failed = error => { if (!_closing) ShowNotice(new AppNotice(error)); },
            Stage = PressFlyoutStage,
            OpenWindow = () => { _flyout?.Hide(); OpenSettingsPage(SettingsPlaces.Start); },
            Level = () => _dictation.CurrentLevel,
            Returned = ReturnFocus,
            LostFocus = () => _flyoutToggle.LostFocus(Environment.TickCount64)
        }, _flyoutLanguage.Picker);
        flyout.Workflow.SelectionChanged += ChooseFlyoutWorkflow;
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
        if (CanToggleRecorder) commands.Add(new(RecorderRecording ? Loc.T("Stop recorder") : Loc.T("Start recorder"), "recordings", ToggleRecorderFromTray));
        commands.Add(new(Loc.T("Transcribe file…"), "file", OpenFilesFromTray));
        if (CanChangeDictationHotkeyPause)
            commands.Add(DictationHotkeysPaused ? new(Loc.T("Resume dictation hotkeys"), "pause", ToggleDictationHotkeyPause)
                : new(Loc.T("Pause dictation hotkeys"), "pause", ToggleDictationHotkeyPause, "pause", AfterSettings: true));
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
                    if (_dictationInput is not { } running) break;
                    // The recording ends with the press. The app the text goes to comes back right away, not only for the text.
                    var stopped = running.SubmitAsync(DictationInputAction.Stop);
                    await _dictation.ReturnToTargetAsync();
                    await stopped;
                    break;
                case DictationReadiness.Ready:
                    // The text goes to the app in use before, so that one comes to the front before the recording starts.
                    _flyout?.Hide();
                    if (_flyoutTarget is { } target && !await BringForwardAsync(target))
                    {
                        // Another app that came to the front instead must not get the text.
                        if (!_closing) ShowNotice(new AppNotice(Loc.T("Dictation did not start because the app you used before could not be brought to the front. Click where the text should go and start again.")));
                        break;
                    }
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

    // An app can show a dialog in front of its window, or have closed only that window. The text then still goes to it.
    private static async Task<bool> BringForwardAsync(PasteTarget target) =>
        target.IsCurrent && await WindowActivation.ActivateAsync(target.Window, target.ProcessId, "flyout.start", CancellationToken.None, TimeSpan.FromSeconds(1))
            || ForegroundWindowHistory.ProcessOf(NativeMethods.GetForegroundWindow()) == target.ProcessId;

    // The window stays until the keys that chose the text are up, so the app behind it never sees them.
    private async void InsertFromFlyout(TranscriptionRecord record)
    {
        if (_flyout is not { } flyout) return;
        var text = record.DisplayText;
        var target = _flyoutTarget;
        var result = LastDictationPasteResult.NotPasted;
        flyout.KeepOpen();
        if (target is { } destination)
        {
            try { result = await _dictation.InsertIntoAsync(text, destination, flyout.Hide); if (result == LastDictationPasteResult.Pasted) return; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("flyout.insert.failed", ex); }
        }
        if (_closing || _profileRestoreClosing || _flyoutPlace is not { } place) return;
        var changed = result == LastDictationPasteResult.UnconfirmedClipboardChanged;
        var copied = !changed && (result == LastDictationPasteResult.Unconfirmed || await ClipboardText.TrySetAsync(text));
        if (_closing || _profileRestoreClosing) return;
        var message = changed ? Loc.T("Check whether the text arrived. You copied something else meanwhile, so the clipboard was left alone.")
            : result == LastDictationPasteResult.Unconfirmed ? Loc.T("Check whether the text arrived. It is also on the clipboard.")
            : !copied ? Loc.T("The text could not be inserted or copied. Try again.")
            : target is null ? Loc.T("Copied to the clipboard.") : Loc.T("The text could not be inserted, so it was copied to the clipboard.");
        flyout.Open(place, message, copied ? null : text);
        ShowNavigationStatus();
    }

    // A dictation that starts while the window is open belongs to the app behind it, not to the window. Windows brings that
    // app back a moment after the request, and the start takes the window that is in front by then.
    private async Task LeaveFlyoutForDictationAsync()
    {
        if (_flyout?.IsOpen != true) return;
        _flyout.Hide();
        if (_flyoutTarget is { } target) await BringForwardAsync(target);
    }

    private void RefreshFlyoutStatus()
    {
        if (_flyout is not { IsOpen: true } flyout || _readiness is not { } readiness) return;
        flyout.Show(readiness);
        flyout.RefreshSettings();
        _flyoutLanguage?.Refresh();
        var recording = _dictation.IsRecording;
        var changed = _flyoutWorkflow.StandFor(recording);
        if (changed) flyout.Workflow.ClosePopup();
        // The workflows for the running dictation are known once it is set up.
        if (changed || recording) ShowFlyoutWorkflow();
        flyout.Workflow.IsEnabled = !recording || _dictation.WorkflowChoice.Workflows.Count > 0;
        flyout.Microphone.IsEnabled = !recording;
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
            DispatcherQueue.Enqueue(() => { if (!_closing && _flyout?.IsOpen == true) ShowFlyoutMicrophones(found); });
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

    private void ShowFlyoutWorkflow()
    {
        if (_flyout is not { } flyout) return;
        var name = _flyoutWorkflow.Running ? Loc.T("Workflow for this dictation") : Loc.T("Workflow for the next dictation");
        if (_flyoutWorkflow.Running)
        {
            var running = _dictation.WorkflowChoice;
            var rule = running.ChosenId is null ? _dictation.WorkflowNameAtStart : running.StartName;
            // The status is refreshed often, and a screen reader would hear every new value.
            var view = (rule, string.Join('\n', running.Workflows.Select(workflow => workflow.Id + " " + workflow.Name)), running.ChosenId);
            if (_flyoutRunning == view) return;
            _flyoutRunning = view;
            flyout.Workflow.Configure(name, "workflow", name);
            flyout.Workflow.SetOptions(WorkflowChoices(running.Workflows, rule), running.ChosenId ?? FlyoutWorkflow.Automatic);
            // The rule of the start says more than that it was found automatically.
            if (running.ChosenId is null && rule is { Length: > 0 }) flyout.Workflow.ShowValue(rule);
            return;
        }
        _flyoutRunning = null;
        flyout.Workflow.Configure(name, "workflow", name);
        var workflows = ReadWorkflows().Where(workflow => workflow.IsEnabled && DictationSnapshot(workflow) is not null).ToArray();
        if (workflows.All(workflow => workflow.Id != _flyoutWorkflow.NextId)) _flyoutWorkflow.NextId = null;
        flyout.Workflow.SetOptions(WorkflowChoices(workflows, null), _flyoutWorkflow.NextId ?? FlyoutWorkflow.Automatic);
    }

    private static Choice[] WorkflowChoices(IEnumerable<Workflow> workflows, string? rule) =>
        [new(FlyoutWorkflow.Automatic, Loc.T("Automatic"), rule is { Length: > 0 } ? rule : Loc.T("Your rules for apps and websites decide")) { Icon = "sparkle" },
            .. workflows.Select(workflow => new Choice(workflow.Id, workflow.Name, "") { Icon = WorkflowIcons.Normalize(workflow.Icon) })];

    private void ChooseFlyoutWorkflow(string id)
    {
        var running = _flyoutWorkflow.Running;
        var taken = _flyoutWorkflow.Choose(id, _dictation.ChooseWorkflow);
        // The running dictation checks a workflow itself.
        var error = !(running && taken) && ReadWorkflows().FirstOrDefault(workflow => workflow.Id == id) is { } workflow ? WorkflowProblem(workflow) : null;
        // The dictation has just ended, for example.
        if (!taken) error ??= Loc.T("The workflow of this dictation could not be changed.");
        if (error is not null && !running) _flyoutWorkflow.NextId = null;
        if (error is not null || !taken) { _flyoutRunning = null; ShowFlyoutWorkflow(); }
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

    private (Workflow Workflow, AutomaticWorkflowSnapshot Snapshot)? NextWorkflow() => _flyoutWorkflow.NextId is { } id
        && ReadWorkflows().FirstOrDefault(item => item.Id == id && item.IsEnabled) is { } workflow && DictationSnapshot(workflow) is { } snapshot ? (workflow, snapshot) : null;

    // The choice counts for one dictation; after that the rules decide again.
    private async Task StartDictationAsync()
    {
        await LeaveFlyoutForDictationAsync();
        _dictation.LivePreviewEnabled = _transcriptPreviewEnabled;
        var next = NextWorkflow();
        _flyoutWorkflow.NextId = null;
        QueueNavigationStatus();
        if (next is { } chosen) ShowTaskStartError(await _dictation.StartAsync(chosen.Snapshot), chosen.Workflow);
        else ShowTaskStartError(await _dictation.StartAsync());
    }

    private string? DictationStartRefusal() => NextWorkflow() is { } next
        ? _dictation.WorkflowModelShortcutStartRefusal(next.Snapshot.TranscriptionModel) : _dictation.ShortcutStartRefusal;

    /// <summary>Leaves a large window for the small one.</summary>
    private void ShowSmall(DisplayArea area) => DispatcherQueue.Enqueue(() => OpenFlyout(_foregroundHistory.LastTarget, area));
}
