using System.IO.Compression;
using System.Security;
using System.Text;

namespace TypeWhisper.Core.Services.UserData;

/// <summary>What an export of all data wrote.</summary>
/// <param name="Files">Profile files copied into the archive.</param>
/// <param name="Bytes">Their combined size before compression.</param>
/// <param name="IncludesBackup">Whether the restorable backup file could be added.</param>
/// <param name="Skipped">
/// Files that were in use or unreadable, and folders that could not be listed (ending in a slash): relative to the data
/// folder, or starting with <see cref="UserDataExport.PreviousVersionFolderName"/> for an earlier version's data.
/// </param>
public sealed record UserDataExportResult(int Files, long Bytes, bool IncludesBackup, IReadOnlyList<string> Skipped);

/// <summary>A folder outside the data folder whose recordings go into the export.</summary>
/// <param name="Path">The folder.</param>
/// <param name="Files">The recordings in it, or null when it could not be read.</param>
public sealed record UserDataExportFolder(string Path, IReadOnlyList<string>? Files);

/// <summary>Progress of a running export.</summary>
public readonly record struct UserDataExportProgress(int Files, long Bytes);

/// <summary>"Export all data": one .zip holding a copy of the data folder and a restorable backup.</summary>
/// <remarks>
/// The archive copies the data folder as it is, so history, audio, recordings, recaps, preferences and plugin
/// settings go with it without a list that falls behind new features. What stays out is decided by rules
/// (<see cref="IsExcluded"/>): stored secrets, license and account sign-ins, the local API's token, installed plugin
/// packages, downloaded models inside plugin and module folders, the History search index, and internal or temporary files.
/// Links are never followed, and each folder stays open while it is read, so it cannot be swapped for a link on the way.
///
/// Data an earlier version kept in its own folders, which "Delete all data" removes as well, is copied the same way
/// under <see cref="PreviousVersionFolderName"/>, without its models and plugin binaries.
///
/// Recordings in folders the user chose are copied under <see cref="RecordingsFolderName"/>.
///
/// The archive is written to a temporary file beside the destination and moved over it once complete, so a
/// failed or canceled export never leaves a partial file under the chosen name.
/// </remarks>
public static class UserDataExport
{
    /// <summary>The restorable backup inside the archive, in the format "Choose backup to restore" reads.</summary>
    public const string BackupEntryName = "typewhisper-backup.json";

    /// <summary>A plain-text note saying what the archive holds and what it leaves out.</summary>
    public const string ReadMeEntryName = "README.txt";

    /// <summary>The folder inside the archive that mirrors the data folder.</summary>
    public const string ProfileFolderName = "profile";

    /// <summary>The folder inside the archive holding data an earlier version kept elsewhere, one subfolder per place.</summary>
    public const string PreviousVersionFolderName = "previous-version";

    /// <summary>The folder inside the archive holding recordings from folders the user chose, one subfolder per folder.</summary>
    public const string RecordingsFolderName = "recordings-in-other-folders";

    // The folder that holds one folder per module, and the folder for downloads inside each of them.
    private const string ModuleDataFolderName = "Modules";
    private const string ModuleDownloadsFolderName = "models";

    // Downloads and binaries in an earlier version's folders, reinstalled from Integrations rather than restored.
    private static readonly HashSet<string> PreviousVersionDownloads = new(StringComparer.OrdinalIgnoreCase) { "Models", "Plugins" };

    // An earlier version kept API keys in its settings files (early versions without encryption) and the license in
    // license.json. The upgrade already moved the preferences into the current profile, so these files stay out.
    private static readonly HashSet<string> PreviousVersionCredentialFiles = new(StringComparer.OrdinalIgnoreCase) { "settings.json", "license.json" };

    private static readonly HashSet<string> ExcludedTopLevel = new(StringComparer.OrdinalIgnoreCase)
    {
        // Installed plugin packages and the local API's upload scratch space.
        "PluginPackages", "HttpApi",
        // The History search index: derived from History and built again from it when missing.
        "HistorySearch",
        // Licenses, account sign-in and device identity: protected to this Windows account or only valid on this PC.
        "licenses.dat", "license.json", "premium-account.dat", "premium-account-device.txt", "premium-development.txt",
        // The running local API's port and token.
        "api-port", "api-discovery.json", "api-token",
    };

    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".secret", ".dat", ".tmp", ".lock", ".partial" };

    // Already compressed; deflating them again costs time and saves nothing.
    private static readonly HashSet<string> StoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".flac", ".webm", ".mp4", ".wma", ".zip", ".png", ".jpg", ".jpeg" };

    private static readonly EnumerationOptions EveryEntry = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>Writes the archive for <paramref name="profileRoot"/> to <paramref name="destination"/>.</summary>
    /// <param name="profileRoot">The data folder.</param>
    /// <param name="destination">The .zip file to write.</param>
    /// <param name="previousVersionData">Places an earlier version kept data in; missing ones are left out.</param>
    /// <param name="progress">Receives the running totals.</param>
    /// <param name="recordingFolders">Folders outside the data folder with recordings, or null.</param>
    /// <param name="cancellationToken">Stops the export without leaving a file at the destination.</param>
    /// <exception cref="ArgumentException">
    /// The destination is inside the data folder or an earlier version's data, or an earlier version's folder overlaps the data folder.
    /// </exception>
    public static async Task<UserDataExportResult> ExportAsync(string profileRoot, string destination,
        IReadOnlyList<ErasureTarget>? previousVersionData = null, IProgress<UserDataExportProgress>? progress = null,
        IReadOnlyList<UserDataExportFolder>? recordingFolders = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileRoot));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(Loc.T("No TypeWhisper data folder was found."));
        var target = Path.GetFullPath(destination);
        // An archive inside the data folder would be copied into itself and removed by "Delete all data".
        if (IsSameOrInside(root, target))
            throw new ArgumentException(Loc.T("Choose a location outside the TypeWhisper data folder."), nameof(destination));
        // Its own rules keep an earlier version's settings out, which the data folder's rules would copy.
        if ((previousVersionData ?? []).Any(place => IsSameOrInside(root, place.Root) || IsSameOrInside(place.Root, root)))
            throw new ArgumentException("An earlier version's folder must not overlap the data folder.", nameof(previousVersionData));
        // The same for an earlier version's data: it is copied into the archive and removed by "Delete all data" too.
        if ((previousVersionData ?? []).SelectMany(PlacePaths).Any(path => IsSameOrInside(path, target)))
            throw new ArgumentException(Loc.T("Choose a location outside the folders of earlier TypeWhisper versions."), nameof(destination));
        var folder = Path.GetDirectoryName(target) ?? throw new IOException(Loc.T("The export destination has no folder."));

        var temporary = Path.Join(folder, ".typewhisper-export-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            UserDataExportResult result;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8);
                var backup = await TryCreateBackupAsync(root, cancellationToken).ConfigureAwait(false);
                if (backup is not null) await WriteTextAsync(archive, BackupEntryName, backup, cancellationToken).ConfigureAwait(false);
                var skipped = new List<string>();
                var files = 0;
                long bytes = 0;
                var hasPreviousVersion = false;
                var recordings = EnumerateRecordings(recordingFolders ?? [], skipped);
                foreach (var (path, entryName, skippedName) in EnumerateSources(root, previousVersionData ?? [], skipped).Concat(recordings))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var isRecording = entryName.StartsWith(RecordingsFolderName + "/", StringComparison.Ordinal);
                    var copied = await TryCopyFileAsync(archive, path, entryName, isRecording, cancellationToken).ConfigureAwait(false);
                    if (copied is null) { skipped.Add(skippedName); continue; }
                    files++;
                    hasPreviousVersion |= entryName.StartsWith(PreviousVersionFolderName + "/", StringComparison.Ordinal);
                    bytes += copied.Value;
                    progress?.Report(new(files, bytes));
                }
                result = new(files, bytes, backup is not null, skipped);
                await WriteTextAsync(archive, ReadMeEntryName, ReadMe(result, hasPreviousVersion, recordingFolders ?? []), cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, target, overwrite: true);
            return result;
        }
        catch (Exception ex)
        {
            // The partial archive holds the same data as a finished one, so a copy that stays behind is named.
            if (!TryDelete(temporary))
                throw new IOException(Loc.T("The export did not finish, and its partial file could not be removed. Delete it yourself: {0}", temporary), ex);
            throw;
        }
    }

    // Only a missing file counts as removed: an inaccessible one can look absent to File.Exists.
    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Whether a data-folder entry stays out of the export.</summary>
    /// <param name="relativePath">Path relative to the data folder, with either separator.</param>
    /// <param name="isDirectory">Whether the entry is a folder.</param>
    public static bool IsExcluded(string relativePath, bool isDirectory)
    {
        var segments = relativePath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return true;
        // Dot-prefixed entries are internal: restore journals, staging folders, locks and the deletion marker.
        if (segments.Any(segment => segment.StartsWith('.'))) return true;
        if (ExcludedTopLevel.Contains(segments[0])) return true;
        // A plugin keeps its settings, scripts and memories as files in its own folder; subfolders hold models and runtimes.
        if (string.Equals(segments[0], "PluginData", StringComparison.OrdinalIgnoreCase) &&
            (segments.Length > 3 || segments.Length == 3 && isDirectory)) return true;
        // A module keeps files it can download again, such as models, in the "models" folder of its own folder. Only
        // the folder: a file with that name is the module's data.
        if (string.Equals(segments[0], ModuleDataFolderName, StringComparison.OrdinalIgnoreCase) && segments.Length >= 3
            && string.Equals(segments[2], ModuleDownloadsFolderName, StringComparison.OrdinalIgnoreCase)
            && (segments.Length > 3 || isDirectory)) return true;
        return !isDirectory && ExcludedExtensions.Contains(Path.GetExtension(segments[^1]));
    }

    private static IEnumerable<(string Path, string EntryName, string SkippedName)> EnumerateSources(string root,
        IReadOnlyList<ErasureTarget> previousVersionData, List<string> skipped)
    {
        foreach (var (path, relative) in EnumerateFolder(root, root, IsExcluded, "", skipped, required: true))
            yield return (path, ProfileFolderName + "/" + relative, relative);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var place in previousVersionData)
        {
            var placeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(place.Root));
            var prefix = PreviousVersionFolderName + "/" + UniqueName(placeRoot, names) + "/";
            try { File.GetAttributes(placeRoot); }
            // Nothing to copy when the earlier version never used this place, or it was already deleted.
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            // Present but unreadable: reported like any folder that cannot be listed.
            catch (Exception ex) when (IsFileSystemFailure(ex)) { skipped.Add(prefix); continue; }
            var entries = place.Entries is null ? null : new HashSet<string>(place.Entries, StringComparer.OrdinalIgnoreCase);
            bool Excluded(string relative, bool isDirectory)
            {
                var segments = relative.Split('/');
                return entries?.Contains(segments[0]) == false || PreviousVersionDownloads.Contains(segments[0]) ||
                    !isDirectory && (PreviousVersionCredentialFiles.Contains(segments[^1]) || ExcludedTopLevel.Contains(segments[^1])) ||
                    IsExcluded(relative, isDirectory);
            }
            foreach (var (path, relative) in EnumerateFolder(placeRoot, placeRoot, Excluded, prefix, skipped, required: false))
                yield return (path, prefix + relative, prefix + relative);
        }
    }

    private static IEnumerable<(string Path, string EntryName, string SkippedName)> EnumerateRecordings(IReadOnlyList<UserDataExportFolder> folders, List<string> skipped)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            var name = UniqueName(folder.Path, names);
            if (folder.Files is null) skipped.Add(folder.Path);
            foreach (var file in folder.Files ?? []) yield return (file, $"{RecordingsFolderName}/{name}/{Path.GetFileName(file)}", file);
        }
    }

    // Two places with the same folder name must not write the same entries.
    private static string UniqueName(string folder, HashSet<string> names)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } last ? last : string.Concat(folder.Where(char.IsLetterOrDigit));
        var unique = name;
        for (var number = 2; !names.Add(unique); number++) unique = name + "-" + number;
        return unique;
    }

    private static IEnumerable<string> PlacePaths(ErasureTarget place) =>
        place.Entries is null ? [place.Root] : place.Entries.Select(name => Path.Join(place.Root, name));

    // Recursive so every folder on the way stays open while anything below it is read: an open folder cannot be
    // renamed or replaced by a link, which keeps each path inside the data folder until its file is copied.
    // Folders that cannot be listed go to skipped with a trailing slash; a required root failing throws.
    private static IEnumerable<(string Path, string Relative)> EnumerateFolder(string root, string directory,
        Func<string, bool, bool> excluded, string skippedPrefix, List<string> skipped, bool required)
    {
        if (!TryOpenFolder(directory, required && directory == root, out var pin, out var entries))
        {
            // Reported, never silently dropped: an export that looks complete could be trusted as a copy.
            skipped.Add(skippedPrefix + (directory == root ? "" : Path.GetRelativePath(root, directory).Replace('\\', '/') + "/"));
            yield break;
        }
        using (pin)
        {
            // Links are never followed: their target is not part of the data folder.
            foreach (var entry in entries.Where(entry => !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                var full = Path.GetFullPath(entry.FullName);
                if (!ProfileDataEraser.IsStrictlyInside(root, full)) continue;
                var relative = Path.GetRelativePath(root, full).Replace('\\', '/');
                var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
                if (excluded(relative, isDirectory)) continue;
                if (!isDirectory) yield return (full, relative);
                else
                    foreach (var file in EnumerateFolder(root, full, excluded, skippedPrefix, skipped, required))
                        yield return file;
            }
        }
    }

    private static bool TryOpenFolder(string directory, bool required, out IDisposable? pin, out FileSystemInfo[] entries)
    {
        pin = null;
        try
        {
            pin = ProfileDataEraser.PinFolder(directory);
            entries = new DirectoryInfo(directory).GetFileSystemInfos("*", EveryEntry);
            return true;
        }
        catch (Exception ex) when (IsFileSystemFailure(ex) && !required)
        {
            pin?.Dispose();
            pin = null;
            entries = [];
            return false;
        }
        catch
        {
            pin?.Dispose();
            throw;
        }
    }

    /// <returns>The bytes copied, or null when the file was in use, denied or gone.</returns>
    private static async Task<long?> TryCopyFileAsync(ZipArchive archive, string path, string entryName, bool isRecording, CancellationToken cancellationToken)
    {
        FileStream source;
        // Opened before the entry exists, so a file that cannot be read never leaves an empty entry behind.
        try { source = isRecording ? OpenRecording(path) : ProfileDataEraser.OpenFileWithoutFollowing(path); }
        catch (Exception ex) when (IsFileSystemFailure(ex)) { return null; }
        await using (source)
        {
            var entry = archive.CreateEntry(entryName,
                StoredExtensions.Contains(Path.GetExtension(path)) ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
            var modified = File.GetLastWriteTime(path);
            if (modified.Year is >= 1980 and <= 2107) entry.LastWriteTime = modified;
            await using var target = entry.Open();
            await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            // What was read, not the current length: another writer may change the file during the copy.
            return source.Position;
        }
    }

    // The folder belongs to the user and can be in OneDrive, whose files look like links but have no target.
    private static FileStream OpenRecording(string path) => new FileInfo(path).LinkTarget is null
        ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true)
        : throw new IOException($"'{path}' is a link.");

    private static async Task<string?> TryCreateBackupAsync(string root, CancellationToken cancellationToken)
    {
        try { return await new PersistedProfileBackup(root).ExportAsync(PersistedProfileBackup.SupportedCategories, cancellationToken).ConfigureAwait(false); }
        // Too large for the restore format, or a restore awaiting recovery: the folder copy still carries the data.
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task WriteTextAsync(ZipArchive archive, string name, string text, CancellationToken cancellationToken)
    {
        await using var stream = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
        await stream.WriteAsync(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text), cancellationToken).ConfigureAwait(false);
    }

    private static string ReadMe(UserDataExportResult result, bool hasPreviousVersion, IReadOnlyList<UserDataExportFolder> recordingFolders)
    {
        var text = new StringBuilder()
            .Append("TypeWhisper data export\r\n")
            .Append("Created ").Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm zzz")).Append("\r\n\r\n");
        if (result.IncludesBackup)
            text.Append(BackupEntryName).Append(": your dictionary, snippets, workflows and history text in TypeWhisper's backup format. ")
                .Append("Extract it and choose it under Sync & backup > Choose backup to restore.\r\n");
        else
            text.Append("The restorable backup file could not be created for this data (it may exceed the ").Append(PersistedProfileBackup.MaximumMegabytes).Append(" MB backup limit). ")
                .Append(result.Skipped.Count == 0 ? "The same data is in the profile folder.\r\n" : "The profile folder holds the same data except the items listed at the end.\r\n");
        text.Append(ProfileFolderName).Append("/: a copy of your TypeWhisper data folder, including history and its audio, recordings, ")
            .Append("dictionary, snippets, workflows, preferences and plugin settings.\r\n")
            .Append("Plugin settings are copied as each plugin saved them. Besides choices they can hold addresses of your services, ")
            .Append("such as server URLs, and folder paths, so keep this archive private. Plugins normally keep keys and other ")
            .Append("secrets in encrypted storage, which is not exported, but a plugin that could not reach that storage may ")
            .Append("still hold such a value in its settings.\r\n");
        if (hasPreviousVersion)
            text.Append(PreviousVersionFolderName).Append("/: data an earlier TypeWhisper version kept in its own folders, ")
                .Append("such as archived audio and recordings. Its settings and license files are left out because they can hold API keys.\r\n");
        if (recordingFolders.Any(folder => folder.Files is { Count: > 0 }))
            text.Append(RecordingsFolderName).Append("/: the recordings you saved in other folders: ")
                .AppendJoin(", ", recordingFolders.Where(folder => folder.Files is { Count: > 0 }).Select(folder => folder.Path)).Append(".\r\n");
        text.Append("\r\nNot included: API keys and other stored secrets, licenses and account sign-ins, the local API token, ")
            .Append("downloaded models, installed plugins, folders inside a plugin's folder (models, runtimes and sign-ins ")
            .Append("of tools a plugin uses), the History search index, which TypeWhisper builds again from your history, ")
            .Append("and temporary files.\r\n");
        if (result.Skipped.Count > 0)
        {
            text.Append("\r\nThese files and folders were in use or could not be read and are missing from this export:\r\n");
            foreach (var path in result.Skipped) text.Append("  ").Append(path).Append("\r\n");
        }
        return text.ToString();
    }

    private static bool IsSameOrInside(string root, string path)
    {
        var resolvedRoot = ResolveLinks(root);
        var resolved = ResolveLinks(path);
        return string.Equals(resolved, resolvedRoot, ProfileDataEraser.PathComparison) ||
            resolved.StartsWith(resolvedRoot + Path.DirectorySeparatorChar, ProfileDataEraser.PathComparison);
    }

    /// <summary>Resolves every existing link along <paramref name="path"/>, so a junction into the data folder is recognized.</summary>
    private static string ResolveLinks(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var current = Path.GetPathRoot(full) ?? "";
        foreach (var segment in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Join(current, segment);
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                    current = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName));
            }
            catch (Exception ex) when (IsFileSystemFailure(ex))
            {
                // An unreadable part is compared as written; the rest of the path is still resolved.
            }
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    private static bool IsFileSystemFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or SecurityException;
}
