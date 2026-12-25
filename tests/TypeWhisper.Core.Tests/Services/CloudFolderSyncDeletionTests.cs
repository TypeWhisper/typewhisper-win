using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>
/// Deleted dictionary entries and snippets stay deleted, and changes reach every device, whatever interrupts a pass,
/// arrives late or comes from a clock that runs ahead.
/// </summary>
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

    // "a" sends an older change while the folder already holds a newer deletion. "b" then adds the entry again.
    [Theory]
    [InlineData("completed")]
    [InlineData("nothing saved")]
    [InlineData("only the dictionary saved")]
    public async Task EntryAddedAgainElsewhereAfterItsDeletionWasReceivedStays(string firstPass)
    {
        // Only Windows refuses to replace a file that is open elsewhere.
        if (firstPass == "only the dictionary saved" && !OperatingSystem.IsWindows()) return;
        var a = Client("a"); var b = Client("b");
        var created = DateTime.UtcNow.AddHours(-1); var snippets = Path.Combine(_root, "a", "snippets.json");
        Save("a", Word("word", created)); File.WriteAllText(snippets, "[]");
        await a.SyncAsync(() => true); await b.SyncAsync(() => true);
        Save("a", Saved("a").Single() with { IsEnabled = false, UpdatedAt = created.AddMinutes(1) });
        Save("b");
        File.WriteAllText(Path.Combine(_root, "b", "snippets.json"), JsonSerializer.Serialize(new[]
        { new Snippet { Id = "text", Trigger = "text", Replacement = "text", CreatedAt = created, UpdatedAt = created } }));
        await b.SyncAsync(() => true);

        if (firstPass == "nothing saved") await Interrupt(a);
        else if (firstPass == "completed") await a.SyncAsync(() => true);
        else
        {
            using (Locked(snippets))
                await Assert.ThrowsAnyAsync<Exception>(() => a.SyncAsync(() => true));
            Assert.Empty(Words("a"));
        }
        a = new PersistedCloudFolderSync(Path.Combine(_root, "a"));
        await Task.Delay(5);
        Save("b", Word("word", DateTime.UtcNow)); await b.SyncAsync(() => true);
        await Task.Delay(5);
        await a.SyncAsync(() => true); await b.SyncAsync(() => true);

        Assert.Equal(["word"], Words("a"));
        Assert.Equal(["word"], Words("b"));
    }

    // The dictionary is saved without the word, the snippets keep the one that was deleted elsewhere. Deleted here later,
    // its deletion still has to be sent.
    [Fact]
    public async Task OnlyWhatLeftItsCatalogIsForgottenWhenAReceivedDeletionCannotBeSaved()
    {
        // Only Windows refuses to replace a file that is open elsewhere.
        if (!OperatingSystem.IsWindows()) return;
        var a = Client("a"); var b = Client("b");
        var created = DateTime.UtcNow.AddHours(-1); var snippets = Path.Combine(_root, "a", "snippets.json");
        Save("a", Word("word", created));
        File.WriteAllText(snippets, JsonSerializer.Serialize(new[] { new Snippet { Id = "text", Trigger = "text", Replacement = "text", CreatedAt = created, UpdatedAt = created } }));
        await a.SyncAsync(() => true); await b.SyncAsync(() => true);
        Save("b"); File.WriteAllText(Path.Combine(_root, "b", "snippets.json"), "[]");
        await b.SyncAsync(() => true);

        using (Locked(snippets))
            await Assert.ThrowsAnyAsync<Exception>(() => a.SyncAsync(() => true));

        a = new PersistedCloudFolderSync(Path.Combine(_root, "a"));
        Assert.Empty(Words("a"));
        Assert.Equal([UserDataSyncIdentity.SnippetItemId("text")], a.Preferences.State!.KnownLocalItemIds);
        var sent = OperationFiles("a").Length;
        File.WriteAllText(snippets, "[]");
        await a.SyncAsync(() => true);
        Assert.Equal(sent + 1, OperationFiles("a").Length);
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

    // The entry comes from a device whose clock is three minutes ahead, and is changed here at once.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangeOfAnEntryDatedAheadReachesEveryDevice(bool snippet, bool delete)
    {
        var ahead = Start.AddMinutes(3);
        Write("ahead", snippet ? CloudFolderSyncOperation.UpsertSnippet(Text("word", ahead), UserDataSyncIdentity.SnippetItemId("word"), "ahead", "first")
            : CloudFolderSyncOperation.UpsertDictionary(Term("word", ahead), Id("word"), "ahead", "first"));
        var stores = new Dictionary<string, Store> { ["pc"] = new(), ["mac"] = new(), ["ahead"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State);
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        Assert.All(stores.Values, store => Assert.Equal(["word"], store.Keys));

        var changedAt = Start.AddSeconds(10); var pc = stores["pc"];
        if (delete) pc.Clear();
        else if (snippet) pc.Texts[0] = pc.Texts[0] with { IsEnabled = false, UpdatedAt = ChangeDate.Next(changedAt, pc.Texts[0].UpdatedAt) };
        else pc.Entries[0] = pc.Entries[0] with { IsEnabled = false, UpdatedAt = ChangeDate.Next(changedAt, pc.Entries[0].UpdatedAt) };
        await AssertEverywhere(stores, states, changedAt, delete ? [] : ["word off"]);
    }

    // The sender leaves out a field, so this device sends the entry again. It is deleted here before that.
    [Theory]
    [InlineData("term", false)]
    [InlineData("term", true)]
    [InlineData("correction", false)]
    [InlineData("correction", true)]
    [InlineData("old regex", false)]
    [InlineData("old regex", true)]
    public async Task DeletionOfAnIncompleteEntryDatedAheadReachesEveryDevice(string kind, bool senderFileGone)
    {
        var ahead = Start.AddMinutes(3); var regex = kind == "old regex";
        var entry = kind == "term" ? Term("word", ahead) : Correction("word", "text", ahead) with { IsRegex = regex };
        var operation = CloudFolderSyncOperation.UpsertDictionary(entry, Id("word", entry.EntryType), "ahead", "first") with { SchemaVersion = 1 };
        Write("ahead", operation);
        var file = Path.Combine(CloudFolderSyncEngine.PackagePath(Folder), "ops", "ahead", "first.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        json["dictionary"]!.AsObject().Remove("ctcMinSimilarity");
        if (!regex) json["dictionary"]!.AsObject().Remove("isRegex");
        File.WriteAllText(file, json.ToJsonString());
        var stores = new Dictionary<string, Store> { ["pc"] = new(), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State);
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        Assert.All(stores.Values, store => Assert.Equal(["word"], store.Keys));

        if (senderFileGone) File.Delete(file);
        stores["pc"].Clear();
        await AssertEverywhere(stores, states, Start.AddSeconds(10), []);
    }

    // An entry added again must outrank its deletion, which is dated after the entry it removed.
    [Theory]
    [InlineData("pc")]
    [InlineData("mac")]
    public async Task EntryAddedAgainAfterADeletionDatedAheadReachesEveryDevice(string adding)
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start.AddMinutes(3))), ["mac"] = new(), ["third"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State);
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        stores["pc"].Clear();
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start.AddSeconds(10));
        Assert.All(stores.Values, store => Assert.Empty(store.Keys));

        stores[adding].Entries.Add(Term("word", Start.AddSeconds(20)) with { IsEnabled = false });
        await AssertEverywhere(stores, states, Start.AddSeconds(20), ["word off"]);
    }

    // The deletion is never sent, so only the state that was taken over shows what the new entry has to outrank.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntryDeletedAndAddedAgainBetweenTwoPassesReachesEveryDevice(bool snippet)
    {
        var ahead = snippet ? new Store(Text("word", Start.AddMinutes(3))) : new Store(Term("word", Start.AddMinutes(3)));
        var stores = new Dictionary<string, Store> { ["ahead"] = ahead, ["pc"] = new(), ["third"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State);
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);

        var pc = stores["pc"]; pc.Clear();
        if (snippet) pc.Texts.Add(Text("word", Start.AddSeconds(10)) with { IsEnabled = false });
        else pc.Entries.Add(Term("word", Start.AddSeconds(10)) with { IsEnabled = false });
        await AssertEverywhere(stores, states, Start.AddSeconds(20), ["word off"]);
    }

    [Fact]
    public async Task EntryFromAnOldFileDoesNotOutbidTheNewerState()
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start)), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State);
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        stores["mac"].Entries[0] = stores["mac"].Entries[0] with { IsEnabled = false, UpdatedAt = Start.AddMinutes(1) };
        await Sync(stores["mac"], states["mac"], Start.AddMinutes(1)); await Sync(stores["pc"], states["pc"], Start.AddMinutes(2));

        // Someone puts back the dictionary file of yesterday.
        stores["pc"].Entries[0] = Term("word", Start) with { CaseSensitive = true };
        for (var minute = 3; minute < 5; minute++)
            foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start.AddMinutes(minute));
        Assert.Equal(["word off"], stores["mac"].States);
    }

    // Otherwise a device that was off for a while would bring back what was deleted in the meantime.
    [Fact]
    public async Task EntryAddedBeforeTheDeletionWasReceivedDoesNotOutbidIt()
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start.AddMinutes(3))), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State);
        await Sync(stores["pc"], states["pc"], Start);
        stores["pc"].Clear(); await Sync(stores["pc"], states["pc"], Start.AddSeconds(10));
        stores["mac"].Entries.Add(Term("word", Start.AddSeconds(20)));
        await AssertEverywhere(stores, states, Start.AddSeconds(20), []);
    }

    // Files dated that far ahead wait. The own deletion must not remove the new entry once its time has come.
    [Fact]
    public async Task EntryAddedAgainWhileItsDeletionIsHeldBackStays()
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start.AddHours(1))), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State); var (pc, state) = (stores["pc"], states["pc"]);
        await Sync(pc, state, Start);
        pc.Clear(); await Sync(pc, state, Start.AddMinutes(1));
        pc.Entries.Add(Term("word", Start.AddMinutes(2)) with { IsEnabled = false }); await Sync(pc, state, Start.AddMinutes(2));
        await Sync(pc, state, Start.AddMinutes(30));
        Assert.Equal(["word off"], pc.States);

        await AssertEverywhere(stores, states, Start.AddHours(1).AddMinutes(1), ["word off"]);
    }

    // In 2099 the date is ignored and the change arrives at once. An hour ahead it can only arrive later.
    [Theory]
    [InlineData(24 * 365 * 73, 2)]
    [InlineData(1, 61)]
    public async Task ChangeOfAnEntryWithTheWrongDateIsNotLost(int hoursAhead, int arrivesAfterMinutes)
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start.AddHours(hoursAhead))), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State); var pc = stores["pc"];
        await Sync(pc, states["pc"], Start);
        pc.Entries[0] = pc.Entries[0] with { IsEnabled = false, UpdatedAt = ChangeDate.Next(Start.AddMinutes(1), pc.Entries[0].UpdatedAt) };
        await Sync(pc, states["pc"], Start.AddMinutes(1));
        Assert.Equal(["word off"], pc.States);
        await AssertEverywhere(stores, states, Start.AddMinutes(arrivesAfterMinutes), ["word off"]);
    }

    // The change waits in the folder until its date is reached. An older one must not replace it here meanwhile.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OlderChangeDoesNotReplaceOneDatedAnHourAhead(bool readBefore)
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start)), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State); var pc = stores["pc"];
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        if (readBefore) await Sync(pc, states["pc"], Start.AddSeconds(30));
        pc.Entries[0] = pc.Entries[0] with { IsEnabled = false, UpdatedAt = Start.AddHours(1) };
        stores["mac"].Entries[0] = stores["mac"].Entries[0] with { CaseSensitive = true, UpdatedAt = Start.AddMinutes(1) };
        await Sync(stores["mac"], states["mac"], Start.AddMinutes(1));

        await Sync(pc, states["pc"], Start.AddMinutes(2));

        Assert.Equal(["word off"], pc.States);
        await AssertEverywhere(stores, states, Start.AddHours(1), ["word off"]);
    }

    // The first pass sent the entry with a date after the deletion, but ended before the entry here received that date.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeAfterAnInterruptedPassOutranksWhatThatPassSent(bool changedAgain)
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start.AddMinutes(3))), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State); var pc = stores["pc"];
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        pc.Clear(); await Sync(pc, states["pc"], Start.AddSeconds(10));
        pc.Entries.Add(Term("word", Start.AddSeconds(20)));
        pc.BeforeApply = () => throw new IOException("full");
        // One pass that ends before its progress is saved, and one that ends after.
        var saved = CloudFolderSyncJson.Serialize(states["pc"]);
        await Assert.ThrowsAsync<IOException>(() => Sync(pc, states["pc"], Start.AddSeconds(20)));
        var files = OperationFiles("pc").Length;
        states["pc"] = CloudFolderSyncJson.Deserialize<CloudFolderSyncState>(saved)!;
        await Assert.ThrowsAsync<IOException>(() => Sync(pc, states["pc"], Start.AddSeconds(21)));
        Assert.Equal(files, OperationFiles("pc").Length);
        pc.BeforeApply = null;

        if (changedAgain) pc.Entries[0] = pc.Entries[0] with { IsEnabled = false, UpdatedAt = Start.AddSeconds(30) };
        await AssertEverywhere(stores, states, Start.AddSeconds(30), [changedAgain ? "word off" : "word"]);
    }

    // Windows 1.3 gave this entry another ID, so the deletion of the Mac did not reach it. Sending it again under the new
    // ID is no change by the user.
    [Fact]
    public async Task EntrySentAgainUnderItsNewIdDoesNotOutbidADeletion()
    {
        const string word = "Straße";
        var pc = new Store(Term(word, Start)); var state = State("pc");
        var legacyId = "dictionary:term:" + Convert.ToBase64String("straße"u8).TrimEnd('=');
        Assert.NotEqual(legacyId, Id(word));
        state.KnownLocalItemIds.Add(legacyId); state.AppliedOperationIds.Add("deletion");
        state.ExportedItemVersions[legacyId] = CloudFolderSyncEngine.RecordsFrom(pc.Snapshot())[Id(word)].Version;
        Write("mac", CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, Id(word), "mac", Start.AddHours(1), "deletion"));

        await Sync(pc, state, Start.AddHours(2));
        var other = new Store(); await Sync(other, State("other"), Start.AddHours(3));

        Assert.Equal([word], pc.Keys);
        Assert.Empty(other.Keys);
    }

    /// <summary>All devices, and one that joins later, end with the same entries and then write nothing more.</summary>
    private async Task AssertEverywhere(Dictionary<string, Store> stores, Dictionary<string, CloudFolderSyncState> states, DateTime from, string[] expected)
    {
        stores["new"] = new(); states["new"] = State("new");
        foreach (var at in new[] { from, from.AddSeconds(10), from.AddMinutes(10) })
        {
            foreach (var (device, store) in stores) await Sync(store, states[device], at);
            if (at != from) Assert.All(stores.Values, store => Assert.Equal(expected, store.States));
        }
        foreach (var (device, store) in stores)
        {
            var quiet = await Sync(store, states[device], from.AddMinutes(11));
            Assert.Equal((0, 0), (quiet.OperationsWritten, quiet.MutationsApplied));
        }
    }

    private static IDisposable Locked(string file) => File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read);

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
        public string[] States => Entries.Select(entry => entry.Original + (entry.IsEnabled ? "" : " off"))
            .Concat(Texts.Select(snippet => snippet.Trigger + (snippet.IsEnabled ? "" : " off"))).ToArray();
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
