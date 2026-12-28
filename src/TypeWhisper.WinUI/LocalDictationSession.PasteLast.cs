using System.Runtime.InteropServices;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

internal sealed partial class LocalDictationSession
{
    // Uses the dictation paste path, so the previous clipboard is restored afterwards unless Preserve clipboard content is off.
    // activate brings back a window that lost the foreground to the tray menu.
    internal async Task<LastDictationPasteResult> PasteLastCompletedAsync(PasteTarget? target, bool activate, bool blocked, bool busy)
    {
        if (_disposed || blocked) return LastDictationPasteResult.Ignored;
        if (busy || !await _gate.WaitAsync(0)) return LastDictationPasteResult.Busy;
        try
        {
            // Turning Preserve clipboard content on still applies to this paste; turning it off does not.
            var outputAtStart = OutputPreferences.Current;
            var unconfirmed = false;
            var result = await LastDictationPaste.RunAsync(LastCompletedDictation, _disposed, _audio.IsRecording, target is not null, async text =>
            {
                var destination = target!.Value;
                var window = destination.Window;
                if (activate && !await ActivateAsync(window)) return false;
                // A global shortcut fires while its modifiers are still held; Ctrl+V must not combine with them.
                for (var attempt = 0; attempt < 80 && ModifiersHeld(); attempt++) await Task.Delay(25);
                // Exit, profile restore or the target app closing may have happened during the waits above.
                if (_disposed || !destination.IsCurrent) return false;
                var insertion = await _inserter.InsertAsync(text, window, () => !_disposed && destination.IsCurrent,
                    preserveClipboard: () => outputAtStart.RestrictedBy(OutputPreferences.Current).PreserveClipboard);
                unconfirmed = !insertion.Inserted && insertion.TextOnClipboard;
                return insertion.Inserted;
            });
            return result == LastDictationPasteResult.NotPasted && unconfirmed ? LastDictationPasteResult.Unconfirmed : result;
        }
        finally { _gate.Release(); }
    }

    // Brings back the window the workflow palette or the small window was opened from and pastes into it. Its selection
    // is still active there, so the text replaces it. The clipboard follows Preserve clipboard content, as after dictation.
    // released runs once the keys that chose the text are up, right before the window comes to the front. The result is
    // Unconfirmed when Ctrl+V was sent and nothing shows that the text arrived; it is on the clipboard then.
    internal async Task<LastDictationPasteResult> InsertIntoAsync(string text, PasteTarget target, Action? released = null)
    {
        if (_disposed || string.IsNullOrEmpty(text) || !await _gate.WaitAsync(0)) return LastDictationPasteResult.NotPasted;
        try
        {
            var outputAtStart = OutputPreferences.Current;
            ClipboardInsertion insertion = default;
            var inserted = await ReleasedInsertion.RunAsync(() => FlyoutKeys.Held(key => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0),
                () => Task.Delay(25), () => !_disposed && target.IsCurrent,
                () => { released?.Invoke(); return ActivateAsync(target.Window); },
                async () => (insertion = await _inserter.InsertAsync(text, target.Window, () => !_disposed && target.IsCurrent,
                    preserveClipboard: () => outputAtStart.RestrictedBy(OutputPreferences.Current).PreserveClipboard)).Inserted);
            return inserted ? LastDictationPasteResult.Pasted
                : insertion.TextOnClipboard ? LastDictationPasteResult.Unconfirmed : LastDictationPasteResult.NotPasted;
        }
        finally { _gate.Release(); }
    }

    private static async Task<bool> ActivateAsync(IntPtr target)
    {
        if (NativeMethods.IsIconic(target)) ShowWindow(target, 9);
        NativeMethods.SetForegroundWindow(target);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (NativeMethods.GetForegroundWindow() == target) return true;
            await Task.Delay(50);
        }
        return false;
    }

    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr window, int command);
}
