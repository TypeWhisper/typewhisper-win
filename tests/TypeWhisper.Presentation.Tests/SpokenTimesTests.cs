using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class SpokenTimesTests
{
    private static TranscriptionSegment[] Heard(string words, double each = 1) => [.. words.Split(' ').Select((word, index) => new TranscriptionSegment(word, index * each, (index + 1) * each))];
    private static double? Seconds(SpokenTimes times, string text, string word) => times.At(text.IndexOf(word, StringComparison.Ordinal))?.TotalSeconds;

    [Fact]
    public void AWordIsFoundInTheSoundAlsoAfterCorrections()
    {
        const string text = "Good morning. We need 40 chairs for the garden party, not fifty.";
        var times = SpokenTimes.Of(text, Heard("um good morning we need forty chairs um for the garden party not fifty"));
        Assert.Equal((1d, 3d, 6d, 10d), (Seconds(times, text, "Good"), Seconds(times, text, "We"), Seconds(times, text, "chairs"), Seconds(times, text, "garden")));
        // Nobody heard "40" like this, so it counts as said with the word before it. A place inside of a word is that word.
        Assert.Equal((4d, 10d), (Seconds(times, text, "40"), Seconds(times, text, "arden")));
    }

    [Fact]
    public void ALeftOutPassageDoesNotMoveTheRest()
    {
        var left = string.Join(' ', Enumerable.Range(0, 300).Select(index => "aside" + index));
        const string text = "The first point is clear. The second point needs a word from the office before Friday.";
        var times = SpokenTimes.Of(text, Heard("the first point is clear " + left + " the second point needs a word from the office before friday"));
        Assert.Equal((4d, 305d, 315d), (Seconds(times, text, "clear"), Seconds(times, text, "The second"), Seconds(times, text, "Friday")));
    }

    [Fact]
    public void AnotherTextHasNoTimesAndASentenceHasItsBeginning()
    {
        Assert.True(SpokenTimes.Of("Etwas ganz anderes steht hier.", Heard("nothing of this was said")).IsEmpty);
        Assert.Null(SpokenTimes.Of("", []).At(0));
        const string text = "One sentence here. Another one there.";
        var times = SpokenTimes.Of(text, [new("One sentence here.", 2, 4), new("Another one there.", 5, 7)]);
        Assert.Equal((2d, 5d), (Seconds(times, text, "here"), Seconds(times, text, "there")));
    }

    [Fact]
    public void LanguagesWithoutSpacesAreMatchedLetterByLetter()
    {
        const string text = "明日の会議は十時です。資料を送ります。";
        var times = SpokenTimes.Of(text, [new("明日", 0, 1), new("の", 1, 1.2), new("会議", 1.2, 2), new("は十時です", 2, 3), new("資料", 4, 5), new("を送ります", 5, 6)]);
        Assert.Equal((1.2, 2d, 4d), (Seconds(times, text, "会議"), Seconds(times, text, "十時"), Seconds(times, text, "資料")));
    }

    [Fact]
    public void SignsAboveALetterAreMarkedWithIt()
    {
        const string text = "\u0e01\u0e49\u0e02";
        Assert.Equal((0, 2), SpokenTimes.Word(text, 0));
        Assert.Equal((0, 2), SpokenTimes.Word(text, 1));
        Assert.Equal((2, 1), SpokenTimes.Word(text, 2));
        Assert.Equal((0, 1), SpokenTimes.Word("\u0e49", 0));
    }

    [Fact]
    public void LettersOutsideTheBasicPlaneHaveTimes()
    {
        const string text = "𠮷𠮷田";
        var times = SpokenTimes.Of(text, [new("𠮷", 5, 6), new("𠮷", 7, 8), new("田", 9, 10)]);
        Assert.Equal([5, 5, 7, 7, 9], Enumerable.Range(0, text.Length).Select(at => times.At(at)!.Value.TotalSeconds));
        Assert.Equal(times.Saved, SpokenTimes.Read(times.Saved).Saved);
        Assert.Equal((0, 2), SpokenTimes.Word(text, 1));
        Assert.Equal((2, 2), SpokenTimes.Word(text, 2));
        Assert.Equal((4, 1), SpokenTimes.Word(text, 4));
        // Letters of an alphabet stay together, also when each takes two characters.
        Assert.Equal((0, 4), SpokenTimes.Word("𐐀𐐁 a", 3));
        Assert.Equal(3, SpokenTimes.Of("𐐀𐐁 a", [new("𐐀𐐁", 3, 4)]).At(2)!.Value.TotalSeconds);
        // Half a letter is none.
        Assert.True(SpokenTimes.Of("\ud842", [new("a", 1, 2)]).IsEmpty);
    }

    [Fact]
    public void TheTimesComeBackAsTheyWereSaved()
    {
        const string text = "Good morning. Shall we start?";
        // The engine put a word before the one that precedes it.
        var times = SpokenTimes.Of(text, [new("Good", 0.5, 1), new("morning", 1.25, 2), new("shall", 1.2, 3), new("we", 3, 4), new("start", 4, 5)]);
        var again = SpokenTimes.Read(times.Saved);
        foreach (var place in Enumerable.Range(0, text.Length)) Assert.Equal(times.At(place), again.At(place));
        Assert.Equal([0, 500, 5, 750, 9, -50], times.Saved.Take(6));
        Assert.True(SpokenTimes.Read([1]).IsEmpty);
        Assert.True(SpokenTimes.Read([-4, 10]).IsEmpty);
        Assert.True(SpokenTimes.Read([int.MaxValue, 0, int.MaxValue, 0]).IsEmpty);
    }

    [Fact]
    public void TheSentenceThatIsHeardIsFound()
    {
        const string text = "It costs 3.50 euros. Really? Yes, see example.com for more.\nThen we go on";
        string At(string word) { var (start, length) = SpokenTimes.Sentence(text, text.IndexOf(word, StringComparison.Ordinal)); return text.Substring(start, length); }
        Assert.Equal(["It costs 3.50 euros.", "Really?", "Yes, see example.com for more.", "Then we go on"], new[] { "euros", "Really", "example", "go" }.Select(At));
        var times = SpokenTimes.Of(text, [new("It costs 3.50 euros.", 1, 2), new("Really?", 2, 3), new("Yes, see example.com for more.", 3, 4)]);
        Assert.Null(times.PlaceAt(TimeSpan.FromSeconds(0.5)));
        Assert.Equal("Really?", text.Substring(SpokenTimes.Sentence(text, times.PlaceAt(TimeSpan.FromSeconds(2.5))!.Value).Start, 7));
    }

    [Fact]
    public void AnHourOfAnotherTextIsQuicklyGivenUp()
    {
        var random = new Random(1);
        string Text(int words) => string.Join(' ', Enumerable.Range(0, words).Select(_ => "w" + random.Next(60)));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        _ = SpokenTimes.Of(Text(10_000), Heard(Text(10_000), 0.3)).IsEmpty;
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"{watch.Elapsed}");
    }

    [Theory]
    [InlineData("We don’t need 3.50 euros, right?", "don", "don’t")]
    [InlineData("We don’t need 3.50 euros, right?", "50", "3.50")]
    [InlineData("We don’t need 3.50 euros, right?", "euros", "euros")]
    [InlineData("We don’t need 3.50 euros, right?", ", right", "")]
    [InlineData("Schick die E-Mail.", "Mail", "E-Mail")]
    [InlineData("明日の会議", "会", "会")]
    [InlineData("शुभ नमस्ते दोस्त", "स्ते", "नमस्ते")]
    public void AWordIsMarkedWhole(string text, string at, string word)
    {
        var (start, length) = SpokenTimes.Word(text, text.IndexOf(at, StringComparison.Ordinal));
        Assert.Equal(word, text.Substring(start, length));
    }

    [Theory]
    [InlineData("नमस्ते दोस्त", new[] { "नमस्ते", "दोस्त" }, "नमस्ते")]
    [InlineData("明日の会議は東京です", new[] { "明日", "の", "会議", "は", "東京", "です" }, "明日")]
    public void AWordOfSeveralPiecesHasATimeOfItsOwn(string text, string[] words, string first)
    {
        var times = SpokenTimes.Of(text, [.. words.Select((word, index) => new TranscriptionSegment(word, index, index + 1))]);
        Assert.True(times.KnowsWords);
        var said = times.WordAt(TimeSpan.FromSeconds(0.5))!.Value;
        var (from, to) = (SpokenTimes.Word(text, said.First), SpokenTimes.Word(text, said.Last));
        Assert.Equal(first, text[from.Start..(to.Start + to.Length)]);
        Assert.True(SpokenTimes.Read(times.Saved).KnowsWords);
    }

    [Fact]
    public void ASentenceWithoutSpacesIsNoWord() =>
        Assert.False(SpokenTimes.Of("明日の会議は東京で行われます。では始めましょう。", [new("明日の会議は東京で行われます。", 0, 3), new("では始めましょう。", 3, 5)]).KnowsWords);

    [Fact]
    public void ItIsKnownWhetherTheWordsHaveTimesOfTheirOwn()
    {
        const string text = "Good morning everybody. Shall we start with the garden?";
        Assert.False(SpokenTimes.Of(text, [new("Good morning everybody.", 0, 2), new("Shall we start with the garden?", 2, 4)]).KnowsWords);
        Assert.True(SpokenTimes.Of(text, Heard(text)).KnowsWords);
        Assert.False(SpokenTimes.Of("", []).KnowsWords);
        Assert.Null(SpokenTimes.Of(text, [new("Good morning everybody.", 0, 2), new("Shall we start with the garden?", 2, 4)]).WordAt(TimeSpan.FromSeconds(1)));
        Assert.Equal((text.Length, 0), SpokenTimes.Word(text, 500));
    }
}
