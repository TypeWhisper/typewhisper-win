using Microsoft.UI.Dispatching;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    private DictationKeyHook? _dictationKeyHook;
    private readonly EscapeCancelConfirmation _escapeConfirmation = new();
    private DispatcherQueueTimer? _escapeWarningTimer;
    private DispatcherQueueTimer? _cancelledBannerTimer;
    private DispatcherQueueTimer? _heldKeyTimer;
    private bool _dictationHooks;
    private bool _keyHookFailureShown;
    private Task? _observedInput;

    // Null while Escape belongs to the focused app. With Disabled the hook never owns Escape, so a game or
    // any other app gets the press and its release, and a pending Double warning is dropped.
    // In the small window Escape closes a list or the window, and Enter chooses.
    private EscapeCancelTarget? EscapeCancelTarget => _closing || _profileRestoreClosing || FlyoutInFront ? null
        : EscapeCancellation.Target(_dictation.EscapeCancelPreferences.Current,
            _dictationInput?.IsRecordingOrStarting == true ? TypeWhisper.Presentation.EscapeCancelTarget.Recording
            : _dictation.CanCancelProcessing ? TypeWhisper.Presentation.EscapeCancelTarget.Processing : null);

    private void InitializeEscapeCancel()
    {
        if (_closing || _profileRestoreClosing) return;
        _dictationKeyHook = new(() => EscapeCancelTarget is not null, () => DispatcherQueue.TryEnqueue(HandleEscapeCancel),
            EnterSubmitAvailable, SubmitDictationWithEnter, HeldByDictationShortcut,
            () => AppDiagnostics.Write("shortcut.enter-passed decision=modifiers"));
        _escapeWarningTimer = OneShotTimer(EscapeCancelConfirmation.WindowMilliseconds + 50, ObserveEscapeCancelTarget);
        _cancelledBannerTimer = OneShotTimer(EscapeCancelConfirmation.BannerMilliseconds, () => _dictation.Cancelled = false);
        _heldKeyTimer = OneShotTimer(250, RemoveDictationHooks);
        // The dictation can also start and end without a shortcut, e.g. through the API or the tray.
        _dictation.Changed += () => DispatcherQueue.TryEnqueue(() => { ObserveEscapeCancelTarget(); UpdateDictationHooks(); });
        UpdateDictationHooks();
    }

    private bool DictationRunning => _dictationInput?.IsRecordingOrStarting == true || _dictation.IsRecording || _dictation.CanCancelProcessing;

    /// <summary>Keeps the dictation's keyboard hooks installed from its start until its processing has ended, and only then.</summary>
    private void UpdateDictationHooks()
    {
        if (_closing || _profileRestoreClosing) return;
        if (!DictationRunning)
        {
            // This can run inside a hook callback, so a hook is never removed right here.
            if (_dictationHooks) DispatcherQueue.TryEnqueue(RemoveDictationHooks);
            return;
        }
        if (!_dictationHooks) AppDiagnostics.Write("shortcut.dictation-hooks.installed");
        _dictationHooks = true;
        foreach (var registration in DictationRegistrations)
            if (registration.ObserveDictation(true) is not null) AppDiagnostics.Write("shortcut.hook.failed");
        // Last, so it is called first: a consumed Esc or Enter never reaches the gesture state of the shortcuts.
        if (_dictationKeyHook?.Install() is { } error)
        {
            AppDiagnostics.Write("escape.hook.failed", new System.ComponentModel.Win32Exception(error));
            if (!_keyHookFailureShown)
                ShowActivationNotice(Loc.T("Esc cannot cancel dictation and Enter cannot submit it in this session. Use the dictation shortcut or restart TypeWhisper."));
            _keyHookFailureShown = true;
        }
        // A start that is refused or fails can end without the session reporting a change.
        if (_dictationInput?.Completion is { IsCompleted: false } input && input != _observedInput) _ = UpdateAfterAsync(_observedInput = input);
    }

    private async Task UpdateAfterAsync(Task input)
    {
        await input;
        UpdateDictationHooks();
    }

    private void RemoveDictationHooks()
    {
        if (_closing || _profileRestoreClosing || DictationRunning) return;
        foreach (var registration in DictationRegistrations) registration.ObserveDictation(false);
        if (_dictationKeyHook?.Remove() == false) { _heldKeyTimer?.Start(); return; }
        if (_dictationHooks) AppDiagnostics.Write("shortcut.dictation-hooks.removed");
        _dictationHooks = false;
    }

    private IEnumerable<DictationHotkeyRegistration> DictationRegistrations =>
        (_dictationHotkey is { } main ? new[] { main } : []).Concat(_recordingShortcuts.Values.Select(entry => entry.Registration));

    private void ReportShortcutError(string error)
    {
        if (!_closing && !_profileRestoreClosing) ShowNotice(new AppNotice(error));
    }

    private bool EnterSubmitAvailable()
    {
        if (_closing || _profileRestoreClosing || FlyoutInFront || _dictationInput?.IsRecordingOrStarting != true) return false;
        if (_dictation.CanRequestSubmit) return true;
        // Only Enter during a recording is logged, never which other keys are typed.
        AppDiagnostics.Write("shortcut.enter-passed decision=" + _dictation.SubmitUnavailableReason.ToLowerInvariant());
        return false;
    }

    // Runs inside the keyboard hook callback, like a stop shortcut: the coordinator takes the stop right away.
    private void SubmitDictationWithEnter()
    {
        if (!_dictation.RequestSubmit()) return;
        AppDiagnostics.Write("shortcut.enter-submit");
        _ = _dictationInput?.SubmitAsync(TypeWhisper.Presentation.DictationInputAction.Stop);
    }

    private bool HeldByDictationShortcut(int key) => _dictationHotkey?.HoldsKey(key) == true
        || _recordingShortcuts.Values.Any(entry => entry.Registration.HoldsKey(key));

    private DispatcherQueueTimer OneShotTimer(long milliseconds, Action tick)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => tick();
        return timer;
    }

    private async void HandleEscapeCancel()
    {
        var behavior = _dictation.EscapeCancelPreferences.Current;
        if (EscapeCancelTarget is not { } target) return;
        if (_escapeConfirmation.Press(target, behavior, Environment.TickCount64) == EscapeCancelDecision.Warn)
        {
            _dictation.CancelWarning = target == TypeWhisper.Presentation.EscapeCancelTarget.Recording
                ? Loc.T("Press Esc again to cancel recording") : Loc.T("Press Esc again to cancel transcription");
            // Start() alone does not restart a running DispatcherQueueTimer.
            _escapeWarningTimer?.Stop();
            _escapeWarningTimer?.Start();
            return;
        }
        _escapeWarningTimer?.Stop();
        _dictation.CancelWarning = null;
        try
        {
            if (target == TypeWhisper.Presentation.EscapeCancelTarget.Recording)
            {
                _dictation.RequestCancel();
                if (_dictationInput is { } input) await input.SubmitAsync(TypeWhisper.Presentation.DictationInputAction.Cancel);
            }
            else if (_dictation.CanCancelProcessing) await _dictation.CancelAsync();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("escape.cancel.failed", ex);
            if (!_closing) ShowNotice(new AppNotice(Loc.T("Could not finish cancellation. Try again.")));
            return;
        }
        // Escape cancels dictation only; a selected-text workflow keeps its own cancel shortcut.
        if (_closing || behavior == EscapeCancelBehavior.Instant || _dictation.OverlayState.Phase != DictationPhase.Idle) return;
        _dictation.Cancelled = true;
        _cancelledBannerTimer?.Stop();
        _cancelledBannerTimer?.Start();
    }

    private void ObserveEscapeCancelTarget()
    {
        if (_escapeConfirmation.Observe(EscapeCancelTarget, Environment.TickCount64)) _dictation.CancelWarning = null;
        if (_escapeConfirmation.Armed is null) _escapeWarningTimer?.Stop();
        // A new dictation replaces the banner of the cancelled one.
        if (_dictation.Cancelled && _dictation.OverlayState.Phase != DictationPhase.Idle)
        {
            _cancelledBannerTimer?.Stop();
            _dictation.Cancelled = false;
        }
    }

    private void DisposeEscapeCancel()
    {
        _escapeWarningTimer?.Stop();
        _cancelledBannerTimer?.Stop();
        _heldKeyTimer?.Stop();
        _dictationKeyHook?.Dispose();
    }
}
