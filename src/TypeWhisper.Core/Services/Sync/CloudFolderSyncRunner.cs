namespace TypeWhisper.Core.Services.Sync;

/// <summary>What one pass did.</summary>
/// <param name="Dictionary">The result for the dictionary and snippets, or null if that part failed.</param>
/// <param name="History">The result for History, or null if it was off or did not get that far.</param>
/// <param name="Error">Why the pass ended early, if it did.</param>
public sealed record CloudFolderSyncPass(CloudFolderSyncResult? Dictionary, HistoryFolderSyncPass? History, Exception? Error);

/// <summary>
/// Runs the passes of one profile one after another and changes the sync folder in between. Use it from one thread, such
/// as the UI thread; it goes on there after everything it waits for.
/// </summary>
/// <param name="folder">The folder choice with dictionary and snippet sync.</param>
/// <param name="history">History sync.</param>
/// <param name="records">The local History once it is there.</param>
/// <param name="canUse">Whether sync may run.</param>
/// <param name="publish">Runs an action where the catalogs may change, and refreshes what shows them.</param>
public sealed class CloudFolderSyncRunner(PersistedCloudFolderSync folder, PersistedHistoryFolderSync history,
    Func<HistoryService?> records, Func<bool> canUse, Func<Action, bool, Task>? publish = null)
{
    /// <summary>How long a change of the folder waits at most for the previous one.</summary>
    public static readonly TimeSpan ChangeLimit = TimeSpan.FromSeconds(15);

    private const int SendAttempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(250);
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _stop;
    private Task _operation = Task.CompletedTask;

    /// <summary>Whether a pass runs.</summary>
    public bool IsRunning { get; private set; }

    /// <summary>Whether the folder is being changed. No other pass starts meanwhile.</summary>
    public bool IsChangingFolder { get; private set; }

    /// <summary>Raised after every pass, including those of a folder change.</summary>
    public event Action<CloudFolderSyncPass>? PassEnded;

    /// <summary>Whether <see cref="SyncAsync"/> would start a pass now.</summary>
    public bool CanStart => !_lifetime.IsCancellationRequested && !IsRunning && !IsChangingFolder && folder.Preferences.Enabled && canUse();

    /// <summary>Runs one pass, unless one runs already or sync is off.</summary>
    public Task SyncAsync() => CanStart ? RunAsync(_lifetime.Token) : _operation;

    /// <summary>
    /// Changes the folder or turns sync on or off. Pending changes still go to the previous folder first, but never for
    /// longer than <see cref="ChangeLimit"/>. If that fails, the folder changes anyway. Whatever still runs then writes
    /// nothing more, neither to the previous folder nor to the progress in the new one.
    /// </summary>
    /// <param name="newFolder">The new folder. The one that is chosen already keeps its progress.</param>
    /// <param name="enabled">Whether sync is on afterwards.</param>
    /// <returns>False if the previous folder may not have the latest changes.</returns>
    /// <exception cref="OperationCanceledException">The app closed first. The previous folder stays chosen.</exception>
    public async Task<bool> ChangeFolderAsync(string? newFolder, bool enabled)
    {
        using var limit = new CancellationTokenSource(ChangeLimit);
        return await ChangeFolderAsync(newFolder, enabled, limit.Token);
    }

    internal async Task<bool> ChangeFolderAsync(string? newFolder, bool enabled, CancellationToken limit)
    {
        newFolder = folder.Check(newFolder, enabled);
        var isAnother = folder.IsAnotherFolder(newFolder);
        if (!isAnother && enabled == folder.Preferences.Enabled) return true;
        if (IsChangingFolder) throw new InvalidOperationException(Loc.T("Wait for synchronization to finish."));
        IsChangingFolder = true;
        try
        {
            using var time = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, limit);
            await EndRunningPassAsync(time.Token);
            var sent = !isAnother || await SendPendingAsync(time.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            if (isAnother) history.LeaveFolder(folder.Preferences.State?.DeviceId);
            folder.Configure(newFolder, enabled);
            return sent;
        }
        finally { IsChangingFolder = false; }
    }

    /// <summary>Starts no more passes and returns once the running one has ended or was given up.</summary>
    public Task StopAsync()
    {
        _lifetime.Cancel();
        return _operation;
    }

    private async Task EndRunningPassAsync(CancellationToken time)
    {
        if (_operation.IsCompleted) return;
        try { await _operation.WaitAsync(time); }
        catch (OperationCanceledException)
        {
            _stop?.Cancel();
            await _operation;
        }
    }

    private async Task<bool> SendPendingAsync(CancellationToken time)
    {
        // Without sync, nothing is owed to the previous folder.
        if (folder.Preferences is not { Enabled: true, Folder: not null } || !canUse()) return true;
        for (var attempt = 1; !time.IsCancellationRequested; attempt++)
        {
            var pass = await RunAsync(time);
            // An entry added meanwhile is pending as well. Somebody who goes on dictating does not hold up the change. Entries
            // that could not be saved are not here yet, and this PC stops reading the folder.
            var isComplete = pass.History is { } entries ? entries.Outcome != HistoryFolderSyncOutcome.NotSaved && (entries.IsCurrent || attempt == SendAttempts)
                : !history.State.Enabled;
            if (pass.Error is null && isComplete) return true;
            if (attempt == SendAttempts) return false;
            // A cloud provider can hold a file for a moment.
            if (pass.Error is not null) await Task.WhenAny(Task.Delay(RetryDelay, time));
        }
        return false;
    }

    private Task<CloudFolderSyncPass> RunAsync(CancellationToken ct)
    {
        var pass = PassAsync(ct);
        _operation = pass;
        return pass;
    }

    private async Task<CloudFolderSyncPass> PassAsync(CancellationToken ct)
    {
        IsRunning = true;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _stop = stop;
        CloudFolderSyncResult? dictionary = null;
        HistoryFolderSyncPass? entries = null;
        Exception? error = null;
        try
        {
            dictionary = await folder.SyncAsync(() => canUse() && !_lifetime.IsCancellationRequested, publish, stop.Token);
            if (history.State.Enabled && records() is { } local && folder.Preferences is { Folder: { } path, State.DeviceId: { } device })
                entries = await history.SyncAsync(local, path, device, stop.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { error = ex; }
        finally
        {
            _stop = null;
            IsRunning = false;
        }
        var pass = new CloudFolderSyncPass(dictionary, entries, error);
        PassEnded?.Invoke(pass);
        return pass;
    }
}
