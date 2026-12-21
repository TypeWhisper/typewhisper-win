namespace TypeWhisper.Core.Services.Sync;

public static partial class CloudFolderSyncEngine
{
    /// <summary>How long a device keeps its own operations at least, so devices that sync rarely still read them.</summary>
    public static readonly TimeSpan OperationRetention = TimeSpan.FromDays(90);

    // Removes this device's operations that no device needs anymore: superseded ones, and deletions once no other
    // operation of their item is left that they would have to outweigh. When in doubt, the file stays.
    private static void PruneOwnOperations(
        OperationFolder folder,
        string deviceOperationsPath,
        string deviceId,
        IReadOnlyList<CloudFolderSyncOperation> resolved,
        IReadOnlyDictionary<string, CloudFolderSyncOperation> winners,
        IReadOnlyCollection<string> observedOperationIds,
        DateTime now)
    {
        // A file that is not downloaded yet could be the older entry a deletion still has to outweigh.
        if (folder.HasUnreadableFiles) return;
        var expired = folder.Operations.Zip(folder.Paths)
            .Where(file => file.First.DeviceId == deviceId && now - LatestDate(file.First) > OperationRetention &&
                string.Equals(Path.GetDirectoryName(file.Second), deviceOperationsPath, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (expired.Length == 0) return;

        // Only operations that take part in this pass can supersede others. Ones dated ahead or outside the limits of
        // the local catalogs do not, and own ones among them are kept.
        var observed = observedOperationIds.ToHashSet(StringComparer.Ordinal);
        var resolvedIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var operation in resolved) resolvedIds.TryAdd(operation.OperationId, operation.ItemId);

        // Every operation counts here, whether or not this device can apply it.
        var byItemId = Group(folder.Operations.SelectMany(operation => ItemIds(operation, resolvedIds).Select(id => (id, operation))));
        var legacyDeletes = Group(folder.Operations.Where(IsLegacyDelete).Select(operation => (operation.ItemId, operation)));
        var legacyCorrections = Group(folder.Operations.Where(IsLegacyCorrection).Select(operation => (FoldedId(operation), operation)));

        foreach (var (operation, path) in expired)
        {
            if (!observed.Contains(operation.OperationId) || IsNeeded(operation)) continue;
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The next pass tries again. */ }
        }

        bool IsNeeded(CloudFolderSyncOperation operation)
        {
            // An operation without a resolved ID lost against another version-1 correction with the same folded pattern.
            var wins = resolvedIds.TryGetValue(operation.OperationId, out var itemId) &&
                winners.TryGetValue(itemId, out var winner) && winner.OperationId == operation.OperationId;
            if (operation.Kind == CloudFolderSyncOperationKind.Delete)
                return wins && ItemIds(operation, resolvedIds).Any(id => folder.UnsupportedItemIds.Contains(id) ||
                    byItemId.GetValueOrDefault(id, []).Any(other => !IsSame(other, operation)));
            return wins || HidesLegacyCorrection(operation, survivedFoldedConflict: itemId is not null) ||
                SuppliesAlias(operation) || NamesDeletedItem(operation);
        }

        // Version-1 corrections share one folded ID, where the newest hides the others. Without a literal, an older
        // regex with that ID would come back, and without a regex that a version-2 operation replaced, an older literal.
        bool HidesLegacyCorrection(CloudFolderSyncOperation operation, bool survivedFoldedConflict) =>
            IsLegacyCorrection(operation) && legacyCorrections[FoldedId(operation)].Any(other => !IsSame(other, operation) &&
                Prefers(operation, other) && (survivedFoldedConflict || !operation.Dictionary!.IsRegex && other.Dictionary!.IsRegex));

        // A version-1 deletion under an old ID finds its entry only through an upsert that knows this ID.
        bool SuppliesAlias(CloudFolderSyncOperation operation) => operation.SchemaVersion == 1 &&
            LegacyIds(operation).Any(id => id != FoldedId(operation) && legacyDeletes.ContainsKey(id));

        // The deleted entry's ID can be the old Windows ID of another entry (は for ば). Without an upsert of the
        // deleted entry, a new device could apply the deletion to the other one.
        bool NamesDeletedItem(CloudFolderSyncOperation operation) => operation.SchemaVersion == 1 && legacyDeletes.ContainsKey(FoldedId(operation)) &&
            byItemId[FoldedId(operation)].Any(other => other is { SchemaVersion: 1, Kind: CloudFolderSyncOperationKind.Upsert } &&
                FoldedId(other) != FoldedId(operation));
    }

    private static bool IsLegacyDelete(CloudFolderSyncOperation operation) =>
        operation is { SchemaVersion: 1, Kind: CloudFolderSyncOperationKind.Delete };

    private static bool IsLegacyCorrection(CloudFolderSyncOperation operation) =>
        operation is { SchemaVersion: 1, Kind: CloudFolderSyncOperationKind.Upsert, Collection: UserDataSyncCollection.Dictionary,
            Dictionary.EntryType: UserDataSyncDictionaryEntryType.Correction };

    // A cloud provider's conflict copy repeats the operation under another file name.
    private static bool IsSame(CloudFolderSyncOperation a, CloudFolderSyncOperation b) =>
        a.OperationId == b.OperationId && a.DeviceId == b.DeviceId && a.Kind == b.Kind;

    private static DateTime LatestDate(CloudFolderSyncOperation operation) => new[]
    {
        operation.UpdatedAt, operation.DeletedAt ?? default, operation.Dictionary?.UpdatedAt ?? default, operation.Snippet?.UpdatedAt ?? default
    }.Max();

    // The current version-1 ID of an upsert, where a regex shares the ID of a literal with the same folded pattern.
    private static string FoldedId(CloudFolderSyncOperation upsert) => upsert.Collection == UserDataSyncCollection.Dictionary
        ? UserDataSyncIdentity.DictionaryItemId(upsert.Dictionary!.EntryType, upsert.Dictionary.Original)
        : UserDataSyncIdentity.SnippetItemId(upsert.Snippet!.Trigger);

    // Every ID under which some version may have deleted the entry of a version-1 upsert.
    private static IEnumerable<string> LegacyIds(CloudFolderSyncOperation upsert)
    {
        yield return upsert.ItemId;
        var (prefix, key) = upsert.Collection == UserDataSyncCollection.Dictionary
            ? ($"dictionary:{UserDataSyncIdentity.JsonName(upsert.Dictionary!.EntryType)}:", upsert.Dictionary.Original)
            : ("snippet:", upsert.Snippet!.Trigger);
        yield return prefix + UserDataSyncIdentity.NormalizedKey(key);
        var windowsKey = UserDataSyncIdentity.LegacyNormalizedKey(key);
        yield return prefix + windowsKey;
        yield return prefix + UserDataSyncIdentity.EncodedKey(windowsKey);
    }

    // The items an operation belongs to, now or after another operation is gone.
    private static HashSet<string> ItemIds(CloudFolderSyncOperation operation, IReadOnlyDictionary<string, string> resolvedIds)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal) { operation.ItemId };
        if (resolvedIds.TryGetValue(operation.OperationId, out var resolved)) ids.Add(resolved);
        if (operation.Kind == CloudFolderSyncOperationKind.Delete || operation.SchemaVersion != 1) return ids;
        ids.UnionWith(LegacyIds(operation));
        ids.Add(FoldedId(operation));
        if (operation.Dictionary is { EntryType: UserDataSyncDictionaryEntryType.Correction } entry && (entry.IsRegex || !entry.IsRegexFieldPresent))
            ids.Add(UserDataSyncIdentity.DictionaryItemId(entry.EntryType, entry.Original, true));
        return ids;
    }

    private static Dictionary<string, List<CloudFolderSyncOperation>> Group(IEnumerable<(string Id, CloudFolderSyncOperation Operation)> operations) =>
        operations.GroupBy(pair => pair.Id, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.Operation).ToList(), StringComparer.Ordinal);
}
