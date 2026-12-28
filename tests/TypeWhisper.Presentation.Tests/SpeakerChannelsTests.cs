using TypeWhisper.Presentation;
using Xunit;
using Words = System.Collections.Generic.IEnumerable<(double Start, double End, float Loudness)>;

/// <summary>The cases of the macOS app's <c>SpeakerTranscriptCoordinatorTests</c> about the two sources of a recording.</summary>
public class SpeakerChannelsTests
{
    private const int Rate = RecorderSpool.SampleRate;
    private const string Own = SpeakerChannels.OwnSpeaker;

    // Words of uneven length and loudness, like a stretch of speech.
    private static (double Start, double End, float Loudness)[] Speech(double start, int count, int variant, bool pausing = true)
    {
        double[] lengths = [0.21, 0.35, 0.18, 0.42, 0.27, 0.5, 0.24, 0.31, 0.38], gaps = [0.12, 0.2, 0.09, 0.31, 0.15, 0.07];
        float[] loudness = [1, 0.55f, 0.8f, 0.35f, 0.7f, 0.45f, 0.9f];
        var words = new (double, double, float)[count];
        for (var index = 0; index < count; index++)
        {
            var length = lengths[(index + variant) % lengths.Length];
            words[index] = (start, start + length, loudness[(index * 3 + variant) % loudness.Length]);
            start += length + (pausing ? gaps[(index + 2 * variant) % gaps.Length] : 0);
        }
        return words;
    }

    private static Words At(params (double Start, double End)[] ranges) => ranges.Select(range => (range.Start, range.End, 1f));

    // A tone that follows the words, and near silence elsewhere.
    private static float[] Track(double duration, Words words, float level, double delay = 0, float noise = 0.0005f)
    {
        var samples = new float[(int)(duration * Rate)];
        for (var index = 0; index < samples.Length; index++) samples[index] = noise * (float)Math.Sin(index * 0.3);
        foreach (var (start, end, loudness) in words)
            for (var index = Math.Max(0, (int)Math.Ceiling((start + delay) * Rate)); index <= (end + delay) * Rate && index < samples.Length; index++)
                samples[index] = loudness * level * (float)Math.Sin(index * 0.3);
        return samples;
    }

    private static float[] Mix(float[] one, float[] other) => [.. one.Zip(other, (a, b) => a + b)];

    private static ChannelSpeech Measure(float[] microphone, float[] system, params SpeechRange[]? speechOnly) =>
        SpeakerChannels.Speech(SpeakerChannels.Levels(microphone), SpeakerChannels.Levels(system), (double)microphone.Length / Rate, speechOnly is null ? null : _ => speechOnly);

    private static void Near(IReadOnlyList<SpeechRange> actual, params (double Start, double End)[] expected)
    {
        Assert.True(actual.Count == expected.Length, string.Join(", ", actual));
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.Equal(expected[index].Start, actual[index].Start, 0.061);
            Assert.Equal(expected[index].End, actual[index].End, 0.061);
        }
    }

    [Fact]
    public void OwnSpeechIsWhereTheMicrophoneIsActive() =>
        Near(Measure(Track(10, At((1, 3), (6, 7)), 0.2f), Track(10, At((3.5, 5.5)), 0.3f), null).Own, (0.9, 3.1), (5.9, 7.1));

    [Fact]
    public void VoicesFromLoudspeakersAreNotOwnSpeech() =>
        Near(Measure(Mix(Track(10, At((1, 3)), 0.2f), Track(10, At((5, 8)), 0.03f, noise: 0)), Track(10, At((5, 8)), 0.3f), null).Own, (0.9, 3.1));

    [Fact]
    public void DelayedEchoAsLoudAsTheUserIsNotOwnSpeech()
    {
        var remote = Speech(4, 8, 0).Select(word => word with { Loudness = 1 }).ToArray();
        Near(Measure(Mix(Track(10, At((1, 3)), 0.05f), Track(10, remote, 0.05f, 0.33, 0)), Track(10, remote, 0.3f), null).Own, (0.9, 3.1));
    }

    private static readonly (double, double, float)[] Remote = [.. Speech(1, 6, 1), .. Speech(7, 6, 2), .. Speech(13, 6, 3)];
    private static readonly (double, double, float)[] User = [.. Speech(4.2, 5, 4), .. Speech(10.2, 5, 5)];

    [Fact]
    public void FaintEchoInAConversationIsNotOwnSpeech() =>
        Near(Measure(Mix(Track(18, User, 0.05f), Track(18, Remote, 0.012f, 0.24, 0)), Track(18, Remote, 0.3f), null).Own, (4.1, 6.6), (10.1, 12.5));

    [Fact]
    public void EchoBeyondTheSearchStaysOutWhereTheComputerIsLouder()
    {
        var remote = Speech(3, 32, 4, pausing: false);
        var duration = remote[^1].End;
        Near(Measure(Mix(Track(duration, At((0.5, 2.5)), 0.05f), Track(duration, remote, 0.012f, 2.5, 0)), Track(duration, remote, 0.3f), null).Own, (0.4, 2.6));
    }

    [Fact]
    public void ComputerTellsWhereTheOthersTalk()
    {
        var speech = Measure(Track(10, At((1, 3), (6, 6.5)), 0.2f), Track(10, At((3.3, 9)), 0.3f), null);
        Assert.Equal(2, speech.Own.Count);
        Near(speech.Others, (3.2, 9.1));
    }

    [Fact]
    public void ShortRepliesWhileTheOthersTalkAreNotOwnSpeech()
    {
        var speech = Measure(Track(10, At((1, 3), (3.3, 3.7), (6, 6.5)), 0.2f), Track(10, At((3.3, 9)), 0.3f), null);
        var combined = SpeakerChannels.Combine([new("user", 1, 3.2), new("remote", 3.3, 9)], speech);
        Near([.. combined.Where(turn => turn.Speaker == Own).Select(turn => new SpeechRange(turn.Start, turn.End))], (0.9, 3.2));
        Assert.Equal(new SpeakerStretch("remote", 3.3, 9), combined[^1]);
    }

    [Theory]
    [InlineData(2)]
    // A user who says little has less own speech than the reply.
    [InlineData(0.5)]
    public void ReplyUnderAShortTurnLeavesItsSpeakerWithTheOthers(double end) => Assert.Equal([new(Own, 0, end), new("remote", 3, 4)],
        SpeakerChannels.Combine([new("user", 0, end), new("remote", 3, 4)], new([new(0, end), new(3.1, 3.9)], [new(3, 4)])));

    [Fact]
    public void RepliesUnderALongTurnWithMusicLeaveTheUserTheirTurn() => Assert.Equal([new(Own, 0, 1), new("remote", 2, 12)],
        SpeakerChannels.Combine([new("user", 0, 1), new("remote", 2, 12)], new([new(0, 1), new(3, 3.7), new(6, 6.7)], [new(0, 20)])));

    [Fact]
    public void TalkingOverTheOthersForLongerStaysOwnSpeech()
    {
        SpeechRange[] own = [new(0.9, 3.1), new(6.9, 10.1)];
        Assert.Equal(own, SpeakerChannels.WithoutBackchannels(own, [new(3.4, 8.6)], [new("user", 1, 3), new("remote", 3.5, 8.5), new("user", 8.5, 10)]));
    }

    [Fact]
    public void ShortSentencesOverMusicStayOwnSpeech() => Assert.Equal([new(0.9, 3.1), new(5.9, 7.1), new(7.9, 8.9)],
        SpeakerChannels.WithoutBackchannels([new(0.9, 3.1), new(3.4, 3.9), new(5.9, 7.1), new(7.9, 8.9)], [new(0, 10)],
            [new("user", 1, 3), new("remote", 3.2, 5.5), new("user", 6, 7), new("user", 8, 8.8)]));

    [Fact]
    public void TheUsersVoiceOnTheComputerBeforeTheMicrophoneIsNotTheOthers()
    {
        var speech = Measure(Track(18, User, 0.2f), Mix(Track(18, Remote, 0.2f), Track(18, User, 0.2f, -0.11, 0)), null);
        Assert.Equal((2, 3), (speech.Own.Count, speech.Others.Count));
        Assert.All(speech.Others, other => Assert.DoesNotContain(speech.Own, own => own.SharedWith(other.Start, other.End) > 0));
    }

    [Fact]
    public void ShortReplyDuringAMonologueOnLoudspeakersIsNotOwnSpeech()
    {
        var remote = Speech(1, 60, 1);
        var duration = remote[^1].End + 1;
        var speech = Measure(Mix(Track(duration, Speech(15, 1, 3), 0.08f), Track(duration, remote, 0.012f, 0.24, 0)), Track(duration, remote, 0.2f), null);
        SpeakerStretch[] turns = [new("remote", 1, duration - 1)];
        Assert.Equal(turns, SpeakerChannels.Combine(turns, speech));
    }

    [Fact]
    public void SoundOutsideTheMicrophonesSpeechIsNotOwnSpeech()
    {
        float[] microphone = Track(10, At((1, 2.5), (4, 6)), 0.2f), system = Track(10, At((7, 9)), 0.3f);
        Assert.Equal(2, Measure(microphone, system, null).Own.Count);
        Near(Measure(microphone, system, new SpeechRange(3.5, 6.5)).Own, (3.9, 6.1));
        var none = Measure(microphone, system, []);
        Assert.Empty(none.Own); Assert.Empty(none.Others);
    }

    [Fact]
    public void EchoIsTakenOutOnlyWhenTheMicrophoneHearsTheComputer()
    {
        static int? Delay(float[] microphone, float[] system) => SpeakerChannels.AudibleEchoDelay(SpeakerChannels.Levels(microphone), SpeakerChannels.Levels(system));
        Assert.Null(Delay(Track(10, At((1, 3), (6, 7)), 0.2f), Track(10, Speech(3.5, 8, 1), 0.3f)));
        // A sound that changes from frame to frame comes back at a twentieth, although the held level would put it at a hundredth.
        const int frame = 480;
        var quick = Enumerable.Range(0, 180 * frame).Select(index => index / frame is >= 40 and < 140 ? (index / frame % 2 == 0 ? 1f : 0.2f) * (index % 2 == 0 ? 1 : -1) : 0).ToArray();
        Assert.Equal(0, Delay([.. quick.Select(sample => sample * 0.05f)], quick));
    }

    [Fact]
    public void SilentMicrophoneAndShortBlipsGiveNoOwnSpeech()
    {
        var system = Track(5, At((1, 4)), 0.3f);
        Assert.Empty(Measure(Track(5, [], 0), system, null).Own);
        Assert.Empty(Measure(Track(5, At((2, 2.1)), 0.2f), Track(5, [], 0), null).Own);
        Assert.Empty(Measure([], system, null).Own);
    }

    [Fact]
    public void OwnSpeechIsCutOutOfTheTurns()
    {
        SpeakerStretch[] turns = [new("a", 0, 10), new("b", 10, 12)];
        Assert.Equal([new("a", 0, 4), new(Own, 4, 6), new("a", 6, 9.9), new(Own, 9.9, 12)], SpeakerChannels.Combine(turns, new([new(4, 6), new(9.9, 12)], [])));
        Assert.Equal(turns, SpeakerChannels.Combine(turns, new([], [])));
    }

    [Fact]
    public void SpeakerMostlyOnTheMicrophoneIsTheUser() => Assert.Equal([new("remote", 0, 10), new(Own, 10, 10.5), new(Own, 10.5, 18), new(Own, 18, 20)],
        SpeakerChannels.Combine([new("remote", 0, 10), new("user", 10, 20)], new([new(10.5, 18)], [])));

    [Fact]
    public void SeveralPeopleAtTheMicrophoneStayApartWithoutACall()
    {
        SpeakerStretch[] room = [new("a", 0, 10), new("b", 10, 20)];
        ChannelSpeech speech = new([new(0, 20)], []);
        Assert.Equal(room, SpeakerChannels.Attribute(room, speech));
        Assert.Equal([Own], SpeakerChannels.Attribute([new("a", 0, 10), new("b", 10, 11)], speech).Select(turn => turn.Speaker).Distinct());
        Assert.Equal([Own, "b"], SpeakerChannels.Attribute(room, new([new(0, 10)], [new(10, 20)])).Select(turn => turn.Speaker).Distinct());
        Assert.Equal(room, SpeakerChannels.Attribute(room, null));
    }

    [Fact]
    public void UserWhoMostlyListensIsHeard()
    {
        // Three seconds in two minutes.
        var speech = Measure(Track(120, At((50, 53)), 0.2f), Track(120, [.. Speech(1, 100, 1), .. Speech(60, 100, 2)], 0.3f), null);
        Near(speech.Own, (49.9, 53.1));
        // A few sounds of the computer are not other people.
        Assert.Empty(Measure(Track(120, Speech(1, 200, 1), 0.2f), Track(120, At((30, 31.5)), 0.3f), null).Others);
    }

    [Fact]
    public void BriefReplyOfAnotherSpeakerIsKeptAndSpeakersAreNumberedInOrder()
    {
        var turns = SpeakerChannels.Combine([new("S1", 0, 0.1), new("S2", 1, 3), new("S1", 2.9, 5) { Confidence = 0.7 }], new([new(1, 3)], []));
        Assert.Equal([new("S1", 0, 0.1), new(Own, 1, 3), new("S1", 3, 5) { Confidence = 0.7 }], turns);
        // Whoever is the user by the microphone is that for sure, so what the detection thought of them does not count any more.
        Assert.All(SpeakerChannels.Combine([new("user", 0, 4) { Confidence = 0.9 }], new([new(1, 3)], [])), turn => Assert.Equal((Own, null), (turn.Speaker, turn.Confidence)));
        Assert.Equal([(new("S1", 1, 3), true), (new("S2", 3, 5) { Confidence = 0.7 }, false)], SpeakerChannels.Numbered([.. turns.Skip(1)]));
    }

    [Theory]
    [InlineData(0.3f)]
    [InlineData(0f)]
    public void TheSavedMixHoldsTheOthersOnlyOnce(float echo)
    {
        var directory = Path.Combine(Path.GetTempPath(), "echo-" + Guid.NewGuid());
        try
        {
            // The computer plays one tone at 1 to 9 s, the user speaks another at 10 to 11 s.
            var system = new float[12 * Rate];
            foreach (var (start, end, loudness) in Speech(1, 21, 1))
                for (var index = (int)(start * Rate); index < end * Rate && index < 9 * Rate; index++) system[index] = loudness * 0.3f * MathF.Sin(index * 0.2f);
            var microphone = new float[system.Length];
            for (var index = 0; index < system.Length; index++)
                microphone[index] = (index >= 3840 ? echo * system[index - 3840] : 0) + (index is >= 10 * Rate and < 11 * Rate ? 0.8f * MathF.Sin(index * 0.9f) : 0);
            using var spool = new RecorderSpool(directory);
            spool.Append(RecorderTrack.Microphone, microphone);
            spool.Append(RecorderTrack.System, system);
            spool.EndSegment(TimeSpan.FromSeconds(12));
            var mix = TypeWhisper.Presentation.Tests.TestRecorder.Read(spool);

            static double Loudness(IEnumerable<float> samples) => Math.Sqrt(samples.Average(sample => (double)sample * sample));
            static float[] Part(float[] samples, double from, double to) => samples[(int)(from * Rate)..(int)(to * Rate)];
            var late = Loudness(Part([.. mix.Zip(system, (whole, others) => whole - others)], 2, 8));
            if (echo > 0) Assert.InRange(late, 0.001, 0.35 * Loudness(Part(microphone, 2, 8)));
            // Nothing is changed on headphones, and the user alone is as loud as before.
            else Assert.InRange(late, 0, 0.0001);
            Assert.Equal(Loudness(Part(microphone, 10.4, 11)), Loudness(Part(mix, 10.4, 11)), 0.01);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public void EchoComesOutOfTheSoundAndTheUserStays()
    {
        var path = Path.GetTempFileName();
        try
        {
            // The computer plays one tone, the user speaks another over it at 6 to 8 s.
            var random = new Random(7);
            var system = new float[12 * Rate];
            foreach (var (start, end, loudness) in Speech(1, 24, 1))
                for (var index = (int)(start * Rate); index < end * Rate && index < system.Length; index++) system[index] = loudness * 0.3f * MathF.Sin(index * 0.2f);
            var microphone = new float[system.Length];
            for (var index = 0; index < system.Length; index++)
            {
                microphone[index] = 0.0002f * ((float)random.NextDouble() - 0.5f) + (index >= 3840 ? 0.3f * system[index - 3840] : 0);
                if (index is >= 6 * Rate and < 8 * Rate) microphone[index] += 0.1f * MathF.Sin(index * 0.9f);
            }
            File.WriteAllBytes(path, [.. microphone.Concat(system).SelectMany(sample => BitConverter.GetBytes((short)(sample * 32767)))]);
            using var file = File.OpenHandle(path);
            RecordedSource near = new(file, 0, system.Length), far = new(file, system.Length * 2, system.Length);
            float[] nearLevels = SpeakerChannels.Levels(near.Read(0, system.Length)), farLevels = SpeakerChannels.Levels(far.Read(0, system.Length));
            var delay = SpeakerChannels.AudibleEchoDelay(nearLevels, farLevels);
            Assert.Equal(8, delay);
            var echo = EchoSuppression.Create(near, far, delay!.Value * 480, [.. Enumerable.Range(0, farLevels.Length).OrderByDescending(index => farLevels[index]).Take(80).Select(index => index * 480L)]);
            var clean = echo.Remove(0, system.Length);
            static double Loudness(float[] samples, double from, double to) => Math.Sqrt(samples[(int)(from * Rate)..(int)(to * Rate)].Average(sample => (double)sample * sample));
            Assert.True(Loudness(clean, 1, 5.5) < 0.1 * Loudness(near.Read(0, system.Length), 1, 5.5));
            Assert.InRange(Loudness(clean, 6.2, 7.8), 0.06, 0.075);
            // A later part is the same as the whole.
            var part = echo.Remove(6 * Rate, 2 * Rate);
            Assert.All(Enumerable.Range(0, part.Length), index => Assert.Equal(clean[6 * Rate + index], part[index], 0.003f));
        }
        finally { File.Delete(path); }
    }
}
