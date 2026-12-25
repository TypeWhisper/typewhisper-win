using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, (DictationHotkeyRegistration Registration, PersistedShortcut Settings)> _recordingShortcuts = [];

    private void DispatchRecordingShortcut(HybridHotkeyAction action)
    {
        // Setup asks the user to press the shortcut once, which should not start anything yet. A recording from its
        // last step still has to stop after going back.
        if (SetupWizard.PracticingShortcut && _dictationInput?.IsRecordingOrStarting != true) return;
        // Runs inside the keyboard hook callback: the coordinator takes the action right away, and
        // everything that refreshes the UI waits for the next dispatcher turn. Windows drops a hook
        // whose callback takes too long, without telling the app.
        AppDiagnostics.Write("shortcut." + action.ToString().ToLowerInvariant());
        if (action is HybridHotkeyAction.Start or HybridHotkeyAction.Toggle)
        {
            SuppressStartupWhatsNew(deferDismiss: true);
            DispatcherQueue.TryEnqueue(_dictation.ShowLoadingForDictationAttempt);
        }
        // A modifier chord such as Ctrl+Shift+Left emits Cancel after a rejected Start. Only
        // interrupt capture that this gesture owns, never processing, files or model work.
        if (action == HybridHotkeyAction.Cancel && _dictationInput?.IsRecordingOrStarting == true) _dictation.RequestCancel();
        _ = _dictationInput?.SubmitAsync(action switch
        {
            HybridHotkeyAction.Start => TypeWhisper.Presentation.DictationInputAction.Start,
            HybridHotkeyAction.Stop => TypeWhisper.Presentation.DictationInputAction.Stop,
            HybridHotkeyAction.Cancel => TypeWhisper.Presentation.DictationInputAction.Cancel,
            _ => TypeWhisper.Presentation.DictationInputAction.Toggle
        });

    }

    // A shortcut start the session refuses logs why, since the user sees nothing happen.
    private bool CanStartDictation(Func<string?> sessionRefusal)
    {
        var refusal = DictationHotkeysPaused ? "shortcuts-paused" : sessionRefusal();
        if (refusal is not null) AppDiagnostics.Write("dictation.start-refused reason=" + refusal);
        return refusal is null;
    }

    private void InitializeRecordingShortcuts()
    {
        if (_closing || _profileRestoreClosing) return;
        var id = 0x8200;
        foreach (var (key, mode) in new[] { (GlobalShortcuts.PushToTalk, RecordingMode.Hold), (GlobalShortcuts.ToggleOnly, RecordingMode.Toggle), (GlobalShortcuts.HoldOnly, RecordingMode.Hold) })
        {
            // These shortcuts are unassigned by default; each hooks the keyboard only while it has a binding.
            var registration = new DictationHotkeyRegistration(this, DispatchRecordingShortcut,
                () => _dictationInput?.IsRecordingOrStarting == true, () => mode, () => DictationHotkeysPaused, id, hookWithoutBinding: false);
            id += 0x200;
            var settings = new PersistedShortcut(WinUIProfile.DataPath(key + ".txt"),
                registration, value => ValidateRecordingShortcut(key, value), Loc.T("Recording shortcuts"));
            _recordingShortcuts.Add(key, (registration, settings));
            var error = settings.Initialize();
            _settingsValues[key] = settings.Value;
            if (error is not null) ShowActivationNotice(error);
        }
    }

    private string? ValidateRecordingShortcut(string key, string value)
    {
        foreach (var chord in ShortcutRules.Split(value))
            if (ShortcutRules.Validate(chord, true) is { } error) return error;
        return ShortcutConflict(key, value);
    }

    private string? ChangeRecordingShortcut(string key, string value)
    {
        if (_closing || _profileRestoreClosing) return Loc.T("The app is shutting down.");
        if (_dictationInput?.IsRecordingOrStarting == true) return Loc.T("Finish recording before changing its shortcut.");
        if (!_recordingShortcuts.TryGetValue(key, out var entry)) return Loc.T("Wait for shortcut initialization to finish.");
        var error = entry.Settings.Save(WorkflowShortcutCatalog.Canonical(value));
        _settingsValues[key] = entry.Settings.Value;
        // A hook installed now would run before the Esc/Enter hook, so a held shortcut would see Enter first.
        // If moving that hook fails, the shortcut still applies, and Settings shows why Esc or Enter may not work.
        if (entry.Registration.HookInstalledByLastChange && MoveDictationKeyHookToFront() is { } reorderError) error ??= reorderError;
        return error;
    }

    private void DisposeRecordingShortcuts()
    {
        foreach (var entry in _recordingShortcuts.Values) entry.Registration.Dispose();
        _recordingShortcuts.Clear();
    }
}
