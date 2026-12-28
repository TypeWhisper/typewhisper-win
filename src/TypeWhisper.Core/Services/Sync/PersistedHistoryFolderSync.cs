using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.Sync;

/// <summary>What became of the entries a History pass received.</summary>
public enum HistoryFolderSyncOutcome
{
    /// <summary>Everything was sent, and what arrived is saved.</summary>
    Synced,
    /// <summary>Everything was sent, but History changed meanwhile, so what arrived is merged by the next pass.</summary>
    HistoryChanged,
    /// <summary>Everything was sent, but History could not be saved and stays as it was.</summary>
    NotSaved
}

/// <summary>What one History pass did.</summary>
/// <param name="Outcome">What became of the received entries.</param>
/// <param name="OperationsWritten">Changes sent by this PC.</param>
/// <param name="ChangesApplied">Received changes merged into History.</param>
/// <param name="IsCurrent">Whether nothing changed in History since the pass read it.</param>
public sealed record HistoryFolderSyncPass(HistoryFolderSyncOutcome Outcome, int OperationsWritten, int ChangesApplied, bool IsCurrent);

/// <summary>History sync of one profile with its saved progress, which always belongs to one sync folder.</summary>
public sealed class PersistedHistoryFolderSync
{
    private readonly string _path;
    private readonly string _deviceName;
    private readonly string _appVersion;
    private readonly Action<string, Exception>? _report;
    private readonly object _gate = new();
    // Parsed operation files survive between passes; the cache bounds itself.
    private HistorySyncOperationCache _operations = new();
    private TranscriptionRecord[]? _snapshot;
    private long _snapshotVersion = -1;

    /// <summary>Loads the progress. An unreadable file only costs sending everything again; it never deletes History.</summary>
    /// <param name="statePath">The file with the progress.</param>
    /// <param name="deviceName">The name other devices show for this PC.</param>
    /// <param name="appVersion">The version other devices see.</param>
    /// <param name="report">Receives the failures that do not end a pass.</param>
    public PersistedHistoryFolderSync(string statePath, string deviceName, string appVersion, Action<string, Exception>? report = null)
    {
        (_path, _deviceName, _appVersion, _report) = (statePath, deviceName, appVersion, report);
        try { State = File.Exists(_path) ? CloudFolderSyncJson.Deserialize<HistorySyncState>(File.ReadAllText(_path)) ?? new() : new(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _report?.Invoke("sync.history.state.read-failed", ex);
            State = new();
        }
    }

    /// <summary>The saved settings and progress. Change them only with <see cref="Change"/>.</summary>
    public HistorySyncState State { get; private set; }

    /// <summary>Raised when a pass found other devices or new names.</summary>
    public event Action? DevicesChanged;

    /// <summary>Changes a copy of the state and saves it. If that fails, everything stays as it was.</summary>
    public void Change(Action<HistorySyncState> change)
    {
        lock (_gate)
        {
            var next = Copy(State);
            change(next);
            Save(next);
        }
    }

    /// <summary>
    /// Call before another folder is saved, and only after a running pass was canceled. A pass that still hangs changes
    /// neither History nor the progress any more.
    /// </summary>
    /// <param name="transportDeviceId">This PC's device id in the folder it leaves, if there was one.</param>
    public void LeaveFolder(string? transportDeviceId)
    {
        lock (_gate)
        {
            var next = Copy(State);
            if (HistoryFolderSync.LeaveFolder(next, transportDeviceId)) Save(next);
            // A pass that is left behind keeps the old cache for itself.
            _operations = new();
        }
    }

    /// <summary>Sends local History changes to the folder and merges what other devices sent.</summary>
    /// <param name="history">The local History.</param>
    /// <param name="folder">The sync folder.</param>
    /// <param name="transportDeviceId">This PC's device id in that folder.</param>
    /// <param name="ct">Once canceled, the pass writes nothing more, neither to the folder nor to this profile.</param>
    public async Task<HistoryFolderSyncPass> SyncAsync(HistoryService history, string folder, string transportDeviceId, CancellationToken ct = default)
    {
        await history.EnsureLoadedAsync();
        TranscriptionRecord[] snapshot;
        long version;
        HistorySyncState state;
        HistorySyncOperationCache operations;
        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();
            // Copy History only after it changed. Remote changes still need the folder scan.
            version = history.Version;
            if (_snapshot is null || version != _snapshotVersion) { _snapshot = history.Records.ToArray(); _snapshotVersion = version; }
            snapshot = _snapshot;
            operations = _operations;
            state = Copy(State);
            if (HistoryFolderSync.EnterFolder(state, transportDeviceId, snapshot)) Save(Copy(state));
        }
        var missingAudio = new Lazy<IReadOnlySet<string>>(() => history.FindMissingAudio(snapshot.Select(record => record.AudioFileName)));
        var audio = state.AudioEnabled
            ? new HistorySyncAudioAccess(record => history.ResolveAudioPath(record.AudioFileName),
                (path, sha256, bytes) => history.ImportSyncedAudio(path, sha256, bytes, ct), state.AudioSince ?? DateTime.UtcNow)
                { IsMissing = record => record.AudioFileName is { } name && missingAudio.Value.Contains(name) }
            : null;
        var deletionsBefore = state.ExplicitDeletions.ToArray();
        var result = await CloudFolderSyncWork.RunAsync(() => HistoryFolderSync.Sync(folder, transportDeviceId, state, snapshot, _deviceName, _appVersion,
            DateTime.UtcNow, ct, audio, operations), ct);
        var devicesChanged = false;
        HistoryFolderSyncPass pass;
        lock (_gate)
        {
            // The folder can have been changed since. Its progress must not end up in the new one.
            ct.ThrowIfCancellationRequested();
            // When local History changed meanwhile or cannot be saved, keep it and merge again on the next pass.
            if (result.Records is { } merged && !history.TryApplySync(snapshot, merged))
            {
                var changed = history.Version != version;
                // Audio received for entries that were not saved is removed; the next pass receives it again.
                if (audio is not null) history.RetryAudioCleanup();
                KeepPublished(result);
                return new(changed ? HistoryFolderSyncOutcome.HistoryChanged : HistoryFolderSyncOutcome.NotSaved, result.OperationsWritten, 0, !changed);
            }
            pass = new(HistoryFolderSyncOutcome.Synced, result.OperationsWritten, result.ChangesApplied, result.Records is not null || history.Version == version);
            // Settings and deletions recorded while the pass ran stay; the pass only owns its sync progress.
            var next = Copy(State);
            next.ExportedVersions = state.ExportedVersions;
            next.AppliedOperationIds = state.AppliedOperationIds;
            next.Devices = state.Devices;
            // The same entry can have been deleted once more meanwhile.
            foreach (var (id, deletedAt) in deletionsBefore)
                if (!state.ExplicitDeletions.ContainsKey(id) && next.ExplicitDeletions.GetValueOrDefault(id) == deletedAt) next.ExplicitDeletions.Remove(id);
            // Sync stamps LastSyncAt on every pass; compare before taking it, so a pass that advanced nothing costs no flushed write.
            if (CloudFolderSyncJson.Serialize(next) != CloudFolderSyncJson.Serialize(State))
            {
                devicesChanged = !next.Devices.OrderBy(pair => pair.Key).SequenceEqual(State.Devices.OrderBy(pair => pair.Key));
                next.LastSyncAt = state.LastSyncAt;
                Save(next);
            }
        }
        if (devicesChanged) DevicesChanged?.Invoke();
        return pass;
    }

    // The pass already wrote this PC's operation files. Remember their versions so the next pass does not publish
    // them again. Remote changes stay unapplied and are merged again next time.
    private void KeepPublished(HistorySyncResult result)
    {
        if (result.Published.Count == 0) return;
        var next = Copy(State);
        foreach (var (key, version) in result.Published) next.ExportedVersions[key] = version;
        try { Save(next); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report?.Invoke("sync.history.published.save-failed", ex); }
    }

    private void Save(HistorySyncState state)
    {
        AtomicFileWriter.WriteAllText(_path, CloudFolderSyncJson.Serialize(state));
        State = state;
    }

    private static HistorySyncState Copy(HistorySyncState state) => CloudFolderSyncJson.Deserialize<HistorySyncState>(CloudFolderSyncJson.Serialize(state))!;
}
