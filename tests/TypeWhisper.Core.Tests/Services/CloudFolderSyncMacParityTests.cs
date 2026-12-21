using System.Globalization;
using System.Text;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Sync identities and conflict order that must match the Mac app (#836, #837).</summary>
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

    [Fact]
    public async Task DeletionFromADeviceThatStillUsesTheOldWindowsIdRemovesTheEntry()
    {
        var store = new Store([Entry("Straße", null, Date(10))]);
        var state = new CloudFolderSyncState { DeviceId = "win-a" };
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(20));

        WritePeerOperation(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, LegacyId("Straße"), "win-old", Date(25)), "win-old");
        await CloudFolderSyncEngine.SyncAsync(_tempDir, store, state, Entitled, Date(30));

        Assert.Empty(store.DictionaryEntries);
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

    // The ID Windows 1.3 derived: lowercased and with every nonspacing mark removed.
    private static string LegacyId(string original)
    {
        var decomposed = original.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var key = string.Concat(decomposed.Where(ch => CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark))
            .Normalize(NormalizationForm.FormC);
        return "dictionary:term:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(key)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static string ItemId(UserDataSyncDictionaryEntry entry) =>
        UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, entry.IsRegex);

    private static UserDataSyncDictionaryEntry Entry(string original, string? replacement, DateTime updatedAt) =>
        new(replacement is null ? UserDataSyncDictionaryEntryType.Term : UserDataSyncDictionaryEntryType.Correction,
            original, replacement, CaseSensitive: false, IsEnabled: true, CreatedAt: Date(1), updatedAt, DictionaryEntrySource.Manual);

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

    private sealed class Store(IEnumerable<UserDataSyncDictionaryEntry> entries) : IUserDataSyncStore
    {
        public List<UserDataSyncDictionaryEntry> DictionaryEntries { get; } = entries.ToList();

        public UserDataSyncSnapshot Snapshot() => new(DictionaryEntries, []);

        public void Apply(IReadOnlyList<UserDataSyncMutation> mutations)
        {
            foreach (var mutation in mutations)
            {
                switch (mutation)
                {
                    case UserDataSyncMutation.UpsertDictionary upsert:
                        DictionaryEntries.RemoveAll(entry => ItemId(entry) == ItemId(upsert.Entry));
                        DictionaryEntries.Add(upsert.Entry with { IsRegexFieldPresent = true });
                        break;
                    case UserDataSyncMutation.DeleteDictionary delete:
                        DictionaryEntries.RemoveAll(entry => ItemId(entry) == delete.ItemId);
                        break;
                }
            }
        }

        public Guid ObserveLocalChanges(Action handler) => Guid.NewGuid();
        public void RemoveLocalChangeObserver(Guid id) { }
    }
}
