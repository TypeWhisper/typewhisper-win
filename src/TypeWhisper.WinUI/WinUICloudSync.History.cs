using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Services.Sync;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// History & Inbox sync through the same cloud folder, in the macOS operation format.
internal static partial class WinUICloudSync
{
    private static readonly PersistedHistoryFolderSync _history = new(WinUIProfile.DataPath("history-sync.json"), Environment.MachineName,
        typeof(WinUICloudSync).Assembly.GetName().Version?.ToString() ?? "unknown", AppDiagnostics.Write);
    internal static TypeWhisper.Core.Services.HistoryService? History { get; set; }
    internal static bool HistoryEnabled => _history.State.Enabled;
    internal static bool HistoryAudioEnabled => _history.State.AudioEnabled;
    internal static string HistoryDeviceId => _history.State.HistoryDeviceId;
    internal static IReadOnlyDictionary<string, HistorySyncDevice> HistoryDevices => _history.State.Devices;
    internal static event Action? HistoryDevicesChanged
    {
        add => _history.DevicesChanged += value;
        remove => _history.DevicesChanged -= value;
    }

    internal static void SetHistoryEnabled(bool enabled)
    {
        if (_closing || Busy || enabled == HistoryEnabled) return;
        try { _history.Change(state => state.Enabled = enabled); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Status = Loc.T("History sync could not be changed: {0}", ex.Message); }
        Changed?.Invoke();
        if (enabled && Preferences.Enabled && CanUse) _ = SyncAsync();
    }

    // As on macOS, audio synchronizes only for entries created after it was turned on.
    internal static void SetHistoryAudioEnabled(bool enabled)
    {
        if (_closing || Busy || enabled == HistoryAudioEnabled) return;
        try
        {
            _history.Change(state =>
            {
                state.AudioEnabled = enabled;
                if (enabled) state.AudioSince = DateTime.UtcNow;
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Status = Loc.T("Audio sync could not be changed: {0}", ex.Message); }
        Changed?.Invoke();
    }

    // Call the returned actions on the UI thread, like everything else that changes the sync state.
    internal static HistoryActions CreateHistoryActions(IHistoryService history) =>
        HistoryDeletionSync.CreateActions(history, () => _history.State, next =>
        {
            try { _history.Change(state => state.ExplicitDeletions = next.ExplicitDeletions); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("sync.history.deletions.save-failed", ex); }
        });

    private static async Task<string?> SyncHistoryAsync()
    {
        if (!HistoryEnabled || History is not { } history || Preferences.Folder is not { } folder || Preferences.State?.DeviceId is not { } transport)
            return null;
        return Describe(await _history.SyncAsync(history, folder, transport, Lifetime.Token));
    }

    private static string Describe(HistoryFolderSyncPass pass) => pass.Outcome switch
    {
        HistoryFolderSyncOutcome.HistoryChanged => Loc.T("History changed during sync; it will be merged again shortly."),
        HistoryFolderSyncOutcome.NotSaved => Loc.T("Synced History could not be saved. Local History was not changed."),
        _ => Loc.T("History: {0} sent · {1} applied", pass.OperationsWritten, pass.ChangesApplied)
    };
}
