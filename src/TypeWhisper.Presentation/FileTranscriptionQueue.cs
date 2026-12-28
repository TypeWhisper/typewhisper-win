using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Presentation;

/// <summary>Observable phases of an explicitly started file request.</summary>
public enum FileTranscriptionStatus
{
    /// <summary>Waiting for an explicit run.</summary>
    Queued,
    /// <summary>Reading or transcribing the selected media.</summary>
    Processing,
    /// <summary>A real result is available.</summary>
    Ready,
    /// <summary>Canceled without accepting a late result.</summary>
    Canceled,
    /// <summary>A retryable operation failure.</summary>
    Failed
}

/// <summary>Real text and optional provider timing, with the configuration actually used.</summary>
public sealed record FileTranscriptionOutput(string Text, string Provider, string Model, double Duration,
    IReadOnlyList<TranscriptionSegment> Segments, string? Warning = null)
{
    /// <summary>The language of the returned text, when known.</summary>
    public string? Language { get; init; }

    /// <summary>Provider/model label captured when processing began, independent of later selection changes.</summary>
    public string? DisplayName { get; init; }
    /// <summary>Snippet IDs actually expanded, pending usage recording when the queue accepts this result.</summary>
    public IReadOnlyList<string> AppliedSnippetIds { get; init; } = [];
    /// <summary>Immutable history data prepared only when saving was allowed at request start. No write occurs until acceptance.</summary>
    public TranscriptionRecord? PendingHistory { get; init; }
    /// <summary>The single words with their times, when the engine returned them. They are not kept.</summary>
    public IReadOnlyList<TranscriptionSegment> Words { get; init; } = [];
    /// <summary>The identifier of its History record, also when that could not be saved, or null when there is none.</summary>
    public string? RecordId { get => field ?? PendingHistory?.Id; init; }
}

/// <summary>One file selected by the user; the queue never deletes source media.</summary>
public sealed class FileTranscriptionJob(string path, Guid? id = null)
{
    /// <summary>Stable queue identity.</summary>
    public Guid Id { get; } = id ?? Guid.NewGuid();
    /// <summary>Original absolute media path.</summary>
    public string Path { get; } = path;
    /// <summary>When the user added it.</summary>
    public DateTimeOffset AddedAt { get; init; } = DateTimeOffset.Now;
    /// <summary>Display filename.</summary>
    public string Name => System.IO.Path.GetFileName(Path);
    /// <summary>Current operation phase.</summary>
    public FileTranscriptionStatus Status { get; internal set; }
    /// <summary>Provider or decoder status, without invented progress.</summary>
    public string Stage { get; internal set; } = Loc.T("Queued");
    /// <summary>How much of the sound is transcribed, from 0 to 1, or null when nothing is known about it.</summary>
    public double? Progress { get; internal set; }
    /// <summary>Whether a run takes this job. A job of an earlier session waits until the user starts it.</summary>
    public bool Requested { get; internal set; }
    /// <summary>The model asked for this time, or null for the one of dictation.</summary>
    public RecordingModel? With { get; set; }
    /// <summary>Accepted result, available only after success.</summary>
    public FileTranscriptionOutput? Result { get; internal set; }
    /// <summary>The result from before while the file is transcribed again.</summary>
    public FileTranscriptionOutput? Earlier { get; internal set; }
    /// <summary>Why the last attempt gave no new text although <see cref="Result"/> still has the one from before.</summary>
    public string? RepeatError { get; internal set; }
    /// <summary>Whether the last attempt gave no new text, although there is one from before.</summary>
    public bool RepeatStopped { get; internal set; }
    internal FileTranscriptionSourceFingerprint? SourceFingerprint { get; set; }
    internal FileTranscriptionAcceptanceReceipt Receipt { get; set; }
    /// <summary>Counts up with every job that ends, so the last ones are known.</summary>
    internal long Ended { get; set; }
}

/// <summary>Serial file execution with explicit retry and cancellation that rejects late provider results.</summary>
/// <remarks>Call mutations on the owning UI thread. Recovery is optional and never resumes processing automatically.</remarks>
public sealed class FileTranscriptionQueue
{
    private readonly FileTranscriptionQueueStore? _store;
    /// <summary>Creates an in-memory queue or restores explicitly enabled checkpoints without running any job or acceptance hook.</summary>
    public FileTranscriptionQueue(FileTranscriptionQueueStore? store = null)
    {
        _store = store;
        if (store?.Enabled != true) return;
        foreach (var entry in store.Entries)
        {
            var state = entry.Status switch
            {
                FileTranscriptionRecoveryStatus.Ready => FileTranscriptionStatus.Ready,
                FileTranscriptionRecoveryStatus.Queued => FileTranscriptionStatus.Queued,
                FileTranscriptionRecoveryStatus.Failed => FileTranscriptionStatus.Failed,
                _ => FileTranscriptionStatus.Canceled
            };
            var result = entry.Result?.ToOutput();
            if (result is not null && entry.RecoveryNotice is { } warning)
                result = result with { Warning = JoinWarning(result.Warning, warning) };
            _jobs.Add(new(entry.SourcePath, entry.Id)
            {
                AddedAt = entry.AddedAt ?? entry.Source?.LastWriteTimeUtc ?? DateTimeOffset.Now, Status = state, Stage = entry.RecoveryNotice ?? entry.Stage ?? (state switch { FileTranscriptionStatus.Ready => Loc.T("Ready · recovered"), FileTranscriptionStatus.Queued => Loc.T("Queued"), FileTranscriptionStatus.Failed => Loc.T("Failed"), _ => Loc.T("Canceled") }),
                Result = result, SourceFingerprint = entry.Source, Receipt = entry.Receipt
            });
        }
    }

    /// <summary>Whether the user has explicitly enabled local queue recovery.</summary>
    public bool RecoveryEnabled => _store?.Enabled == true;
    /// <summary>Latest checkpoint failure; in-memory results remain available.</summary>
    public string? RecoveryError => _store?.Error;
    /// <summary>Changes the persisted recovery option while idle. Disabling removes checkpoint data, never in-memory jobs or source media.</summary>
    public bool SetRecoveryEnabled(bool enabled)
    {
        if (Running || _shutdown || _store is null) return false;
        var saved = _store.TrySetEnabled(enabled, enabled ? CaptureCheckpoint() : null);
        Changed?.Invoke();
        return saved;
    }

    /// <summary>Discards persisted recovery after explicit confirmation, preserving in-memory jobs and source media.</summary>
    public bool DiscardRecoveryData()
    {
        if (Running || _shutdown || _store is null) return false;
        var saved = _store.TryDiscardSavedData();
        Changed?.Invoke();
        return saved;
    }

    /// <summary>The longest file the queue transcribes: five hours, as long as the longest recording (issue #859).</summary>
    public static TimeSpan MaximumDuration => RecorderSpool.MaximumDuration;

    /// <summary>How many files can wait at a time, and how many are remembered after a restart.</summary>
    public const int MaximumJobs = 20;

    /// <summary>File extensions offered to the native media decoder.</summary>
    public static IReadOnlyList<string> Extensions { get; } = Array.AsReadOnly(new[]
        { ".wav", ".mp3", ".m4a", ".flac", ".ogg", ".mp4", ".mov", ".webm", ".aac", ".wma", ".mkv", ".avi" });
    private readonly List<FileTranscriptionJob> _jobs = [];
    private CancellationTokenSource? _run;
    private (FileTranscriptionJob Job, CancellationTokenSource Cancellation)? _current;
    private Task _runCompletion = Task.CompletedTask;
    private long _ended;
    private bool _shutdown;
    /// <summary>Current queue order.</summary>
    public IReadOnlyList<FileTranscriptionJob> Jobs => _jobs.AsReadOnly();
    /// <summary>True until the active request has actually drained.</summary>
    public bool Running => _run is not null;
    /// <summary>Completes after the current or most recent run and its decoder have drained.</summary>
    public Task RunCompletion => _runCompletion;
    /// <summary>True after shutdown permanently prevents new queue work.</summary>
    public bool IsShutdown => _shutdown;
    /// <summary>Notifies the owning surface after a state change.</summary>
    public event Action? Changed;

    /// <summary>Adds a source path, returning a validation error when rejected.</summary>
    public string? Add(string path)
    {
        if (_shutdown) return Loc.T("The file queue has shut down.");
        if (string.IsNullOrWhiteSpace(path) || !Extensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            return Loc.T("Choose a supported audio or video file.");
        try { path = System.IO.Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return Loc.T("The file path is invalid."); }
        if (_jobs.Any(j => string.Equals(j.Path, path, StringComparison.OrdinalIgnoreCase))) return Loc.T("This file is already in the queue.");
        // What is remembered after a restart holds 20 files. Without it only the ones that still wait count.
        if ((RecoveryEnabled ? _jobs.Count : _jobs.Count(j => j.Status is FileTranscriptionStatus.Queued or FileTranscriptionStatus.Processing)) >= MaximumJobs)
            return Loc.T("The queue supports up to 20 files at a time.");
        var job = new FileTranscriptionJob(path);
        if (RecoveryEnabled) TryCaptureFingerprint(job);
        _jobs.Add(job); Checkpoint(); Changed?.Invoke(); return null;
    }

    /// <summary>Processes queued files serially, preserving completed results on failure or cancellation. During a run it adds the files to it.</summary>
    /// <param name="process">Decodes and formats one file without writing history or snippet usage.</param>
    /// <param name="onlyJob">Optional selected job; other queued files remain untouched.</param>
    /// <param name="onAccepted">Optional synchronous persistence commit, called once per accepted result. Its returned warning is shown with the result; failures never discard accepted text.</param>
    public Task RunAsync(Func<string, Action<string>, CancellationToken, Task<FileTranscriptionOutput>> process,
        Func<FileTranscriptionOutput, string?>? onAccepted = null, FileTranscriptionJob? onlyJob = null)
    {
        var requested = _jobs.Where(j => j.Status == FileTranscriptionStatus.Queued && (onlyJob is null || j == onlyJob)).ToArray();
        if (_shutdown || requested.Length == 0 || _run?.IsCancellationRequested == true) return Task.CompletedTask;
        foreach (var job in requested) job.Requested = true;
        if (Running) { Changed?.Invoke(); return _runCompletion; }
        var cancellation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _runCompletion = completion.Task;
        _run = cancellation;
        _ = ExecuteRunAsync(process, onAccepted, cancellation, completion);
        return completion.Task;
    }

    private async Task ExecuteRunAsync(Func<string, Action<string>, CancellationToken, Task<FileTranscriptionOutput>> process,
        Func<FileTranscriptionOutput, string?>? onAccepted,
        CancellationTokenSource run, TaskCompletionSource completion)
    {
        Exception? failure = null;
        try
        {
            while (!run.IsCancellationRequested && _jobs.FirstOrDefault(j => j.Status == FileTranscriptionStatus.Queued && j.Requested) is { } job)
            {
                using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(run.Token);
                _current = (job, cancellation);
                job.Requested = false;
                job.Status = FileTranscriptionStatus.Processing; job.Stage = Loc.T("Loading audio…"); job.Progress = null; Changed?.Invoke();
                try
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (RecoveryEnabled)
                    {
                        var fingerprint = FileTranscriptionSourceFingerprint.Capture(job.Path);
                        if (job.SourceFingerprint is { } previous && previous != fingerprint)
                            throw new IOException(Loc.T("The source file changed. Choose Retry to use the current file."));
                        job.SourceFingerprint = fingerprint;
                        if (!Checkpoint()) throw new IOException(Loc.T("Recovery checkpoint failed. Retry after fixing recovery storage or turning recovery off."));
                    }
                    var result = await process(job.Path, stage =>
                    {
                        if (ReferenceEquals(_run, run) && !cancellation.IsCancellationRequested && job.Status == FileTranscriptionStatus.Processing)
                        { job.Stage = stage; Changed?.Invoke(); }
                    }, cancellation.Token);
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(result.Text)) throw new InvalidOperationException(Loc.T("No speech was recognized."));
                    job.Result = result; job.Status = FileTranscriptionStatus.Ready; job.Stage = Loc.T("Ready"); job.Ended = ++_ended;
                    job.Receipt = FileTranscriptionAcceptanceReceipt.Pending;
                    var durable = Checkpoint();
                    // Acceptance is final before committing usage. No await or UI notification
                    // separates this check from the commit on the owning thread.
                    string? warning = null;
                    try
                    {
                        if (durable) warning = onAccepted?.Invoke(result);
                        else warning = Loc.T("Recovery could not be saved. History and snippet usage were not recorded. Export this transcript before closing the app.");
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    { warning = Loc.T("Result usage could not be saved. Your transcript is unchanged."); }
                    if (warning is not null) job.Result = result with
                    { Warning = result.Warning is null ? warning : result.Warning + " · " + warning };
                    if (durable) job.Receipt = FileTranscriptionAcceptanceReceipt.Completed;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                { job.Status = FileTranscriptionStatus.Canceled; job.Stage = Loc.T("Canceled"); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                { job.Status = cancellation.IsCancellationRequested ? FileTranscriptionStatus.Canceled : FileTranscriptionStatus.Failed; job.Stage = cancellation.IsCancellationRequested ? Loc.T("Canceled") : ex.Message; }
                finally { _current = null; job.Progress = null; Restore(job); }
                Checkpoint(); Changed?.Invoke();
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            try
            {
                if (run.IsCancellationRequested)
                    foreach (var job in _jobs.Where(j => j.Status == FileTranscriptionStatus.Processing || j.Status == FileTranscriptionStatus.Queued && j.Requested))
                    { job.Status = FileTranscriptionStatus.Canceled; job.Stage = Loc.T("Canceled"); job.Requested = false; Restore(job); }
                _run = null; Checkpoint(); Changed?.Invoke();
            }
            catch (Exception ex) { failure ??= ex; }
            finally
            {
                run.Dispose();
                if (failure is null) completion.TrySetResult();
                else completion.TrySetException(failure);
            }
        }
    }

    /// <summary>Requests cancellation; an uninterruptible decoder is still drained.</summary>
    public void Cancel() => _run?.Cancel();
    /// <summary>Cancels one file. The others go on.</summary>
    public void Cancel(FileTranscriptionJob job)
    {
        if (_current is { } current && current.Job == job) current.Cancellation.Cancel();
        else if (_jobs.Contains(job) && job.Status == FileTranscriptionStatus.Queued)
        {
            job.Status = FileTranscriptionStatus.Canceled; job.Stage = Loc.T("Canceled"); job.Requested = false;
            Restore(job);
            Checkpoint(); Changed?.Invoke();
        }
    }
    /// <summary>Says how much of the running file is transcribed, from 0 to 1.</summary>
    public void Report(string path, double progress)
    {
        if (_current is not { } current || current.Job.Path != path || current.Cancellation.IsCancellationRequested) return;
        current.Job.Progress = Math.Clamp(progress, 0, 1);
        Changed?.Invoke();
    }
    /// <summary>Cancels and awaits the active decoder. Repeated calls await the same run; the queue remains reusable.</summary>
    public Task CancelAndDrainAsync()
    {
        var completion = _runCompletion;
        Cancel();
        return completion;
    }
    /// <summary>Permanently blocks new work, cancels, and waits for the active decoder to drain.</summary>
    public Task ShutdownAsync()
    {
        _shutdown = true;
        return CancelAndDrainAsync();
    }
    /// <summary>Requeues a failed or canceled request.</summary>
    public bool Retry(FileTranscriptionJob job) => job.Status is FileTranscriptionStatus.Failed or FileTranscriptionStatus.Canceled && Requeue(job);
    /// <summary>Requeues a transcribed file for a new text, for example with another model.</summary>
    public bool Repeat(FileTranscriptionJob job) => job.Status == FileTranscriptionStatus.Ready && Requeue(job);

    private bool Requeue(FileTranscriptionJob job)
    {
        if (_shutdown || !_jobs.Contains(job)) return false;
        (job.Earlier, job.Result, job.RepeatError, job.RepeatStopped) = (job.Result, null, null, false);
        job.Status = FileTranscriptionStatus.Queued; job.Stage = Loc.T("Queued");
        job.Receipt = FileTranscriptionAcceptanceReceipt.None;
        if (RecoveryEnabled) TryCaptureFingerprint(job);
        Checkpoint(); Changed?.Invoke(); return true;
    }
    // The new text did not come. The one from before is still right, and the reason is kept beside it.
    private static void Restore(FileTranscriptionJob job)
    {
        if (job.Earlier is { } earlier && job.Status is FileTranscriptionStatus.Failed or FileTranscriptionStatus.Canceled)
        {
            (job.Result, job.RepeatStopped) = (earlier, true);
            job.RepeatError = job.Status == FileTranscriptionStatus.Failed ? job.Stage : null;
            job.Status = FileTranscriptionStatus.Ready; job.Stage = Loc.T("Ready"); job.Receipt = FileTranscriptionAcceptanceReceipt.Completed;
        }
        job.Earlier = null;
    }

    /// <summary>Removes a queue entry that is not being transcribed, without modifying source media.</summary>
    public bool Remove(FileTranscriptionJob job)
    {
        if (job.Status == FileTranscriptionStatus.Processing || !_jobs.Remove(job)) return false;
        Checkpoint(); Changed?.Invoke(); return true;
    }

    private static string JoinWarning(string? previous, string next) => previous is null ? next :
        previous.Contains(next, StringComparison.Ordinal) ? previous : previous + " · " + next;

    private static void TryCaptureFingerprint(FileTranscriptionJob job)
    {
        try { job.SourceFingerprint = FileTranscriptionSourceFingerprint.Capture(job.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { job.SourceFingerprint = null; }
    }

    private bool Checkpoint()
    {
        if (!RecoveryEnabled) return true;
        return _store!.TrySave(CaptureCheckpoint());
    }

    // Until a new text is there, a file that is transcribed again is saved with the one it has.
    // Files that wait and the one that was just accepted come first. A list from before recovery was turned on can be longer.
    private IEnumerable<FileTranscriptionJob> Remembered() => _jobs.Count <= MaximumJobs ? _jobs
        : _jobs.Index().OrderByDescending(item => item.Item.Status is FileTranscriptionStatus.Queued or FileTranscriptionStatus.Processing)
            .ThenByDescending(item => item.Item.Ended).ThenByDescending(item => item.Index).Take(MaximumJobs).OrderBy(item => item.Index).Select(item => item.Item);

    private FileTranscriptionRecoveryEntry[] CaptureCheckpoint() => Remembered().Select(job => job is { Earlier: { } earlier, Result: null }
        ? new FileTranscriptionRecoveryEntry(job.Id, job.Path, job.SourceFingerprint, FileTranscriptionRecoveryStatus.Ready, FileTranscriptionRecoveryResult.FromOutput(earlier),
            FileTranscriptionAcceptanceReceipt.Completed, Loc.T("Ready"), job.AddedAt)
        : new FileTranscriptionRecoveryEntry(job.Id, job.Path, job.SourceFingerprint, job.Status switch
            {
                FileTranscriptionStatus.Queued => FileTranscriptionRecoveryStatus.Queued,
                FileTranscriptionStatus.Processing => FileTranscriptionRecoveryStatus.Processing,
                FileTranscriptionStatus.Ready => FileTranscriptionRecoveryStatus.Ready,
                FileTranscriptionStatus.Canceled => FileTranscriptionRecoveryStatus.Canceled,
                _ => FileTranscriptionRecoveryStatus.Failed
            }, job.Result is null ? null : FileTranscriptionRecoveryResult.FromOutput(job.Result), job.Receipt, job.Stage, job.AddedAt)).ToArray();
    /// <summary>Checks whether actual provider segments have usable finite timing.</summary>
    public static bool HasSubtitles(FileTranscriptionOutput result) => TranscriptFileExport.HasSubtitles(result.Segments, result.Duration);
    /// <summary>Exports accepted text or actual provider subtitle segments.</summary>
    public static string Export(FileTranscriptionJob job, string format)
    {
        if (job.Status != FileTranscriptionStatus.Ready || job.Result is not { } result) throw new InvalidOperationException(Loc.T("The result is not ready."));
        return TranscriptFileExport.Content(result.Text, result.Segments, result.Duration, format);
    }
}
