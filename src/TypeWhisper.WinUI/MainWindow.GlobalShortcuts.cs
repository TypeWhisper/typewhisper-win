using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    private ActionShortcut? _cancelProcessingShortcut;
    private ActionShortcut? _recentTranscriptionsShortcut;
    private ActionShortcut? _copyLastShortcut;
    private ActionShortcut? _pasteLastShortcut;
    private ActionShortcut? _readLastShortcut;
    private ActionShortcut? _workflowPaletteShortcut;
    private ActionShortcut? _recorderShortcut;

    // One settings contract covers every shortcut; SettingsWindow does not know their owners.
    private string? ChangeGlobalShortcut(string key, string value) => key switch
    {
        GlobalShortcuts.MainDictation => ChangeDictationHotkeys(value),
        GlobalShortcuts.CancelProcessing => ChangeActionShortcut(_cancelProcessingShortcut, Loc.T("Cancel"), value),
        GlobalShortcuts.RecentTranscriptions => ChangeRecentTranscriptionsShortcut(value),
        GlobalShortcuts.CopyLastTranscription => ChangeCopyLastShortcut(value),
        GlobalShortcuts.PasteLastTranscription => ChangePasteLastShortcut(value),
        GlobalShortcuts.ReadLastTranscription => ChangeReadLastShortcut(value),
        GlobalShortcuts.WorkflowPalette => ChangeWorkflowPaletteShortcut(value),
        GlobalShortcuts.Recorder => ChangeRecorderShortcut(value),
        GlobalShortcuts.PushToTalk or GlobalShortcuts.ToggleOnly or GlobalShortcuts.HoldOnly => ChangeRecordingShortcut(key, value),
        _ when FindModuleHotkeyAction(key) is { } action => ChangeActionShortcut(_moduleShortcuts.GetValueOrDefault(action.Id), action.Title, value),
        _ => throw new ArgumentException("Unknown global shortcut.", nameof(key))
    };

    // The chords each global shortcut has registered right now; unregistered shortcuts have none.
    private string RegisteredShortcut(string key) => key switch
    {
        GlobalShortcuts.MainDictation => _dictationHotkey?.Value ?? "",
        GlobalShortcuts.CancelProcessing => _cancelProcessingShortcut?.Value ?? "",
        GlobalShortcuts.Recorder => _recorderShortcut?.Value ?? "",
        GlobalShortcuts.WorkflowPalette => _workflowPaletteShortcut?.Value ?? "",
        GlobalShortcuts.RecentTranscriptions => _recentTranscriptionsShortcut?.Value ?? "",
        GlobalShortcuts.ReadLastTranscription => _readLastShortcut?.Value ?? "",
        GlobalShortcuts.CopyLastTranscription => _copyLastShortcut?.Value ?? "",
        GlobalShortcuts.PasteLastTranscription => _pasteLastShortcut?.Value ?? "",
        GlobalShortcuts.Workflows => _workflowShortcuts?.ActiveValue ?? "",
        _ when FindModuleHotkeyAction(key) is { } action => _moduleShortcuts.GetValueOrDefault(action.Id)?.Value ?? "",
        _ => _recordingShortcuts.TryGetValue(key, out var recording) ? recording.Registration.Value : ""
    };

    // Every shortcut assignment, including saved values loaded at startup, goes through this one check.
    private string? ShortcutConflict(string key, string value) =>
        GlobalShortcuts.FindConflict(key, WorkflowShortcutCatalog.Canonical(value), RegisteredShortcut, _moduleGlobalShortcuts);

    private ActionShortcut? InitializeActionShortcut(string key, Action callback, int idBase, string fileName, string displayName, string name)
    {
        if (_closing || _profileRestoreClosing) return null;
        var shortcut = new ActionShortcut(this, key, () => { SuppressStartupWhatsNew(); BesideLiveText(callback); }, idBase, fileName, displayName, name, ShortcutConflict);
        var error = shortcut.Initialize();
        ShortcutLoaded(key, shortcut.Value, shortcut.Saved, shortcut.Refused, error);
        return shortcut;
    }

    // name starts "… shortcuts are unavailable" while startup has not registered the shortcut yet.
    private string? ChangeActionShortcut(ActionShortcut? shortcut, string name, string value)
    {
        if (_closing || _profileRestoreClosing) return Loc.T("The app is shutting down.");
        if (shortcut is null) return Loc.T("{0} shortcuts are unavailable. Wait for startup to finish or restart.", name);
        var error = shortcut.Save(WorkflowShortcutCatalog.Canonical(value));
        ShortcutChanged(shortcut.Key, shortcut.Value, shortcut.Saved, shortcut.Refused, error);
        return error;
    }

    // The text beside a running recording uses the engine a few seconds at a time. A shortcut gets it back first instead of being refused.
    private void BesideLiveText(Action callback)
    {
        if (_dictation.LivePartRuns) _ = WaitAsync(NativeMethods.GetForegroundWindow());
        else callback();

        async Task WaitAsync(IntPtr window)
        {
            await _dictation.YieldLivePartAsync();
            if (_closing) return;
            // The user may be in another window by now, but the shortcut belongs to the one it was pressed in.
            _shortcutPressedIn = window;
            try { callback(); }
            finally { _shortcutPressedIn = null; }
        }
    }

    private IntPtr? _shortcutPressedIn;

    // The window a shortcut was pressed in. Only its action asks for it, before it waits for anything.
    private IntPtr ShortcutWindow => _shortcutPressedIn ?? NativeMethods.GetForegroundWindow();

    // Startup, recording, provider changes and running workflows keep shortcut actions from interfering.
    private bool ShortcutActionBusy => _dictationInitialization is not { IsCompleted: true } || !_dictation.CanChangeProvider
        || _dictationInput?.IsRecordingOrStarting == true || _workflowTask is { IsCompleted: false };

    // Dictation and workflow shortcuts have their own lifetimes; every other global shortcut stops here.
    private void DisposeShortcutRegistrations()
    {
        _cancelProcessingShortcut?.Dispose();
        _recentTranscriptionsShortcut?.Dispose();
        _workflowPaletteShortcut?.Dispose();
        DisposeRecordingShortcuts();
        _recorderShortcut?.Dispose();
        _copyLastShortcut?.Dispose();
        _pasteLastShortcut?.Dispose();
        _foregroundHistory.Dispose();
        _readLastShortcut?.Dispose();
        DisposeModuleShortcuts();
    }
}
