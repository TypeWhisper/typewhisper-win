using System.Text.Json;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class WatchedFolderProcessorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "typewhisper-watch-" + Guid.NewGuid());
    private string Input => Path.Combine(_root, "input");
    private string Output => Path.Combine(_root, "output");
    private string State => Path.Combine(_root, "watch.json");
    public WatchedFolderProcessorTests() { Directory.CreateDirectory(Input); Directory.CreateDirectory(Output); }
    private WatchedFolderProcessor Create(string format = "txt")
    {
        var watcher = new WatchedFolderProcessor(State);
        Assert.True(watcher.Configure(new(Input, Output, format)));
        watcher.Start(); return watcher;
    }
    private string Source(string name = "meeting.wav") { var path = Path.Combine(Input, name); File.WriteAllBytes(path, [1, 2, 3]); return path; }
    private static Task<FileTranscriptionOutput> Decode(string path, Action<string> stage, CancellationToken ct) =>
        Task.FromResult(new FileTranscriptionOutput("Grüße, 世界!", "test", "model", 1, []));

    private sealed record LegacySettings(string Input, string Output, string Format, bool StartWithApp);
    private sealed record LegacyState(int Version, LegacySettings Settings, List<WatchedFile> Files);

    [Fact]
    public async Task OlderVersionsOnlyStartWhenThereAreNoSkippedFiles()
    {
        Source();
        var watcher = Create();
        Assert.True(watcher.Switch(true));
        LegacyState ReadLegacy() => JsonSerializer.Deserialize<LegacyState>(File.ReadAllText(State))!;
        Assert.True(ReadLegacy().Settings.StartWithApp);
        Assert.True(watcher.Skip(await watcher.FindNewAsync(Input)));
        Assert.Equal(1, ReadLegacy().Version);
        Assert.False(ReadLegacy().Settings.StartWithApp);
        Assert.True(new WatchedFolderProcessor(State).Settings!.StartWithApp);
    }

    [Fact]
    public async Task RequiresExplicitStartAndStableRevisionThenPublishesOnlyOnceAcrossRestart()
    {
        var source = Source(); var watcher = Create(); watcher.Stop();
        var calls = 0;
        Task<FileTranscriptionOutput> Process(string p, Action<string> s, CancellationToken c) { calls++; return Decode(p,s,c); }
        await watcher.PollAsync(true, Process); Assert.Empty(watcher.Files);
        watcher.Start(); await watcher.PollAsync(true, Process); Assert.Equal(0, calls);
        await watcher.PollAsync(true, Process); Assert.Equal(1, calls);
        var result = Assert.Single(watcher.Files); Assert.Equal("Completed", result.Status);
        Assert.Equal("Grüße, 世界!", File.ReadAllText(result.ExportPath!)); Assert.True(File.Exists(source));
        var restored = new WatchedFolderProcessor(State); Assert.False(restored.Watching); restored.Start();
        await restored.PollAsync(true, Process); await restored.PollAsync(true, Process); Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ChangedAndLockedFilesWaitUntilStableAndReadable()
    {
        var source = Source(); var watcher = Create();
        await watcher.PollAsync(true, Decode);
        File.AppendAllText(source, "still writing");
        await watcher.PollAsync(true, Decode); Assert.Empty(watcher.Files);
        using (var locked = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.None))
        { await watcher.PollAsync(true, Decode); Assert.Empty(watcher.Files); }
        await watcher.PollAsync(true, Decode); Assert.Equal("Completed", Assert.Single(watcher.Files).Status);
    }

    [Fact]
    public async Task IdleProviderGateAndConcurrentPollDoNotDuplicateRequests()
    {
        Source(); var watcher = Create();
        await watcher.PollAsync(false, Decode); Assert.Empty(watcher.Files);
        await watcher.PollAsync(true, Decode);
        var entered = new TaskCompletionSource(); var release = new TaskCompletionSource<FileTranscriptionOutput>();
        var run = watcher.PollAsync(true, (_, _, _) => { entered.SetResult(); return release.Task; });
        // The file is in the list before its state is saved, so wait for the provider. Two saves at once would fail.
        await entered.Task;
        Assert.True(watcher.Busy);
        await watcher.PollAsync(true, (_, _, _) => throw new Exception("Duplicate request"));
        // Another format is for the next file. This one is finished as it began.
        Assert.True(watcher.Configure(new(Input, Output, "srt")));
        release.SetResult(await Decode("", _ => {}, default)); await run;
        Assert.EndsWith(".txt", Assert.Single(watcher.Files).ExportPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExportFailureRetainsTextAndRetriesWithoutCallingProviderAgain()
    {
        Source(); var watcher = Create("srt"); var calls = 0;
        Task<FileTranscriptionOutput> Process(string p, Action<string> s, CancellationToken c) { calls++; return Decode(p,s,c); }
        await watcher.PollAsync(true, Process); await watcher.PollAsync(true, Process);
        Assert.Equal("Failed", Assert.Single(watcher.Files).Status); Assert.NotNull(watcher.Files[0].Result);
        await watcher.PollAsync(true, Process); Assert.Equal(1, calls);
        watcher.Stop(); Assert.True(watcher.Configure(new(Input, Output, "txt")));
        Assert.True(watcher.RetryFailures()); await watcher.PollAsync(false, Process);
        Assert.Equal(1, calls); Assert.Equal("Completed", watcher.Files[0].Status);
    }

    [Fact]
    public async Task FailureDoesNotBlockOtherFilesAndRetryIsExplicit()
    {
        Source("a.wav"); Source("b.mp3"); Source("ignored.txt"); var watcher = Create();
        Task<FileTranscriptionOutput> Process(string p, Action<string> s, CancellationToken c) =>
            p.EndsWith("a.wav") ? throw new InvalidOperationException("Provider unavailable") : Decode(p,s,c);
        await watcher.PollAsync(true, Process); await watcher.PollAsync(true, Process); await watcher.PollAsync(true, Process);
        Assert.Equal(new[] {"Failed", "Completed"}, watcher.Files.Select(f=>f.Status));
        Assert.True(watcher.RetryFailures()); await watcher.PollAsync(true, Decode);
        Assert.All(watcher.Files, f => Assert.Equal("Completed", f.Status));
    }

    [Fact]
    public async Task ShutdownDrainsProviderAndDoesNotAcceptLateResult()
    {
        Source(); var watcher = Create(); await watcher.PollAsync(true, Decode);
        var entered = new TaskCompletionSource(); var release = new TaskCompletionSource<FileTranscriptionOutput>();
        var run = watcher.PollAsync(true, (_,_,_) => { entered.SetResult(); return release.Task; }); await entered.Task;
        var shutdown = watcher.ShutdownAsync(); Assert.False(shutdown.IsCompleted);
        release.SetResult(await Decode("", _=>{}, default)); await Task.WhenAll(run, shutdown);
        Assert.Equal("Failed", Assert.Single(watcher.Files).Status); Assert.Empty(Directory.GetFiles(Output));
        watcher.Start(); Assert.False(watcher.Watching);
    }

    [Fact]
    public async Task SourceRevisionChangesCreateDistinctExportsWithoutOverwriting()
    {
        var source = Source(); var watcher = Create();
        await watcher.PollAsync(true, Decode); await watcher.PollAsync(true, Decode);
        File.AppendAllText(source, "new revision");
        await watcher.PollAsync(true, Decode); await watcher.PollAsync(true, Decode);
        Assert.Equal(2, watcher.Files.Count); Assert.Equal(2, Directory.GetFiles(Output).Length);
    }

    [Fact]
    public void CorruptStateBlocksWritesAndPreservesOriginal()
    {
        File.WriteAllText(State, "{broken"); var watcher = new WatchedFolderProcessor(State);
        Assert.NotNull(watcher.Error); Assert.False(watcher.Configure(new(Input, Output)));
        watcher.Start(); Assert.False(watcher.Watching); Assert.Equal("{broken", File.ReadAllText(State));
    }

    [Fact]
    public async Task InterruptedCheckpointRequiresExplicitRetry()
    {
        var source = Source(); var info = new FileInfo(source);
        File.WriteAllText(State, JsonSerializer.Serialize(new { Version=1, Settings=new WatchedFolderSettings(Input,Output),
            Files=new[] {new WatchedFile(Guid.NewGuid(), source, info.Length, info.LastWriteTimeUtc.Ticks,"Processing")} }));
        var watcher = new WatchedFolderProcessor(State); watcher.Start();
        await watcher.PollAsync(true, (_,_,_)=>throw new Exception("No automatic replay"));
        await watcher.PollAsync(true, (_,_,_)=>throw new Exception("No automatic replay"));
        Assert.Equal("Failed", Assert.Single(watcher.Files).Status);
        Assert.True(watcher.RetryFailures()); await watcher.PollAsync(true, Decode);
        Assert.Equal("Completed", watcher.Files[0].Status);
    }

    [Fact]
    public async Task DefaultOutputNeedsOnlyOneFolderAndDoesNotScanSubfolders()
    {
        Source(); Directory.CreateDirectory(Path.Combine(Input, "nested"));
        File.WriteAllBytes(Path.Combine(Input, "nested", "ignored.wav"), [1]);
        var watcher = new WatchedFolderProcessor(State);
        Assert.True(watcher.Configure(new(Input, "", StartWithApp: true)));
        Assert.Equal(Path.Combine(Input, "Transcripts"), watcher.Settings!.Output);
        Assert.False(watcher.Watching); watcher.Start();
        await watcher.PollAsync(true, Decode); await watcher.PollAsync(true, Decode);
        Assert.Single(watcher.Files); Assert.EndsWith("meeting.txt", watcher.Files[0].ExportPath);
        Assert.True(new WatchedFolderProcessor(State).Settings!.StartWithApp);
    }

    [Fact]
    public async Task FailedCheckpointPreventsProviderCallAndCanRecoverWithoutRestart()
    {
        Source(); var watcher = Create(); await watcher.PollAsync(true, Decode);
        File.Move(State, State + ".backup"); Directory.CreateDirectory(State);
        await watcher.PollAsync(true, (_,_,_) => throw new Exception("Must save before sending audio"));
        Assert.NotNull(watcher.Error); Assert.False(watcher.Watching);
        Directory.Delete(State); File.Move(State + ".backup", State);
        Assert.True(watcher.RetrySavingProgress()); Assert.Null(watcher.Error);
        watcher.Start(); await watcher.PollAsync(true, Decode);
        Assert.Equal("Completed", Assert.Single(watcher.Files).Status);
    }

    [Fact]
    public async Task ExportRetryCanUseNewOutputFolderWithoutRepeatingTranscription()
    {
        Source(); var watcher = Create("srt");
        await watcher.PollAsync(true, Decode); await watcher.PollAsync(true, Decode);
        watcher.Stop(); var other = Path.Combine(_root, "other");
        Assert.True(watcher.Configure(new(Input, other)));
        watcher.RetryFailures(); await watcher.PollAsync(false, (_,_,_) => throw new Exception("Result already exists"));
        Assert.Equal("Completed", watcher.Files[0].Status);
        Assert.Equal(other, Path.GetDirectoryName(watcher.Files[0].ExportPath));
    }

    [Theory]
    [InlineData("{\"Version\":1,\"Settings\":null,\"Files\":[null]}")]
    [InlineData("{\"Version\":999,\"Settings\":null,\"Files\":[]}")]
    [InlineData("{\"Version\":1,\"Settings\":{\"Input\":null,\"Output\":null},\"Files\":[]}")]
    public void InvalidSchemaNeverOverwritesSavedData(string json)
    {
        File.WriteAllText(State, json); var watcher = new WatchedFolderProcessor(State);
        Assert.NotNull(watcher.Error); Assert.False(watcher.RetrySavingProgress());
        Assert.Equal(json, File.ReadAllText(State));
    }

    [Fact]
    public async Task ChangingInputFolderKeepsPreviousResultsIsolatedAndRestoresThemWhenReturning()
    {
        Source(); var watcher = Create("srt");
        await watcher.PollAsync(true, Decode); await watcher.PollAsync(true, Decode);
        Assert.Equal("Failed", Assert.Single(watcher.Files).Status);
        watcher.Stop(); var second = Path.Combine(_root, "second"); Directory.CreateDirectory(second);
        Assert.True(watcher.Configure(new(second, Output)));
        Assert.Empty(watcher.Files); watcher.RetryFailures();
        await watcher.PollAsync(true, (_,_,_) => throw new Exception("Do not process a different folder"));
        Assert.Empty(Directory.GetFiles(Output));
        watcher.Stop(); Assert.True(watcher.Configure(new(Input, Output)));
        Assert.Equal("Failed", Assert.Single(watcher.Files).Status);
        watcher.RetryFailures(); await watcher.PollAsync(false, (_,_,_) => throw new Exception("Reuse the saved text"));
        Assert.Equal("Completed", Assert.Single(watcher.Files).Status);
    }

    [Fact]
    public async Task ASettingFromBeforeKeepsItsFoldersAndStartsNothingByItself()
    {
        Source();
        File.WriteAllText(State, JsonSerializer.Serialize(new { Version = 1, Settings = new { Input, Output, Format = "vtt", StartWithApp = false }, Files = Array.Empty<object>() }));
        var watcher = new WatchedFolderProcessor(State);
        Assert.Equal((Input, Output, "vtt", false, null), (watcher.Settings!.Input, watcher.Settings.Output, watcher.Settings.Format, watcher.Settings.StartWithApp, watcher.Settings.Service));
        Assert.False(watcher.Watching);
        await watcher.PollAsync(true, Decode); await watcher.PollAsync(true, Decode);
        Assert.Empty(watcher.Files);

        Assert.True(watcher.Switch(true));
        Assert.True(watcher.Watching);
        Assert.True(new WatchedFolderProcessor(State).Settings!.StartWithApp);
        Assert.True(watcher.Switch(false));
        Assert.False(new WatchedFolderProcessor(State).Settings!.StartWithApp);
    }

    [Fact]
    public async Task FilesThatWereThereBeforeCanBeLeftOut()
    {
        var old = Source("old.wav"); File.WriteAllText(Path.Combine(Input, "notes.pdf"), "x");
        var watcher = new WatchedFolderProcessor(State);
        var found = await watcher.FindNewAsync(Input);
        Assert.Equal(old, Assert.Single(found).Path);
        Assert.True(watcher.Configure(new(Input, Output)));
        Assert.True(watcher.Skip(found));
        Assert.True(watcher.Switch(true));
        Source("new.wav");
        for (var poll = 0; poll < 4; poll++) await watcher.PollAsync(true, Decode);
        Assert.Equal("new.wav", Path.GetFileName(Assert.Single(watcher.Files).Path));
        Assert.Empty(await watcher.FindNewAsync(Input));

        // Left out also after a restart, but a file that was changed is a new one.
        var restored = new WatchedFolderProcessor(State);
        Assert.Empty(await restored.FindNewAsync(Input));
        File.WriteAllBytes(old, [1, 2, 3, 4]);
        Assert.Single(await restored.FindNewAsync(Input));
    }

    [Fact]
    public async Task OneFileCanBeStoppedTriedAgainAndTakenOffTheList()
    {
        var source = Source(); var watcher = Create();
        await watcher.PollAsync(true, Decode);
        var run = watcher.PollAsync(true, async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; });
        for (var i = 0; i < 100 && watcher.Files.Count == 0; i++) await Task.Delay(10);
        watcher.Report(0.4);
        Assert.Equal(0.4, watcher.Progress);
        Assert.False(watcher.Remove(watcher.Files[0]));
        watcher.Cancel(watcher.Files[0]);
        await run;
        Assert.Null(watcher.Progress);
        Assert.True(watcher.Watching);
        Assert.Equal("Failed", Assert.Single(watcher.Files).Status);

        // One file alone, while the folder is not watched.
        watcher.Switch(false);
        Source("other.wav");
        Assert.False(watcher.Wanted);
        Assert.True(watcher.Retry(watcher.Files[0]));
        Assert.True(watcher.Wanted);
        for (var poll = 0; poll < 4; poll++) await watcher.PollAsync(true, Decode);
        var done = Assert.Single(watcher.Files);
        Assert.Equal("Completed", done.Status);
        Assert.NotNull(done.FoundAt); Assert.NotNull(done.DoneAt);
        Assert.False(watcher.Wanted);

        Assert.True(watcher.Remove(done));
        Assert.Empty(watcher.Files);
        Assert.True(File.Exists(source)); Assert.True(File.Exists(done.ExportPath));
        var restored = new WatchedFolderProcessor(State); restored.Start();
        for (var poll = 0; poll < 6; poll++) await restored.PollAsync(true, Decode);
        Assert.Equal("other.wav", Path.GetFileName(Assert.Single(restored.Files).Path));
    }

    [Fact]
    public async Task FilesStandInTheListWithTheirText()
    {
        Source("a.mp4"); Source("b.wav"); var watcher = Create();
        await watcher.PollAsync(true, Decode);
        await watcher.PollAsync(true, Decode);
        await watcher.PollAsync(true, (_, _, _) => throw new InvalidOperationException("No sound."));
        watcher.Switch(false);
        var items = watcher.Files.Select(file => RecordingList.Of(file, watcher.Wanted)).ToArray();
        Assert.Equal([RecordingState.Ready, RecordingState.Failed], items.Select(item => item.State));
        Assert.Equal((RecordingKind.Video, "a.mp4", "Grüße, 世界!", false), (items[0].Kind, items[0].Title, items[0].Text, items[0].IsRecording));
        Assert.Equal(("a", watcher.Files[0].Id), (items[0].Export.Name, items[0].Export.Id));
        Assert.Equal("No sound.", items[1].Problem);

        // Trying them again does not turn the folder on.
        Assert.True(watcher.RetryFailures());
        Assert.False(watcher.Watching);
        Assert.Equal(RecordingState.Waiting, RecordingList.Of(watcher.Files[1], watcher.Wanted).State);
        for (var poll = 0; poll < 3; poll++) await watcher.PollAsync(true, Decode);
        Assert.Equal(RecordingState.Ready, RecordingList.Of(watcher.Files[1], watcher.Wanted).State);

        // The text is there although it could not be saved.
        var unsaved = RecordingList.Of(watcher.Files[1] with { Status = "Failed", Message = "Full." }, wanted: false);
        Assert.Equal(RecordingState.Ready, unsaved.State);
        Assert.Contains("Full.", unsaved.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFileThatIsGoneIsNotWaitedForAndAFolderThatIsAwayIsNoticed()
    {
        var source = Source(); var watcher = Create();
        await watcher.PollAsync(true, Decode);
        await watcher.PollAsync(true, (_, _, _) => throw new InvalidOperationException("No."));
        watcher.Switch(false);
        File.Delete(source);
        Assert.True(watcher.Retry(watcher.Files[0]));
        await watcher.PollAsync(true, Decode);
        Assert.Equal("Failed", Assert.Single(watcher.Files).Status);
        Assert.False(watcher.Wanted);

        watcher.Switch(true);
        Directory.Move(Input, Input + "2");
        await watcher.PollAsync(true, Decode);
        Assert.True(watcher.Unavailable); Assert.True(watcher.Watching);
        Directory.Move(Input + "2", Input);
        await watcher.PollAsync(true, Decode);
        Assert.False(watcher.Unavailable);
    }

    [Fact]
    public async Task ASwitchedOnFolderGoesOnWhenItsProgressCanBeSavedAgain()
    {
        Source(); var watcher = Create();
        Assert.True(watcher.Switch(true));
        await watcher.PollAsync(true, Decode);
        File.Move(State, State + ".backup"); Directory.CreateDirectory(State);
        await watcher.PollAsync(true, Decode);
        Assert.False(watcher.Watching);
        Directory.Delete(State); File.Move(State + ".backup", State);
        Assert.True(watcher.RetrySavingProgress());
        Assert.True(watcher.Watching);
    }

    [Fact]
    public async Task AChangedFileLeavesTheListWithAllItsTexts()
    {
        var source = Source(); var watcher = Create();
        for (var poll = 0; poll < 2; poll++) await watcher.PollAsync(true, Decode);
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        for (var poll = 0; poll < 2; poll++) await watcher.PollAsync(true, Decode);
        Assert.Equal(2, watcher.Files.Count);
        var texts = watcher.Files.Select(file => file.ExportPath!).ToArray();
        Assert.True(watcher.Remove(watcher.Files[1]));
        Assert.Empty(watcher.Files);
        Assert.All(texts, text => Assert.True(File.Exists(text)));
        for (var poll = 0; poll < 3; poll++) await watcher.PollAsync(true, Decode);
        Assert.Empty(watcher.Files);
    }

    [Fact]
    public async Task AFolderThatIsAwayCanBeSwitchedOn()
    {
        Source(); var watcher = new WatchedFolderProcessor(State);
        Assert.True(watcher.Configure(new(Input, "")));
        Directory.Move(Input, Input + "2");
        Assert.True(watcher.Configure(watcher.Settings! with { Service = "" }));
        Assert.False(Directory.Exists(Input));
        Assert.False(watcher.Configure(watcher.Settings! with { Input = Input + "3" }));
        Assert.True(watcher.Switch(true));
        await watcher.PollAsync(true, Decode);
        Assert.True(watcher.Unavailable);
        Directory.Move(Input + "2", Input);
        for (var poll = 0; poll < 2; poll++) await watcher.PollAsync(true, Decode);
        Assert.Equal("Completed", Assert.Single(watcher.Files).Status);
    }

    [Fact]
    public async Task AFileThatWaitedWhenTheAppClosedCanBeAskedForAgain()
    {
        Source(); var watcher = Create();
        await watcher.PollAsync(true, Decode);
        await watcher.PollAsync(true, (_, _, _) => throw new InvalidOperationException("No."));
        watcher.Switch(false);
        Assert.True(watcher.Retry(watcher.Files[0]));
        Assert.True(watcher.Awaits(watcher.Files[0]));
        Assert.False(watcher.Retry(watcher.Files[0]));

        var restored = new WatchedFolderProcessor(State);
        var waited = Assert.Single(restored.Files);
        Assert.False(restored.Awaits(waited));
        Assert.Equal(RecordingState.NoText, RecordingList.Of(waited, restored.Awaits(waited)).State);
        Assert.True(restored.Retry(waited));
        for (var poll = 0; poll < 2; poll++) await restored.PollAsync(true, Decode);
        Assert.Equal("Completed", Assert.Single(restored.Files).Status);
        Assert.False(restored.Retry(restored.Files[0]));
    }

    // Saving a text asks no service, so it needs none.
    [Fact]
    public async Task ATextThatIsThereIsSavedWithoutAService()
    {
        Source(); var watcher = Create();
        await watcher.PollAsync(true, Decode);
        Directory.Delete(Output);
        await watcher.PollAsync(true, Decode);
        Assert.Equal("Failed", watcher.Files[0].Status);
        Directory.CreateDirectory(Output);
        Assert.True(watcher.Retry(watcher.Files[0]));
        await watcher.PollAsync(false, (_, _, _) => throw new InvalidOperationException("Not asked."));
        Assert.Equal("Completed", Assert.Single(watcher.Files).Status);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
