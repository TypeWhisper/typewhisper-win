using System.IO.Compression;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.UserData;

namespace TypeWhisper.Core.Tests.Services;

public sealed class UserDataExportTests : IDisposable
{
    private readonly string _directory = Path.Join(Path.GetTempPath(), "TypeWhisper-export-tests-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Join(_directory, "profile");
    private string Destination => Path.Join(_directory, "out", "export.zip");

    public UserDataExportTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Path.GetDirectoryName(Destination)!);
    }

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); }
        catch (IOException) { /* A leftover temp folder must not fail the test run. */ }
    }

    private void Write(string relative, string content = "x")
    {
        var path = Path.Join(Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private string[] Entries()
    {
        using var archive = ZipFile.OpenRead(Destination);
        return archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task ArchiveHoldsUserDataAndLeavesSecretsModelsAndInternalsOut()
    {
        new HistoryService(Path.Join(Root, "history.json")).AddRecord(new TranscriptionRecord
        { Id = "record", Timestamp = DateTime.UtcNow, RawText = "raw", FinalText = "hello export" });
        Write("history-audio/history-1.wav", "audio");
        Write("recordings/meeting.wav", "audio");
        Write("Dictation/settings.json", "{}");
        Write("PluginData/com.example/settings.json", "{}");
        Write("PluginData/com.example/memories.json", "[]");
        Write("PluginData/com.example/0123.secret", "cipher");
        Write("PluginData/com.example/Models/model.bin", "weights");
        Write("PluginPackages/installed.json", "{}");
        Write("HttpApi/Uploads/upload.wav", "audio");
        Write("licenses.dat", "cipher");
        Write("premium-account.dat", "cipher");
        Write("api-discovery.json", "{\"token\":\"abc\"}");
        Write(".backup-preview-0123/history.json", "[]");
        Write("settings.json.0123.tmp", "partial");

        var result = await UserDataExport.ExportAsync(Root, Destination);

        Assert.True(result.IncludesBackup);
        Assert.Empty(result.Skipped);
        Assert.Equal(6, result.Files);
        Assert.Equal(
        [
            "README.txt",
            "profile/Dictation/settings.json",
            "profile/PluginData/com.example/memories.json",
            "profile/PluginData/com.example/settings.json",
            "profile/history-audio/history-1.wav",
            "profile/history.json",
            "profile/recordings/meeting.wav",
            "typewhisper-backup.json",
        ], Entries());
        using var archive = ZipFile.OpenRead(Destination);
        using var backup = new StreamReader(archive.GetEntry(UserDataExport.BackupEntryName)!.Open());
        Assert.Contains("hello export", await backup.ReadToEndAsync());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Destination)!, "*.tmp"));
        Assert.Equal([".backup-preview-0123"], Directory.EnumerateDirectories(Root, ".backup-preview-*").Select(Path.GetFileName));
    }

    [Fact]
    public async Task ExportReplacesAnExistingFileAtTheChosenPath()
    {
        Write("dictionary.json", "[]");
        File.WriteAllText(Destination, "old export");

        await UserDataExport.ExportAsync(Root, Destination);

        Assert.Contains("profile/dictionary.json", Entries());
    }

    [Fact]
    public async Task DestinationInsideTheDataFolderIsRefused()
    {
        Write("history.json", "[]");

        await Assert.ThrowsAsync<ArgumentException>(() => UserDataExport.ExportAsync(Root, Path.Join(Root, "export.zip")));
        await Assert.ThrowsAsync<ArgumentException>(() => UserDataExport.ExportAsync(Root, Root));
        Assert.Equal(["history.json"], Directory.EnumerateFileSystemEntries(Root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task DestinationReachedThroughALinkIntoTheDataFolderIsRefused()
    {
        var link = Path.Join(_directory, "shortcut");
        LegacyDailyProfileMigrationTests.Link(link, Root);

        await Assert.ThrowsAsync<ArgumentException>(() => UserDataExport.ExportAsync(Root, Path.Join(link, "export.zip")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
        Directory.Delete(link);
    }

    [Fact]
    public async Task LinksInsideTheDataFolderAreNotFollowed()
    {
        var outside = Path.Join(_directory, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Join(outside, "private.txt"), "not TypeWhisper data");
        LegacyDailyProfileMigrationTests.Link(Path.Join(Root, "linked"), outside);

        await UserDataExport.ExportAsync(Root, Destination);

        Assert.DoesNotContain(Entries(), entry => entry.Contains("private.txt", StringComparison.Ordinal));
        Directory.Delete(Path.Join(Root, "linked"));
    }

    [Fact]
    public async Task FileInUseIsSkippedAndListed()
    {
        if (!OperatingSystem.IsWindows()) return; // Only Windows enforces an exclusive open.
        Write("history.json", "[]");
        Write("recordings/locked.wav", "audio");

        UserDataExportResult result;
        using (new FileStream(Path.Join(Root, "recordings", "locked.wav"), FileMode.Open, FileAccess.Read, FileShare.None))
            result = await UserDataExport.ExportAsync(Root, Destination);

        Assert.Equal(["recordings/locked.wav"], result.Skipped);
        Assert.DoesNotContain("profile/recordings/locked.wav", Entries());
        using var archive = ZipFile.OpenRead(Destination);
        using var readMe = new StreamReader(archive.GetEntry(UserDataExport.ReadMeEntryName)!.Open());
        Assert.Contains("recordings/locked.wav", await readMe.ReadToEndAsync());
    }

    [Fact]
    public async Task ReadMeSaysThatPluginSettingsAreIncluded()
    {
        Write("history.json", "[]");
        Write("PluginData/com.typewhisper.webhook/settings.json", "{}");

        await UserDataExport.ExportAsync(Root, Destination);

        Assert.Contains("profile/PluginData/com.typewhisper.webhook/settings.json", Entries());
        using var archive = ZipFile.OpenRead(Destination);
        using var readMe = new StreamReader(archive.GetEntry(UserDataExport.ReadMeEntryName)!.Open());
        var text = await readMe.ReadToEndAsync();
        Assert.Contains("Plugin settings are copied as each plugin saved them", text);
        Assert.Contains("keep this archive private", text);
    }

    [Fact]
    public async Task FolderThatCannotBeListedIsReportedAsMissing()
    {
        Write("history.json", "[]");
        Write("recordings/meeting.wav", "audio");
        var recordings = Path.Join(Root, "recordings");
        DenyListing(recordings, deny: true);
        UserDataExportResult result;
        try
        {
            if (CanList(recordings)) return; // Elevated or root runs can still list it.
            result = await UserDataExport.ExportAsync(Root, Destination);
        }
        finally { DenyListing(recordings, deny: false); }

        Assert.Equal(["recordings/"], result.Skipped);
        using var archive = ZipFile.OpenRead(Destination);
        using var readMe = new StreamReader(archive.GetEntry(UserDataExport.ReadMeEntryName)!.Open());
        Assert.Contains("recordings/", await readMe.ReadToEndAsync());
    }

    private static bool CanList(string directory)
    {
        try { _ = Directory.EnumerateFileSystemEntries(directory).ToArray(); return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static void DenyListing(string directory, bool deny)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(directory);
            var acl = info.GetAccessControl();
            var rule = new System.Security.AccessControl.FileSystemAccessRule(System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            if (deny) acl.AddAccessRule(rule); else acl.RemoveAccessRule(rule);
            info.SetAccessControl(acl);
        }
        else File.SetUnixFileMode(directory, deny ? UnixFileMode.None : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task EarlierVersionDataIsCopiedWithoutDownloadsSecretsOrTheInstalledApp()
    {
        Write("history.json", "[]");
        var userData = Path.Join(_directory, "TypeWhisper-UserData");
        var install = Path.Join(_directory, "TypeWhisper");
        WriteAt(userData, "Data/history.json", "[]");
        WriteAt(userData, "Audio/archived.wav", "audio");
        WriteAt(userData, "Models/model.bin", "weights");
        WriteAt(userData, "licenses.dat", "cipher");
        WriteAt(userData, "Data/license.json", "{\"key\":\"license\"}");
        WriteAt(userData, "PluginData/com.example/settings.json", "{\"secret:api-key\":\"sk-plain\"}");
        WriteAt(userData, "PluginData/com.example/memories.json", "[]");
        WriteAt(install, "settings.json", "{\"OpenAiApiKey\":\"sk-plain\"}");
        WriteAt(install, "DictationRecovery/take.wav", "audio");
        WriteAt(install, "Plugins/plugin.dll", "binary");
        WriteAt(install, "current/TypeWhisper.exe", "app");
        WriteAt(install, "Update.exe", "updater");

        var result = await UserDataExport.ExportAsync(Root, Destination,
        [
            new ErasureTarget(userData),
            new ErasureTarget(install, ["settings.json", "DictationRecovery", "Plugins"]),
            new ErasureTarget(Path.Join(_directory, "never-used")),
        ]);

        Assert.Empty(result.Skipped);
        Assert.Equal(
        [
            "README.txt",
            "previous-version/TypeWhisper-UserData/Audio/archived.wav",
            "previous-version/TypeWhisper-UserData/Data/history.json",
            "previous-version/TypeWhisper-UserData/PluginData/com.example/memories.json",
            "previous-version/TypeWhisper/DictationRecovery/take.wav",
            "profile/history.json",
            UserDataExport.BackupEntryName,
        ], Entries());
        using var archive = ZipFile.OpenRead(Destination);
        using var readMe = new StreamReader(archive.GetEntry(UserDataExport.ReadMeEntryName)!.Open());
        Assert.Contains("previous-version/", await readMe.ReadToEndAsync());
    }

    [Fact]
    public async Task PlacesWithTheSameFolderNameGetTheirOwnArchiveFolders()
    {
        var first = Path.Join(_directory, "a", "TypeWhisper");
        var second = Path.Join(_directory, "b", "TypeWhisper");
        WriteAt(first, "Audio/one.wav", "audio");
        WriteAt(second, "Audio/two.wav", "audio");

        await UserDataExport.ExportAsync(Root, Destination, [new ErasureTarget(first), new ErasureTarget(second)]);

        Assert.Contains("previous-version/TypeWhisper/Audio/one.wav", Entries());
        Assert.Contains("previous-version/TypeWhisper-2/Audio/two.wav", Entries());
    }

    [Fact]
    public async Task DestinationInsideAnEarlierVersionsDataIsRefused()
    {
        var userData = Path.Join(_directory, "TypeWhisper-UserData");
        var install = Path.Join(_directory, "TypeWhisper");
        Directory.CreateDirectory(Path.Join(install, "Data"));
        ErasureTarget[] places = [new(userData), new(install, ["Data"])];

        await Assert.ThrowsAsync<ArgumentException>(() => UserDataExport.ExportAsync(Root, Path.Join(userData, "export.zip"), places));
        await Assert.ThrowsAsync<ArgumentException>(() => UserDataExport.ExportAsync(Root, Path.Join(install, "Data", "export.zip"), places));
        // Beside the named entries is fine: that folder is not deleted.
        await UserDataExport.ExportAsync(Root, Path.Join(install, "export.zip"), places);
    }

    [Fact]
    public async Task EarlierVersionFolderOverlappingTheDataFolderIsRefused()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => UserDataExport.ExportAsync(Root, Destination, [new ErasureTarget(Path.Join(Root, "legacy"))]));
        await Assert.ThrowsAsync<ArgumentException>(() => UserDataExport.ExportAsync(Root, Destination, [new ErasureTarget(_directory)]));
        Assert.False(File.Exists(Destination));
    }

    private static void WriteAt(string root, string relative, string content)
    {
        var path = Path.Join(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    [Fact]
    public async Task RecordingsInFoldersOfTheUserAreCopiedAndMissingOnesListed()
    {
        string Recording(string folder)
        {
            var path = Path.Join(_directory, folder, "talk.wav");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, folder);
            return path;
        }
        var one = Recording("one/Recordings");
        var two = Recording("two/Recordings");
        var deleted = Path.Join(_directory, "two", "Recordings", "deleted.wav");
        var away = Path.Join(_directory, "away");

        var result = await UserDataExport.ExportAsync(Root, Destination, recordingFolders:
            [new(Path.GetDirectoryName(one)!, [one]), new(Path.GetDirectoryName(two)!, [two, deleted]), new(away, null)]);

        Assert.Equal([away, deleted], result.Skipped.Order(StringComparer.Ordinal));
        Assert.Equal(2, result.Files);
        Assert.Equal(["recordings-in-other-folders/Recordings-2/talk.wav", "recordings-in-other-folders/Recordings/talk.wav"],
            Entries().Where(name => name.StartsWith(UserDataExport.RecordingsFolderName, StringComparison.Ordinal)));
        using var archive = ZipFile.OpenRead(Destination);
        using var second = new StreamReader(archive.GetEntry("recordings-in-other-folders/Recordings-2/talk.wav")!.Open());
        Assert.Equal("two/Recordings", await second.ReadToEndAsync());
        using var readMe = new StreamReader(archive.GetEntry(UserDataExport.ReadMeEntryName)!.Open());
        Assert.Contains(Path.GetDirectoryName(one)!, await readMe.ReadToEndAsync());
    }

    [Fact]
    public async Task CanceledExportLeavesNothingAtTheChosenPath()
    {
        Write("history.json", "[]");
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UserDataExport.ExportAsync(Root, Destination, cancellationToken: canceled.Token));

        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Destination)!));
    }

    [Theory]
    [InlineData("history.json", false, false)]
    [InlineData("history-audio/a.wav", false, false)]
    [InlineData("PluginData/com.example", true, false)]
    [InlineData("PluginData/com.example/scripts.json", false, false)]
    [InlineData("PluginData/com.example/Models", true, true)]
    [InlineData("PluginData/com.example/Models/model.onnx", false, true)]
    [InlineData("PluginData/com.example/key.secret", false, true)]
    [InlineData("PluginPackages", true, true)]
    [InlineData("licenses.dat", false, true)]
    [InlineData("premium-account-device.txt", false, true)]
    [InlineData("api-discovery.json", false, true)]
    [InlineData(".data-deletion-pending", false, true)]
    [InlineData(".backup-preview-0123", true, true)]
    [InlineData("recordings/.partial.lock", false, true)]
    [InlineData("HistorySearch", true, true)]
    [InlineData("HistorySearch/index.sqlite", false, true)]
    [InlineData("historysearch/index.sqlite-journal", false, true)]
    [InlineData("Modules/test.module/settings.json", false, false)]
    [InlineData("Modules/models", true, false)]
    [InlineData("Modules/test.module/models", true, true)]
    [InlineData("Modules/test.module/models", false, false)]
    [InlineData("Modules/test.module/Models/large/model.bin", false, true)]
    [InlineData("Modules/test.module/cache/models", true, false)]
    public void ExclusionRules(string relative, bool isDirectory, bool excluded)
    {
        Assert.Equal(excluded, UserDataExport.IsExcluded(relative, isDirectory));
    }
}
