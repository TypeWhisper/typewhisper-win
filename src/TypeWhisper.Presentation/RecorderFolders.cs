namespace TypeWhisper.Presentation;

/// <summary>The recordings of all folders.</summary>
/// <param name="Entries">What was found, the newest first.</param>
/// <param name="Unavailable">The folder for new recordings when it cannot be used right now, otherwise null.</param>
/// <param name="Rest">The complete answer when a folder takes long, such as one on a network drive that is away, otherwise null.</param>
public sealed record RecorderLibrary(IReadOnlyList<RecorderLibraryEntry> Entries, string? Unavailable, Task<RecorderLibrary>? Rest = null);

/// <summary>
/// Where new recordings go and which folders are listed. Recordings stay where they were saved, so a folder that was used
/// before is still listed. A chosen folder that cannot be used never costs a recording: it is saved in the folder of the app.
/// </summary>
public sealed class RecorderFolders(string defaultFolder, RecorderPreferencesStore preferences, TimeSpan? patience = null)
{
    /// <summary>How many folders of the past are listed.</summary>
    public const int MaximumEarlierFolders = 10;
    // A drive that is away can take half a minute to say so.
    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(3);
    private readonly Dictionary<string, Task<IReadOnlyList<RecorderLibraryEntry>?>> _reading = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder of the app, which is always there.</summary>
    public string Default { get; } = Normalize(defaultFolder);
    /// <summary>The folder the user chose, or null for the one of the app.</summary>
    public string? Chosen => preferences.Current.Folder;
    /// <summary>Where new recordings are meant to go.</summary>
    public string Current => Chosen ?? Default;
    /// <summary>All folders with recordings, the current one first.</summary>
    public IReadOnlyList<string> Listed => [.. new[] { Current, Default }.Concat(preferences.Current.EarlierFolders).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Saves new recordings in another folder from now on. Returns why that is not possible, or null.</summary>
    /// <param name="folder">The folder, or null for the one of the app.</param>
    /// <param name="watched">The watched folder, whose files are transcribed once more, or null.</param>
    public async Task<string?> ChooseAsync(string? folder, string? watched)
    {
        var chosen = string.IsNullOrWhiteSpace(folder) || Same(folder, Default) ? null : Normalize(folder);
        if (chosen is not null)
        {
            if (watched is { Length: > 0 } && Same(chosen, watched))
                return Loc.T("“{0}” is the watched folder. New recordings would be transcribed there a second time. Choose another folder.", NameOf(chosen));
            if (!await Task.Run(() => CanWrite(chosen)))
                return Loc.T("Recordings cannot be saved in “{0}”. Choose a folder you can write to.", NameOf(chosen));
        }
        var before = preferences.Current;
        var earlier = before.Folder is { } previous ? before.EarlierFolders.Prepend(previous) : before.EarlierFolders;
        return preferences.Save(before with
        {
            Folder = chosen,
            EarlierFolders = [.. earlier.Where(path => chosen is null || !Same(path, chosen)).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaximumEarlierFolders)]
        });
    }

    /// <summary>Saves a recording in the chosen folder, or in the one of the app when that fails.</summary>
    /// <param name="spool">The recording.</param>
    /// <param name="title">Its name.</param>
    /// <param name="separate">Whether the microphone and the computer sound stay apart.</param>
    /// <returns>The saved file, and the folder it could not be saved in, or null.</returns>
    public async Task<(string Path, string? Missed)> SaveAsync(RecorderSpool spool, string? title = null, bool separate = false)
    {
        ArgumentNullException.ThrowIfNull(spool);
        if (Chosen is not { } chosen) return (await RecorderWavStore.SaveAsync(Default, spool, title, separate), null);
        if (await IsThereAsync(chosen))
            try { return (await RecorderWavStore.SaveAsync(chosen, spool, title, separate), null); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.TraceWarning("A recording could not be saved in the chosen folder: {0}", ex.GetType().Name); }
        return (await RecorderWavStore.SaveAsync(Default, spool, title, separate), chosen);
    }

    /// <summary>Whether a recording was already saved in one of the folders that can be reached.</summary>
    public async Task<bool> IsPublishedAsync(RecorderSpool spool)
    {
        foreach (var folder in Listed)
            if (await IsThereAsync(folder) && await Task.Run(() => RecorderWavStore.IsPublished(folder, spool))) return true;
        return false;
    }

    /// <summary>Reads all folders at once and does not wait long for one that does not answer.</summary>
    public async Task<RecorderLibrary> ReadAsync(CancellationToken ct = default)
    {
        var current = Current;
        var own = new RecorderLibraryStore(Default).ReadAsync(ct);
        var others = Listed.Where(folder => !Same(folder, Default)).Select(folder => (Folder: folder, Entries: ReadOther(folder))).ToArray();
        var all = Task.WhenAll(others.Select(other => other.Entries));
        var entries = await own;
        if (!all.IsCompleted) await Task.WhenAny(all, Task.Delay(_patience, ct));
        ct.ThrowIfCancellationRequested();
        return all.IsCompleted ? Result() : Result() with { Rest = RestAsync() };

        async Task<RecorderLibrary> RestAsync() { await all; return Result(); }

        RecorderLibrary Result() => new(
            [.. entries.Concat(others.Where(other => other.Entries.IsCompletedSuccessfully).SelectMany(other => other.Entries.Result ?? []))
                .OrderByDescending(entry => entry.CreatedAt).ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)],
            others.Any(other => Same(other.Folder, current) && (!other.Entries.IsCompletedSuccessfully || other.Entries.Result is null)) ? current : null);
    }

    /// <summary>One recording by itself.</summary>
    public RecorderLibraryEntry Read(string path) => StoreOf(path).Read(path);
    /// <summary>Deletes a recording in one of the listed folders.</summary>
    public void Delete(string path) => StoreOf(path).Delete(path);
    /// <summary>Checks a recording right before it is played.</summary>
    public string ResolvePlaybackPath(string path) => StoreOf(path).ResolvePlaybackPath(path);

    /// <summary>Whether two paths are the same folder.</summary>
    public static bool Same(string one, string other) => string.Equals(Normalize(one), Normalize(other), StringComparison.OrdinalIgnoreCase);
    /// <summary>The last part of a path, or the path of a whole drive.</summary>
    public static string NameOf(string folder) => Path.GetFileName(Normalize(folder)) is { Length: > 0 } name ? name : folder;

    // A path outside the listed folders is refused by the store of the app's folder.
    private RecorderLibraryStore StoreOf(string path)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
        return Listed.FirstOrDefault(listed => !Same(listed, Default) && Same(listed, folder)) is { } other ? new(other, shared: true) : new(Default);
    }

    // Null when the folder is not there. A folder that has not answered yet is not asked a second time.
    private Task<IReadOnlyList<RecorderLibraryEntry>?> ReadOther(string folder)
    {
        lock (_reading)
        {
            if (_reading.TryGetValue(folder, out var running) && !running.IsCompleted) return running;
            return _reading[folder] = Task.Run(async () =>
            {
                try { return Directory.Exists(folder) ? await new RecorderLibraryStore(folder, shared: true).ReadAsync() : null; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            });
        }
    }

    private async Task<bool> IsThereAsync(string folder)
    {
        if (Same(folder, Default)) return true;
        var there = Task.Run(() => Directory.Exists(folder));
        return await Task.WhenAny(there, Task.Delay(_patience)) == there && await there;
    }

    private static bool CanWrite(string folder)
    {
        var probe = Path.Combine(folder, $".typewhisper-{Guid.NewGuid():N}.tmp");
        try
        {
            if (!Directory.Exists(folder)) return false;
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
}
