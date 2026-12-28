using System.Text.Json.Nodes;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.Sync;
using Xunit;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>History sync passes between two PCs with real audio stores, up to the saved History.</summary>
public sealed class HistorySyncAudioTests : IDisposable
{
    private const string Old = "11111111-2222-4333-8444-555555555555";
    private const string New = "22222222-2222-4333-8444-555555555555";
    private const string Local = "33333333-2222-4333-8444-555555555555";
    private static readonly DateTime Now = new(2026, 9, 30, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Join(Path.GetTempPath(), "typewhisper-history-sync-audio-" + Guid.NewGuid().ToString("N"));
    private string Folder => Path.Join(_root, "shared");

    public HistorySyncAudioTests() => Directory.CreateDirectory(Folder);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void AudioReceivedTogetherWithADeletionIsKept()
    {
        var (sender, receiver) = SharedEntry();
        var removed = receiver.AudioPath(Old)!;
        SendReplacement(sender);

        Assert.True(receiver.Pass(Now.AddMinutes(4)));

        Assert.Equal([New], receiver.Ids);
        Assert.NotNull(receiver.AudioPath(New));
        Assert.Equal(File.ReadAllBytes(sender.AudioPath(New)!), File.ReadAllBytes(receiver.AudioPath(New)!));
        Assert.False(File.Exists(removed));
        Assert.Null(receiver.History.AudioCleanupError);
    }

    [Fact]
    public void FailedSaveKeepsTheOldAudioAndReceivesTheNewOneAgain()
    {
        var (sender, receiver) = SharedEntry();
        var old = receiver.AudioPath(Old)!;
        SendReplacement(sender);

        Assert.False(receiver.Pass(Now.AddMinutes(4), () =>
        {
            File.Move(receiver.HistoryPath, receiver.HistoryPath + ".original");
            Directory.CreateDirectory(receiver.HistoryPath);
        }));
        Assert.Equal([Old], receiver.Ids);
        // The copy received in vain is gone, so failing passes do not pile up audio.
        Assert.Equal([old], receiver.AudioFiles);
        Assert.Equal(old, receiver.AudioPath(Old));

        Directory.Delete(receiver.HistoryPath);
        File.Move(receiver.HistoryPath + ".original", receiver.HistoryPath);
        Assert.True(receiver.Pass(Now.AddMinutes(5)));
        Assert.Equal([New], receiver.Ids);
        Assert.NotNull(receiver.AudioPath(New));
        Assert.False(File.Exists(old));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EndingTheAppAroundTheSaveLosesNoAudio(bool saved)
    {
        var (sender, receiver) = SharedEntry();
        SendReplacement(sender);
        var state = receiver.State;
        var oldAudio = receiver.History.Records.Single().AudioFileName;
        var directory = Path.Join(_root, "ended");
        Assert.True(receiver.Pass(Now.AddMinutes(4), () => CopyDirectory(receiver.Directory, directory)));
        // At this point both recordings are on disk and journaled, and the sync state is not saved yet.
        var indexPath = Path.Join(directory, "audio", "index.json");
        var index = JsonNode.Parse(File.ReadAllText(indexPath))!;
        index["Pending"]!.AsArray().Add(oldAudio);
        File.WriteAllText(indexPath, index.ToJsonString());
        if (saved) File.Copy(receiver.HistoryPath, Path.Join(directory, "history.json"), true);

        var restarted = new Pc(this, "pc-receiver", directory) { State = state };

        Assert.Equal([saved ? New : Old], restarted.Ids);
        Assert.NotNull(restarted.AudioPath(saved ? New : Old));
        Assert.True(restarted.Pass(Now.AddMinutes(5)));
        Assert.Equal([New], restarted.Ids);
        Assert.Equal(restarted.AudioPath(New), Assert.Single(restarted.AudioFiles));
    }

    [Fact]
    public void AudioSharedByADeletedAndANewEntryStays()
    {
        var (_, receiver) = SharedEntry();
        var audio = receiver.AudioPath(Old)!;
        var snapshot = receiver.History.Records;

        Assert.True(receiver.History.TryApplySync(snapshot, [snapshot[0] with { Id = New }]));

        Assert.Equal([New], receiver.Ids);
        Assert.Equal(audio, receiver.AudioPath(New));
    }

    [Fact]
    public void AudioCleanedUpBeforeTheSaveIsReceivedAgain()
    {
        var (sender, receiver) = SharedEntry();
        SendReplacement(sender);
        // A dictation that may not be saved leaves History as it was, but settles the audio not used by any entry.
        var allowed = true;
        Assert.False(receiver.Pass(Now.AddMinutes(4), () => Assert.True(receiver.History.TryAddRecordWithAudio(
            Entry(Local, Now.AddMinutes(4)), [0, 0.5f], 16000, () => true, maySaveHistory: () => allowed && !(allowed = false)).Suppressed)));
        Assert.Equal([Old], receiver.Ids);
        Assert.NotNull(receiver.AudioPath(Old));

        Assert.True(receiver.Pass(Now.AddMinutes(5)));
        Assert.Equal([New], receiver.Ids);
        Assert.NotNull(receiver.AudioPath(New));
    }

    [Fact]
    public void DictationSavedDuringThePassIsKeptAndTheAudioReceivedAgain()
    {
        var (sender, receiver) = SharedEntry();
        SendReplacement(sender);
        Assert.False(receiver.Pass(Now.AddMinutes(4), () => receiver.Dictate(Local, Now.AddMinutes(4), seed: 3)));
        Assert.Equal([Local, Old], receiver.Ids);

        Assert.True(receiver.Pass(Now.AddMinutes(5)));
        Assert.Equal([Local, New], receiver.Ids);
        Assert.NotNull(receiver.AudioPath(Local));
        Assert.NotNull(receiver.AudioPath(New));
    }

    [Fact]
    public void DictationSavedDuringAPassThatOnlyDeletesIsKept()
    {
        var (sender, receiver) = SharedEntry();
        sender.Delete(Old, Now.AddMinutes(1));
        Assert.True(sender.Pass(Now.AddMinutes(3)));

        Assert.False(receiver.Pass(Now.AddMinutes(4), () => receiver.Dictate(Local, Now.AddMinutes(4), seed: 3)));
        Assert.Equal([Local, Old], receiver.Ids);
        Assert.True(receiver.Pass(Now.AddMinutes(5)));
        Assert.Equal([Local], receiver.Ids);
        Assert.NotNull(receiver.AudioPath(Local));
    }

    [Fact]
    public void DictationSavedWhileTheResultIsTakenOverIsKept()
    {
        var (sender, receiver) = SharedEntry();
        SendReplacement(sender);
        var dictated = false;
        // The first change the pass saves is where a dictation on another thread can get in between.
        receiver.History.RecordsChanged += () =>
        {
            if (dictated) return;
            dictated = true;
            receiver.Dictate(Local, Now.AddMinutes(4), seed: 3);
        };

        Assert.True(receiver.Pass(Now.AddMinutes(4)));

        Assert.True(dictated);
        Assert.Equal([Local, New], receiver.Ids);
        Assert.NotNull(receiver.AudioPath(Local));
        Assert.NotNull(receiver.AudioPath(New));
    }

    [Fact]
    public void SyncContinuesAfterTheDeletionOfAnEntryWhoseAudioIsGone()
    {
        var (sender, receiver) = SharedEntry();
        receiver.LoseAudio(Old);
        sender.Delete(Old, Now.AddMinutes(1));
        Assert.True(sender.Pass(Now.AddMinutes(1)));
        sender.Dictate(New, Now.AddMinutes(2), seed: 2);
        Assert.True(sender.Pass(Now.AddMinutes(2)));
        sender.Change(New, record => record with { FinalText = "edited", ContentUpdatedAt = Now.AddMinutes(3) });
        Assert.True(sender.Pass(Now.AddMinutes(3)));
        receiver.Dictate(Local, Now.AddMinutes(4), seed: 3);

        // Everything that arrived since the deletion is taken over, and the PC's own entries reach the others.
        Assert.True(receiver.Pass(Now.AddMinutes(5)));
        Assert.Equal([Local, New], receiver.Ids);
        Assert.Equal("edited", receiver.History.Records[1].FinalText);
        Assert.NotNull(receiver.AudioPath(New));
        Assert.Null(receiver.History.AudioCleanupError);
        Assert.True(sender.Pass(Now.AddMinutes(6)));
        Assert.Equal([Local, New], sender.Ids);
        Assert.NotNull(sender.AudioPath(Local));
    }

    [Fact]
    public void TextAndInboxAreTakenOverWhileTheAudioIndexCannotBeRead()
    {
        var (sender, receiver) = SharedEntry();
        Assert.True(sender.History.TryAddRecord(Entry(New, Now.AddMinutes(1))));
        sender.Change(Old, record => record with { InboxState = "open", InboxUpdatedAt = Now.AddMinutes(1) });
        Assert.True(sender.Pass(Now.AddMinutes(1)));
        var audio = receiver.History.Records.Single().AudioFileName;
        receiver.BreakAudioIndex();

        Assert.True(receiver.Pass(Now.AddMinutes(2)));

        Assert.Equal([New, Old], receiver.Ids);
        Assert.Equal("open", receiver.History.Records[1].InboxState);
        Assert.Equal(audio, receiver.History.Records[1].AudioFileName);
        Assert.Single(receiver.AudioFiles);
    }

    [Fact]
    public void DeletionOfAnEntryWithAudioWaitsWhileTheAudioIndexCannotBeRead()
    {
        var (sender, receiver) = SharedEntry();
        sender.Delete(Old, Now.AddMinutes(1));
        Assert.True(sender.History.TryAddRecord(Entry(New, Now.AddMinutes(1))));
        Assert.True(sender.Pass(Now.AddMinutes(1)));
        var repair = receiver.BreakAudioIndex();

        Assert.False(receiver.Pass(Now.AddMinutes(2)));
        Assert.Equal([Old], receiver.Ids);
        Assert.Single(receiver.AudioFiles);

        repair();
        Assert.True(receiver.Pass(Now.AddMinutes(3)));
        Assert.Equal([New], receiver.Ids);
        Assert.Empty(receiver.AudioFiles);
    }

    [Fact]
    public void SyncedChangesAreSavedWithoutAnAudioStore()
    {
        var directory = Path.Join(_root, "legacy");
        Directory.CreateDirectory(directory);
        foreach (var name in new[] { "removed.wav", "shared.wav" }) File.WriteAllText(Path.Join(directory, name), name);
        var history = new HistoryService(Path.Join(_root, "legacy.json"), directory);
        Assert.True(history.TryAddRecord(Entry(Old, Now) with { AudioFileName = "removed.wav" }));
        Assert.True(history.TryAddRecord(Entry(Local, Now) with { AudioFileName = "shared.wav" }));

        // The entry that stays may spell its file differently.
        Assert.True(history.TryApplySync(history.Records, [Entry(New, Now), Entry(Local, Now) with { AudioFileName = "Shared.wav" }]));

        Assert.Equal([New, Local], history.Records.Select(record => record.Id));
        Assert.Equal(["shared.wav"], Directory.GetFiles(directory).Select(Path.GetFileName));
    }

    [Fact]
    public void AudioNameInAnotherSpellingIsNeitherNewNorRemoved()
    {
        var (_, receiver) = SharedEntry();
        var snapshot = receiver.History.Records;
        var name = snapshot[0].AudioFileName!;

        Assert.True(receiver.History.TryApplySync(snapshot, [snapshot[0] with { AudioFileName = "history-" + name[8..40].ToUpperInvariant() + ".wav" }]));

        Assert.Single(receiver.AudioFiles);
        Assert.NotNull(receiver.History.ResolveAudioPath(name));
        Assert.NotNull(receiver.AudioPath(Old));

        // The copy still goes with its entry.
        Assert.True(receiver.History.TryApplySync(receiver.History.Records, []));
        Assert.Empty(receiver.AudioFiles);
    }

    // The sender and the receiver both hold one entry with its audio.
    private (Pc Sender, Pc Receiver) SharedEntry()
    {
        var sender = new Pc(this, "pc-sender");
        var receiver = new Pc(this, "pc-receiver");
        sender.Dictate(Old, Now.AddMinutes(-10), seed: 1);
        Assert.True(sender.Pass(Now.AddMinutes(-5)));
        Assert.True(receiver.Pass(Now.AddMinutes(-4)));
        Assert.NotNull(receiver.AudioPath(Old));
        return (sender, receiver);
    }

    private static void SendReplacement(Pc sender)
    {
        sender.Delete(Old, Now.AddMinutes(1));
        sender.Dictate(New, Now.AddMinutes(2), seed: 2);
        Assert.True(sender.Pass(Now.AddMinutes(3)));
    }

    private static TranscriptionRecord Entry(string id, DateTime at) => new()
    {
        Id = id, Timestamp = at, CreatedAt = at, RawText = id, FinalText = id, SourceKind = "dictation", DurationSeconds = 1
    };

    private static void CopyDirectory(string source, string target)
    {
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Join(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }
    }

    private sealed class Pc
    {
        private readonly HistorySyncAudioTests _test;
        private readonly string _transport;

        public Pc(HistorySyncAudioTests test, string transport, string? directory = null)
        {
            _test = test;
            _transport = transport;
            Directory = directory ?? Path.Join(test._root, transport);
            System.IO.Directory.CreateDirectory(Directory);
            History = new HistoryService(HistoryPath, audioStore: new HistoryAudioStore(Path.Join(Directory, "audio")));
        }

        public string Directory { get; }
        public string HistoryPath => Path.Join(Directory, "history.json");
        public HistoryService History { get; }
        public HistorySyncState State { get; set; } = new() { Enabled = true, AudioEnabled = true };
        public string[] Ids => [.. History.Records.Select(record => record.Id)];
        public string[] AudioFiles => System.IO.Directory.GetFiles(Path.Join(Directory, "audio"), "*.wav");
        public string? AudioPath(string id) => History.ResolveAudioPath(History.Records.Single(record => record.Id == id).AudioFileName);

        public void Dictate(string id, DateTime at, int seed) => Assert.True(
            History.TryAddRecordWithAudio(Entry(id, at), [0, 0.01f * seed, -0.01f * seed], 16000, () => true) is { Saved: true, Warning: null });

        public void Change(string id, Func<TranscriptionRecord, TranscriptionRecord> change) =>
            Assert.True(History.TryReplaceRecord(change(History.Records.Single(record => record.Id == id))));

        // Returns how to repair it.
        public Action BreakAudioIndex()
        {
            var path = Path.Join(Directory, "audio", "index.json");
            var index = File.ReadAllText(path);
            File.WriteAllText(path, "broken");
            return () => File.WriteAllText(path, index);
        }

        // Leaves the entry as History sync did up to 1.3.1: its audio is neither on disk nor in the ownership index.
        public void LoseAudio(string id)
        {
            File.Delete(AudioPath(id)!);
            var path = Path.Join(Directory, "audio", "index.json");
            var index = JsonNode.Parse(File.ReadAllText(path))!;
            Assert.True(index["Owned"]!.AsObject().Remove(History.Records.Single(record => record.Id == id).AudioFileName!));
            File.WriteAllText(path, index.ToJsonString());
        }

        public void Delete(string id, DateTime at)
        {
            Assert.True(History.TryDeleteRecords([id]));
            State.ExplicitDeletions[id] = at;
        }

        // One pass as the app runs it: the sync state only advances once the merged History is saved.
        public bool Pass(DateTime now, Action? beforeSave = null)
        {
            var snapshot = History.Records;
            var state = CloudFolderSyncJson.Deserialize<HistorySyncState>(CloudFolderSyncJson.Serialize(State))!;
            var audio = new HistorySyncAudioAccess(record => History.ResolveAudioPath(record.AudioFileName),
                (path, sha256, bytes) => History.ImportSyncedAudio(path, sha256, bytes), Now.AddHours(-1));
            var result = HistoryFolderSync.Sync(_test.Folder, _transport, state, snapshot, _transport, "1", now, default, audio);
            beforeSave?.Invoke();
            if (result.Records is { } merged && !History.TryApplySync(snapshot, merged))
            {
                History.RetryAudioCleanup();
                return false;
            }
            State = state;
            return true;
        }
    }
}
