using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class RecorderFoldersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tw-folders-" + Guid.NewGuid().ToString("N"));
    private readonly RecorderPreferencesStore _preferences;
    private readonly RecorderFolders _folders;
    private string Own => Path.Combine(_root, "own");
    private string Chosen => Path.Combine(_root, "chosen");

    public RecorderFoldersTests()
    {
        Directory.CreateDirectory(Chosen);
        _preferences = new(Path.Combine(_root, "recorder.json"));
        _folders = new(Own, _preferences, TimeSpan.FromSeconds(5));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private RecorderSpool Spool(bool both = false)
    {
        var spool = new RecorderSpool(Path.Combine(_root, "unsaved"));
        spool.Append(RecorderTrack.System, [0.1f, 0.2f, 0.3f]);
        if (both) spool.Append(RecorderTrack.Microphone, [0.8f, -0.8f, 0.8f]);
        spool.EndSegment(TimeSpan.FromSeconds(3d / RecorderSpool.SampleRate));
        return spool;
    }

    [Fact]
    public async Task NewRecordingsGoToTheChosenFolderAndEarlierOnesStayListed()
    {
        using var first = Spool();
        var own = (await _folders.SaveAsync(first, "First")).Path;
        Assert.Equal(Own, Path.GetDirectoryName(own));

        Assert.Null(await _folders.ChooseAsync(Chosen + Path.DirectorySeparatorChar, null));
        using var second = Spool();
        var saved = await _folders.SaveAsync(second, "Second");
        Assert.Equal((Chosen, (string?)null), (Path.GetDirectoryName(saved.Path), saved.Missed));
        Assert.True(await _folders.IsPublishedAsync(second));

        var other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        Assert.Null(await _folders.ChooseAsync(other, null));
        Assert.Equal([other, Own, Chosen], _folders.Listed);
        var library = await _folders.ReadAsync();
        Assert.Equal(["First", "Second"], library.Entries.Select(entry => entry.Info!.Title).Order());
        Assert.Null(library.Unavailable);

        // Back to an earlier folder, and to the one of the app.
        Assert.Null(await _folders.ChooseAsync(Chosen, null));
        Assert.Equal([Chosen, Own, other], _folders.Listed);
        Assert.Null(await _folders.ChooseAsync(Own, null));
        Assert.Null(_folders.Chosen);
        Assert.Equal([Own, Chosen, other], new RecorderFolders(Own, new(Path.Combine(_root, "recorder.json"))).Listed);
    }

    [Fact]
    public async Task ARecordingIsSavedInTheFolderOfTheAppWhileTheChosenOneIsAway()
    {
        Assert.Null(await _folders.ChooseAsync(Chosen, null));
        Directory.Delete(Chosen);
        using var spool = Spool();
        var saved = await _folders.SaveAsync(spool);
        Assert.Equal((Own, Chosen), (Path.GetDirectoryName(saved.Path), saved.Missed));
        Assert.False(Directory.Exists(Chosen));
        var library = await _folders.ReadAsync();
        Assert.Equal(Chosen, library.Unavailable);
        Assert.Equal(saved.Path, Assert.Single(library.Entries).FilePath);

        // The choice is kept for the time it is back.
        Directory.CreateDirectory(Chosen);
        Assert.Null((await _folders.ReadAsync()).Unavailable);
        using var next = Spool();
        Assert.Equal(Chosen, Path.GetDirectoryName((await _folders.SaveAsync(next)).Path));
    }

    [Fact]
    public async Task AFailedSaveFallsBackAndLeavesNothingBehind()
    {
        Assert.Null(await _folders.ChooseAsync(Chosen, null));
        using var spool = Spool();
        // The place of the temporary file is taken, whatever its time says.
        var now = DateTime.UtcNow;
        for (var second = 0; second < 5; second++)
            Directory.CreateDirectory(Path.Combine(Chosen, $"recording-{now.AddSeconds(second):yyyyMMdd-HHmmss}-{spool.Id}.wav.tmp"));
        var saved = await _folders.SaveAsync(spool);
        Assert.Equal((Own, Chosen), (Path.GetDirectoryName(saved.Path), saved.Missed));
        Assert.Empty(Directory.GetFiles(Chosen));
    }

    [Fact]
    public async Task RefusesTheWatchedFolderAndOneThatCannotBeWritten()
    {
        Assert.NotNull(await _folders.ChooseAsync(Chosen, Chosen.ToUpperInvariant()));
        Assert.NotNull(await _folders.ChooseAsync(Path.Combine(_root, "missing"), null));
        Assert.Null(_folders.Chosen);
        Assert.Empty(Directory.GetFiles(Chosen));
    }

    [Fact]
    public async Task OnlyRecordingsOfTheAppAreListedInAFolderOfTheUser()
    {
        Assert.Null(await _folders.ChooseAsync(Chosen, null));
        using var spool = Spool();
        var saved = (await _folders.SaveAsync(spool, "Named")).Path;
        using var renamed = Spool();
        var moved = Path.Combine(Chosen, "My talk.wav");
        File.Move((await _folders.SaveAsync(renamed, "Moved")).Path, moved);
        File.WriteAllBytes(Path.Combine(Chosen, "Song.wav"), [1, 2, 3]);
        var foreign = Path.Combine(_root, "song.wav");
        File.WriteAllBytes(foreign, [1, 2, 3]);

        Assert.Equal(new[] { moved, saved }.Order(), (await _folders.ReadAsync()).Entries.Select(entry => entry.FilePath).Order());
        Assert.ThrowsAny<ArgumentException>(() => _folders.Delete(foreign));
        _folders.Delete(moved);
        Assert.False(File.Exists(moved));
        Assert.True(File.Exists(foreign));
    }

    [Fact]
    public async Task ASlowFolderDoesNotHoldBackTheOthers()
    {
        using var spool = Spool();
        await _folders.SaveAsync(spool);
        Assert.Null(await _folders.ChooseAsync(Chosen, null));
        using var second = Spool();
        await _folders.SaveAsync(second);
        // Without any patience the answer comes in two parts, unless the folder was faster.
        var library = await new RecorderFolders(Own, _preferences, TimeSpan.Zero).ReadAsync();
        if (library.Rest is null) { Assert.Equal(2, library.Entries.Count); return; }
        Assert.NotEmpty(library.Entries);
        library = await library.Rest;
        Assert.Equal(2, library.Entries.Count);
        Assert.Null(library.Unavailable);
    }

    [Fact]
    public async Task SourcesThatAreKeptApartAreTranscribedAsOneSound()
    {
        using var spool = Spool(both: true);
        var mixed = (await _folders.SaveAsync(spool)).Path;
        var apart = (await _folders.SaveAsync(spool, "Apart", separate: true)).Path;
        var bytes = File.ReadAllBytes(apart);
        Assert.Equal(2, BitConverter.ToInt16(bytes, 22));
        Assert.Equal(12, BitConverter.ToInt32(bytes, 40));
        // Microphone left, computer sound right.
        Assert.Equal([(short)(0.8f * short.MaxValue), (short)(0.1f * short.MaxValue), (short)(-0.8f * short.MaxValue), (short)(0.2f * short.MaxValue)],
            Enumerable.Range(0, 4).Select(index => BitConverter.ToInt16(bytes, 44 + index * 2)));
        using (var one = RecordingAudio.TryOpen(mixed)!)
        using (var two = RecordingAudio.TryOpen(apart)!)
        {
            Assert.Equal(3, two.Length);
            Assert.Equal(one.Read(0, 3), two.Read(0, 3));
            Assert.Equal(one.Read(1, 5), two.Read(1, 5));
            Assert.False(one.KeepsSourcesApart);
            Assert.Null(one.Speech());
            var peaks = two.Peaks(TimeSpan.Zero, TimeSpan.FromSeconds(1), 3);
            Assert.Equal(1, peaks.Max());
            Assert.Equal(new float[4], two.Peaks(TimeSpan.FromHours(1), TimeSpan.FromSeconds(1), 4));
        }
        var entry = _folders.Read(apart);
        Assert.Equal((TimeSpan.FromSeconds(3d / RecorderSpool.SampleRate), "Apart", true, true), (entry.Duration, entry.Info!.Title, entry.Info.Microphone, entry.Info.ComputerSound));

        // One source alone needs no second side.
        using var single = Spool();
        Assert.Equal(1, BitConverter.ToInt16(File.ReadAllBytes((await _folders.SaveAsync(single, separate: true)).Path), 22));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingKnowsWhereTheUserSpeaks(bool separate)
    {
        // A real voice at 2 and 2.7 s, keys at 5 to 7 s, and the computer at 9 to 12 s.
        var bytes = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "spoken-no.wav"));
        var voice = Enumerable.Range(0, (bytes.Length - 44) / 2).Select(index => BitConverter.ToInt16(bytes, 44 + index * 2) / 32768f).Take(11000).ToArray();
        var random = new Random(3);
        float[] microphone = [.. Enumerable.Range(0, 14 * RecorderSpool.SampleRate).Select(_ => 0.0004f * ((float)random.NextDouble() - 0.5f))], system = new float[microphone.Length];
        foreach (var start in new[] { 32000, 43000 }) for (var index = 0; index < voice.Length; index++) microphone[start + index] += voice[index];
        for (var key = 80000; key < 112000; key += 2700 + random.Next(1500))
            for (var index = 0; index < 300; index++) microphone[key + index] += 0.4f * ((float)random.NextDouble() * 2 - 1) * MathF.Exp(-index / 40f);
        for (var index = 144000; index < 192000; index++) system[index] = 0.2f * MathF.Sin(index * 0.2f) * (index / 4000 % 3 == 0 ? 0.2f : 1);
        using var spool = new RecorderSpool(Path.Combine(_root, "both"));
        spool.Append(RecorderTrack.Microphone, microphone);
        spool.Append(RecorderTrack.System, system);
        spool.EndSegment(TimeSpan.FromSeconds(14));
        var path = (await _folders.SaveAsync(spool, "Call", separate)).Path;

        using var audio = RecordingAudio.TryOpen(path)!;
        var speech = audio.Speech()!;
        Assert.NotEmpty(speech.Own);
        Assert.All(speech.Own, range => Assert.InRange(range.Start, 1.8, 3.6));
        Assert.All(speech.Others, range => Assert.InRange(range.Start, 8.8, 12.1));
        Assert.NotEmpty(speech.Others);
        // The sound and the name are read as before.
        Assert.Equal(14 * RecorderSpool.SampleRate, audio.Length);
        Assert.Equal((TimeSpan.FromSeconds(14), "Call"), (_folders.Read(path).Duration, _folders.Read(path).Info!.Title));
    }

    [Fact]
    public void ADamagedFolderCostsOnlyItself()
    {
        File.WriteAllText(Path.Combine(_root, "recorder.json"), """{"MicrophoneEnabled":true,"Folder":"not a path","EarlierFolders":["",null]}""");
        var store = new RecorderPreferencesStore(Path.Combine(_root, "recorder.json"));
        Assert.Null(store.Error);
        Assert.True(store.Current.MicrophoneEnabled);
        Assert.Null(store.Current.Folder);
        Assert.Empty(store.Current.EarlierFolders);
    }
}
