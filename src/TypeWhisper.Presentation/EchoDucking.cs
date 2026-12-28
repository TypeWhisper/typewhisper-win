namespace TypeWhisper.Presentation;

/// <summary>Lowers the microphone while the computer plays sound. For a recording made with loudspeakers, in which the others
/// would otherwise be heard twice: from the computer and, a moment later, from the microphone.</summary>
internal sealed class EchoDucking
{
    private const float MinimumGain = 0.18f, Quiet = 0.006f, Loud = 0.025f;
    private const int Hold = (int)(0.12 * RecorderSpool.SampleRate);
    private static readonly float s_levelRise = Smoothing(0.008), s_levelFall = Smoothing(0.06), s_lower = Smoothing(0.02), s_raise = Smoothing(0.28);
    private float _level, _gain = 1;
    private int _hold;

    /// <summary>The gain of the microphone for the next sample.</summary>
    /// <param name="computer">The computer sound at the same moment.</param>
    internal float Gain(float computer)
    {
        var sample = Math.Abs(computer);
        _level = sample + (sample > _level ? s_levelRise : s_levelFall) * (_level - sample);
        float target;
        if (_level >= Loud) (target, _hold) = (MinimumGain, Hold);
        else if (_level > Quiet) target = 1 - (_level - Quiet) / (Loud - Quiet) * (1 - MinimumGain);
        else if (_hold > 0) { _hold--; target = MinimumGain; }
        else target = 1;
        return _gain = target + (target < _gain ? s_lower : s_raise) * (_gain - target);
    }

    private static float Smoothing(double seconds) => (float)Math.Exp(-1 / (seconds * RecorderSpool.SampleRate));
}
