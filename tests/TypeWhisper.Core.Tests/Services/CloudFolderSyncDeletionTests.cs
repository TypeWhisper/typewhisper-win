using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Deleted dictionary entries and snippets stay deleted, whatever interrupts a pass or arrives late.</summary>
public sealed class CloudFolderSyncDeletionTests : IDisposable
{
    private static readonly PaidEntitlements Entitled = new(true);
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tw-sync-deletions-" + Guid.NewGuid().ToString("N"));
    private string Folder => Path.Combine(_root, "cloud");

    public CloudFolderSyncDeletionTests() => Directory.CreateDirectory(Folder);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryDeletedAfterAnInterruptedPassStaysDeleted(bool restart)
    {
        var a = Client("a");
        Save("a", Word("keep"));
        await a.SyncAsync(() => true);
        Save("a", [.. Saved("a"), Word("gone")]);
        await Interrupt(a);

        if (restart) a = new PersistedCloudFolderSync(Path.Combine(_root, "a"));
        Save("a", Saved("a").Where(entry => entry.Original != "gone").ToArray());
        await a.SyncAsync(() => true);
        var b = Client("b");
        await b.SyncAsync(() => true);

        Assert.Equal(["keep"], Words("a"));
        Assert.Equal(["keep"], Words("b"));
    }

    [Fact]
    public async Task ChangesMadeWhileAPassRunsAreKeptAndReachOtherDevices()
    {
        var a = Client("a"); var b = Client("b");
        Save("a", Word("keep"), Word("edit"));
        await a.SyncAsync(() => true); await b.SyncAsync(() => true);
        Save("a", [.. Saved("a"), Word("gone")]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SyncAsync(() => true, (commit, _) =>
        {
            Save("a", [.. Saved("a").Where(entry => entry.Original == "keep"),
                Saved("a").Single(entry => entry.Original == "edit") with { IsEnabled = false, UpdatedAt = DateTime.UtcNow }, Word("added")]);
            commit(); return Task.CompletedTask;
        }));

        await a.SyncAsync(() => true); await b.SyncAsync(() => true);

        foreach (var device in new[] { "a", "b" })
        {
            Assert.Equal(["added", "edit", "keep"], Words(device));
            Assert.False(Saved(device).Single(entry => entry.Original == "edit").IsEnabled);
        }
    }

    [Fact]
    public async Task ChangesMadeInTheStoreWhileAPassRunsArePublishedByTheNextOne()
    {
        var a = new Store(Term("edit", Start), Term("gone", Start), Term("keep", Start));
        var b = new Store(); var stateA = State("a"); var stateB = State("b");
        await Sync(a, stateA, Start); await Sync(b, stateB, Start.AddMinutes(1));
        b.Entries.Add(Term("received", Start.AddMinutes(2)));
        await Sync(b, stateB, Start.AddMinutes(2));

        a.BeforeApply = () =>
        {
            a.Entries.RemoveAll(entry => entry.Original is "gone" or "edit");
            a.Entries.Add(Term("edit", Start.AddMinutes(3)) with { IsEnabled = false });
            a.Entries.Add(Term("added", Start.AddMinutes(3)));
        };
        await Sync(a, stateA, Start.AddMinutes(3));
        a.BeforeApply = null;
        await Sync(a, stateA, Start.AddMinutes(4)); await Sync(b, stateB, Start.AddMinutes(5));

        foreach (var store in new[] { a, b })
        {
            Assert.Equal(["added", "edit", "keep", "received"], store.Keys);
            Assert.False(store.Entries.Single(entry => entry.Original == "edit").IsEnabled);
        }
    }

    [Fact]
    public async Task RepeatedInterruptionsWriteEachChangeOnce()
    {
        var a = Client("a"); Save("a", Word("one"), Word("two"));
        for (var i = 0; i < 3; i++) await Interrupt(a);
        await a.SyncAsync(() => true);
        Assert.Equal(2, OperationFiles("a").Length);
    }

    [Fact]
    public async Task DeletionPublishedByAnInterruptedPassReachesOtherDevicesOnce()
    {
        var a = Client("a"); var b = Client("b");
        Save("a", Word("keep"), Word("gone"));
        await a.SyncAsync(() => true); await b.SyncAsync(() => true);
        Save("a", Saved("a").Where(entry => entry.Original == "keep").ToArray());
        for (var i = 0; i < 2; i++) await Interrupt(a);
        await a.SyncAsync(() => true); await b.SyncAsync(() => true);

        Assert.Equal(["keep"], Words("a"));
        Assert.Equal(["keep"], Words("b"));
        Assert.Equal(3, OperationFiles("a").Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryWhoseFileCouldNotBeWrittenIsSentAgainOrDeletedEverywhere(bool deletedMeanwhile)
    {
        var store = new Store(Term("first", Start), Term("second", Start)); var state = State("a");
        var saved = ""; var operations = Path.Combine(CloudFolderSyncEngine.PackagePath(Folder), "ops", "a");
        void SaveProgress()
        {
            saved = CloudFolderSyncJson.Serialize(state);
            if (!Directory.Exists(operations)) return;
            // The folder turns into something no file can be written to.
            Directory.Delete(operations); File.WriteAllText(operations, "");
        }
        await Assert.ThrowsAnyAsync<Exception>(() => CloudFolderSyncEngine.SyncAsync(Folder, store, state, Entitled, Start, saveProgress: SaveProgress));
        File.Delete(operations);

        // Written by hand, as if the pass had ended after the first of two files.
        Directory.CreateDirectory(operations);
        var first = CloudFolderSyncOperation.UpsertDictionary(store.Entries[0], Id("first"), "a", "written");
        File.WriteAllText(Path.Combine(operations, "written.json"), CloudFolderSyncJson.Serialize(first));
        if (deletedMeanwhile) store.Entries.Clear();
        state = CloudFolderSyncJson.Deserialize<CloudFolderSyncState>(saved)!;
        await Sync(store, state, Start.AddMinutes(1));
        var other = new Store(); await Sync(other, State("b"), Start.AddMinutes(2));

        Assert.Equal(deletedMeanwhile ? [] : ["first", "second"], store.Keys);
        Assert.Equal(store.Keys, other.Keys);
    }

    [Fact]
    public async Task FolderChosenAfterAnInterruptedPassReceivesEverything()
    {
        var a = Client("a"); Save("a", Word("one"), Word("two"));
        await Interrupt(a);
        var other = Path.Combine(_root, "other"); Directory.CreateDirectory(other);
        a.Configure(other, true);
        await a.SyncAsync(() => true);
        var b = Client("b", other); await b.SyncAsync(() => true);

        Assert.Equal(["one", "two"], Words("a"));
        Assert.Equal(["one", "two"], Words("b"));
    }

    [Fact]
    public async Task FolderCannotChangeWhileFilesAreWritten()
    {
        var a = Client("a"); Save("a", Word("one"));
        await a.SyncAsync(() => true, (commit, _) =>
        { Assert.Throws<InvalidOperationException>(() => a.Configure(Path.Combine(_root, "a"), true)); commit(); return Task.CompletedTask; });
        Assert.Equal(["one"], Words("a"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryAddedAgainAfterItsDeletionStays(bool interrupted)
    {
        var a = Client("a"); var b = Client("b");
        Save("a", Word("word")); await a.SyncAsync(() => true); await b.SyncAsync(() => true);
        Save("a");
        if (interrupted) await Interrupt(a); else await a.SyncAsync(() => true);
        await Task.Delay(5);
        Save("a", Word("word", DateTime.UtcNow));
        await a.SyncAsync(() => true); await b.SyncAsync(() => true); await a.SyncAsync(() => true);

        Assert.Equal(["word"], Words("a"));
        Assert.Equal(["word"], Words("b"));
    }

    // "off" received the entry, then stayed off while "a" deleted it and kept syncing.
    [Theory]
    [InlineData(89, false)]
    [InlineData(91, false)]
    [InlineData(400, false)]
    [InlineData(91, true)]
    [InlineData(400, true)]
    public async Task DeviceThatWasOffForLongDoesNotBringADeletedEntryBack(int days, bool snippet)
    {
        var a = snippet ? new Store(Text("gone", Start)) : new Store(Term("gone", Start));
        var off = new Store(); var stateA = State("a"); var stateOff = State("off");
        await Sync(a, stateA, Start); await Sync(off, stateOff, Start.AddHours(1)); await Sync(off, stateOff, Start.AddHours(2));
        Assert.Equal(["gone"], off.Keys);
        a.Clear(); await Sync(a, stateA, Start.AddDays(1));
        for (var i = 0; i < 3; i++) await Sync(a, stateA, Start.AddDays(1 + days).AddHours(i));

        await Sync(off, stateOff, Start.AddDays(2 + days)); await Sync(a, stateA, Start.AddDays(2 + days).AddHours(1));
        var added = new Store(); await Sync(added, State("new"), Start.AddDays(2 + days).AddHours(2));

        Assert.Empty(off.Keys); Assert.Empty(a.Keys); Assert.Empty(added.Keys);
    }

    // The change was made before the deletion, but its file arrives after every device has processed the deletion.
    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(200, false)]
    [InlineData(200, true)]
    public async Task OlderChangeThatArrivesAfterTheDeletionDoesNotBringTheEntryBack(int days, bool snippet)
    {
        var stores = Enumerable.Range(0, 3).Select(_ => new Store()).ToArray();
        var states = new[] { State("pc"), State("mac"), State("third") };
        if (snippet) stores[1].Texts.Add(Text("gone", Start)); else stores[1].Entries.Add(Term("gone", Start));
        await Sync(stores[1], states[1], Start);
        foreach (var i in new[] { 0, 2 }) await Sync(stores[i], states[i], Start.AddMinutes(1));
        stores[0].Clear();
        for (var i = 0; i < 3; i++) await Sync(stores[i], states[i], Start.AddHours(2));
        Assert.All(stores, store => Assert.Empty(store.Keys));

        // By now every device has had the chance to remove its old files.
        for (var i = 0; i < 3; i++) await Sync(stores[i], states[i], Start.AddDays(days).AddHours(-1));
        var late = Start.AddHours(1); var folder = Path.Combine(CloudFolderSyncEngine.PackagePath(Folder), "ops", "tablet");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "late.json"), CloudFolderSyncJson.Serialize(snippet
            ? CloudFolderSyncOperation.UpsertSnippet(Text("gone", late), UserDataSyncIdentity.SnippetItemId("gone"), "tablet", "late")
            : CloudFolderSyncOperation.UpsertDictionary(Term("gone", late), Id("gone"), "tablet", "late")));
        for (var pass = 0; pass < 2; pass++)
            for (var i = 0; i < 3; i++)
            {
                // Every pass starts from the saved state, as after a restart.
                states[i] = CloudFolderSyncJson.Deserialize<CloudFolderSyncState>(CloudFolderSyncJson.Serialize(states[i]))!;
                await Sync(stores[i], states[i], Start.AddDays(days).AddMinutes(pass));
            }

        Assert.All(stores, store => Assert.Empty(store.Keys));
    }

    [Fact]
    public async Task ChangeNewerThanTheDeletionBringsTheEntryBack()
    {
        var pc = new Store(Term("word", Start)); var mac = new Store(); var statePc = State("pc"); var stateMac = State("mac");
        await Sync(pc, statePc, Start); await Sync(mac, stateMac, Start.AddMinutes(1));
        pc.Clear(); await Sync(pc, statePc, Start.AddHours(1));
        mac.Entries[0] = mac.Entries[0] with { IsEnabled = false, UpdatedAt = Start.AddHours(2) };
        await Sync(mac, stateMac, Start.AddHours(2)); await Sync(pc, statePc, Start.AddHours(3));

        Assert.False(Assert.Single(pc.Entries).IsEnabled);
        Assert.False(Assert.Single(mac.Entries).IsEnabled);
    }

    // An entry that came back stays until it is deleted again, which publishes a new deletion.
    [Fact]
    public async Task ProcessedDeletionDoesNotRemoveAnEntryTwice()
    {
        var pc = new Store(Term("word", Start)); var mac = new Store(); var statePc = State("pc"); var stateMac = State("mac");
        await Sync(pc, statePc, Start); await Sync(mac, stateMac, Start.AddMinutes(1));
        pc.Clear(); await Sync(pc, statePc, Start.AddHours(1)); await Sync(mac, stateMac, Start.AddHours(1));
        mac.Entries.Add(Term("word", Start)); stateMac.KnownLocalItemIds.Add(Id("word"));
        stateMac.ExportedItemVersions[Id("word")] = CloudFolderSyncEngine.RecordsFrom(mac.Snapshot())[Id("word")].Version;
        await Sync(mac, stateMac, Start.AddHours(2));
        Assert.Equal(["word"], mac.Keys);

        mac.Clear(); await Sync(mac, stateMac, Start.AddHours(3));
        Assert.Contains(OperationFiles("mac"), file => File.ReadAllText(file).Contains("\"delete\"", StringComparison.Ordinal));
    }

    // "b" and "m" change the same entry at the same time, and "m" wins. The third device receives the text of "b" first.
    [Theory]
    [InlineData("a", false)]
    [InlineData("z", false)]
    [InlineData("a", true)]
    [InlineData("z", true)]
    public async Task EveryDeviceTakesTheSameWinnerOfChangesMadeAtTheSameTime(string third, bool snippet)
    {
        Store With(string text) => snippet ? new(Text("teh", Start, text)) : new(Correction("teh", text, Start));
        var stores = new Dictionary<string, Store> { ["b"] = With("from b"), ["m"] = With("from m"), [third] = new() };
        var states = stores.Keys.ToDictionary(device => device, State); var minute = 0;
        Task<CloudFolderSyncResult> Pass(string device) => Sync(stores[device], states[device], Start.AddMinutes(minute++));
        await Pass("b"); await Pass(third);
        Assert.Equal(["from b"], stores[third].Contents);

        for (var round = 0; round < 2; round++) foreach (var device in new[] { "m", "b", third }) await Pass(device);

        Assert.All(stores.Values, store => Assert.Equal(["from m"], store.Contents));
        // Nothing goes back and forth afterwards.
        foreach (var device in stores.Keys) Assert.Equal((0, 0), await Pass(device) is var result ? (result.OperationsWritten, result.MutationsApplied) : default);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("z")]
    public async Task DeletionMadeAtTheSameTimeAsAChangeWinsOnEveryDeviceOrOnNone(string third)
    {
        var store = new Store(); var state = State(third);
        Write("b", CloudFolderSyncOperation.UpsertDictionary(Term("word", Start), Id("word"), "b", "upsert"));
        await Sync(store, state, Start);
        Write("m", CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, Id("word"), "m", Start, "delete"));
        await Sync(store, state, Start.AddMinutes(1));
        Assert.Empty(store.Keys);
    }

    [Fact]
    public async Task EqualContentAtTheSameTimeIsNoChange()
    {
        var store = new Store(Correction("teh", "the", Start)); var state = State("a");
        await Sync(store, state, Start);
        Write("z", CloudFolderSyncOperation.UpsertDictionary(Correction("teh", "the", Start), Id("teh", UserDataSyncDictionaryEntryType.Correction), "z", "same"));
        Assert.Equal(0, (await Sync(store, state, Start.AddMinutes(1))).MutationsApplied);
    }

    // Until 1.4 a date from a wrong clock was taken over. It must not hide changes that were read, but not applied.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryDatedFarAheadTakesTheWinnerEvenIfItWasReadBefore(bool editedHere)
    {
        var ahead = Term("word", Start.AddYears(1)); var store = new Store(ahead); var state = State("a");
        state.KnownLocalItemIds.Add(Id("word")); state.AppliedOperationIds.Add("read");
        if (!editedHere) state.ExportedItemVersions[Id("word")] = CloudFolderSyncEngine.RecordsFrom(store.Snapshot())[Id("word")].Version;
        Write("b", CloudFolderSyncOperation.UpsertDictionary(Term("word", Start) with { IsEnabled = false }, Id("word"), "b", "read"));

        await Sync(store, state, Start.AddMinutes(1));

        // An entry changed here while the clock was wrong keeps that change until another device sends a new one.
        Assert.Equal(editedHere, Assert.Single(store.Entries).IsEnabled);
    }

    private static Task Interrupt(PersistedCloudFolderSync client) => Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
        client.SyncAsync(() => true, (_, _) => throw new OperationCanceledException()));

    private PersistedCloudFolderSync Client(string name, string? folder = null)
    {
        Directory.CreateDirectory(Path.Combine(_root, name));
        var client = new PersistedCloudFolderSync(Path.Combine(_root, name));
        client.Configure(folder ?? Folder, true);
        client.Preferences.State!.DeviceId = name;
        return client;
    }

    private string Catalog(string device) => Path.Combine(_root, device, "dictionary.json");
    private void Save(string device, params DictionaryEntry[] entries) => File.WriteAllText(Catalog(device), JsonSerializer.Serialize(entries));
    private DictionaryEntry[] Saved(string device) => JsonSerializer.Deserialize<DictionaryEntry[]>(File.ReadAllText(Catalog(device)))!;
    private string[] Words(string device) => Saved(device).Select(entry => entry.Original).Order(StringComparer.Ordinal).ToArray();
    private static DictionaryEntry Word(string text, DateTime? at = null) => new()
    {
        Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Term, Original = text,
        CreatedAt = at ?? DateTime.UtcNow.AddHours(-1), UpdatedAt = at ?? DateTime.UtcNow.AddHours(-1)
    };

    private Task<CloudFolderSyncResult> Sync(Store store, CloudFolderSyncState state, DateTime now) =>
        CloudFolderSyncEngine.SyncAsync(Folder, store, state, Entitled, now);
    private static CloudFolderSyncState State(string device) => new() { DeviceId = device };
    private string[] OperationFiles(string device) =>
        Directory.GetFiles(Path.Combine(CloudFolderSyncEngine.PackagePath(Folder), "ops", device), "*.json");
    private void Write(string device, CloudFolderSyncOperation operation)
    {
        var folder = Path.Combine(CloudFolderSyncEngine.PackagePath(Folder), "ops", device);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, operation.OperationId + ".json"), CloudFolderSyncJson.Serialize(operation));
    }

    private static string Id(string original, UserDataSyncDictionaryEntryType type = UserDataSyncDictionaryEntryType.Term) =>
        UserDataSyncIdentity.DictionaryItemId(type, original);
    private static UserDataSyncDictionaryEntry Term(string original, DateTime at) =>
        new(UserDataSyncDictionaryEntryType.Term, original, null, CaseSensitive: false, IsEnabled: true, at, at);
    private static UserDataSyncDictionaryEntry Correction(string original, string replacement, DateTime at) =>
        new(UserDataSyncDictionaryEntryType.Correction, original, replacement, CaseSensitive: false, IsEnabled: true, at, at);
    private static UserDataSyncSnippet Text(string trigger, DateTime at, string text = "text") =>
        new(trigger, text, CaseSensitive: false, IsEnabled: true, [], at, at);

    private sealed class Store : IUserDataSyncStore
    {
        public List<UserDataSyncDictionaryEntry> Entries { get; } = [];
        public List<UserDataSyncSnippet> Texts { get; } = [];
        public Action? BeforeApply { get; set; }
        public Store(params UserDataSyncDictionaryEntry[] entries) => Entries.AddRange(entries);
        public Store(UserDataSyncSnippet snippet) => Texts.Add(snippet);
        public string[] Keys => Entries.Select(entry => entry.Original).Concat(Texts.Select(snippet => snippet.Trigger)).Order(StringComparer.Ordinal).ToArray();
        public string[] Contents => Entries.Select(entry => entry.Replacement!).Concat(Texts.Select(snippet => snippet.Replacement)).ToArray();
        public void Clear() { Entries.Clear(); Texts.Clear(); }
        public UserDataSyncSnapshot Snapshot() => new(Entries.ToArray(), Texts.ToArray());
        public void Apply(IReadOnlyList<UserDataSyncMutation> mutations)
        {
            BeforeApply?.Invoke();
            foreach (var mutation in mutations)
                switch (mutation)
                {
                    case UserDataSyncMutation.UpsertDictionary upsert:
                        Entries.RemoveAll(entry => entry.Original == upsert.Entry.Original); Entries.Add(upsert.Entry); break;
                    case UserDataSyncMutation.UpsertSnippet upsert:
                        Texts.RemoveAll(snippet => snippet.Trigger == upsert.Snippet.Trigger); Texts.Add(upsert.Snippet); break;
                    case UserDataSyncMutation.DeleteDictionary delete:
                        Entries.RemoveAll(entry => UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, entry.IsRegex) == delete.ItemId); break;
                    case UserDataSyncMutation.DeleteSnippet delete:
                        Texts.RemoveAll(snippet => UserDataSyncIdentity.SnippetItemId(snippet.Trigger) == delete.ItemId); break;
                }
        }
        public Guid ObserveLocalChanges(Action handler) => Guid.NewGuid();
        public void RemoveLocalChangeObserver(Guid id) { }
    }
}
