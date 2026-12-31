namespace TypeWhisper.WinUI;

/// <summary>Repeats a copy while another app keeps the clipboard open, without keeping the calling thread.</summary>
internal static class ClipboardRetry
{
    /// <summary>Longer than an app normally keeps the clipboard, and short enough to wait for after a click.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    /// <summary>Tries at once and then again until it works or the limit is reached. Returns whether it worked.</summary>
    /// <param name="copy">One attempt; it reports a clipboard in use by returning false.</param>
    /// <param name="wanted">Whether to go on. False once something newer belongs on the clipboard.</param>
    /// <param name="delay">Replaces the pause between two attempts in tests.</param>
    internal static async Task<bool> RunAsync(Func<bool> copy, Func<bool> wanted, Func<TimeSpan, Task>? delay = null)
    {
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        for (var waited = TimeSpan.Zero; ; waited += Pause)
        {
            if (copy()) return true;
            // An attempt can take a while itself, so both the pauses and the clock count.
            if (waited >= Limit || waiting.Elapsed >= Limit) return false;
            await (delay ?? Task.Delay)(Pause);
            if (!wanted()) return false;
        }
    }
}
