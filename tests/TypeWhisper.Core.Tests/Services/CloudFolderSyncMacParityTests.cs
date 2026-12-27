using System.Globalization;
using System.Text;
using System.Text.Json;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Sync identities, conflict order and folder rules that must match the Mac app (#836, #837, #872).</summary>
public sealed class CloudFolderSyncMacParityTests : IDisposable
{
    private static readonly PaidEntitlements Entitled = new(CanUseCloudFolderSync: true);
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"tw_cloud_sync_mac_{Guid.NewGuid():N}");

    public CloudFolderSyncMacParityTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void NormalizedKeysMatchKeysRecordedOnTheMac()
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PremiumSync", "normalized-keys-macos.txt"));
        var mismatches = new List<string>();
        void Check(string input, string expected)
        {
            var actual = UserDataSyncIdentity.NormalizedKey(input);
            if (actual != expected) mismatches.Add($"{Hex(input)}: expected {Hex(expected)}, got {Hex(actual)}");
        }

        var swept = new Dictionary<int, string>();
        foreach (var line in lines.Where(line => line.StartsWith("A ", StringComparison.Ordinal)))
        {
            var parts = line[2..].Split(" => ");
            Check(Text(parts[0]), Text(parts[1]));
        }
        foreach (var entry in lines.Where(line => line.StartsWith("B ", StringComparison.Ordinal)).SelectMany(line => line[2..].Split(';')))
        {
            var parts = entry.Split(':');
            swept[int.Parse(parts[0], NumberStyles.HexNumber)] = parts[1] == "EMPTY" ? "" : Text(parts[1]);
        }
        var ranges = lines.Single(line => line.StartsWith("# Swept ranges: ", StringComparison.Ordinal))["# Swept ranges: ".Length..]
            .Split(' ').Select(range => range.Split('-').Select(bound => int.Parse(bound, NumberStyles.HexNumber)).ToArray());
        foreach (var range in ranges)
        {
            for (var scalar = range[0]; scalar <= range[1]; scalar++)
            {
                var text = char.ConvertFromUtf32(scalar);
                if (swept.TryGetValue(scalar, out var expected)) Check(text, expected);
                // The recording compared with Swift's ==, which treats canonically equivalent strings as equal.
                else if (CharUnicodeInfo.GetUnicodeCategory(scalar) != UnicodeCategory.OtherNotAssigned)
                    Check(text, text.Normalize(NormalizationForm.FormC));
            }
        }

        Assert.True(mismatches.Count == 0, string.Join(Environment.NewLine, mismatches));
    }

    [Fact]
    public void KeysThatDifferedFromTheMacNowMatchIt()
    {
        // Base64URL of the Mac's keys: "strasse" and "file".
        Assert.Equal("dictionary:term:c3RyYXNzZQ", UserDataSyncIdentity.DictionaryItemId(UserDataSyncDictionaryEntryType.Term, "Straße"));
        Assert.Equal(UserDataSyncIdentity.SnippetItemId("STRASSE"), UserDataSyncIdentity.SnippetItemId("Straße"));
        Assert.Equal("snippet:ZmlsZQ", UserDataSyncIdentity.SnippetItemId("\uFB01le"));
        Assert.Equal(UserDataSyncIdentity.SnippetItemId("istanbul"), UserDataSyncIdentity.SnippetItemId("\u0130stanbul"));
        // The Mac also trims ZERO WIDTH SPACE, which .NET's Trim keeps.
        Assert.Equal("typewhisper", UserDataSyncIdentity.NormalizedKey("\u200B TypeWhisper\u200B"));
        // Voiced kana and Hebrew points are part of the key on the Mac, so these are separate entries.
        Assert.NotEqual(UserDataSyncIdentity.SnippetItemId("が"), UserDataSyncIdentity.SnippetItemId("か"));
        Assert.NotEqual(UserDataSyncIdentity.SnippetItemId("שָׁלוֹם"), UserDataSyncIdentity.SnippetItemId("שלום"));
        Assert.Equal(UserDataSyncIdentity.SnippetItemId("が"), UserDataSyncIdentity.SnippetItemId("か\u3099"));
    }

    [Theory]
    // A Mac device ID is an uppercase UUID, a Windows device ID a lowercase one. In code point order the
    // lowercase one is greater, while a culture-aware comparison puts "B" after "a".
    [InlineData("a1c4e8f0-0000-4000-8000-000000000000", "B6F0A2C4-0000-4000-8000-000000000000", false)]
    [InlineData("B6F0A2C4-0000-4000-8000-000000000000", "a1c4e8f0-0000-4000-8000-000000000000", true)]
    public async Task SameMillisecondConflictsResolveByCodePointLikeTheMac(string localDevice, string remoteDevice, bool remoteWins)
    {
        var local = Entry("teh", "the", Date(10));
        var store = new Store([local]);
        var state = new CloudFolderSyncState { DeviceId = localDevice };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        var remote = Entry("teh", "tea", Date(10));
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(remote, ItemId(remote), remoteDevice), remoteDevice);
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        Assert.Equal(remoteWins ? "tea" : "the", Assert.Single(store.DictionaryEntries).Replacement);
        var winner = Assert.Single(CloudFolderSyncEngine.WinningOperations(
        [
            CloudFolderSyncOperation.UpsertDictionary(local, ItemId(local), localDevice),
            CloudFolderSyncOperation.UpsertDictionary(remote, ItemId(remote), remoteDevice)
        ]).Values);
        Assert.Equal(remoteWins ? remoteDevice : localDevice, winner.DeviceId);
    }

    [Fact]
    public void SameDeviceAndMillisecondFallsBackToTheOperationIdInCodePointOrder()
    {
        var entry = Entry("teh", "the", Date(10));
        var winner = Assert.Single(CloudFolderSyncEngine.WinningOperations(
        [
            CloudFolderSyncOperation.UpsertDictionary(entry, ItemId(entry), "device", operationId: "a-op"),
            CloudFolderSyncOperation.UpsertDictionary(entry with { Replacement = "tea" }, ItemId(entry), "device", operationId: "B-op")
        ]).Values);
        Assert.Equal("a-op", winner.OperationId);
    }

    [Theory]
    [InlineData("Straße")]
    [InlineData("\u0130stanbul")]
    [InlineData("\uFB01le")]
    [InlineData("\u200BTypeWhisper")]
    [InlineData("が")]
    public async Task UpgradedDeviceDoesNotDeleteEntriesItSyncedUnderTheOldWindowsId(string original)
    {
        var entry = Entry(original, null, Date(10));
        var store = new Store([entry]);
        var state = new CloudFolderSyncState { DeviceId = "win-a" };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));
        // The state as Windows 1.3 left it: the same entry under its old ID.
        var current = ItemId(entry);
        var legacy = LegacyId(original);
        Assert.NotEqual(current, legacy);
        state.KnownLocalItemIds = [legacy];
        state.ExportedItemVersions = new() { [legacy] = state.ExportedItemVersions[current] };
        var sent = Assert.Single(OperationFiles("win-a"));
        File.WriteAllText(sent, File.ReadAllText(sent).Replace(current, legacy, StringComparison.Ordinal));
        var before = OperationFiles("win-a").ToHashSet();

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        var written = OperationFiles("win-a").Where(file => !before.Contains(file))
            .Select(file => CloudFolderSyncJson.Deserialize<CloudFolderSyncOperation>(File.ReadAllText(file))!).ToArray();
        var upsert = Assert.Single(written);
        Assert.Equal(CloudFolderSyncOperationKind.Upsert, upsert.Kind);
        Assert.Equal(current, upsert.ItemId);
        Assert.Equal([current], state.KnownLocalItemIds);
        Assert.Equal(original, Assert.Single(store.DictionaryEntries).Original);
    }

    [Theory]
    [InlineData("Straße")]
    [InlineData("\u0130stanbul")]
    [InlineData("\uFB01le")]
    [InlineData("\u200BTypeWhisper")]
    public async Task DeletionFromADeviceThatStillUsesTheOldWindowsIdRemovesTheEntry(string original)
    {
        var store = new Store([Entry(original, null, Date(10))], [Snippet(original, Date(10))]);
        var state = new CloudFolderSyncState { DeviceId = "win-a" };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        WritePeerOperation(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, LegacyId(original), "win-old", Date(25)), "win-old");
        WritePeerOperation(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Snippets, LegacyId(original, "snippet:"), "win-old", Date(25)), "win-old");
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        Assert.Empty(store.DictionaryEntries);
        Assert.Empty(store.Snippets);
    }

    [Theory]
    // Two entries under two old IDs that now share one, and an entry respelled before the first sync after the update.
    [InlineData("Straße", "strasse")]
    [InlineData("STRASSE")]
    public async Task OldWindowsIdOfAnEntryThatNowHasAnotherSpellingIsRetiredWithoutADeletion(params string[] originals)
    {
        var store = new Store(originals.Select((original, index) => Entry(original, null, Date(10 + index))));
        var state = new CloudFolderSyncState { DeviceId = "win-a", KnownLocalItemIds = [LegacyId("Straße")] };

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        var published = CloudFolderSyncJson.Deserialize<CloudFolderSyncOperation>(File.ReadAllText(Assert.Single(OperationFiles("win-a"))))!;
        Assert.Equal(CloudFolderSyncOperationKind.Upsert, published.Kind);
        Assert.Equal(originals.Length, store.DictionaryEntries.Count);
    }

    [Fact]
    public async Task EntryDeletedBeforeTheUpdateIsStillDeletedOnOtherDevices()
    {
        var other = new Store([Entry("Straße", null, Date(10))]);
        var otherState = new CloudFolderSyncState { DeviceId = "win-b" };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, other, otherState, Entitled, Date(15));
        // The entry was synced under its old ID and removed here before the update.
        var state = new CloudFolderSyncState { DeviceId = "win-a", KnownLocalItemIds = [LegacyId("Straße")] };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, new Store([]), state, Entitled, Date(20));

        await CloudFolderSyncEngine.SyncAsync(_tempDir, other, otherState, Entitled, Date(30));

        Assert.Empty(other.DictionaryEntries);
    }

    [Fact]
    public async Task RegexSyncedUnderTheOldWindowsIdMigratesWithoutADeletion()
    {
        var rule = Entry("Straße\\d+", "#", Date(10)) with { IsRegex = true };
        var legacyId = LegacyId(rule.Original, "dictionary:correction:");
        var synced = CloudFolderSyncOperation.UpsertDictionary(rule, legacyId, "win-a", "synced") with { SchemaVersion = 1 };
        WritePeerOperation(synced, "win-a");
        var store = new Store([rule]);
        var state = new CloudFolderSyncState
        {
            DeviceId = "win-a", KnownLocalItemIds = [legacyId], AppliedOperationIds = ["synced"],
            ExportedItemVersions = new() { [legacyId] = "2023-11-14T22:13:30.000Z" }
        };

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        var published = OperationFiles("win-a").Select(file => CloudFolderSyncJson.Deserialize<CloudFolderSyncOperation>(File.ReadAllText(file))!)
            .Where(operation => operation.OperationId != "synced").ToArray();
        Assert.Equal((2, CloudFolderSyncOperationKind.Upsert), (Assert.Single(published).SchemaVersion, published[0].Kind));
        Assert.Equal(rule, Assert.Single(store.DictionaryEntries));
    }

    [Theory]
    // The order of the files must not decide which entry the ID names.
    [InlineData("a-old", "b-mac")]
    [InlineData("b-old", "a-mac")]
    public async Task DeletionOfAnEntryIsNotRedirectedByAnotherEntrysOldWindowsUpsert(string oldDevice, string mac)
    {
        const UserDataSyncDictionaryEntryType correction = UserDataSyncDictionaryEntryType.Correction;
        var store = new Store([Entry("が", null, Date(10)), Entry("が", "text", Date(10))], [Snippet("が", Date(10))]);
        // Windows 1.3 published が under the ID that か has everywhere. The Mac added か and deleted it again.
        var termId = UserDataSyncIdentity.DictionaryItemId(UserDataSyncDictionaryEntryType.Term, "か");
        var correctionId = UserDataSyncIdentity.DictionaryItemId(correction, "か");
        var snippetId = UserDataSyncIdentity.SnippetItemId("か");
        Assert.Equal(termId, LegacyId("が"));
        CloudFolderSyncOperation[] Upserts(string key, DateTime updatedAt, string device) =>
        [
            CloudFolderSyncOperation.UpsertDictionary(Entry(key, null, updatedAt), termId, device),
            CloudFolderSyncOperation.UpsertDictionary(Entry(key, "text", updatedAt), correctionId, device),
            CloudFolderSyncOperation.UpsertSnippet(Snippet(key, updatedAt), snippetId, device)
        ];
        foreach (var operation in Upserts("が", Date(10), oldDevice)) WritePeerOperation(operation, oldDevice);
        foreach (var operation in Upserts("か", Date(11), mac)) WritePeerOperation(operation, mac);
        foreach (var (collection, id) in new[]
                 {
                     (UserDataSyncCollection.Dictionary, termId), (UserDataSyncCollection.Dictionary, correctionId), (UserDataSyncCollection.Snippets, snippetId)
                 })
            WritePeerOperation(CloudFolderSyncOperation.Delete(collection, id, mac, Date(25)), mac);

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, new CloudFolderSyncState { DeviceId = "win-a" }, Entitled, Date(30));

        Assert.Equal(["が", "が"], store.DictionaryEntries.Select(entry => entry.Original));
        Assert.Equal("が", Assert.Single(store.Snippets).Trigger);
    }

    [Fact]
    public async Task DeletionFromWindows13StillRemovesTheEntryItPublishedUnderThatId()
    {
        // Nothing in the folder says that か exists, so the ID can only stand for the が that carried it, as on the Mac.
        var store = new Store([Entry("が", null, Date(10))]);
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(Entry("が", null, Date(10)), LegacyId("が"), "win-old"), "win-old");
        WritePeerOperation(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, LegacyId("が"), "win-old", Date(25)), "win-old");

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, new CloudFolderSyncState { DeviceId = "win-a" }, Entitled, Date(30));

        Assert.Empty(store.DictionaryEntries);
    }

    [Theory]
    // The state from before "dictionary-v3" versions, in both of its formats.
    [InlineData("Straße", false, "")]
    [InlineData("Straße", false, "dictionary-v2|")]
    [InlineData("Straße\\d+", true, "")]
    [InlineData("Straße\\d+", true, "dictionary-v2|")]
    public async Task CorrectionDeletedBeforeTheUpdateIsPublishedFromTheOldState(string original, bool isRegex, string versionPrefix)
    {
        var correction = Entry(original, "Weg", Date(10)) with { IsRegex = isRegex };
        var kept = Entry("teh", "the", Date(10));
        var legacyId = LegacyId(original, "dictionary:correction:");
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(correction, legacyId, "win-a", "synced") with { SchemaVersion = 1 }, "win-a");
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(kept, ItemId(kept), "win-a", "kept") with { SchemaVersion = 1 }, "win-a");
        var other = new Store([]);
        var otherState = new CloudFolderSyncState { DeviceId = "win-b" };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, other, otherState, Entitled, Date(15));
        Assert.Equal(2, other.DictionaryEntries.Count);

        // The correction was deleted here before the first sync after the update.
        var store = new Store([kept]);
        var state = new CloudFolderSyncState
        {
            DeviceId = "win-a", KnownLocalItemIds = [legacyId, ItemId(kept)], AppliedOperationIds = ["synced", "kept"],
            ExportedItemVersions = new()
            {
                [legacyId] = versionPrefix + "2023-11-14T22:13:30.000Z", [ItemId(kept)] = versionPrefix + "2023-11-14T22:13:30.000Z"
            }
        };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));
        await CloudFolderSyncEngine.SyncAsync(_tempDir, other, otherState, Entitled, Date(30));

        Assert.Equal("teh", Assert.Single(store.DictionaryEntries).Original);
        Assert.Equal("teh", Assert.Single(other.DictionaryEntries).Original);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntriesSyncedUnderTwoOldWindowsIdsThatNowShareOneAreNotDeleted(bool snippets)
    {
        // Straße was synced as "straße" and the newer STRASSE as "strasse", which both have now.
        var store = snippets ? new Store([], [Snippet("Straße", Date(10)), Snippet("STRASSE", Date(11))])
            : new Store([Entry("Straße", null, Date(10)), Entry("STRASSE", null, Date(11))]);
        var prefix = snippets ? "snippet:" : "dictionary:term:";
        var (oldId, sharedId) = (LegacyId("Straße", prefix), LegacyId("STRASSE", prefix));
        CloudFolderSyncOperation Synced(string key, string id, DateTime updatedAt) => snippets
            ? CloudFolderSyncOperation.UpsertSnippet(Snippet(key, updatedAt), id, "win-a", key)
            : CloudFolderSyncOperation.UpsertDictionary(Entry(key, null, updatedAt), id, "win-a", key);
        WritePeerOperation(Synced("Straße", oldId, Date(10)), "win-a");
        WritePeerOperation(Synced("STRASSE", sharedId, Date(11)), "win-a");
        var version = snippets ? "" : "dictionary-v3|";
        var state = new CloudFolderSyncState
        {
            DeviceId = "win-a", KnownLocalItemIds = [oldId, sharedId], AppliedOperationIds = ["Straße", "STRASSE"],
            ExportedItemVersions = new() { [oldId] = version + "2023-11-14T22:13:30.000Z", [sharedId] = version + "2023-11-14T22:13:31.000Z" }
        };

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(40));

        Assert.All(OperationFiles("win-a"), file =>
            Assert.Equal(CloudFolderSyncOperationKind.Upsert, CloudFolderSyncJson.Deserialize<CloudFolderSyncOperation>(File.ReadAllText(file))!.Kind));
        Assert.Equal(2, store.DictionaryEntries.Count + store.Snippets.Count);
        Assert.Equal([sharedId], state.KnownLocalItemIds);
    }

    [Fact]
    public async Task OldWindowsIdThatIsAnotherEntrysIdDoesNotDeleteThisEntry()
    {
        // が had the ID of か on Windows 1.3. A deletion of か must not remove が.
        var store = new Store([Entry("が", null, Date(10))]);
        var state = new CloudFolderSyncState { DeviceId = "win-a" };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        WritePeerOperation(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary,
            UserDataSyncIdentity.DictionaryItemId(UserDataSyncDictionaryEntryType.Term, "か"), "mac", Date(25)), "mac");
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        Assert.Equal("が", Assert.Single(store.DictionaryEntries).Original);
    }

    [Theory]
    // On Windows 1.3 the first entry had the ID that the second one has on both platforms.
    [InlineData("ば", "は", false)]
    [InlineData("が", "か", true)]
    public async Task DeletingAnEntryWhoseIdWasAnotherEntrysOldWindowsIdIsPublished(string kept, string deleted, bool snippets)
    {
        var store = Catalog(snippets, (kept, Date(10)), (deleted, Date(11)));
        var state = new CloudFolderSyncState { DeviceId = Own };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        Remove(store, deleted);
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        Assert.Equal(Id(deleted, snippets), Assert.Single(OwnDeletions()).ItemId);
        Assert.Equal([kept], Keys(store));
        Assert.Equal([kept], await KeysOnANewDevice());
        Assert.Equal(0, (await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(40))).OperationsWritten);
    }

    [Fact]
    public async Task DeletingAnEntryReceivedFromTheMacIsPublishedWhileItsVoicedFormExists()
    {
        foreach (var (original, seconds) in new[] { ("ば", 10), ("は", 11) })
            WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(Entry(original, null, Date(seconds)), Id(original), "mac"), "mac");
        var store = new Store([]);
        var state = new CloudFolderSyncState { DeviceId = Own };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        Remove(store, "は");
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        Assert.Equal(Id("は"), Assert.Single(OwnDeletions()).ItemId);
        Assert.Equal(["ば"], Keys(store));
    }

    [Theory]
    // The local time has more precision than the folder, where it is rounded up.
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacingAnEntryWithItsVoicedFormPublishesTheDeletion(bool receivedFromTheMac)
    {
        var time = Date(10).AddTicks(7_000);
        var store = new Store([Entry("は", null, time)]);
        var state = new CloudFolderSyncState { DeviceId = Own };
        if (receivedFromTheMac)
        {
            WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(store.DictionaryEntries[0], Id("は"), "mac", "received"), "mac");
            state.AppliedOperationIds = ["received"];
            state.KnownLocalItemIds = [Id("は")];
            state.ExportedItemVersions = new() { [Id("は")] = "dictionary-v3|2023-11-14T22:13:30.000Z" };
        }
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        store.DictionaryEntries[0] = Entry("ば", null, Date(25));
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        Assert.Equal(Id("は"), Assert.Single(OwnDeletions()).ItemId);
        Assert.Equal(["ば"], Keys(store));
        Assert.Equal(["ば"], await KeysOnANewDevice());
    }

    [Fact]
    public async Task AccentedAndPlainLatinSpellingsAreOneItemAndDeletingOneSpellingDeletesNothingElsewhere()
    {
        // The Mac folds Latin diacritics, so é and e share an ID there and here.
        Assert.Equal(Id("e"), Id("é"));
        var store = Catalog(snippets: false, ("é", Date(10)), ("e", Date(11)));
        var state = new CloudFolderSyncState { DeviceId = Own };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        Remove(store, "e");
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));
        Assert.Empty(OwnDeletions());

        Remove(store, "é");
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(40));
        Assert.Equal(Id("e"), Assert.Single(OwnDeletions()).ItemId);
        Assert.Empty(await KeysOnANewDevice());
    }

    [Theory]
    [InlineData("ば", "は", false)]
    [InlineData("が", "か", true)]
    public async Task UpdateDoesNotDeleteTheMacsEntryUnderTheOldIdOfALocalEntry(string local, string onTheMac, bool snippets)
    {
        // Windows 1.3 saw both as one item and kept its newer spelling; the Mac kept both.
        var store = Catalog(snippets, (local, Date(11)));
        var state = StateOfWindows13(store, local, snippets, Date(11));
        WritePeerOperation(Upsert(onTheMac, onTheMac, snippets, Date(10), "mac", "mac-entry"), "mac");
        state.AppliedOperationIds.Add("mac-entry");

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(40));

        Assert.Empty(OwnDeletions());
        Assert.Contains(local, Keys(store));
        Assert.Equal(new[] { local, onTheMac }.Order(StringComparer.Ordinal), await KeysOnANewDevice());
    }

    [Theory]
    [InlineData("ば", "は", false)]
    [InlineData("が", "か", true)]
    public async Task EntryDeletedAroundTheUpdateIsPublishedAndItsVoicedFormStays(string kept, string deleted, bool snippets)
    {
        // Windows 1.3 published both under one ID, the plain one last. It was deleted before the first sync after the update.
        var store = Catalog(snippets, (kept, Date(10)));
        var state = StateOfWindows13(store, kept, snippets, Date(10));
        WriteOwn(Upsert(deleted, deleted, snippets, Date(11), Own, "own-entry"));
        state.AppliedOperationIds.Add("own-entry");
        state.ExportedItemVersions = new() { [Id(deleted, snippets)] = (snippets ? "" : "dictionary-v3|") + "2023-11-14T22:13:31.000Z" };

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        Assert.Equal(Id(deleted, snippets), Assert.Single(OwnDeletions()).ItemId);
        // The old upsert carries the deleted entry's ID for the one that stays. The deletion must not follow it.
        Assert.Equal([kept], Keys(store));
        Assert.Equal([kept], await KeysOnANewDevice());
    }

    [Fact]
    public async Task DeletionWaitsUntilTheFolderShowsWhichEntryItsIdNames()
    {
        var store = Catalog(snippets: false, ("ば", Date(10)), ("は", Date(11)));
        var state = new CloudFolderSyncState { DeviceId = Own };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));
        var file = OperationFiles(Own).Single(path => Read(path).ItemId == Id("は"));
        var content = File.ReadAllText(file);
        File.WriteAllText(file, "{");

        // Without the upsert of は, a Mac could take its ID for the old one of ば.
        Remove(store, "は");
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));
        Assert.All(OperationFiles(Own).Where(path => path != file), path => Assert.Equal(CloudFolderSyncOperationKind.Upsert, Read(path).Kind));

        File.WriteAllText(file, content);
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(40));
        Assert.Equal(Id("は"), Assert.Single(OwnDeletions()).ItemId);
        Assert.Equal(["ば"], Keys(store));
    }

    [Fact]
    public async Task DeletedUpsertStaysWhileItsIdIsAlsoAnotherEntrysOldId()
    {
        WriteOwn(Upsert("は", "は", snippets: false, Date(10), Own, "plain"));
        WriteOwn(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, Id("は"), Own, Date(20), "delete"));
        WritePeerOperation(Upsert("ば", "ば", snippets: false, Date(10), "peer", "voiced"), "peer");

        // Without the upsert, a new Mac would apply the deletion to ば.
        Assert.Equal(["ば"], Keys(await SyncEmptyDevice(MuchLater)));
        Assert.Equal(["delete", "plain"], OwnOperationIds());

        File.Delete(Assert.Single(OperationFiles("peer")));
        await SyncEmptyDevice(MuchLater);
        Assert.Equal(["delete"], OwnOperationIds());
    }

    [Theory]
    [InlineData(4_999, "2023-11-14T22:13:20.000Z")]
    [InlineData(5_000, "2023-11-14T22:13:20.001Z")]
    [InlineData(9_999_999, "2023-11-14T22:13:21.000Z")]
    public void TimesAreWrittenRoundedToTheNearestMillisecond(long ticks, string expected) =>
        Assert.Equal($"\"{expected}\"", CloudFolderSyncJson.Serialize(Date(0).AddTicks(ticks)));

    [Theory]
    [InlineData("2023-11-14T22:13:20Z", 0)]
    [InlineData("2023-11-14T22:13:20.1Z", 100)]
    [InlineData("2023-11-14T22:13:20.123456789012Z", 123)]
    [InlineData("2023-11-14T22:13:20.999999Z", 999)]
    [InlineData("2023-11-15T00:13:20.9999+02:00", 999)]
    public void TimesAreReadToTheMillisecond(string text, int milliseconds) =>
        Assert.Equal(Date(0).AddMilliseconds(milliseconds), CloudFolderSyncJson.Deserialize<DateTime>($"\"{text}\""));

    [Theory]
    [InlineData("2023-11-14")]
    [InlineData("2023-11-14T22:13:20")]
    [InlineData("14.11.2023 22:13:20")]
    public void TimesOutsideRfc3339AreRejected(string text) =>
        Assert.Throws<JsonException>(() => CloudFolderSyncJson.Deserialize<DateTime>($"\"{text}\""));

    [Theory]
    // The local edit has more precision than the folder: 0.4 ms after the peer's time it is the same millisecond.
    [InlineData("a", "b", "peer")]
    [InlineData("b", "a", "local")]
    public async Task EditsInTheSameMillisecondAreATie(string localDevice, string remoteDevice, string expected)
    {
        var store = new Store([Entry("teh", "local", Date(10).AddTicks(4_000))]);
        var state = new CloudFolderSyncState { DeviceId = localDevice };
        var remote = Entry("teh", "peer", Date(10));
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(remote, ItemId(remote), remoteDevice), remoteDevice);

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        Assert.Equal(expected, Assert.Single(store.DictionaryEntries).Replacement);
    }

    [Fact]
    public async Task ItemSyncedByAnEarlierVersionIsNotPublishedAgainForItsRoundedTime()
    {
        var store = new Store([Entry("TypeWhisper", null, Date(10).AddTicks(7_000))]);
        var itemId = ItemId(store.DictionaryEntries[0]);
        var state = new CloudFolderSyncState
        {
            DeviceId = "win-a", KnownLocalItemIds = [itemId], ExportedItemVersions = new() { [itemId] = "dictionary-v3|2023-11-14T22:13:30.000Z" }
        };

        Assert.Equal(0, (await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20))).OperationsWritten);
    }

    [Theory]
    [InlineData(86_400_000, false)]
    [InlineData(86_400_001, true)]
    public async Task LocalItemDatedMoreThanADayAheadLosesAgainstAnyOperation(int millisecondsAhead, bool remoteWins)
    {
        var now = Date(1_000);
        var store = new Store([Entry("teh", "local", now.AddMilliseconds(millisecondsAhead))]);
        var remote = Entry("teh", "peer", Date(10));
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(remote, ItemId(remote), "peer"), "peer");

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, new CloudFolderSyncState { DeviceId = "win-a" }, Entitled, now);

        // Within the limit the local item wins, although its own operation is held back in the folder for as long.
        Assert.Equal(remoteWins ? "peer" : "local", Assert.Single(store.DictionaryEntries).Replacement);
    }

    [Theory]
    [InlineData("term", null, false, null)]
    [InlineData("term", "null", true, null)]
    [InlineData("term", "0.65", true, 0.65f)]
    [InlineData("term", "-1", true, 0f)]
    [InlineData("term", "1.5", true, 1f)]
    [InlineData("term", "1e999", true, null)]
    [InlineData("correction", "0.65", true, null)]
    [InlineData("correction", "\"text\"", true, null)]
    public void SimilarityIsReadForTermsOnly(string entryType, string? json, bool present, float? expected)
    {
        var entry = CloudFolderSyncJson.Deserialize<UserDataSyncDictionaryEntry>($$"""
            {"entryType":"{{entryType}}","original":"word","replacement":"text","caseSensitive":false,"isEnabled":true,
             "createdAt":"2023-11-14T22:13:21.000Z","updatedAt":"2023-11-14T22:13:30.000Z"{{(json is null ? "" : ",\"ctcMinSimilarity\":" + json)}}}
            """)!;

        Assert.Equal(present, entry.IsCtcMinSimilarityFieldPresent);
        Assert.Equal(expected, entry.CtcMinSimilarity);
    }

    [Fact]
    public void EachEntryTypeWritesOnlyItsOwnFields()
    {
        var term = CloudFolderSyncJson.Serialize(Entry("word", null, Date(10)) with { IsRegex = true });
        Assert.DoesNotContain("isRegex", term);
        Assert.Contains("\"ctcMinSimilarity\": null", term);

        var correction = CloudFolderSyncJson.Serialize(Entry("teh", "the", Date(10)) with { CtcMinSimilarity = 0.65f });
        Assert.Contains("\"isRegex\": false", correction);
        Assert.DoesNotContain("ctcMinSimilarity", correction);
    }

    [Theory]
    [InlineData(null, 0.65f)]
    [InlineData("null", null)]
    [InlineData("0.5", 0.5f)]
    public async Task MissingSimilarityKeepsTheLocalValue(string? json, float? expected)
    {
        var local = Entry("word", null, Date(10)) with { CtcMinSimilarity = 0.65f };
        var store = new Store([local]);
        var state = new CloudFolderSyncState { DeviceId = "win-a" };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));
        var remote = local with
        {
            IsEnabled = false, UpdatedAt = Date(25), IsCtcMinSimilarityFieldPresent = json is not null,
            CtcMinSimilarity = json is null or "null" ? null : 0.5f
        };
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(remote, ItemId(remote), "peer"), "peer");

        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        var synced = Assert.Single(store.DictionaryEntries);
        Assert.False(synced.IsEnabled);
        Assert.Equal(expected, synced.CtcMinSimilarity);
        // The kept value goes out once, so the sender learns it.
        Assert.Equal(json is null ? 1 : 0, (await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(40))).OperationsWritten);
        Assert.Equal(0, (await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(50))).OperationsWritten);
    }

    [Fact]
    public void StatedSimilarityWinsInTheSameMillisecond()
    {
        var entry = Entry("word", null, Date(10));
        var winner = Assert.Single(CloudFolderSyncEngine.WinningOperations(
        [
            CloudFolderSyncOperation.UpsertDictionary(entry, ItemId(entry), "a"),
            CloudFolderSyncOperation.UpsertDictionary(entry with { IsCtcMinSimilarityFieldPresent = false }, ItemId(entry), "b")
        ]).Values);
        Assert.Equal("a", winner.DeviceId);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task OwnSupersededUpsertIsRemovedOnceOlderThanNinetyDays(int millisecondsPast, bool kept)
    {
        var old = Entry("word", null, Date(10));
        WriteOwn(CloudFolderSyncOperation.UpsertDictionary(old, ItemId(old), Own, "old"));
        var newer = old with { UpdatedAt = Date(20) };
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(newer, ItemId(newer), "peer", "new"), "peer");

        await SyncEmptyDevice(Date(10).AddDays(90).AddMilliseconds(millisecondsPast));

        Assert.Equal(kept ? ["old"] : [], OwnOperationIds());
        // Operations of other devices are never removed.
        Assert.Single(OperationFiles("peer"));
    }

    [Fact]
    public async Task OwnWinningUpsertStays()
    {
        var entry = Entry("word", null, Date(20));
        WriteOwn(CloudFolderSyncOperation.UpsertDictionary(entry, ItemId(entry), Own, "winner"));
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(entry with { UpdatedAt = Date(10) }, ItemId(entry), "peer"), "peer");

        await SyncEmptyDevice(MuchLater);

        Assert.Equal(["winner"], OwnOperationIds());
    }

    [Fact]
    public async Task OwnWinningDeletionStaysEvenIfNothingElseIsLeftOfItsItem()
    {
        var entry = Entry("word", null, Date(10));
        WriteOwn(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, ItemId(entry), Own, Date(20), "delete"));
        var upsert = CloudFolderSyncOperation.UpsertDictionary(entry, ItemId(entry), "peer", "upsert");
        WritePeerOperation(upsert, "peer");

        await SyncEmptyDevice(MuchLater);
        Assert.Equal(["delete"], OwnOperationIds());

        // A device that was off since then still has the entry.
        File.Delete(Assert.Single(OperationFiles("peer")));
        await SyncEmptyDevice(MuchLater);
        Assert.Equal(["delete"], OwnOperationIds());
    }

    [Fact]
    public async Task OwnDeletionGoesOnceANewerChangeSupersedesIt()
    {
        var entry = Entry("word", null, Date(30));
        WriteOwn(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, ItemId(entry), Own, Date(20), "delete"));
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(entry, ItemId(entry), "peer", "upsert"), "peer");

        await SyncEmptyDevice(Date(20).AddDays(90));
        Assert.Equal(["delete"], OwnOperationIds());
        await SyncEmptyDevice(MuchLater);
        Assert.Empty(OwnOperationIds());
    }

    [Fact]
    public async Task OwnUpsertGoesAndTheDeletionThatOutweighsItStays()
    {
        var entry = Entry("word", null, Date(10));
        WriteOwn(CloudFolderSyncOperation.UpsertDictionary(entry, ItemId(entry), Own, "upsert"));
        WriteOwn(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, ItemId(entry), Own, Date(20), "delete"));

        await SyncEmptyDevice(MuchLater);
        await SyncEmptyDevice(MuchLater);
        Assert.Equal(["delete"], OwnOperationIds());
    }

    [Fact]
    public async Task OperationHeldBackForItsDateSupersedesNothing()
    {
        var entry = Entry("word", null, Date(10));
        WriteOwn(CloudFolderSyncOperation.UpsertDictionary(entry, ItemId(entry), Own, "current"));
        WritePeerOperation(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, ItemId(entry), "peer", MuchLater.AddMinutes(6)), "peer");

        await SyncEmptyDevice(MuchLater);

        Assert.Equal(["current"], OwnOperationIds());
    }

    [Fact]
    public async Task NothingIsRemovedWhileAFileCannotBeRead()
    {
        var entry = Entry("word", null, Date(10));
        WriteOwn(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, ItemId(entry), Own, Date(20), "delete"));
        var folder = Path.Join(CloudFolderSyncEngine.PackagePath(_tempDir), "ops", "peer");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Join(folder, "partial.json"), "{");

        await SyncEmptyDevice(MuchLater);

        Assert.Equal(["delete"], OwnOperationIds());
    }

    [Fact]
    public async Task OwnVersionOneCorrectionsAlwaysStay()
    {
        var literal = Entry(@"\d", "literal", Date(20));
        WriteOwn(CloudFolderSyncOperation.UpsertDictionary(literal, ItemId(literal), Own, "literal"));
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(literal with { UpdatedAt = Date(30) }, ItemId(literal), "peer", "newer"), "peer");
        var regex = literal with { IsRegex = true, UpdatedAt = Date(10) };
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(regex, ItemId(literal), "peer", "regex") with { SchemaVersion = 1 }, "peer");

        await SyncEmptyDevice(MuchLater);
        Assert.Equal(["literal"], OwnOperationIds());

        // Devices from before regex support look them up when they upgrade, also without the regex it hides.
        File.Delete(OperationFiles("peer").Single(file => file.EndsWith("regex.json", StringComparison.Ordinal)));
        await SyncEmptyDevice(MuchLater);
        Assert.Equal(["literal"], OwnOperationIds());
    }

    [Fact]
    public async Task LegacyRegexReplacedInVersionTwoStaysWhileItHidesAnOlderLiteral()
    {
        var regex = Entry(@"\d", "regex", Date(20)) with { IsRegex = true };
        var foldedId = UserDataSyncIdentity.DictionaryItemId(regex.EntryType, regex.Original);
        WriteOwn(CloudFolderSyncOperation.UpsertDictionary(regex, foldedId, Own, "legacy-regex") with { SchemaVersion = 1 });
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(regex with { UpdatedAt = Date(30) }, ItemId(regex), "peer", "regex"), "peer");
        WritePeerOperation(CloudFolderSyncOperation.UpsertDictionary(regex with { IsRegex = false, UpdatedAt = Date(10) }, foldedId, "peer", "literal"), "peer");

        await SyncEmptyDevice(MuchLater);
        Assert.Equal(["legacy-regex"], OwnOperationIds());
        Assert.True(Assert.Single((await SyncEmptyDevice(MuchLater)).DictionaryEntries).IsRegex);
    }

    [Theory]
    [InlineData("snippet:Straße")]
    [InlineData("snippet:c3RyYcOfZQ")]
    public async Task UpsertStaysWhileADeletionNeedsItToFindItsEntry(string legacyId)
    {
        var snippet = Snippet("Straße", Date(20));
        WriteOwn(CloudFolderSyncOperation.UpsertSnippet(snippet, legacyId, Own, "upsert"));
        WritePeerOperation(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Snippets, legacyId, "peer", Date(30), "delete"), "peer");
        // Without the alias from the upsert above, this older copy would come back.
        WritePeerOperation(CloudFolderSyncOperation.UpsertSnippet(snippet with { UpdatedAt = Date(10) },
            UserDataSyncIdentity.SnippetItemId("Straße"), "peer", "older"), "peer");

        Assert.Empty((await SyncEmptyDevice(MuchLater)).Snippets);
        Assert.Equal(["upsert"], OwnOperationIds());

        File.Delete(OperationFiles("peer").Single(file => file.EndsWith("delete.json", StringComparison.Ordinal)));
        WritePeerOperation(CloudFolderSyncOperation.UpsertSnippet(snippet with { UpdatedAt = Date(40) },
            UserDataSyncIdentity.SnippetItemId("Straße"), "peer", "newer"), "peer");
        await SyncEmptyDevice(MuchLater);
        Assert.Empty(OwnOperationIds());
    }

    private const string Own = "win-a";
    private static readonly DateTime MuchLater = Date(0).AddDays(200);

    // Reads the folder as this device would after losing its local state, so every operation is looked at again.
    private async Task<Store> SyncEmptyDevice(DateTime now)
    {
        var store = new Store([]);
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, new CloudFolderSyncState { DeviceId = Own }, Entitled, now);
        return store;
    }

    private void WriteOwn(CloudFolderSyncOperation operation) => WritePeerOperation(operation, Own);

    private string[] OwnOperationIds() => OperationFiles(Own).Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToArray()!;

    // The ID Windows 1.3 derived: lowercased and with every nonspacing mark removed.
    private static string LegacyId(string original, string prefix = "dictionary:term:")
    {
        var decomposed = original.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var key = string.Concat(decomposed.Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark))
            .Normalize(NormalizationForm.FormC);
        return prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(key)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static string Id(string key, bool snippets = false) => snippets
        ? UserDataSyncIdentity.SnippetItemId(key) : UserDataSyncIdentity.DictionaryItemId(UserDataSyncDictionaryEntryType.Term, key);

    private static Store Catalog(bool snippets, params (string Key, DateTime UpdatedAt)[] items) => snippets
        ? new([], items.Select(item => Snippet(item.Key, item.UpdatedAt)))
        : new(items.Select(item => Entry(item.Key, null, item.UpdatedAt)));

    private static CloudFolderSyncOperation Upsert(string key, string idKey, bool snippets, DateTime updatedAt, string device, string operationId) => snippets
        ? CloudFolderSyncOperation.UpsertSnippet(Snippet(key, updatedAt), Id(idKey, snippets), device, operationId)
        : CloudFolderSyncOperation.UpsertDictionary(Entry(key, null, updatedAt), Id(idKey, snippets), device, operationId);

    // The folder and state after Windows 1.3 synced this entry under the ID without its nonspacing marks.
    private CloudFolderSyncState StateOfWindows13(Store store, string key, bool snippets, DateTime updatedAt)
    {
        var legacy = LegacyId(key, snippets ? "snippet:" : "dictionary:term:");
        Assert.NotEqual(Id(key, snippets), legacy);
        WriteOwn(Upsert(key, key, snippets, updatedAt, Own, "legacy") with { ItemId = legacy });
        Assert.Equal([key], Keys(store));
        return new CloudFolderSyncState
        {
            DeviceId = Own, KnownLocalItemIds = [legacy], AppliedOperationIds = ["legacy"],
            ExportedItemVersions = new() { [legacy] = (snippets ? "" : "dictionary-v3|") + updatedAt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) }
        };
    }

    private static void Remove(Store store, string key)
    {
        store.DictionaryEntries.RemoveAll(entry => entry.Original == key);
        store.Snippets.RemoveAll(snippet => snippet.Trigger == key);
    }

    private static string[] Keys(Store store) => store.DictionaryEntries.Select(entry => entry.Original)
        .Concat(store.Snippets.Select(snippet => snippet.Trigger)).Order(StringComparer.Ordinal).ToArray();

    private async Task<string[]> KeysOnANewDevice()
    {
        var store = new Store([]);
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, new CloudFolderSyncState { DeviceId = "new" }, Entitled, Date(50));
        return Keys(store);
    }

    private static CloudFolderSyncOperation Read(string file) => CloudFolderSyncJson.Deserialize<CloudFolderSyncOperation>(File.ReadAllText(file))!;

    private CloudFolderSyncOperation[] OwnDeletions() =>
        OperationFiles(Own).Select(Read).Where(operation => operation.Kind == CloudFolderSyncOperationKind.Delete).ToArray();

    private static string ItemId(UserDataSyncDictionaryEntry entry) =>
        UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, entry.IsRegex);

    private static UserDataSyncDictionaryEntry Entry(string original, string? replacement, DateTime updatedAt) =>
        new(replacement is null ? UserDataSyncDictionaryEntryType.Term : UserDataSyncDictionaryEntryType.Correction,
            original, replacement, CaseSensitive: false, IsEnabled: true, CreatedAt: Date(1), updatedAt, DictionaryEntrySource.Manual);

    private static UserDataSyncSnippet Snippet(string trigger, DateTime updatedAt) =>
        new(trigger, "text", CaseSensitive: false, IsEnabled: true, Tags: [], CreatedAt: Date(1), updatedAt);

    private static DateTime Date(double seconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000 + (long)(seconds * 1000)).UtcDateTime;

    private static string Text(string hex) =>
        string.Concat(hex.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(scalar => char.ConvertFromUtf32(int.Parse(scalar, NumberStyles.HexNumber))));

    private static string Hex(string text) =>
        text.Length == 0 ? "EMPTY" : string.Join(' ', text.EnumerateRunes().Select(rune => rune.Value.ToString("X", CultureInfo.InvariantCulture)));

    private IReadOnlyList<string> OperationFiles(string deviceId)
    {
        var directory = Path.Combine(CloudFolderSyncEngine.PackagePath(_tempDir), "ops", deviceId);
        return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.json") : [];
    }

    private void WritePeerOperation(CloudFolderSyncOperation operation, string device)
    {
        var folder = Path.Join(CloudFolderSyncEngine.PackagePath(_tempDir), "ops", device);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Join(folder, operation.OperationId + ".json"), CloudFolderSyncJson.Serialize(operation));
    }

    private sealed class Store(IEnumerable<UserDataSyncDictionaryEntry> entries, IEnumerable<UserDataSyncSnippet>? snippets = null) : IUserDataSyncStore
    {
        public List<UserDataSyncDictionaryEntry> DictionaryEntries { get; } = entries.ToList();
        public List<UserDataSyncSnippet> Snippets { get; } = snippets?.ToList() ?? [];

        public UserDataSyncSnapshot Snapshot() => new(DictionaryEntries, Snippets);

        public void Apply(IReadOnlyList<UserDataSyncMutation> mutations)
        {
            foreach (var mutation in mutations)
            {
                switch (mutation)
                {
                    case UserDataSyncMutation.UpsertDictionary upsert:
                        var similarity = DictionaryEntries.Find(entry => ItemId(entry) == ItemId(upsert.Entry))?.CtcMinSimilarity;
                        DictionaryEntries.RemoveAll(entry => ItemId(entry) == ItemId(upsert.Entry));
                        DictionaryEntries.Add(upsert.Entry with
                        {
                            IsRegexFieldPresent = true, IsCtcMinSimilarityFieldPresent = true,
                            CtcMinSimilarity = upsert.Entry.StoredCtcMinSimilarity(similarity)
                        });
                        break;
                    case UserDataSyncMutation.UpsertSnippet upsert:
                        Snippets.RemoveAll(snippet => UserDataSyncIdentity.SnippetItemId(snippet.Trigger) == UserDataSyncIdentity.SnippetItemId(upsert.Snippet.Trigger));
                        Snippets.Add(upsert.Snippet);
                        break;
                    case UserDataSyncMutation.DeleteDictionary delete:
                        DictionaryEntries.RemoveAll(entry => ItemId(entry) == delete.ItemId);
                        break;
                    case UserDataSyncMutation.DeleteSnippet delete:
                        Snippets.RemoveAll(snippet => UserDataSyncIdentity.SnippetItemId(snippet.Trigger) == delete.ItemId);
                        break;
                }
            }
        }

        public Guid ObserveLocalChanges(Action handler) => Guid.NewGuid();
        public void RemoveLocalChangeObserver(Guid id) { }
    }
}
