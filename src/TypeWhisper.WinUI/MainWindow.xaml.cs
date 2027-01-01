using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Core.Services;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow : Window
{
    internal nint TrayMenuHandle { set => _dictation.TrayMenuHandle = value; }
    private readonly ApplicationServices _services;
    private WinUIHttpApi _httpApi => _services.HttpApi;
    private DictationHotkeyRegistration? _dictationHotkey;
    private TypeWhisper.Presentation.SavedShortcuts? _mainShortcuts;
    private TypeWhisper.Presentation.DictationInputCoordinator? _dictationInput;
    private Action? _observeInputMode;
    private static string DictationHotkeyPath => WinUIProfile.DataPath("dictation-hotkeys.txt");
    private string? ChangeDictationHotkeys(string value)
    {
        if (_closing || _profileRestoreClosing) return Loc.T("The app is shutting down.");
        if (_dictationHotkey is null || _mainShortcuts is not { } shortcuts) return Loc.T("Dictation hotkeys are unavailable. Restart the app.");
        if (ShortcutConflict(TypeWhisper.Presentation.GlobalShortcuts.MainDictation, value) is { } conflict) return conflict;
        if (_dictation.IsRecording) return Loc.T("Finish the recording before changing its shortcut.");
        value = WorkflowShortcutCatalog.Canonical(value);
        var previous = shortcuts.Registered;
        // Choosing the same keys again asks for those that do not work. The file has them already.
        var again = shortcuts.Refused.Count > 0 && ShortcutRules.Split(value).ToHashSet().SetEquals(ShortcutRules.Split(shortcuts.Value));
        var error = again ? shortcuts.Retry() : shortcuts.TryChange(value);
        UpdateDictationHooks();
        if (error is null && !again)
            try
            {
                AtomicFileWriter.WriteAllText(DictationHotkeyPath, shortcuts.Value);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = shortcuts.RollBack(previous) ?? Loc.T("Could not save the shortcut: {0}", ex.Message);
            }
        _dictation.Shortcut = string.IsNullOrEmpty(_dictationHotkey.Value) ? Loc.Mark("No shortcut assigned") : _dictationHotkey.Value;
        ShortcutChanged("MainDictationHotkeys", _dictationHotkey.Value, shortcuts.Value, shortcuts.Refused, error);
        return error;
    }
    private LocalDictationSession _dictation => _services.Dictation;
    private OverlayWindow? _liveOverlay;
    internal event Action<string, bool>? DictationChanged;

    private Task? _dictationInitialization;
    internal Task InitializeDictationAsync() => _dictationInitialization ??= InitializeDictationCoreAsync();
    private async Task InitializeDictationCoreAsync()
    {
        if (_closing) return;
        // Settings can open during startup; Sync & backup then waits with automatic sync for the access checks below.
        // Set before anything that can fail, so a failed start also holds sync until its license check has finished.
        WinUICloudSync.AwaitStartupChecks = true;
        // Also before anything that can fail: after a failed start, the hourly check still refreshes the account.
        StartDailyAccountRefresh();
        try
        {
            _dictationInput = new(
                StartDictationAsync,
                _dictation.StopAsync, _dictation.CancelAsync,
                () => _dictation.IsRecording, () => CanStartDictation(DictationStartRefusal),
                () => _dictation.RecordingModePreferences.Current,
                dispatch: action =>
                {
                    // A start from the small window, the title bar, setup or a workflow shortcut has no dictation
                    // shortcut that installed the hooks. Esc and Enter must work before the microphone opens.
                    UpdateDictationHooks();
                    return DispatcherQueue.Enqueue(() => action());
                },
                reportError: error => AppDiagnostics.Write("dictation.input.failed", error),
                reportDropped: reason => AppDiagnostics.Write("dictation.start-dropped reason=" + reason),
                markStop: _dictation.MarkEarlyStop);
            _observeInputMode = () =>
            {
                if (DispatcherQueue.HasThreadAccess) _dictationInput.ObserveMode();
                else DispatcherQueue.Enqueue(() => _dictationInput.ObserveMode());
            };
            _dictation.Changed += _observeInputMode;
            _dictationHotkey = new DictationHotkeyRegistration(this, DispatchRecordingShortcut, () => _dictationInput.IsRecordingOrStarting, () => _dictation.RecordingModePreferences.Current,
                () => DictationHotkeysPaused, reportError: ReportShortcutError);
            _mainShortcuts = new(_dictationHotkey);
            var saved = File.Exists(DictationHotkeyPath) ? File.ReadAllText(DictationHotkeyPath) : LocalDictationSession.DefaultShortcut;
            _mainShortcuts.Load(WorkflowShortcutCatalog.Canonical(saved));
            var mainProblem = ShortcutLoaded("MainDictationHotkeys", _dictationHotkey.Value, saved, _mainShortcuts.Refused, null);
            _dictation.Shortcut = string.IsNullOrEmpty(_dictationHotkey.Value) ? Loc.Mark("No shortcut assigned") : _dictationHotkey.Value;
            // A shortcut taken by another app must not block the session, API, licensing or the
            // other shortcuts; the user can assign a different chord in Settings without restarting.
            if (mainProblem is not null) DictationChanged?.Invoke(Loc.T("{0} Assign a different dictation shortcut in Settings.", mainProblem.Reason), false);
            try
            {
                _cancelProcessingShortcut = new(this, TypeWhisper.Presentation.GlobalShortcuts.CancelProcessing, () =>
                {
                    // Cancels only active final processing or a running workflow; never starts or retries work.
                    if (CanCancelProcessing && !ShortcutRecorder.AnyEditing) RequestProcessingCancellation();
                }, 0x7500, "cancel-processing-hotkeys.txt", Loc.T("Cancel shortcuts"), Loc.T("cancel"), ShortcutConflict);
                var cancelError = _cancelProcessingShortcut.Initialize();
                ShortcutLoaded(_cancelProcessingShortcut.Key, _cancelProcessingShortcut.Value, _cancelProcessingShortcut.Saved, _cancelProcessingShortcut.Refused, cancelError);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppDiagnostics.Write("shortcut.cancel.register-failed", ex);
                _cancelShortcutFailure = Loc.T("Cancel shortcuts are unavailable. Dictation can still be used; assign cancellation again in Settings.");
            }
            _settingsValues["CancelProcessingHotkeys"] = _shortcutProblems.Shown("CancelProcessingHotkeys", _cancelProcessingShortcut?.Value ?? "");
            // Policy that appears or changes while running is applied without a restart: license key, updates, startup.
            // Registered before the fallible startup below so a failed dictation start does not leave changes unhandled.
            WinUIManagedPolicy.Changed += _ => DispatcherQueue.Enqueue(ApplyManagedPolicyChange);
            _ = ApplyStartupPolicyAsync();
            // A dictation can start while the model loads below, so Esc and Enter must already be handled then.
            InitializeEscapeCancel();
            await _dictation.InitializeAsync();
            DictationStarted();
            if (!_closing) _ = RecorderView.ResumeTextsAsync();
            // A dictation captured while the model loaded is waiting to be adopted; the remaining
            // startup steps yield in between so they do not freeze it or its overlay in one block.
            await YieldToQueuedWorkAsync();
            if (!_closing) await _httpApi.InitializeAsync();
            await YieldToQueuedWorkAsync();
            if (!_closing) RecorderView.ResumeWatching();
            InitializeWorkflowShortcuts();
            InitializeRecentTranscriptionsShortcut();
            InitializeCopyLastShortcut();
            InitializePasteLastShortcut();
            InitializeReadLastShortcut();
            InitializeWorkflowPaletteShortcut();
            InitializeRecordingShortcuts();
            InitializeRecorderShortcut();
            InitializeModuleShortcuts();
            InitializeHotkeyRecovery();
            // License and account checks can wait up to 30 s on the network. They run side by side
            // and no longer hold up activations such as --settings; sync still starts after them.
            _ = StartCloudSyncAfterAccessChecksAsync(Task.WhenAll(WinUILicensing.ValidateAsync(), WinUIPremiumAccount.RefreshAsync()));
            ManagedPolicyView.RuntimeIssues = _dictation.SelectionPolicyIssues;
            ShowShortcutProblemsAtStart();
            _ = UpdatePluginsAutomaticallyAsync();
            _ = CheckApplicationUpdatesAutomaticallyAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_closing) return;
            ShowNotice(new AppNotice(Loc.T("Dictation startup failed: {0}", ex.Message)));
            RecorderView.KnowModels();
            // Settings stay usable after a failed start, so the managed license key still has to be applied.
            _ = EndCloudSyncWaitAfterAsync(WinUILicensing.ValidateAsync());
        }
        DictationStarted();
        // Settings can open while startup runs; its page shows what startup has registered and loaded since.
        if (!_closing) _settingsWindow?.RefreshAfterStartup();
    }

    private async Task StartCloudSyncAfterAccessChecksAsync(Task accessChecks)
    {
        try
        {
            await accessChecks;
            await YieldToQueuedWorkAsync();
            if (_closing) return;
            WinUICloudSync.Initialize(DispatcherQueue);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_closing) return;
            ShowNotice(new AppNotice(Loc.T("Dictation startup failed: {0}", ex.Message)));
            WinUICloudSync.EndStartupWait();
        }
        finally { WinUICloudSync.AwaitStartupChecks = false; }
    }

    // After a failed start only the license check runs. Sync waits for it, so it never runs on a saved license
    // status that the check would have found expired.
    private async Task EndCloudSyncWaitAfterAsync(Task licenseCheck)
    {
        await licenseCheck;
        if (!_closing) WinUICloudSync.EndStartupWait();
    }

    private Task YieldToQueuedWorkAsync()
    {
        var resumed = new TaskCompletionSource();
        if (!DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => resumed.TrySetResult())) resumed.TrySetResult();
        return resumed.Task;
    }

    internal void FinishDictationFromTray()
    {
        if (_dictationInput is { IsRecordingOrStarting: true } input)
            _ = input.SubmitAsync(TypeWhisper.Presentation.DictationInputAction.Stop);
    }
    internal bool CanCancelProcessing => !_closing && (_dictation.CanCancelProcessing || _workflowCancellation is not null);
    internal async Task CancelProcessingAsync()
    {
        if (!CanCancelProcessing) return;
        RequestWorkflowCancellation();
        try { if (_dictation.CanCancelProcessing) await _dictation.CancelAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { AppDiagnostics.WriteFailure("dictation.cancel.failed", ex); if (!_closing) ShowNotice(new AppNotice(Loc.T("Could not finish cancellation. Try again."))); }
    }
    internal Func<Task<string?>>? RestartApplicationAsync { get; set; }
    private Task<string?> RestartWhenIdleAsync()
    {
        if (_closing || _profileRestoreClosing || _dictation.Packages.Updates.Busy || !_dictation.CanRestart || _dictation.Models.Busy || _dictation.CtcVocabulary.Busy)
            return Task.FromResult<string?>(Loc.T("Finish recording and processing before restarting TypeWhisper."));
        return RestartApplicationAsync?.Invoke() ?? Task.FromResult<string?>(Loc.T("Restart is currently unavailable."));
    }
    private bool _closing;
    private readonly TypeWhisper.Presentation.AsyncShutdownCoordinator _shutdown = new();
    /// <summary>Asks before the app ends with something typed that is not saved. False keeps the app running.</summary>
    internal async Task<bool> CanExitAsync()
    {
        if (_closing || _settingsWindow is not { } window || !PluginsView.HasUnsavedSettings && _history?.HasUnsavedEdit != true) return true;
        // The question is on the page, which can be behind other windows.
        OpenSettings();
        return await window.ConfirmLeaveIntegrationAsync();
    }
    internal async Task ShutdownDictationAsync()
    {
        _hotkeyRecovery?.Dispose();
        // Shortcuts stop before the recorder saves. Profile exits reach ShutdownCoreAsync directly, so it stops them too.
        DisposeShortcutRegistrations();
        DisposeEscapeCancel();
        await StopWorkflowShortcutsAsync();
        // The recording is saved first, so nothing that fails or takes long in the session can cost it.
        var reviews = DrainReviewWindowsAsync();
        await Task.WhenAll(RecorderView.ShutdownAsync(), reviews);
        await ShutdownCoreAsync();
    }
    private Task ShutdownCoreAsync() => _shutdown.Run(async () =>
    {
        SuppressStartupWhatsNew();
        _closing = true;
        StopDailyAccountRefresh();
        _hotkeyRecovery?.Dispose();
        await StopWorkflowShortcutsAsync();
        DisposeShortcutRegistrations();
        DisposeEscapeCancel();
        _dictationHotkey?.Dispose();
        _dictationInput?.Dispose();
        if (_observeInputMode is not null) _dictation.Changed -= _observeInputMode;
        var reviews = DrainReviewWindowsAsync();
        // Finish settings confirmations, preference writes and recovery retries before
        // session shutdown disposes the recovery store they use.
        await DrainRecoveryViewsAsync();
        // Begin all cancellation requests before awaiting any drain.
        var api = _httpApi.ShutdownAsync();
        var setup = Task.WhenAll(SetupInstallation.ShutdownAsync(), _dictation.SpeakerSetup.ShutdownAsync(), _dictation.LocalLlmSetup.ShutdownAsync());
        var session = _dictation.ShutdownAsync();
        var files = RecorderView.ShutdownWatchAsync();
        _history?.StopAudioPlayback();
        _services.ModuleHost.ClosePanels();
        var workflows = WorkflowsView.ShutdownAsync();
        var lexicon = _lexicon?.ShutdownAsync() ?? Task.CompletedTask;
        var setupImport = ShutdownSettingsImportsAsync();
        var historySearch = _services.HistorySearch.StopAsync();
        await Task.WhenAll(WinUIPremiumAccount.ShutdownAsync(), WinUICloudSync.ShutdownAsync(), WinUILicensing.ShutdownAsync(), api, session, files, workflows, lexicon, reviews, _profileUiDrain ?? Task.CompletedTask, _dictationInput?.Completion ?? Task.CompletedTask,
            _dictationInitialization ?? Task.CompletedTask, setupImport, setup, historySearch);
        _liveOverlay?.Close();
    });
    internal void ShowShutdownFailure()
    {
        if (RecorderView.NeedsSaveRetry)
        {
            OpenRecorder();
            ShowNotice(new AppNotice(Loc.T("Recording could not be saved. Retry saving under Recordings, then choose Exit again."), Duration: TimeSpan.FromSeconds(30)));
            return;
        }
        ShowNotice(new AppNotice(Loc.T("Shutdown could not complete cleanly. Work is stopped; see the diagnostic log for details."), Duration: TimeSpan.FromSeconds(30)));
    }
    internal bool CanRetryRecorderShutdown => RecorderView.NeedsSaveRetry;

    private void ShowLearnedCorrections(IReadOnlyList<TypeWhisper.Core.Models.LearnedDictionaryCorrection> corrections)
    {
        if (_closing || _dictation.IsRecording || _dictation.OverlayState.Phase == DictationPhase.Processing || OverlayPreferences.Visibility == OverlayVisibility.Never) return;
        ++_overlayRevision;
        _completedRecordingId = Guid.Empty;
        _completedPreviewExpired = true;
        HideOverlayPreview();
        _liveOverlay ??= CreateLiveOverlay(false);
        _liveOverlay.Resting = false;
        _liveOverlay.SetLayout(OverlayPreferences);
        _liveOverlay.ShowCorrectionFeedback(corrections, ResolveOverlayDisplayArea());
    }
    private void HideLearnedCorrections()
    {
        if (_liveOverlay?.IsCorrectionFeedbackVisible != true) return;
        _liveOverlay.HidePreview();
        RefreshOverlay();
    }

    private void UpdateLiveDictation()
    {
        if (_closing) return;
        var revision = ++_overlayRevision;
        _settingsWindow?.SetLiveTranscriptionAvailability(_dictation.SupportsLiveTranscription);
        DictationChanged?.Invoke(_dictation.Status, _dictation.IsRecording);
        _noTargetHint?.Observe(_dictation.IsRecording);
        // A plugin that took the dictation over, such as a game's add-on, can show recording and transcribing in its
        // app. Errors, copies (also a chosen copy instead of pasting) and the Escape warning still show here, since the
        // app's own display cannot say what happened to the text.
        _targetIndicatorShown = _dictation.ShowsTargetIndicator;
        if (_targetIndicatorShown && _dictation.OverlayState is { ShowsCancelWarning: false, ShowsCancelled: false, CopyChosen: false, ShowsWarning: false } targetState
            && targetState.Phase is DictationPhase.Recording or DictationPhase.Processing or DictationPhase.LoadingModel or DictationPhase.Completed)
        {
            _liveOverlay?.HidePreview();
            return;
        }
        if (OverlayPreferences.Visibility == OverlayVisibility.Never && !_dictation.OverlayState.IsImportant)
        {
            _liveOverlay?.HidePreview();
            return;
        }
        if (_liveOverlay?.IsCorrectionFeedbackVisible == true &&
            _dictation.OverlayState.Phase is not (DictationPhase.Recording or DictationPhase.Processing or DictationPhase.Error or DictationPhase.Copied or DictationPhase.LoadingModel)) return;
        if (_dictation.OverlayState.Phase != DictationPhase.Completed) _completedPreviewExpired = false;
        else if (_completedPreviewExpired) { RestOverlay(); return; }
        else if (OverlayPreferences.PreviewBubbleAutoHideMilliseconds == 0 && !_dictation.OverlayState.IsImportant)
        {
            _completedPreviewExpired = true;
            RestOverlay();
            return;
        }
        if (_dictation.OverlayState.Phase is DictationPhase.Recording or DictationPhase.Processing or DictationPhase.Error or DictationPhase.Copied or DictationPhase.Completed or DictationPhase.LoadingModel
            || _dictation.OverlayState.ShowsCancelled || _dictation.OverlayState.ShowsCancelWarning)
        {
            HideOverlayPreview();
            var showTranscript = _dictation.OverlayState.ShouldShowTranscript(_overlayMode, _transcriptPreviewEnabled, _dictation.SupportsLiveTranscription);
            _liveOverlay ??= CreateLiveOverlay(showTranscript);
            // Apply before showing a reused overlay, so a cloud recording cannot flash its old text window.
            _liveOverlay.SetTranscriptPreviewEnabled(showTranscript);
            _liveOverlay.Resting = false;
            _liveOverlay.SetLayout(OverlayPreferences);
            _liveOverlay.DisplayProvider = ResolveOverlayDisplayArea;
            _liveOverlay.SetMode(_overlayMode, ResolveOverlayDisplayArea());
            _liveOverlay.ActivateWithoutTakingFocus();
            _liveOverlay.SetTechnicalDetailsEnabled(_technicalDetailsEnabled);
            if (_dictation.OverlayState.Phase is DictationPhase.Error or DictationPhase.Copied) _ = HideErrorOverlayAsync(revision);
        }
        else
        {
            RestOverlay();
        }
    }
    private OverlayWindow CreateLiveOverlay(bool showTranscript)
    {
        var overlay = new OverlayWindow(showTranscript, () => _dictation.IsRecording ? _dictation.CurrentLevel : 0,
            () => _dictation.OverlayState, () => _dictation.LivePreviewText);
        overlay.CorrectionFeedbackEnded += RefreshOverlay;
        overlay.LayoutChosen += ChooseOverlayLayout;
        return overlay;
    }

    // After something other than the dictation changed, such as a setting. An error that had its time does not come back.
    private void RefreshOverlay()
    {
        // The notice about learned words is no message of the dictation. It ends by itself and calls this again.
        if (_liveOverlay?.IsCorrectionFeedbackVisible == true && OverlayPreferences.Visibility != OverlayVisibility.Never) return;
        var onScreen = _liveOverlay is { IsPreviewVisible: true, Resting: false, IsCorrectionFeedbackVisible: false };
        if (_dictation.OverlayState.PresenceAfterChange(OverlayPreferences.Visibility, onScreen) == OverlayPresence.Dictation) UpdateLiveDictation();
        else RestOverlay();
    }

    // Between two dictations the overlay goes, or waits where the user always wants to see it.
    private void RestOverlay()
    {
        if (DictationOverlayState.PresenceBetweenDictations(OverlayPreferences.Visibility) != OverlayPresence.Waiting || _closing || _profileRestoreClosing || _overlay?.IsPreviewVisible == true)
        {
            _liveOverlay?.HidePreview();
            return;
        }
        // The notice about learned words ends by itself and calls this again.
        if (_liveOverlay?.IsCorrectionFeedbackVisible == true) return;
        if (_liveOverlay is not { IsPreviewVisible: true, Resting: true }) LookForMicrophone();
        _liveOverlay ??= CreateLiveOverlay(false);
        _liveOverlay.Resting = true;
        ShowNavigationStatus();
        _liveOverlay.SetTranscriptPreviewEnabled(false);
        _liveOverlay.SetTechnicalDetailsEnabled(false);
        _liveOverlay.SetLayout(OverlayPreferences);
        _liveOverlay.DisplayProvider = ResolveOverlayDisplayArea;
        _liveOverlay.SetMode(_overlayMode, ResolveOverlayDisplayArea());
        _liveOverlay.ActivateWithoutTakingFocus();
    }
    private int _overlayRevision;
    // What the last overlay update saw, so a window switch updates the overlay only when the app's display comes or goes.
    private bool _targetIndicatorShown;
    private Guid _completedRecordingId;
    private bool _completedPreviewExpired;
    private async Task HideCompletedOverlayAsync(Guid recordingId)
    {
        _completedRecordingId = recordingId;
        // A warning stays as long as an error, however short the user wants to see that everything went well.
        var delay = _dictation.OverlayState.ShowsWarning ? ImportantMessageMilliseconds : OverlayPreferences.PreviewBubbleAutoHideMilliseconds;
        if (delay > 0) await Task.Delay(delay);
        if (_completedRecordingId == recordingId && _dictation.OverlayState.Phase == DictationPhase.Completed)
        {
            _completedPreviewExpired = true;
            RestOverlay();
        }
    }
    private const int ImportantMessageMilliseconds = 5000;
    private async Task HideErrorOverlayAsync(int revision)
    {
        await Task.Delay(ImportantMessageMilliseconds);
        if (_overlayRevision == revision) RestOverlay();
    }
    private OverlayWindow? _overlay;
    private SettingsWindow? _settingsWindow;
    private Task _closedSettingsImports = Task.CompletedTask;
    private Task ShutdownSettingsImportsAsync() => Task.WhenAll(_closedSettingsImports,
        _settingsWindow?.ShutdownSetupImportAsync() ?? Task.CompletedTask);
    private bool _technicalDetailsEnabled;
    private bool _transcriptPreviewEnabled = true;
    private OverlayMode _overlayMode = OverlayPreferences.Default.Mode;
    private LexiconView? _lexicon;

    internal void ShowOutputReview(TypeWhisper.Presentation.DictationOutputResult result, WorkflowHelp? help = null)
    {
        if (_closing || _profileRestoreClosing || _reviewAdmissionClosed) return;
        SuppressStartupWhatsNew();
        var review = new DictationReviewWindow(result, _dictation.PluginRuntime,
            help is { CanChooseModel: true } ? () => ChooseWorkflowModel(help.WorkflowId) : null,
            help?.Target is { } target ? () => _dictation.InsertIntoAsync(result.Record.FinalText, target) : null);
        _reviewWindows.Add(review);
        review.WhenClosed(() => _reviewWindows.Remove(review));
        review.ShowInFront();
    }

    private readonly List<DictationReviewWindow> _reviewWindows = [];
    private bool _reviewAdmissionClosed;
    private Task DrainReviewWindowsAsync()
    {
        _reviewAdmissionClosed = true;
        return Task.WhenAll(_reviewWindows.ToArray().Select(review => review.ShutdownAsync()));
    }

    internal MainWindow(TypeWhisper.Presentation.WhatsNewSession whatsNewSession)
    {
        this.Track();
        _whatsNewSession = whatsNewSession;
        InitializeComponent();
        Title = WinUIProfile.DisplayName;
        CorrectionLearning.CorrectionsLearned += ShowLearnedCorrections;
        CorrectionLearning.ObservationCancelled += HideLearnedCorrections;
        Closed += (_, _) =>
        {
            CorrectionLearning.CorrectionsLearned -= ShowLearnedCorrections;
            CorrectionLearning.ObservationCancelled -= HideLearnedCorrections;
        };
        LoadOverlayPreferences();
        RemoveRetiredQuickLaunchFiles();
        _services = new(WinRT.Interop.WindowNative.GetWindowHandle(this), DispatcherQueue);
        _services.ModuleHost.ShowHistoryRecord = (id, atSeconds) => OpenHistory(id, atSeconds);
        _services.ModuleHost.ShowSettings = (category, key) => OpenSettingsPage(category, rowKey: key);
        _services.ModuleHost.ShowPremiumAccess = () => OpenSettingsPage("Premium");
        WinUIPluginPremiumAccess.Shared.ShowPremium = () => OpenSettingsPage("Premium");
        _services.ModuleHost.ShowLanguageModelSettings = () => OpenSettingsPage("Workflows");
        PrepareModuleShortcuts();
        _dictation.DictationRequested += () => SuppressStartupWhatsNew();
        _dictation.Changed += ObserveWhatsNewActivity;
        _httpApi.WorkflowShortcuts = () => _workflowShortcuts;
        _httpApi.DataChanged += () =>
        {
            _lexicon?.RefreshApiData();
            WorkflowsView.RefreshApiData();
            if (LoadWorkflowShortcuts() is { } notice) ShowNotice(new AppNotice(notice));
        };
        // Also for a sync started from Sync & backup while the app starts.
        WinUICloudSync.DataChanged += () => _lexicon?.RefreshApiData();
        _dictation.StopHistoryPlayback = () => { _history?.StopAudioPlayback(); RecorderView.InterruptAudioPlayback(); };
        RecorderView.CanPlayAudio = CanPlayHistoryAudio;
        RecorderView.PrepareAudioPlayback = async () =>
        {
            _history?.StopAudioPlayback();
            await _dictation.SpokenFeedback.CancelAndDrainAsync();
        };
        WorkflowsView.Connect(_dictation);
        InitializeSettingsPages();
        InitializeNavigationStatus();
        _dictation.ReviewRequested += ShowOutputReview;
        InitializeNoTargetHint();
        InitializeWorkflowProblems();
        _dictation.OutputWarning += message => DispatcherQueue.Enqueue(() =>
        {
            if (!_closing) ShowNotice(new AppNotice(message, Loc.T("Dictation delivered with a warning")));
        });
        _dictation.EngineNotice += message => DispatcherQueue.Enqueue(() =>
        {
            if (!_closing) ShowNotice(new AppNotice(message, Loc.T("Speech engine")));
        });
        _dictation.OutputCompleted += id => DispatcherQueue.Enqueue(() => _ = HideCompletedOverlayAsync(id));
        _historyService.RecordsChanged += () => DispatcherQueue.Enqueue(async () =>
        {
            _flyout?.RefreshRecords();
            if (_settingsWindow?.ShowsStart == true) CountForStart();
            await RefreshSettingsPagesAsync();
        });
        PluginsView.ConfigureRuntime(_dictation);
        _dictation.Changed += () => DispatcherQueue.Enqueue(UpdateLiveDictation);
        RecorderView.Connect(_dictation);
        _httpApi.RecorderRequest = RecorderView.HandleApiAsync;
        _httpApi.ImportSettings = (store, preview) => RestoreApiProfile?.Invoke(store, preview) ?? Task.CompletedTask;
        RecorderView.ModelsRequested += () => OpenSettingsPage("Models");
        RecorderView.PageRequested += page => OpenSettingsPage(page);
        RecorderView.SearchChanged += () => _settingsWindow?.RefreshSearch();
        MarketplaceView.ConfigureRuntime(_dictation);
        MarketplaceView.ManageRequested += id => OpenProviderSettings(id);
        MarketplaceView.PremiumRequested += () => OpenSettingsPage("Premium");
        MarketplaceView.RestartRequested = RestartWhenIdleAsync;
        PluginsView.RestartRequested = RestartWhenIdleAsync;
        InitializeIntegrationSettings();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        AppWindow.Closing += (_, args) =>
        {
            args.Cancel = true;
            AppWindow.Hide();
        };
    }

    private DisplayArea ResolveOverlayDisplayArea()
    {
        if (OverlayPreferences.Screen == OverlayScreen.PrimaryScreen) return DisplayArea.Primary;
        // While a workflow sends the text to another app, that app is briefly in front; the overlay stays with the
        // window the user dictated in.
        return WindowDisplayArea(_dictation.TargetAppReturnWindow) ?? ForegroundDisplayArea()
            ?? CursorDisplayArea(DisplayAreaFallback.Primary) ?? DisplayArea.Primary;
    }

    // Settings and History open on the display of the app in front, or under the pointer.
    internal DisplayArea ResolveInvocationDisplayArea() =>
        ForegroundDisplayArea() ?? CursorDisplayArea(DisplayAreaFallback.None) ?? DisplayArea.Primary;

    // The display of the window in front, or null when there is none or it is on no display.
    private static DisplayArea? ForegroundDisplayArea() => WindowDisplayArea(NativeMethods.GetForegroundWindow());

    private static DisplayArea? WindowDisplayArea(IntPtr window) => window == IntPtr.Zero || !NativeMethods.IsWindow(window) ? null
        : DisplayArea.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(window), DisplayAreaFallback.None);

    // The display under the pointer, or null when the pointer position is unavailable.
    private static DisplayArea? CursorDisplayArea(DisplayAreaFallback fallback) =>
        NativeMethods.GetCursorPos(out var cursor) ? DisplayArea.GetFromPoint(cursor, fallback) : null;

    private void ShowWaveformOverlay()
    {
        try
        {
            if (_overlay is null)
            {
                _overlay = new OverlayWindow(_transcriptPreviewEnabled);
                _overlay.LayoutChosen += ChooseOverlayLayout;
                _overlay.WhenClosed(() => _overlay = null);
            }
            var area = ResolveOverlayDisplayArea();
            _overlay.DisplayProvider = ResolveOverlayDisplayArea;
            _overlay.SetLayout(OverlayPreferences);
            _overlay.SetMode(_overlayMode, area);
            _overlay.SetTranscriptPreviewEnabled(_transcriptPreviewEnabled);
            _overlay.SetTechnicalDetailsEnabled(_technicalDetailsEnabled);
            _overlay.ActivateWithoutTakingFocus();
            if (_liveOverlay?.Resting == true) _liveOverlay.HidePreview();
            UpdateOverlayControls();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _overlay = null;
            ShowNotice(new AppNotice(Loc.T("The overlay preview could not open: {0}", exception.Message)));
        }
    }

    // Quick Launch was retired; its pins, usage, window and shortcut files are no longer read.
    private static void RemoveRetiredQuickLaunchFiles()
    {
        foreach (var name in new[] { "quick-launch-hotkeys.txt", "quick-launch-pins.json", "quick-launch-usage.json", "quick-launch-shortcuts.json", "quick-launch-window.json" })
        {
            try { File.Delete(WinUIProfile.DataPath(name)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AppDiagnostics.Write("app.quick-launch.cleanup-failed", ex); }
        }
    }

    private OverlayPreferences _layoutPreferences = OverlayPreferences.Default;
    private readonly Dictionary<string, string> _settingsValues = new();
    private OverlayPreferences OverlayPreferences => _layoutPreferences with { Mode = _overlayMode, LiveText = _transcriptPreviewEnabled, TechnicalDetails = _technicalDetailsEnabled };
    private static readonly string OverlayPreferencesPath = WinUIProfile.DataPath("overlay.json");
    private string? _overlayPreferencesError;
    private void LoadOverlayPreferences()
    {
        try
        {
            if (!File.Exists(OverlayPreferencesPath)) return;
            var preferences = OverlayPreferencesStore.Read(OverlayPreferencesPath);
            _layoutPreferences = preferences;
            _overlayMode = preferences.Mode; _transcriptPreviewEnabled = preferences.LiveText;
            _technicalDetailsEnabled = preferences.TechnicalDetails;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { _overlayPreferencesError = Loc.T("Could not load overlay preferences: {0}", ex.Message); }
    }
    private bool SaveOverlayPreferences(OverlayPreferences? preferences = null)
    {
        try
        {
            OverlayPreferencesStore.Save(OverlayPreferencesPath, preferences ?? OverlayPreferences);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _overlayPreferencesError = Loc.T("Could not save overlay preferences: {0}", ex.Message); return false; }
    }

    // The user moved the overlay itself or changed its size.
    private void ChooseOverlayLayout(Func<OverlayPreferences, OverlayPreferences> change)
    {
        if (ApplyOverlayPreferences(change(OverlayPreferences)) is { } error) ShowNotice(new AppNotice(error));
        else _settingsWindow?.SetPreferences(OverlayPreferences);
    }

    // Saves what the user chose for the display while dictating and shows it everywhere, or says why it could not be saved.
    private string? ApplyOverlayPreferences(OverlayPreferences preferences)
    {
        if (!SaveOverlayPreferences(preferences))
        {
            _settingsWindow?.SetPreferences(OverlayPreferences);
            return _overlayPreferencesError ?? Loc.T("Could not save overlay preferences.");
        }
        var modeChanged = _overlayMode != preferences.Mode || _layoutPreferences.Screen != preferences.Screen || _layoutPreferences.Anchor != preferences.Anchor
            || _layoutPreferences.Left != preferences.Left || _layoutPreferences.Right != preferences.Right || _layoutPreferences.Place != preferences.Place
            || _layoutPreferences.TextWidth != preferences.TextWidth || _layoutPreferences.Lines != preferences.Lines || _layoutPreferences.LiveTranscriptionFontSize != preferences.LiveTranscriptionFontSize;
        _layoutPreferences = preferences;
        _overlayMode = preferences.Mode;
        _transcriptPreviewEnabled = preferences.LiveText;
        _technicalDetailsEnabled = preferences.TechnicalDetails;
        RefreshOverlay();
        if (_overlay?.IsPreviewVisible == true)
        {
            // Position changes use the selected display and anchor.
            // A text-only toggle must not resize or move its lower block.
            _overlay.SetLayout(preferences);
            if (modeChanged)
                _overlay.SetMode(_overlayMode, ResolveOverlayDisplayArea());
            _overlay.SetTranscriptPreviewEnabled(_transcriptPreviewEnabled);
            _overlay.SetTechnicalDetailsEnabled(_technicalDetailsEnabled);
        }
        UpdateOverlayControls();
        return null;
    }

    internal void OpenSetup(bool returnToTray = false)
    {
        OpenSettings();
        _settingsWindow?.ShowSetup(returnToTray);
    }

    internal void OpenSettings()
    {
        if (_profileRestoreClosing) return;
        SuppressStartupWhatsNewForNavigation();
        if (_settingsWindow is null)
        {
            _settingsWindow = new SettingsWindow(OverlayPreferences, _settingsValues, () => _dictation.CurrentLevel);
            _settingsWindow.SetIntegrationsContent(_integrationSettingsHost!);
            _settingsWindow.ShowOngoingWork(_dictation, item => OpenSettingsPage(item.Page, item.Open));
            // The start page tells about waiting plugin updates.
            _ = _dictation.Packages.Updates.RefreshAutomaticallyAsync();
            _settingsWindow.CreateStartPage = CreateStartPage;
            _settingsWindow.ShowsDetail = SettingsPageDetail;
            _settingsWindow.ShowsStep = SettingsPageStep;
            _settingsWindow.NavigateIntegrationBack = NavigateIntegrationSettingsBack;
            _settingsWindow.CanLeaveIntegrationAsync = async () => await PluginsView.CanLeaveSettingsAsync() && (_history is null || await _history.CanLeaveAsync());
            _settingsWindow.PluginTitle = id => PluginsView.Installed.FirstOrDefault(plugin => plugin.Id == id).Title;
            _settingsWindow.SearchOf = SearchOf;
            _settingsWindow.HeadActionsOf = category => category == "Recorder" ? RecorderView.HeadActions : null;
            _settingsWindow.IntegrationRequested += ShowIntegrationPage;
            _settingsWindow.IntegrationDismissed += () => { _pluginQuery = ""; PluginsView.CloseSettingsPage(); };
            // Microphone access can change in the settings of Windows, which tell nobody.
            _settingsWindow.WhenActivated((_, args) => { if (args.WindowActivationState != WindowActivationState.Deactivated) LookForMicrophone(); });
            _settingsWindow.SetLiveTranscriptionAvailability(_dictation.SupportsLiveTranscription);
            _settingsWindow.CommitShortcut = (key, value) => { var error = ChangeGlobalShortcut(key, value); QueueNavigationStatus(); return error; };
            _settingsWindow.ShortcutProblem = _shortcutProblems.Of;
            _settingsWindow.CreateSetupWizard = (exit, step) => new SetupWizard(_settingsValues, exit,
                value => _closing || _profileRestoreClosing ? Loc.T("The app is shutting down.") : ChangeDictationHotkeys(value), () => _shortcutProblems.Of("MainDictationHotkeys"),
                _dictation, () => _ = _dictationInput?.SubmitAsync(TypeWhisper.Presentation.DictationInputAction.Toggle), step);
            var dictationSettings = new LiveDictationSettings(_dictation, _httpApi);
            DictationRecoveryView? recoveryView = null;
            _settingsWindow.ConfigureLiveSettings = (category, content, pickers) =>
            {
                dictationSettings.Configure(category, content, pickers);
                LiveLanguageSettings.Configure(category, content, pickers, AppLanguage.Store, RestartWhenIdleAsync);
                LiveThemeSettings.Configure(category, content, pickers, AppTheme.Store, RestartWhenIdleAsync);
                LiveApplicationUpdateSettings.Configure(category, content, pickers, ApplicationUpdates,
                    _dictation.Packages.Updates, PluginAutoUpdates, () => _dictation.CanChangeProvider, RestartWhenIdleAsync);
                if (category == "Account & about")
                {
                    var account = content.Children.OfType<AccountView>().Single();
                    account.OpenWhatsNew = OpenWhatsNew;
                    account.OpenPremium = () => _settingsWindow?.ShowCategory("Premium");
                }
                // The notice at the start leads here for all of them, also for the workflows, which have no row here.
                if (category == "Shortcuts" && BrokenShortcuts() is { Count: > 0 } broken)
                    content.Children.Insert(0, Look.Text(string.Join("\n", broken.Select(shortcut => shortcut.Line)), "DangerBrush"));
                if (category == "Files & recovery")
                {
                    content.Children.Clear(); pickers.Clear();
                    recoveryView ??= CreateRecoveryView();
                    content.Children.Add(recoveryView);
                    _ = recoveryView.PresentAsync();
                }
                if (category == "Privacy") content.Children.OfType<SettingsCard>().First().Children.Insert(0, HistoryWorkspaceRow());
            };
            _settingsWindow.WorkspaceChanged += SettingsPageChanged;
            _settingsWindow.WorkspaceBack = SettingsPageBack;
            _settingsWindow.WorkspacePage = SettingsPage;
            _settingsWindow.WhenClosed(() =>
            {
                // Preserve direct-close drains after the window reference is cleared.
                _closedSettingsImports = ShutdownSettingsImportsAsync();
                _settingsWindow?.DetachIntegrationsContent();
                CloseRecoveryView(recoveryView);
                _settingsWindow = null;
                // Closing the preview controls must release the demo microphone source.
                // The recording overlay is separate and continues to follow dictation.
                if (_overlay?.IsPreviewVisible == true) EndPreview_Click(this, new RoutedEventArgs());
            });
            _settingsWindow.SmallRequested += () => ShowSmall(ResolveInvocationDisplayArea());
            _settingsWindow.PreferencesChanged += preferences => { if (ApplyOverlayPreferences(preferences) is { } error) _settingsWindow?.ShowOverlaySaveError(error); };
            _settingsWindow.PreviewDismissed += () => { HideOverlayPreview(); RefreshOverlay(); };
            _settingsWindow.PausePreviewRequested += PausePreview_Click;
            _settingsWindow.PreviewRequested += (_, _) =>
            {
                if (_overlay?.IsPreviewVisible == true) EndPreview_Click(this, new RoutedEventArgs());
                else ShowWaveformOverlay();
            };
        }
        ShowNavigationStatus();
        _settingsWindow.SetPreferences(OverlayPreferences);
        _settingsWindow.SetPreviewVisible(_overlay?.IsPreviewVisible == true, _overlay?.IsPaused == true);
        _settingsWindow.ShowOn(ResolveInvocationDisplayArea());
        // Whoever opens the window mostly asks for a page right after this.
        _settingsWindow.ShowStartUnlessAsked();
    }

    internal void OpenAccount()
    {
        OpenSettings(); _settingsWindow!.ShowAccount();
    }

    private void OpenProviderSettings(string pluginId)
    {
        OpenSettings();
        _settingsWindow?.ShowCategory("plugin:" + pluginId);
    }



    private void PausePreview_Click(object? sender, EventArgs e)
    {
        _overlay?.TogglePaused();
        UpdateOverlayControls();
    }

    private void HideOverlayPreview()
    {
        _overlay?.HidePreview();
        _settingsWindow?.SetPreviewVisible(false);
    }

    private void EndPreview_Click(object sender, RoutedEventArgs e)
    {
        HideOverlayPreview();
        UpdateOverlayControls();
        RefreshOverlay();
    }

    private void UpdateOverlayControls()
    {
        _settingsWindow?.SetPreferences(OverlayPreferences);
        _settingsWindow?.SetPreviewVisible(_overlay?.IsPreviewVisible == true, _overlay?.IsPaused == true);
        _settingsWindow?.SetLiveTranscriptionAvailability(_dictation.SupportsLiveTranscription);
    }
}
