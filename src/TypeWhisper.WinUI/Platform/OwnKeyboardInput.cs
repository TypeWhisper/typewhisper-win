namespace TypeWhisper.WinUI.Platform;

// Tags the keys TypeWhisper sends itself (paste, copy, media pause), so the dictation hook can
// skip those without also dropping shortcuts sent by gesture, macro or accessibility tools.
internal static class OwnKeyboardInput
{
    internal const uint Marker = 0x54575349;
    internal static bool Sent(uint flags, UIntPtr extra) => (flags & 0x10) != 0 && extra == Marker;

    // The modifier bits of RegisterHotKey.
    internal const uint Alt = 1, Control = 2, Shift = 4, Windows = 8;
    internal static uint Modifier(int key) => key switch
    {
        0x12 or 0xA4 or 0xA5 => Alt,
        0x11 or 0xA2 or 0xA3 => Control,
        0x10 or 0xA0 or 0xA1 => Shift,
        0x5B or 0x5C => Windows,
        _ => 0
    };

    // WM_HOTKEY carries no marker, so a key that is also a dictation shortcut, e.g. Play/Pause, is recognized by its
    // time and its modifiers: Ctrl+V sent for a paste is not the Ctrl+Alt+V the user presses right after it.
    private const long TickMilliseconds = 16, LongestSendMilliseconds = 1000;
    private const int Remembered = 16;
    private static readonly List<(int Key, uint Modifiers, long At)> _sending = [];

    /// <summary>Remembers a key press that is sent right after this call.</summary>
    /// <param name="modifiers">Every modifier that is down with it, sent or held by the user.</param>
    /// <param name="now">The time on the clock of the input events, see InputEventTiming.Now.</param>
    internal static void Sending(int key, uint modifiers, long now)
    {
        lock (_sending)
        {
            if (_sending.Count == Remembered) _sending.RemoveAt(0);
            _sending.Add((key, modifiers, now));
        }
    }

    /// <summary>Whether a registered shortcut was triggered by a press TypeWhisper sent. Each press
    /// counts once, so the user's own press right after it still works.</summary>
    internal static bool Triggered(int key, uint modifiers, long pressedAt)
    {
        lock (_sending)
        {
            var index = _sending.FindIndex(sent => sent.Key == key && sent.Modifiers == modifiers
                && pressedAt - sent.At is >= -TickMilliseconds and <= LongestSendMilliseconds);
            if (index < 0) return false;
            _sending.RemoveAt(index);
            return true;
        }
    }
}
