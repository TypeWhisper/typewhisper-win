namespace TypeWhisper.Presentation;

/// <summary>
/// The small window of the tray icon can be open while a dictation runs. It then has the focus, but the text belongs to
/// the app in which the dictation started. This brings that app back before the text is inserted. Used on the UI thread only.
/// </summary>
/// <param name="covered">Whether the small window is in front.</param>
/// <param name="uncover">Closes the small window.</param>
/// <param name="held">Whether a key is still down that the app would get, such as the Enter that stopped the dictation.</param>
/// <param name="wait">Waits a moment for that key.</param>
public sealed class CoveredDictationTarget(Func<bool> covered, Action uncover, Func<bool> held, Func<Task> wait)
{
    private const int Attempts = 80;
    private Task _returning = Task.CompletedTask;

    /// <summary>The window that counts as the one in front: the target itself while the small window only covers it.</summary>
    public nint Front(nint target, nint foreground) => covered() ? target : foreground;

    /// <summary>
    /// Closes the small window and brings the target back. The press on stop and the finished text both ask for it, and
    /// the second one waits for the first. Any other window in front stays there, because the user chose it.
    /// </summary>
    /// <param name="activate">Brings the target to the front and returns once it is there or cannot come.</param>
    public Task ReturnAsync(Func<Task> activate)
    {
        if (!_returning.IsCompleted) return _returning;
        return covered() ? _returning = RunAsync(activate) : Task.CompletedTask;
    }

    private async Task RunAsync(Func<Task> activate)
    {
        for (var attempt = 0; held(); attempt++)
        {
            // The app would get the repeats of the key. The small window stays, and the text goes to the clipboard.
            if (attempt == Attempts) return;
            await wait();
        }
        if (!covered()) return;
        uncover();
        await activate();
    }
}
