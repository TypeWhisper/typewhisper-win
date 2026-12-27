namespace TypeWhisper.Presentation;

/// <summary>
/// The text of a recording while it runs. It is only for reading along: the recording does not wait for it, and the complete
/// text is made from the saved recording afterwards. Runs on the thread that started it.
/// </summary>
/// <param name="length">The samples that can be read so far.</param>
/// <param name="read">Reads samples from a position.</param>
/// <param name="decode">Transcribes a part, or returns null while the engine is busy with something else.</param>
/// <param name="local">Whether the engine runs on this PC. A service gets every second only once, because each one costs.</param>
/// <param name="clock">Measures how long the engine needs.</param>
public sealed class RecordingLiveText(Func<long> length, Func<long, int, float[]> read, Func<float[], CancellationToken, Task<string?>> decode,
    bool local, TimeProvider? clock = null)
{
    private const int Rate = RecorderSpool.SampleRate;
    // After this much the text is settled up to a pause in it, and the engine starts anew behind it.
    internal const int PartSamples = 15 * Rate;
    private const int Fresh = 2 * Rate;
    // An engine that is this far behind does not catch up any more.
    internal const int MostBehind = 60 * Rate;
    // Where to go on after nobody looked for a while.
    private const int Return = 10 * Rate;
    private const int MostFailures = 3;
    // More than the page shows in its few lines.
    private const int MostText = 1200;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _settled = Math.Max(0, length() - Return);
    private long _heard;
    private long _rested;
    private TimeSpan _rest;
    private bool _away;
    private int _failures;

    /// <summary>The older text, which does not change any more.</summary>
    public string Earlier { get; private set; } = "";
    /// <summary>The newest text. Its end can still change.</summary>
    public string Latest => _open.Length == 0 ? _last : _last.Length == 0 ? _open : _last + " " + _open;
    /// <summary>Whether the text ended before the recording, because the engine is too slow or does not answer.</summary>
    public bool Ended { get; private set; }
    /// <summary>Whether it ended because the engine could not keep up.</summary>
    public bool TooSlow { get; private set; }
    /// <summary>Raised when the text or its end changed.</summary>
    public event Action? Changed;

    private string _last = "", _open = "";

    /// <summary>Follows the recording until it is canceled or <see cref="Ended"/>.</summary>
    /// <param name="shown">Whether somebody can see the text. Without a reader nothing is transcribed.</param>
    /// <param name="ct">Ends it.</param>
    public async Task RunAsync(Func<bool> shown, CancellationToken ct)
    {
        try
        {
            while (!Ended)
            {
                if (!await StepAsync(shown(), ct)) await Task.Delay(400, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // One look at the recording. True when there may be more to do at once.
    internal async Task<bool> StepAsync(bool shown, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!shown) { _away = true; return false; }
        var available = length();
        if (_away)
        {
            _away = false;
            if (available - _settled > 2 * Return)
            {
                // The text in between is missing here, so what stood before it no longer belongs to it.
                (_settled, _heard, Earlier, _last, _open) = (available - Return, 0, "", "", "");
                Changed?.Invoke();
            }
        }
        var waiting = available - _settled;
        if (waiting > MostBehind) { End(tooSlow: true); return false; }
        var full = waiting >= PartSamples;
        if (!full && (!local || waiting - _heard < Fresh)) return false;
        // Also when it is behind: an engine that needs more than its share falls back further and ends above.
        if (local && _clock.GetElapsedTime(_rested) < _rest) return false;
        var count = (int)Math.Min(waiting, PartSamples);
        try
        {
            var from = _settled;
            var samples = await Task.Run(() => { var sound = read(from, count); return full && sound.Length == count ? sound[..RecordingTranscriber.Cut(sound)] : sound; }, ct);
            if (samples.Length == 0) return false;
            string? text = "";
            if (!RecordingTranscriber.IsSilent(samples))
            {
                var began = _clock.GetTimestamp();
                text = await decode(samples, ct);
                ct.ThrowIfCancellationRequested();
                if (text is null) return false;
                // At least two thirds of the time belong to everything else on this PC.
                (_rested, _rest) = (_clock.GetTimestamp(), _clock.GetElapsedTime(began) * 2);
            }
            _failures = 0;
            text = text.Trim();
            if (full)
            {
                Earlier = Shorten(Join(Earlier, _last));
                (_last, _open) = (text, "");
                _settled += samples.Length; _heard = 0;
            }
            else (_open, _heard) = (text, waiting);
            Changed?.Invoke();
            return full;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            Failed?.Invoke(ex);
            if (++_failures >= MostFailures) End(tooSlow: false);
            return false;
        }
    }

    /// <summary>Raised for every attempt that failed, for the diagnostic log.</summary>
    public event Action<Exception>? Failed;

    private void End(bool tooSlow)
    {
        (Ended, TooSlow) = (true, tooSlow);
        Changed?.Invoke();
    }

    private static string Join(string one, string other) => one.Length == 0 ? other : other.Length == 0 ? one : one + " " + other;

    private static string Shorten(string text)
    {
        if (text.Length <= MostText) return text;
        var start = text.IndexOf(' ', text.Length - MostText);
        return start < 0 ? text[^MostText..] : text[(start + 1)..];
    }
}
