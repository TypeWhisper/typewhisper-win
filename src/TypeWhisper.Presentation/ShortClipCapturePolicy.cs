namespace TypeWhisper.Presentation;

/// <summary>The capture decision before final transcription.</summary>
public enum ShortClipCaptureDecision
{
    /// <summary>The captured audio may be decoded.</summary>
    Transcribe,
    /// <summary>Less than forty milliseconds of audio was captured.</summary>
    TooShort,
    /// <summary>The audio holds no speech: the speech check heard none, or the signal was too quiet for it to matter.</summary>
    NoSpeech
}

/// <summary>Ports the Windows dictation capture thresholds and trailing silence policy for 16 kHz audio.</summary>
public static class ShortClipCapturePolicy
{
    /// <summary>
    /// Classifies original audio, using genuine recognized preview text only as optional evidence. The speech check
    /// decides; the level only stands in for it while it has no answer.
    /// </summary>
    public static ShortClipCaptureDecision Classify(double rawDuration, float preGainPeakRms,
        bool hasConfirmedText, bool recognizeQuietClips = false, SpeechVerdict speech = SpeechVerdict.Unknown)
    {
        if (!double.IsFinite(rawDuration) || rawDuration < 0.04) return ShortClipCaptureDecision.TooShort;
        if (hasConfirmedText || recognizeQuietClips) return ShortClipCaptureDecision.Transcribe;
        if (speech == SpeechVerdict.Speech) return ShortClipCaptureDecision.Transcribe;
        if (speech == SpeechVerdict.NoSpeech) return ShortClipCaptureDecision.NoSpeech;
        var threshold = rawDuration < 1 ? 0.003f : 0.006f;
        return float.IsFinite(preGainPeakRms) && preGainPeakRms >= threshold
            ? ShortClipCaptureDecision.Transcribe : ShortClipCaptureDecision.NoSpeech;
    }

    /// <summary>
    /// Whether the audio itself has to be checked for speech: not when it is too short anyway, recognized text already
    /// answers the question, or the user asked for uncertain recordings to be transcribed.
    /// </summary>
    public static bool NeedsSpeechCheck(double rawDuration, bool hasConfirmedText, bool recognizeQuietClips) =>
        rawDuration >= 0.04 && !hasConfirmedText && !recognizeQuietClips;

    /// <summary>
    /// Whether a dictation without a text may hold speech all the same, so that its recovery audio stays. An engine can miss a
    /// whisper or drop its text, and a doubtful recording can be too quiet for one.
    /// </summary>
    public static bool MayHoldSpeech(bool hasConfirmedText, SpeechVerdict speech) => hasConfirmedText || speech != SpeechVerdict.NoSpeech;

    /// <summary>The numbers behind a decision for the diagnostic log. They hold nothing of what was said.</summary>
    public static string Describe(ShortClipCaptureDecision decision, double rawDuration, float preGainPeakRms, SpeechVerdict speech) =>
        FormattableString.Invariant($"decision={decision} durationMs={rawDuration * 1000:F0} peakRms={preGainPeakRms:F4} speech={speech}");

    /// <summary>Appends silence without shifting original samples; callers retain original audio for history and CTC.</summary>
    public static float[] PadForFinalDecode(float[] originalSamples)
    {
        ArgumentNullException.ThrowIfNull(originalSamples);
        var length = originalSamples.Length < 12000 ? 12000 : checked(originalSamples.Length + 4800);
        var padded = new float[length];
        originalSamples.CopyTo(padded, 0);
        return padded;
    }
}
