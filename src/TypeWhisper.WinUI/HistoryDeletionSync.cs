using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Services.Sync;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Connects explicit History deletions to History sync. Every way a user deletes entries, the History window and the
// local API alike, uses the actions created here; retention cleanup does not and stays on this PC, as on macOS.
internal static class HistoryDeletionSync
{
    // While History sync is off, nothing is saved.
    internal static HistoryActions CreateActions(IHistoryService history, Func<HistorySyncState> state, Action<HistorySyncState> save)
    {
        var actions = new HistoryActions(history);
        actions.ExplicitlyDeleted += (ids, deletedAt) =>
        {
            var current = state();
            if (!current.Enabled || ids.Count == 0) return;
            var deletions = new Dictionary<string, DateTime>(current.ExplicitDeletions, StringComparer.Ordinal);
            foreach (var id in ids) deletions[HistoryFolderSync.SyncId(id).ToString()] = deletedAt;
            save(current with { ExplicitDeletions = deletions });
        };
        return actions;
    }
}
