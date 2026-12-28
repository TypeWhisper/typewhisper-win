using System.Globalization;
using TypeWhisper.Core.Models;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class HistoryTextsTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(1), "test", "test");
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE"), English = CultureInfo.GetCultureInfo("en-US");

    private static TranscriptionRecord Record(string id, DateTime utc, string text = "one two three", string? app = null, double seconds = 5) =>
        new() { Id = id, Timestamp = utc, RawText = text, FinalText = text, AppName = app, DurationSeconds = seconds };

    private static string[] Marked(string text, IReadOnlyList<TextPart> parts) => [.. parts.Select(part => text.Substring(part.Start, part.Length))];

    [Fact]
    public void EachDayStandsUnderItsHeadingInLocalTime()
    {
        // 23:30 UTC is already the next day in Berlin.
        TranscriptionRecord[] records = [Record("a", new(2026, 3, 11, 23, 30, 0)), Record("b", new(2026, 3, 11, 10, 0, 0)), Record("c", new(2026, 3, 11, 9, 0, 0))];
        var lines = HistoryTexts.Lines(records, true, new HashSet<DateOnly>(), Berlin);
        Assert.Equal([null, "a", null, "b", "c"], lines.Select(line => line.Record?.Id));
        Assert.Equal(new DateOnly(2026, 3, 12), lines[0].Day);
        Assert.Equal((2, 6), (lines[2].Entries, lines[2].Words));
    }

    [Theory]
    [InlineData(""), InlineData(" "), InlineData("one"), InlineData("  one  two "), InlineData("one\ttwo\nthree four"), InlineData("one two three")]
    public void WordsAreCountedLikeInTheRecord(string text) => Assert.Equal(Record("a", default, text).WordCount, HistoryTexts.WordCount(text));

    [Fact]
    public void AClosedDayKeepsItsHeadingAndItsCount()
    {
        TranscriptionRecord[] records = [Record("a", new(2026, 3, 12, 8, 0, 0)), Record("b", new(2026, 3, 11, 8, 0, 0))];
        var lines = HistoryTexts.Lines(records, true, new HashSet<DateOnly> { new(2026, 3, 12) }, Berlin);
        Assert.Equal([null, null, "b"], lines.Select(line => line.Record?.Id));
        Assert.True(lines[0].Collapsed);
        Assert.Equal(1, lines[0].Entries);
    }

    [Fact]
    public void EntriesSortedByAnythingElseHaveNoHeadings() =>
        Assert.Equal(["a", "b"], HistoryTexts.Lines([Record("a", new(2026, 3, 1)), Record("b", new(2026, 3, 5))], false, new HashSet<DateOnly>(), Berlin).Select(line => line.Record?.Id));

    [Theory]
    [InlineData("2026-03-12", "Today")]
    [InlineData("2026-03-13", "Today")]
    [InlineData("2026-03-11", "Yesterday")]
    [InlineData("2026-03-07", "Samstag")]
    [InlineData("2026-03-05", "5. März")]
    [InlineData("2025-12-31", "31. Dezember 2025")]
    public void ADayIsNamedInTheLanguageOfTheApp(string day, string name) =>
        Assert.Equal(name, HistoryTexts.DayName(DateOnly.ParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture), new(2026, 3, 12), German));

    [Theory]
    [InlineData("ja", "2025年12月31日")]
    [InlineData("zh-Hans", "2025年12月31日")]
    [InlineData("en-US", "December 31, 2025")]
    public void AnOlderDayHasNoWeekday(string language, string name) =>
        Assert.Equal(name, HistoryTexts.DayName(new(2025, 12, 31), new(2026, 3, 12), CultureInfo.GetCultureInfo(language)));

    [Fact]
    public void TheTitleTakesTheTimeFromTheRegionAndTheDayFromTheLanguage()
    {
        var now = new DateTimeOffset(2026, 3, 12, 20, 0, 0, TimeSpan.FromHours(1));
        Assert.Equal("Samstag, 3:05 PM in Outlook", HistoryTexts.Title(Record("a", new(2026, 3, 7, 14, 5, 0), app: "Outlook"), now, English, German, Berlin).Replace('\u202f', ' '));
        Assert.Equal("Today, 15:05", HistoryTexts.Title(Record("a", new(2026, 3, 12, 14, 5, 0)), now, German, English, Berlin));
    }

    [Theory]
    [InlineData(14.2, "Spoken for 14 s")]
    [InlineData(59.6, "Spoken for 1 min 0 s")]
    [InlineData(3725, "Spoken for 1 h 2 min")]
    [InlineData(double.NaN, "Spoken for 0 s")]
    [InlineData(-3, "Spoken for 0 s")]
    public void TheLengthIsRoundedToWhatMatters(double seconds, string text) => Assert.Equal(text, HistoryTexts.Spoken(Record("a", default, seconds: seconds)));

    [Fact]
    public void OnlyWordsThatSoundDifferentAreMarked()
    {
        const string before = "hallo danke für die rückmeldung den workshop am zwölften märz verschieben wir";
        const string after = "Danke für die schnelle Rückmeldung. Den Workshop am 12. März verschieben wir.";
        var changes = HistoryTexts.Changes(before, after)!;
        Assert.Equal(["hallo", "zwölften"], Marked(before, changes.Before));
        Assert.Equal(["schnelle", "12."], Marked(after, changes.After));
        Assert.False(changes.Rewritten);
    }

    [Fact]
    public void CapitalsAndPunctuationAloneMarkNothing()
    {
        var changes = HistoryTexts.Changes("i think so – yes", "I think so, yes!")!;
        Assert.Empty(changes.Before);
        Assert.Empty(changes.After);
        Assert.False(changes.Rewritten);
    }

    [Fact]
    public void NeighboringWordsAreOneMark()
    {
        const string after = "We meet on Friday at ten.";
        Assert.Equal(["on Friday"], Marked(after, HistoryTexts.Changes("we meet tomorrow at ten", after)!.After));
    }

    [Fact]
    public void TextWithoutSpacesIsComparedByCharacter()
    {
        const string after = "明日の会議は十時からです。";
        var changes = HistoryTexts.Changes("明日の会議は九時からです", after)!;
        Assert.Equal(["十"], Marked(after, changes.After));
        Assert.False(changes.Rewritten);
    }

    [Fact]
    public void ASignBetweenJapaneseWordsDoesNotMoveTheMarks()
    {
        const string before = "ジョン・スミス が 来た", after = "ジョン・スミス で 来た";

        var changes = HistoryTexts.Changes(before, after)!;

        Assert.Equal(["が"], Marked(before, changes.Before));
        Assert.Equal(["で"], Marked(after, changes.After));
        // Differences before the sign, so that it lies among the compared words.
        Assert.Equal(["ョン", "が"], Marked(before, HistoryTexts.Changes(before, "ジェイ・スミス で 来た")!.Before));
    }

    [Fact]
    public void ATranslationCountsAsRewritten() => Assert.True(HistoryTexts.Changes("können wir uns am freitag treffen", "Can we meet on Friday?")!.Rewritten);

    [Fact]
    public void ALongTextIsComparedOnlyWhereItChanged()
    {
        var words = string.Join(' ', Enumerable.Range(0, 20_000));
        Assert.Equal(["new"], Marked(words + " new end", HistoryTexts.Changes(words + " old end", words + " new end")!.After));
        Assert.Null(HistoryTexts.Changes(words, string.Join(' ', Enumerable.Range(1, 20_000).Reverse())));
    }

    [Fact]
    public void EmptyTextsHaveNoMarks()
    {
        Assert.Empty(HistoryTexts.Changes("", "")!.After);
        Assert.Equal(["new"], Marked("new", HistoryTexts.Changes("", "new")!.After));
        Assert.Equal(["gone"], Marked("gone", HistoryTexts.Changes("gone", "")!.Before));
    }

    private static MemoryStream Wave(short[] samples, short bits = 16, byte[]? before = null)
    {
        var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        writer.Write("RIFF"u8); writer.Write(36 + samples.Length * 2); writer.Write("WAVE"u8);
        if (before is not null) { writer.Write("LIST"u8); writer.Write(before.Length); writer.Write(before); if (before.Length % 2 == 1) writer.Write((byte)0); }
        writer.Write("fmt "u8); writer.Write(16); writer.Write((short)1); writer.Write((short)1); writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write(bits);
        writer.Write("data"u8); writer.Write(samples.Length * 2);
        foreach (var sample in samples) writer.Write(sample);
        writer.Flush();
        stream.Position = 0;
        return stream;
    }

    [Fact]
    public void TheShapeOfARecordingFollowsItsLoudness()
    {
        short[] samples = [0, 0, 100, -200, 50, 0, -400, 10];
        Assert.Equal([0, 0.5f, 0.125f, 1], HistoryTexts.Loudness(Wave(samples), 4)!);
        Assert.Equal([0, 0.5f, 0.125f, 1], HistoryTexts.Loudness(Wave(samples, before: [1, 2, 3]), 4)!);
    }

    [Theory]
    [InlineData("b", false, false, true)]
    [InlineData("b", true, true, true)]
    [InlineData("b", true, false, false)]
    [InlineData("a", true, false, true)]
    [InlineData("gone", false, true, false)]
    [InlineData("unsaved", false, false, true)]
    [InlineData(null, false, false, false)]
    public void TheOpenEntryStaysWhileItIsListed(string? open, bool follow, bool playing, bool expected)
    {
        TranscriptionRecord[] visible = [new() { Id = "a", Timestamp = default, RawText = "", FinalText = "" }, new() { Id = "b", Timestamp = default, RawText = "", FinalText = "" }];
        Assert.Equal(expected, HistoryTexts.StaysOpen(open, "unsaved", visible, follow, playing));
        // A search without a result leaves nothing open, also not what plays.
        Assert.Equal(open == "unsaved" && !follow, HistoryTexts.StaysOpen(open, "unsaved", [], follow, playing));
    }

    [Fact]
    public void AFileThatCannotBeReadHasNoShape()
    {
        Assert.Null(HistoryTexts.Loudness(Wave([1, 2], bits: 24), 4));
        Assert.Null(HistoryTexts.Loudness(new MemoryStream([1, 2, 3]), 4));
        var cut = Wave([1, 2, 3, 4]);
        cut.SetLength(30);
        Assert.Null(HistoryTexts.Loudness(cut, 4));
        Assert.Equal(new float[4], HistoryTexts.Loudness(Wave([]), 4)!);
    }

    [Fact]
    public void FewerBarsKeepTheLoudestPartsAndMoreBarsRepeatThem()
    {
        Assert.Equal([0.5f, 1], HistoryTexts.Bars([0.1f, 0.5f, 1, 0.2f], 2));
        Assert.Equal([0.1f, 0.1f, 0.9f, 0.9f], HistoryTexts.Bars([0.1f, 0.9f], 4));
    }
}
