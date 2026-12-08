using System.Diagnostics;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>Keeps the History search index in line with History, in the background.</summary>
/// <remarks>
/// <para>
/// The index is on while its file exists: a module turns it on with <see cref="PrepareAsync"/>, and it stays on across
/// restarts until <see cref="DisableAsync"/> or "Delete all data" removes the file. While it is off, History changes
/// cost one comparison of a timestamp.
/// </para>
/// <para>
/// Every pass compares History as it is with the content hashes the index holds, so it converges whatever changes it
/// missed. Removed records leave the index at once, clearing History deletes the index file and starts an empty one, and
/// added or changed records are written shortly after the last change, in small batches, while no dictation runs. A
/// file that is damaged or has another format is deleted by the index and built again.
/// </para>
/// </remarks>
public sealed class HistorySearchIndexer
{
    /// <summary>Records written in one step, so a removal never waits long.</summary>
    public const int BatchSize = 50;
    // How often a batch that could not be written is tried again before the indexer waits for the next change.
    private const int UpsertRetries = 3;
    // How often per launch the index is built again after it was deleted for damage, so a file that keeps breaking
    // does not keep the PC busy.
    private const int RebuildsAfterDamage = 3;
    // The longest wait before a failed deletion is tried again; the wait doubles from the retry delay up to it.
    private static readonly TimeSpan LongestDeletionRetryDelay = TimeSpan.FromMinutes(5);

    private readonly IHistoryService _history;
    private readonly HistorySearchIndex _index;
    private readonly Action<string, Exception> _report;
    private readonly Func<bool> _isBusy;
    private readonly TimeSpan _upsertDelay;
    private readonly TimeSpan _retryDelay;
    private readonly TimeSpan _startupDelay;
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    // Each waiter with the number of the last pass that started before it: a later pass that finds nothing to do completes it.
    private readonly List<(TaskCompletionSource Waiter, long After)> _waiters = [];
    private long _passes;
    private Task? _worker;
    private volatile bool _enabled;
    private volatile bool _disableRequested;
    private volatile bool _damaged;
    private volatile bool _stopped;
    private volatile bool _subscribed;
    private int _flushes;
    private long _lastChange;
    // Worker only: the content hashes the index holds, or null when they must be read again.
    private Dictionary<string, string>? _known;
    private bool _integrityCheckDue;
    private int _failures;
    private int _deletionFailures;
    private int _rebuilds;
    private bool _stalled;

    /// <param name="history">The History whose records the index holds.</param>
    /// <param name="index">The index.</param>
    /// <param name="report">Reports a failure with a stage name; never the record text.</param>
    /// <param name="isBusy">True while indexing would compete with a dictation or a recording.</param>
    /// <param name="upsertDelay">How long changed records wait for further changes before they are written.</param>
    /// <param name="retryDelay">How long the indexer waits while busy or after a failure.</param>
    /// <param name="startupDelay">How long <see cref="Start"/> waits before it checks an existing index, unless History changes first.</param>
    public HistorySearchIndexer(IHistoryService history, HistorySearchIndex index, Action<string, Exception> report,
        Func<bool>? isBusy = null, TimeSpan? upsertDelay = null, TimeSpan? retryDelay = null, TimeSpan? startupDelay = null)
    {
        _history = history;
        _index = index;
        _report = report;
        _isBusy = isBusy ?? (() => false);
        _upsertDelay = upsertDelay ?? TimeSpan.FromSeconds(2);
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(2);
        _startupDelay = startupDelay ?? TimeSpan.FromSeconds(30);
        _index.Damaged += () =>
        {
            _damaged = true;
            Wake();
        };
    }

    /// <summary>Whether the index is on: reads may return records.</summary>
    public bool IsEnabled => _enabled && !_stopped;

    /// <summary>
    /// Starts keeping an existing index in step, after the startup delay or with the first History change. Does
    /// nothing else when no index exists. Call once at startup.
    /// </summary>
    public void Start()
    {
        if (_stopped) return;
        bool exists;
        try { exists = _index.Exists; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report("history-search.start-failed", ex); return; }
        if (!exists) return;
        _enabled = true;
        _integrityCheckDue = true;
        EnsureRunning(_startupDelay);
    }

    /// <summary>Turns the index on and waits until it holds History as it is now, also records changed a moment ago.</summary>
    /// <exception cref="InvalidOperationException">
    /// The index could not catch up, because History could not be read or the index could not be written. It tries again
    /// with the next History change.
    /// </exception>
    public async Task PrepareAsync(CancellationToken cancellationToken = default)
    {
        if (_stopped) return;
        _enabled = true;
        _disableRequested = false;
        _stalled = false;
        EnsureRunning(TimeSpan.Zero);
        await WaitForQueuedWorkAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Turns the index off and deletes it.</summary>
    /// <exception cref="InvalidOperationException">
    /// The index could not be deleted, for example while another program holds its file. It stays off, and the deletion
    /// is tried again in the background, each time a little later, until it works or the index is prepared again.
    /// </exception>
    public async Task DisableAsync(CancellationToken cancellationToken = default)
    {
        if (_stopped) return;
        _enabled = false;
        _disableRequested = true;
        EnsureRunning(TimeSpan.Zero);
        await WaitForQueuedWorkAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until the queued records are written, also those changed a moment ago. Waits longer while a dictation
    /// runs; returns when the indexer stops or the caller is canceled.
    /// </summary>
    /// <exception cref="InvalidOperationException">The index could not catch up with History; see <see cref="PrepareAsync"/>.</exception>
    public async Task WaitForQueuedWorkAsync(CancellationToken cancellationToken = default)
    {
        var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (TaskCompletionSource, long) entry;
        lock (_gate)
        {
            // Checked with the lock StopAsync takes, so no waiter joins after its last completion.
            if (_worker is null || _stopped) return;
            entry = (waiter, _passes);
            _waiters.Add(entry);
            _flushes++;
        }
        Wake();
        try { await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false); }
        finally
        {
            lock (_gate)
            {
                if (_waiters.Remove(entry)) _flushes--;
            }
        }
    }

    /// <summary>Ends all index work for good, waits for the running step and closes the index file.</summary>
    public async Task StopAsync()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _stopped = true;
        }
        if (_subscribed) _history.RecordsChanged -= OnRecordsChanged;
        await _stopping.CancelAsync().ConfigureAwait(false);
        if (_worker is { } worker)
        {
            try { await worker.ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                // The worker ends through the cancellation StopAsync just requested.
            }
        }
        CompleteWaiters();
        try { _index.Close(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _report("history-search.close-failed", ex); }
    }

    private void EnsureRunning(TimeSpan firstDelay)
    {
        lock (_gate)
        {
            if (!_subscribed)
            {
                _subscribed = true;
                _history.RecordsChanged += OnRecordsChanged;
            }
            if (_worker is not null)
            {
                Wake();
                return;
            }
            _worker = Task.Run(() => RunAsync(firstDelay));
        }
    }

    // Raised on the saving thread, possibly in bursts; one pass covers them all.
    private void OnRecordsChanged()
    {
        Interlocked.Exchange(ref _lastChange, Stopwatch.GetTimestamp());
        _stalled = false;
        if (_enabled) Wake();
    }

    private void Wake()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException)
        {
            // A wake is already pending; the next pass covers this one too.
        }
    }

    private async Task<bool> SleepAsync(TimeSpan delay)
    {
        if (delay <= TimeSpan.Zero) return false;
        try { return await _wake.WaitAsync(delay, _stopping.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    private async Task RunAsync(TimeSpan firstDelay)
    {
        await SleepAsync(firstDelay).ConfigureAwait(false);
        var again = true;
        while (!_stopped)
        {
            if (!again)
            {
                try
                {
                    // A deletion that failed is tried again after a while; everything else waits for the next wake.
                    if (_disableRequested) await _wake.WaitAsync(DeletionRetryDelay(), _stopping.Token).ConfigureAwait(false);
                    else await _wake.WaitAsync(_stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
            }
            long pass;
            lock (_gate) pass = ++_passes;
            try { again = await PassAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Unexpected: wait for the next change instead of spinning.
                _report("history-search.pass-failed", ex);
                _stalled = true;
                again = false;
            }
            // Idle: nothing due, the index is off, a deletion waits for its next try, or the indexer gave up until the next
            // change. Its waiters learn which.
            if (!again) CompleteWaiters(pass, Failure());
        }
        CompleteWaiters();
    }

    // One step towards History as it is. Returns true when more work is due at once.
    private async Task<bool> PassAsync()
    {
        if (_disableRequested)
        {
            _known = null;
            if (_index.Destroy())
            {
                _disableRequested = false;
                _deletionFailures = 0;
            }
            // Text of History may still be in the folder, so the request stays until a later try works or PrepareAsync
            // takes it back. Only the first failure is reported.
            else if (_deletionFailures++ == 0) _report("history-search.delete-failed", new IOException("The search index could not be deleted."));
            return false;
        }
        _deletionFailures = 0;
        if (!_enabled || _stalled) return false;
        if (_damaged)
        {
            _damaged = false;
            _known = null;
            if (++_rebuilds > RebuildsAfterDamage)
            {
                // No file is left that this run would no longer keep in step; the index stays off until a module
                // turns it on again, and whoever waits for it learns that it failed.
                _enabled = false;
                _stalled = true;
                if (!_index.Destroy()) _report("history-search.delete-failed", new IOException("The search index could not be deleted."));
                return false;
            }
        }

        try { await _history.EnsureLoadedAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Without History the index cannot tell removed records from unread ones, so it waits.
            _report("history-search.history-unavailable", ex);
            _stalled = true;
            return false;
        }
        // Taken before History is read: a change after it ends the batches below, so the next pass sees it.
        var changedAt = Interlocked.Read(ref _lastChange);
        var records = _history.Records;

        if (_known is null)
        {
            _index.Create();
            if (_integrityCheckDue)
            {
                _integrityCheckDue = false;
                try { _index.CheckIntegrity(); }
                catch (HistorySearchIndexException ex)
                {
                    _report("history-search.inconsistent", ex);
                    Rebuild();
                    return true;
                }
            }
            _known = new Dictionary<string, string>(_index.ContentHashes(), StringComparer.Ordinal);
            if (_damaged) return true;
        }

        // Clearing History leaves no text of it in the index's file.
        if (records.Count == 0 && _known.Count > 0)
        {
            Rebuild();
            return true;
        }

        var wanted = new Dictionary<string, TranscriptionRecord>(StringComparer.Ordinal);
        foreach (var record in records.Where(HistorySearchRecord.Indexes)) wanted.TryAdd(record.Id, record);

        var removed = _known.Keys.Where(id => !wanted.ContainsKey(id)).ToArray();
        if (removed.Length > 0)
        {
            try { _index.Remove(removed); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A removed record must not stay searchable, so the index is built again without it. A damaged file
                // was already deleted by the index.
                _report("history-search.remove-failed", ex);
                if (ex is not HistorySearchIndexException { IsUnusableFile: true }) Rebuild();
                return true;
            }
            foreach (var id in removed) _known.Remove(id);
        }

        var due = wanted.Values.Where(record => !_known.TryGetValue(record.Id, out var hash) || hash != HistorySearchRecord.HashOf(record))
            .ToArray();
        if (due.Length == 0)
        {
            _failures = 0;
            return false;
        }

        // Changed records wait until History has been quiet for a moment, unless someone waits for them.
        var flushing = Volatile.Read(ref _flushes) > 0;
        var quiet = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastChange));
        if (!flushing && quiet < _upsertDelay)
        {
            await SleepAsync(_upsertDelay - quiet).ConfigureAwait(false);
            return true;
        }
        if (_isBusy())
        {
            await SleepAsync(_retryDelay).ConfigureAwait(false);
            return true;
        }

        // Batch after batch from this comparison, so building a large index does not compare History again for each
        // batch. A History change, a dictation, a damaged file or a request to stop ends the run; the next pass then
        // compares again, removals first.
        for (var start = 0; start < due.Length; start += BatchSize)
        {
            if (start > 0 && (_stopped || _damaged || _disableRequested || !_enabled || _isBusy()
                || Interlocked.Read(ref _lastChange) != changedAt)) return true;
            var batch = due.Skip(start).Take(BatchSize).Select(HistorySearchRecord.From).OfType<HistorySearchRecord>().ToArray();
            try
            {
                _index.Upsert(batch);
                _failures = 0;
                foreach (var record in batch) _known[record.Id] = record.ContentHash;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _report("history-search.update-failed", ex);
                // The index deleted a damaged file and asks for the rebuild itself.
                if (ex is HistorySearchIndexException { IsUnusableFile: true }) return true;
                if (++_failures > UpsertRetries)
                {
                    _failures = 0;
                    _stalled = true;
                    return false;
                }
                await SleepAsync(_retryDelay).ConfigureAwait(false);
                return true;
            }
        }
        return true;
    }

    // Deletes the index file and starts an empty one, which the next passes fill from History.
    private void Rebuild()
    {
        _known = null;
        if (_index.Destroy()) return;
        _report("history-search.delete-failed", new IOException("The search index could not be deleted."));
        // Trying again at once would fail the same way; the next History change or preparation tries again.
        _stalled = true;
    }

    // What the waiters of a pass after which the indexer rests learn: nothing when the work is done.
    private InvalidOperationException? Failure() =>
        _disableRequested && _deletionFailures > 0 ? new InvalidOperationException("The History search index could not be deleted.")
        : _stalled ? new InvalidOperationException("The History search index could not catch up with History.")
        : null;

    // How long a failed deletion waits for its next try: the retry delay, doubled with every further failure.
    private TimeSpan DeletionRetryDelay()
    {
        var delay = _retryDelay;
        for (var failure = 1; failure < _deletionFailures && delay < LongestDeletionRetryDelay; failure++) delay *= 2;
        return delay < LongestDeletionRetryDelay ? delay : LongestDeletionRetryDelay;
    }

    // Completes the waiters that registered before `pass` started, or every waiter; with an error, they fail.
    private void CompleteWaiters(long pass = long.MaxValue, Exception? error = null)
    {
        TaskCompletionSource[] waiters;
        lock (_gate)
        {
            waiters = _waiters.Where(entry => entry.After < pass).Select(entry => entry.Waiter).ToArray();
            _waiters.RemoveAll(entry => entry.After < pass);
            _flushes = _waiters.Count;
        }
        foreach (var waiter in waiters)
            if (error is null) waiter.TrySetResult();
            else waiter.TrySetException(error);
    }
}
