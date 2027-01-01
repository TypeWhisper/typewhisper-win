using TypeWhisper.Presentation;
using Xunit;

public sealed class SpeechCheckTests
{
    private const int Rate = 16000;
    // "No" of a real person in one second. The model hears it badly when it is quiet or starts inside the word.
    private static readonly float[] Spoken = Read("spoken-no.wav");
    private const int Loudest = 3103;
    // Real whispering. As a whole the model rates it 0.44 at most, and some of its parts only between 0.2 and 0.3.
    private static readonly float[] Whispered = Read("whispered.wav");

    // The ratings of silero_vad_16k_op15.onnx in ONNX Runtime for the same windows.
    private static readonly float[] Original62 = [0.019f, 0.575f, 0.637f, 0.643f, 0.789f, 0.644f, 0.647f, 0.567f, 0.505f, 0.452f, 0.461f, 0.526f, 0.329f, 0.198f, 0.109f, 0.073f,
        0.054f, 0.039f, 0.032f, 0.038f, 0.025f, 0.030f, 0.025f, 0.023f, 0.016f, 0.019f, 0.014f, 0.013f, 0.017f, 0.014f, 0.010f];
    private static readonly float[] Original63 = [0.029f, 0.786f, 0.953f, 0.948f, 0.934f, 0.952f, 0.968f, 0.956f, 0.954f, 0.905f, 0.912f, 0.829f, 0.639f, 0.391f, 0.250f, 0.234f,
        0.159f, 0.111f, 0.057f, 0.033f, 0.015f, 0.013f, 0.011f, 0.006f, 0.006f, 0.007f, 0.005f, 0.004f, 0.003f, 0.002f, 0.002f];

    [Fact]
    public void TheManagedModelRatesLikeTheOriginal()
    {
        foreach (var (weights, expected) in new[] { (SileroWeights.V62, Original62), (SileroWeights.V63, Original63) })
        {
            var model = new SileroSpeechModel(weights);
            for (var i = 0; i < expected.Length; i++)
                Assert.Equal(expected[i], model.Rate(Spoken.AsSpan(i * SileroSpeechModel.WindowLength, SileroSpeechModel.WindowLength)), 0.02f);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0.1)]
    [InlineData(0.03)]
    [InlineData(0.01)]
    public void AVoiceIsHeardAtEveryLevel(float gain) =>
        Assert.Equal(SpeechVerdict.Speech, SpeechCheck.Check(Mix(Room(1, 0.0001f), Scale(Spoken, gain), 0)));

    [Fact]
    public void AQuietVoiceIsHeardAfterALoudKeyClick()
    {
        var samples = Mix(Room(1.6, 0.0003f), Scale(Spoken, 0.03f), Rate / 2);
        Assert.Equal(SpeechVerdict.Speech, SpeechCheck.Check(Mix(samples, Click(0.9f), 800)));
    }

    [Theory]
    [InlineData(6000, 3200)]
    [InlineData(6000, 4800)]
    [InlineData(5500, 4800)]
    public void AShortRecordingThatStartsInsideAWordIsHeard(int start, int length) =>
        Assert.Equal(SpeechVerdict.Speech, SpeechCheck.Check(Spoken.AsSpan(start, length)));

    [Fact]
    public void AWhisperIsHeard()
    {
        Assert.Equal(SpeechVerdict.Speech, SpeechCheck.Check(Whispered));
        // Also in a longer recording, where most of the audio is the room.
        Assert.NotEqual(SpeechVerdict.NoSpeech, SpeechCheck.Check(Mix(Room(4, 0.0002f), Whispered, Rate)));
    }

    [Fact]
    public void AWhisperTheModelDoubtsIsLeftToTheLevel()
    {
        var doubtful = Whispered.AsSpan(500, 6000);
        Assert.Equal(SpeechVerdict.Unknown, SpeechCheck.Check(doubtful));
        Assert.Equal(ShortClipCaptureDecision.Transcribe, ShortClipCapturePolicy.Classify(doubtful.Length / (double)Rate, 0.011f, false, false, SpeechCheck.Check(doubtful)));
    }

    [Fact]
    public void AQuarterOfASecondOfWhisperIsNotRefused() =>
        Assert.Equal(SpeechVerdict.Unknown, SpeechCheck.Check(Mix(Room(0.9, 0.0002f), Whispered.AsSpan(3500, 4000).ToArray(), 4000)));

    [Fact]
    public void ALongEnoughSoundBelowTheWhisperRatingHoldsNoSpeech() =>
        // Rated 0.17: 0.1, the limit for the old weights, would let it through.
        Assert.Equal(SpeechVerdict.NoSpeech, SpeechCheck.Check(Mix(Room(0.7, 0.0002f), Whispered.AsSpan(4000, 4000).ToArray(), 4000)));

    [Fact]
    public void AShortSoundTheModelDoubtsHoldsNoSpeech() =>
        Assert.Equal(SpeechVerdict.NoSpeech, SpeechCheck.Check(Mix(Room(0.7, 0.0002f), Whispered.AsSpan(3500, 2500).ToArray(), 4000)));

    [Fact]
    public void ADoubtfulSoundThatDoesNotStandOutFromTheRoomHoldsNoSpeech() =>
        Assert.Equal(SpeechVerdict.NoSpeech, SpeechCheck.Check(Mix(Room(Whispered.Length / (double)Rate, 0.004f), Whispered, 0)));

    [Fact]
    public void AWordAfterAMinuteOfSilenceIsHeard() =>
        Assert.Equal(SpeechVerdict.Speech, SpeechCheck.Check(Mix(Room(61, 0.0003f), Spoken, 60 * Rate)));

    [Fact]
    public void AWordAtTheVeryEndIsHeard() =>
        Assert.Equal(SpeechVerdict.Speech, SpeechCheck.Check(Mix(Room(3, 0.0003f), Spoken.AsSpan(0, Loudest + 400).ToArray(), 3 * Rate - Loudest - 400)));

    [Theory]
    [InlineData(0.05)]
    [InlineData(0.7)]
    [InlineData(1.5)]
    [InlineData(30)]
    public void SilenceHoldsNoSpeech(double seconds)
    {
        var length = (int)(seconds * Rate);
        Assert.Equal(SpeechVerdict.NoSpeech, SpeechCheck.Check(new float[length]));
        // A muted microphone may still flip the last bit.
        var random = new Random(1);
        var faint = SpeechCheck.Check([.. Enumerable.Range(0, length).Select(_ => random.Next(-1, 2) / 32768f)]);
        Assert.Equal(SpeechVerdict.NoSpeech, faint);
        Assert.Equal(ShortClipCaptureDecision.NoSpeech, ShortClipCapturePolicy.Classify(seconds, 1 / 32768f, false, false, faint));
    }

    [Theory]
    [InlineData(0.7)]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(5)]
    public void ARoomAndAKeyClickHoldNoSpeech(double seconds)
    {
        var length = (int)(seconds * Rate);
        foreach (var level in new[] { 0.006f, 0.02f })
            Assert.Equal(SpeechVerdict.NoSpeech, SpeechCheck.Check(Room(seconds, level)));
        foreach (var position in new[] { 0, length / 3, length - 1600 })
        {
            Assert.Equal(SpeechVerdict.NoSpeech, SpeechCheck.Check(Mix(Room(seconds, 0.0005f), Click(0.3f), position)));
            Assert.Equal(SpeechVerdict.NoSpeech, SpeechCheck.Check(Mix(new float[length], Click(0.3f), position)));
        }
    }

    [Fact]
    public void ABrokenSampleLeavesTheDecisionToTheLevel()
    {
        foreach (var broken in new[] { float.NaN, float.PositiveInfinity })
        {
            var samples = Room(1, 0.0005f);
            samples[5000] = broken;
            Assert.Equal(SpeechVerdict.Unknown, SpeechCheck.Check(samples));
        }
    }

    [Fact]
    public void TheRecordingStaysUnchanged()
    {
        var samples = Scale(Spoken, 0.05f);
        var before = samples.ToArray();
        SpeechCheck.Check(samples);
        Assert.Equal(before, samples);
    }

    [Fact]
    public void NoAudioHoldsNoSpeech() => Assert.Equal(SpeechVerdict.NoSpeech, SpeechCheck.Check([]));

    [Fact]
    public void ACancelledDictationEndsTheCheck() =>
        Assert.Throws<OperationCanceledException>(() => SpeechCheck.Check(Room(1, 0.02f), new CancellationToken(true)));

    // Noise with the falling spectrum of a quiet room.
    private static float[] Room(double seconds, float level)
    {
        var random = new Random(7);
        var samples = new float[(int)(seconds * Rate)];
        float slow = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            var white = (float)(random.NextDouble() * 2 - 1);
            slow = 0.97f * slow + 0.03f * white;
            samples[i] = slow + 0.1f * white;
        }
        var rms = MathF.Sqrt(samples.Sum(sample => sample * sample) / samples.Length);
        return Scale(samples, level / rms);
    }

    // A key: a hard hit that dies away within 100 ms, with the ring of its case.
    private static float[] Click(float peak)
    {
        var random = new Random(3);
        return [.. Enumerable.Range(0, 1600).Select(i => peak * MathF.Exp(-i / 150f)
            * (0.6f * (float)(random.NextDouble() * 2 - 1) + 0.4f * MathF.Sin(i * 1.3f)))];
    }

    private static float[] Scale(float[] samples, float gain) => [.. samples.Select(sample => sample * gain)];

    private static float[] Mix(float[] background, float[] sound, int position)
    {
        var mixed = background.ToArray();
        for (var i = 0; i < sound.Length && position + i < mixed.Length; i++) mixed[position + i] += sound[i];
        return mixed;
    }

    private static float[] Read(string name)
    {
        // A plain 44 byte header and 16-bit mono samples at 16 kHz.
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)).AsSpan(44);
        var samples = new float[bytes.Length / 2];
        for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(bytes[(2 * i)..]) / 32768f;
        return samples;
    }
}
