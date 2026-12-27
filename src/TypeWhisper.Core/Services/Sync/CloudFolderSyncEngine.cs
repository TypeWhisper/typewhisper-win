using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.Sync;

/// <summary>
/// Lists the supported cloud folder sync provider values.
/// </summary>
public enum CloudFolderSyncProvider
{
    /// <summary>
    /// Represents the i cloud drive option.
    /// </summary>
    ICloudDrive,
    /// <summary>
    /// Represents the one drive option.
    /// </summary>
    OneDrive,
    /// <summary>
    /// Represents the dropbox option.
    /// </summary>
    Dropbox,
    /// <summary>
    /// Represents the custom option.
    /// </summary>
    Custom
}

/// <summary>
/// Provides cloud folder sync provider detector behavior.
/// </summary>
public static class CloudFolderSyncProviderDetector
{
    /// <summary>
    /// Detects.
    /// </summary>
    public static CloudFolderSyncProvider Detect(string? folderPath)
    {
        var path = (folderPath ?? string.Empty).ToLowerInvariant();
        if (path.Contains("mobile documents", StringComparison.Ordinal) ||
            path.Contains("icloud drive", StringComparison.Ordinal) ||
            path.Contains("iclouddrive", StringComparison.Ordinal))
        {
            return CloudFolderSyncProvider.ICloudDrive;
        }

        if (path.Contains("onedrive", StringComparison.Ordinal))
            return CloudFolderSyncProvider.OneDrive;

        if (path.Contains("dropbox", StringComparison.Ordinal))
            return CloudFolderSyncProvider.Dropbox;

        return CloudFolderSyncProvider.Custom;
    }
}

/// <summary>
/// Provides cloud folder sync not entitled exception behavior.
/// </summary>
public sealed class CloudFolderSyncNotEntitledException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the CloudFolderSyncNotEntitledException class.
    /// </summary>
    public CloudFolderSyncNotEntitledException()
        : base(Loc.T("Cloud Folder Sync requires an active Commercial license."))
    {
    }
}

/// <summary>
/// Provides cloud folder sync missing store exception behavior.
/// </summary>
public sealed class CloudFolderSyncMissingStoreException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the CloudFolderSyncMissingStoreException class.
    /// </summary>
    public CloudFolderSyncMissingStoreException()
        : base(Loc.T("TypeWhisper user data is unavailable."))
    {
    }
}

/// <summary>
/// Represents cloud folder sync state data.
/// </summary>
public sealed record CloudFolderSyncState
{
    /// <summary>
    /// Returns the device id.
    /// </summary>
    public string DeviceId { get; set; } = Guid.NewGuid().ToString();
    /// <summary>
    /// Gets or sets the known local item ids value.
    /// </summary>
    public HashSet<string> KnownLocalItemIds { get; set; } = [];
    /// <summary>
    /// Gets or sets the exported item versions value.
    /// </summary>
    public Dictionary<string, string> ExportedItemVersions { get; set; } = [];
    /// <summary>
    /// Gets or sets the applied operation ids value.
    /// </summary>
    public HashSet<string> AppliedOperationIds { get; set; } = [];
    /// <summary>
    /// Gets or sets the last sync at value.
    /// </summary>
    public DateTime? LastSyncAt { get; set; }
}

/// <summary>
/// Represents cloud folder sync result data.
/// </summary>
/// <param name="OperationsRead">Operations read supplied to the member.</param>
/// <param name="OperationsWritten">Operations written supplied to the member.</param>
/// <param name="MutationsApplied">Mutations applied supplied to the member.</param>
/// <param name="SyncedAt">Synced at supplied to the member.</param>
/// <param name="HeldForReview">
/// Received entries that were saved turned off because they use a regular expression, line breaks or the
/// clipboard. They stay off until someone turns them on in this app.
/// </param>
public sealed record CloudFolderSyncResult(
    int OperationsRead,
    int OperationsWritten,
    int MutationsApplied,
    DateTime SyncedAt,
    int HeldForReview = 0);

/// <summary>
/// Represents cloud folder sync manifest data.
/// </summary>
/// <param name="SchemaVersion">Schema version supplied to the member.</param>
/// <param name="CreatedBy">Created by supplied to the member.</param>
/// <param name="UpdatedAt">Updated at supplied to the member.</param>
public sealed record CloudFolderSyncManifest(int SchemaVersion, string CreatedBy, DateTime UpdatedAt);

/// <summary>
/// Represents cloud folder sync device record data.
/// </summary>
/// <param name="DeviceId">Device id supplied to the member.</param>
/// <param name="Platform">Platform supplied to the member.</param>
/// <param name="AppVersion">App version supplied to the member.</param>
/// <param name="UpdatedAt">Updated at supplied to the member.</param>
/// <param name="Name">The name macOS shows for this device.</param>
public sealed record CloudFolderSyncDeviceRecord(
    string DeviceId,
    string Platform,
    string AppVersion,
    DateTime UpdatedAt,
    string? Name = null);

/// <summary>
/// Lists the supported cloud folder sync operation kind values.
/// </summary>
public enum CloudFolderSyncOperationKind
{
    /// <summary>
    /// Represents the upsert option.
    /// </summary>
    Upsert,
    /// <summary>
    /// Represents the delete option.
    /// </summary>
    Delete
}

/// <summary>
/// Represents cloud folder sync operation data.
/// </summary>
public sealed record CloudFolderSyncOperation
{
    /// <summary>
    /// Gets or sets the schema version value.
    /// </summary>
    public int SchemaVersion { get; init; } = 1;
    /// <summary>
    /// Gets or sets the operation id value.
    /// </summary>
    public string OperationId { get; init; } = string.Empty;
    /// <summary>
    /// Gets or sets the device id value.
    /// </summary>
    public string DeviceId { get; init; } = string.Empty;
    /// <summary>
    /// Gets or sets the collection value.
    /// </summary>
    public UserDataSyncCollection Collection { get; init; }
    /// <summary>
    /// Gets or sets the item id value.
    /// </summary>
    public string ItemId { get; init; } = string.Empty;
    /// <summary>
    /// Gets or sets the kind value.
    /// </summary>
    public CloudFolderSyncOperationKind Kind { get; init; }
    /// <summary>
    /// Gets or sets the updated at value.
    /// </summary>
    public DateTime UpdatedAt { get; init; }
    /// <summary>
    /// Gets or sets the deleted at value.
    /// </summary>
    public DateTime? DeletedAt { get; init; }
    /// <summary>
    /// Gets or sets the dictionary value.
    /// </summary>
    public UserDataSyncDictionaryEntry? Dictionary { get; init; }
    /// <summary>
    /// Gets or sets the snippet value.
    /// </summary>
    public UserDataSyncSnippet? Snippet { get; init; }

    /// <summary>
    /// Upserts dictionary.
    /// </summary>
    public static CloudFolderSyncOperation UpsertDictionary(
        UserDataSyncDictionaryEntry entry,
        string itemId,
        string deviceId,
        string? operationId = null) =>
        new()
        {
            SchemaVersion = entry.EntryType == UserDataSyncDictionaryEntryType.Correction && entry.IsRegex ? 2 : 1,
            OperationId = operationId ?? Guid.NewGuid().ToString(),
            DeviceId = deviceId,
            Collection = UserDataSyncCollection.Dictionary,
            ItemId = itemId,
            Kind = CloudFolderSyncOperationKind.Upsert,
            UpdatedAt = entry.UpdatedAt,
            Dictionary = entry
        };

    /// <summary>
    /// Upserts snippet.
    /// </summary>
    public static CloudFolderSyncOperation UpsertSnippet(
        UserDataSyncSnippet snippet,
        string itemId,
        string deviceId,
        string? operationId = null) =>
        new()
        {
            SchemaVersion = 1,
            OperationId = operationId ?? Guid.NewGuid().ToString(),
            DeviceId = deviceId,
            Collection = UserDataSyncCollection.Snippets,
            ItemId = itemId,
            Kind = CloudFolderSyncOperationKind.Upsert,
            UpdatedAt = snippet.UpdatedAt,
            Snippet = snippet
        };

    /// <summary>
    /// Performs delete.
    /// </summary>
    public static CloudFolderSyncOperation Delete(
        UserDataSyncCollection collection,
        string itemId,
        string deviceId,
        DateTime deletedAt,
        string? operationId = null) =>
        new()
        {
            SchemaVersion = itemId.StartsWith(UserDataSyncIdentity.RegexCorrectionPrefix, StringComparison.Ordinal) ? 2 : 1,
            OperationId = operationId ?? Guid.NewGuid().ToString(),
            DeviceId = deviceId,
            Collection = collection,
            ItemId = itemId,
            Kind = CloudFolderSyncOperationKind.Delete,
            UpdatedAt = deletedAt,
            DeletedAt = deletedAt
        };
}

/// <summary>
/// Represents cloud folder sync record data.
/// </summary>
/// <param name="Collection">Collection supplied to the member.</param>
/// <param name="ItemId">Item id supplied to the member.</param>
/// <param name="UpdatedAt">Updated at supplied to the member.</param>
/// <param name="Version">Version supplied to the member.</param>
/// <param name="Dictionary">Dictionary supplied to the member.</param>
/// <param name="Snippet">Snippet supplied to the member.</param>
public sealed record CloudFolderSyncRecord(
    UserDataSyncCollection Collection,
    string ItemId,
    DateTime UpdatedAt,
    string Version,
    UserDataSyncDictionaryEntry? Dictionary,
    UserDataSyncSnippet? Snippet);

/// <summary>
/// Provides cloud folder sync engine behavior.
/// </summary>
public static partial class CloudFolderSyncEngine
{
    private const string PackageDirectoryName = "typewhisper-sync";
    private const string ManifestFileName = "manifest.json";
    private const string DevicesDirectoryName = "devices";
    private const string OperationsDirectoryName = "ops";

    /// <summary>The most entries a local dictionary or snippet catalog holds; the app refuses larger catalogs.</summary>
    public const int MaxCatalogItems = 10_000;
    private const int MaxKeyLength = 160;
    private const int MaxReplacementLength = 10_000;
    private const int MaxTagsLength = 300;

    /// <summary>
    /// Gets the package path.
    /// </summary>
    public static string PackagePath(string folderPath) =>
        Path.Combine(folderPath, EnsureRelativePathSegment(PackageDirectoryName, nameof(PackageDirectoryName)));

    /// <summary>
    /// Returns the folder to sync with when the user picked an existing sync package itself. Both apps add the
    /// package folder, so syncing the package directly would create a nested package the Mac never reads.
    /// </summary>
    public static string SyncFolder(string chosenFolder)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(chosenFolder);
        return string.Equals(Path.GetFileName(trimmed), PackageDirectoryName, StringComparison.OrdinalIgnoreCase)
            && File.Exists(Path.Combine(trimmed, ManifestFileName)) && Path.GetDirectoryName(trimmed) is { Length: > 0 } parent
                ? parent : chosenFolder;
    }

    /// <summary>
    /// Performs sync asynchronously.
    /// </summary>
    /// <param name="folderPath">The chosen sync folder.</param>
    /// <param name="store">The local catalogs.</param>
    /// <param name="state">This device's sync progress; updated by the pass.</param>
    /// <param name="entitlements">Whether sync may run.</param>
    /// <param name="now">The current time.</param>
    /// <param name="cancellationToken">Cancels the pass before local changes are applied.</param>
    /// <param name="reservedDictionaryItems">
    /// Dictionary entries outside the store snapshot, such as installed term packs, that count toward
    /// <see cref="MaxCatalogItems"/>.
    /// </param>
    /// <param name="saveProgress">
    /// Saves <paramref name="state"/>. Called before the first file of an unknown entry is written and again once all
    /// files are in the folder, so a pass that ends early leaves a state that matches the folder.
    /// </param>
    public static Task<CloudFolderSyncResult> SyncAsync(
        string folderPath,
        IUserDataSyncStore? store,
        CloudFolderSyncState state,
        PaidEntitlements entitlements,
        DateTime? now = null, CancellationToken cancellationToken = default,
        int reservedDictionaryItems = 0, Action? saveProgress = null)
    {
        if (!entitlements.CanUseCloudFolderSync)
            throw new CloudFolderSyncNotEntitledException();

        if (store is null)
            throw new CloudFolderSyncMissingStoreException();

        cancellationToken.ThrowIfCancellationRequested();
        var syncNow = NormalizeUtc(now ?? DateTime.UtcNow);
        var deviceId = EnsureRelativePathSegment(state.DeviceId, nameof(state.DeviceId));
        var packagePath = PackagePath(folderPath);
        var operationsPath = Path.Combine(
            packagePath,
            EnsureRelativePathSegment(OperationsDirectoryName, nameof(OperationsDirectoryName)));
        var deviceOperationsPath = Path.Combine(operationsPath, deviceId);
        var devicesPath = Path.Combine(
            packagePath,
            EnsureRelativePathSegment(DevicesDirectoryName, nameof(DevicesDirectoryName)));

        foreach (var directory in new[] { packagePath, operationsPath, deviceOperationsPath, devicesPath })
            CloudFolderSyncFiles.EnsureNotLinked(directory);
        Directory.CreateDirectory(packagePath);
        // Nothing is written to the package of a newer format.
        EnsureManifest(packagePath, syncNow, cancellationToken);
        Directory.CreateDirectory(deviceOperationsPath);
        Directory.CreateDirectory(devicesPath);
        WriteDevice(devicesPath, deviceId, syncNow, cancellationToken);

        var initialSnapshot = store.Snapshot();
        var initialRecords = RecordsFrom(initialSnapshot);
        var legacyRegexIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var knownState = WithoutLegacyWindowsIds(state, initialSnapshot, initialRecords,
            () => ReadOperations(operationsPath, cancellationToken).Operations.Where(operation => IsPlausible(operation, syncNow)),
            out var postponedDeletions);
        var publicationState = knownState;
        if (knownState.KnownLocalItemIds.Any(id => id.StartsWith("dictionary:correction:", StringComparison.Ordinal) &&
            (!knownState.ExportedItemVersions.TryGetValue(id, out var version) || !version.StartsWith("dictionary-v3|", StringComparison.Ordinal))))
        {
            // Use the version this device actually synced. Unseen remote edits cannot
            // change which exact regex a local deletion or mode change targets.
            var previous = ReadOperations(operationsPath, cancellationToken);
            var applied = previous.Operations.Where(operation => state.AppliedOperationIds.Contains(operation.OperationId)).ToArray();
            var known = LegacySynchronizedCorrections(applied, knownState);
            if (!LegacyCorrectionHistoryIsComplete(knownState, known))
            {
                if (applied.Length > 0 || previous.HasUnreadableFiles)
                    throw new IOException(Loc.T("Previously synced correction files are missing or unreadable. Wait for your cloud provider to download them, or choose a new sync folder if the old files were deleted."));
                // Republish local data while retaining unambiguous local deletions.
                // Only unchanged regex rules can withdraw their old folded IDs.
                // Changed rules may have replaced literals that still need deleting.
                var migratedIds = initialRecords.Values
                    .Where(record => record.Dictionary is { EntryType: UserDataSyncDictionaryEntryType.Correction, IsRegex: true })
                    .SelectMany(record => FoldedIds(record.Dictionary!).Select(id => (Id: id, Entry: record.Dictionary!)))
                    .Where(pair => knownState.ExportedItemVersions.TryGetValue(pair.Id, out var version) &&
                        (version == VersionString(pair.Entry.UpdatedAt) || version == "dictionary-v2|" + VersionString(pair.Entry.UpdatedAt)))
                    .Select(pair => pair.Id);
                publicationState = knownState with
                {
                    KnownLocalItemIds = knownState.KnownLocalItemIds.Except(migratedIds, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal),
                    ExportedItemVersions = []
                };
            }
            foreach (var (id, operation) in known)
                if (knownState.KnownLocalItemIds.Contains(id) &&
                    (!knownState.ExportedItemVersions.TryGetValue(id, out var version) || !version.StartsWith("dictionary-v3|", StringComparison.Ordinal)) &&
                    operation.Kind == CloudFolderSyncOperationKind.Upsert &&
                    operation.Dictionary is { EntryType: UserDataSyncDictionaryEntryType.Correction, IsRegex: true } entry)
                    legacyRegexIds[id] = UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, true);
        }
        var localOperations = MakeLocalOperations(initialRecords, publicationState, legacyRegexIds, syncNow);
        void Remember(IEnumerable<string> knownIds, IEnumerable<KeyValuePair<string, string>> versions)
        {
            state.KnownLocalItemIds = knownIds.ToHashSet(StringComparer.Ordinal);
            state.ExportedItemVersions = versions.ToDictionary(StringComparer.Ordinal);
            foreach (var (id, version) in postponedDeletions)
            {
                if (!state.KnownLocalItemIds.Add(id)) continue;
                if (version is not null) state.ExportedItemVersions[id] = version;
            }
        }
        var written = 0;
        if (localOperations.Count > 0)
        {
            var unsent = DateAfterKnownChanges(localOperations, initialRecords, ReadOperations(operationsPath, cancellationToken).Operations, state, syncNow);
            // A new entry counts as known before its file can be in the folder. If the pass ends in between and the
            // entry is deleted here, its deletion is published and the file cannot bring it back. It does not count
            // as sent, so it is written again if it is still here.
            var added = localOperations.Where(operation => operation.Kind == CloudFolderSyncOperationKind.Upsert &&
                !publicationState.KnownLocalItemIds.Contains(operation.ItemId)).Select(operation => operation.ItemId).ToHashSet(StringComparer.Ordinal);
            if (added.Count > 0)
            {
                Remember(publicationState.KnownLocalItemIds.Concat(added), publicationState.ExportedItemVersions
                    .Where(pair => !added.Contains(pair.Key))
                    .Concat(added.Select(id => KeyValuePair.Create(id, UnsentVersion))));
                saveProgress?.Invoke();
            }
            Write(unsent, deviceOperationsPath, syncNow, cancellationToken);
            written = unsent.Count;
            // From here on the folder holds every local entry and deletion, whatever happens to the rest of the pass.
            Remember(initialRecords.Keys, initialRecords.Select(pair => KeyValuePair.Create(pair.Key, pair.Value.Version)));
            saveProgress?.Invoke();
        }
        cancellationToken.ThrowIfCancellationRequested();

        // Changes dated implausibly far ahead would win every later conflict; they wait until their time comes.
        var folder = ReadOperations(operationsPath, cancellationToken);
        var readable = folder.Operations.Where(operation => IsPlausible(operation, syncNow)).ToArray();
        readable = [.. readable, .. CarriedOutDeletions(folder.Operations, readable, initialRecords, state, syncNow)];
        var operations = NormalizeIdentities(readable, initialRecords, out var observedOperationIds, out var upserts);
        var winners = WinningOperations(operations);
        var localCounts = new Dictionary<UserDataSyncCollection, int>
        {
            [UserDataSyncCollection.Dictionary] = initialSnapshot.DictionaryEntries.Count + Math.Max(0, reservedDictionaryItems),
            [UserDataSyncCollection.Snippets] = initialSnapshot.Snippets.Count
        };
        // Entries whose latest change was made here while this device's clock was wrong.
        var editedHere = folder.Operations.Where(operation => operation.DeviceId == state.DeviceId && !IsPlausible(operation, syncNow))
            .Select(operation => operation.ItemId).ToHashSet(StringComparer.Ordinal);
        var datedRecords = WithSentDates(initialRecords, folder.Operations, state.DeviceId, syncNow);
        var plan = MakeMutations(winners, readable, datedRecords, state.DeviceId, state.AppliedOperationIds, editedHere, localCounts, syncNow);
        var mutations = plan.Mutations;

        cancellationToken.ThrowIfCancellationRequested();
        var synchronizedRecords = initialRecords;
        if (mutations.Count > 0)
        {
            store.Apply(mutations);
            // Entries added, edited or deleted here during the pass are not in the folder yet. Only what the pass itself
            // changed is taken from the store, so those changes are published by the next pass.
            var changedIds = mutations.Select(ItemId).ToHashSet(StringComparer.Ordinal);
            synchronizedRecords = initialRecords.Where(pair => !changedIds.Contains(pair.Key))
                .Concat(RecordsFrom(store.Snapshot()).Where(pair => changedIds.Contains(pair.Key)))
                .ToDictionary(StringComparer.Ordinal);
        }
        Remember(synchronizedRecords.Keys, synchronizedRecords.Select(pair => KeyValuePair.Create(pair.Key, pair.Value.Version)));
        // Written before the entry leaves the catalog here. If the pass ends in between, it is a later deletion for the next.
        var raised = RaiseDeletions(winners, upserts, folder.Operations, initialRecords, synchronizedRecords, state);
        Write(raised, deviceOperationsPath, syncNow, cancellationToken);
        written += raised.Count;
        // Publish metadata the sender left out and migrated v1 regex entries once.
        foreach (var mutation in mutations.OfType<UserDataSyncMutation.UpsertDictionary>())
        {
            var entry = mutation.Entry;
            var itemId = ItemId(mutation);
            // An entry turned off for review here must not publish its off state back to its other devices.
            if (plan.HeldItemIds.Contains(itemId)) continue;
            if (entry.EntryType == UserDataSyncDictionaryEntryType.Term
                ? !entry.IsCtcMinSimilarityFieldPresent
                : !entry.IsRegexFieldPresent || operations.Any(operation =>
                    operation.SchemaVersion == 1 && !state.AppliedOperationIds.Contains(operation.OperationId) &&
                    operation.Dictionary?.IsRegex == true && operation.ItemId == itemId))
                state.ExportedItemVersions[itemId] = ResendPrefix + VersionDate(state.ExportedItemVersions.GetValueOrDefault(itemId));
        }
        // Suppressed v1 regex upserts were seen too. Remember them even if a
        // winning tombstone later disappears, so the stale rule cannot reappear.
        // Additions skipped because a catalog is full are read again once there is room.
        state.AppliedOperationIds.UnionWith(observedOperationIds.Where(id => !plan.DeferredOperationIds.Contains(id)));
        state.AppliedOperationIds.UnionWith(raised.Select(operation => operation.OperationId));
        state.LastSyncAt = syncNow;
        PruneOwnOperations(folder, deviceOperationsPath, state.DeviceId, operations, winners, observedOperationIds, syncNow, cancellationToken);

        return Task.FromResult(new CloudFolderSyncResult(
            operations.Count,
            written,
            mutations.Count,
            syncNow,
            plan.HeldItemIds.Count));
    }

    // Never equals the version of an entry, so the entry is still sent. The prefix keeps corrections from being taken
    // for ones that an older version synced.
    private const string UnsentVersion = "dictionary-v3|unsent";

    // An entry that is sent once more keeps its date, so that a deletion made before then is dated after it.
    private const string ResendPrefix = "dictionary-v3|resend|";

    private static string ItemId(UserDataSyncMutation mutation) => mutation switch
    {
        UserDataSyncMutation.UpsertDictionary { Entry: var entry } => UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, entry.IsRegex),
        UserDataSyncMutation.UpsertSnippet { Snippet: var snippet } => UserDataSyncIdentity.SnippetItemId(snippet.Trigger),
        UserDataSyncMutation.DeleteDictionary delete => delete.ItemId,
        UserDataSyncMutation.DeleteSnippet delete => delete.ItemId,
        _ => throw new ArgumentOutOfRangeException(nameof(mutation))
    };

    // Windows 1.3 and older derived some IDs from a key that differs from the Mac's (#836), such as Straße or が.
    // Forgetting the old ID of an entry that still exists keeps the switch from publishing a deletion for it. The
    // entry is then published once more under the ID the Mac uses, so devices that still use the old IDs learn the
    // new one and can match later deletions to their entry. The old ID of an entry deleted here stays known, so its
    // deletion is still published.
    //
    // The old ID of one entry can be the current ID of another: は for ば. It is then forgotten only if it did not
    // stand for that other entry in the last pass. If it did, the deletion is published once the folder holds an
    // upsert of the deleted entry. That upsert tells every device which of the two the ID names; without it, a Mac
    // could take it for the old ID of the entry that is still here. Until then the deletion is postponed.
    private static CloudFolderSyncState WithoutLegacyWindowsIds(
        CloudFolderSyncState state, UserDataSyncSnapshot snapshot, IReadOnlyDictionary<string, CloudFolderSyncRecord> records,
        Func<IEnumerable<CloudFolderSyncOperation>> readOperations, out IReadOnlyDictionary<string, string?> postponedDeletions)
    {
        // Every entry counts, not only the newest of those that share an ID now (Straße and Strasse).
        var renamed = snapshot.DictionaryEntries
            .Where(entry => !Ascii.IsValid(entry.Original))
            .Select(entry => (LegacyId: UserDataSyncIdentity.LegacyDictionaryItemId(entry.EntryType, entry.Original, entry.IsRegex),
                CurrentId: UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, entry.IsRegex), entry.UpdatedAt))
            .Concat(snapshot.Snippets.Where(snippet => !Ascii.IsValid(snippet.Trigger))
                .Select(snippet => (LegacyId: UserDataSyncIdentity.LegacySnippetItemId(snippet.Trigger),
                    CurrentId: UserDataSyncIdentity.SnippetItemId(snippet.Trigger), snippet.UpdatedAt)))
            .ToLookup(entry => entry.LegacyId, StringComparer.Ordinal);
        var retired = renamed.Select(entries => entries.Key)
            // An entry respelled since the last sync (Straße to STRASSE) is found through the key in the old ID.
            .Concat(state.KnownLocalItemIds.Where(id => !records.ContainsKey(id) &&
                UserDataSyncIdentity.CurrentItemId(id) is { } current && records.ContainsKey(current)))
            // An old ID that is now another local entry's ID stays with that entry.
            .Where(id => state.KnownLocalItemIds.Contains(id) && !records.ContainsKey(id))
            .ToHashSet(StringComparer.Ordinal);

        var postponed = new Dictionary<string, string?>(StringComparer.Ordinal);
        postponedDeletions = postponed;
        // Only an ID that this version could have given an entry too is ambiguous. Straße's old ID is not.
        var ambiguous = retired.Where(id => UserDataSyncIdentity.CurrentItemId(id) is null).ToArray();
        if (ambiguous.Length > 0)
        {
            var upserts = readOperations()
                .Where(operation => operation.SchemaVersion == 1 && operation.Kind == CloudFolderSyncOperationKind.Upsert &&
                    (operation.DeviceId == state.DeviceId || state.AppliedOperationIds.Contains(operation.OperationId)) &&
                    IsValidOperation(operation) && operation.Dictionary?.IsRegex != true)
                .ToLookup(FoldedId, StringComparer.Ordinal);
            foreach (var id in ambiguous)
            {
                var version = state.ExportedItemVersions.GetValueOrDefault(id);
                // The old version never used the current ID of such an entry, so both were known to this version.
                if (renamed[id].Any(entry => state.KnownLocalItemIds.Contains(entry.CurrentId)))
                {
                    if (!upserts.Contains(id)) postponed[id] = version;
                    else retired.Remove(id);
                }
                // Otherwise the entry that is here was added since, or the old version synced it under this ID.
                else if (upserts[id].Any(operation => operation.DeviceId == state.DeviceId) ||
                    !renamed[id].Any(entry => IsExportedVersion(version, entry.UpdatedAt)) &&
                    upserts[id].Any(operation => IsExportedVersion(version, operation.Dictionary?.UpdatedAt ?? operation.Snippet!.UpdatedAt)))
                    retired.Remove(id);
            }
        }

        return retired.Count == 0 ? state : state with
        {
            KnownLocalItemIds = state.KnownLocalItemIds.Except(retired, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal),
            ExportedItemVersions = state.ExportedItemVersions.Where(pair => !retired.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal)
        };
    }

    // Versions truncate the local time, while operations round it, so an operation can be a millisecond later.
    private static bool IsExportedVersion(string? version, DateTime updatedAt) =>
        VersionDate(version) is { } time && (time == VersionString(updatedAt) || time == VersionString(updatedAt.AddMilliseconds(-1)));

    private static string? VersionDate(string? version) => version?[(version.LastIndexOf('|') + 1)..];

    // The folded version-1 ID of a correction, followed by the one Windows 1.3 and older used if it differs.
    private static IEnumerable<string> FoldedIds(UserDataSyncDictionaryEntry entry) => new[]
    {
        UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original),
        UserDataSyncIdentity.LegacyDictionaryItemId(entry.EntryType, entry.Original)
    }.Distinct(StringComparer.Ordinal);

    // The IDs, encoded and unencoded, that Windows 1.3 and older gave this key, when they differ from the current
    // ones. An old key that is a valid key itself (か for が) is left out, because it names another entry.
    private static IEnumerable<string> LegacyWindowsAliases(string prefix, string key)
    {
        if (Ascii.IsValid(key)) yield break;
        var legacy = UserDataSyncIdentity.LegacyNormalizedKey(key);
        if (legacy == UserDataSyncIdentity.NormalizedKey(key) || legacy == UserDataSyncIdentity.NormalizedKey(legacy)) yield break;
        yield return prefix + legacy;
        yield return prefix + UserDataSyncIdentity.EncodedKey(legacy);
    }

    /// <summary>
    /// Performs records from.
    /// </summary>
    public static Dictionary<string, CloudFolderSyncRecord> RecordsFrom(UserDataSyncSnapshot snapshot)
    {
        var records = new Dictionary<string, CloudFolderSyncRecord>(StringComparer.Ordinal);

        foreach (var entry in snapshot.DictionaryEntries)
        {
            var itemId = UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, entry.IsRegex);
            Merge(new CloudFolderSyncRecord(
                UserDataSyncCollection.Dictionary,
                itemId,
                CloudFolderSyncTime.Round(NormalizeUtc(entry.UpdatedAt)),
                "dictionary-v3|" + VersionString(entry.UpdatedAt),
                entry,
                null), records);
        }

        foreach (var snippet in snapshot.Snippets)
        {
            var itemId = UserDataSyncIdentity.SnippetItemId(snippet.Trigger);
            Merge(new CloudFolderSyncRecord(
                UserDataSyncCollection.Snippets,
                itemId,
                CloudFolderSyncTime.Round(NormalizeUtc(snippet.UpdatedAt)),
                VersionString(snippet.UpdatedAt),
                null,
                snippet), records);
        }

        return records;
    }

    /// <summary>
    /// Returns the winning operations.
    /// </summary>
    public static Dictionary<string, CloudFolderSyncOperation> WinningOperations(IEnumerable<CloudFolderSyncOperation> operations)
    {
        var winners = new Dictionary<string, CloudFolderSyncOperation>(StringComparer.Ordinal);

        foreach (var operation in operations.Where(IsValidOperation))
        {
            if (!winners.TryGetValue(operation.ItemId, out var existing) ||
                Prefers(operation, existing))
            {
                winners[operation.ItemId] = operation;
            }
        }

        return winners;
    }

    // Received entries must fit the limits of the local catalogs, or the Dictionary and Snippets pages refuse to
    // open them. Entries that do not fit are left out on this device.
    private static bool IsValidOperation(CloudFolderSyncOperation operation) =>
        IsSupportedSchema(operation) && !string.IsNullOrWhiteSpace(operation.OperationId) &&
        !string.IsNullOrWhiteSpace(operation.DeviceId) && !string.IsNullOrWhiteSpace(operation.ItemId) &&
        operation.UpdatedAt != default && Enum.IsDefined(operation.Collection) && Enum.IsDefined(operation.Kind) &&
        (operation.Kind == CloudFolderSyncOperationKind.Delete ||
         operation.Collection == UserDataSyncCollection.Dictionary && operation.Dictionary is { } d &&
            IsValidDictionaryOriginal(d) && Enum.IsDefined(d.EntryType) && Enum.IsDefined(d.Source) &&
            (d.EntryType != UserDataSyncDictionaryEntryType.Correction || d.Replacement is { Length: <= MaxReplacementLength }) &&
            d.CtcMinSimilarity is null or (>= 0 and <= 1) ||
         operation.Collection == UserDataSyncCollection.Snippets && operation.Snippet is { } n && IsValidSnippet(n));

    private static bool IsPlausible(CloudFolderSyncOperation operation, DateTime now) =>
        CloudFolderSyncFiles.IsPlausible(operation.UpdatedAt, now) && CloudFolderSyncFiles.IsPlausible(operation.DeletedAt, now) &&
        CloudFolderSyncFiles.IsPlausible(operation.Dictionary?.UpdatedAt, now) && CloudFolderSyncFiles.IsPlausible(operation.Snippet?.UpdatedAt, now);

    // Keys are saved trimmed, as the Dictionary and Snippets pages save them.
    private static bool IsValidKey(string? key) =>
        key?.Trim() is { Length: > 0 and <= MaxKeyLength } trimmed && trimmed.IndexOfAny(['\r', '\n']) < 0;

    private static bool IsValidSnippet(UserDataSyncSnippet snippet)
    {
        if (!IsValidKey(snippet.Trigger) || snippet.Replacement is not { Length: <= MaxReplacementLength } ||
            snippet.Tags is null || snippet.Tags.Any(tag => tag is null) || string.Join(",", snippet.Tags).Length > MaxTagsLength)
            return false;
        try
        {
            // A date or time placeholder with an invalid format would make every expansion of this snippet fail.
            var probe = new Snippet { Id = "sync", Trigger = snippet.Trigger.Trim(), Replacement = snippet.Replacement };
            _ = SnippetService.ApplySnippetsSnapshot(probe.Trigger, [probe], () => "");
            return true;
        }
        catch (FormatException) { return false; }
    }

    private static bool IsValidDictionaryOriginal(UserDataSyncDictionaryEntry entry)
    {
        if (entry.EntryType != UserDataSyncDictionaryEntryType.Correction || !entry.IsRegex)
            return IsValidKey(entry.Original);
        // Match the persisted catalog's single-line key limits before saving.
        if (string.IsNullOrEmpty(entry.Original) || entry.Original.Length > MaxKeyLength ||
            entry.Original.Contains('\r') || entry.Original.Contains('\n')) return false;
        try
        {
            _ = new Regex(entry.Original, RegexOptions.None, TimeSpan.FromSeconds(1));
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private static bool IsSupportedSchema(CloudFolderSyncOperation operation) =>
        operation.SchemaVersion == 1 || operation.SchemaVersion == 2 &&
        operation.Collection == UserDataSyncCollection.Dictionary &&
        operation.ItemId?.StartsWith(UserDataSyncIdentity.RegexCorrectionPrefix, StringComparison.Ordinal) == true &&
        (operation.Kind == CloudFolderSyncOperationKind.Delete ||
         operation.Dictionary is { EntryType: UserDataSyncDictionaryEntryType.Correction, IsRegex: true } entry &&
         !string.IsNullOrEmpty(entry.Original) &&
         operation.ItemId == UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, true));

    private static IReadOnlyList<CloudFolderSyncOperation> NormalizeIdentities(
        IReadOnlyList<CloudFolderSyncOperation> operations, IReadOnlyDictionary<string, CloudFolderSyncRecord> local,
        out IReadOnlyCollection<string> observedOperationIds, out IReadOnlyList<CloudFolderSyncOperation> upserts)
    {
        var legacyIds = new LegacyItemIds();
        void Remember(CloudFolderSyncRecord record)
        {
            var legacy = record.Dictionary is { } d ? $"dictionary:{UserDataSyncIdentity.JsonName(d.EntryType)}:{UserDataSyncIdentity.NormalizedKey(d.Original)}"
                : record.Snippet is { } n ? "snippet:" + UserDataSyncIdentity.NormalizedKey(n.Trigger) : record.ItemId;
            // Folded legacy tombstones cannot identify which regex was deleted.
            var target = record.Dictionary is { } entry
                ? UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original)
                : record.ItemId;
            legacyIds.AddItem(target, legacy);
            // Deletions from devices that still use the old Windows IDs.
            var windowsIds = record.Dictionary is { } dictionary
                ? LegacyWindowsAliases($"dictionary:{UserDataSyncIdentity.JsonName(dictionary.EntryType)}:", dictionary.Original)
                : record.Snippet is { } snippet ? LegacyWindowsAliases("snippet:", snippet.Trigger) : [];
            foreach (var id in windowsIds) legacyIds.AddWindowsAlias(id, target);
        }
        foreach (var record in local.Values) Remember(record);
        // Only Windows before 1.2.0 sent regex corrections as version 1. Devices without regex support stored those as
        // literals and keep the creation date when the entry is edited there. Without such a file, a correction that
        // omits its mode is a literal of its own, such as one created on an iPhone.
        var legacyRegexes = operations
            .Where(operation => operation.SchemaVersion == 1 && operation.Kind == CloudFolderSyncOperationKind.Upsert &&
                operation.Collection == UserDataSyncCollection.Dictionary &&
                operation.Dictionary is { EntryType: UserDataSyncDictionaryEntryType.Correction, IsRegex: true })
            .ToLookup(operation => operation.Dictionary!.Original, operation => operation.Dictionary!.CreatedAt, StringComparer.Ordinal);
        CloudFolderSyncOperation PreserveLegacyRegexMode(CloudFolderSyncOperation operation)
        {
            // Resolve omitted mode before validation: a space-only pattern is valid
            // only when it addresses an existing regex, not a new literal correction.
            if (operation.SchemaVersion == 1 && operation.Kind == CloudFolderSyncOperationKind.Upsert &&
                operation.Collection == UserDataSyncCollection.Dictionary &&
                operation.Dictionary is { EntryType: UserDataSyncDictionaryEntryType.Correction, IsRegexFieldPresent: false } legacy &&
                !string.IsNullOrEmpty(legacy.Original) &&
                legacyRegexes[legacy.Original].Any(createdAt => IsSameCreationDate(createdAt, legacy.CreatedAt)) &&
                !local.ContainsKey(UserDataSyncIdentity.DictionaryItemId(legacy.EntryType, legacy.Original)) && local.Values.Any(record =>
                    record.Dictionary is { EntryType: UserDataSyncDictionaryEntryType.Correction, IsRegex: true } known &&
                    string.Equals(known.Original, legacy.Original, StringComparison.Ordinal)))
                return operation with { Dictionary = legacy with { IsRegex = true } };
            return operation;
        }
        var valid = operations.Select(PreserveLegacyRegexMode).Where(IsValidOperation).ToArray();
        observedOperationIds = valid.Select(operation => operation.OperationId).ToArray();
        // Superseded upserts still identify the target of an unencoded tombstone.
        // Keep every v1 alias in the folded namespace, including legacy regexes.
        foreach (var operation in valid.Where(operation => operation.SchemaVersion == 1 && operation.Kind == CloudFolderSyncOperationKind.Upsert))
        {
            var id = operation.Dictionary is { } entry
                ? UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original)
                : UserDataSyncIdentity.SnippetItemId(operation.Snippet!.Trigger);
            legacyIds.AddItem(id, operation.ItemId);
            Remember(new(operation.Collection, id, operation.UpdatedAt, "", operation.Dictionary, operation.Snippet));
        }
        var legacyWinners = LegacyWinningOperations(valid);
        var identified = valid.Select(operation =>
        {
            if (operation.Kind != CloudFolderSyncOperationKind.Upsert) return operation;
            var id = operation.Collection == UserDataSyncCollection.Dictionary
                ? UserDataSyncIdentity.DictionaryItemId(operation.Dictionary!.EntryType, operation.Dictionary.Original, operation.Dictionary.IsRegex)
                : UserDataSyncIdentity.SnippetItemId(operation.Snippet!.Trigger);
            return operation with { ItemId = id };
        }).ToArray();
        upserts = identified.Where(operation => operation.Kind == CloudFolderSyncOperationKind.Upsert).ToArray();
        var canonical = identified.Where(operation => operation.SchemaVersion != 1 || operation.Kind != CloudFolderSyncOperationKind.Upsert ||
            operation.Dictionary is not { EntryType: UserDataSyncDictionaryEntryType.Correction } entry ||
            legacyWinners[UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original)].OperationId == operation.OperationId);
        return WithResolvedDeletions(canonical, valid, id =>
            id.StartsWith(UserDataSyncIdentity.RegexCorrectionPrefix, StringComparison.Ordinal) || !local.ContainsKey(id) ? legacyIds.Resolve(id) : id).ToArray();
    }

    // A device that deletes an old ID and sends the entry under its new one with the same date has only moved the entry.
    private static IEnumerable<CloudFolderSyncOperation> WithResolvedDeletions(
        IEnumerable<CloudFolderSyncOperation> operations, IEnumerable<CloudFolderSyncOperation> sent, Func<string, string> resolve)
    {
        var entries = sent.Where(operation => operation.Kind == CloudFolderSyncOperationKind.Upsert)
            .Select(operation => (operation.DeviceId, operation.UpdatedAt, operation.ItemId)).ToHashSet();
        foreach (var operation in operations)
        {
            var id = operation is { SchemaVersion: 1, Kind: CloudFolderSyncOperationKind.Delete } ? resolve(operation.ItemId) : operation.ItemId;
            if (id == operation.ItemId) yield return operation;
            else if (!entries.Contains((operation.DeviceId, operation.UpdatedAt, id))) yield return operation with { ItemId = id };
        }
    }

    // Devices can round the creation date of an entry they send back, by up to a second.
    private static bool IsSameCreationDate(DateTime first, DateTime second) =>
        (CloudFolderSyncTime.Round(first) - CloudFolderSyncTime.Round(second)).Duration() <= TimeSpan.FromSeconds(1);

    // The items that the IDs of schema 1 deletions stand for.
    private sealed class LegacyItemIds
    {
        private readonly HashSet<string> _items = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _aliases = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string?> _windowsAliases = new(StringComparer.Ordinal);

        public void AddItem(string itemId, string alias)
        {
            _items.Add(itemId);
            if (alias != itemId) Add(_aliases, alias, itemId);
        }

        public void AddWindowsAlias(string alias, string itemId) => Add(_windowsAliases, alias, itemId);

        // An old ID that fits two different entries names neither, so its deletion is not applied to either.
        private static void Add(Dictionary<string, string?> aliases, string alias, string itemId)
        {
            if (!aliases.TryAdd(alias, itemId) && aliases[alias] != itemId) aliases[alias] = null;
        }

        public string Resolve(string itemId)
        {
            // As on the Mac, the current ID of one entry never stands for another that had it on Windows 1.3.
            if (_items.Contains(itemId)) return itemId;
            // An ID that an upsert carried itself takes precedence over a derived one.
            if (_aliases.TryGetValue(itemId, out var alias) || _windowsAliases.TryGetValue(itemId, out alias)) return alias ?? itemId;
            // A v1 Base64URL suffix cannot contain a colon. In schema 1 this tag is
            // part of a raw literal, never an exact-pattern v2 identity.
            return itemId.StartsWith(UserDataSyncIdentity.RegexCorrectionPrefix, StringComparison.Ordinal)
                ? UserDataSyncIdentity.DictionaryItemId(UserDataSyncDictionaryEntryType.Correction, itemId["dictionary:correction:".Length..])
                : itemId;
        }
    }

    private static IReadOnlyDictionary<string, CloudFolderSyncOperation> LegacySynchronizedCorrections(
        IReadOnlyList<CloudFolderSyncOperation> operations, CloudFolderSyncState state)
    {
        // The exported version records the local synchronized state even if a peer's
        // clock gave an older operation or tombstone a later timestamp.
        // Already-applied history is evidence of the old state, not a new import.
        // Current catalog limits must not make a readable old version disappear.
        var known = new Dictionary<string, CloudFolderSyncOperation>(StringComparer.Ordinal);
        foreach (var operation in operations)
        {
            if (operation.SchemaVersion != 1 || operation.Collection != UserDataSyncCollection.Dictionary ||
                operation.Kind != CloudFolderSyncOperationKind.Upsert || operation.UpdatedAt == default ||
                string.IsNullOrWhiteSpace(operation.OperationId) || string.IsNullOrWhiteSpace(operation.DeviceId) ||
                string.IsNullOrWhiteSpace(operation.ItemId) || !state.AppliedOperationIds.Contains(operation.OperationId) ||
                operation.Dictionary is not { EntryType: UserDataSyncDictionaryEntryType.Correction } entry ||
                string.IsNullOrEmpty(entry.Original)) continue;
            foreach (var id in FoldedIds(entry))
            {
                if (!state.KnownLocalItemIds.Contains(id) || !state.ExportedItemVersions.TryGetValue(id, out var version) ||
                    version != VersionString(entry.UpdatedAt) && version != "dictionary-v2|" + VersionString(entry.UpdatedAt)) continue;
                if (!known.TryGetValue(id, out var existing) || Prefers(operation, existing)) known[id] = operation;
            }
        }
        return known;
    }

    private static bool LegacyCorrectionHistoryIsComplete(
        CloudFolderSyncState state, IReadOnlyDictionary<string, CloudFolderSyncOperation> known)
    {
        foreach (var itemId in state.KnownLocalItemIds)
        {
            if (!itemId.StartsWith("dictionary:correction:", StringComparison.Ordinal) ||
                itemId.StartsWith(UserDataSyncIdentity.RegexCorrectionPrefix, StringComparison.Ordinal) ||
                !state.ExportedItemVersions.TryGetValue(itemId, out var version) ||
                version.StartsWith("dictionary-v3|", StringComparison.Ordinal)) continue;
            // Only the last exported correction version is required. Applied IDs of
            // unrelated tombstones can legitimately outlive their pruned files.
            if (!known.TryGetValue(itemId, out var operation) || operation.Kind != CloudFolderSyncOperationKind.Upsert ||
                operation.Dictionary is not { EntryType: UserDataSyncDictionaryEntryType.Correction } entry) return false;
            var timestamp = VersionString(entry.UpdatedAt);
            if (version != timestamp && version != "dictionary-v2|" + timestamp) return false;
        }
        return true;
    }

    // Resolve v1 identities before migrating. Deleted or renamed legacy patterns
    // must not reappear as new regex entries on an upgraded device.
    private static IReadOnlyDictionary<string, CloudFolderSyncOperation> LegacyWinningOperations(
        IReadOnlyList<CloudFolderSyncOperation> operations)
    {
        var valid = operations.Where(operation => operation.SchemaVersion == 1 && IsValidOperation(operation)).ToArray();
        var legacyIds = new LegacyItemIds();
        foreach (var operation in valid.Where(operation => operation.Dictionary is not null))
        {
            var entry = operation.Dictionary!;
            var key = UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original);
            legacyIds.AddItem(key, operation.ItemId);
            legacyIds.AddItem(key, $"dictionary:{UserDataSyncIdentity.JsonName(entry.EntryType)}:{UserDataSyncIdentity.NormalizedKey(entry.Original)}");
            foreach (var id in LegacyWindowsAliases($"dictionary:{UserDataSyncIdentity.JsonName(entry.EntryType)}:", entry.Original))
                legacyIds.AddWindowsAlias(id, key);
        }
        return WinningOperations(WithResolvedDeletions(valid.Select(operation => operation.Dictionary is { } entry
            ? operation with { ItemId = UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original) } : operation), valid, legacyIds.Resolve));
    }

    private static void Merge(
        CloudFolderSyncRecord candidate,
        Dictionary<string, CloudFolderSyncRecord> records)
    {
        if (!records.TryGetValue(candidate.ItemId, out var existing) ||
            Prefers(candidate, existing))
        {
            records[candidate.ItemId] = candidate;
        }
    }

    private static bool Prefers(CloudFolderSyncRecord candidate, CloudFolderSyncRecord existing)
    {
        if (candidate.UpdatedAt != existing.UpdatedAt)
            return candidate.UpdatedAt > existing.UpdatedAt;

        return string.CompareOrdinal(RecordTieBreaker(candidate), RecordTieBreaker(existing)) > 0;
    }

    private static string RecordTieBreaker(CloudFolderSyncRecord record)
    {
        if (record.Dictionary is { } dictionary)
        {
            return string.Join("|",
                record.Collection,
                dictionary.EntryType,
                dictionary.Original,
                dictionary.Replacement ?? string.Empty,
                dictionary.CaseSensitive,
                dictionary.IsEnabled,
                dictionary.IsRegexFieldPresent,
                dictionary.IsRegex,
                dictionary.CtcMinSimilarity,
                VersionString(dictionary.CreatedAt));
        }

        if (record.Snippet is { } snippet)
        {
            return string.Join("|",
                record.Collection,
                snippet.Trigger,
                snippet.Replacement,
                snippet.CaseSensitive,
                snippet.IsEnabled,
                string.Join(",", snippet.Tags),
                VersionString(snippet.CreatedAt));
        }

        return record.ItemId;
    }

    private static IReadOnlyList<CloudFolderSyncOperation> MakeLocalOperations(
        IReadOnlyDictionary<string, CloudFolderSyncRecord> records,
        CloudFolderSyncState state,
        IReadOnlyDictionary<string, string> legacyRegexIds,
        DateTime now)
    {
        var operations = new List<CloudFolderSyncOperation>();

        foreach (var record in records.Values.OrderBy(record => record.ItemId, StringComparer.Ordinal))
        {
            if (state.ExportedItemVersions.TryGetValue(record.ItemId, out var exportedVersion) &&
                exportedVersion == record.Version)
            {
                continue;
            }

            if (record.Dictionary is { } dictionary)
                operations.Add(CloudFolderSyncOperation.UpsertDictionary(dictionary, record.ItemId, state.DeviceId));
            else if (record.Snippet is { } snippet)
                operations.Add(CloudFolderSyncOperation.UpsertSnippet(snippet, record.ItemId, state.DeviceId));
        }

        // A regex deleted before its first upgraded sync has no exact ID in state yet.
        // Publish its v2 tombstone even when the old ID is now occupied by a literal.
        foreach (var (_, regexId) in legacyRegexIds.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            if (!records.ContainsKey(regexId) && !state.KnownLocalItemIds.Contains(regexId))
                operations.Add(CloudFolderSyncOperation.Delete(UserDataSyncCollection.Dictionary, regexId, state.DeviceId, now));

        foreach (var itemId in state.KnownLocalItemIds.Except(records.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            // Only the same, previously synced regex still present under its exact ID is
            // a migration. A literal-to-regex edit must delete the old literal normally.
            if (legacyRegexIds.TryGetValue(itemId, out var regexId) && records.ContainsKey(regexId))
                continue;
            var collection = itemId.StartsWith("snippet:", StringComparison.Ordinal)
                ? UserDataSyncCollection.Snippets
                : UserDataSyncCollection.Dictionary;
            operations.Add(CloudFolderSyncOperation.Delete(collection, itemId, state.DeviceId, now));
        }

        return operations;
    }

    /// <summary>
    /// Dates the changes made here after every change of the same entry this device knows, or they would lose against one
    /// from a clock that runs ahead. An unknown one is not outbid: it can be a deletion made while this device was off.
    /// Leaves out what an interrupted pass already sent.
    /// </summary>
    private static IReadOnlyList<CloudFolderSyncOperation> DateAfterKnownChanges(
        IReadOnlyList<CloudFolderSyncOperation> localOperations,
        IReadOnlyDictionary<string, CloudFolderSyncRecord> records,
        IReadOnlyList<CloudFolderSyncOperation> folder,
        CloudFolderSyncState state,
        DateTime now)
    {
        var knownChanges = folder.Where(operation =>
                (operation.DeviceId == state.DeviceId || state.AppliedOperationIds.Contains(operation.OperationId)) &&
                IsValidOperation(operation) && !ChangeDate.IsFarAhead(operation.UpdatedAt, now))
            .ToLookup(operation => operation.ItemId, StringComparer.Ordinal);
        var unsent = new List<CloudFolderSyncOperation>();
        foreach (var operation in localOperations)
        {
            var known = knownChanges[operation.ItemId];
            if (operation.Kind == CloudFolderSyncOperationKind.Delete)
            {
                // The state that was deleted. Its file can be gone, and its version can be a millisecond early.
                var deleted = Newest(known)?.UpdatedAt;
                if (CloudFolderSyncTime.TryParse(VersionDate(state.ExportedItemVersions.GetValueOrDefault(operation.ItemId)) ?? "", out var synced) && !(deleted >= synced))
                    deleted = synced.AddMilliseconds(1);
                var deletedAt = ChangeDate.NextEntry(now, deleted);
                unsent.Add(operation with { UpdatedAt = deletedAt, DeletedAt = deletedAt });
                continue;
            }

            var record = records[operation.ItemId];
            var sent = known.Where(change => change.DeviceId == state.DeviceId);
            // An entry deleted and added again between two passes no longer shows which state it replaces. One that is
            // older than the last pass was not changed since, but came back with an old file.
            var isFromNow = record.UpdatedAt >= state.LastSyncAt;
            var newest = Newest(known.Where(change => isFromNow || change.DeviceId == state.DeviceId || change.Kind == CloudFolderSyncOperationKind.Delete));
            // Room for the same deletion one millisecond later, see RaiseDeletions.
            var next = newest?.UpdatedAt.AddMilliseconds(2);
            if (newest is not null && record.UpdatedAt < (newest.Kind == CloudFolderSyncOperationKind.Delete ? next : newest.UpdatedAt) && IsChangedHere(record))
            {
                if (!IsSameChange(operation, newest, ignoreDate: true))
                    unsent.Add(WithDate(operation, next!.Value));
            }
            else if (!sent.Any(change => IsSameChange(operation, change, ignoreDate: false)))
                unsent.Add(operation);
        }
        return unsent;

        static CloudFolderSyncOperation? Newest(IEnumerable<CloudFolderSyncOperation> changes)
        {
            CloudFolderSyncOperation? newest = null;
            foreach (var change in changes)
                if (newest is null || Prefers(change, newest)) newest = change;
            return newest;
        }

        // Entries that are only sent again, in a newer format or under the ID that replaced an old one, keep their date.
        bool IsChangedHere(CloudFolderSyncRecord record) =>
            (record.Dictionary is { } entry ? FoldedIds(entry) : [UserDataSyncIdentity.LegacySnippetItemId(record.Snippet!.Trigger)])
            .Prepend(record.ItemId)
            .All(id => VersionDate(state.ExportedItemVersions.GetValueOrDefault(id)) != VersionDate(record.Version));
    }

    /// <summary>
    /// Deletions that win only because a change has the same date, dated one millisecond later. Earlier versions decide such
    /// a tie by device ID and could keep the entry. Only a device that has just decided the tie itself sends one, because
    /// it had the entry, deleted it or knew the deletion before the change arrived. For a device new to the folder the tie
    /// can be an old one that the change won, and a later deletion would take the entry from all others. So can one under
    /// an old ID, which may only have moved the entry.
    /// </summary>
    private static IReadOnlyList<CloudFolderSyncOperation> RaiseDeletions(
        IReadOnlyDictionary<string, CloudFolderSyncOperation> winners,
        IReadOnlyList<CloudFolderSyncOperation> upserts,
        IReadOnlyList<CloudFolderSyncOperation> folder,
        IReadOnlyDictionary<string, CloudFolderSyncRecord> before,
        IReadOnlyDictionary<string, CloudFolderSyncRecord> after,
        CloudFolderSyncState state)
    {
        if (state.LastSyncAt is null) return [];
        var raised = new Dictionary<string, CloudFolderSyncOperation>(StringComparer.Ordinal);
        foreach (var change in upserts)
        {
            if (!winners.TryGetValue(change.ItemId, out var deletion) || deletion.Kind != CloudFolderSyncOperationKind.Delete ||
                deletion.UpdatedAt != change.UpdatedAt || after.ContainsKey(change.ItemId) || raised.ContainsKey(change.ItemId)) continue;
            var decidedHere = before.ContainsKey(change.ItemId) || deletion.DeviceId == state.DeviceId ||
                state.AppliedOperationIds.Contains(deletion.OperationId) && !state.AppliedOperationIds.Contains(change.OperationId);
            // Something later can wait in the folder for its date.
            if (!decidedHere || folder.Any(other => other.ItemId == change.ItemId && other.UpdatedAt > deletion.UpdatedAt) ||
                !folder.Any(other => other.ItemId == change.ItemId && other.OperationId == deletion.OperationId)) continue;
            raised.Add(change.ItemId, CloudFolderSyncOperation.Delete(deletion.Collection, change.ItemId, state.DeviceId, deletion.UpdatedAt.AddMilliseconds(1)));
        }
        return raised.Values.ToArray();
    }

    /// <summary>
    /// Deletions that wait for their date although this device made or applied them already, because its clock was ahead
    /// then. They count at once, or an older change that arrives now would bring the entry back on this device alone. One
    /// whose entry was added again here keeps waiting.
    /// </summary>
    private static IEnumerable<CloudFolderSyncOperation> CarriedOutDeletions(
        IReadOnlyList<CloudFolderSyncOperation> folder,
        IReadOnlyList<CloudFolderSyncOperation> readable,
        IReadOnlyDictionary<string, CloudFolderSyncRecord> records,
        CloudFolderSyncState state,
        DateTime now)
    {
        var deletions = folder.Where(operation => operation.Kind == CloudFolderSyncOperationKind.Delete &&
            !IsPlausible(operation, now) && !ChangeDate.IsFarAhead(operation.UpdatedAt, now) &&
            (operation.DeviceId == state.DeviceId || state.AppliedOperationIds.Contains(operation.OperationId))).ToArray();
        if (deletions.Length == 0) return [];
        // Which entry an old ID stands for shows only together with the other operations.
        var ids = deletions.Select(deletion => deletion.OperationId).ToHashSet(StringComparer.Ordinal);
        var addedAgain = NormalizeIdentities([.. readable, .. deletions], records, out _, out _)
            .Where(operation => ids.Contains(operation.OperationId) && records.ContainsKey(operation.ItemId))
            .Select(operation => operation.OperationId).ToHashSet(StringComparer.Ordinal);
        return deletions.Where(deletion => !addedAgain.Contains(deletion.OperationId));
    }

    /// <summary>
    /// The entries here with the date they were sent with. One added again after a deletion dated ahead was sent with a
    /// later date than it has here, see <see cref="DateAfterKnownChanges"/>. Until that date is reached, an older change
    /// from another device must not replace it.
    /// </summary>
    private static IReadOnlyDictionary<string, CloudFolderSyncRecord> WithSentDates(
        IReadOnlyDictionary<string, CloudFolderSyncRecord> records, IReadOnlyList<CloudFolderSyncOperation> folder, string deviceId, DateTime now)
    {
        var sent = folder.Where(operation => operation.DeviceId == deviceId && operation.Kind == CloudFolderSyncOperationKind.Upsert &&
                !IsPlausible(operation, now) && !ChangeDate.IsFarAhead(operation.UpdatedAt, now) &&
                records.TryGetValue(operation.ItemId, out var record) && operation.UpdatedAt > record.UpdatedAt &&
                HasContentOf(operation, record, ignoreEnabled: false))
            .ToLookup(operation => operation.ItemId, operation => operation.UpdatedAt, StringComparer.Ordinal);
        return sent.Count == 0 ? records : records.ToDictionary(pair => pair.Key,
            pair => sent.Contains(pair.Key) ? pair.Value with { UpdatedAt = sent[pair.Key].Max() } : pair.Value, StringComparer.Ordinal);
    }

    private static CloudFolderSyncOperation WithDate(CloudFolderSyncOperation operation, DateTime updatedAt) => operation with
    {
        UpdatedAt = updatedAt,
        Dictionary = operation.Dictionary is { } dictionary ? dictionary with { UpdatedAt = updatedAt } : null,
        Snippet = operation.Snippet is { } snippet ? snippet with { UpdatedAt = updatedAt } : null
    };

    private static bool IsSameChange(CloudFolderSyncOperation first, CloudFolderSyncOperation second, bool ignoreDate)
    {
        return Text(first) == Text(second);
        string Text(CloudFolderSyncOperation operation) =>
            CloudFolderSyncJson.Serialize((ignoreDate ? WithDate(operation, default) : operation) with { OperationId = "" });
    }

    private sealed record MutationPlan(
        List<UserDataSyncMutation> Mutations,
        HashSet<string> HeldItemIds,
        HashSet<string> DeferredOperationIds);

    private static MutationPlan MakeMutations(
        IReadOnlyDictionary<string, CloudFolderSyncOperation> winners,
        IReadOnlyList<CloudFolderSyncOperation> readable,
        IReadOnlyDictionary<string, CloudFolderSyncRecord> localRecords,
        string localDeviceId,
        IReadOnlySet<string> appliedOperationIds,
        IReadOnlySet<string> itemIdsEditedHere,
        IReadOnlyDictionary<UserDataSyncCollection, int> localCounts,
        DateTime now)
    {
        var plan = new MutationPlan([], new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        var byDate = new Lazy<ILookup<DateTime, CloudFolderSyncOperation>>(() => readable.ToLookup(operation => operation.UpdatedAt));
        // An entry that took over a date far ahead from a wrong clock ignored later changes and still counted them as
        // applied. The winner replaces it, unless the date comes from a change made here.
        bool ReplacesFutureDate(CloudFolderSyncRecord? local) => local is not null &&
            ChangeDate.IsFarAhead(local.UpdatedAt, now) && !itemIdsEditedHere.Contains(local.ItemId);
        var pending = winners.Values
            .OrderBy(operation => operation.ItemId, StringComparer.Ordinal)
            .Select(operation => (Operation: operation, Local: localRecords.GetValueOrDefault(operation.ItemId)))
            // An applied deletion still wins against older changes that arrive later, but it deletes nothing twice.
            .Where(pair => !appliedOperationIds.Contains(pair.Operation.OperationId) || ReplacesFutureDate(pair.Local))
            .Where(pair => ShouldApply(pair.Operation, pair.Local, byDate, localDeviceId, now))
            .ToArray();
        // Deletions make room before additions are counted against the catalog limit.
        var counts = new Dictionary<UserDataSyncCollection, int>(localCounts);
        foreach (var (operation, local) in pending)
            if (operation.Kind == CloudFolderSyncOperationKind.Delete && local is not null)
                counts[operation.Collection] = counts.GetValueOrDefault(operation.Collection) - 1;
        bool HasRoom(CloudFolderSyncOperation operation, CloudFolderSyncRecord? local)
        {
            if (local is not null) return true;
            if (counts.GetValueOrDefault(operation.Collection) >= MaxCatalogItems)
            {
                plan.DeferredOperationIds.Add(operation.OperationId);
                return false;
            }
            counts[operation.Collection] = counts.GetValueOrDefault(operation.Collection) + 1;
            return true;
        }

        foreach (var (operation, local) in pending)
        {
            switch (operation.Kind, operation.Collection)
            {
                case (CloudFolderSyncOperationKind.Delete, UserDataSyncCollection.Dictionary):
                    plan.Mutations.Add(new UserDataSyncMutation.DeleteDictionary(operation.ItemId));
                    break;
                case (CloudFolderSyncOperationKind.Delete, UserDataSyncCollection.Snippets):
                    plan.Mutations.Add(new UserDataSyncMutation.DeleteSnippet(operation.ItemId));
                    break;
                case (CloudFolderSyncOperationKind.Upsert, UserDataSyncCollection.Dictionary):
                    if (operation.Dictionary is { } dictionary && HasRoom(operation, local))
                    {
                        var entry = ForLocalCatalog(dictionary);
                        if (NeedsReview(entry, local?.Dictionary))
                        {
                            entry = entry with { IsEnabled = false };
                            plan.HeldItemIds.Add(operation.ItemId);
                        }
                        plan.Mutations.Add(new UserDataSyncMutation.UpsertDictionary(entry));
                    }
                    break;
                case (CloudFolderSyncOperationKind.Upsert, UserDataSyncCollection.Snippets):
                    if (operation.Snippet is { } snippet && HasRoom(operation, local))
                    {
                        var received = snippet with { Trigger = snippet.Trigger.Trim() };
                        if (NeedsReview(received, local?.Snippet))
                        {
                            received = received with { IsEnabled = false };
                            plan.HeldItemIds.Add(operation.ItemId);
                        }
                        plan.Mutations.Add(new UserDataSyncMutation.UpsertSnippet(received));
                    }
                    break;
            }
        }

        return plan;
    }

    // Terms carry no replacement, and literal phrases are saved trimmed, as the Dictionary page saves them.
    private static UserDataSyncDictionaryEntry ForLocalCatalog(UserDataSyncDictionaryEntry entry) => entry with
    {
        Original = entry.EntryType == UserDataSyncDictionaryEntryType.Correction && entry.IsRegex ? entry.Original : entry.Original.Trim(),
        Replacement = entry.EntryType == UserDataSyncDictionaryEntryType.Term ? null : entry.Replacement
    };

    // Anyone who can write to the sync folder can add entries. Entries that can rewrite whole dictations, insert
    // line breaks (which can submit text in chat apps and terminals) or insert the clipboard are saved turned off,
    // unless this device already has the same entry turned on. Turning such an entry on here accepts it.
    private static bool NeedsReview(UserDataSyncDictionaryEntry entry, UserDataSyncDictionaryEntry? local) =>
        entry.IsEnabled && entry.EntryType == UserDataSyncDictionaryEntryType.Correction &&
        (entry.IsRegex || HasLineBreak(entry.Replacement, includeEscapes: true)) &&
        !(local is { IsEnabled: true } && local.EntryType == entry.EntryType && local.IsRegex == entry.IsRegex &&
          local.CaseSensitive == entry.CaseSensitive && string.Equals(local.Original, entry.Original, StringComparison.Ordinal) &&
          string.Equals(local.Replacement, entry.Replacement, StringComparison.Ordinal));

    private static bool NeedsReview(UserDataSyncSnippet snippet, UserDataSyncSnippet? local) =>
        snippet.IsEnabled &&
        (snippet.Replacement.Contains("{clipboard", StringComparison.Ordinal) || HasLineBreak(snippet.Replacement, includeEscapes: false)) &&
        !(local is { IsEnabled: true } && local.CaseSensitive == snippet.CaseSensitive &&
          string.Equals(local.Trigger, snippet.Trigger, StringComparison.Ordinal) &&
          string.Equals(local.Replacement, snippet.Replacement, StringComparison.Ordinal));

    // Dictionary replacements expand \n and \r escapes into line breaks; snippets insert their text as written.
    private static bool HasLineBreak(string? text, bool includeEscapes) =>
        text is not null && (text.IndexOfAny(['\r', '\n', '\u0085', (char)0x2028, (char)0x2029]) >= 0 ||
            includeEscapes && (text.Contains(@"\n", StringComparison.Ordinal) || text.Contains(@"\r", StringComparison.Ordinal)));

    private static bool ShouldApply(
        CloudFolderSyncOperation operation,
        CloudFolderSyncRecord? local,
        Lazy<ILookup<DateTime, CloudFolderSyncOperation>> byDate,
        string localDeviceId,
        DateTime now)
    {
        if (local is null)
            return operation.Kind == CloudFolderSyncOperationKind.Upsert;

        // A date taken over from a wrong clock must not pin the local entry until that date. One that is only ahead still
        // counts, or an older change could replace a newer one that waits in the folder.
        if (ChangeDate.IsFarAhead(local.UpdatedAt, now))
            return true;

        if (operation.UpdatedAt > local.UpdatedAt)
            return true;

        if (operation.UpdatedAt != local.UpdatedAt) return false;
        if (operation.Kind == CloudFolderSyncOperationKind.Delete) return true;
        if (operation.DeviceId == localDeviceId || HasContentOf(operation, local, ignoreEnabled: false)) return false;
        // At the same time every device takes the winner in the folder, whichever version it received first. Only a
        // local change that is not in the folder competes with it under this device's ID.
        return byDate.Value[local.UpdatedAt].Any(other => HasContentOf(other, local, ignoreEnabled: true)) ||
            (FieldPresencePreference(operation.Dictionary, local.Dictionary) ?? string.CompareOrdinal(operation.DeviceId, localDeviceId) > 0);
    }

    // Whether the entry here is what the operation holds. An entry turned off for review here still counts as the same.
    private static bool HasContentOf(CloudFolderSyncOperation operation, CloudFolderSyncRecord local, bool ignoreEnabled)
    {
        if (operation.Kind != CloudFolderSyncOperationKind.Upsert) return false;
        if (operation.Dictionary is { } received && local.Dictionary is { } current)
        {
            var (theirs, ours) = (ForLocalCatalog(received), ForLocalCatalog(current));
            return theirs.EntryType == ours.EntryType && theirs.Original == ours.Original && theirs.Replacement == ours.Replacement &&
                theirs.CaseSensitive == ours.CaseSensitive && theirs.IsRegex == ours.IsRegex &&
                theirs.StoredCtcMinSimilarity(ours.CtcMinSimilarity) == ours.CtcMinSimilarity &&
                (ignoreEnabled || theirs.IsEnabled == ours.IsEnabled || NeedsReview(theirs, current));
        }
        return operation.Snippet is { } theirSnippet && local.Snippet is { } ourSnippet &&
            theirSnippet.Trigger.Trim() == ourSnippet.Trigger.Trim() && theirSnippet.Replacement == ourSnippet.Replacement &&
            theirSnippet.CaseSensitive == ourSnippet.CaseSensitive && theirSnippet.Tags.SequenceEqual(ourSnippet.Tags) &&
            (ignoreEnabled || theirSnippet.IsEnabled == ourSnippet.IsEnabled || NeedsReview(theirSnippet, ourSnippet));
    }

    private static bool Prefers(CloudFolderSyncOperation candidate, CloudFolderSyncOperation existing)
    {
        if (candidate.UpdatedAt != existing.UpdatedAt)
            return candidate.UpdatedAt > existing.UpdatedAt;

        // Before everything else, or the winner of a deletion and two changes would depend on the order of the files.
        if (candidate.Kind != existing.Kind) return candidate.Kind == CloudFolderSyncOperationKind.Delete;

        if (FieldPresencePreference(candidate.Dictionary, existing.Dictionary) is { } presence) return presence;

        if (!string.Equals(candidate.DeviceId, existing.DeviceId, StringComparison.Ordinal))
            return string.CompareOrdinal(candidate.DeviceId, existing.DeviceId) > 0;

        return string.CompareOrdinal(candidate.OperationId, existing.OperationId) > 0;
    }

    // At the same time, an entry that states its regex mode or similarity wins over one whose sender left it out.
    private static bool? FieldPresencePreference(UserDataSyncDictionaryEntry? candidate, UserDataSyncDictionaryEntry? existing)
    {
        if (candidate is null || existing is null || candidate.EntryType != existing.EntryType) return null;
        var (candidateStates, existingStates) = candidate.EntryType == UserDataSyncDictionaryEntryType.Correction
            ? (candidate.IsRegexFieldPresent, existing.IsRegexFieldPresent)
            : (candidate.IsCtcMinSimilarityFieldPresent, existing.IsCtcMinSimilarityFieldPresent);
        return candidateStates != existingStates ? candidateStates : null;
    }

    private enum ManifestFormat { Missing, Outdated, Current }

    // The manifest identifies the package format. Device records carry sync liveness on both platforms.
    private static void EnsureManifest(string packagePath, DateTime now, CancellationToken cancellationToken)
    {
        var manifestPath = Path.Combine(packagePath, EnsureRelativePathSegment(ManifestFileName, nameof(ManifestFileName)));
        var format = ReadManifestFormat(manifestPath);
        if (format == ManifestFormat.Current) return;
        var manifest = CloudFolderSyncJson.Serialize(new CloudFolderSyncManifest(1, "TypeWhisper", now));
        try
        {
            CloudFolderSyncFiles.Write(manifestPath, manifest, cancellationToken, overwrite: format != ManifestFormat.Missing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another device may have published the complete manifest first. Keep its timestamp and unknown fields.
            if (ReadManifestFormat(manifestPath) != ManifestFormat.Current) throw;
        }
    }

    // Only a newer format stops the sync. A file that cannot be opened stops it too, because it may be a newer one.
    private static ManifestFormat ReadManifestFormat(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var manifest = JsonDocument.Parse(stream);
            if (manifest.RootElement.ValueKind != JsonValueKind.Object || !manifest.RootElement.TryGetProperty("schemaVersion", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetDouble(out var version) || version < 1) return ManifestFormat.Outdated;
            return version == 1 ? ManifestFormat.Current : throw new CloudFolderSyncManifestException(path, unsupportedFormat: true);
        }
        catch (FileNotFoundException) { return ManifestFormat.Missing; }
        catch (DirectoryNotFoundException) { return ManifestFormat.Missing; }
        catch (JsonException) { return ManifestFormat.Outdated; }
        catch (CloudFolderSyncManifestException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new CloudFolderSyncManifestException(path, unsupportedFormat: false, ex);
        }
    }

    private static void WriteDevice(string devicesPath, string deviceId, DateTime now, CancellationToken cancellationToken)
    {
        var devicePath = Path.Combine(devicesPath, $"{EnsureRelativePathSegment(deviceId, nameof(deviceId))}.json");
        var existing = ReadDevice(devicePath);
        // macOS lists every device file, so an unnamed one appears as "Device"; History sync may have named it already.
        var name = existing?["name"] is JsonValue saved && saved.TryGetValue<string>(out var savedName) && savedName.Length > 0 ? savedName : Environment.MachineName;
        var device = JsonSerializer.SerializeToNode(new CloudFolderSyncDeviceRecord(deviceId, "Windows", CurrentAppVersion(), now, name), CloudFolderSyncJson.Options)!.AsObject();
        // Keep what History sync adds, such as the History id macOS uses to group this device's entries.
        if (existing is not null)
            foreach (var (key, value) in existing)
                if (!device.ContainsKey(key)) device[key] = value?.DeepClone();
        CloudFolderSyncFiles.Write(devicePath, CloudFolderSyncJson.Serialize(device), cancellationToken);
    }

    private static JsonObject? ReadDevice(string path)
    {
        try { return File.Exists(path) && CloudFolderSyncFiles.ReadSmallFile(path) is { } text ? JsonNode.Parse(text) as JsonObject : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static void Write(IReadOnlyList<CloudFolderSyncOperation> operations, string directory, DateTime now, CancellationToken cancellationToken)
    {
        foreach (var operation in operations)
        {
            var fileName = $"{OperationTimestamp(now)}-{operation.OperationId}.json";
            CloudFolderSyncFiles.Write(Path.Combine(directory, fileName), CloudFolderSyncJson.Serialize(operation), cancellationToken);
        }
    }

    /// <summary>What one pass read from the operations folder.</summary>
    private sealed class OperationFolder
    {
        public List<CloudFolderSyncOperation> Operations { get; } = [];
        /// <summary>The operations in this order with the file each one came from.</summary>
        public List<string> Paths { get; } = [];
        /// <summary>Whether a file was missing data, for example because it is not downloaded yet.</summary>
        public bool HasUnreadableFiles { get; set; }
    }

    private static OperationFolder ReadOperations(string operationsPath, CancellationToken cancellationToken)
    {
        var folder = new OperationFolder();
        if (!Directory.Exists(operationsPath))
            return folder;

        foreach (var deviceDirectory in CloudFolderSyncFiles.DeviceDirectories(operationsPath))
        {
            foreach (var file in CloudFolderSyncFiles.OperationFiles(deviceDirectory))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    // Linked or oversized files are never read and count as unreadable.
                    if (CloudFolderSyncFiles.ReadSmallFile(file) is not { } text)
                    {
                        folder.HasUnreadableFiles = true;
                        continue;
                    }
                    using var document = JsonDocument.Parse(text);
                    var envelope = document.RootElement;
                    if (!HasReadableOperationEnvelope(envelope))
                    {
                        folder.HasUnreadableFiles = true;
                        continue;
                    }
                    // Valid History, collections of newer clients and future schemas are not partial files.
                    if (!IsSupportedCollection(envelope.GetProperty("collection")) || envelope.GetProperty("schemaVersion").GetInt32() > 2)
                        continue;
                    var operation = envelope.Deserialize<CloudFolderSyncOperation>(CloudFolderSyncJson.Options);
                    if (operation is not null && HasReadableOperationStructure(operation))
                    {
                        // Keep readable old payloads as migration evidence, regardless
                        // of current import limits. Defaults from partial objects are
                        // not evidence that the old package was deliberately removed.
                        folder.Operations.Add(operation);
                        folder.Paths.Add(file);
                    }
                    else folder.HasUnreadableFiles = true;
                }
                catch
                {
                    // A completely unreadable old package is not proof it was reset.
                    folder.HasUnreadableFiles = true;
                }
            }
        }

        return folder;
    }

    private static bool IsSupportedCollection(JsonElement collection)
    {
        try { return Enum.IsDefined(collection.Deserialize<UserDataSyncCollection>(CloudFolderSyncJson.Options)); }
        catch (JsonException) { return false; }
    }

    private static bool HasReadableOperationEnvelope(JsonElement envelope)
    {
        if (envelope.ValueKind != JsonValueKind.Object ||
            !envelope.TryGetProperty("schemaVersion", out var schema) || schema.ValueKind != JsonValueKind.Number ||
            !schema.TryGetInt32(out var version) || version < 1) return false;
        foreach (var field in new[] { "operationId", "deviceId", "itemId" })
            if (!envelope.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(value.GetString())) return false;
        // Future schemas may add collection/kind values. Preserve support for
        // both string and integer enum encodings without interpreting their payloads.
        foreach (var field in new[] { "collection", "kind" })
        {
            if (!envelope.TryGetProperty(field, out var value)) return false;
            if (value.ValueKind == JsonValueKind.String)
            {
                if (string.IsNullOrWhiteSpace(value.GetString())) return false;
            }
            else if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out _)) return false;
        }
        if (version <= 2 && !Enum.IsDefined(envelope.GetProperty("kind").Deserialize<CloudFolderSyncOperationKind>(CloudFolderSyncJson.Options)))
            return false;
        return envelope.TryGetProperty("updatedAt", out var updatedAt) && updatedAt.ValueKind == JsonValueKind.String &&
            updatedAt.Deserialize<DateTime>(CloudFolderSyncJson.Options) != default;
    }

    private static bool HasReadableOperationStructure(CloudFolderSyncOperation operation)
    {
        return operation.SchemaVersion is 1 or 2 && Enum.IsDefined(operation.Collection) && Enum.IsDefined(operation.Kind) &&
            (operation.Kind == CloudFolderSyncOperationKind.Delete ||
             operation.Collection == UserDataSyncCollection.Dictionary && operation.Dictionary is { Original: not null } d &&
                Enum.IsDefined(d.EntryType) && d.CreatedAt != default && d.UpdatedAt != default ||
             operation.Collection == UserDataSyncCollection.Snippets && operation.Snippet is { Trigger: not null, Replacement: not null } n &&
                n.CreatedAt != default && n.UpdatedAt != default);
    }

    // A uniquely named temporary file avoids colliding with other writers, and the flushed move shows
    // readers a whole file. Shared immutable metadata uses create-once publication above.
    // macOS skips hidden files and reads only the .json extension, so the temporary file is invisible to it.
    private static string OperationTimestamp(DateTime date) =>
        new DateTimeOffset(NormalizeUtc(date)).ToUnixTimeMilliseconds().ToString();

    // Only compared on this device. It truncates as earlier versions did, so an update publishes nothing again.
    private static string VersionString(DateTime date)
    {
        var utc = NormalizeUtc(date);
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static DateTime NormalizeUtc(DateTime date) =>
        date.Kind == DateTimeKind.Utc ? date : date.ToUniversalTime();

    private static string EnsureRelativePathSegment(string segment, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(segment) ||
            Path.IsPathRooted(segment) ||
            segment is "." or ".." ||
            segment.EndsWith('.') || segment.EndsWith(' ') ||
            // Sync folders move between platforms. Linux's two separator constants
            // are both '/', so validate Windows separators and filename syntax too.
            segment.Any(character => char.IsControl(character) || "\\/<>:\"|?*".Contains(character)))
        {
            throw new ArgumentException("Expected a relative file name segment.", parameterName);
        }

        return segment;
    }

    private static string CurrentAppVersion() =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
}
