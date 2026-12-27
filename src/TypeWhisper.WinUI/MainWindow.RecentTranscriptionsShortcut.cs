using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class MainWindow
{
    private void InitializeRecentTranscriptionsShortcut() => _recentTranscriptionsShortcut = InitializeActionShortcut(GlobalShortcuts.RecentTranscriptions,
        OpenRecentTranscriptionsFromShortcut, 0x7A00, "recent-transcriptions-hotkeys.txt", Loc.T("Recent transcription shortcuts"), Loc.T("recent transcriptions"));

    private string? ChangeRecentTranscriptionsShortcut(string value) => ChangeActionShortcut(_recentTranscriptionsShortcut, Loc.T("Recent transcriptions"), value);

    private void OpenRecentTranscriptionsFromShortcut()
    {
        if (_closing || _profileRestoreClosing || ShortcutRecorder.AnyEditing) return;
        if (_flyout?.IsOpen == true) { CloseFlyout(); return; }
        if (ShortcutAdmission.Rejection(Loc.T("recent transcriptions"), ShortcutActionBusy || _dictation.Models.Busy) is { } refusal)
        { ShowActivationNotice(refusal); return; }
        // The small window for the app in front, on its display.
        _workflowPalette?.Dismiss();
        ToggleFlyout(ForegroundWindowHistory.TargetOf(ShortcutWindow));
    }
}
