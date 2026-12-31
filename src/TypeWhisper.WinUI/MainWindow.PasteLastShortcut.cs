using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    // Watches from the first moment: the small window opens long before the shortcuts exist and needs the app in front.
    private readonly ForegroundWindowHistory _foregroundHistory = new();

    private void InitializePasteLastShortcut()
    {
        if (_closing || _profileRestoreClosing) return;
        // A plugin's app shows the dictation only while it is in front, so switching windows can hand the indicator back.
        _foregroundHistory.Changed += () => { if (_dictation.ShowsTargetIndicator != _targetIndicatorShown) UpdateLiveDictation(); };
        // The shortcut pastes into the app window it was pressed in.
        _pasteLastShortcut = InitializeActionShortcut(GlobalShortcuts.PasteLastTranscription,
            () => _ = PasteLastTranscriptionAsync(ForegroundWindowHistory.TargetOf(ShortcutWindow), activate: false), 0x8A00,
            "paste-last-transcription-hotkeys.txt", Loc.T("Paste last transcription shortcuts"), Loc.T("paste-last"));
    }

    private string? ChangePasteLastShortcut(string value) => ChangeActionShortcut(_pasteLastShortcut, Loc.T("Paste-last"), value);

    // The tray menu takes the foreground, so it pastes into the last app window used before.
    internal void PasteLastTranscriptionFromTray() => _ = PasteLastTranscriptionAsync(_foregroundHistory.LastTarget, activate: true);
    internal void CopyLastTranscriptionFromTray() => _ = CopyLastTranscriptionAsync();
    internal void ReadLastTranscriptionFromTray() => ReadLastTranscription();

    private async Task PasteLastTranscriptionAsync(PasteTarget? target, bool activate)
    {
        var blocked = _closing || _profileRestoreClosing || ShortcutRecorder.AnyEditing;
        var busy = ShortcutActionBusy;
        var last = _dictation.LastCompletedDictation;
        LastDictationPasteResult result;
        try { result = await _dictation.PasteLastCompletedAsync(target, activate, blocked, busy); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("shortcut.paste-last.failed", ex);
            result = LastDictationPasteResult.NotPasted;
        }
        if (_closing || result == LastDictationPasteResult.Ignored) return;
        if (result == LastDictationPasteResult.Pasted)
        {
            // A global paste action must not steal focus from the destination app.
            return;
        }
        var message = result switch
        {
            LastDictationPasteResult.Busy => Loc.T("Finish the current operation before pasting the last dictation."),
            LastDictationPasteResult.Empty => Loc.T("No completed dictation in this session yet. Dictate once, then use this shortcut."),
            LastDictationPasteResult.NoTarget => Loc.T("Click into the app you want to paste into, then try again."),
            LastDictationPasteResult.UnconfirmedClipboardChanged => Loc.T("Check whether the text arrived. You copied something else meanwhile, so the clipboard was left alone."),
            LastDictationPasteResult.Unconfirmed => Loc.T("Check whether the text arrived. It is also on the clipboard."),
            _ => Loc.T("Could not paste the last dictation. Release all keys, click into a text field and try again, or use Copy last transcription.")
        };
        // The text is not on the clipboard, so the notice brings it along.
        if (last is not null && result is LastDictationPasteResult.NotPasted or LastDictationPasteResult.UnconfirmedClipboardChanged) OfferText(message, last!.Text);
        else ShowActivationNotice(message);
    }
}
