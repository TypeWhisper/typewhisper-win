using System.Text.Json.Nodes;
using Xunit;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>PCs with real profiles where received audio is gone or the audio index is damaged.</summary>
public sealed class LostHistoryAudioTests : SyncFolderTestBase
{
    // Up to 1.3.1 History sync removed audio it had just received, from the disk and from the audio index. If somebody
    // deletes the file in Explorer, the index still names it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceivedAudioThatIsGoneIsFetchedAgain(bool isInIndex)
    {
        var (one, two, id) = await ShareAsync();
        Lose(two, id, isInIndex);
        var before = OperationFiles(A);

        await two.PassAsync();

        Assert.Equal(one.Audio(id), two.Audio(id));
        Assert.Null(two.History.AudioCleanupError);
        // Nothing but the new copy is left, and the other devices hear nothing of it.
        Assert.Equal(two[id].AudioFileName, Path.GetFileName(Assert.Single(Directory.GetFiles(two.AudioFolder, "history-*"))));
        Assert.Equal([two[id].AudioFileName!], Index(two)["Owned"]!.AsObject().Select(pair => pair.Key));
        Assert.Empty(Index(two)["Pending"]!.AsArray());
        Assert.Equal(before, OperationFiles(A));
        var name = two[id].AudioFileName;
        await AssertQuietAsync(A, one, two);
        Assert.Equal(name, two[id].AudioFileName);
        // An entry with lost audio could not be deleted in earlier versions.
        two.Delete(id);
        Assert.Empty(Directory.GetFiles(two.AudioFolder, "history-*"));
    }

    [Fact]
    public async Task LostAudioWaitsUntilItsFileIsInTheFolder()
    {
        var (one, two, id) = await ShareAsync();
        Lose(two, id, isInIndex: false);
        var shared = Assert.Single(Directory.GetFiles(A, "*.wav", SearchOption.AllDirectories));
        File.Move(shared, shared + ".away");
        var name = two[id].AudioFileName;

        for (var pass = 0; pass < 2; pass++) await two.PassAsync();
        Assert.Equal(name, two[id].AudioFileName);
        Assert.Empty(Directory.GetFiles(two.AudioFolder, "history-*"));

        File.Move(shared + ".away", shared);
        await two.PassAsync();
        Assert.Equal(one.Audio(id), two.Audio(id));
    }

    // Neither a recording made here, nor a copy that changed or was not finished on the disk, nor one from before audio
    // sync was turned on, nor any while it is off.
    [Theory]
    [InlineData("own")]
    [InlineData("changed")]
    [InlineData("unfinished")]
    [InlineData("older")]
    [InlineData("off")]
    public async Task OtherAudioIsNotFetchedAgain(string reason)
    {
        var (one, two, id) = await ShareAsync();
        var pc = reason == "own" ? one : two;
        if (reason == "changed") File.WriteAllText(Path.Join(pc.AudioFolder, pc[id].AudioFileName!), "changed");
        else if (reason == "unfinished") File.Move(Path.Join(pc.AudioFolder, pc[id].AudioFileName!), Path.Join(pc.AudioFolder, pc[id].AudioFileName! + ".tmp"));
        else Lose(pc, id, isInIndex: false);
        if (reason == "older") pc.Entries.Change(state => state.AudioSince = Start.AddHours(1));
        if (reason == "off") pc.Entries.Change(state => state.AudioEnabled = false);
        var name = pc[id].AudioFileName;

        await pc.PassAsync();

        Assert.Equal(name, pc[id].AudioFileName);
        Assert.Null(pc.History.ResolveAudioPath(name));
        Assert.Equal(reason is "changed" or "unfinished" ? 1 : 0, Directory.GetFiles(pc.AudioFolder, "history-*").Length);
    }

    [Fact]
    public async Task AnEntryWithLostAudioIsStillDeleted()
    {
        var (one, two, id) = await ShareAsync();
        Lose(two, id, isInIndex: false);
        one.Delete(id);

        await PassAsync(one, two);

        Assert.Equal("", two.Texts);
        Assert.Empty(Directory.GetFiles(two.AudioFolder, "history-*"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"Version":1,"Owned":{},"Pending":[],"New":1}""")]
    public async Task ADamagedAudioIndexHoldsBackOnlyTheAudio(string damaged)
    {
        var (one, two, _) = await ShareAsync();
        var id = one.Dictate("second", 2);
        await one.PassAsync();
        var path = Path.Join(two.AudioFolder, "index.json");
        var index = File.ReadAllText(path);
        File.WriteAllText(path, damaged);

        for (var pass = 0; pass < 2; pass++)
        {
            await two.PassAsync();
            Assert.Equal("first, second", two.Texts);
            Assert.Null(two[id].AudioFileName);
        }

        File.WriteAllText(path, index);
        await two.PassAsync();
        Assert.Equal(one.Audio(id), two.Audio(id));
    }

    // PC two received the entry of PC one with its audio.
    private async Task<(Pc One, Pc Two, string Id)> ShareAsync()
    {
        var (one, two) = (await StartAsync("one", A), await StartAsync("two", A));
        var id = one.Dictate("first", 1);
        await PassAsync(one, two);
        Assert.Equal(one.Audio(id), two.Audio(id));
        return (one, two, id);
    }

    private static JsonNode Index(Pc pc) => JsonNode.Parse(File.ReadAllText(Path.Join(pc.AudioFolder, "index.json")))!;

    private static void Lose(Pc pc, string id, bool isInIndex)
    {
        var name = pc[id].AudioFileName!;
        File.Delete(Path.Join(pc.AudioFolder, name));
        if (isInIndex) return;
        var index = Index(pc);
        Assert.True(index["Owned"]!.AsObject().Remove(name));
        File.WriteAllText(Path.Join(pc.AudioFolder, "index.json"), index.ToJsonString());
    }
}
