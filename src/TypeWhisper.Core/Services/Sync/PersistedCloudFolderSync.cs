using System.Text.Json;
using System.Text.Json.Serialization;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.Sync;

/// <summary>Persistent folder choice and per-device synchronization progress.</summary>
public sealed record CloudFolderSyncPreferences(string? Folder = null, bool Enabled = false, CloudFolderSyncState? State = null);

/// <summary>Synchronizes isolated profile catalogs without holding profile locks during cloud I/O.</summary>
public sealed class PersistedCloudFolderSync
{
    private readonly string _root;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // The pass that may save progress. One that was given up can go on much later, when another folder is chosen.
    private readonly object _progress = new();
    private object? _pass;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private string PreferencesPath => Path.Combine(_root, "cloud-folder-sync.json");
    /// <summary>The saved folder and sync progress.</summary>
    public CloudFolderSyncPreferences Preferences { get; private set; }

    /// <summary>Loads preferences for this explicit profile; malformed data fails closed.</summary>
    public PersistedCloudFolderSync(string profileRoot)
    {
        _root = Path.GetFullPath(profileRoot);
        Preferences = File.Exists(PreferencesPath)
            ? JsonSerializer.Deserialize<CloudFolderSyncPreferences>(File.ReadAllText(PreferencesPath), Json)
                ?? throw new JsonException(Loc.T("Invalid sync preferences.")) : new();
    }

    /// <summary>Changes the selected folder or pauses sync. Remote files are never removed.</summary>
    public void Configure(string? folder, bool enabled)
    {
        if (!_gate.Wait(0)) throw new InvalidOperationException(Loc.T("Wait for synchronization to finish."));
        try
        {
            folder = Check(folder, enabled);
            var next = new CloudFolderSyncPreferences(folder, enabled, IsAnotherFolder(folder) || Preferences.State is null ? new() { DeviceId = NewDeviceId() } : Preferences.State);
            Save(next); Preferences = next;
        }
        finally { _gate.Release(); }
    }

    // With equal dates, the larger device id wins on every platform. In a new folder a PC sends entries of other devices
    // too, without the formatting it does not keep. A Mac that sends the same entry there has to win, so ids start with zeros.
    private static string NewDeviceId() => "00000000" + Guid.NewGuid().ToString()[8..];

    /// <summary>Returns the folder as it is saved, or throws with the reason why it cannot be used.</summary>
    public string? Check(string? folder, bool enabled)
    {
        folder = string.IsNullOrWhiteSpace(folder) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (enabled && (folder is null || !Directory.Exists(folder))) throw new IOException(Loc.T("Choose an available sync folder first."));
        if (folder is not null && (folder.Equals(_root, StringComparison.OrdinalIgnoreCase) || folder.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(Loc.T("Choose a cloud folder outside the TypeWhisper profile."));
        return folder;
    }

    /// <summary>Whether a checked folder is not the one that is saved, so sync starts anew in it.</summary>
    public bool IsAnotherFolder(string? folder) => !string.Equals(folder, Preferences.Folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Exchanges operations and commits only if local catalogs still match the captured snapshot. A pass that
    /// changed nothing leaves the catalogs and the preferences file alone. What this device wrote to the folder is
    /// remembered as soon as it is there, even if the rest of the pass fails.
    /// </summary>
    /// <param name="canUseSync">Rechecked before publication so access loss cannot commit remote changes.</param>
    /// <param name="publish">Optional host dispatcher; run the action and refresh live consumers before returning.</param>
    /// <param name="ct">
    /// Cancellation prevents local publication. Only what is already in the folder counts as sent. If the folder does not
    /// answer, the pass is left behind after a moment, and then it changes neither the folder nor the progress any more.
    /// </param>
    public async Task<CloudFolderSyncResult> SyncAsync(Func<bool> canUseSync, Func<Action, bool, Task>? publish = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var pass = new object();
        lock (_progress) _pass = pass;
        try
        {
            var preferences = Preferences;
            if (!preferences.Enabled) throw new InvalidOperationException(Loc.T("Synchronization is paused."));
            if (!canUseSync()) throw new CloudFolderSyncNotEntitledException();
            // A folder on the network can take long to answer, or never do.
            if (preferences.Folder is null || !await CloudFolderSyncWork.RunAsync(() => Directory.Exists(preferences.Folder), ct).ConfigureAwait(false)) throw new IOException(Loc.T("The sync folder is unavailable. Check your cloud provider."));
            var state = CloudFolderSyncJson.Deserialize<CloudFolderSyncState>(CloudFolderSyncJson.Serialize(preferences.State ?? new()))!;
            // The engine stamps LastSyncAt on every pass; compare without it so a pass that changed nothing is recognized.
            var savedState = preferences.State is { } saved ? CloudFolderSyncJson.Serialize(saved with { LastSyncAt = null }) : null;
            var dictionaryPath = Path.Combine(_root, "dictionary.json");
            var snippetsPath = Path.Combine(_root, "snippets.json");
            byte[]? dictionaryBytes, snippetBytes;
            BufferStore buffer;
            using (ProfileMutationCoordinator.Enter())
            {
                dictionaryBytes = Read(dictionaryPath); snippetBytes = Read(snippetsPath);
                if (dictionaryBytes is null && state.KnownLocalItemIds.Any(id => id.StartsWith("dictionary:", StringComparison.Ordinal)) ||
                    snippetBytes is null && state.KnownLocalItemIds.Any(id => id.StartsWith("snippet:", StringComparison.Ordinal)))
                    throw new IOException(Loc.T("A previously synchronized local catalog is missing. Restore it before syncing again."));
                buffer = new(ReadEntries<DictionaryEntry>(dictionaryBytes), ReadEntries<Snippet>(snippetBytes));
            }
            // Installed term packs share dictionary.json, so they count toward its size limit.
            var packEntries = buffer.Dictionary.Count(entry => !BufferStore.Personal(entry));
            void SaveProgress()
            {
                lock (_progress)
                {
                    if (_pass != pass) throw new OperationCanceledException(ct);
                    savedState = CloudFolderSyncJson.Serialize(state with { LastSyncAt = null });
                    // A copy, because the pass goes on changing its state.
                    preferences = preferences with { State = CloudFolderSyncJson.Deserialize<CloudFolderSyncState>(CloudFolderSyncJson.Serialize(state)) };
                    Save(preferences); Preferences = preferences;
                }
            }
            var result = await CloudFolderSyncWork.RunAsync(() => CloudFolderSyncEngine.SyncAsync(preferences.Folder, buffer, state,
                new PaidEntitlements(true), cancellationToken: ct, reservedDictionaryItems: packEntries, saveProgress: SaveProgress).GetAwaiter().GetResult(), ct).ConfigureAwait(false);
            var stateUnchanged = !buffer.DictionaryChanged && !buffer.SnippetsChanged
                && savedState == CloudFolderSyncJson.Serialize(state with { LastSyncAt = null });
            void Commit()
            {
                ct.ThrowIfCancellationRequested();
                if (!canUseSync()) throw new CloudFolderSyncNotEntitledException();
                using var mutation = ProfileMutationCoordinator.Enter();
                if (!Same(dictionaryBytes, Read(dictionaryPath)) || !Same(snippetBytes, Read(snippetsPath)))
                    throw new InvalidOperationException(Loc.T("Local entries changed during sync. They were kept; synchronize again."));
                // An entry removed by another device's deletion is forgotten before it leaves the catalog. If the app ended in
                // between, the next pass would take it for deleted here and remove it again from devices that added it anew.
                var known = preferences.State?.KnownLocalItemIds ?? [];
                var removed = known.Except(state.KnownLocalItemIds).ToArray();
                void SaveKnown(IEnumerable<string> ids)
                {
                    preferences = preferences with { State = preferences.State! with { KnownLocalItemIds = ids.ToHashSet(StringComparer.Ordinal) } };
                    Preferences = preferences; Save(preferences);
                }
                var dictionarySaved = false;
                try
                {
                    if (removed.Length > 0) SaveKnown(known.Except(removed));
                    // Atomic per catalog. If a later write fails, leave the rest of the progress unchanged; replay is idempotent.
                    if (buffer.DictionaryChanged) AtomicFileWriter.WriteAllText(dictionaryPath, JsonSerializer.Serialize(buffer.Dictionary, Json));
                    dictionarySaved = true;
                    if (buffer.SnippetsChanged) AtomicFileWriter.WriteAllText(snippetsPath, JsonSerializer.Serialize(buffer.Snippets, Json));
                }
                catch when (removed.Length > 0)
                {
                    // What is still in its catalog is known again, or deleting it here would not reach the other devices.
                    try { SaveKnown(known.Except(removed.Where(id => dictionarySaved && !id.StartsWith("snippet:", StringComparison.Ordinal)))); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("Sync progress was not saved: {0}", ex.Message); }
                    throw;
                }
                // Save flushes to disk on the publishing thread, usually the UI thread; a pass that changed nothing skips it.
                if (stateUnchanged) return;
                var next = preferences with { State = state };
                Save(next); Preferences = next;
            }
            if (publish is null) Commit(); else await publish(Commit, result.MutationsApplied > 0).ConfigureAwait(false);
            return result;
        }
        finally
        {
            lock (_progress) _pass = null;
            _gate.Release();
        }
    }

    private void Save(CloudFolderSyncPreferences preferences) => AtomicFileWriter.WriteAllText(PreferencesPath, JsonSerializer.Serialize(preferences, Json));
    private static byte[]? Read(string path) { try { return File.ReadAllBytes(path); } catch (FileNotFoundException) { return null; } catch (DirectoryNotFoundException) { return null; } }
    private static bool Same(byte[]? a, byte[]? b) => a is null ? b is null : b is not null && a.AsSpan().SequenceEqual(b);
    private static List<T> ReadEntries<T>(byte[]? bytes) => bytes is null ? [] : JsonSerializer.Deserialize<List<T>>(bytes, Json) ?? throw new JsonException(Loc.T("Invalid local catalog."));

    private sealed class BufferStore : IUserDataSyncStore
    {
        internal List<DictionaryEntry> Dictionary { get; }
        internal List<Snippet> Snippets { get; }
        internal bool DictionaryChanged { get; private set; }
        internal bool SnippetsChanged { get; private set; }
        internal BufferStore(List<DictionaryEntry> dictionary, List<Snippet> snippets)
        {
            if (dictionary.Any(e => e is null || string.IsNullOrWhiteSpace(e.Id) ||
                    (e.EntryType == DictionaryEntryType.Correction && e.IsRegex ? string.IsNullOrEmpty(e.Original) : string.IsNullOrWhiteSpace(e.Original))) ||
                snippets.Any(e => e is null || string.IsNullOrWhiteSpace(e.Id) || string.IsNullOrWhiteSpace(e.Trigger) || e.Replacement is null || e.Tags is null))
                throw new JsonException(Loc.T("Invalid local catalog. No sync was performed."));
            DictionaryChanged = dictionary.Any(e => e.EntryType == DictionaryEntryType.Term && e.IsRegex);
            Dictionary = DictionaryChanged
                ? dictionary.Select(e => e.EntryType == DictionaryEntryType.Term ? e with { IsRegex = false } : e).ToList()
                : dictionary;
            Snippets = snippets;
        }
        internal static bool Personal(DictionaryEntry e) => !e.Id.StartsWith("pack:", StringComparison.Ordinal);
        public UserDataSyncSnapshot Snapshot() => new(
            Dictionary.Where(Personal).Select(e => new UserDataSyncDictionaryEntry(
                e.EntryType == DictionaryEntryType.Term ? UserDataSyncDictionaryEntryType.Term : UserDataSyncDictionaryEntryType.Correction,
                e.Original, e.Replacement, e.CaseSensitive, e.IsEnabled, e.CreatedAt, e.UpdatedAt == default ? e.CreatedAt : e.UpdatedAt, e.Source,
                e.EntryType == DictionaryEntryType.Correction && e.IsRegex, e.CtcMinSimilarity)).ToArray(),
            Snippets.Select(e => new UserDataSyncSnippet(e.Trigger, e.Replacement, e.CaseSensitive, e.IsEnabled,
                e.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), e.CreatedAt, e.UpdatedAt == default ? e.CreatedAt : e.UpdatedAt)).ToArray());
        public void Apply(IReadOnlyList<UserDataSyncMutation> mutations)
        {
            foreach (var mutation in mutations)
            {
                switch (mutation)
                {
                    case UserDataSyncMutation.DeleteDictionary d:
                        DictionaryChanged |= Dictionary.RemoveAll(e => Personal(e) && UserDataSyncIdentity.DictionaryItemId(e.EntryType, e.Original, e.IsRegex) == d.ItemId) > 0;
                        break;
                    case UserDataSyncMutation.DeleteSnippet d:
                        SnippetsChanged |= Snippets.RemoveAll(e => UserDataSyncIdentity.SnippetItemId(e.Trigger) == d.ItemId) > 0;
                        break;
                    case UserDataSyncMutation.UpsertDictionary u:
                        var e = u.Entry;
                        var id = UserDataSyncIdentity.DictionaryItemId(e.EntryType, e.Original, e.IsRegex);
                        var old = Dictionary.FirstOrDefault(x => Personal(x) && UserDataSyncIdentity.DictionaryItemId(x.EntryType, x.Original, x.IsRegex) == id);
                        var entry = (old ?? new DictionaryEntry { Id = Guid.NewGuid().ToString(), Original = e.Original, EntryType = e.EntryType == UserDataSyncDictionaryEntryType.Term ? DictionaryEntryType.Term : DictionaryEntryType.Correction })
                            with { Original = e.Original, Replacement = e.Replacement, CaseSensitive = e.CaseSensitive, IsEnabled = e.IsEnabled, CreatedAt = e.CreatedAt, UpdatedAt = e.UpdatedAt, Source = e.Source,
                                IsRegex = e.EntryType == UserDataSyncDictionaryEntryType.Correction && (e.IsRegexFieldPresent ? e.IsRegex : (old?.IsRegex ?? false)), CtcMinSimilarity = e.StoredCtcMinSimilarity(old?.CtcMinSimilarity) };
                        Dictionary.RemoveAll(x => Personal(x) && UserDataSyncIdentity.DictionaryItemId(x.EntryType, x.Original, x.IsRegex) == id);
                        Dictionary.Add(entry); DictionaryChanged = true;
                        break;
                    case UserDataSyncMutation.UpsertSnippet u:
                        var n = u.Snippet;
                        var key = UserDataSyncIdentity.SnippetItemId(n.Trigger);
                        var previous = Snippets.FirstOrDefault(x => UserDataSyncIdentity.SnippetItemId(x.Trigger) == key);
                        var next = (previous ?? new Snippet { Id = Guid.NewGuid().ToString(), Trigger = n.Trigger, Replacement = n.Replacement })
                            with { Trigger = n.Trigger, Replacement = n.Replacement, CaseSensitive = n.CaseSensitive, IsEnabled = n.IsEnabled, CreatedAt = n.CreatedAt, UpdatedAt = n.UpdatedAt, Tags = string.Join(",", n.Tags) };
                        Snippets.RemoveAll(x => UserDataSyncIdentity.SnippetItemId(x.Trigger) == key);
                        Snippets.Add(next); SnippetsChanged = true;
                        break;
                }
            }
        }
        public Guid ObserveLocalChanges(Action handler) => Guid.NewGuid();
        public void RemoveLocalChangeObserver(Guid id) { }
    }
}
