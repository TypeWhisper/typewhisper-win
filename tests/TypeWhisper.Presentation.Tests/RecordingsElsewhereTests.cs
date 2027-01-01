using System.IO.Compression;
using TypeWhisper.Core.Services.UserData;
using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class RecordingsElsewhereTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "tw-elsewhere-" + Guid.NewGuid().ToString("N"));
    private string Profile => Path.Combine(_root, "profile");
    private string Chosen => Path.Combine(_root, "chosen");
    private string Earlier => Path.Combine(_root, "earlier");

    public RecordingsElsewhereTests() { foreach (var folder in new[] { Profile, Chosen, Earlier }) Directory.CreateDirectory(folder); }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }

    private async Task<string> SaveAsync(string folder)
    {
        using var spool = new RecorderSpool(Path.Combine(_root, "unsaved"));
        spool.Append(RecorderTrack.System, [0.1f, 0.2f, 0.3f]);
        spool.EndSegment(TimeSpan.FromSeconds(3d / RecorderSpool.SampleRate));
        return await RecorderWavStore.SaveAsync(folder, spool, "Talk", false);
    }

    private static string NameOfARecording() => $"recording-20261231-101500-{Guid.NewGuid():N}.wav";

    [Fact]
    public void OnlyFoldersOutsideTheDataFolderAreNamed()
    {
        var preferences = new RecorderPreferences
        { Folder = Chosen, EarlierFolders = [Earlier, Path.Combine(Profile, "recordings"), Profile, Chosen.ToUpperInvariant()] };
        Assert.Equal([Chosen, Earlier], RecordingsElsewhere.Folders(Profile, preferences));
        Assert.Empty(RecordingsElsewhere.Folders(Profile, new RecorderPreferences()));
    }

    [Fact]
    public async Task OnlyFilesThatAreSurelyRecordingsOfTheAppAreDeleted()
    {
        var recording = await SaveAsync(Chosen);
        var before = await SaveAsync(Earlier);
        var renamed = Path.Combine(Chosen, "My talk.wav");
        File.Move(await SaveAsync(Chosen), renamed);
        // Another program that saves a sound again leaves out the part that says where it is from.
        var edited = Path.Combine(Chosen, NameOfARecording());
        var bytes = File.ReadAllBytes(recording);
        "junk"u8.CopyTo(bytes.AsSpan(bytes.AsSpan().LastIndexOf("twrc"u8)));
        File.WriteAllBytes(edited, bytes);
        var damaged = Path.Combine(Chosen, NameOfARecording());
        File.WriteAllBytes(damaged, [1, 2, 3]);
        var foreign = Path.Combine(Chosen, "Song.wav");
        File.WriteAllBytes(foreign, [1, 2, 3]);
        var notes = Path.Combine(Chosen, "notes.txt");
        File.WriteAllText(notes, "mine");
        var below = await SaveAsync(Directory.CreateDirectory(Path.Combine(Chosen, "Work")).FullName);

        Assert.Equal(0, RecordingsElsewhere.Delete([Chosen, Earlier]));

        Assert.False(File.Exists(recording));
        Assert.False(File.Exists(before));
        Assert.All(new[] { renamed, edited, damaged, foreign, notes, below }, path => Assert.True(File.Exists(path), path));
        Assert.True(Directory.Exists(Earlier));
    }

    [Fact]
    public async Task ALinkIsNotFollowedAndNotDeleted()
    {
        var target = await SaveAsync(Earlier);
        var link = Path.Combine(Chosen, Path.GetFileName(target));
        try { File.CreateSymbolicLink(link, target); }
        // Windows asks for a right that a test may not have.
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException) { return; }

        Assert.Equal(0, RecordingsElsewhere.Delete([Chosen]));

        Assert.True(File.Exists(target));
        Assert.NotNull(new FileInfo(link).LinkTarget);
    }

    [Fact]
    public async Task ARecordingInUseIsLeftAndCounted()
    {
        // Only Windows keeps a file that another program has open.
        if (!OperatingSystem.IsWindows()) return;
        var recording = await SaveAsync(Chosen);
        using (File.Open(recording, FileMode.Open, FileAccess.Read, FileShare.None)) Assert.Equal(1, RecordingsElsewhere.Delete([Chosen]));
        using (File.Open(recording, FileMode.Open, FileAccess.Read, FileShare.Read)) Assert.Equal(1, RecordingsElsewhere.Delete([Chosen]));
        Assert.Equal(0, RecordingsElsewhere.Delete([Chosen]));
        Assert.False(File.Exists(recording));
    }

    [Fact]
    public async Task AFolderThatIsAwayIsNotTakenForADeletedOne()
    {
        var gone = Path.Combine(_root, "gone");
        Func<string, bool> driveIsAway = path => !path.StartsWith(Earlier, StringComparison.Ordinal) && path != Path.GetPathRoot(Earlier) && Directory.Exists(path);

        var (there, away) = await RecordingsElsewhere.LookAsync([Chosen, Earlier], null, driveIsAway);
        Assert.Equal([Chosen], there);
        Assert.Equal([Earlier], away);
        (there, away) = await RecordingsElsewhere.LookAsync([Chosen, gone]);
        Assert.Equal([Chosen], there);
        Assert.Empty(away);

        Assert.Equal(1, RecordingsElsewhere.Delete([Earlier], driveIsAway));
        Assert.Equal(0, RecordingsElsewhere.Delete([gone]));
        Assert.Equal([Chosen], (await RecordingsElsewhere.ForExportAsync([Chosen, gone])).Select(folder => folder.Path));
    }

    [Fact]
    public async Task ASlowFolderCountsAsAway()
    {
        using var answer = new ManualResetEventSlim();
        try
        {
            var (there, away) = await RecordingsElsewhere.LookAsync([Chosen], TimeSpan.FromMilliseconds(50), path => { answer.Wait(); return Directory.Exists(path); });
            Assert.Empty(there);
            Assert.Equal([Chosen], away);
        }
        finally { answer.Set(); }
    }

    [Fact]
    public async Task ConfirmedDeletionStillKnowsTheFoldersAfterTheSettingsAreGone()
    {
        var recording = await SaveAsync(Chosen);
        var settings = Path.Combine(Profile, "recorder.json");
        var store = new RecorderPreferencesStore(settings);
        Assert.Null(store.Save(store.Current with { Folder = Chosen }));
        ProfileDataEraser.RequestErasure(Profile, RecordingsElsewhere.Folders(Profile, store.Current));
        // The app ended after the settings were deleted and before the recordings were.
        File.Delete(settings);

        var folders = ProfileDataEraser.RecordingFoldersOfPendingErasure(Profile);
        var report = ProfileDataEraser.CompletePendingErasure(Profile, () => RecordingsElsewhere.Delete(folders));

        Assert.True(report!.Complete);
        Assert.False(File.Exists(recording));
        Assert.True(Directory.Exists(Chosen));
        Assert.Empty(ProfileDataEraser.RecordingFoldersOfPendingErasure(Profile));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2026-12-31T10:15:00.0000000+00:00")]
    public async Task RecordingsStayUnlessTheirDeletionWasChosen(string? earlierRequest)
    {
        var recording = await SaveAsync(Chosen);
        var settings = Path.Combine(Profile, "recorder.json");
        var store = new RecorderPreferencesStore(settings);
        Assert.Null(store.Save(store.Current with { Folder = Chosen }));
        // An earlier choice does not count for a new request. One of an earlier version, or a damaged one, names no folders.
        ProfileDataEraser.RequestErasure(Profile, [Chosen]);
        if (earlierRequest is null) ProfileDataEraser.RequestErasure(Profile);
        else File.WriteAllText(Path.Combine(Profile, ProfileDataEraser.PendingMarkerName), earlierRequest);

        var folders = ProfileDataEraser.RecordingFoldersOfPendingErasure(Profile);
        Assert.Empty(folders);
        Assert.True(ProfileDataEraser.CompletePendingErasure(Profile, () => RecordingsElsewhere.Delete(folders))!.Complete);

        Assert.False(File.Exists(settings));
        Assert.True(File.Exists(recording));
    }

    [Fact]
    public async Task TheExportHoldsWhatTheAppListsInTheseFolders()
    {
        var recording = await SaveAsync(Chosen);
        var renamed = Path.Combine(Chosen, "My talk.wav");
        File.Move(await SaveAsync(Chosen), renamed);
        File.WriteAllBytes(Path.Combine(Chosen, "Song.wav"), [1, 2, 3]);
        var destination = Path.Combine(_root, "export.zip");

        var result = await UserDataExport.ExportAsync(Profile, destination, recordingFolders: await RecordingsElsewhere.ForExportAsync([Chosen]));

        Assert.Empty(result.Skipped);
        using var archive = ZipFile.OpenRead(destination);
        Assert.Equal(new[] { recording, renamed }.Select(path => "recordings-in-other-folders/chosen/" + Path.GetFileName(path)).Order(StringComparer.Ordinal),
            archive.Entries.Select(entry => entry.FullName).Where(name => name.Contains('/')).Order(StringComparer.Ordinal));
        using var copy = new MemoryStream();
        using (var stream = archive.GetEntry("recordings-in-other-folders/chosen/My talk.wav")!.Open()) stream.CopyTo(copy);
        Assert.Equal(File.ReadAllBytes(renamed), copy.ToArray());
    }
}
