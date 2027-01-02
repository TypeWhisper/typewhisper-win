using TypeWhisper.PluginSDK;
using Xunit;

namespace TypeWhisper.Plugin.SherpaOnnx.Tests;

public sealed class CompleteDecodingTests
{
    private const int Rate = SherpaOnnxPlugin.SampleRate;

    // A recording with a word in every second, except in the pauses. The word is the number of the second.
    private sealed class Recording(int seconds, params (int From, int To)[] pauses)
    {
        private readonly float[] _samples = Enumerable.Range(0, seconds * Rate)
            .Select(at => pauses.Any(pause => at >= pause.From * Rate && at < pause.To * Rate) || at % Rate >= Rate * 3 / 4
                ? 0f : .1f + at / Rate / 1000f).ToArray();
        // Seconds the decoder skips when it hears more than a few seconds at once.
        public (int From, int To) Skipped;
        // How long after its beginning a word is timed.
        public double Late;
        public Func<string, string> Write = word => "▁" + word;
        public List<double> Passes { get; } = [];

        public CompleteDecoding.Decoded Transcribe() => CompleteDecoding.Transcribe(_samples, Decode, (text, next) => text + " " + next, default);

        private CompleteDecoding.Decoded Decode(float[] samples)
        {
            var length = samples.Length / (double)Rate;
            Passes.Add(length);
            var tokens = new List<VocabularyTokenTiming>();
            for (var at = 0; at < samples.Length;)
            {
                var second = (int)Math.Round((samples[at] - .1f) * 1000);
                var end = at;
                while (end < samples.Length && samples[end] == samples[at]) end++;
                if (second >= 0 && end - at > Rate / 2 && (length < 10 || second < Skipped.From || second >= Skipped.To))
                    tokens.Add(new(Write(second.ToString()), at / (double)Rate + Late, end / (double)Rate));
                at = end;
            }
            return new(string.Concat(tokens.Select(token => token.Text.Replace('▁', ' '))).Trim(), tokens);
        }
    }

    private static string Words(params (int From, int To)[] spoken) =>
        string.Join(' ', spoken.SelectMany(part => Enumerable.Range(part.From, part.To - part.From)));

    [Fact]
    public void SpeechTheDecoderSkippedIsDecodedAgain()
    {
        var recording = new Recording(28) { Skipped = (10, 16) };
        var decoded = recording.Transcribe();
        Assert.Equal(Words((0, 28)), decoded.Text);
        // The whole, the gap, and the gap once more from a little earlier.
        Assert.Equal(3, recording.Passes.Count);
        Assert.Equal(Enumerable.Range(0, 28).Select(second => (double)second), decoded.Tokens.Select(token => Math.Round(token.StartSeconds)));
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(20, 28)]
    public void SpeechSkippedAtTheEdgesIsDecodedAgain(int from, int to) =>
        Assert.Equal(Words((0, 28)), new Recording(28) { Skipped = (from, to) }.Transcribe().Text);

    [Fact]
    public void SilenceIsNotDecodedAgain()
    {
        var recording = new Recording(28, (10, 16));
        Assert.Equal(Words((0, 10), (16, 28)), recording.Transcribe().Text);
        Assert.Equal([28], recording.Passes);
    }

    [Fact]
    public void SoundWithoutWordsAddsNothing()
    {
        var recording = new Recording(28) { Skipped = (10, 16) };
        recording.Write = word => recording.Passes.Count > 1 ? "." : "▁" + word;
        Assert.Equal(Words((0, 10), (16, 28)), recording.Transcribe().Text);
    }

    // The second pass starts within the word of second 9, which stands there already.
    [Fact]
    public void RestOfTheWordBeforeTheGapIsNotWrittenTwice()
    {
        var recording = new Recording(28) { Skipped = (10, 16), Late = .2 };
        recording.Write = word => recording.Passes.Count > 1 && word == "9" ? "ine" : "▁" + word;
        Assert.Equal(Words((0, 28)), recording.Transcribe().Text);
    }

    [Fact]
    public void FirstWordOfTheGapNeedsNoWordMark()
    {
        var recording = new Recording(28) { Skipped = (10, 11), Late = .2 };
        var pass = 1;
        recording.Write = word =>
        {
            var first = recording.Passes.Count > pass;
            pass = recording.Passes.Count;
            return first ? word : "▁" + word;
        };
        Assert.Equal(Words((0, 28)), recording.Transcribe().Text);
    }

    // The second pass over a long gap has several parts, and the graphics card path marks no first word.
    [Fact]
    public void PartsOfALongGapAreWordsOfTheirOwn()
    {
        // Sound for a second in every seven, so that one word is enough for it.
        var samples = Enumerable.Range(0, 70 * Rate).Select(at => at % (7 * Rate) < Rate ? .5f : 0f).ToArray();
        var (passes, first) = (0, CompleteDecoding.Parts(samples).Count);
        var decoded = CompleteDecoding.Transcribe(samples, part => ++passes <= first ? new("", []) : new("again", [new("again", 2, 2.4)]),
            SherpaOnnxPlugin.AppendTranscript, default);
        var words = decoded.Text.Split(' ');
        Assert.True(words.Length > 4);
        Assert.All(words, word => Assert.Equal("again", word));
    }

    [Fact]
    public void PartThatStaysSilentIsDecodedInShorterOnes()
    {
        var recording = new Recording(28) { Skipped = (0, 28) };
        Assert.Equal(Words((0, 28)), recording.Transcribe().Text);
        // The whole and its two halves stay silent.
        Assert.Equal(3, recording.Passes.Count(length => length >= 10));
    }

    [Fact]
    public void OneLongWordIsTaken()
    {
        var samples = Enumerable.Range(0, 5 * Rate).Select(at => at is > Rate and < Rate * 27 / 10 ? .5f : 0f).ToArray();
        var passes = 0;
        var decoded = CompleteDecoding.Transcribe(samples, _ => ++passes == 1 ? new("", [])
            : new("Donaudampfschifffahrt", [new("▁Donau", 1, 1.5), new("dampf", 1.5, 2), new("schifffahrt", 2, 2.7)]), SherpaOnnxPlugin.AppendTranscript, default);
        Assert.Equal("Donaudampfschifffahrt", decoded.Text);
    }

    [Fact]
    public void FewWordsForSecondsOfSoundAreNotTaken()
    {
        var samples = Enumerable.Repeat(.5f, 28 * Rate).ToArray();
        Assert.Equal("", CompleteDecoding.Transcribe(samples, part => part.Length == samples.Length ? new("", [])
            : new("Yeah.", [new("▁Yeah.", 2, 2.4)]), SherpaOnnxPlugin.AppendTranscript, default).Text);
    }

    // In knocks the decoder hears words too, but others with every beginning. Laughter is the same word in every pass. A
    // sentence gets one more try when the decoder stays silent.
    [Theory]
    [InlineData("one two three four", "one two three four", "one two three four")]
    [InlineData("one two three four", "zero one two free four", "one two three four")]
    [InlineData("one two three four", "five six seven four", "")]
    [InlineData("one two three four", "|one two three four", "one two three four")]
    [InlineData("one two three four", "|five six seven four", "")]
    [InlineData("one two three four", "|", "")]
    [InlineData("one two three two", "", "")]
    [InlineData("Ha ha ha ha.", null, "")]
    public void WordsCountOnlyWhenAPassFromALittleEarlierHearsThemToo(string heard, string? earlier, string expected)
    {
        var samples = Enumerable.Range(0, 7 * Rate).Select(at => at is > Rate and < 4 * Rate ? .5f : 0f).ToArray();
        var texts = new Queue<string>(["", heard, .. earlier?.Split('|') ?? []]);
        var decoded = CompleteDecoding.Transcribe(samples, _ =>
        {
            var words = texts.Dequeue().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return new(string.Join(' ', words), [.. words.Select((word, at) => new VocabularyTokenTiming("▁" + word, 1 + at * .5, 1.4 + at * .5))]);
        }, SherpaOnnxPlugin.AppendTranscript, default);
        Assert.Equal(expected, decoded.Text);
        Assert.Empty(texts);
    }

    // Both passes hear the word after the gap again.
    [Theory]
    [InlineData(true, "Hello ghost world")]
    [InlineData(false, "Hello world")]
    public void WordNextToTheGapDoesNotConfirmANewOne(bool heardTwice, string expected)
    {
        var samples = Enumerable.Range(0, 4 * Rate).Select(at => at * 10 / Rate is < 3 or (>= 10 and < 25) or >= 36 ? .5f : 0f).ToArray();
        VocabularyTokenTiming ghost = new("▁ghost", 1, 1.4), known = new("▁world", 3.52, 3.6);
        var passes = new Queue<VocabularyTokenTiming[]>([[new("▁Hello", 0, .3), new("▁world", 3.6, 4)], [ghost, known], heardTwice ? [ghost, known] : [known]]);
        var decoded = CompleteDecoding.Transcribe(samples, _ =>
        {
            var tokens = passes.Dequeue();
            return new(string.Concat(tokens.Select(token => token.Text.Replace('▁', ' '))).Trim(), tokens);
        }, SherpaOnnxPlugin.AppendTranscript, default);
        Assert.Equal(expected, decoded.Text);
        Assert.Empty(passes);
    }

    // Seconds 10 to 16 are spoken at a hundredth of the loud level.
    [Fact]
    public void QuietSpeechBetweenLoudSpeechIsDecodedAgain()
    {
        var samples = Enumerable.Range(0, 28 * Rate).Select(at => at % Rate >= Rate * 3 / 4 ? 0f : at / Rate is >= 10 and < 16 ? .001f : .1f).ToArray();
        var loud = Enumerable.Range(0, 28).Where(second => second is < 10 or >= 16).Select(second => new VocabularyTokenTiming("▁loud", second, second + .7)).ToArray();
        var quiet = Enumerable.Range(1, 5).Select(second => new VocabularyTokenTiming("▁quiet" + second, second, second + .7)).ToArray();
        var decoded = CompleteDecoding.Transcribe(samples, part => part.Length == samples.Length ? new("loud", loud) : new("quiet", quiet),
            SherpaOnnxPlugin.AppendTranscript, default);
        Assert.Equal(string.Join(' ', [.. Enumerable.Repeat("loud", 10), .. Enumerable.Range(1, 5).Select(second => "quiet" + second), .. Enumerable.Repeat("loud", 12)]), decoded.Text);
    }

    [Theory]
    [InlineData(.001f)]
    [InlineData(.01f)]
    public void SteadyNoiseIsNotSpeech(float level)
    {
        var random = new Random(1);
        var samples = Enumerable.Range(0, 25 * Rate).Select(at => at < 5 * Rate ? .3f : (random.NextSingle() - .5f) * level).ToArray();
        var speech = CompleteDecoding.Speech(samples);
        Assert.DoesNotContain(false, speech[..250]);
        Assert.DoesNotContain(true, speech[250..]);
    }

    // The gap begins with a comma, which replaces the full stop before it.
    [Theory]
    [InlineData(".", ",")]
    [InlineData(".", ".")]
    [InlineData("?!", ",")]
    public void TokensFollowPunctuationThatIsReplaced(string before, string first)
    {
        var samples = Enumerable.Range(0, 6 * Rate).Select(at => at < 2 * Rate || at >= 4 * Rate ? .5f : 0f).ToArray();
        var passes = 0;
        var decoded = CompleteDecoding.Transcribe(samples, _ => ++passes == 1
            ? new("Hello" + before + " world", [new("▁Hello", 0, .3), new(before, .3, .4), new("▁world", 4, 4.4)])
            : new(first + " again", [new(first, 1, 1.1), new("▁again", 2, 2.4)]), SherpaOnnxPlugin.AppendTranscript, default);
        Assert.Equal("Hello" + first + " again world", decoded.Text);
        Assert.Equal(decoded.Text, string.Concat(decoded.Tokens.Select(token => token.Text.Replace('▁', ' '))).Trim());
    }

    [Fact]
    public void PunctuationWithinATokenIsReplacedToo()
    {
        var samples = Enumerable.Range(0, 6 * Rate).Select(at => at < 2 * Rate || at >= 4 * Rate ? .5f : 0f).ToArray();
        var passes = 0;
        var decoded = CompleteDecoding.Transcribe(samples, _ => ++passes == 1
            ? new("Hello. world", [new("▁Hello.", 0, .3), new("▁world", 4, 4.4)])
            : new(", again", [new(",", 1, 1.1), new("▁again", 2, 2.4)]), SherpaOnnxPlugin.AppendTranscript, default);
        Assert.Equal("Hello, again world", decoded.Text);
        Assert.Equal(["▁Hello", ",", "▁again", "▁world"], decoded.Tokens.Select(token => token.Text));
    }

    [Fact]
    public void TimesNeverEndAfterTheRecording()
    {
        var samples = Enumerable.Repeat(.5f, 496003).ToArray();
        var decoded = CompleteDecoding.Transcribe(samples, part => new("a", [new("▁a", 0, part.Length / (double)Rate)]), (text, next) => text + next, default);
        Assert.All(decoded.Tokens, token => Assert.True(token.EndSeconds <= samples.Length / (double)Rate));
    }

    [Fact]
    public void LongRecordingIsCutInItsPausesAndKeepsTheTimes()
    {
        var recording = new Recording(100, (17, 19), (24, 25), (40, 43), (70, 72));
        var decoded = recording.Transcribe();
        Assert.Equal(Words((0, 17), (19, 24), (25, 40), (43, 70), (72, 100)), decoded.Text);
        Assert.Equal([18, 24, 29, 29], recording.Passes.Select(seconds => Math.Round(seconds)));
        Assert.Equal(decoded.Text, string.Join(' ', decoded.Tokens.Select(token => Math.Round(token.StartSeconds))));
    }

    [Fact]
    public void PartsWithoutAPauseStayShortAndCoverEverything()
    {
        var samples = Enumerable.Repeat(.5f, 95 * Rate).ToArray();
        var parts = CompleteDecoding.Parts(samples);
        Assert.All(parts, part => Assert.InRange(part.Count, CompleteDecoding.PartSeconds * Rate / 3, CompleteDecoding.PartSeconds * Rate));
        Assert.Equal(samples.Length, parts.Sum(part => part.Count));
        Assert.Equal(parts.Skip(1).Select(part => part.Offset), parts.SkipLast(1).Select(part => part.Offset + part.Count));
    }
}
