using global::Windows.ApplicationModel.DataTransfer;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

internal static class ClipboardText
{
    private static int _latest;

    /// <summary>Copies the text, and tries again for a moment while another app uses the clipboard. Callers must only report
    /// a copy that succeeded. Runs on the UI thread without blocking it.</summary>
    /// <param name="text">The text.</param>
    /// <param name="unasked">For a copy the user did not ask for, such as the text of a paste that failed. It stays out of
    /// clipboard history and the cloud clipboard but still pastes with Ctrl+V, and it gives way to anything that reaches the
    /// clipboard while it waits.</param>
    internal static Task<bool> TrySetAsync(string text, bool unasked = false)
    {
        var turn = ++_latest;
        var before = NativeMethods.GetClipboardSequenceNumber();
        // A later copy wins over one that still waits.
        return ClipboardRetry.RunAsync(() => TrySet(text, unasked), () => turn == _latest && (!unasked || NativeMethods.GetClipboardSequenceNumber() == before));
    }

    private static bool TrySet(string text, bool excludeFromHistory)
    {
        try
        {
            var data = new DataPackage();
            data.SetText(text);
            // SetContentWithOptions reports a clipboard held by another process by returning false, not by throwing.
            if (excludeFromHistory)
                return Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false });
            Clipboard.SetContent(data);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }
}
