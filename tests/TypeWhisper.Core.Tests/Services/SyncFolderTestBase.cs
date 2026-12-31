using System.Text.Json;
using System.Text.Json.Nodes;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;
using Xunit;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Sync folders "a" and "b" and PCs with real profiles that use them.</summary>
public abstract class SyncFolderTestBase : IDisposable
{
    protected static readonly DateTime Start = new DateTime(DateTime.UtcNow.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddYears(-1);
    protected readonly string Root = Path.Join(Path.GetTempPath(), "typewhisper-folder-change-" + Guid.NewGuid().ToString("N"));
    protected string A => Path.Join(Root, "a");
    protected string B => Path.Join(Root, "b");

    protected SyncFolderTestBase() { Directory.CreateDirectory(A); Directory.CreateDirectory(B); }
    public void Dispose() => Directory.Delete(Root, recursive: true);

    protected static string[] OperationFiles(string folder) =>
        Directory.Exists(Path.Join(folder, "typewhisper-sync", "ops")) ? Directory.GetFiles(Path.Join(folder, "typewhisper-sync", "ops"), "*.json", SearchOption.AllDirectories) : [];

    // The text that counts on every device: the latest date, then the larger device id.
    protected static JsonObject WinningText(string folder, string id) => OperationFiles(folder)
        .Select(file => JsonNode.Parse(File.ReadAllText(file))!.AsObject())
        .Where(file => file["historyComponent"]?.GetValue<string>() == "content" && file["itemId"]!.GetValue<string>() == "history:" + id)
        .OrderBy(file => DateTime.Parse(file["updatedAt"]!.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind))
        .ThenBy(file => file["deviceId"]!.GetValue<string>(), StringComparer.Ordinal).Last();

    // A Mac writes more about its entry than Windows keeps.
    protected static string SendFromMac(string folder, string id, string transport, DateTime? date = null, string text = "from the mac")
    {
        var at = (date ?? Start.AddMinutes(5)).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        var directory = Path.Join(folder, "typewhisper-sync", "ops", transport);
        Directory.CreateDirectory(directory);
        var operation = Guid.NewGuid().ToString().ToUpperInvariant();
        File.WriteAllText(Path.Join(directory, $"1790000000000-{operation}.json"), $$$"""
            {"schemaVersion":1,"operationId":"{{{operation}}}","deviceId":"{{{transport}}}","collection":"history","itemId":"history:{{{id}}}","kind":"upsert",
            "updatedAt":"{{{at}}}","historyPayloadVersion":1,"historyGeneration":"history-v1","historyComponent":"content","historyContent":{
            "recordID":"{{{id.ToUpperInvariant()}}}","createdAt":"{{{at}}}","updatedAt":"{{{at}}}","originDeviceID":"mac-history","originPlatform":"macOS","source":"mac",
            "processingState":"{{{(text.Length == 0 ? "transcribing" : "ready")}}}","rawTranscript":"{{{text}}}","finalText":"{{{text}}}","renderedDocument":"{{{text}}}","structuredDocument":{"blocks":[1]},
            "durationSeconds":3,"engineDisplayName":"engine"}}
            """);
        return id;
    }

    // Any other device has one of these, or something in between.
    protected const string SmallId = "00000001-0000-4000-8000-000000000000";
    protected const string LargeId = "FFFFFFFF-FFFF-4FFF-BFFF-FFFFFFFFFFFF";

    protected static void SendDeletion(string folder, string id, string transport, DateTime date)
    {
        var at = date.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
        var directory = Path.Join(folder, "typewhisper-sync", "ops", transport);
        Directory.CreateDirectory(directory);
        var operation = Guid.NewGuid().ToString().ToUpperInvariant();
        File.WriteAllText(Path.Join(directory, $"1790000000000-{operation}.json"), $$$"""
            {"schemaVersion":1,"operationId":"{{{operation}}}","deviceId":"{{{transport}}}","collection":"history","itemId":"history:{{{id}}}","kind":"delete",
            "updatedAt":"{{{at}}}","deletedAt":"{{{at}}}","historyPayloadVersion":1,"historyGeneration":"history-v1"}
            """);
    }

    protected static async Task PassAsync(params Pc[] pcs) { foreach (var pc in pcs) await pc.PassAsync(); }

    protected static async Task AssertQuietAsync(string folder, params Pc[] pcs)
    {
        for (var round = 0; round < 2; round++) await PassAsync(pcs);
        var files = OperationFiles(folder).Order().ToArray();
        var texts = pcs.Select(pc => pc.Texts).ToArray();
        await PassAsync(pcs);
        Assert.Equal(files, OperationFiles(folder).Order());
        Assert.Equal(texts, pcs.Select(pc => pc.Texts));
        Assert.Single(texts.Distinct());
    }

    protected async Task<Pc> StartAsync(string name, string folder)
    {
        var pc = new Pc(Path.Join(Root, "profiles", name));
        pc.Entries.Change(state => { state.Enabled = state.AudioEnabled = true; state.AudioSince = Start.AddDays(-1); });
        await pc.ChooseAsync(folder);
        return pc;
    }

    protected sealed class Pc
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
        public string AudioFolder => Path.Join(_profile, "audio");

        public string[] Words
        {
            get => File.Exists(DictionaryPath) ? [.. JsonSerializer.Deserialize<DictionaryEntry[]>(File.ReadAllText(DictionaryPath))!.Select(entry => entry.Original)] : [];
            set => File.WriteAllText(DictionaryPath, JsonSerializer.Serialize(value.Select(word => new DictionaryEntry
                { Id = Guid.NewGuid().ToString(), EntryType = DictionaryEntryType.Term, Original = word, CreatedAt = Start, UpdatedAt = Start })));
        }
        private string DictionaryPath => Path.Join(_profile, "dictionary.json");

        // A folder in the place of the file cannot be overwritten on any system.
        public void BlockHistory()
        {
            var path = Path.Join(_profile, "history.json");
            if (Directory.Exists(path)) return;
            File.Delete(path);
            Directory.CreateDirectory(Path.Join(path, "in the way"));
        }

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
