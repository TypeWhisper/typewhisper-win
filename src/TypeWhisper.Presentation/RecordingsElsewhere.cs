using TypeWhisper.Core.Services.UserData;

namespace TypeWhisper.Presentation;

/// <summary>
/// The recordings in folders the user chose. "Export all data" and "Delete all data" work on the data folder of the app,
/// where these are not. Such a folder belongs to the user: it stays, and so does everything in it that is not surely a
/// recording of TypeWhisper.
/// </summary>
public static class RecordingsElsewhere
{
    /// <summary>The folder for new recordings and the ones before it, as far as they are outside the data folder.</summary>
    /// <param name="profile">The data folder.</param>
    /// <param name="preferences">Where recordings go and went.</param>
    public static IReadOnlyList<string> Folders(string profile, RecorderPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return [.. new[] { preferences.Folder }.OfType<string>().Concat(preferences.EarlierFolders)
            .Where(folder => !RecorderFolders.Same(folder, profile) && !ProfileDataEraser.IsStrictlyInside(profile, folder))
            .Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Which folders are there and which cannot be reached now, such as one on a drive that is away. One the user deleted is
    /// neither. A drive that is away can take half a minute to say so.
    /// </summary>
    /// <param name="folders">The folders.</param>
    /// <param name="patience">How long to wait for an answer, or null for three seconds.</param>
    public static Task<(IReadOnlyList<string> There, IReadOnlyList<string> Away)> LookAsync(IReadOnlyList<string> folders, TimeSpan? patience = null) =>
        LookAsync(folders, patience, Directory.Exists);

    internal static async Task<(IReadOnlyList<string> There, IReadOnlyList<string> Away)> LookAsync(IReadOnlyList<string> folders, TimeSpan? patience, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var answers = folders.Select(folder => Task.Run(() => IsThere(folder, exists))).ToArray();
        await Task.WhenAny(Task.WhenAll(answers), Task.Delay(patience ?? TimeSpan.FromSeconds(3))).ConfigureAwait(false);
        // Asked once, so a folder that answers in between is not in both lists or in none.
        var there = answers.Select(answer => answer.IsCompletedSuccessfully ? answer.Result : null).ToArray();
        return ([.. folders.Where((_, index) => there[index] is true)], [.. folders.Where((_, index) => there[index] is null)]);
    }

    // Null when the drive or the network share is not there, so nobody knows about the folder.
    private static bool? IsThere(string folder, Func<string, bool> exists) =>
        exists(folder) ? true : exists(Path.GetPathRoot(folder)!) ? false : null;

    /// <summary>What an export copies: the recordings the app lists for these folders.</summary>
    /// <param name="folders">The folders.</param>
    /// <param name="patience">How long to wait for a folder, or null for three seconds.</param>
    public static async Task<IReadOnlyList<UserDataExportFolder>> ForExportAsync(IReadOnlyList<string> folders, TimeSpan? patience = null)
    {
        var (there, away) = await LookAsync(folders, patience).ConfigureAwait(false);
        var result = away.Select(folder => new UserDataExportFolder(folder, null)).ToList();
        foreach (var folder in there)
        {
            IReadOnlyList<string>? files = null;
            try { files = [.. (await new RecorderLibraryStore(folder, shared: true).ReadAsync().ConfigureAwait(false)).Select(entry => entry.FilePath)]; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            result.Add(new(folder, files));
        }
        return result;
    }

    /// <summary>
    /// Deletes the recordings that have the name TypeWhisper gave them and also say inside that they are recordings of it.
    /// What was renamed, edited in another program, only exists online or lies in a folder below is left alone.
    /// </summary>
    /// <returns>How many of them, or folders that could not be read, are left.</returns>
    /// <param name="folders">The folders.</param>
    public static int Delete(IReadOnlyList<string> folders) => Delete(folders, Directory.Exists);

    internal static int Delete(IReadOnlyList<string> folders, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var left = 0;
        foreach (var folder in folders)
        {
            // Nothing is left in a folder that was deleted. One on a drive that is away can still hold recordings.
            var there = IsThere(folder, exists);
            if (there is null) left++;
            if (there is not true) continue;
            var store = new RecorderLibraryStore(folder, shared: true);
            try
            {
                foreach (var entry in store.ReadAsync().GetAwaiter().GetResult().Where(entry => RecorderWavStore.IsRecordingName(entry.FilePath)))
                    if (entry.Info is not null ? !TryDelete(store, entry.FilePath) : entry.Error is not null && IsInUse(entry.FilePath)) left++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left++; }
        }
        return left;
    }

    private static bool TryDelete(RecorderLibraryStore store, string path)
    {
        try { store.Delete(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // A file nobody can open now may be a recording. A damaged one opens, but does not say what it is.
    private static bool IsInUse(string path)
    {
        try { using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read); return false; }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new FileInfo(path).LinkTarget is null; }
    }
}
