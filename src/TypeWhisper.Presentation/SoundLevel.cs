namespace TypeWhisper.Presentation;

/// <summary>
/// How loud a source is, between the thread that captures it and the page that draws it. Both keep their own pace: a loud
/// moment between two looks is not missed, and a look between two reports does not find silence.
/// </summary>
public sealed class SoundLevel(TimeProvider? time = null)
{
    // Longer than the time between two reports. A source without any sound can stop reporting altogether.
    private static readonly TimeSpan Fades = TimeSpan.FromMilliseconds(200);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _sync = new();
    private float _loudest, _last;
    private bool _reported;
    private long _at;

    /// <summary>The source was this loud, from 0 to 1.</summary>
    public void Report(float level)
    {
        lock (_sync)
        {
            _loudest = _reported ? Math.Max(_loudest, level) : level;
            _reported = true; _at = _time.GetTimestamp();
        }
    }

    /// <summary>The loudest moment since the last look, from 0 to 1.</summary>
    public float Take()
    {
        lock (_sync)
        {
            if (_reported) { _last = float.IsFinite(_loudest) ? Math.Clamp(_loudest, 0, 1) : 0; _reported = false; }
            else if (_time.GetElapsedTime(_at) > Fades) _last = 0;
            return _last;
        }
    }
}
