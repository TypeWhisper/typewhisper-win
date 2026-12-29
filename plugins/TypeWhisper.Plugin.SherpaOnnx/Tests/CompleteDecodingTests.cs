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
        Assert.Equal(2, recording.Passes.Count);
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
        var recording = new Recording(28) { Skipped = (10, 11) };
        recording.Write = word => recording.Passes.Count > 1 ? word : "▁" + word;
        Assert.Equal(Words((0, 28)), recording.Transcribe().Text);
    }

    // The second pass over a long gap has several parts, and the graphics card path marks no first word.
    [Fact]
    public void PartsOfALongGapAreWordsOfTheirOwn()
    {
        var samples = Enumerable.Repeat(.5f, 70 * Rate).ToArray();
        var (passes, first) = (0, CompleteDecoding.Parts(samples).Count);
        var decoded = CompleteDecoding.Transcribe(samples, part => ++passes == 1 ? new("Hello", [new("▁Hello", 0, .3)])
            : passes < first ? new("", [])
            : passes == first ? new("world", [new("▁world", part.Length / (double)Rate - .5, part.Length / (double)Rate)])
            : new("again", [new("again", 2, 2.4)]), SherpaOnnxPlugin.AppendTranscript, default);
        Assert.True(passes - first > 1);
        Assert.Equal("Hello " + string.Join(' ', Enumerable.Repeat("again", passes - first)) + " world", decoded.Text);
    }

    // The gap begins with a comma, which replaces the full stop before it.
    [Theory]
    [InlineData(".", ",")]
    [InlineData(".", ".")]
    [InlineData("?!", ",")]
    public void TokensFollowPunctuationThatIsReplaced(string before, string first)
    {
        var samples = Enumerable.Repeat(.5f, 6 * Rate).ToArray();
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
        var samples = Enumerable.Repeat(.5f, 6 * Rate).ToArray();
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
        Assert.All(parts, part => Assert.InRange(part.Count, 1, CompleteDecoding.PartSeconds * Rate));
        Assert.Equal(samples.Length, parts.Sum(part => part.Count));
        Assert.Equal(parts.Skip(1).Select(part => part.Offset), parts.SkipLast(1).Select(part => part.Offset + part.Count));
    }
}
