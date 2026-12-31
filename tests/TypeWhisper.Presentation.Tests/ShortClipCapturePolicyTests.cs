using TypeWhisper.Presentation;
using Xunit;

public sealed class ShortClipCapturePolicyTests
{
    [Theory]
    [InlineData(0, 1, false, false, ShortClipCaptureDecision.TooShort)]
    [InlineData(0.039, 1, true, true, ShortClipCaptureDecision.TooShort)]
    [InlineData(0.04, 0.003, false, false, ShortClipCaptureDecision.Transcribe)]
    [InlineData(0.12, 0.0029, false, false, ShortClipCaptureDecision.NoSpeech)]
    [InlineData(0.12, 0.0029, false, true, ShortClipCaptureDecision.Transcribe)]
    [InlineData(0.12, 0.0029, true, false, ShortClipCaptureDecision.Transcribe)]
    [InlineData(0.999, 0.003, false, false, ShortClipCaptureDecision.Transcribe)]
    [InlineData(1, 0.003, false, false, ShortClipCaptureDecision.NoSpeech)]
    [InlineData(1.2, 0.0059, false, false, ShortClipCaptureDecision.NoSpeech)]
    [InlineData(1.2, 0.006, false, false, ShortClipCaptureDecision.Transcribe)]
    [InlineData(1.2, 0.0059, false, true, ShortClipCaptureDecision.Transcribe)]
    public void MatchesExistingWindowsThresholds(double duration, float peak, bool confirmed, bool enabled,
        ShortClipCaptureDecision expected) =>
        Assert.Equal(expected, ShortClipCapturePolicy.Classify(duration, peak, confirmed, enabled));

    // Recovery audio of a dictation without a text goes only when the check heard nobody and no preview text appeared.
    [Theory]
    [InlineData(false, SpeechVerdict.NoSpeech, false)]
    [InlineData(false, SpeechVerdict.Unknown, true)]
    [InlineData(false, SpeechVerdict.Speech, true)]
    [InlineData(true, SpeechVerdict.Unknown, true)]
    [InlineData(true, SpeechVerdict.NoSpeech, true)]
    public void OnlyCertainSilenceDropsTheRecoveryAudio(bool confirmed, SpeechVerdict speech, bool expected) =>
        Assert.Equal(expected, ShortClipCapturePolicy.MayHoldSpeech(confirmed, speech));

    [Theory]
    [InlineData(1.2, 0.2, false, false, SpeechVerdict.NoSpeech, ShortClipCaptureDecision.NoSpeech)]
    [InlineData(0.7, 0.2, false, false, SpeechVerdict.NoSpeech, ShortClipCaptureDecision.NoSpeech)]
    [InlineData(1.2, 0.0001, false, false, SpeechVerdict.Speech, ShortClipCaptureDecision.Transcribe)]
    [InlineData(0.039, 0.2, false, false, SpeechVerdict.Speech, ShortClipCaptureDecision.TooShort)]
    // Recognized text and the setting for uncertain recordings win over the check.
    [InlineData(1.2, 0.2, true, false, SpeechVerdict.NoSpeech, ShortClipCaptureDecision.Transcribe)]
    [InlineData(1.2, 0.2, false, true, SpeechVerdict.NoSpeech, ShortClipCaptureDecision.Transcribe)]
    public void TheSpeechCheckDecidesBeforeTheLevel(double duration, float peak, bool confirmed, bool enabled, SpeechVerdict speech,
        ShortClipCaptureDecision expected) =>
        Assert.Equal(expected, ShortClipCapturePolicy.Classify(duration, peak, confirmed, enabled, speech));

    [Theory]
    [InlineData(1, false, false, true)]
    [InlineData(0.04, false, false, true)]
    [InlineData(0.039, false, false, false)]
    [InlineData(1, true, false, false)]
    [InlineData(1, false, true, false)]
    public void TheCheckRunsOnlyWhereItCanDecide(double duration, bool confirmed, bool enabled, bool expected) =>
        Assert.Equal(expected, ShortClipCapturePolicy.NeedsSpeechCheck(duration, confirmed, enabled));

    [Fact]
    public void TheLogLineHoldsTheNumbersInEveryCulture()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal("decision=NoSpeech durationMs=1235 peakRms=0.0123 speech=NoSpeech",
                ShortClipCapturePolicy.Describe(ShortClipCaptureDecision.NoSpeech, 1.2349, 0.01234f, SpeechVerdict.NoSpeech));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
    }

    [Theory]
    [InlineData(640, 12000)]
    [InlineData(1280, 12000)]
    [InlineData(11999, 12000)]
    [InlineData(12000, 16800)]
    [InlineData(19200, 24000)]
    public void PaddingPreservesEveryOriginalSampleAndCtcIndex(int count, int paddedCount)
    {
        var original = Enumerable.Range(0, count).Select(index => (float)index / count).ToArray();
        var snapshot = original.ToArray();
        var duration = original.Length / 16000.0;
        var padded = ShortClipCapturePolicy.PadForFinalDecode(original);
        Assert.Equal(paddedCount, padded.Length);
        Assert.Equal(snapshot, original);
        Assert.Equal(snapshot, padded.Take(count).ToArray());
        Assert.All(padded.Skip(count), sample => Assert.Equal(0f, sample));
        Assert.Equal(duration, original.Length / 16000.0);
        Assert.NotSame(original, padded);
    }

    [Fact]
    public void OlderPreferencesKeepQuietRecognitionDisabled()
    {
        var path = Path.Combine(Path.GetTempPath(), "typewhisper-quiet-" + Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, """
                {"TranscriptionNumberNormalizationEnabled":true,"ShortUtterancePunctuationEnabled":true,
                 "EnglishOutputVariant":"AsTranscribed","GermanOutputVariant":"AsTranscribed"}
                """);
            var store = new DictationTextPreferencesStore(path);
            Assert.Null(store.Error);
            Assert.False(store.Current.TranscribeShortQuietClipsAggressively);
        }
        finally { File.Delete(path); }
    }
}
