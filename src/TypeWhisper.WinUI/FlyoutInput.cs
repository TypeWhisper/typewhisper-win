namespace TypeWhisper.WinUI;

/// <summary>The keys of the small window that need more than their key code.</summary>
internal static class FlyoutKeys
{
    internal const int Insertions = 9;

    /// <summary>
    /// The row that Ctrl and a digit insert, or null. AltGr is Ctrl and Alt for Windows and types characters on many
    /// keyboards, and Shift belongs to other shortcuts, so neither counts.
    /// </summary>
    internal static int? InsertedRow(int key, bool control, bool alt, bool shift) => !control || alt || shift ? null : key switch
    {
        >= 0x31 and <= 0x39 => key - 0x31,
        >= 0x61 and <= 0x69 => key - 0x61,
        _ => null
    };

    /// <summary>
    /// The keys that would do something in the target app if they were still down: Shift, Ctrl, Alt, the Windows keys,
    /// Enter and the digits, which repeat while they are held.
    /// </summary>
    internal static bool Held(Func<int, bool> down) => new[] { 0x0D, 0x10, 0x11, 0x12, 0x5B, 0x5C }.Any(down)
        || Enumerable.Range(0x30, 10).Any(down) || Enumerable.Range(0x60, 10).Any(down);
}

/// <summary>
/// A click on the tray icon takes the focus from the open window, which closes it, before the click itself arrives.
/// Without remembering that, the second click would open the window again instead of closing it.
/// </summary>
internal sealed class FlyoutToggle
{
    // Windows reports the press on the icon right after the window lost the focus to it.
    private const long ReportMilliseconds = 400;
    // Longer than anyone holds a click, shorter than the way back to the icon.
    private const long PressMilliseconds = 1500;
    private long? _lostFocus, _closing;

    /// <summary>The window closed because it lost the focus.</summary>
    internal void LostFocus(long now) => _lostFocus = now;

    /// <summary>The mouse went down on the icon.</summary>
    /// <param name="open">Whether the window is still open, because Windows did not take the focus or has yet to say so.</param>
    internal void Pressed(bool open, long now)
    {
        _closing = open || _lostFocus is { } lost && now - lost is >= 0 and <= ReportMilliseconds ? now : null;
        _lostFocus = null;
    }

    /// <summary>Whether this click on the icon opens the window. A click that already closed it does not.</summary>
    internal bool Opens(long now)
    {
        var closing = _closing;
        _closing = null;
        return closing is not { } at || now - at is < 0 or > PressMilliseconds;
    }
}

/// <summary>
/// Lets one text at a time go to another app. A held Enter chooses again while the first choice still waits for the key.
/// </summary>
internal sealed class SingleDelivery
{
    /// <summary>Whether a text is on its way.</summary>
    internal bool Running { get; private set; }

    /// <summary>Delivers a text, or does nothing while another one is on its way.</summary>
    internal async Task RunAsync(Func<Task> deliver)
    {
        if (Running) return;
        Running = true;
        try { await deliver(); }
        finally { Running = false; }
    }
}

/// <summary>
/// The workflow in the small window. While a dictation records, the field stands for that dictation, otherwise for the
/// next one. A choice for one of them never changes the other.
/// </summary>
internal sealed class FlyoutWorkflow
{
    /// <summary>The entry that leaves the choice to the rules.</summary>
    internal const string Automatic = "auto";

    /// <summary>The workflow the next dictation starts with, or null when the rules decide.</summary>
    internal string? NextId { get; set; }

    /// <summary>Whether the field stands for the dictation that records.</summary>
    internal bool Running { get; private set; }

    /// <summary>Says for which dictation the field stands now. True when that changed, so an open list no longer counts.</summary>
    internal bool StandFor(bool recording)
    {
        var changed = Running != recording;
        Running = recording;
        return changed;
    }

    /// <summary>Takes a choice for the dictation the field stands for.</summary>
    /// <param name="running">Hands the running dictation to a workflow, or with null back to its rule.</param>
    /// <returns>False when the running dictation does not take it, for example because it has just ended.</returns>
    internal bool Choose(string id, Func<string?, bool> running)
    {
        var chosen = id == Automatic ? null : id;
        if (Running) return running(chosen);
        NextId = chosen;
        return true;
    }
}

/// <summary>Puts text into another app after a key press chose it.</summary>
internal static class ReleasedInsertion
{
    private const int Attempts = 80;

    /// <summary>
    /// Waits until the keys that chose the text are up, and only then brings the target to the front. The other way
    /// round, the app would get them: Ctrl+3 changes the tab of a browser, and a held Enter adds lines.
    /// </summary>
    /// <returns>False when the keys stay down, the window went away or the target took nothing.</returns>
    internal static async Task<bool> RunAsync(Func<bool> held, Func<Task> wait, Func<bool> current, Func<Task<bool>> activate, Func<Task<bool>> insert)
    {
        for (var attempt = 0; held(); attempt++)
        {
            if (attempt == Attempts || !current()) return false;
            await wait();
        }
        return current() && await activate() && current() && await insert();
    }
}
