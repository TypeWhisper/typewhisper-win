using System.Text.Json;
using System.Text.Json.Nodes;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.Sync;
using Xunit;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>PCs with real profiles that move between sync folders which other devices keep using.</summary>
public sealed class CloudFolderChangeTests : SyncFolderTestBase
{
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

    // Turning audio sync on again starts with new recordings, but what was synced before still belongs to the History.
    [Fact]
    public async Task AudioSyncedBeforeAudioSyncWasOffReachesEveryNewFolder()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var own = one.Dictate("own", 1);
        var received = two.Dictate("received", 2);
        await PassAsync(one, two, one);
        one.Entries.Change(state => state.AudioEnabled = false);
        var never = one.Dictate("never shared", 3);
        await one.PassAsync();
        one.Entries.Change(state => { state.AudioEnabled = true; state.AudioSince = Start.AddMinutes(10); });

        foreach (var (name, folder) in new[] { ("three", B), ("four", Path.Join(Root, "c")) })
        {
            Directory.CreateDirectory(folder);
            await one.ChooseAsync(folder);
            await one.PassAsync();
            var other = await StartAsync(name, folder);
            await other.PassAsync();
            Assert.Equal(one.Audio(own), other.Audio(own));
            Assert.Equal(one.Audio(received), other.Audio(received));
            Assert.Null(other[never].AudioFileName);
            await AssertQuietAsync(folder, one, other);
        }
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

    // The deletion was made while the clock was ten minutes ahead. In a folder this PC returns to, its own earlier file
    // comes from another device id and is not sent again, but still counts at once.
    [Fact]
    public async Task AnOwnDeletionDatedAheadCountsAtOnceInAFolderThisPcReturnsTo()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var id = one.Dictate("shared", 1);
        await PassAsync(one, two);
        one.Delete(id);
        one.Entries.Change(state => state.ExplicitDeletions[id] = DateTime.UtcNow.AddMinutes(10));
        await one.PassAsync();
        await one.ChooseAsync(B);
        await one.PassAsync();
        two.Edit(id, "edited", DateTime.UtcNow);
        await two.PassAsync();

        await one.ChooseAsync(A);
        for (var pass = 0; pass < 2; pass++)
        {
            await one.PassAsync();
            Assert.Equal("", one.Texts);
        }
    }

    // The history file cannot be written, so what the folder holds does not reach this PC before it leaves.
    [Fact]
    public async Task ChangingTheFolderSaysThatReceivedEntriesWereNotSaved()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        one.Dictate("own", 1);
        await PassAsync(one, two);
        two.Dictate("received", 2);
        await two.PassAsync();
        one.BeforeSave = one.BlockHistory;

        Assert.False(await one.Runner.ChangeFolderAsync(B, enabled: true));

        Assert.Equal("own", one.Texts);
        Assert.Equal(HistoryFolderSyncOutcome.NotSaved, one.Passes[^1].History?.Outcome);
    }

    // After 90 days a deletion is forgotten. The entry came back meanwhile and is deleted again while the pass runs.
    [Fact]
    public async Task ADeletionDuringAPassOutlivesTheExpiredOneOfTheSameEntry()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        await PassAsync(one, two);
        var id = Guid.NewGuid().ToString();
        one.Entries.Change(state => state.ExplicitDeletions[id] = DateTime.UtcNow.AddDays(-91));
        two.Dictate("received", 1);
        await two.PassAsync();
        var again = DateTime.UnixEpoch.AddSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        one.History.RecordsChanged += () => one.Entries.Change(state => state.ExplicitDeletions[id] = again);

        await one.PassAsync();

        Assert.Equal("received", one.Texts);
        Assert.Equal(again, one.Entries.State.ExplicitDeletions[id]);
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
    [InlineData(SmallId)]
    [InlineData(LargeId)]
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

    // An edit after a deletion can leave the text dated only 1 ms after the deletion.
    [Theory]
    [InlineData(SmallId, true)]
    [InlineData(LargeId, true)]
    [InlineData(SmallId, false)]
    [InlineData(LargeId, false)]
    public async Task AnEntryThatOutlivedItsDeletionByAMillisecondStaysInEveryNewFolder(string transport, bool deletionIsThereFirst)
    {
        var c = Directory.CreateDirectory(Path.Join(Root, "c")).FullName;
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var id = one.Dictate("before", 1);
        await PassAsync(one, two);
        var deletedAt = Start.AddMinutes(30);
        SendDeletion(A, id, transport, deletedAt);
        SendFromMac(A, id, "mac", deletedAt.AddMilliseconds(1), "edited");
        await PassAsync(one, two);
        Assert.Equal(("edited", "edited"), (one.Texts, two.Texts));

        // From one PC to the next, through two folders that know the deletion as well.
        var three = await MoveAsync(one, B, "three");
        var four = await MoveAsync(three, c, "four");

        Assert.Equal(("edited", "edited", "edited"), (one.Texts, three.Texts, four.Texts));
        Assert.Equal(deletedAt.AddMilliseconds(1), four[id].ContentUpdatedAt);

        async Task<Pc> MoveAsync(Pc pc, string folder, string next)
        {
            if (deletionIsThereFirst) SendDeletion(folder, id, transport, deletedAt);
            await pc.ChooseAsync(folder);
            await pc.PassAsync();
            if (!deletionIsThereFirst) SendDeletion(folder, id, transport, deletedAt);
            var receiver = await StartAsync(next, folder);
            await PassAsync(receiver, pc);
            await AssertQuietAsync(folder, pc, receiver);
            return receiver;
        }
    }

    [Theory]
    [InlineData(SmallId)]
    [InlineData(LargeId)]
    public async Task ATextRightAfterAnEmptyFileStaysNewerThanItForEarlierVersions(string transport)
    {
        var c = Directory.CreateDirectory(Path.Join(Root, "c")).FullName;
        var one = await StartAsync("one", A);
        var emptyAt = Start.AddMinutes(30);
        var id = SendFromMac(A, Guid.NewGuid().ToString(), "mac", emptyAt.AddMilliseconds(1), "text");
        SendFromMac(A, id, transport, emptyAt, "");
        await one.PassAsync();

        SendFromMac(B, id, transport, emptyAt, "");
        await one.ChooseAsync(B);
        var three = await StartAsync("three", B);
        await PassAsync(one, three);
        SendFromMac(c, id, transport, emptyAt, "");
        await three.ChooseAsync(c);
        await three.PassAsync();

        Assert.Equal(("text", "text"), (one.Texts, three.Texts));
        // Earlier versions take the latest file, even an empty one.
        foreach (var folder in new[] { B, c })
            Assert.Equal("text", WinningText(folder, id)["historyContent"]!["finalText"]!.GetValue<string>());
        await AssertQuietAsync(c, three);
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
}
