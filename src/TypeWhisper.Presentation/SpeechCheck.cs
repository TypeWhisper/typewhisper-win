namespace TypeWhisper.Presentation;

/// <summary>Whether a recording holds speech.</summary>
public enum SpeechVerdict
{
    /// <summary>Not checked, too faint to tell, or the check failed; the level decides alone.</summary>
    Unknown,
    /// <summary>Somebody speaks.</summary>
    Speech,
    /// <summary>Only silence or noise.</summary>
    NoSpeech
}

/// <summary>
/// Decides whether a recording holds speech before it goes to an engine. Several engines write text for a key click or a
/// cough ("Yeah.", "Thank you."), and a level cannot tell a quiet voice from a noise.
/// </summary>
/// <remarks>
/// It stops at the first speech, usually within the first second of audio, so only a recording without speech is read to
/// its end. A missed word costs the user more than an invented one, so every doubt counts as speech.
/// </remarks>
public static class SpeechCheck
{
    /// <summary>
    /// The model's own default is 0.5. Real sentences reach at least 0.4 and most noises stay below 0.3.
    /// </summary>
    internal const float SpeechRating = 0.3f;
    // The peak a stopped recording is raised to; the model expects a voice at a normal level.
    private const float TargetPeak = 0.707f;
    // Below this a recording is not raised, as when it stops: that would only make the noise of a silent microphone loud.
    private const float MinimumPeak = 0.01f;
    // A recording that starts inside a word is rated too low without a moment of silence before it.
    private const int ShortLength = 8000;

    /// <summary>Checks mono 16 kHz audio. The samples stay unchanged; a failure answers <see cref="SpeechVerdict.Unknown"/>.</summary>
    public static SpeechVerdict Check(ReadOnlySpan<float> samples, CancellationToken cancellationToken = default)
    {
        if (samples.IsEmpty) return SpeechVerdict.NoSpeech;
        try
        {
            var (loudest, usual) = Peaks(samples);
            if (!float.IsFinite(loudest)) return SpeechVerdict.Unknown;
            if (loudest == 0) return SpeechVerdict.NoSpeech;
            // Too faint for a reliable answer; only a clear voice counts.
            if (loudest < MinimumPeak)
                return Listen(samples, 1, cancellationToken) == SpeechVerdict.Speech ? SpeechVerdict.Speech : SpeechVerdict.Unknown;
            var gain = Gain(loudest);
            var verdict = Listen(samples, gain, cancellationToken);
            // One loud click keeps a quiet voice quiet. Then the voice is raised and the click is cut off.
            var raised = Gain(usual);
            return verdict == SpeechVerdict.NoSpeech && raised > gain * 1.1f ? Listen(samples, raised, cancellationToken) : verdict;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        { return SpeechVerdict.Unknown; }
    }

    private static SpeechVerdict Listen(ReadOnlySpan<float> samples, float gain, CancellationToken cancellationToken)
    {
        var model = new SileroSpeechModel();
        Span<float> window = stackalloc float[SileroSpeechModel.WindowLength];
        window.Clear();
        if (samples.Length < ShortLength) model.Rate(window);
        for (var start = 0; start < samples.Length; start += window.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            window.Clear();
            var part = samples[start..Math.Min(samples.Length, start + window.Length)];
            for (var i = 0; i < part.Length; i++) window[i] = Math.Clamp(part[i] * gain, -1f, 1f);
            var rating = model.Rate(window);
            if (!float.IsFinite(rating)) return SpeechVerdict.Unknown;
            if (rating >= SpeechRating) return SpeechVerdict.Speech;
        }
        return SpeechVerdict.NoSpeech;
    }

    private static float Gain(float peak) => MathF.Max(1, TargetPeak / MathF.Max(peak, MinimumPeak));

    // The peak of the whole recording, and the one that nine of ten windows stay below.
    private static (float Loudest, float Usual) Peaks(ReadOnlySpan<float> samples)
    {
        var peaks = new float[(samples.Length + SileroSpeechModel.WindowLength - 1) / SileroSpeechModel.WindowLength];
        for (var i = 0; i < samples.Length; i++)
        {
            var level = MathF.Abs(samples[i]);
            ref var peak = ref peaks[i / SileroSpeechModel.WindowLength];
            if (level > peak || float.IsNaN(level)) peak = level;
        }
        if (peaks.Any(float.IsNaN)) return (float.NaN, float.NaN);
        Array.Sort(peaks);
        return (peaks[^1], peaks[(int)Math.Round(0.9 * (peaks.Length - 1))]);
    }
}
