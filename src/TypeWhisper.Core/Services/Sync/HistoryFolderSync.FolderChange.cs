using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.Sync;

public static partial class HistoryFolderSync
{
    /// <summary>
    /// Makes the progress belong to the folder this PC uses as <paramref name="transportDeviceId"/>. Every newly chosen
    /// folder comes with a new id, and there everything is sent again: old entries, received ones and every deletion made
    /// here. Returns whether <paramref name="state"/> changed; save it before the pass.
    /// </summary>
    /// <param name="state">The progress of the last folder.</param>
    /// <param name="transportDeviceId">The device id of the current folder.</param>
    /// <param name="records">The entries that are here now.</param>
    public static bool EnterFolder(HistorySyncState state, string transportDeviceId, IReadOnlyList<TranscriptionRecord> records)
    {
        if (state.TransportDeviceId == transportDeviceId) return false;
        // Earlier versions did not save the id. Their folder is still the same one, or LeaveFolder had set it.
        var isSameFolder = state.TransportDeviceId is null;
        state.TransportDeviceId = transportDeviceId;
        if (isSameFolder) return true;

        // An entry that came back after its deletion was not deleted for good.
        var present = records.Select(SyncId).ToHashSet();
        var deletions = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        void Add(Guid id, DateTime deletedAt)
        {
            if (present.Contains(id)) return;
            var key = id.ToString();
            if (!deletions.TryGetValue(key, out var known) || known < deletedAt) deletions[key] = deletedAt;
        }
        foreach (var (uuid, deletedAt) in state.ExplicitDeletions)
            if (Guid.TryParse(uuid, out var id)) Add(id, Utc(deletedAt));
        // The list above ends after 90 days. What was sent stays known, and only deletions made here are sent.
        foreach (var key in state.ExportedVersions.Keys.Where(key => key.EndsWith("#delete", StringComparison.Ordinal)))
            if (RecordUuid(key[..^"#delete".Length]) is { } id && LastDeletion(state, id) is { } deletedAt) Add(id, deletedAt);

        foreach (var key in state.ExportedVersions.Keys.Where(key => key.EndsWith("#audio", StringComparison.Ordinal)))
            if (RecordUuid(key[..^"#audio".Length]) is { } id) state.SharedAudio.Add(id.ToString());
        state.SharedAudio.IntersectWith(present.Select(id => id.ToString()));

        state.ExplicitDeletions = deletions;
        state.ExportedVersions = new(StringComparer.Ordinal);
        state.AppliedOperationIds = new(StringComparer.Ordinal);
        state.LastSyncAt = null;
        return true;
    }

    /// <summary>
    /// Notes which folder the progress of an earlier version belongs to. Save it before the new folder is saved, so a pass
    /// in the new folder never takes the progress for its own, whenever the app ends.
    /// </summary>
    /// <param name="state">The progress of the last folder.</param>
    /// <param name="transportDeviceId">The device id of the folder this PC leaves, if there was one.</param>
    /// <returns>Whether <paramref name="state"/> changed.</returns>
    public static bool LeaveFolder(HistorySyncState state, string? transportDeviceId)
    {
        if (state.TransportDeviceId is not null) return false;
        state.TransportDeviceId = transportDeviceId ?? "";
        return true;
    }
}
