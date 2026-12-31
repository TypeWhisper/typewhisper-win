using System.Text.Json;
using System.Text.Json.Nodes;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.Sync;
using Xunit;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Deletions, later edits and incomplete deliveries of History entries between several devices.</summary>
public sealed class HistoryFolderSyncDeletionTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Join(Path.GetTempPath(), "typewhisper-history-deletions-" + Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, Device> _devices = [];

    private sealed class Device
    {
        public HistorySyncState State = new() { Enabled = true };
        public IReadOnlyList<TranscriptionRecord> Records = [];
        public TranscriptionRecord Entry { get => Records.Single(); set => Records = [value]; }
        public Guid Id => HistoryFolderSync.SyncId(Entry);
        public bool HasRecording = true;
        public bool AudioSync = true;
    }

    public HistoryFolderSyncDeletionTests()
    {
        Directory.CreateDirectory(_root);
        File.WriteAllBytes(Recording, new byte[1044]);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Folder => Path.Join(_root, "cloud");
    private string Assets => Path.Join(Folder, "typewhisper-sync", "assets");
    private string Recording => Path.Join(_root, "recording.wav");
    private Device this[string name] => _devices.TryGetValue(name, out var device) ? device : _devices[name] = new();
    private string[] Files => Directory.Exists(Folder) ? Directory.GetFiles(Path.Join(Folder, "typewhisper-sync", "ops"), "*.json", SearchOption.AllDirectories) : [];

    /// <summary>One pass, with progress saved and loaded as after a restart.</summary>
    private HistorySyncResult Sync(string name, double minute, bool save = true, CancellationToken cancellationToken = default)
    {
        var device = this[name];
        var state = Reload(device.State);
        var audio = device.AudioSync
            ? new HistorySyncAudioAccess(record => record.AudioFileName is not null && device.HasRecording ? Recording : null,
                (path, _, _) => File.Exists(path) ? "received.wav" : null, Start.AddHours(-2))
            : null;
        var result = HistoryFolderSync.Sync(Folder, name, state, device.Records, name, "1", Start.AddMinutes(minute), cancellationToken, audio);
        if (!save) return result;
        device.State = Reload(state);
        device.Records = result.Records ?? device.Records;
        return result;
    }

    private static HistorySyncState Reload(HistorySyncState state) => CloudFolderSyncJson.Deserialize<HistorySyncState>(CloudFolderSyncJson.Serialize(state))!;

    private static TranscriptionRecord Dictation(string text = "x") => new()
    {
        Id = Guid.NewGuid().ToString(), Timestamp = Start.AddHours(-1), CreatedAt = Start.AddHours(-1), RawText = text, FinalText = text, SourceKind = "dictation",
        EngineUsed = "engine", DurationSeconds = 3, AudioFileName = "recording.wav", InboxState = "open", InboxKind = "watchRecording", InboxUpdatedAt = Start.AddMinutes(-30)
    };

    private void ShareOneEntry(params string[] names)
    {
        this[names[0]].Entry = Dictation();
        for (var i = 0; i < names.Length; i++) Sync(names[i], i * 0.1);
        Assert.All(names, name => Assert.Equal("x,open,audio", Show(name)));
    }

    private void Delete(string name, double minute)
    {
        this[name].State.ExplicitDeletions[this[name].Id.ToString()] = Start.AddMinutes(minute);
        this[name].Records = [];
    }

    private void Edit(string name, double minute, string text = "edited") =>
        this[name].Entry = this[name].Entry with { FinalText = text, ContentUpdatedAt = Start.AddMinutes(minute) };

    private void SetInbox(string name, double minute, string state) =>
        this[name].Entry = this[name].Entry with { InboxState = state, InboxUpdatedAt = Start.AddMinutes(minute) };

    private string Show(string name) => this[name].Records.Count == 0 ? "missing" : string.Join(" + ", this[name].Records.Select(record =>
        $"{(record.FinalText.Length == 0 ? "EMPTY" : record.FinalText)},{record.InboxState ?? "no inbox"},{(record.AudioFileName is null ? "no audio" : "audio")}"));

    /// <summary>All devices agree after two rounds, and then nothing more is written or changed.</summary>
    private void AssertEverywhere(string expected, params string[] names)
    {
        for (var round = 0; round < 3; round++)
            foreach (var name in names) Sync(name, 10 + round);
        Assert.Equal(string.Join(" | ", names.Select(name => $"{name}: {expected}")), string.Join(" | ", names.Select(name => $"{name}: {Show(name)}")));
        var files = Files.Length;
        foreach (var name in names.Concat(names))
        {
            var quiet = Sync(name, 14);
            Assert.Equal((0, 0, true), (quiet.OperationsWritten, quiet.ChangesApplied, quiet.Records is null));
        }
        Assert.Equal(files, Files.Length);
    }

    private static bool Is(string file, string component) => JsonNode.Parse(File.ReadAllText(file)) is { } json &&
        (component == "delete" ? json["kind"]!.GetValue<string>() == "delete" : json["historyComponent"]?.GetValue<string>() == component);

    /// <summary>The cloud provider has not delivered these files yet.</summary>
    private Action HoldBack(params string[] components)
    {
        var held = Files.Where(file => components.Any(component => Is(file, component))).ToArray();
        Assert.NotEmpty(held);
        foreach (var file in held) File.Move(file, file + ".later");
        return () => { foreach (var file in held) File.Move(file + ".later", file); };
    }

    /// <summary>Adds a file as another app version writes it, from an existing one.</summary>
    private void AddFile(string from, string component, Action<JsonObject> change, Func<string, string>? asText = null)
    {
        var source = Files.First(file => Is(file, component));
        var json = JsonNode.Parse(File.ReadAllText(source))!.AsObject();
        var id = Guid.NewGuid().ToString().ToUpperInvariant();
        (json["operationId"], json["deviceId"]) = (id, from);
        change(json);
        var directory = Path.Join(Folder, "typewhisper-sync", "ops", from);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Join(directory, $"1790000000000-{id}.json"), asText?.Invoke(json.ToJsonString()) ?? json.ToJsonString());
    }

    private static string Time(double minute) => Start.AddMinutes(minute).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    [Theory]
    [InlineData(5)]
    [InlineData(100 * 24 * 60)]
    public void OlderChangeArrivingAfterTheDeletionDoesNotRestoreTheEntry(double arrivesAt)
    {
        ShareOneEntry("pc", "sender", "third");
        Delete("pc", 2);
        Sync("pc", 2);
        Sync("third", 2.5);
        // Made before the deletion, on a device that was offline.
        Edit("sender", 1, "late");
        Sync("sender", arrivesAt);
        foreach (var name in new[] { "pc", "third", "sender", "new", "pc" }) Sync(name, arrivesAt + 1);
        Assert.Equal(["missing", "missing", "missing", "missing"], new[] { "pc", "third", "sender", "new" }.Select(Show));
    }

    [Theory]
    [InlineData(89)]
    [InlineData(91)]
    [InlineData(400)]
    public void DeletionReachesDevicesThatWereAwayForMonths(int days)
    {
        ShareOneEntry("pc", "away");
        Delete("pc", 1);
        Sync("pc", 2);
        for (var i = 0; i < 3; i++) Sync("pc", days * 24 * 60 + i);
        foreach (var name in new[] { "away", "new", "pc" }) Sync(name, (days + 1) * 24 * 60);
        Assert.Equal(["missing", "missing", "missing"], new[] { "away", "new", "pc" }.Select(Show));
    }

    [Theory]
    [InlineData(89)]
    [InlineData(400)]
    public void DeletionIsStillSentWhenTheFolderWasUnavailableForMonths(int days)
    {
        ShareOneEntry("pc", "other");
        Delete("pc", 1);
        Sync("pc", days * 24 * 60);
        Sync("other", days * 24 * 60 + 1);
        Assert.Equal("missing", Show("other"));
        // It is logged for 90 days and in the folder for good.
        Assert.Equal(days > 90 ? 0 : 1, this["pc"].State.ExplicitDeletions.Count);
        Assert.Equal(0, Sync("pc", days * 24 * 60 + 2).OperationsWritten);
    }

    [Theory]
    [InlineData("origin", "other")]
    [InlineData("other", "origin")]
    [InlineData("origin", "third")]
    public void TextEditedAfterTheDeletionBringsTheWholeEntryBack(string deletes, string edits)
    {
        ShareOneEntry("origin", "other", "third");
        var bystander = new[] { "origin", "other", "third" }.Single(name => name != deletes && name != edits);
        Delete(deletes, 1);
        Sync(deletes, 1);
        Sync(bystander, 2);
        Assert.Equal("missing", Show(bystander));
        Edit(edits, 3);
        Sync(edits, 4);
        AssertEverywhere("edited,open,audio", "origin", "other", "third", "new");
    }

    [Fact]
    public void DeletionAndLaterEditInTheSamePassKeepTheEntry()
    {
        ShareOneEntry("origin", "other", "third");
        Delete("origin", 1);
        Sync("origin", 1);
        Edit("other", 2);
        Sync("other", 3);
        AssertEverywhere("edited,open,audio", "third", "other", "origin");
    }

    [Fact]
    public void PartsGetTheDateRightAfterTheDeletionSoLaterChangesWin()
    {
        ShareOneEntry("origin", "other", "third");
        Delete("origin", 1);
        Sync("origin", 1);
        Edit("other", 3);
        SetInbox("third", 2, "completed");
        Sync("other", 4);
        Assert.Equal(Start.AddMinutes(1).AddMilliseconds(1), this["other"].Entry.InboxUpdatedAt);
        AssertEverywhere("edited,completed,audio", "origin", "other", "third");
    }

    [Fact]
    public void NewerInboxFromTheFolderComesBeforeRaisingTheOldOne()
    {
        ShareOneEntry("origin", "other", "third");
        SetInbox("third", 0.5, "completed");
        Sync("third", 0.6);
        Delete("origin", 1);
        Sync("origin", 1);
        Sync("third", 2);
        // This device has seen neither the completion nor the deletion.
        Edit("other", 3);
        Sync("other", 4);
        AssertEverywhere("edited,completed,audio", "origin", "other", "third");
    }

    [Fact]
    public void TwoDevicesThatKeepTheSameEntryAgree()
    {
        ShareOneEntry("origin", "a", "b");
        Delete("origin", 1);
        Sync("origin", 1);
        Edit("a", 2, "from a");
        Edit("b", 3, "from b");
        SetInbox("b", 0.5, "completed");
        // Neither sees the other's files before it has sent its own.
        var held = HoldBack("delete");
        Sync("a", 3.5);
        Sync("b", 3.6);
        held();
        AssertEverywhere("from b,completed,audio", "a", "b", "origin");
    }

    [Fact]
    public void EditOnTheDeletingDeviceIsSent()
    {
        ShareOneEntry("pc", "other");
        Delete("pc", 1);
        Sync("pc", 1);
        // An older version brought the entry back here.
        this["pc"].Entry = this["other"].Entry with { FinalText = "came back" };
        this["pc"].State.ExportedVersions[HistoryFolderSync.ItemId(this["pc"].Id) + "#content"] = "2025-12-31T23:00:00.000Z";
        Assert.Equal(0, Sync("pc", 2).OperationsWritten);
        Assert.Equal("came back,open,audio", Show("pc"));
        Edit("pc", 3);
        AssertEverywhere("edited,open,audio", "pc", "other");
    }

    [Fact]
    public void EntryThatCameBackStaysUntilItIsDeletedAgain()
    {
        ShareOneEntry("pc", "other");
        Delete("other", 1);
        Sync("other", 1);
        var entry = this["pc"].Entry;
        Sync("pc", 2);
        Assert.Equal("missing", Show("pc"));
        this["pc"].Entry = entry;
        for (var i = 3; i < 6; i++) Assert.Null(Sync("pc", i).Records);
        Delete("pc", 6);
        AssertEverywhere("missing", "pc", "other");
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("speakers")]
    public void OnlyInboxOrSpeakersNewerDoNotKeepADeletedEntry(string component)
    {
        ShareOneEntry("origin", "other", "third");
        Delete("origin", 1);
        Sync("origin", 1);
        if (component == "inbox") SetInbox("other", 2, "completed");
        else AddFile("mac", "content", json =>
        {
            json.Remove("historyContent");
            (json["historyComponent"], json["updatedAt"], json["historySpeakers"]) = ("speakers", Time(2), new JsonObject());
        });
        AssertEverywhere("missing", "third", "other", "origin", "new");
    }

    [Fact]
    public void NewerTranscriptKeepsAnEntryButDoesNotAddOne()
    {
        ShareOneEntry("origin", "other");
        AddFile("mac", "content", json =>
        {
            json.Remove("historyContent");
            // Nothing about its content matters to this version.
            (json["historyComponent"], json["updatedAt"], json["historyTranscript"]) = ("transcript", Time(2), new JsonArray(1, "unknown"));
        });
        Sync("new", 0.5);
        this["new"] .Records = [];
        Delete("origin", 1);
        Sync("origin", 2.5);
        Sync("new", 2.6);
        Assert.Equal("missing", Show("new"));
        // The device that still has the text sends it again, and with it the entry returns.
        AssertEverywhere("x,open,audio", "other", "origin", "new");
    }

    [Theory]
    [InlineData("\"2025-12-31T23:30:00.000Z\"", true)]
    [InlineData("null", true)]
    // 24 hours after the pass that sends the text again, and later.
    [InlineData("\"2026-01-02T00:04:00.000Z\"", true)]
    [InlineData("\"2026-01-02T00:04:00.001Z\"", false)]
    [InlineData("\"2126-01-01T00:00:00Z\"", false)]
    // Macs reject a file with a date they cannot read.
    [InlineData("\"yesterday\"", false)]
    [InlineData("\"\"", false)]
    [InlineData("\"\\ud800\"", false)]
    [InlineData("1767225600", false)]
    [InlineData("{}", false)]
    public void FieldsOfNewerVersionsSurviveRaisingTheTextExceptUnusableDates(string alignmentResetAt, bool isKept)
    {
        this["pc"].AudioSync = false;
        ShareText("origin", "pc", json =>
        {
            json["historyContent"]!["alignmentResetAt"] = "DATE";
            json["historyContent"]!["unknown"] = new JsonObject { ["alignmentResetAt"] = "2126-01-01T00:00:00Z" };
        }, text => text.Replace("\"DATE\"", alignmentResetAt));
        AddFile("mac", "content", json =>
        {
            json.Remove("historyContent");
            (json["historyComponent"], json["updatedAt"]) = ("transcript", Time(3));
        });
        AddFile("mac", "content", json =>
        {
            json.Remove("historyContent");
            json.Remove("historyComponent");
            (json["kind"], json["updatedAt"], json["deletedAt"]) = ("delete", Time(1), Time(1));
        });
        Sync("pc", 4);
        var raised = Files.Where(file => file.Contains($"{Path.DirectorySeparatorChar}pc{Path.DirectorySeparatorChar}") && Is(file, "content")).ToArray();
        using var json = JsonDocument.Parse(File.ReadAllText(Assert.Single(raised)));
        var content = json.RootElement.GetProperty("historyContent");
        Assert.Equal("2026-01-01T00:01:00.001Z", content.GetProperty("updatedAt").GetString());
        Assert.Equal(isKept ? alignmentResetAt : "missing", content.TryGetProperty("alignmentResetAt", out var date) ? date.GetRawText() : "missing");
        Assert.Equal("2126-01-01T00:00:00Z", content.GetProperty("unknown").GetProperty("alignmentResetAt").GetString());
        var files = Files.Length;
        var second = Sync("pc", 5);
        Assert.Equal((0, 0, true, files), (second.OperationsWritten, second.ChangesApplied, second.Records is null, Files.Length));
    }

    [Fact]
    public void FieldsOfNewerVersionsSurviveAnEditHere()
    {
        this["pc"].AudioSync = false;
        ShareText("origin", "pc", json =>
        {
            json["historyContent"]!["llmUsage"] = new JsonObject { ["entries"] = new JsonArray(new JsonObject { ["model"] = "writer" }) };
            json["historyContent"]!["writingModelID"] = "writer";
            // Macs reject a file with a date this far ahead, and with it the edit.
            json["historyContent"]!["alignmentResetAt"] = "2126-01-01T00:00:00Z";
        });
        foreach (var (minute, text) in new[] { (1, "first"), (2, "second") })
        {
            Edit("pc", minute, text);
            Assert.Equal(1, Sync("pc", minute).OperationsWritten);
            var sent = Files.Where(file => file.Contains($"{Path.DirectorySeparatorChar}pc{Path.DirectorySeparatorChar}") && Is(file, "content"))
                .Select(file => JsonNode.Parse(File.ReadAllText(file))!["historyContent"]!).Single(content => content["finalText"]!.GetValue<string>() == text);
            Assert.Equal("writer", sent["llmUsage"]?["entries"]![0]!["model"]!.GetValue<string>());
            Assert.Equal("writer", sent["writingModelID"]?.GetValue<string>());
            Assert.Null(sent["alignmentResetAt"]);
        }
        Assert.Equal(0, Sync("pc", 3).OperationsWritten);
    }

    private void ShareText(string from, string to, Action<JsonObject> change, Func<string, string>? asText = null)
    {
        this[from].Entry = Dictation();
        Sync(from, 0);
        var original = Files.Single(file => Is(file, "content"));
        AddFile("mac", "content", change, asText);
        File.Delete(original);
        Sync(to, 0.1);
        Assert.Equal("x", this[to].Entry.FinalText);
    }

    [Theory]
    [InlineData("inbox")]
    [InlineData("audio")]
    [InlineData("inbox", "audio")]
    [InlineData("content")]
    [InlineData("content", "audio")]
    [InlineData("delete")]
    public void FilesArriveInAnyOrder(params string[] late)
    {
        ShareOneEntry("origin", "other");
        Delete("other", 1);
        Sync("other", 1);
        Edit("origin", 2);
        Sync("origin", 3);
        var arrive = HoldBack(late);
        Sync("new", 4);
        Assert.DoesNotContain("EMPTY", Show("new"));
        var saved = CloudFolderSyncJson.Serialize(this["new"].State with { LastSyncAt = null });
        var waits = Sync("new", 5);
        // Waiting is no change, neither to History nor to the saved progress.
        Assert.Equal((0, 0, true), (waits.OperationsWritten, waits.ChangesApplied, waits.Records is null));
        Assert.Equal(saved, CloudFolderSyncJson.Serialize(this["new"].State with { LastSyncAt = null }));
        arrive();
        AssertEverywhere("edited,open,audio", "new", "origin", "other");
    }

    [Fact]
    public void EmptyEntryOfAnEarlierVersionGetsItsTextAndIsNeverSent()
    {
        this["origin"].Entry = Dictation();
        Sync("origin", 0);
        var arrive = HoldBack("content");
        this["pc"].Entry = Placeholder(this["origin"].Entry.Id);
        Assert.Equal(0, Sync("pc", 1).OperationsWritten);
        arrive();
        Sync("pc", 2);
        Assert.Equal(("x", Start.AddHours(-1)), (this["pc"].Entry.FinalText, this["pc"].Entry.CreatedAt));
        AssertEverywhere("x,open,audio", "pc", "origin");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyEntryOfADeletedOneGoes(bool deletionWasRead)
    {
        ShareOneEntry("origin", "pc");
        Delete("origin", 1);
        Sync("origin", 1);
        if (deletionWasRead) Sync("pc", 2);
        this["pc"].Entry = Placeholder(HistoryFolderSync.SyncId(Files.Where(file => Is(file, "delete"))
            .Select(file => JsonNode.Parse(File.ReadAllText(file))!["itemId"]!.GetValue<string>()["history:".Length..]).Single()).ToString());
        AssertEverywhere("missing", "pc", "origin");
    }

    private static TranscriptionRecord Placeholder(string id) => new()
    {
        Id = id, Timestamp = Start.AddMinutes(-30), CreatedAt = Start.AddMinutes(-30), RawText = "", FinalText = "", EngineUsed = "remote", OriginSource = "other",
        ProcessingState = "importing", ContentUpdatedAt = DateTime.UnixEpoch, InboxState = "open", InboxUpdatedAt = Start.AddMinutes(-30)
    };

    // Files without a text ------------------------------------------------------------------------------

    /// <summary>A failed recording, the place an earlier Mac version kept for a text, and a recording an iPhone still transcribes.</summary>
    public static TheoryData<string?, string> EmptyTexts => new() { { "engine", "failed" }, { null, "failed" }, { "remote", "failed" }, { "remote", "importing" }, { "engine", "transcribing" } };

    [Theory]
    [MemberData(nameof(EmptyTexts))]
    public void NewerEmptyTextDoesNotReplaceTheText(string? engine, string processing)
    {
        ShareOneEntry("origin", "pc");
        AddEmptyText("phone", 1, engine, processing);
        AssertEverywhere("x,open,audio", "pc", "origin", "new");
        // Earlier versions show the newest file, so the text is dated after the empty one. Every device sends it once at most.
        Assert.All(["pc", "origin", "new"], name => Assert.Equal(Start.AddMinutes(1).AddMilliseconds(1), this[name].Entry.ContentUpdatedAt));
        Assert.InRange(Files.Count(file => Is(file, "content")), 3, 5);
        // An earlier version already took it over.
        this["pc"].Entry = this["pc"].Entry with { RawText = "", FinalText = "", EngineUsed = engine ?? "", ProcessingState = processing, ContentUpdatedAt = Start.AddMinutes(1) };
        AssertEverywhere("x,open,audio", "pc", "origin");
    }

    // Earlier versions decide by the device ID then.
    [Theory]
    [InlineData("a")]
    [InlineData("z")]
    public void EmptyTextWithTheDateOfTheTextDoesNotReplaceItEither(string emptyFrom)
    {
        ShareOneEntry("m", "n");
        Edit("m", 1);
        Sync("m", 1);
        AddEmptyText(emptyFrom, 1, "engine", "failed");
        foreach (var name in new[] { "n", "m", "new" }) Sync(name, 2);
        AssertEverywhere("edited,open,audio", "m", "n", "new");
        Assert.All(["m", "n", "new"], name => Assert.Equal(Start.AddMinutes(1).AddMilliseconds(1), this[name].Entry.ContentUpdatedAt));
        var files = Files.Length;
        foreach (var name in new[] { "m", "n", "new", "m", "n", "new" }) Assert.Equal(0, Sync(name, 3).OperationsWritten);
        Assert.Equal(files, Files.Length);
    }

    [Fact]
    public void TextThatArrivesAfterANewerFailedRecordingReplacesIt()
    {
        ShareOneEntry("origin", "other");
        AddEmptyText("phone", 1, "engine", "failed");
        var deliver = HoldBackTexts();
        Sync("pc", 2);
        Assert.Equal("EMPTY,open,audio", Show("pc"));
        deliver();
        AssertEverywhere("x,open,audio", "pc", "origin", "other", "new");
    }

    [Fact]
    public void EntryIsAddedAlsoAfterAPassThatWasNotSaved()
    {
        ShareOneEntry("a", "b");
        AddEmptyText("phone", 1, "engine", "failed");
        // Nobody has dated the text after the empty one yet, and this device has the greatest ID.
        Sync("new", 2, save: false);
        AssertEverywhere("x,open,audio", "new", "a", "b");
    }

    [Theory]
    [InlineData("a", "b")]
    [InlineData("b", "a")]
    public void DeletionAfterAPassThatWasNotSavedOutranksWhatThatPassSent(string deletes, string other)
    {
        ShareOneEntry(deletes, other);
        AddEmptyText("phone", 4, "engine", "failed");
        Sync(deletes, 1, save: false);
        Delete(deletes, 2);
        AssertEverywhere("missing", other, deletes, "new");
        Assert.Single(Files, file => Is(file, "delete"));
    }

    [Fact]
    public void OnlyAFailedRecordingAddsAnEntryWithoutText()
    {
        this["phone"].Entry = Dictation("") with { ProcessingState = "transcribing" };
        Sync("phone", 0);
        Assert.Empty(Files);
        this["phone"].Entry = this["phone"].Entry with { ProcessingState = "failed", Status = TranscriptionRecordStatus.WorkflowPostProcessingFailed };
        AssertEverywhere("EMPTY,open,audio", "phone", "pc");
        Assert.Equal(TranscriptionRecordStatus.WorkflowPostProcessingFailed, this["pc"].Entry.Status);
        // Transcribed on another device afterwards.
        Edit("pc", 1);
        AssertEverywhere("edited,open,audio", "phone", "pc", "new");
    }

    [Theory]
    [MemberData(nameof(EmptyTexts))]
    public void OnlyAnEmptyTextAddsAnEntryIfTheRecordingFailed(string? engine, string processing)
    {
        this["phone"].Entry = Dictation();
        Sync("phone", 0);
        var text = Files.Single(file => Is(file, "content"));
        AddEmptyText("phone", 0.1, engine, processing);
        File.Delete(text);
        var adds = processing == "failed" && engine != "remote";
        foreach (var name in new[] { "pc", "other", "pc" }) Sync(name, 1);
        Assert.Equal(adds ? ["EMPTY,open,audio", "EMPTY,open,audio"] : ["missing", "missing"], new[] { "pc", "other" }.Select(Show));
        if (adds) Assert.Equal((engine ?? "", "failed"), (this["pc"].Entry.EngineUsed, this["pc"].Entry.ProcessingState));
    }

    // The name this PC shows instead of a missing one must not turn the recording into the place of a missing text.
    [Fact]
    public void FailedRecordingWithoutAnEngineNameSurvivesTheWayBack()
    {
        ShareOneEntry("phone", "other");
        var text = Files.Single(file => Is(file, "content"));
        AddEmptyText("phone", -60, null, "failed");
        File.Delete(text);
        this["phone"].Entry = this["phone"].Entry with { RawText = "", FinalText = "", EngineUsed = "", ProcessingState = "failed" };
        Sync("pc", 0.1);
        // The user corrects something else on the PC, so it sends the entry itself.
        this["pc"].Entry = this["pc"].Entry with { DurationSeconds = 4, ContentUpdatedAt = Start.AddMinutes(1) };
        Sync("pc", 1);
        Assert.Equal("", JsonNode.Parse(File.ReadAllText(Files.Single(file => Is(file, "content") && Path.GetFileName(Path.GetDirectoryName(file)) == "pc")))!["historyContent"]!["engineDisplayName"]!.GetValue<string>());
        AssertEverywhere("EMPTY,open,audio", "phone", "pc", "new");
        Assert.Equal(("", 4d), (this["phone"].Entry.EngineUsed, this["phone"].Entry.DurationSeconds));
    }

    [Fact]
    public void RenderedDocumentCountsAsText()
    {
        ShareOneEntry("origin", "pc");
        AddFile("mac", "content", json =>
        {
            var content = json["historyContent"]!;
            (json["updatedAt"], content["updatedAt"]) = (Time(1), Time(1));
            (content["rawTranscript"], content["finalText"], content["renderedDocument"]) = ("", "", "# Notes");
        });
        AssertEverywhere("# Notes,open,audio", "pc", "origin", "new");
        Assert.Equal(2, Files.Count(file => Is(file, "content")));
    }

    [Theory]
    [MemberData(nameof(EmptyTexts))]
    public void EmptyTextNewerThanTheDeletionKeepsNoEntry(string? engine, string processing)
    {
        ShareOneEntry("origin", "pc");
        AddEmptyText("phone", 2, engine, processing);
        Delete("origin", 1);
        Sync("origin", 1);
        AssertEverywhere("missing", "pc", "origin", "new");
        Assert.Single(Files, file => Is(file, "content") && JsonNode.Parse(File.ReadAllText(file))!["historyContent"]!["finalText"]!.GetValue<string>() == "x");
    }

    [Fact]
    public void FailedRecordingDeletedElsewhereIsRemovedAlsoWhereItFailed()
    {
        this["phone"].Entry = Dictation("") with { ProcessingState = "failed", ContentUpdatedAt = Start.AddMinutes(2) };
        Sync("phone", 0);
        Sync("pc", 0.1);
        Delete("pc", 1);
        AssertEverywhere("missing", "pc", "phone", "new");
    }

    [Fact]
    public void EmptyTextDatedAheadWaitsLikeEveryChange()
    {
        ShareOneEntry("origin", "pc");
        AddEmptyText("phone", 60, "engine", "failed");
        AssertEverywhere("x,open,audio", "pc", "origin");
        Assert.False(this["pc"].Entry.ContentUpdatedAt > Start);
        Sync("pc", 61);
        Assert.Equal(("x,open,audio", Start.AddMinutes(60).AddMilliseconds(1)), (Show("pc"), this["pc"].Entry.ContentUpdatedAt));
    }

    private void AddEmptyText(string from, double minute, string? engine, string processing) => AddFile(from, "content", json =>
    {
        var content = json["historyContent"]!;
        (json["updatedAt"], content["updatedAt"]) = (Time(minute), Time(minute));
        (content["rawTranscript"], content["finalText"], content["engineDisplayName"], content["processingState"]) = ("", "", engine, processing);
    });

    /// <summary>The cloud provider has delivered only the files without a text so far.</summary>
    private Action HoldBackTexts()
    {
        var held = Files.Where(file => Is(file, "content") && JsonNode.Parse(File.ReadAllText(file))!["historyContent"]!["finalText"]!.GetValue<string>().Length > 0).ToArray();
        Assert.NotEmpty(held);
        foreach (var file in held) File.Move(file, file + ".later");
        return () => { foreach (var file in held) File.Move(file + ".later", file); };
    }

    [Theory]
    [InlineData("a", false)]
    [InlineData("z", false)]
    [InlineData("a", true)]
    [InlineData("z", true)]
    public void EveryDeviceTakesTheSameWinnerOfTwoChangesWithOneDate(string third, bool inbox)
    {
        ShareOneEntry("b", "m", third);
        foreach (var name in new[] { "b", "m" })
            if (inbox) SetInbox(name, 1, name == "m" ? "completed" : "open");
            else Edit(name, 1, "from " + name);
        Sync("b", 2);
        // It takes over the change that loses before it sees the other one.
        Sync(third, 3);
        AssertEverywhere(inbox ? "x,completed,audio" : "from m,open,audio", third, "m", "b");
    }

    [Theory]
    [InlineData("b", "m", "x")]
    [InlineData("b", "x", "m")]
    [InlineData("m", "x", "b")]
    [InlineData("m", "b", "x")]
    [InlineData("x", "b", "m")]
    [InlineData("x", "m", "b")]
    public void DeletionAndEditWithOneDateEndTheSameOnEveryDevice(string edits, string deletes, string third)
    {
        ShareOneEntry(edits, deletes, third);
        Edit(edits, 1);
        Delete(deletes, 1);
        Sync(edits, 2);
        Sync(third, 3);

        // The greater device ID wins. An entry that stays is complete, dated right after the deletion.
        var stays = string.CompareOrdinal(edits, deletes) > 0;
        AssertEverywhere(stays ? "edited,open,audio" : "missing", third, deletes, edits);
        if (stays) Assert.All([edits, deletes, third], name => Assert.Equal(Start.AddMinutes(1).AddMilliseconds(1), this[name].Entry.ContentUpdatedAt));
    }

    [Fact]
    public void ChangeNotSentYetTakesPartInTheTie()
    {
        ShareOneEntry("b", "m");
        Edit("m", 1, "from m");
        Edit("b", 1, "from b");
        Sync("b", 2);
        // The winner is on this device and reaches the folder in the same pass.
        Sync("m", 3);
        Assert.Equal("from m,open,audio", Show("m"));
        AssertEverywhere("from m,open,audio", "m", "b");
    }

    [Fact]
    public void PassesThatEndBeforeTheirProgressIsSavedWriteEveryFileOnce()
    {
        this["pc"].Entry = Dictation();
        this["pc"].State.ExplicitDeletions[Guid.NewGuid().ToString()] = Start.AddSeconds(-1.0005);
        for (var i = 0; i < 3; i++) Sync("pc", i, save: false);
        Assert.Equal(4, Files.Length);
        Assert.Equal(0, Sync("pc", 4).OperationsWritten);

        // The other device receives the entry and saves it, but not its progress.
        var received = Sync("other", 5, save: false).Records!;
        this["other"].Records = received;
        Assert.Equal(0, Sync("other", 6).OperationsWritten);
        Assert.Equal(4, Files.Length);
    }

    [Fact]
    public void PassCanceledWhileSendingDoesNotRepeatFilesNorLoseTheDeletion()
    {
        ShareOneEntry("pc", "other");
        Delete("pc", 1);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        for (var i = 0; i < 3; i++) Assert.ThrowsAny<OperationCanceledException>(() => Sync("pc", 2, cancellationToken: canceled.Token));
        AssertEverywhere("missing", "pc", "other");
        Assert.Single(Files, file => Is(file, "delete"));
    }

    [Fact]
    public void RaisedPartsOfAnUnsavedPassAreNotSentAgain()
    {
        ShareOneEntry("origin", "other");
        Delete("origin", 1);
        Sync("origin", 1);
        Edit("other", 2);
        Sync("other", 3, save: false);
        var files = Files.Length;
        AssertEverywhere("edited,open,audio", "other", "origin");
        Assert.Equal(files, Files.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditMadeWhileAPassRunsIsSentAfterwards(bool otherPartArrives)
    {
        ShareOneEntry("pc", "other");
        if (otherPartArrives) SetInbox("other", 1, "completed");
        Sync("other", 1);
        // As the app does it: a pass whose History changed meanwhile only keeps what it sent.
        var before = this["pc"].State;
        var result = Sync("pc", 2, save: false);
        Edit("pc", 1.9);
        foreach (var (key, version) in result.Published) before.ExportedVersions[key] = version;
        AssertEverywhere(otherPartArrives ? "edited,completed,audio" : "edited,open,audio", "pc", "other");
    }

    [Fact]
    public void TimesBetweenTwoMillisecondsChangeNothing()
    {
        this["pc"].Entry = Dictation() with { Timestamp = Start.AddHours(-1).AddTicks(6789), InboxUpdatedAt = Start.AddTicks(6789), ContentUpdatedAt = Start.AddTicks(6789) };
        Assert.Null(Sync("pc", 1).Records);
        AssertEverywhere("x,open,audio", "pc", "other");
        Delete("pc", 1.00001);
        AssertEverywhere("missing", "pc", "other");
    }

    [Fact]
    public void EntriesCleanedUpHereStayAway()
    {
        ShareOneEntry("origin", "other", "third");
        this["third"].Records = [];
        this["origin"].Records = [];
        AssertEverywhere("missing", "origin", "third");
        SetInbox("other", 1, "completed");
        Sync("other", 2);
        AssertEverywhere("missing", "origin", "third");
        Assert.Equal("x,completed,audio", Show("other"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecordingTheFolderLostIsDescribedAgainOnceItsFileCanBeCopied(bool isReadable)
    {
        ShareOneEntry("origin", "other", "third");
        this["other"].HasRecording = isReadable;
        Delete("origin", 1);
        Sync("origin", 1);
        Sync("third", 2);
        Directory.Delete(Path.Join(Folder, "typewhisper-sync", "assets"), recursive: true);
        var descriptions = Files.Count(file => Is(file, "audio"));
        Edit("other", 3);
        Sync("other", 4);
        Assert.Equal(descriptions + (isReadable ? 1 : 0), Files.Count(file => Is(file, "audio")));
        if (!isReadable)
        {
            foreach (var name in new[] { "origin", "third" }) { Sync(name, 5); Assert.Equal("edited,open,no audio", Show(name)); }
            this["other"].HasRecording = true;
            Sync("other", 6);
            Assert.Equal(descriptions + 1, Files.Count(file => Is(file, "audio")));
        }
        AssertEverywhere("edited,open,audio", "origin", "third");
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("other")]
    public void DeviceWithTheRecordingPutsItBackWithoutDescribingItAgain(string holder)
    {
        ShareOneEntry("origin", "other");
        Directory.Delete(Assets, recursive: true);
        Sync("third", 1);
        Assert.Equal("x,open,no audio", Show("third"));
        this[holder].AudioSync = false;
        Sync(holder, 2);
        Assert.False(Directory.Exists(Assets));
        this[holder].AudioSync = true;
        this[holder].HasRecording = false;
        Sync(holder, 3);
        Assert.False(Directory.Exists(Assets));
        this[holder].HasRecording = true;
        var files = Files.Length;
        Sync(holder, 4);
        Assert.Equal(files, Files.Length);
        AssertEverywhere("x,open,audio", "third", "origin", "other");
    }

    [Fact]
    public void RecordingDescribedAgainByADeviceWithoutItIsPutBackByOneThatHasIt()
    {
        ShareOneEntry("origin", "holder");
        Directory.Delete(Assets, recursive: true);
        Sync("edits", 1);
        Delete("origin", 2);
        Sync("origin", 2);
        Edit("edits", 3);
        Sync("edits", 4);
        Assert.Equal(2, Files.Count(file => Is(file, "audio")));
        Sync("holder", 5);
        AssertEverywhere("edited,open,audio", "edits", "origin", "holder");
    }

    [Fact]
    public void RecordingOfAnEntryWhoseDeletionJustArrivedIsNotPutBack()
    {
        ShareOneEntry("origin", "other");
        Delete("origin", 1);
        Sync("origin", 1);
        Directory.Delete(Assets, recursive: true);
        AssertEverywhere("missing", "other", "origin");
        Assert.False(Directory.Exists(Assets));
    }

    // The text went out while the recording could not be read. The deletion arrives in the pass that could send it, or
    // is already there but dated slightly ahead.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecordingThatWasNeverSentStaysAwayWhenTheDeletionOfItsEntryArrives(bool isHeldBack)
    {
        this["origin"].Entry = Dictation();
        this["origin"].HasRecording = false;
        Sync("origin", 0); Sync("other", 0.1);
        this["origin"].HasRecording = true;
        Delete("other", isHeldBack ? 9 : 1);
        Sync("other", 1);
        Sync("origin", 2);
        Assert.False(Directory.Exists(Assets));
        Assert.DoesNotContain(Files, file => Is(file, "audio"));
        AssertEverywhere("missing", "origin", "other");
        Assert.False(Directory.Exists(Assets));
    }

    [Fact]
    public void RecordingThatCouldNotBeReadAtFirstIsSentLater()
    {
        this["origin"].Entry = Dictation();
        this["origin"].HasRecording = false;
        Sync("origin", 0); Sync("other", 0.1);
        this["origin"].HasRecording = true;
        AssertEverywhere("x,open,audio", "origin", "other");
    }

    [Fact]
    public void AudioRememberedByAnEarlierVersionIsNotSentAgain()
    {
        ShareOneEntry("origin", "other");
        foreach (var name in new[] { "origin", "other" })
        {
            var key = HistoryFolderSync.ItemId(this[name].Id) + "#audio";
            this[name].State.ExportedVersions[key] = this[name].State.ExportedVersions[key].Split('@')[0];
        }
        AssertEverywhere("x,open,audio", "origin", "other");
    }

    [Fact]
    public void RaisedAudioIsDescribedAlsoWhileAudioSyncIsOff()
    {
        ShareOneEntry("origin", "other", "third");
        this["other"].AudioSync = false;
        Delete("origin", 1);
        Sync("origin", 1);
        Edit("other", 2);
        Sync("other", 3);
        Assert.Equal(2, Files.Count(file => Is(file, "audio")));
        AssertEverywhere("edited,open,audio", "other", "origin", "third");
    }

    // Both devices describe the audio, and either description can win.
    [Theory]
    [InlineData("a", "z")]
    [InlineData("z", "a")]
    public void DeviceThatDescribesAudioItIsWaitingForStillReceivesIt(string edits, string waits)
    {
        this["origin"].Entry = Dictation();
        Sync("origin", 0);
        Sync(edits, 0.1);
        var deliver = HoldBackAudioFile();
        Sync(waits, 0.2);
        Delete("origin", 1);
        Sync("origin", 1);
        this[edits].HasRecording = false;
        Edit(edits, 2);
        foreach (var name in new[] { waits, edits, waits }) Sync(name, 3);
        Assert.Equal("edited,open,no audio", Show(waits));
        deliver();
        AssertEverywhere("edited,open,audio", waits, edits, "origin");
    }

    private Action HoldBackAudioFile()
    {
        var file = Directory.GetFiles(Path.Join(Folder, "typewhisper-sync", "assets"), "*.wav", SearchOption.AllDirectories).Single();
        File.Move(file, file + ".later");
        return () => File.Move(file + ".later", file);
    }

    [Fact]
    public void InboxNobodyUsedIsNotRaisedOverARealState()
    {
        this["pc"].Entry = Dictation() with { InboxState = null, InboxKind = null, InboxUpdatedAt = null };
        Sync("pc", 0);
        Sync("other", 0.1);
        Delete("other", 1);
        Sync("other", 1);
        Edit("pc", 2);
        Sync("pc", 3);
        Assert.Single(Files, file => Is(file, "inbox"));
        AddFile("aa-phone", "inbox", json => (json["updatedAt"], json["historyInbox"]!["updatedAt"], json["historyInbox"]!["state"]) = (Time(1.0001), Time(1.0001), "open"));
        AssertEverywhere("edited,open,audio", "pc", "other");
    }

    [Fact]
    public void TextWithADateYearsAheadYieldsToACurrentChange()
    {
        ShareOneEntry("pc", "other");
        this["pc"].Entry = this["pc"].Entry with { FinalText = "from a wrong clock", ContentUpdatedAt = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc) };
        Sync("pc", 1);
        Edit("other", 2);
        AssertEverywhere("edited,open,audio", "other", "pc");
    }

    // Clocks that run ahead --------------------------------------------------------------------------

    // "sender" deleted the entry with a clock three minutes ahead. It came back on the PC, which knows the deletion.
    private void ReturnAfterDeletionDatedAhead()
    {
        ShareOneEntry("pc", "sender", "third");
        var returned = this["pc"].Entry;
        Delete("sender", 4);
        foreach (var name in new[] { "sender", "pc", "third" }) Sync(name, 1);
        Assert.Equal(["missing", "missing", "missing"], new[] { "pc", "sender", "third" }.Select(Show));
        this["pc"].Entry = returned;
        Sync("pc", 1.5);
        Assert.Equal("x,open,audio", Show("pc"));
    }

    [Fact]
    public void EditOfAnEntryThatCameBackOutranksADeletionDatedAhead()
    {
        ReturnAfterDeletionDatedAhead();
        Edit("pc", 2);
        AssertEverywhere("edited,open,audio", "pc", "sender", "third", "new");
    }

    [Fact]
    public void DeletionOfAnEntryThatCameBackOutranksADeletionDatedAhead()
    {
        ReturnAfterDeletionDatedAhead();
        this["third"].Entry = this["pc"].Entry;
        Delete("pc", 2);
        AssertEverywhere("missing", "pc", "sender", "third", "new");
        // One deletion each, although the date the user's deletion was recorded with is older than the first one.
        Assert.Equal(2, Files.Count(file => Is(file, "delete")));
    }

    [Fact]
    public void DeletionSentByAPassThatWasNotSavedIsSentOnce()
    {
        ReturnAfterDeletionDatedAhead();
        Delete("pc", 2);
        Sync("pc", 2, save: false);
        AssertEverywhere("missing", "pc", "sender", "third");
        Assert.Equal(2, Files.Count(file => Is(file, "delete")));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EditAfterAPassThatWasNotSavedOutranksWhatThatPassSent(bool publishedKept, bool editedAgain)
    {
        ReturnAfterDeletionDatedAhead();
        Edit("pc", 2);
        var result = Sync("pc", 2, save: false);
        if (publishedKept) foreach (var (key, version) in result.Published) this["pc"].State.ExportedVersions[key] = version;
        var texts = Files.Count(file => Is(file, "content"));
        if (editedAgain) Edit("pc", 2.5, "again");
        AssertEverywhere(editedAgain ? "again,open,audio" : "edited,open,audio", "pc", "sender", "third");
        Assert.Equal(texts + (editedAgain ? 1 : 0), Files.Count(file => Is(file, "content")));
    }

    // The PC's clock was ten minutes ahead when it carried out the deletion, and is right again when an edit made before
    // the date of the deletion arrives. The entry must not come back on this PC while all others delete it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletionCarriedOutWhileTheClockWasAheadCountsAtOnce(bool isReceived)
    {
        ShareOneEntry("pc", "sender", "third");
        Delete(isReceived ? "sender" : "pc", 12);
        if (isReceived) Sync("sender", 12);
        Sync("pc", 12);
        Assert.Equal("missing", Show("pc"));
        Edit("third", 2);
        Sync("third", 2);

        for (var minute = 3; minute < 5; minute++)
        {
            var result = Sync("pc", minute);
            Assert.Equal(("missing", 0, 0), (Show("pc"), result.OperationsWritten, result.ChangesApplied));
        }
        AssertEverywhere("missing", "pc", "sender", "third", "new");
    }

    [Fact]
    public void DeletionDatedAheadThatWasNotCarriedOutHereWaits()
    {
        ShareOneEntry("pc", "sender", "third");
        Delete("sender", 12);
        Sync("sender", 12);
        // Reading it before its time does not count as carrying it out.
        Sync("pc", 1);
        Edit("third", 2);
        Sync("third", 2);
        foreach (var name in new[] { "pc", "late" })
        {
            Sync(name, 3);
            Assert.StartsWith("edited", Show(name));
        }
        AssertEverywhere("missing", "pc", "late", "sender", "third");
    }

    [Fact]
    public void EntryRestoredBeforeTheDateOfItsDeletionStaysAndTakesEdits()
    {
        ShareOneEntry("pc", "third");
        var entry = this["pc"].Entry;
        Delete("pc", 12);
        Sync("pc", 12);
        this["pc"].Entry = entry with { RestoredAt = Start.AddMinutes(2) };
        Edit("third", 3);
        Sync("third", 3);
        var files = Files.Length;

        Sync("pc", 4);

        Assert.Equal("edited,open,audio", Show("pc"));
        // It is dated after the deletion only once that counts.
        Assert.Equal(files, Files.Length);
        AssertEverywhere("edited,open,audio", "pc", "third", "new");
    }

    [Theory]
    [InlineData(0, "missing")]
    [InlineData(1, "edited")]
    public void DeletionMoreThanADayAheadStillWaits(int milliseconds, string expected)
    {
        ShareOneEntry("pc", "third");
        var minute = 3 + 24 * 60 + milliseconds / 60000d;
        Delete("pc", minute);
        Sync("pc", minute);
        Edit("third", 2);
        Sync("third", 2);
        Sync("pc", 3);
        Assert.StartsWith(expected, Show("pc"));
    }

    // Windows 1.3.1 deleted the entry while the clock was ahead, and is updated afterwards.
    [Fact]
    public void DeletionCarriedOutByAnEarlierVersionWhileTheClockWasAheadCountsAtOnce()
    {
        ShareOneEntry("third");
        var id = this["third"].Id.ToString();
        AddFile("pc", "content", json => (json["kind"], json["historyComponent"], json["historyContent"], json["updatedAt"], json["deletedAt"], json["operationId"]) =
            ("delete", null, null, Time(12), Time(12), "DELETED"));
        this["pc"].State = CloudFolderSyncJson.Deserialize<HistorySyncState>($$"""
            {"enabled":true,"historyDeviceId":"{{Guid.NewGuid()}}","appliedOperationIds":["DELETED"],"explicitDeletions":{"{{id}}":"{{Time(12)}}"},
             "exportedVersions":{"history:{{id}}#content":"{{Time(-60)}}","history:{{id}}#delete":"{{Time(12)}}"},"devices":{},"lastSyncAt":"{{Time(12)}}"}
            """)!;
        Edit("third", 2);
        Sync("third", 2);

        Sync("pc", 3);

        Assert.Equal("missing", Show("pc"));
        AssertEverywhere("missing", "pc", "third", "new");
    }

    // The deletion was made while this PC was off, so its edit is older and must not bring the entry back.
    [Fact]
    public void EditMadeBeforeTheDeletionWasReceivedDoesNotOutbidIt()
    {
        ShareOneEntry("pc", "sender", "third");
        Delete("sender", 4);
        Sync("sender", 1);
        Edit("pc", 2);
        AssertEverywhere("missing", "pc", "sender", "third");
    }
}
