using System.Text.Json.Nodes;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Models.Backup;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;
using Xunit;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>History restored from a backup on one of several PCs that share a sync folder.</summary>
public sealed class HistoryRestoreSyncTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "typewhisper-history-restore-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, Pc> _pcs;
    // Between two whole milliseconds, as real recordings are.
    private readonly DateTime _recordedAt = new(DateTime.UtcNow.AddHours(-1).Ticks / TimeSpan.TicksPerMillisecond * TimeSpan.TicksPerMillisecond + 4321, DateTimeKind.Utc);

    private sealed record Pc(HistoryService History, BackupRestoreService Backup)
    {
        public HistorySyncState State { get; set; } = new() { Enabled = true };
        public TranscriptionRecord Entry => History.Records.Single();
    }

    public HistoryRestoreSyncTests() => _pcs = new[] { "a", "b", "c" }.ToDictionary(name => name, name =>
    {
        var profile = Path.Join(_root, name);
        Directory.CreateDirectory(profile);
        var history = new HistoryService(Path.Join(profile, "history.json"));
        return new Pc(history, new BackupRestoreService(new SettingsService(Path.Join(profile, "settings.json")),
            new WorkflowService(Path.Join(profile, "workflows.json")), new DictionaryService(Path.Join(profile, "dictionary.json")),
            new SnippetService(Path.Join(profile, "snippets.json")), history));
    });

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder => Path.Join(_root, "cloud");

    /// <summary>Everything a user does happens at least a millisecond after the previous step.</summary>
    private static DateTime Later()
    {
        var start = DateTime.UtcNow;
        DateTime now;
        while ((now = DateTime.UtcNow) - start < TimeSpan.FromMilliseconds(2)) Thread.Yield();
        return now;
    }

    private int Sync(string name)
    {
        var pc = _pcs[name];
        // As after a restart, when the progress comes from its file.
        var state = CloudFolderSyncJson.Deserialize<HistorySyncState>(CloudFolderSyncJson.Serialize(pc.State))!;
        var result = HistoryFolderSync.Sync(Folder, name, state, pc.History.Records.ToArray(), name, "1", Later());
        if (result.Records is { } records) Assert.True(pc.History.TryReplaceAll(records));
        pc.State = state;
        return result.OperationsWritten + result.ChangesApplied;
    }

    private void SyncAll()
    {
        for (var round = 0; round < 3; round++)
            foreach (var name in _pcs.Keys) Sync(name);
        Assert.Equal(0, _pcs.Keys.Sum(Sync));
    }

    private async Task<BackupCategoryImportResult> Restore(string name, string backup)
    {
        Later();
        var result = await _pcs[name].Backup.ImportAsync(backup, new BackupImportOptions { Categories = BackupCategory.History });
        Assert.True(result.Success, result.Error);
        Later();
        return result.Categories[BackupCategory.History];
    }

    private Task<string> ExportAsync() => _pcs["a"].Backup.ExportAsync(new BackupExportOptions { Categories = BackupCategory.History });

    private void Delete(string name, double minutesAhead = 0)
    {
        var pc = _pcs[name];
        var (id, syncId) = (pc.Entry.Id, HistoryFolderSync.SyncId(pc.Entry));
        pc.State.ExplicitDeletions[syncId.ToString()] = ChangeDate.Next(Later().AddMinutes(minutesAhead), HistoryFolderSync.LastDeletion(pc.State, syncId));
        Assert.True(pc.History.TryDeleteRecords([id]));
    }

    private void Edit(string name, string text)
    {
        var entry = _pcs[name].Entry;
        Assert.True(_pcs[name].History.TryReplaceRecord(entry with { FinalText = text, ContentUpdatedAt = ChangeDate.Next(Later(), entry.ContentUpdatedAt) }));
    }

    /// <summary>A backup of one entry on the first PC, which loses the entry unless it is kept.</summary>
    private async Task<string> BackUp(bool keep = false)
    {
        var history = _pcs["a"].History;
        history.AddRecord(new TranscriptionRecord
        {
            Id = Guid.NewGuid().ToString(), Timestamp = _recordedAt, CreatedAt = _recordedAt, RawText = "spoken", FinalText = "written", SourceKind = "dictation",
            EngineUsed = "engine", ModelUsed = "model", AppName = "App", AppProcessName = "app.exe", DurationSeconds = 3
        });
        var backup = await ExportAsync();
        if (!keep) Assert.True(history.TryReplaceAll([]));
        return backup;
    }

    /// <summary>All PCs show the same, and an entry keeps its place in History.</summary>
    private void AssertEverywhere(string expected)
    {
        SyncAll();
        Assert.Equal(string.Join(" | ", _pcs.Keys.Select(name => $"{name}: {expected}")),
            string.Join(" | ", _pcs.Select(pc => $"{pc.Key}: {string.Join(" + ", pc.Value.History.Records.Select(record => record.FinalText))}")));
        if (expected.Length > 0)
            Assert.All(_pcs.Values, pc => Assert.InRange((pc.Entry.Timestamp.ToUniversalTime() - _recordedAt).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(1)));
    }

    [Fact]
    public async Task RestoringTwiceAddsAnEntryOnce()
    {
        var backup = await BackUp();
        Assert.Equal(1, (await Restore("a", backup)).Imported);
        Assert.Equal((0, 1), await Counts(Restore("a", backup)));
        AssertEverywhere("written");
    }

    [Fact]
    public async Task TwoPcsRestoringTheSameBackupBeforeTheirFirstSyncShareTheEntry()
    {
        var backup = await BackUp();
        await Restore("a", backup);
        await Restore("b", backup);
        AssertEverywhere("written");
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task DeletedEntryCanBeRestoredAgainAndAgain(string restores)
    {
        var backup = await BackUp();
        await Restore("a", backup);
        SyncAll();
        for (var time = 0; time < 2; time++)
        {
            Delete("a");
            AssertEverywhere("");
            await Restore(restores, backup);
            AssertEverywhere("written");
        }
    }

    [Fact]
    public async Task DeletedEntryRestoredOnTwoPcsIsThereOnce()
    {
        var backup = await BackUp();
        await Restore("a", backup);
        SyncAll();
        Delete("a");
        SyncAll();
        await Restore("a", backup);
        await Restore("b", backup);
        AssertEverywhere("written");
    }

    [Fact]
    public async Task DeletionFromBeforeTheRestoreDoesNotRemoveTheEntryWhenItArrivesLater()
    {
        var backup = await BackUp();
        await Restore("a", backup);
        Sync("a");
        Delete("a");
        Sync("a");
        await Restore("b", backup);
        AssertEverywhere("written");
    }

    [Fact]
    public async Task EntryRestoredAfterADeletionFromAClockAheadComesBackEverywhere()
    {
        var backup = await BackUp();
        await Restore("a", backup);
        SyncAll();
        Delete("b", minutesAhead: 2);
        AssertEverywhere("");
        await Restore("a", backup);
        AssertEverywhere("written");
    }

    [Fact]
    public async Task DeletionNotSentBeforeTheRestoreDoesNotRemoveTheEntry()
    {
        var backup = await BackUp();
        await Restore("a", backup);
        SyncAll();
        Delete("a");
        await Restore("a", backup);
        AssertEverywhere("written");
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task DeletionAfterTheRestoreWins(string deletes)
    {
        var backup = await BackUp();
        await Restore("a", backup);
        SyncAll();
        Delete("a");
        SyncAll();
        await Restore("a", backup);
        SyncAll();
        Delete(deletes);
        AssertEverywhere("");
    }

    [Fact]
    public async Task DeletionAfterTheRestoreWinsWithoutAnEarlierOne()
    {
        var backup = await BackUp();
        await Restore("a", backup);
        SyncAll();
        Delete("b");
        AssertEverywhere("");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EditOnAnotherPcWinsOverTheTextOfTheBackup(bool deletedBefore)
    {
        var backup = await BackUp();
        if (deletedBefore)
        {
            await Restore("a", backup);
            SyncAll();
            Delete("a");
            SyncAll();
        }
        await Restore("a", backup);
        Edit("a", "edited");
        Sync("a");
        await Restore("b", backup);
        AssertEverywhere("edited");
    }

    [Theory]
    [InlineData("a", false)]
    [InlineData("b", false)]
    [InlineData("a", true)]
    [InlineData("b", true)]
    public async Task EditedEntryIsNotAddedAgain(string restores, bool wasRestored)
    {
        var backup = await BackUp(keep: !wasRestored);
        if (wasRestored) await Restore("a", backup);
        SyncAll();
        Edit("a", "edited");
        SyncAll();
        Assert.Equal((0, 1), await Counts(Restore(restores, backup)));
        AssertEverywhere("edited");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryThatCameThroughSyncIsNotAddedAgain(bool wasRestored)
    {
        var backup = await BackUp(keep: !wasRestored);
        if (wasRestored) await Restore("a", backup);
        AssertEverywhere("written");
        Assert.Equal((0, 1), await Counts(Restore("b", backup)));
        AssertEverywhere("written");
    }

    [Theory]
    [InlineData("a")]
    [InlineData("b")]
    public async Task EntryCleanedUpHereTakesTheNewerTextFromTheFolderOnceItIsRestored(string cleansUp)
    {
        var backup = await BackUp();
        await Restore("a", backup);
        SyncAll();
        Edit("a", "edited");
        SyncAll();
        // Retention removes entries only from this PC.
        Assert.True(_pcs[cleansUp].History.TryReplaceAll([]));
        SyncAll();
        Assert.Empty(_pcs[cleansUp].History.Records);
        Assert.Equal(1, (await Restore(cleansUp, backup)).Imported);
        AssertEverywhere("edited");
    }

    [Fact]
    public async Task RestoreIsRememberedOnThisPcOnlyAndSurvivesAnEdit()
    {
        var backup = await BackUp();
        var before = DateTime.UtcNow;
        await Restore("a", backup);
        Assert.InRange(_pcs["a"].Entry.RestoredAt!.Value, before, DateTime.UtcNow);
        Assert.Equal((_recordedAt, _recordedAt, null), (_pcs["a"].Entry.Timestamp, _pcs["a"].Entry.CreatedAt, _pcs["a"].Entry.ContentUpdatedAt));
        Edit("a", "edited");
        SyncAll();

        var reloaded = new HistoryService(Path.Join(_root, "a", "history.json"));
        await reloaded.EnsureLoadedAsync();
        Assert.Equal(_pcs["a"].Entry.RestoredAt, Assert.Single(reloaded.Records).RestoredAt);
        Assert.Null(_pcs["b"].Entry.RestoredAt);
        Assert.All(Directory.GetFiles(Folder, "*.json", SearchOption.AllDirectories),
            file => Assert.DoesNotContain("restoredAt", File.ReadAllText(file), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("restoredAt", await ExportAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdentityInABackupIsUsedButNotWrittenYet()
    {
        var backup = JsonNode.Parse(await BackUp(keep: true))!;
        var item = backup["data"]!["history"]![0]!.AsObject();
        Assert.False(item.ContainsKey("id"));

        // The text was edited before this backup, so only the identity shows that the entry is the same.
        (item["id"], item["rawText"]) = (_pcs["a"].Entry.Id.ToUpperInvariant(), "spoken differently");
        Assert.Equal((0, 1), await Counts(Restore("a", backup.ToJsonString())));
        Assert.Equal(1, (await Restore("b", backup.ToJsonString())).Imported);
        Assert.Equal(_pcs["a"].Entry.Id, _pcs["b"].Entry.Id);
        SyncAll();
        Assert.All(_pcs.Values, pc => Assert.Single(pc.History.Records));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not an identity")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task UnusableIdentityInABackupIsReplacedByTheOneFromTheContent(string id)
    {
        var backup = JsonNode.Parse(await BackUp())!;
        await Restore("a", backup.ToJsonString());
        backup["data"]!["history"]![0]!["id"] = id;
        await Restore("b", backup.ToJsonString());
        Assert.Equal(_pcs["a"].Entry.Id, _pcs["b"].Entry.Id);
        AssertEverywhere("written");
    }

    [Fact]
    public async Task RecordingsWithTheSameTextAtOtherTimesAreAllRestored()
    {
        var history = _pcs["a"].History;
        foreach (var offset in new[] { 0, 2, 60_000 })
            history.AddRecord(new TranscriptionRecord
            { Id = Guid.NewGuid().ToString(), Timestamp = _recordedAt.AddMilliseconds(offset), CreatedAt = _recordedAt, RawText = "yes", FinalText = "Yes." });
        var backup = await ExportAsync();
        Assert.True(history.TryReplaceAll([.. history.Records.Where(record => record.Timestamp == _recordedAt)]));
        Assert.Equal((2, 1), await Counts(Restore("a", backup)));
        Assert.Equal((3, 0), await Counts(Restore("b", backup)));
    }

    private static async Task<(int Imported, int Skipped)> Counts(Task<BackupCategoryImportResult> restore) => await restore is var result ? (result.Imported, result.Skipped) : default;
}
