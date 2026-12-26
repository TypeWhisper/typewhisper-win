using System.Text.Json;
using System.Text.Json.Nodes;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;
using Xunit;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>PCs with real profiles that move between sync folders which other devices keep using.</summary>
public sealed partial class CloudFolderChangeTests : IDisposable
{
    private static readonly DateTime Start = new DateTime(DateTime.UtcNow.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddYears(-1);
    private readonly string _root = Path.Join(Path.GetTempPath(), "typewhisper-folder-change-" + Guid.NewGuid().ToString("N"));
    private string A => Path.Join(_root, "a");
    private string B => Path.Join(_root, "b");

    public CloudFolderChangeTests() { Directory.CreateDirectory(A); Directory.CreateDirectory(B); }
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string[] OperationFiles(string folder) =>
        Directory.Exists(Path.Join(folder, "typewhisper-sync", "ops")) ? Directory.GetFiles(Path.Join(folder, "typewhisper-sync", "ops"), "*.json", SearchOption.AllDirectories) : [];

    // The text that counts on every device: the latest date, then the larger device id.
    private static JsonObject WinningText(string folder, string id) => OperationFiles(folder)
        .Select(file => JsonNode.Parse(File.ReadAllText(file))!.AsObject())
        .Where(file => file["historyComponent"]?.GetValue<string>() == "content" && file["itemId"]!.GetValue<string>() == "history:" + id)
        .OrderBy(file => DateTime.Parse(file["updatedAt"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind))
        .ThenBy(file => file["deviceId"]!.GetValue<string>(), StringComparer.Ordinal).Last();

    // A Mac writes more about its entry than Windows keeps.
    private static string SendFromMac(string folder, string id, string transport, int minute = 5)
    {
        var at = Start.AddMinutes(minute).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        var directory = Path.Join(folder, "typewhisper-sync", "ops", transport);
        Directory.CreateDirectory(directory);
        var operation = Guid.NewGuid().ToString().ToUpperInvariant();
        File.WriteAllText(Path.Join(directory, $"1790000000000-{operation}.json"), $$$"""
            {"schemaVersion":1,"operationId":"{{{operation}}}","deviceId":"{{{transport}}}","collection":"history","itemId":"history:{{{id}}}","kind":"upsert",
            "updatedAt":"{{{at}}}","historyPayloadVersion":1,"historyGeneration":"history-v1","historyComponent":"content","historyContent":{
            "recordID":"{{{id.ToUpperInvariant()}}}","createdAt":"{{{at}}}","updatedAt":"{{{at}}}","originDeviceID":"mac-history","originPlatform":"macOS","source":"mac",
            "processingState":"ready","rawTranscript":"from the mac","finalText":"from the mac","renderedDocument":"from the mac","structuredDocument":{"blocks":[1]},
            "durationSeconds":3,"engineDisplayName":"engine"}}
            """);
        return id;
    }

    [Fact]
    public async Task ANewFolderGetsTheWholeHistoryWithDatesOriginsAndAudio()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var own = one.Dictate("own", 1);
        var received = two.Dictate("received", 2);
        var mac = SendFromMac(A, Guid.NewGuid().ToString(), "mac");
        await PassAsync(one, two, one);
        Assert.Equal("from the mac, own, received", one.Texts);

        await one.ChooseAsync(B);
        await one.PassAsync();
        var three = await StartAsync("three", B);
        await three.PassAsync();

        Assert.Equal(one.Texts, three.Texts);
        foreach (var id in new[] { own, received, mac })
        {
            var (expected, actual) = (one[id], three[id]);
            Assert.Equal((expected.Timestamp, expected.OriginPlatform ?? "Windows", expected.InboxState), (actual.Timestamp, actual.OriginPlatform, actual.InboxState));
            Assert.Equal(expected.OriginDeviceId ?? one.Entries.State.HistoryDeviceId, actual.OriginDeviceId);
        }
        Assert.Equal(two.Entries.State.HistoryDeviceId, three[received].OriginDeviceId);
        Assert.Equal(one.Audio(own), three.Audio(own));
        Assert.Equal(two.Audio(received), three.Audio(received));
        await AssertQuietAsync(B, one, three);
    }

    [Fact]
    public async Task GoingBackSendsOnlyWhatTheOldFolderDoesNotHave()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var shared = one.Dictate("shared", 1);
        two.Dictate("from two", 2);
        await PassAsync(one, two, one);
        await one.ChooseAsync(B);
        await one.PassAsync();
        one.Dictate("made in b", 3);
        await one.PassAsync();
        two.Edit(shared, "edited meanwhile", 60);
        await two.PassAsync();
        var before = OperationFiles(A);

        await one.ChooseAsync(A);
        await one.PassAsync();

        Assert.Equal("edited meanwhile, from two, made in b", one.Texts);
        // Its text, Inbox state and audio; everything else is there already.
        Assert.Equal(3, OperationFiles(A).Except(before).Count(file => File.ReadAllText(file).Contains("\"history\"", StringComparison.Ordinal)));
        await two.PassAsync();
        Assert.Equal(one.Texts, two.Texts);
        await AssertQuietAsync(A, one, two);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOwnDeletionReachesEveryFolder(bool longAgo)
    {
        var (one, two, three) = (await StartAsync("one", A), await StartAsync("two", A), await StartAsync("three", B));
        var id = one.Dictate("deleted", 1);
        var kept = one.Dictate("kept", 2);
        await PassAsync(one, two);
        await one.ChooseAsync(B);
        await PassAsync(one, three);
        Assert.Equal("deleted, kept", three.Texts);
        await one.ChooseAsync(A);
        await one.PassAsync();

        one.Delete(id);
        await PassAsync(one, two);
        Assert.Equal("kept", two.Texts);
        // After 90 days only the sent version says that it was deleted here.
        if (longAgo) one.Entries.Change(state => state.ExplicitDeletions.Clear());
        await one.ChooseAsync(B);
        await PassAsync(one, three);

        Assert.Equal("kept", one.Texts);
        Assert.Equal("kept", three.Texts);
        await one.ChooseAsync(A);
        await PassAsync(one, two);
        Assert.Equal(("kept", "kept"), (one.Texts, two.Texts));
        await AssertQuietAsync(A, one, two);
        Assert.Equal(kept, Assert.Single(one.History.Records).Id);
    }

    [Fact]
    public async Task ADeletionMadeOnAnotherDeviceStaysInItsFolder()
    {
        var (one, two, three) = (await StartAsync("one", A), await StartAsync("two", A), await StartAsync("three", B));
        var id = one.Dictate("shared", 1);
        await PassAsync(one, two);
        await one.ChooseAsync(B);
        await PassAsync(one, three);

        three.Delete(id);
        await PassAsync(three, one);
        Assert.Equal("", one.Texts);
        await one.ChooseAsync(A);
        await PassAsync(one, two);

        Assert.Equal(("shared", "shared"), (one.Texts, two.Texts));
        await one.ChooseAsync(B);
        await PassAsync(one, three);
        Assert.Equal(("", ""), (one.Texts, three.Texts));
    }

    [Fact]
    public async Task AnEntryThatCameBackAfterItsDeletionIsSentToTheNewFolder()
    {
        var (one, two, three) = (await StartAsync("one", A), await StartAsync("two", A), await StartAsync("three", B));
        var id = one.Dictate("shared", 1);
        await PassAsync(one, two);
        one.Delete(id);
        await one.PassAsync();
        two.Edit(id, "edited later", new DateTimeOffset(DateTime.UtcNow.AddMinutes(1)).UtcDateTime);
        await PassAsync(two, one);
        Assert.Equal("edited later", one.Texts);

        await one.ChooseAsync(B);
        await PassAsync(one, three);

        Assert.Equal(("edited later", "edited later"), (one.Texts, three.Texts));
    }

    [Fact]
    public async Task AnEntryRestoredFromABackupIsNotDeletedAgainInTheNewFolder()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var id = one.Dictate("restored", 1);
        await PassAsync(one, two);
        var backup = one[id];
        one.Delete(id);
        await PassAsync(one, two);
        Assert.True(one.History.TryAddRecord(backup with { AudioFileName = null, RestoredAt = DateTime.UtcNow }));

        one.LeaveFolderOnly();
        one.ConfigureOnly(B);
        await one.PassAsync();
        var three = await StartAsync("three", B);
        await PassAsync(three, one);

        Assert.Equal(("restored", "restored"), (one.Texts, three.Texts));
    }

    [Theory]
    [InlineData("0000")]
    [InlineData("zzzz")]
    public async Task TheTextOfTheMacWinsInTheNewFolderBecauseItKnowsMore(string transport)
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var id = SendFromMac(A, Guid.NewGuid().ToString(), "mac");
        await PassAsync(one, two);
        await one.ChooseAsync(B);
        await two.ChooseAsync(B);

        // Whoever comes first, the Mac moves to the new folder too.
        await one.PassAsync();
        SendFromMac(B, id, transport);
        await PassAsync(two, one);

        Assert.NotNull(WinningText(B, id)["historyContent"]!["structuredDocument"]);
        Assert.Equal(("from the mac", "from the mac"), (one.Texts, two.Texts));
        await AssertQuietAsync(B, one, two);
        await one.ChooseAsync(A);
        await one.PassAsync();
        Assert.NotNull(WinningText(A, id)["historyContent"]!["structuredDocument"]);
        Assert.Equal(1, OperationFiles(A).Count(file => File.ReadAllText(file).Contains("rawTranscript", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AnUnsentEditOfAReceivedEntryKeepsItsOwnDate()
    {
        var one = await StartAsync("one", A);
        var id = SendFromMac(A, Guid.NewGuid().ToString(), "mac");
        await one.PassAsync();
        one.Edit(id, "edited here", Start.AddMinutes(5).AddMilliseconds(1));
        one.LeaveFolderOnly();
        one.ConfigureOnly(B);
        SendFromMac(B, id, "zzzz");
        await one.PassAsync();
        var three = await StartAsync("three", B);
        await three.PassAsync();

        Assert.Equal(("edited here", "edited here"), (one.Texts, three.Texts));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndingTheAppRightAfterTheChangeStillSendsEverything(bool beforeTheFolderWasSaved)
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var id = one.Dictate("deleted", 1);
        one.Dictate("kept", 2);
        await PassAsync(one, two);
        one.Delete(id);
        await one.PassAsync();
        // As an earlier version saved it.
        one.Entries.Change(state => state.TransportDeviceId = null);

        one.LeaveFolderOnly();
        if (beforeTheFolderWasSaved)
        {
            one = one.Restart();
            await one.PassAsync();
            await AssertQuietAsync(A, one, two);
        }
        one.ConfigureOnly(B);
        one = one.Restart();
        await one.PassAsync();
        var three = await StartAsync("three", B);
        await three.PassAsync();

        Assert.Equal(("kept", "kept"), (one.Texts, three.Texts));
        Assert.Contains(OperationFiles(B), file => File.ReadAllText(file).Contains("\"delete\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndingTheAppInTheMiddleOfTheFirstPassSendsNothingTwice()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        one.Dictate("own", 1);
        SendFromMac(A, Guid.NewGuid().ToString(), "mac");
        await PassAsync(one, two);
        await one.ChooseAsync(B);
        var state = File.ReadAllText(one.HistoryStatePath);
        await one.PassAsync();
        var files = OperationFiles(B).Length;

        // The files are in the folder, but the progress was not saved.
        File.WriteAllText(one.HistoryStatePath, state);
        one = one.Restart();
        await one.PassAsync();

        Assert.Equal(files, OperationFiles(B).Length);
        Assert.Equal("from the mac, own", one.Texts);
    }

    [Fact]
    public async Task ChoosingTheSameFolderAgainChangesNothing()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        one.Dictate("own", 1);
        await PassAsync(one, two, one);
        var (files, state, device) = (OperationFiles(A).Length, File.ReadAllText(one.HistoryStatePath), one.Folder.Preferences.State!.DeviceId);

        await one.ChooseAsync(A);

        Assert.Equal(device, one.Folder.Preferences.State!.DeviceId);
        await AssertQuietAsync(A, one, two);
        Assert.Equal(files, OperationFiles(A).Length);
        Assert.Equal(state, File.ReadAllText(one.HistoryStatePath));
    }

    [Fact]
    public async Task AFolderChosenWhileHistorySyncWasOffGetsEverythingOnceItIsOn()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        one.Dictate("own", 1);
        await PassAsync(one, two);
        one.Entries.Change(state => { state.Enabled = false; state.TransportDeviceId = null; });
        await one.ChooseAsync(B);
        await one.PassAsync();
        Assert.Empty(OperationFiles(B));

        one.Entries.Change(state => state.Enabled = true);
        await one.PassAsync();
        var three = await StartAsync("three", B);
        await three.PassAsync();

        Assert.Equal("own", three.Texts);
    }

    [Fact]
    public async Task ProgressOfAnEarlierVersionStaysWithItsFolder()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        one.Dictate("own", 1);
        await PassAsync(one, two);
        one.Entries.Change(state => state.TransportDeviceId = null);
        var exported = one.Entries.State.ExportedVersions;

        await one.PassAsync();

        Assert.Equal(exported, one.Entries.State.ExportedVersions);
        Assert.Equal(one.Folder.Preferences.State!.DeviceId, one.Entries.State.TransportDeviceId);
    }

    [Fact]
    public async Task ADictionaryDeletionStaysInItsFolder()
    {
        var (one, two, three) = (await StartAsync("one", A), await StartAsync("two", A), await StartAsync("three", B));
        one.Words = ["word"];
        await PassAsync(one, two);
        await one.ChooseAsync(B);
        await PassAsync(one, three);
        await one.ChooseAsync(A);
        await one.PassAsync();

        one.Words = [];
        await PassAsync(one, two);
        Assert.Equal((0, 0), (one.Words.Length, two.Words.Length));
        await one.ChooseAsync(B);
        await PassAsync(one, three);
        Assert.Equal((1, 1), (one.Words.Length, three.Words.Length));
        await one.ChooseAsync(A);
        await PassAsync(one, two);
        Assert.Equal((0, 0), (one.Words.Length, two.Words.Length));
    }

    private static async Task PassAsync(params Pc[] pcs) { foreach (var pc in pcs) await pc.PassAsync(); }

    private static async Task AssertQuietAsync(string folder, params Pc[] pcs)
    {
        for (var round = 0; round < 2; round++) await PassAsync(pcs);
        var files = OperationFiles(folder).Order().ToArray();
        var texts = pcs.Select(pc => pc.Texts).ToArray();
        await PassAsync(pcs);
        Assert.Equal(files, OperationFiles(folder).Order());
        Assert.Equal(texts, pcs.Select(pc => pc.Texts));
        Assert.Single(texts.Distinct());
    }

    private async Task<Pc> StartAsync(string name, string folder)
    {
        var pc = new Pc(Path.Join(_root, "profiles", name));
        pc.Entries.Change(state => { state.Enabled = state.AudioEnabled = true; state.AudioSince = Start.AddDays(-1); });
        await pc.ChooseAsync(folder);
        return pc;
    }

    private sealed class Pc
    {
        private readonly string _profile;

        public Pc(string profile)
        {
            _profile = profile;
            Directory.CreateDirectory(profile);
            Folder = new(profile);
            Entries = new(HistoryStatePath, Path.GetFileName(profile), "1");
            History = new HistoryService(Path.Join(profile, "history.json"), audioStore: new HistoryAudioStore(Path.Join(profile, "audio")));
            Runner = new(Folder, Entries, () => History, () => CanUse, (action, _) => { BeforeSave?.Invoke(); action(); return Task.CompletedTask; });
            Runner.PassEnded += Passes.Add;
        }

        public CloudFolderSyncRunner Runner { get; }
        public List<CloudFolderSyncPass> Passes { get; } = [];
        public bool CanUse { get; set; } = true;
        /// <summary>Runs in every pass, after the files were exchanged and before the catalogs are saved.</summary>
        public Action? BeforeSave { get; set; }

        public PersistedCloudFolderSync Folder { get; }
        public PersistedHistoryFolderSync Entries { get; }
        public HistoryService History { get; }
        public string PreferencesPath => Path.Join(_profile, "cloud-folder-sync.json");
        public string HistoryStatePath => Path.Join(_profile, "history-sync.json");
        public TranscriptionRecord this[string id] => History.Records.Single(record => record.Id == id);
        public string Texts => string.Join(", ", History.Records.Select(record => record.FinalText).Order(StringComparer.Ordinal));
        public byte[] Audio(string id) => File.ReadAllBytes(History.ResolveAudioPath(this[id].AudioFileName)!);

        public string[] Words
        {
            get => File.Exists(DictionaryPath) ? [.. JsonSerializer.Deserialize<DictionaryEntry[]>(File.ReadAllText(DictionaryPath))!.Select(entry => entry.Original)] : [];
            set => File.WriteAllText(DictionaryPath, JsonSerializer.Serialize(value.Select(word => new DictionaryEntry
                { Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Term, Original = word, CreatedAt = Start, UpdatedAt = Start })));
        }
        private string DictionaryPath => Path.Join(_profile, "dictionary.json");

        public Pc Restart() => new(_profile);

        public string Dictate(string text, int minute)
        {
            var at = Start.AddMinutes(minute);
            var record = new TranscriptionRecord { Id = Guid.NewGuid().ToString(), Timestamp = at, CreatedAt = at, RawText = text, FinalText = text, SourceKind = "dictation",
                EngineUsed = "engine", DurationSeconds = 3, InboxState = "open", InboxKind = "watchRecording", InboxUpdatedAt = at };
            Assert.True(History.TryAddRecordWithAudio(record, [0, 0.01f * minute, -0.01f * minute], 16000, () => true) is { Saved: true, Warning: null });
            return record.Id;
        }

        public void Edit(string id, string text, int minute) => Edit(id, text, Start.AddMinutes(minute));
        public void Edit(string id, string text, DateTime at) =>
            Assert.True(History.TryReplaceRecord(this[id] with { FinalText = text, ContentUpdatedAt = at }));

        public void Delete(string id)
        {
            Assert.True(History.TryDeleteRecords([id]));
            Entries.Change(state => state.ExplicitDeletions[id] = DateTime.UtcNow);
        }

        public async Task ChooseAsync(string folder) => Assert.True(await Runner.ChangeFolderAsync(folder, enabled: true));

        // The two steps of a change, between which the app can end. The previous folder gets nothing.
        public void LeaveFolderOnly() => Entries.LeaveFolder(Folder.Preferences.State?.DeviceId);
        public void ConfigureOnly(string folder) => Folder.Configure(folder, true);

        public async Task PassAsync()
        {
            Passes.Clear();
            await Runner.SyncAsync();
            var pass = Assert.Single(Passes);
            Assert.Null(pass.Error);
            Assert.Equal(Entries.State.Enabled ? HistoryFolderSyncOutcome.Synced : null, pass.History?.Outcome);
        }
    }
}
