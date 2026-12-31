using System.Globalization;
using TypeWhisper.Core;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

[Collection(ModelDownloadRequirementLanguageCollection.Name)]
public sealed class RecordingListTests : IDisposable
{
    private const string Id = "b651f68c38b84d6db0bbcaed56f0f6b7";
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB"), German = CultureInfo.GetCultureInfo("de-DE");
    private readonly string _language = Loc.Language;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "typewhisper-list-" + Guid.NewGuid());

    public RecordingListTests() { Loc.Use("en"); Directory.CreateDirectory(_root); }
    public void Dispose() { Loc.Use(_language); Directory.Delete(_root, true); }

    private static RecorderLibraryEntry Entry(string name, TimeSpan? length = null, RecordingInfo? info = null, string? error = null) =>
        new("C:/recordings/" + name + ".wav", name + ".wav", DateTimeOffset.UtcNow, 1, length, error) { Info = info };
    private static RecordingItem Item(RecorderLibraryEntry entry, RecordingText? text = null, CultureInfo? culture = null) =>
        RecordingList.Of(entry, text, culture ?? English, culture ?? English, TimeZoneInfo.Utc);
    private static FileTranscriptionOutput Output(string text) => new(text, "provider", "model", 2530, []) { DisplayName = "Model" };

    [Theory]
    [InlineData("recording-20261226-112000-" + Id, "Recording 26 December, 11:20")]
    [InlineData("recording-recovered-20261226-112000-" + Id, "Recovered recording")]
    [InlineData("recording-Team - Monday-20261226-112000-" + Id, "Team - Monday")]
    [InlineData("Interview", "Interview")]
    public void ARecordingIsCalledWhatTheUserCalledIt(string file, string title) => Assert.Equal(title, Item(Entry(file)).Title);

    [Fact]
    public void ARecordingWithoutANameIsCalledByItsBeginningInTheLanguageOfTheApp()
    {
        Loc.Use("de");
        var item = Item(Entry("recording-20261226-112000-" + Id, TimeSpan.FromMinutes(50)), culture: German);
        Assert.Equal("Aufnahme 26. Dezember, 10:30", item.Title);
        Assert.Equal(new DateTimeOffset(2026, 12, 26, 10, 30, 0, TimeSpan.Zero), item.At);
    }

    [Fact]
    public async Task TheTimesOfAFileBelongToTheTextThatIsShown()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
        File.WriteAllBytes(path, [1]);
        try
        {
            var queue = new FileTranscriptionQueue();
            Assert.Null(queue.Add(path));
            var job = queue.Jobs[0];
            await queue.RunAsync((_, _, _) => Task.FromResult(Output("first text") with { Words = [new("first", 1, 2), new("text", 2, 3)] }), _ => null, job);
            var shown = RecordingList.Of(job);
            Assert.True(queue.Repeat(job));
            await queue.RunAsync((_, _, _) => Task.FromResult(Output("text first") with { Words = [new("text", 8, 9), new("first", 9, 10)] }), _ => null, job);
            Assert.Equal("text first", job.Result!.Text);
            Assert.Equal(1, shown.SpokenTimes.At(0)!.Value.TotalSeconds);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void WhatWindowsDoesNotAcceptInAFileNameStaysInTheTitle() =>
        Assert.Equal("Call: 10/12", Item(Entry("recording-Call_ 10_12-20261226-112000-" + Id, info: new("Call: 10/12", true, true))).Title);

    [Fact]
    public void ARecordingShowsWhatItRecorded()
    {
        Assert.Equal((RecordingKind.Computer, false), Kind(new(null, false, true)));
        Assert.Equal((RecordingKind.Computer, true), Kind(new(null, true, true)));
        Assert.Equal((RecordingKind.Microphone, false), Kind(new(null, true, false)));
        Assert.Equal((RecordingKind.Recording, false), Kind(null));
        static (RecordingKind, bool) Kind(RecordingInfo? info) { var item = Item(Entry("a", info: info)); return (item.Kind, item.Both); }
    }

    [Fact]
    public void ARecordingShowsHowFarItsTextIs()
    {
        Assert.Equal(RecordingState.NoText, Item(Entry("a")).State);
        Assert.Equal(RecordingState.Asking, Item(Entry("a"), new() { Status = RecordingTextStatus.Asking }).State);
        var ready = Item(Entry("a", TimeSpan.FromSeconds(3)), new() { Status = RecordingTextStatus.Ready, Text = "Hello", Warning = "Not in the history", DisplayName = "Model", Segments = [new("Hello", 0, 2)] });
        Assert.Equal((RecordingState.Ready, "Hello", "Not in the history", "Model", true), (ready.State, ready.Text, ready.Problem, ready.Model, ready.HasSubtitles));
        var failed = Item(Entry("a"), new() { Status = RecordingTextStatus.Failed, Error = "No answer" });
        Assert.Equal((RecordingState.Failed, "No answer", false), (failed.State, failed.Problem, failed.HasSubtitles));
        // Whatever is known about its text, a file that cannot be read can only be shown or deleted.
        Assert.Equal(RecordingState.Damaged, Item(Entry("a", error: "truncated"), new() { Status = RecordingTextStatus.Ready, Text = "Hello" }).State);
    }

    [Fact]
    public async Task AFileIsInTheSameListWithItsText()
    {
        var queue = new FileTranscriptionQueue();
        foreach (var name in new[] { "Interview part 2.mp3", "Webinar.MP4", "Broken.wav" }) Assert.Null(queue.Add(Path.Combine(_root, name)));
        Assert.Equal([RecordingKind.File, RecordingKind.Video, RecordingKind.File], queue.Jobs.Select(job => RecordingList.Of(job).Kind));
        Assert.All(queue.Jobs, job => Assert.Equal(RecordingState.NoText, RecordingList.Of(job).State));
        var release = new TaskCompletionSource();
        var run = queue.RunAsync(async (path, _, _) =>
        {
            await release.Task;
            return path.EndsWith("Broken.wav") ? throw new IOException("No sound") : Output("So how did the workshop start?");
        });
        Assert.Equal([RecordingState.Transcribing, RecordingState.Waiting, RecordingState.Waiting], queue.Jobs.Select(job => RecordingList.Of(job).State));
        release.SetResult();
        await run;
        var ready = RecordingList.Of(queue.Jobs[0]);
        Assert.Equal(("Interview part 2.mp3", RecordingState.Ready, "So how did the workshop start?", "Model", "42:10"), (ready.Title, ready.State, ready.Text, ready.Model, RecordingList.Clock(ready.Length!.Value)));
        Assert.Equal("Interview part 2", ready.Export.Name);
        Assert.Equal((RecordingState.Failed, "No sound"), (RecordingList.Of(queue.Jobs[2]).State, RecordingList.Of(queue.Jobs[2]).Problem));
    }

    [Fact]
    public void TheNewestDayAndEntryComeFirst()
    {
        var items = new[] { "20261225-090000", "20261226-080000", "20261226-233000" }.Select(saved => Item(Entry($"recording-{saved}-{saved}-{Id}")));
        var days = RecordingList.Days(items, zone: TimeZoneInfo.Utc);
        Assert.Equal([new(2026, 12, 26), new DateOnly(2026, 12, 25)], days.Select(day => day.Day));
        Assert.Equal(["20261226-233000", "20261226-080000"], days[0].Items.Select(item => item.Title));
        // It is already the next day for somebody further east.
        Assert.Equal(new(2026, 12, 27), RecordingList.Days(items, zone: TimeZoneInfo.CreateCustomTimeZone("east", TimeSpan.FromHours(3), "east", "east"))[0].Day);
    }

    [Fact]
    public void TheSearchFindsNamesAndTexts()
    {
        var items = new[]
        {
            Item(Entry("recording-Call with the print shop-20261226-112000-" + Id), new() { Status = RecordingTextStatus.Ready, Text = "The paper is fine." }),
            Item(Entry("recording-Team meeting-20261226-122000-" + Id))
        };
        Assert.Equal("Call with the print shop", Only("PAPER").Title);
        Assert.Equal("Call with the print shop", Only("shop fine").Title);
        Assert.Equal("Team meeting", Only(" team ").Title);
        Assert.Empty(RecordingList.Days(items, "paper team"));
        RecordingItem Only(string query) => Assert.Single(Assert.Single(RecordingList.Days(items, query)).Items);
    }

    // By the rules of a language the search was a hundred times slower and stopped the window at every key.
    [Fact]
    public void TheSearchComparesLettersWithoutTheRulesOfALanguage()
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
        try { Assert.Single(RecordingList.Days([Item(Entry("recording-INTERVIEW-20261226-112000-" + Id))], "interview")); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void TheKeysMoveSecondsAndNotSharesOfALongRecording()
    {
        var hour = RecordingList.KeySteps(TimeSpan.FromHours(1));
        Assert.Equal((1, 5, 30), (Math.Round(hour.Finest * 3600, 3), Math.Round(hour.Small * 3600, 3), Math.Round(hour.Large * 3600, 3)));
        // Five seconds would be half of a short one.
        Assert.Equal((0.001, 0.1, 0.25), RecordingList.KeySteps(TimeSpan.FromSeconds(10)));
        Assert.Equal((0.001, 0.1, 0.25), RecordingList.KeySteps(TimeSpan.Zero));
    }

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(59.6, "1:00")]
    [InlineData(1104, "18:24")]
    [InlineData(18000, "5:00:00")]
    public void ALengthReadsLikeAClock(double seconds, string clock) => Assert.Equal(clock, RecordingList.Clock(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void ThePreviewIsOneShortLine()
    {
        Assert.Equal("Good morning. Thanks.", RecordingList.Preview(" Good morning.\r\n\r\nThanks. "));
        Assert.Equal(300, RecordingList.Preview(new string('a', 100000)).Length);
    }

    [Fact]
    public async Task ARecordingKeepsItsNameAndItsSources()
    {
        using var spool = new RecorderSpool(Path.Combine(_root, "unsaved"));
        spool.Append(RecorderTrack.System, new float[16001]);
        spool.EndSegment(TimeSpan.FromSeconds(1));
        var path = await RecorderWavStore.SaveAsync(_root, spool, "Bäckerei: Angebot");
        var entry = Assert.Single(await new RecorderLibraryStore(_root).ReadAsync());
        Assert.Null(entry.Error);
        Assert.Equal(new RecordingInfo("Bäckerei: Angebot", false, true), entry.Info);
        Assert.Equal(1, entry.Duration!.Value.TotalSeconds, 2);
        // What the recording says about itself is no sound.
        using var audio = RecordingAudio.TryOpen(path);
        Assert.InRange(audio!.Length, 16000, 16001);
        using var file = File.OpenRead(path);
        Assert.Equal(240, HistoryTexts.Loudness(file, 240)!.Length);
    }

    [Fact]
    public async Task ADamagedDescriptionLeavesTheRecordingUsable()
    {
        using var spool = new RecorderSpool(Path.Combine(_root, "unsaved"));
        spool.Append(RecorderTrack.Microphone, new float[1600]);
        spool.EndSegment(TimeSpan.FromSeconds(0.1));
        var path = await RecorderWavStore.SaveAsync(_root, spool);
        var bytes = File.ReadAllBytes(path);
        var at = bytes.AsSpan().IndexOf("twrc"u8);
        bytes[at + 8] = (byte)'x';
        File.WriteAllBytes(path, bytes);
        var entry = Assert.Single(await new RecorderLibraryStore(_root).ReadAsync());
        Assert.Null(entry.Error);
        Assert.Null(entry.Info);
        Assert.Equal(TimeSpan.FromSeconds(0.1), entry.Duration);
    }
}
