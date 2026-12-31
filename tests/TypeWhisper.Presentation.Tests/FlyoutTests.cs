using System.Globalization;
using TypeWhisper.Core.Models;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class FlyoutTests
{
    private static readonly ScreenRect Display = new(0, 0, 1920, 1080);

    [Theory]
    // Taskbar at the bottom, top, left and right with the icon at its clock end.
    [InlineData(0, 0, 1920, 1032, 1700, 1040, 1452, 352)]
    [InlineData(0, 48, 1920, 1032, 1700, 8, 1452, 60)]
    [InlineData(62, 0, 1858, 1080, 15, 900, 74, 400)]
    [InlineData(0, 0, 1858, 1080, 1870, 900, 1390, 400)]
    // A taskbar that hides itself leaves no gap, so only the icon tells the edge.
    [InlineData(0, 0, 1920, 1080, 1700, 5, 1452, 12)]
    // In right-to-left Windows the icon stands at the left.
    [InlineData(0, 0, 1920, 1032, 100, 1040, 12, 352)]
    public void TheWindowOpensInTheCornerAtTheIcon(int workX, int workY, int workWidth, int workHeight, int iconX, int iconY, int x, int y)
    {
        var placed = FlyoutPlacement.Place(Display, new(workX, workY, workWidth, workHeight), new(iconX, iconY, 32, 32), 456, 668, 1);
        Assert.Equal(new ScreenRect(x, y, 456, 668), placed);
    }

    [Theory]
    [InlineData(0, 0, 1920, 1032, 1452, 352)]
    [InlineData(0, 48, 1920, 1032, 1452, 60)]
    [InlineData(62, 0, 1858, 1080, 74, 400)]
    [InlineData(0, 0, 1920, 1080, 1452, 400)]
    public void WithoutAnIconTheTaskbarTellsTheCorner(int workX, int workY, int workWidth, int workHeight, int x, int y)
    {
        var work = new ScreenRect(workX, workY, workWidth, workHeight);
        Assert.Equal(new ScreenRect(x, y, 456, 668), FlyoutPlacement.Place(Display, work, null, 456, 668, 1));
        // The icon is on another display: that one says nothing about this display.
        Assert.Equal(new ScreenRect(x, y, 456, 668), FlyoutPlacement.Place(Display, work, new(-200, 5, 32, 32), 456, 668, 1));
    }

    [Theory]
    [InlineData(1.0, 1920, 1080)]
    [InlineData(1.5, 1920, 1080)]
    [InlineData(2.0, 1920, 1080)]
    [InlineData(1.0, 1280, 600)]
    [InlineData(2.0, 1366, 768)]
    [InlineData(3.0, 800, 600)]
    public void TheWindowStaysInsideTheWorkAreaAtEveryScale(double scale, int width, int height)
    {
        var display = new ScreenRect(-width, 200, width, height);
        var work = display with { Height = height - (int)(48 * scale) };
        var placed = FlyoutPlacement.Place(display, work, new(-150, 200 + height - 40, 32, 32), 456, 668, scale);
        var margin = (int)Math.Round(12 * scale);
        Assert.Equal(work.Right - margin, placed.Right);
        Assert.Equal(work.Bottom - margin, placed.Bottom);
        Assert.True(placed.X >= work.X + margin && placed.Y >= work.Y + margin);
        Assert.Equal(Math.Min((int)(456 * scale), work.Width - 2 * margin), placed.Width);
        Assert.Equal(Math.Min((int)(668 * scale), work.Height - 2 * margin), placed.Height);
    }

    [Theory]
    [InlineData(0x31, true, false, false, 0)]
    [InlineData(0x39, true, false, false, 8)]
    [InlineData(0x63, true, false, false, 2)]
    [InlineData(0x30, true, false, false, null)]
    [InlineData(0x31, false, false, false, null)]
    // AltGr+2 and AltGr+3 type characters.
    [InlineData(0x32, true, true, false, null)]
    [InlineData(0x32, true, false, true, null)]
    [InlineData(0x41, true, false, false, null)]
    public void OnlyCtrlAndADigitInsertARow(int key, bool control, bool alt, bool shift, int? row) =>
        Assert.Equal(row, FlyoutKeys.InsertedRow(key, control, alt, shift));

    [Theory]
    [InlineData(0x11, true)]
    [InlineData(0x33, true)]
    [InlineData(0x63, true)]
    [InlineData(0x0D, true)]
    [InlineData(0x41, false)]
    public void KeysThatReachTheAppCountAsHeld(int key, bool held) => Assert.Equal(held, FlyoutKeys.Held(down => down == key));

    [Fact]
    public async Task TheTargetComesToTheFrontOnlyAfterTheKeysAreUp()
    {
        var steps = new List<string>();
        var polls = 0;
        var inserted = await ReleasedInsertion.RunAsync(
            () => { var held = polls++ < 3; steps.Add(held ? "held" : "up"); return held; },
            () => { steps.Add("wait"); return Task.CompletedTask; }, () => true,
            () => { steps.Add("activate"); return Task.FromResult(true); },
            () => { steps.Add("insert"); return Task.FromResult(true); });
        Assert.True(inserted);
        Assert.Equal(["held", "wait", "held", "wait", "held", "wait", "up", "activate", "insert"], steps);
    }

    [Fact]
    public async Task NothingIsActivatedWhileKeysStayDownOrTheTargetIsGone()
    {
        var waits = 0;
        Task<bool> Never() => throw new InvalidOperationException("must not run");
        Assert.False(await ReleasedInsertion.RunAsync(() => true, () => { waits++; return Task.CompletedTask; }, () => true, Never, Never));
        Assert.Equal(80, waits);
        Assert.False(await ReleasedInsertion.RunAsync(() => false, () => Task.CompletedTask, () => false, Never, Never));
        Assert.False(await ReleasedInsertion.RunAsync(() => false, () => Task.CompletedTask, () => true, () => Task.FromResult(false), Never));
    }

    [Fact]
    public void AChoiceCountsForTheDictationTheFieldStandsFor()
    {
        var field = new FlyoutWorkflow();
        Assert.False(field.StandFor(recording: false));
        Assert.True(field.Choose("mail", _ => throw new InvalidOperationException("no dictation runs")));
        Assert.Equal("mail", field.NextId);

        // The list was open while the dictation started or ended, so what it shows no longer counts.
        Assert.True(field.StandFor(recording: true));
        Assert.False(field.StandFor(recording: true));
        var chosen = new List<string?>();
        Assert.True(field.Choose("note", id => { chosen.Add(id); return true; }));
        Assert.True(field.Choose(FlyoutWorkflow.Automatic, id => { chosen.Add(id); return true; }));
        Assert.Equal(["note", null], chosen);
        // The dictation has just ended and takes nothing more. The next one keeps its own choice.
        Assert.False(field.Choose("note", _ => false));
        Assert.Equal("mail", field.NextId);

        Assert.True(field.StandFor(recording: false));
        Assert.True(field.Choose(FlyoutWorkflow.Automatic, _ => false));
        Assert.Null(field.NextId);
    }

    [Fact]
    public async Task AHeldEnterInsertsOnce()
    {
        var (delivery, released, started) = (new SingleDelivery(), new TaskCompletionSource(), 0);
        Task Choose() => delivery.RunAsync(() => { started++; return released.Task; });
        var first = Choose();
        // The key repeats while the first choice waits for it.
        Assert.True(Choose().IsCompleted && Choose().IsCompleted);
        Assert.True(delivery.Running);
        Assert.Equal(1, started);
        released.SetResult();
        await first;
        await Choose();
        Assert.Equal(2, started);
    }

    [Fact]
    public async Task AFailedInsertionLetsTheUserChooseAgain()
    {
        var delivery = new SingleDelivery();
        await Assert.ThrowsAsync<InvalidOperationException>(() => delivery.RunAsync(() => Task.FromException(new InvalidOperationException())));
        Assert.False(delivery.Running);
        var again = false;
        await delivery.RunAsync(() => { again = true; return Task.CompletedTask; });
        Assert.True(again);
    }

    [Fact]
    public void ASecondClickOnTheIconClosesTheWindow()
    {
        var toggle = new FlyoutToggle();
        Assert.True(toggle.Opens(1000));
        toggle.LostFocus(2000);
        toggle.Pressed(open: false, 2010);
        Assert.False(toggle.Opens(2120));
        // The next click is a new one.
        toggle.Pressed(open: false, 2250);
        Assert.True(toggle.Opens(2300));
        // The window says only after the press that it lost the focus.
        toggle.Pressed(open: true, 5000);
        toggle.LostFocus(5010);
        Assert.False(toggle.Opens(5100));
    }

    [Fact]
    public void AClickElsewhereDoesNotSwallowTheNextClickOnTheIcon()
    {
        var toggle = new FlyoutToggle();
        toggle.LostFocus(2000);
        toggle.Pressed(open: false, 2900);
        Assert.True(toggle.Opens(3000));
        // Enter on the icon, right after the window closed: nothing was pressed with the mouse.
        toggle.LostFocus(4000);
        Assert.True(toggle.Opens(4100));
        // Pressed on the icon, but dragged away: the click never came.
        toggle.Pressed(open: true, 6000);
        Assert.True(toggle.Opens(9000));
    }

    private static TranscriptionRecord Record(string id, DateTime utc, string text, string? app = null, string? workflow = null) => new()
    { Id = id, Timestamp = utc, RawText = text, FinalText = text, AppName = app, ProfileName = workflow };

    private static readonly DateTimeOffset Now = new(2026, 12, 25, 15, 0, 0, TimeSpan.Zero);
    private static readonly TranscriptionRecord[] Records =
    [
        Record("old", new(2026, 12, 3, 9, 0, 0, DateTimeKind.Utc), "Angebot an die Werkstatt"),
        Record("noon", new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc), "Guten Tag Frau Beispiel", "Outlook", "E-Mail"),
        Record("empty", new(2026, 12, 25, 14, 0, 0, DateTimeKind.Utc), "  "),
        Record("latest", new(2026, 12, 25, 14, 30, 0, DateTimeKind.Utc), "Bitte drei Schrauben", "Notepad"),
        Record("yesterday", new(2026, 12, 24, 14, 30, 0, DateTimeKind.Utc), "Der Tag war lang", "Outlook")
    ];

    [Theory]
    [InlineData("", "latest,noon,yesterday,old")]
    [InlineData("outlook", "noon,yesterday")]
    [InlineData("tag  OUTLOOK", "noon,yesterday")]
    [InlineData("tag beispiel", "noon")]
    [InlineData("e-mail", "noon")]
    [InlineData("nichts davon", "")]
    public void SearchFindsEveryWordInTextAppAndWorkflow(string query, string expected) =>
        Assert.Equal(expected, string.Join(',', FlyoutContents.Dictations(Records, query, 20).Select(record => record.Id)));

    [Fact]
    public void TheListIsShortAndGroupedByDay()
    {
        Assert.Equal(2, FlyoutContents.Dictations(Records, "", 2).Count);
        var sections = FlyoutContents.Sections(FlyoutContents.Dictations(Records, "", 20), Now, TimeZoneInfo.Utc);
        Assert.Equal([HistoryDateGroup.Today, HistoryDateGroup.Yesterday, HistoryDateGroup.ThisMonth], sections.Select(section => section.Group));
        Assert.Equal(["latest", "noon"], sections[0].Records.Select(record => record.Id));
        Assert.Equal(7, FlyoutContents.WordsToday(Records, Now, TimeZoneInfo.Utc));
    }

    [Fact]
    public void CommandsAreOnlyFoundBySearching()
    {
        FlyoutCommand[] commands = [new("Diktat-Tastenkürzel pausieren", "pause", () => { }), new("Letztes Diktat kopieren", "copy", () => { }, "clipboard Zwischenablage"), new("Kopieren", "copy", () => { })];
        Assert.Empty(FlyoutContents.Commands(commands, "  "));
        Assert.Equal(["Kopieren", "Letztes Diktat kopieren"], FlyoutContents.Commands(commands, "kopieren").Select(command => command.Title));
        Assert.Equal(["Letztes Diktat kopieren"], FlyoutContents.Commands(commands, "zwischenablage diktat").Select(command => command.Title));
    }

    [Theory]
    [InlineData("2026-12-25T14:30:00", "14:30")]
    [InlineData("2026-12-24T09:05:00", "09:05")]
    [InlineData("2026-12-21T09:05:00", "Mo")]
    [InlineData("2026-12-03T09:05:00", "3. Dez")]
    [InlineData("2025-12-31T09:05:00", "2025")]
    public void OldEntriesShowTheDayInTheLanguageOfTheApp(string utc, string expected)
    {
        var german = CultureInfo.GetCultureInfo("de-DE");
        Assert.Equal(expected, FlyoutContents.When(DateTime.Parse(utc, CultureInfo.InvariantCulture), Now, german, german, TimeZoneInfo.Utc).TrimEnd('.'));
    }

    [Fact]
    public void ARowShowsOneLine() => Assert.Equal("Erste Zeile zweite", FlyoutContents.Line("\n Erste Zeile\r\nzweite \n"));

    // A stage of 200, a heading and entries of 60 with a gap of 1, as in the small window.
    private static FlyoutPart[] Parts(int entries, double selected = 60)
    {
        var parts = new List<FlyoutPart> { new(0, 200, false), new(210, 240, false) };
        for (var index = 0; index < entries; index++) { var top = parts[^1].Bottom + 1; parts.Add(new(top, top + (index == 0 ? selected : 60), true)); }
        return [.. parts];
    }

    [Fact]
    public void TheListEndsBehindTheLastEntryThatFits()
    {
        var parts = Parts(10);
        var (offset, height) = FlyoutRest.At(parts, parts[^1].Bottom + 10, 500, 0, 0, forward: false);

        Assert.Equal(0, offset);
        Assert.Equal(parts[5].Bottom, height);
        Assert.True(parts[6].Bottom > 500);
    }

    [Fact]
    public void AShortListUsesTheWholeRoom() => Assert.Equal((0d, 500d), FlyoutRest.At(Parts(2), 400, 500, 0, 0, forward: false));

    [Theory]
    [InlineData(230, true)]
    [InlineData(300, true)]
    [InlineData(430, true)]
    [InlineData(300, false)]
    [InlineData(430, false)]
    [InlineData(5000, true)]
    public void AfterScrollingNoEntryIsCutOff(double wanted, bool forward)
    {
        var parts = Parts(20, selected: 180);
        var length = parts[^1].Bottom + 10;
        var (offset, height) = FlyoutRest.At(parts, length, 500, forward ? 0 : length - 500, wanted, forward);

        Assert.InRange(height, 1, 500);
        Assert.InRange(offset, 0, length - height + 0.01);
        Assert.All(parts.Where(part => part.Entry), part => Assert.True(part.Bottom <= offset + 0.5 || part.Top >= offset + height - 0.5
            || part.Top >= offset - 0.5 && part.Bottom <= offset + height + 0.5));
        // Scrolling always moves on, however small the step is.
        if (wanted < length - 500) Assert.True(forward ? offset >= wanted : offset <= wanted);
        // The place it rests at is not left again.
        Assert.Equal((offset, height), FlyoutRest.At(parts, length, 500, offset, offset, forward));
        Assert.Equal((offset, height), FlyoutRest.At(parts, length, 500, offset, offset, !forward));
    }

    [Fact]
    public void ATextLongerThanTheWindowCanBeRead()
    {
        var parts = Parts(5, selected: 1500);
        Assert.Equal((600d, 500d), FlyoutRest.At(parts, parts[^1].Bottom + 10, 500, 480, 600, forward: true));
    }

    // The entry goes from 241 to 1741 and the next one starts at 1742.
    [Theory]
    [InlineData(1180, 1300, true, 1241)]
    [InlineData(1241, 1361, true, 1742)]
    [InlineData(1742, 1622, false, 1241)]
    [InlineData(1241, 1121, false, 1121)]
    [InlineData(1180, 2000, true, 2047)]
    public void TheEndOfALongTextIsNotSkipped(double from, double wanted, bool forward, double expected)
    {
        var parts = Parts(20, selected: 1500);
        var length = parts[^1].Bottom + 10;
        var (offset, _) = FlyoutRest.At(parts, length, 500, from, wanted, forward);

        Assert.Equal(expected, offset);
        Assert.Equal(offset, FlyoutRest.At(parts, length, 500, offset, offset, forward).Offset);
        Assert.Equal(offset, FlyoutRest.At(parts, length, 500, offset, offset, !forward).Offset);
    }

    [Fact]
    public void ALongTextAtTheEndOfTheListIsReadToTheEnd()
    {
        var parts = Parts(1, selected: 1500);
        var length = parts[^1].Bottom + 10;

        Assert.Equal(length - 500, FlyoutRest.At(parts, length, 500, 1100, length - 500, forward: true).Offset);
        Assert.Equal(length - 500, FlyoutRest.At(parts, length, 500, length - 500, length - 500, forward: false).Offset);
    }

    [Fact]
    public void ASelectedEntryShowsAsAWhole()
    {
        var parts = Parts(20);
        for (var index = 2; index < parts.Length; index++)
        {
            var length = parts[^1].Bottom + 10;
            var (offset, height) = FlyoutRest.At(parts, length, 500, 0, FlyoutRest.Showing(parts, 500, 0, index), forward: false);
            Assert.True(parts[index].Top >= offset - 0.5 && parts[index].Bottom <= offset + height + 0.5, $"entry {index}");
        }
        // Going up to the first entry of a day brings its heading along.
        Assert.Equal(parts[1].Top, FlyoutRest.Showing(parts, 500, 900, 2));
    }
}
