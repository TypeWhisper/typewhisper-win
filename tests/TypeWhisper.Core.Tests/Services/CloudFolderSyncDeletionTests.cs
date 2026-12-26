using System.Text;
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

    // A PC starts over in a folder it returns to, so it meets its own earlier deletion there like one of another device.
    [Theory]
    [InlineData("term")]
    [InlineData("correction")]
    [InlineData("snippet")]
    public async Task EntryDeletedInAFolderIsDeletedAgainAfterItCameBackFromAnother(string kind)
    {
        var other = Path.Combine(_root, "other"); Directory.CreateDirectory(other);
        var pc = Client("pc", other); Put("pc"); await pc.SyncAsync(() => true);
        pc.Configure(Folder, true); await pc.SyncAsync(() => true);
        var mac = Client("mac"); await mac.SyncAsync(() => true);
        Assert.True(Has("mac"));

        File.WriteAllText(CatalogOf("pc"), "[]"); await pc.SyncAsync(() => true);
        pc.Configure(other, true); await pc.SyncAsync(() => true);
        Assert.True(Has("pc"));
        pc.Configure(Folder, true);
        for (var pass = 0; pass < 2; pass++)
        {
            await pc.SyncAsync(() => true); await mac.SyncAsync(() => true);
            Assert.Equal((false, false), (Has("pc"), Has("mac")));
        }

        string CatalogOf(string device) => kind == "snippet" ? Path.Combine(_root, device, "snippets.json") : Catalog(device);
        bool Has(string device) => JsonDocument.Parse(File.ReadAllText(CatalogOf(device))).RootElement.GetArrayLength() == 1;
        void Put(string device)
        {
            var at = DateTime.UtcNow.AddHours(-1);
            if (kind == "snippet")
                File.WriteAllText(CatalogOf(device), JsonSerializer.Serialize(new[] { new Snippet { Id = "snippet", Trigger = "word", Replacement = "text", CreatedAt = at, UpdatedAt = at } }));
            else Save(device, kind == "term" ? Word("word", at) : Word("word", at) with { EntryType = DictionaryEntryType.Correction, Replacement = "text" });
        }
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

    // An iPhone leaves out isRegex. The deletion comes from a device ID below and above that of the change.
    [Theory]
    [InlineData("change", "delete", "correction")]
    [InlineData("delete", "change", "correction")]
    [InlineData("change", "delete", "iPhone correction")]
    [InlineData("delete", "change", "iPhone correction")]
    [InlineData("change", "delete", "snippet")]
    [InlineData("delete", "change", "snippet")]
    public async Task DeletionMadeAtTheSameTimeAsAChangeWinsEverywhere(string first, string second, string kind)
    {
        foreach (var (changes, deletes) in new[] { ("b", "m"), ("m", "b") })
            foreach (var third in new[] { "a", "z" })
            {
                Directory.Delete(Folder, recursive: true); Directory.CreateDirectory(Folder);
                Store With(string text, DateTime at) => kind == "snippet" ? new(Text("teh", at, text)) : new(Correction("teh", text, at));
                var stores = new Dictionary<string, Store> { [changes] = With("old", Start), [deletes] = new(), [third] = new() };
                var states = stores.Keys.ToDictionary(device => device, State);
                foreach (var device in new[] { changes, deletes, third }) await Sync(stores[device], states[device], Start.AddMinutes(1));
                Assert.All(stores.Values, store => Assert.Equal(["old"], store.Contents));

                var at = Start.AddMinutes(5); var changed = With("new", at);
                var id = kind == "snippet" ? UserDataSyncIdentity.SnippetItemId("teh") : UserDataSyncIdentity.DictionaryItemId(UserDataSyncDictionaryEntryType.Correction, "teh");
                foreach (var step in new[] { first, second })
                {
                    if (step == "change")
                    {
                        stores[changes].Clear(); stores[changes].Entries.AddRange(changed.Entries); stores[changes].Texts.AddRange(changed.Texts);
                        await Sync(stores[changes], states[changes], at);
                        if (kind == "iPhone correction") LeaveOut("isRegex", changes);
                    }
                    else { stores[deletes].Clear(); await Sync(stores[deletes], states[deletes], at); }
                    await Sync(stores[third], states[third], at.AddMinutes(1));
                }
                await AssertEverywhere(stores, states, at.AddMinutes(2), []);
                // Earlier versions decide by device ID and presence of the field. They see a later deletion instead.
                Assert.Equal(at.AddMilliseconds(1), Deletions(id).Max());
            }
    }

    // The deletion beats the change that states its regex mode, that change the one that does not, and that one had
    // beaten the deletion by its device ID.
    [Fact]
    public void WinnerDoesNotDependOnTheOrderOfTheFiles()
    {
        var id = Id("teh", UserDataSyncDictionaryEntryType.Correction); var entry = Correction("teh", "the", Start);
        var states = CloudFolderSyncOperation.UpsertDictionary(entry, id, "a", "states");
        var omits = CloudFolderSyncOperation.UpsertDictionary(entry with { IsRegexFieldPresent = false }, id, "z", "omits");
        var deletion = CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, id, "m", Start, "deletion");
        foreach (var order in new[] { [states, omits, deletion], [states, deletion, omits], [omits, states, deletion], [omits, deletion, states], [deletion, states, omits], new[] { deletion, omits, states } })
            Assert.Equal("deletion", CloudFolderSyncEngine.WinningOperations(order)[id].OperationId);
    }

    // The change went out before the deletion made at the same time arrived, or goes out in the same pass.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceivedDeletionBeatsAChangeMadeHereAtTheSameTime(bool isSent)
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start)), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State); var at = Start.AddMinutes(1);
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        stores["pc"].Entries[0] = Term("word", at) with { IsEnabled = false };
        if (isSent) await Sync(stores["pc"], states["pc"], at);
        Write("a", CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, Id("word"), "a", at, "deletion"));
        await AssertEverywhere(stores, states, at, []);
    }

    // The entry here is older than the change that was about to replace it, but it was not added since.
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task ChangeFromAClockAheadSurvivesAPassInterruptedBeforeItWasApplied(int minutes)
    {
        var a = Client("a"); var b = Client("b"); var at = DateTime.UtcNow.AddMinutes(minutes);
        Save("a", Word("word", DateTime.UtcNow.AddHours(-1))); await a.SyncAsync(() => true); await b.SyncAsync(() => true);
        Save("b", Word("word", at) with { IsEnabled = false }); await b.SyncAsync(() => true);
        await Interrupt(a);
        Assert.True(Saved("a").Single().IsEnabled);
        a = new PersistedCloudFolderSync(Path.Combine(_root, "a"));
        for (var pass = 0; pass < 2; pass++) { await a.SyncAsync(() => true); await b.SyncAsync(() => true); }
        Assert.False(Saved("a").Single().IsEnabled); Assert.False(Saved("b").Single().IsEnabled);
        Assert.Single(OperationFiles("a"));
    }

    // The app can end after the later deletion is in the folder and before the entry has left the catalog.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletionThatWonATieIsDatedLaterOnceAlsoAfterAnInterruptedPass(bool isChangedInThisPass)
    {
        var a = Client("a"); var at = DateTime.UtcNow.AddMinutes(-10); at = at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMillisecond));
        Save("a", Word("word", at)); await a.SyncAsync(() => true);
        Write("0", CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, Id("word"), "0", at, "deletion"));
        if (isChangedInThisPass)
        {
            Save("a", Word("word", at) with { IsEnabled = false });
            File.Delete(OperationFiles("a").Single());
            a.Preferences.State!.ExportedItemVersions.Clear();
        }
        await Interrupt(a);
        Assert.Equal(["word"], Words("a"));
        Assert.Equal([at, at.AddMilliseconds(1)], Deletions(Id("word")));

        // The entry that is still there was not added after this device's own deletion.
        a = new PersistedCloudFolderSync(Path.Combine(_root, "a"));
        for (var pass = 0; pass < 3; pass++) await a.SyncAsync(() => true);
        Assert.Empty(Words("a"));
        Assert.Equal([at, at.AddMilliseconds(1)], Deletions(Id("word")));
        Assert.Equal(2, OperationFiles("a").Length);
    }

    // Until 1.4 the device ID decided, and here the change had won. Neither the update nor a new device may delete it.
    [Fact]
    public async Task EntryThatWonATieBeforeTheUpdateStays()
    {
        Write("z", CloudFolderSyncOperation.UpsertDictionary(Term("word", Start), Id("word"), "z", "change"));
        Write("b", CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, Id("word"), "b", Start, "deletion"));
        var stores = new Dictionary<string, Store> { ["b"] = new(Term("word", Start)), ["z"] = new(Term("word", Start)), ["new"] = new(), ["reset"] = new(Term("word", Start)) };
        var states = stores.Keys.ToDictionary(device => device, State);
        foreach (var device in new[] { "b", "z" })
        {
            states[device].KnownLocalItemIds.Add(Id("word")); states[device].AppliedOperationIds.UnionWith(["change", "deletion"]);
            states[device].ExportedItemVersions[Id("word")] = CloudFolderSyncEngine.RecordsFrom(stores[device].Snapshot())[Id("word")].Version;
        }
        foreach (var state in new[] { "b", "z" }) states[state].LastSyncAt = Start;
        for (var minute = 1; minute < 4; minute++)
            foreach (var device in new[] { "reset", "new", "b", "z" })
            {
                var result = await Sync(stores[device], states[device], Start.AddMinutes(minute));
                if (device != "reset") Assert.Equal((0, 0), (result.OperationsWritten, result.MutationsApplied));
            }
        Assert.Equal([Start], Deletions(Id("word")));
        Assert.Equal(["word"], stores["b"].Keys); Assert.Equal(["word"], stores["z"].Keys);

        // The next change reaches everyone, the new device included.
        stores["b"].Entries[0] = Term("word", Start.AddMinutes(5)) with { IsEnabled = false };
        for (var minute = 5; minute < 7; minute++) foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start.AddMinutes(minute));
        Assert.All(stores.Values, store => Assert.Equal(["word off"], store.States));
    }

    // A clock that ran ahead dated the entry. "third" knows its deletion and the first change, both made at the same time,
    // but not yet what was changed or added after them. The deletion it dates later must not take that away.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeletionDatedLaterStaysBelowTheNextChange(bool addedAgain)
    {
        var ahead = Start.AddMinutes(4);
        var stores = new Dictionary<string, Store> { ["changes"] = new(Term("word", ahead)), ["deletes"] = new(), ["third"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State);
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        // Both sides change the entry before they know of each other.
        var offline = Path.Combine(_root, "offline"); Directory.Move(Folder, offline); Copy(offline, Folder);
        stores["deletes"].Clear(); await Sync(stores["deletes"], states["deletes"], Start.AddSeconds(10));
        var withDeletion = Path.Combine(_root, "with-deletion"); Directory.Move(Folder, withDeletion); Directory.Move(offline, Folder);
        var date = ChangeDate.NextEntry(Start.AddSeconds(10), ahead);
        stores["changes"].Entries[0] = Term("word", date) with { CaseSensitive = true };
        await Sync(stores["changes"], states["changes"], Start.AddSeconds(10));
        Copy(withDeletion, Folder);
        Assert.Equal([date], Deletions(Id("word")));

        var known = Path.Combine(_root, "known"); Copy(Folder, known);
        if (addedAgain)
        {
            stores["deletes"].Entries.Add(Term("word", Start.AddSeconds(20)) with { IsEnabled = false });
            await Sync(stores["deletes"], states["deletes"], Start.AddSeconds(20));
        }
        else
        {
            stores["changes"].Entries[0] = Term("word", ChangeDate.NextEntry(Start.AddSeconds(20), date)) with { IsEnabled = false };
            await Sync(stores["changes"], states["changes"], Start.AddSeconds(20));
        }
        await CloudFolderSyncEngine.SyncAsync(known, stores["third"], states["third"], Entitled, Start.AddSeconds(20));
        Assert.Empty(stores["third"].Keys);
        Copy(known, Folder);
        Assert.Contains(date.AddMilliseconds(1), Deletions(Id("word")));

        await AssertEverywhere(stores, states, Start.AddSeconds(30), ["word off"]);
    }

    // The deletion that was dated later arrives in the pass that sends the new entry.
    [Fact]
    public async Task EntryAddedAgainOutranksADeletionDatedLaterThatArrivesWithIt()
    {
        var stores = new Dictionary<string, Store> { ["pc"] = new(Term("word", Start.AddMinutes(4))), ["mac"] = new() };
        var states = stores.Keys.ToDictionary(device => device, State);
        foreach (var device in stores.Keys) await Sync(stores[device], states[device], Start);
        stores["mac"].Clear(); await Sync(stores["mac"], states["mac"], Start.AddSeconds(10)); await Sync(stores["pc"], states["pc"], Start.AddSeconds(10));
        var deletedAt = Assert.Single(Deletions(Id("word")));

        stores["pc"].Entries.Add(Term("word", Start.AddSeconds(20)) with { IsEnabled = false });
        Write("other", CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, Id("word"), "other", deletedAt.AddMilliseconds(1), "later"));
        await AssertEverywhere(stores, states, Start.AddSeconds(20), ["word off"]);
    }

    // The deletion of the ID that corrections shared before regex support does not concern a pattern that moved to its own.
    [Fact]
    public async Task DeletionUnderTheOldIdOfAPatternKeepsThePatternWithTheSameDate()
    {
        var pattern = Correction("t.h", "the", Start) with { IsRegex = true };
        var old = Id("t.h", UserDataSyncDictionaryEntryType.Correction);
        Write("mac", CloudFolderSyncOperation.UpsertDictionary(pattern, old, "mac", "old") with { SchemaVersion = 1 });
        Write("mac", CloudFolderSyncOperation.UpsertDictionary(pattern, UserDataSyncIdentity.DictionaryItemId(pattern.EntryType, "t.h", true), "mac", "moved"));
        Write("mac", CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, old, "mac", Start, "deletion"));
        var pc = new Store(); var state = State("pc");
        for (var minute = 0; minute < 3; minute++) await Sync(pc, state, Start.AddMinutes(minute));
        Assert.Equal(["t.h"], pc.Keys);
        Assert.Equal([Start], Deletions(old));
    }

    // Earlier versions moved an entry to its new ID by deleting the old one, both with the date of the entry.
    [Theory]
    [InlineData("term")]
    [InlineData("correction")]
    [InlineData("snippet")]
    public async Task DeletionOfTheOldIdOfAMovedEntryKeepsTheEntry(string kind)
    {
        const string word = "Straße";
        var type = kind == "term" ? UserDataSyncDictionaryEntryType.Term : UserDataSyncDictionaryEntryType.Correction;
        var isSnippet = kind == "snippet";
        var oldId = (isSnippet ? "snippet:" : $"dictionary:{kind}:") + Convert.ToBase64String("straße"u8).TrimEnd('=');
        var moved = isSnippet ? CloudFolderSyncOperation.UpsertSnippet(Text(word, Start), UserDataSyncIdentity.SnippetItemId(word), "mac", "moved")
            : CloudFolderSyncOperation.UpsertDictionary(type == UserDataSyncDictionaryEntryType.Term ? Term(word, Start) : Correction(word, "street", Start), Id(word, type), "mac", "moved");
        CloudFolderSyncOperation Deletion(string device, string id) => CloudFolderSyncOperation.Delete(moved.Collection, oldId, device, Start, id);
        Assert.NotEqual(oldId, moved.ItemId);
        Write("mac", moved); Write("mac", Deletion("mac", "old id"));
        var pc = new Store(); var state = State("pc");
        for (var minute = 0; minute < 2; minute++) await Sync(pc, state, Start.AddMinutes(minute));
        Assert.Equal([word], pc.Keys);

        // The user deleted it on another device.
        Write("other", Deletion("other", "deleted"));
        await Sync(pc, state, Start.AddMinutes(2));
        Assert.Empty(pc.Keys);
        Assert.Equal([Start], Deletions(oldId));
        Assert.Empty(Deletions(moved.ItemId));
    }

    // The Mac takes the file of an iPhone for a change of its pattern, as it does not say that it is none. The correction
    // reaches it with the copy of a device that has no such pattern.
    [Fact]
    public async Task CorrectionFromAnIPhoneReachesADeviceWithAPatternOfTheSameName()
    {
        var pattern = Correction("teh", "pattern", Start) with { IsRegex = true };
        var mac = new Store(pattern); var pc = new Store(); var states = (Mac: State("mac"), Pc: State("pc"));
        Write("phone", CloudFolderSyncOperation.UpsertDictionary(Correction("teh", "phone", Start.AddMinutes(1)), Id("teh", UserDataSyncDictionaryEntryType.Correction), "phone", "phone"));
        LeaveOut("isRegex", "phone");
        for (var minute = 2; minute < 5; minute++) { await Sync(pc, states.Pc, Start.AddMinutes(minute)); await Sync(mac, states.Mac, Start.AddMinutes(minute)); }
        Assert.Contains(mac.Entries, entry => entry is { IsRegex: false, Replacement: "phone" });
        Assert.Contains(mac.Entries, entry => entry.IsRegex);
    }

    // Two iPhones change a correction at the same time. It is off for review here, so no copy of it goes out. That this
    // device completed the first one does not make it a change of its own.
    [Fact]
    public async Task CompletedEntryStillYieldsToTheWinnerInTheFolder()
    {
        var store = new Store(); var state = State("pc"); var id = Id("teh", UserDataSyncDictionaryEntryType.Correction);
        foreach (var phone in new[] { "b", "m" })
        {
            Write(phone, CloudFolderSyncOperation.UpsertDictionary(Correction("teh", "from\n" + phone, Start), id, phone, phone));
            LeaveOut("isRegex", phone);
            await Sync(store, state, Start.AddMinutes(1));
        }
        Assert.Equal(["from\nm"], store.Contents);
        Assert.Equal(["teh off"], store.States);
        Assert.Empty(OperationFiles("pc"));
    }

    private void LeaveOut(string field, string device)
    {
        foreach (var file in OperationFiles(device))
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
            if (json["dictionary"] is not System.Text.Json.Nodes.JsonObject entry) continue;
            entry.Remove(field); json["schemaVersion"] = 1;
            json["itemId"] = Id(entry["original"]!.GetValue<string>(), UserDataSyncDictionaryEntryType.Correction);
            File.WriteAllText(file, json.ToJsonString());
        }
    }

    private DateTime[] Deletions(string itemId) => Directory.GetFiles(Path.Combine(CloudFolderSyncEngine.PackagePath(Folder), "ops"), "*.json", SearchOption.AllDirectories)
        .Select(file => CloudFolderSyncJson.Deserialize<CloudFolderSyncOperation>(File.ReadAllText(file))!)
        .Where(operation => operation.Kind == CloudFolderSyncOperationKind.Delete && operation.ItemId == itemId)
        .Select(operation => operation.UpdatedAt).Distinct().Order().ToArray();

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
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

    // The clock was ten minutes ahead when the entry was deleted, and is right again when a change made elsewhere arrives.
    // The change is older than the deletion, so it must not bring the entry back here while all others delete it.
    [Theory]
    [InlineData("term", false)]
    [InlineData("term", true)]
    [InlineData("correction", false)]
    [InlineData("correction", true)]
    [InlineData("regex", false)]
    [InlineData("regex", true)]
    [InlineData("snippet", false)]
    [InlineData("snippet", true)]
    public async Task DeletionCarriedOutWhileTheClockWasAheadCountsAtOnce(string kind, bool isReceived)
    {
        var (stores, states) = await Share(kind, "pc", "mac", "third"); var pc = stores["pc"];
        var deleting = isReceived ? "mac" : "pc";
        stores[deleting].Clear(); await Sync(stores[deleting], states[deleting], Start.AddMinutes(11));
        if (isReceived) await Sync(pc, states["pc"], Start.AddMinutes(11));
        Assert.Empty(pc.Keys);
        await Change(stores["third"], states["third"], Start.AddMinutes(2));

        for (var minute = 3; minute < 5; minute++)
        {
            var result = await Sync(pc, states["pc"], Start.AddMinutes(minute));
            Assert.Equal((0, 0), (result.OperationsWritten, result.MutationsApplied));
            Assert.Empty(pc.Keys);
        }
        await AssertEverywhere(stores, states, Start.AddMinutes(11), []);
    }

    [Theory]
    [InlineData("term")]
    [InlineData("snippet")]
    public async Task DeletionDatedAheadThatWasNotCarriedOutHereWaits(string kind)
    {
        var (stores, states) = await Share(kind, "pc", "mac", "third");
        stores["mac"].Clear(); await Sync(stores["mac"], states["mac"], Start.AddMinutes(11));
        // Reading it before its time does not count as carrying it out.
        await Sync(stores["pc"], states["pc"], Start.AddMinutes(1));
        await Change(stores["third"], states["third"], Start.AddMinutes(2));
        stores["late"] = new(); states["late"] = State("late");

        foreach (var device in new[] { "pc", "late" })
        {
            await Sync(stores[device], states[device], Start.AddMinutes(3));
            Assert.True(IsChanged(stores[device]));
        }
        await AssertEverywhere(stores, states, Start.AddMinutes(11), []);
    }

    // The new entry is sent with a date after the deletion, but keeps its own here until then.
    [Theory]
    [InlineData("term", false)]
    [InlineData("term", true)]
    [InlineData("snippet", false)]
    [InlineData("snippet", true)]
    public async Task EntryAddedAgainBeforeTheDateOfItsDeletionIsNotReplacedByAnOlderChange(string kind, bool isSentFirst)
    {
        var (stores, states) = await Share(kind, "pc", "mac", "third"); var pc = stores["pc"];
        pc.Clear(); await Sync(pc, states["pc"], Start.AddMinutes(11));
        if (kind == "snippet") pc.Texts.Add(Text("word", Start.AddMinutes(2)) with { IsEnabled = false });
        else pc.Entries.Add(Term("word", Start.AddMinutes(2)) with { IsEnabled = false });
        if (isSentFirst) await Sync(pc, states["pc"], Start.AddMinutes(2));
        await Change(stores["third"], states["third"], Start.AddMinutes(3));

        for (var minute = 4; minute < 6; minute++)
        {
            await Sync(pc, states["pc"], Start.AddMinutes(minute));
            Assert.Equal(["word off"], pc.States);
            Assert.False(IsChanged(pc));
        }
        await AssertEverywhere(stores, states, Start.AddMinutes(11).AddMilliseconds(2), ["word off"]);
        Assert.DoesNotContain(stores.Values, IsChanged);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1, "word")]
    public async Task DeletionMoreThanADayAheadStillWaits(int milliseconds, params string[] expected)
    {
        var (stores, states) = await Share("term", "pc", "third"); var pc = stores["pc"];
        var now = Start.AddMinutes(3);
        pc.Clear(); await Sync(pc, states["pc"], now.AddDays(1).AddMilliseconds(milliseconds));
        await Change(stores["third"], states["third"], Start.AddMinutes(2));
        await Sync(pc, states["pc"], now);
        Assert.Equal(expected, pc.Keys);
    }

    // Windows before 1.2 sent a regex under the ID of a literal, and still sends its changes that way.
    [Fact]
    public async Task DeletionOfARegexCarriedOutWhileTheClockWasAheadCountsForItsOldIdToo()
    {
        const UserDataSyncDictionaryEntryType type = UserDataSyncDictionaryEntryType.Correction;
        var regex = Correction("word", "text", Start) with { IsRegex = true };
        Write("old", CloudFolderSyncOperation.UpsertDictionary(regex, Id("word", type), "old", "first") with { SchemaVersion = 1 });
        // The state of a version that did not have the new IDs yet.
        var pc = new Store(); var state = State("pc");
        state.KnownLocalItemIds.Add(Id("word", type)); state.AppliedOperationIds.Add("first");
        state.ExportedItemVersions[Id("word", type)] =
            CloudFolderSyncEngine.RecordsFrom(new Store(regex).Snapshot()).Values.Single().Version.Replace("dictionary-v3|", "dictionary-v2|");
        await Sync(pc, state, Start.AddMinutes(11));
        Assert.Equal(2, OperationFiles("pc").Length);

        Write("old", CloudFolderSyncOperation.UpsertDictionary(regex with { Replacement = "changed", UpdatedAt = Start.AddMinutes(2) }, Id("word", type), "old", "second") with { SchemaVersion = 1 });
        await Sync(pc, state, Start.AddMinutes(3));
        Assert.Empty(pc.Keys);
        await Sync(pc, state, Start.AddMinutes(12));
        Assert.Empty(pc.Keys);
    }

    // Windows 1.3.1 deleted the entry under its old ID while the clock was ahead, and is updated afterwards.
    [Theory]
    [InlineData("word", false)]
    [InlineData("word", true)]
    [InlineData("Straße", false)]
    [InlineData("Straße", true)]
    public async Task DeletionCarriedOutByAnEarlierVersionWhileTheClockWasAheadCountsAtOnce(string word, bool addedAgain)
    {
        var oldId = "dictionary:term:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(word.ToLowerInvariant())).TrimEnd('=');
        Write("pc", CloudFolderSyncOperation.UpsertDictionary(Term(word, Start), oldId, "pc", "added"));
        Write("pc", CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, oldId, "pc", Start.AddMinutes(11), "deleted"));
        var state = CloudFolderSyncJson.Deserialize<CloudFolderSyncState>("""
            {"deviceId":"pc","knownLocalItemIds":[],"exportedItemVersions":{},"appliedOperationIds":["added","deleted"],"lastSyncAt":"2026-01-01T00:11:00.000Z"}
            """)!;
        var pc = new Store();
        if (addedAgain) pc.Entries.Add(Term(word, Start.AddMinutes(2.5)));
        Write("mac", CloudFolderSyncOperation.UpsertDictionary(Term(word, Start.AddMinutes(2)) with { CaseSensitive = true }, Id(word), "mac", "changed"));

        await Sync(pc, state, Start.AddMinutes(3));

        if (addedAgain) Assert.Equal([word], pc.Keys);
        else Assert.Empty(pc.Keys);
        Assert.False(IsChanged(pc));
    }

    private async Task<(Dictionary<string, Store>, Dictionary<string, CloudFolderSyncState>)> Share(string kind, params string[] devices)
    {
        var stores = devices.ToDictionary(device => device, _ => new Store());
        if (kind == "snippet") stores[devices[0]].Texts.Add(Text("word", Start));
        else stores[devices[0]].Entries.Add(kind == "term" ? Term("word", Start) : Correction("word", "text", Start) with { IsRegex = kind == "regex" });
        var states = devices.ToDictionary(device => device, State);
        foreach (var device in devices) await Sync(stores[device], states[device], Start);
        Assert.All(stores.Values, store => Assert.Equal(["word"], store.Keys));
        return (stores, states);
    }

    private Task Change(Store store, CloudFolderSyncState state, DateTime at)
    {
        if (store.Texts.Count > 0) store.Texts[0] = store.Texts[0] with { CaseSensitive = true, UpdatedAt = at };
        else store.Entries[0] = store.Entries[0] with { CaseSensitive = true, UpdatedAt = at };
        return Sync(store, state, at);
    }

    private static bool IsChanged(Store store) => store.Entries.Any(entry => entry.CaseSensitive) || store.Texts.Any(snippet => snippet.CaseSensitive);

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
                        Entries.RemoveAll(entry => entry.Original == upsert.Entry.Original && entry.IsRegex == upsert.Entry.IsRegex);
                        Entries.Add(upsert.Entry with { IsRegexFieldPresent = true }); break; // As the app saves it.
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
