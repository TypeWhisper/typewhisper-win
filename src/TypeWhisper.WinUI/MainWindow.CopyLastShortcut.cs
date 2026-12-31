using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    private void InitializeCopyLastShortcut() => _copyLastShortcut = InitializeActionShortcut(GlobalShortcuts.CopyLastTranscription,
        () => _ = CopyLastTranscriptionAsync(), 0x7C00, "copy-last-transcription-hotkeys.txt", Loc.T("Copy last transcription shortcuts"), Loc.T("copy-last"));

    private string? ChangeCopyLastShortcut(string value) => ChangeActionShortcut(_copyLastShortcut, Loc.T("Copy-last"), value);

    private async Task CopyLastTranscriptionAsync()
    {
        var blocked = _closing || _profileRestoreClosing || ShortcutRecorder.AnyEditing;
        var last = _dictation.LastCompletedDictation;
        var result = await LastDictationCopy.ExecuteAsync(last, blocked, ShortcutActionBusy, text => ClipboardText.TrySetAsync(text));
        if (_closing || result == LastDictationCopyResult.Ignored) return;
        if (result == LastDictationCopyResult.Copied)
        {
            // A global copy action must not steal focus from the destination app.
            ShowNotice(new AppNotice(Loc.T("Last dictation copied."), IsError: false, Duration: TimeSpan.FromSeconds(3)));
            return;
        }
        if (result == LastDictationCopyResult.ClipboardUnavailable)
        {
            OfferText(Loc.T("Could not access the clipboard. Try copying the last dictation again."), last!.Text);
            return;
        }
        var message = result switch
        {
            LastDictationCopyResult.Busy => Loc.T("Finish the current operation before copying the last dictation."),
            _ => Loc.T("No completed dictation in this session yet. Dictate once, then use this shortcut.")
        };
        ShowActivationNotice(message);
    }
}
