using System.Text;
using System.Text.Json;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Presentation;

/// <summary>Explicitly authorized automatic transcription into a separate export folder.</summary>
/// <param name="Input">The folder whose files are transcribed.</param>
/// <param name="Output">The folder for the texts.</param>
/// <param name="Format">The format of the texts.</param>
/// <param name="StartWithApp">Whether the folder is watched, also after the next start of the app.</param>
public sealed record WatchedFolderSettings(string Input, string Output, string Format = "txt", bool StartWithApp = false)
{
    /// <summary>The service the user lets the files go to, empty for none. Null is a setting from before that question.</summary>
    public string? Service { get; init; }
}

/// <summary>A file as it was at one moment.</summary>
public sealed record WatchedRevision(string Path, long Length, long ModifiedTicks);

/// <summary>A durable source revision. Interrupted requests require explicit retry.</summary>
public sealed record WatchedFile(Guid Id, string Path, long Length, long ModifiedTicks, string Status,
    string? Message = null, FileTranscriptionRecoveryResult? Result = null, string? ExportPath = null)
{
    /// <summary>When it was found, or null for one from an earlier version.</summary>
    public DateTimeOffset? FoundAt { get; init; }
    /// <summary>When its text was saved.</summary>
    public DateTimeOffset? DoneAt { get; init; }
}

/// <summary>Serial folder processing, independent of the visible page. Call mutations on the owning thread.</summary>
public sealed class WatchedFolderProcessor
{
    private sealed record State(int Version, WatchedFolderSettings? Settings, List<WatchedFile> Files)
    {
        public bool? Watching { get; init; }
        public List<WatchedRevision>? Skipped { get; init; }
    }
    private const int MaximumFiles = 2000;
    private readonly TimeProvider _time;
    private readonly string _statePath;
    private readonly Dictionary<string, (long Length, long Ticks)> _observed = new(StringComparer.OrdinalIgnoreCase);
    private List<WatchedFile> _files = [];
    // Files the user wants no text of, as they were then. A changed one counts as new.
    private List<WatchedRevision> _skipped = [];
    // Files the user asked for while the folder is not watched.
    private readonly HashSet<Guid> _asked = [];
    private bool _cancelOne;
    private CancellationTokenSource? _operation;
    private Task _completion = Task.CompletedTask;
    private bool _shutdown;
    private bool _busy;
    private bool _loadFailed;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>Loads saved settings and progress without starting processing.</summary>
    /// <param name="statePath">Where the settings and the progress are kept.</param>
    /// <param name="time">The clock.</param>
    public WatchedFolderProcessor(string statePath, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _statePath = statePath;
        try
        {
            if (!File.Exists(statePath)) return;
            if (new FileInfo(statePath).Length > 32 * 1024 * 1024) throw new InvalidDataException();
            var saved = JsonSerializer.Deserialize<State>(File.ReadAllText(statePath), Json);
            if (saved is null || saved.Version != 1 || saved.Files is null || saved.Files.Count > 2000
                || saved.Files.Select(f => f?.Id).Distinct().Count() != saved.Files.Count
                || saved.Settings is { } settings && (!Path.IsPathFullyQualified(settings.Input) || !Path.IsPathFullyQualified(settings.Output)
                    || settings.Format is not ("txt" or "srt" or "vtt") || string.Equals(settings.Input, settings.Output, StringComparison.OrdinalIgnoreCase))
                || saved.Files.Any(f => f is null || f.Id == Guid.Empty || string.IsNullOrEmpty(f.Path) || !Path.IsPathFullyQualified(f.Path)
                    || f.Length < 0 || f.ModifiedTicks < 0 || f.ModifiedTicks > DateTime.MaxValue.Ticks
                    || f.ExportPath is not null && (!Path.IsPathFullyQualified(f.ExportPath) || string.Equals(f.ExportPath, f.Path, StringComparison.OrdinalIgnoreCase))
                    || f.Status is "Completed" or "Export pending" && f.Result is null
                    || f.Result is { } result && (result.Text is null || result.Text.Length > 2_000_000 || result.Segments is null
                        || result.Segments.Count > 100_000 || !double.IsFinite(result.Duration) || result.Duration < 0)
                    || f.Status is not ("Processing" or "Failed" or "Export pending" or "Completed" or "Queued"))
                || saved.Skipped is { } skipped && (skipped.Count > 2 * MaximumFiles || skipped.Any(f => f is null || string.IsNullOrEmpty(f.Path))))
                throw new InvalidDataException();
            Settings = saved.Settings is { } current
                ? current with { StartWithApp = saved.Watching ?? current.StartWithApp } : null;
            _skipped = saved.Skipped ?? [];
            _files = saved.Files.Select(f => f.Status == "Processing"
                ? f with { Status = Loc.Mark("Failed"), Message = Loc.T("Interrupted. Retry explicitly; the provider may already have processed this file.") } : f).ToList();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException)
        { _loadFailed = true; Error = Loc.T("Saved folder processing data could not be read. Existing data was preserved."); }
    }

    /// <summary>The explicitly saved folder configuration.</summary>
    public WatchedFolderSettings? Settings { get; private set; }
    /// <summary>Durable source revisions and export results.</summary>
    public IReadOnlyList<WatchedFile> Files => _files.Where(IsCurrentFolder).ToArray();
    private bool IsCurrentFolder(WatchedFile file) => Settings is { } settings && string.Equals(Path.GetDirectoryName(file.Path), settings.Input, StringComparison.OrdinalIgnoreCase);
    /// <summary>Whether automatic polling is enabled.</summary>
    public bool Watching { get; private set; }
    /// <summary>Whether one scan, provider call or export is still draining.</summary>
    public bool Busy => _busy;
    /// <summary>Current user-visible processing status.</summary>
    public string Status { get; private set; } = Loc.T("Not watching");
    /// <summary>A persistence failure that blocks automatic work.</summary>
    public string? Error { get; private set; }
    /// <summary>Whether the folder could not be read the last time.</summary>
    public bool Unavailable { get; private set; }
    /// <summary>How much of the current file is transcribed, from 0 to 1, or null when nobody knows.</summary>
    public double? Progress { get; private set; }
    /// <summary>Raised on the owning context when visible state changes.</summary>
    public event Action? Changed;

    /// <summary>Validates and saves the configuration. A file that is being transcribed is finished with the one before.</summary>
    public bool Configure(WatchedFolderSettings settings)
    {
        if (_shutdown || Error is not null) return false;
        try
        {
            var input = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Input));
            var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(string.IsNullOrWhiteSpace(settings.Output) ? Path.Combine(input, "Transcripts") : settings.Output));
            // The folder in use may be away for a moment, for example on a network drive. It is watched when it is back.
            var away = !Directory.Exists(input);
            if (away && !string.Equals(input, Settings?.Input, StringComparison.OrdinalIgnoreCase)) throw new IOException(Loc.T("Choose an existing watch folder."));
            if (string.Equals(input, output, StringComparison.OrdinalIgnoreCase)) throw new IOException(Loc.T("Choose a separate output folder."));
            if (settings.Format is not ("txt" or "srt" or "vtt")) throw new IOException(Loc.T("Choose TXT, SRT or VTT."));
            if (!away || !string.Equals(output, Settings?.Output, StringComparison.OrdinalIgnoreCase)) Directory.CreateDirectory(output);
            var previous = Settings;
            Settings = settings with { Input = input, Output = output };
            var previousFiles = _files;
            if (previous?.Output != output || previous?.Format != settings.Format)
                _files = _files.Select(f => IsCurrentFolder(f) && f.Status != "Completed" && f.Result is not null ? f with { ExportPath = null } : f).ToList();
            if (!Save()) { Settings = previous; _files = previousFiles; return false; }
            if (previous?.Input != input) { _observed.Clear(); Unavailable = false; }
            if (!Watching) Status = Loc.T("Folders saved. Start watching to process supported files in this folder.");
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { Status = ex.Message; Changed?.Invoke(); return false; }
    }

    /// <summary>Retries a failed progress write without replacing an unreadable checkpoint. A folder that is switched on is watched again.</summary>
    public bool RetrySavingProgress()
    {
        if (_loadFailed || Busy || _shutdown || Error is null) return false;
        Error = null;
        var saved = Save();
        if (saved && Settings?.StartWithApp == true) Start(); else Changed?.Invoke();
        return saved;
    }

    /// <summary>Watches the folder or stops it, also after the next start of the app. Says whether that could be saved.</summary>
    public bool Switch(bool on)
    {
        if (_shutdown || Settings is not { } settings || Error is not null) return false;
        if (on != settings.StartWithApp)
        {
            Settings = settings with { StartWithApp = on };
            if (!Save()) { Settings = settings; Changed?.Invoke(); return false; }
        }
        if (on) Start(); else Stop();
        return true;
    }

    /// <summary>The supported files in a folder that have no text yet and were not left out, as they are now.</summary>
    /// <param name="input">The folder, which need not be the watched one.</param>
    /// <param name="cancellationToken">Stops the search.</param>
    public async Task<IReadOnlyList<WatchedRevision>> FindNewAsync(string input, CancellationToken cancellationToken = default)
    {
        var known = _files.Select(f => new WatchedRevision(f.Path, f.Length, f.ModifiedTicks)).Concat(_skipped).ToHashSet(Comparer);
        return await Task.Run(() => (IReadOnlyList<WatchedRevision>)[.. Sources(input).Where(source => !known.Contains(source))], cancellationToken);
    }

    /// <summary>Leaves files out as they are now. Says whether that could be saved.</summary>
    public bool Skip(IEnumerable<WatchedRevision> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (_shutdown || Error is not null) return false;
        var before = _skipped;
        _skipped = [.. _skipped.Concat(files).Distinct(Comparer).TakeLast(2 * MaximumFiles)];
        if (Save()) return true;
        _skipped = before;
        return false;
    }

    /// <summary>Transcribes one file again that has no text, also while the folder is not watched.</summary>
    public bool Retry(WatchedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (_shutdown || Error is not null || _files.FirstOrDefault(f => f.Id == file.Id) is not { } failed || failed.Status is not ("Failed" or "Queued" or "Export pending") || Awaits(failed)) return false;
        Put(failed with { Status = failed.Result is null ? Loc.Mark("Queued") : Loc.Mark("Export pending"), Message = null });
        if (!Save()) { Changed?.Invoke(); return false; }
        _asked.Add(file.Id);
        Changed?.Invoke();
        return true;
    }

    /// <summary>Stops the file that is being transcribed or waits for its turn. The folder goes on.</summary>
    public void Cancel(WatchedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (_files.FirstOrDefault(f => f.Id == file.Id) is not { } current) return;
        if (current.Status == "Processing") { _cancelOne = true; _operation?.Cancel(); return; }
        if (current.Status is not ("Queued" or "Export pending") || Busy && current.Status == "Export pending") return;
        _asked.Remove(file.Id);
        Put(current with { Status = Loc.Mark("Failed"), Message = Loc.T("Stopped.") });
        Save();
        Changed?.Invoke();
    }

    /// <summary>Takes a file off the list, also as it was before it was changed. It is not transcribed again, and neither it nor its saved text is touched.</summary>
    public bool Remove(WatchedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (_shutdown || Error is not null || _files.FirstOrDefault(f => f.Id == file.Id) is not { } current) return false;
        var all = _files.Where(f => string.Equals(f.Path, current.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (all.Any(f => f.Status == "Processing" || Busy && f.Status == "Export pending")) return false;
        var before = _files;
        _files = [.. _files.Except(all)];
        if (!Skip(all.Select(f => new WatchedRevision(f.Path, f.Length, f.ModifiedTicks)))) { _files = before; Changed?.Invoke(); return false; }
        _asked.ExceptWith(all.Select(f => f.Id));
        Changed?.Invoke();
        return true;
    }

    /// <summary>Reports how much of the current file is transcribed.</summary>
    public void Report(double share)
    {
        if (!Busy) return;
        Progress = share;
        Changed?.Invoke();
    }

    /// <summary>Whether the turn of a file still comes. One that waited when the app was closed waits for nobody while the folder is not watched.</summary>
    public bool Awaits(WatchedFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        return file.Status is "Queued" or "Export pending" && (Watching || _asked.Contains(file.Id));
    }

    /// <summary>Whether there is something to look for: the folder is watched, or the user asked for one of its files.</summary>
    public bool Wanted => Watching || _asked.Count > 0;

    /// <summary>Explicitly enables processing of existing and new supported files.</summary>
    public void Start()
    {
        if (_shutdown || Settings is null || Error is not null) return;
        Watching = true;
        Status = Loc.T("Waiting for stable audio or video files");
        Changed?.Invoke();
    }

    /// <summary>Pauses discovery and cancels the active request without deleting media.</summary>
    public void Stop()
    {
        Watching = false;
        _operation?.Cancel();
        Status = Busy ? Loc.T("Stopping after the current operation drains…") : Loc.T("Paused");
        Changed?.Invoke();
    }

    /// <summary>Explicitly retries failures, also while the folder is not watched; retained transcripts need only export.</summary>
    public bool RetryFailures()
    {
        if (_shutdown || Error is not null) return false;
        foreach (var failed in _files.Where(f => IsCurrentFolder(f) && f.Status == "Failed").ToArray())
        {
            Put(failed with { Status = failed.Result is null ? "Queued" : "Export pending", Message = null });
            _asked.Add(failed.Id);
        }
        var saved = Save();
        Changed?.Invoke();
        return saved;
    }

    /// <summary>Scans once and processes at most one stable file when the provider is idle.</summary>
    public Task PollAsync(bool providerReady, Func<string, Action<string>, CancellationToken, Task<FileTranscriptionOutput>> process)
    {
        if (!Wanted || Busy || _shutdown || Settings is null || Error is not null) return Task.CompletedTask;
        _busy = true;
        _cancelOne = false;
        Progress = null;
        var cancellation = _operation = new CancellationTokenSource();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _completion = completion.Task;
        _ = ExecuteAsync(providerReady, process, cancellation, completion);
        return completion.Task;
    }

    private async Task ExecuteAsync(bool providerReady, Func<string, Action<string>, CancellationToken, Task<FileTranscriptionOutput>> process,
        CancellationTokenSource cancellation, TaskCompletionSource completion)
    {
        WatchedFile? active = null;
        var ct = cancellation.Token;
        var settings = Settings!;
        try
        {
            // Export a retained result before considering another provider request.
            active = _files.FirstOrDefault(f => IsCurrentFolder(f) && f.Status == "Export pending" && (Watching || _asked.Contains(f.Id)));
            if (active is null)
            {
                if (!providerReady) { Status = Loc.T("Waiting for a ready, idle dictation model"); return; }
                var sources = await Task.Run(() => Sources(settings.Input), ct);
                ct.ThrowIfCancellationRequested();
                Unavailable = false;
                var skipped = _skipped.ToHashSet(Comparer);
                // One that was moved away can no longer be transcribed again.
                foreach (var id in _asked.Where(id => _files.FirstOrDefault(f => f.Id == id) is not { } asked || !IsCurrentFolder(asked) || !sources.Any(s => Matches(asked, s))).ToArray())
                {
                    _asked.Remove(id);
                    if (_files.FirstOrDefault(f => f.Id == id) is { Status: "Queued" } gone) { Put(gone with { Status = Loc.Mark("Failed"), Message = Loc.T("The selected media file no longer exists.") }); Save(); }
                }
                var present = sources.Select(s => s.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var removed in _observed.Keys.Where(p => !present.Contains(p)).ToArray()) _observed.Remove(removed);
                foreach (var source in sources.OrderBy(s => s.Path, StringComparer.OrdinalIgnoreCase))
                {
                    if ((File.GetAttributes(source.Path) & FileAttributes.ReparsePoint) != 0) continue;
                    var revision = (source.Length, source.ModifiedTicks);
                    var stable = _observed.TryGetValue(source.Path, out var last) && last == revision;
                    _observed[source.Path] = revision;
                    if (!stable || source.Length == 0) continue;
                    var existing = _files.LastOrDefault(f => Matches(f, source));
                    if (existing is not null && existing.Status != "Queued") continue;
                    if (existing is null ? !Watching || skipped.Contains(source) : !Watching && !_asked.Contains(existing.Id)) continue;
                    if (existing is null && _files.Count >= MaximumFiles) throw new IOException(Loc.T("The folder log has reached 2,000 files. Pause watching and export your results before continuing."));
                    // Hold a read lease through decoding/inference so writers and replacements cannot change this revision.
                    FileStream lease;
                    try { lease = new FileStream(source.Path, FileMode.Open, FileAccess.Read, FileShare.Read); }
                    catch (IOException) { continue; }
                    using (lease)
                    {
                        var current = new FileInfo(source.Path);
                        if (lease.Length != source.Length || current.LastWriteTimeUtc.Ticks != source.ModifiedTicks) continue;
                        active = (existing ?? new WatchedFile(Guid.NewGuid(), source.Path, source.Length, source.ModifiedTicks, Loc.Mark("Queued")) { FoundAt = _time.GetUtcNow() })
                            with { Status = Loc.Mark("Processing"), Message = null };
                        Put(active);
                        if (!Save()) { Put(active with { Status = "Queued", Message = Loc.T("Waiting for progress storage to recover.") }); return; }
                        Status = Loc.T("Transcribing {0}", Path.GetFileName(active.Path));
                        Changed?.Invoke();
                        var output = await process(active.Path, stage => { if (!ct.IsCancellationRequested) { Status = stage; Changed?.Invoke(); } }, ct);
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(output.Text)) throw new IOException(Loc.T("No speech was recognized."));
                        active = active with { Status = Loc.Mark("Export pending"), Result = FileTranscriptionRecoveryResult.FromOutput(output) };
                        Put(active);
                        if (!Save()) return;
                    }
                    break;
                }
            }
            if (active?.Status == "Export pending")
            {
                ct.ThrowIfCancellationRequested();
                var job = new FileTranscriptionJob(active.Path) { Status = FileTranscriptionStatus.Ready, Result = active.Result!.ToOutput() };
                var text = FileTranscriptionQueue.Export(job, settings.Format);
                var destination = active.ExportPath ?? TranscriptFileExport.Destination(settings.Output, active.Path, settings.Format, active.Id);
                // Persist the exact destination before publication. A restart may verify this file but never overwrite it.
                active = active with { ExportPath = destination }; Put(active);
                if (!Save()) return;
                await TranscriptFileExport.PublishAsync(destination, text, ct, verifyExisting: true);
                active = active with { Status = Loc.Mark("Completed"), Message = job.Result.Warning, DoneAt = _time.GetUtcNow() };
                Put(active);
                _asked.Remove(active.Id);
                if (!Save()) return;
                Status = Loc.T("Exported {0}", Path.GetFileName(active.Path));
            }
            else Status = Loc.T("Watching · waiting for new or finished files");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (active is not null && active.Status == "Processing")
            { Put(active with { Status = "Failed", Message = _cancelOne ? Loc.T("Stopped.") : Loc.T("Stopped. Retry explicitly to transcribe again.") }); _asked.Remove(active.Id); Save(); }
            if (!Watching) Status = Loc.T("Paused");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (active is not null)
            { Put(active with { Status = "Failed", Message = ex is IOException or InvalidOperationException ? ex.Message : Loc.T("Processing failed. Retry when the provider and folders are available.") }); _asked.Remove(active.Id); Save(); }
            else Unavailable = true;
            Status = active is null ? Loc.T("Folder unavailable. Check the paths and access; watching will retry.") : Loc.T("A file needs attention. Other files can continue.");
        }
        finally
        {
            _operation = null; _busy = false; Progress = null; cancellation.Dispose();
            if (Error is not null) Watching = false;
            completion.TrySetResult();
            Changed?.Invoke();
        }
    }

    /// <summary>Permanently stops discovery and drains the active operation.</summary>
    public async Task ShutdownAsync()
    {
        _shutdown = true;
        Stop();
        await _completion;
    }

    private static readonly RevisionComparer Comparer = new();

    private sealed class RevisionComparer : IEqualityComparer<WatchedRevision>
    {
        public bool Equals(WatchedRevision? one, WatchedRevision? other) => one is null ? other is null
            : other is not null && one.Length == other.Length && one.ModifiedTicks == other.ModifiedTicks && string.Equals(one.Path, other.Path, StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(WatchedRevision file) => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(file.Path), file.Length, file.ModifiedTicks);
    }

    private static bool Matches(WatchedFile file, WatchedRevision source) => file.Length == source.Length && file.ModifiedTicks == source.ModifiedTicks
        && string.Equals(file.Path, source.Path, StringComparison.OrdinalIgnoreCase);

    private static WatchedRevision[] Sources(string input)
    {
        var sources = Directory.EnumerateFiles(input).Where(path => FileTranscriptionQueue.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .Take(MaximumFiles + 1).Select(path => new FileInfo(path)).Select(file => new WatchedRevision(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks)).ToArray();
        return sources.Length <= MaximumFiles ? sources : throw new IOException(Loc.T("This folder has more than 2,000 media files. Choose a smaller folder."));
    }

    private void Put(WatchedFile file)
    {
        var index = _files.FindIndex(f => f.Id == file.Id);
        if (index < 0) _files.Add(file); else _files[index] = file;
    }

    private bool Save()
    {
        try
        {
            // Older versions ignore Skipped, so they must not start this folder automatically.
            var state = new State(1, Settings, _files);
            if (_skipped.Count > 0)
                state = state with { Settings = Settings is null ? null : Settings with { StartWithApp = false },
                    Watching = Settings?.StartWithApp, Skipped = _skipped };
            var serialized = JsonSerializer.SerializeToUtf8Bytes(state, Json);
            if (serialized.Length > 32 * 1024 * 1024) throw new IOException("Saved folder progress is too large.");
            AtomicFileWriter.WriteAllBytes(_statePath, serialized);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { Error = Loc.T("Folder progress could not be saved. Watching stopped to prevent duplicate processing."); Watching = false; return false; }
    }

}
