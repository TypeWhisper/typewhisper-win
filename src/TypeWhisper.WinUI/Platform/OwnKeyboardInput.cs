namespace TypeWhisper.WinUI.Platform;

// Tags the keys TypeWhisper sends itself (paste, copy, media pause), so the dictation hook can
// skip those without also dropping shortcuts sent by gesture, macro or accessibility tools.
internal static class OwnKeyboardInput
{
    internal const uint Marker = 0x54575349;
    internal static bool Sent(uint flags, UIntPtr extra) => (flags & 0x10) != 0 && extra == Marker;

    // WM_HOTKEY carries no marker, so a key that is also a dictation shortcut, e.g. Play/Pause, is recognized by its time.
    private const long TickMilliseconds = 16, LongestSendMilliseconds = 1000;
    private const int Remembered = 16;
    private static readonly List<(int Key, long At)> _sending = [];

    /// <summary>Remembers a key press that is sent right after this call.</summary>
    /// <param name="now">The time on the clock of the input events, see InputEventTiming.Now.</param>
    internal static void Sending(int key, long now)
    {
        lock (_sending)
        {
            if (_sending.Count == Remembered) _sending.RemoveAt(0);
            _sending.Add((key, now));
        }
    }

    /// <summary>Whether a registered shortcut with this main key was triggered by a press TypeWhisper sent. Each press
    /// counts once, so the user's own press right after it still works.</summary>
    internal static bool Triggered(int key, long pressedAt)
    {
        lock (_sending)
        {
            var index = _sending.FindIndex(sent => sent.Key == key && pressedAt - sent.At is >= -TickMilliseconds and <= LongestSendMilliseconds);
            if (index < 0) return false;
            _sending.RemoveAt(index);
            return true;
        }
    }
}
