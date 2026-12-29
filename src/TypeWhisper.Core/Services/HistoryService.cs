using System.Text;
using System.Text.Json;
using System.Globalization;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

/// <summary>
/// Provides history service behavior.
/// </summary>
public sealed class HistoryService : IHistoryAudioService
{
    private static readonly JsonSerializerOptions SaveOptions = new() { WriteIndented = true };
    private readonly string _filePath;
    /// <summary>Propagates read/format failures instead of treating them as empty history. Missing files remain empty.</summary>
    public bool ThrowOnLoadFailure { get; init; }
    private readonly string? _audioDirectory;
    private readonly HistoryAudioStore? _audioStore;
    private string? _legacyAudioError;
    // Guards the published list and its totals, never a save: rewriting a large History takes long enough for a reader on
    // the UI thread to notice. Saves are already one at a time through ProfileMutationCoordinator.
    private readonly object _gate = new();
    // Replaced as a whole and never changed once published, so readers can keep it.
    private List<TranscriptionRecord> _cache = [];
    // Set once the first list and its audio are settled. Volatile: a save reads the list without the gate.
    private volatile bool _cacheLoaded;
    private readonly SemaphoreSlim _loadLock = new(1, 1);

    private long _version;
    private int _totalRecords;
    private int? _totalWords;
    private double _totalDuration;
    private List<string>? _distinctApps;

    /// <summary>
    /// Gets the persisted transcription history records.
    /// </summary>
    public IReadOnlyList<TranscriptionRecord> Records
    {
        get
        {
            EnsureCacheLoaded();
            lock (_gate) return _cache.AsReadOnly();
        }
    }

    /// <summary>
    /// Raised when records changes.
    /// </summary>
    public event Action? RecordsChanged;

    /// <summary>
    /// Advances when History is loaded and after every saved change; reads leave it alone. Periodic readers
    /// such as cloud folder sync compare it to skip copying an unchanged History.
    /// </summary>
    public long Version { get { lock (_gate) return _version; } }

    /// <summary>
    /// Gets the number of persisted transcription history records.
    /// </summary>
    public int TotalRecords => _cacheLoaded ? _totalRecords : Records.Count;
    /// <summary>
    /// Performs total words.
    /// </summary>
    public int TotalWords
    {
        get
        {
            if (!_cacheLoaded) return Records.Sum(r => r.WordCount);
            // Counting splits every transcript; do it on demand rather than on each save.
            lock (_gate)
            {
                return _totalWords ??= _cache.Sum(r => r.WordCount);
            }
        }
    }
    /// <summary>
    /// Performs total duration.
    /// </summary>
    public double TotalDuration => _cacheLoaded ? _totalDuration : Records.Sum(r => r.DurationSeconds);

    /// <summary>
    /// Initializes a new instance of the HistoryService class.
    /// </summary>
    public HistoryService(string filePath, string? audioDirectory = null, HistoryAudioStore? audioStore = null)
    {
        _filePath = filePath;
        _audioDirectory = audioDirectory;
        _audioStore = audioStore;
    }

    /// <summary>
    /// Ensures loaded asynchronously..
    /// </summary>
    public async Task EnsureLoadedAsync()
    {
        if (_cacheLoaded) return;

        await _loadLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_cacheLoaded) return;
            var records = await Task.Run(LoadFromDisk).ConfigureAwait(false);
            lock (_gate)
            {
                _cache = records;
                RebuildStats();
            }
            // Before the first save may start: its new audio is not referenced yet and would be removed here.
            _audioStore?.Reconcile(AudioReferences());
            _cacheLoaded = true;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>
    /// Returns distinct apps.
    /// </summary>
    public IReadOnlyList<string> GetDistinctApps()
    {
        EnsureCacheLoaded();
        lock (_gate)
        {
            return (_distinctApps ??= DistinctApps()).ToList();
        }
    }

    /// <summary>
    /// Adds record.
    /// </summary>
    public void AddRecord(TranscriptionRecord record)
    {
        _ = TryAddRecord(record);
    }

    /// <inheritdoc />
    public bool TryAddRecord(TranscriptionRecord record)
    {
        using var mutation = ProfileMutationCoordinator.Enter();
        EnsureCacheLoaded();
        if (_cache.Any(existing => string.Equals(existing.Id, record.Id, StringComparison.Ordinal)))
            return false;

        var updated = _cache.ToList();
        updated.Insert(0, record);
        if (!SaveToDisk(updated))
            return false;

        Publish(updated);
        RaiseRecordsChanged();
        return true;
    }

    /// <inheritdoc />
    public string? AudioCleanupError => _audioStore?.CleanupError ?? _legacyAudioError;

    /// <inheritdoc />
    public string? RetryAudioCleanup()
    {
        using var mutation = ProfileMutationCoordinator.Enter();
        EnsureCacheLoaded();
        return _audioStore?.Reconcile(AudioReferences()) ?? _legacyAudioError;
    }

    /// <inheritdoc />
    public string? ResolveAudioPath(string? fileName) => _audioStore?.Resolve(fileName);

    /// <summary>
    /// Copies synchronized audio into the History audio store and returns its file name for an entry to reference.
    /// Unreferenced imports are removed by the next cleanup. Returns null when this History has no audio store.
    /// </summary>
    public string? ImportSyncedAudio(string sourcePath, string sha256, long byteCount, CancellationToken cancellationToken = default) =>
        _audioStore?.Import(sourcePath, sha256, byteCount, cancellationToken);

    /// <summary>The named audio copies that are gone from the disk; see <see cref="HistoryAudioStore.FindMissing"/>.</summary>
    internal IReadOnlySet<string> FindMissingAudio(IEnumerable<string?> names) => _audioStore?.FindMissing(names) ?? new HashSet<string>();

    /// <summary>
    /// Saves the result of a sync pass in one step. Audio only the replaced entries used is removed, received audio stays.
    /// Returns false and leaves History unchanged when it no longer holds exactly <paramref name="expected"/>, when
    /// received audio was cleaned up before its entry was saved, or when saving fails. The next pass then merges again.
    /// </summary>
    public bool TryApplySync(IReadOnlyList<TranscriptionRecord> expected, IReadOnlyList<TranscriptionRecord> merged)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(merged);
        using var mutation = ProfileMutationCoordinator.Enter();
        EnsureCacheLoaded();
        // A dictation can finish on another thread while the pass runs.
        if (!_cache.SequenceEqual(expected, ReferenceEqualityComparer.Instance)) return false;
        var replacement = merged.OrderByDescending(record => record.Timestamp).ToList();
        var before = AudioReferences();
        var after = AudioReferences(replacement);
        var received = after.Except(before, StringComparer.OrdinalIgnoreCase).ToArray();
        // Without new audio, text is saved even while the audio index cannot be read.
        if (received.Length > 0 && _audioStore?.Holds(received) == false) return false;
        var dropped = before.Except(after, StringComparer.OrdinalIgnoreCase).ToArray();
        if (dropped.Length > 0 && _audioStore?.MarkDeletion(dropped) == false) return false;
        if (!SaveToDisk(replacement)) return false;
        Publish(replacement);
        if (_audioStore is not null) _audioStore.Reconcile(AudioReferences());
        else DeleteAudioFiles(dropped);
        RaiseRecordsChanged();
        return true;
    }

    private string[] AudioReferences() => AudioReferences(_cache);

    private static string[] AudioReferences(IEnumerable<TranscriptionRecord> records) => records.Select(record => record.AudioFileName)
        .Where(name => !string.IsNullOrWhiteSpace(name)).Cast<string>().Distinct(StringComparer.Ordinal).ToArray();

    /// <inheritdoc />
    public HistoryAudioSaveResult TryAddRecordWithAudio(TranscriptionRecord record, float[] samples, int sampleRate,
        Func<bool> maySaveAudio, CancellationToken cancellationToken = default, Func<bool>? maySaveHistory = null)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentNullException.ThrowIfNull(samples);
        ArgumentNullException.ThrowIfNull(maySaveAudio);
        using var mutation = ProfileMutationCoordinator.Enter();
        EnsureCacheLoaded();
        var actual = record with { AudioFileName = null };
        string? warning = null;
        var saved = false;
        var suppressed = false;
        cancellationToken.ThrowIfCancellationRequested();
        if (maySaveHistory?.Invoke() == false) return new(actual, false, null) { Suppressed = true };
        if (_cache.Any(existing => existing.Id == record.Id)) return new(actual, false, null);
        try
        {
            if (maySaveAudio())
            {
                try
                {
                    if (_audioStore is null) warning = Loc.T("Audio storage is unavailable. The text can still be saved.");
                    else actual = actual with { AudioFileName = _audioStore.Prepare(samples, sampleRate, cancellationToken) };
                }
                catch (Exception ex) when (HistoryAudioStore.Recoverable(ex))
                { warning = Loc.T("Audio could not be saved. The text can still be saved to History."); }
            }
            cancellationToken.ThrowIfCancellationRequested();
            // Last synchronous permission boundary before committing the History reference.
            if (!maySaveAudio()) actual = actual with { AudioFileName = null };
            cancellationToken.ThrowIfCancellationRequested();
            if (maySaveHistory?.Invoke() == false)
            { suppressed = true; actual = actual with { AudioFileName = null }; warning = null; }
            else
            {
                cancellationToken.ThrowIfCancellationRequested();
                var updated = _cache.ToList();
                updated.Insert(0, actual);
                saved = SaveToDisk(updated);
                if (saved) Publish(updated);
            }
        }
        finally
        {
            var cleanup = _audioStore?.Reconcile(AudioReferences());
            if (cleanup is not null) warning = warning is null ? cleanup : warning + " " + cleanup;
        }
        if (saved) RaiseRecordsChanged();
        else actual = actual with { AudioFileName = null };
        return new(actual, saved, warning) { Suppressed = suppressed };
    }

    /// <summary>
    /// Updates record.
    /// </summary>
    public void UpdateRecord(string id, string finalText)
    {
        using var mutation = ProfileMutationCoordinator.Enter();
        EnsureCacheLoaded();
        var idx = _cache.FindIndex(r => r.Id == id);
        if (idx < 0)
            return;

        var updated = _cache.ToList();
        updated[idx] = updated[idx] with { FinalText = finalText };
        if (!SaveToDisk(updated))
            return;

        Publish(updated);
        RaiseRecordsChanged();
    }

    /// <inheritdoc />
    public bool TryReplaceRecord(TranscriptionRecord record) => TryReplaceRecords([record]);

    /// <inheritdoc />
    public bool TryReplaceRecords(IReadOnlyCollection<TranscriptionRecord> records)
    {
        if (records.Count == 0) return true;
        using var mutation = ProfileMutationCoordinator.Enter();
        EnsureCacheLoaded();
        var updated = _cache.ToList();
        var previousAudio = new List<string>();
        foreach (var record in records)
        {
            var index = updated.FindIndex(existing =>
                string.Equals(existing.Id, record.Id, StringComparison.Ordinal));
            if (index < 0)
                return false;
            if (!string.IsNullOrWhiteSpace(updated[index].AudioFileName)) previousAudio.Add(updated[index].AudioFileName!);
            updated[index] = record;
        }

        var removedAudio = previousAudio.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(audio => !updated.Any(item => string.Equals(item.AudioFileName, audio, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (removedAudio.Length > 0 && _audioStore?.MarkDeletion(removedAudio) == false) return false;
        if (!SaveToDisk(updated))
            return false;

        Publish(updated);
        if (removedAudio.Length > 0)
        {
            if (_audioStore is not null) _audioStore.Reconcile(AudioReferences());
            else foreach (var audio in removedAudio) DeleteAudioFile(audio);
        }

        RaiseRecordsChanged();
        return true;
    }

    /// <summary>
    /// Deletes record.
    /// </summary>
    public void DeleteRecord(string id) => TryDeleteRecords([id]);

    /// <summary>Removes current entries and journals only their unshared owned audio for cleanup.</summary>
    public void ClearAll() => RemoveMatching(_ => true);

    /// <inheritdoc />
    public bool TryDeleteRecords(IReadOnlyCollection<string> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var selected = ids.ToHashSet(StringComparer.Ordinal);
        return selected.Count == 0 || RemoveMatching(record => selected.Contains(record.Id));
    }

    private bool RemoveMatching(Func<TranscriptionRecord, bool> remove)
    {
        using var mutation = ProfileMutationCoordinator.Enter();
        EnsureCacheLoaded();
        var removed = _cache.Where(remove).ToArray();
        if (removed.Length == 0) return true;
        var remaining = _cache.Where(record => !remove(record)).ToList();
        var references = remaining.Select(record => record.AudioFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var audioFiles = removed.Select(record => record.AudioFileName).Where(name => !string.IsNullOrWhiteSpace(name) && !references.Contains(name)).ToArray();
        if (audioFiles.Length > 0 && _audioStore?.MarkDeletion(audioFiles) == false) return false;
        if (!SaveToDisk(remaining)) return false;
        Publish(remaining);
        if (_audioStore is not null) _audioStore.Reconcile(AudioReferences());
        else DeleteAudioFiles(audioFiles);
        RaiseRecordsChanged();
        return true;
    }

    /// <summary>
    /// Performs search.
    /// </summary>
    public IReadOnlyList<TranscriptionRecord> Search(string query)
    {
        EnsureCacheLoaded();
        List<TranscriptionRecord> records;
        lock (_gate) records = _cache;
        if (string.IsNullOrWhiteSpace(query)) return records.AsReadOnly();

        return records.Where(r =>
            r.DisplayText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            r.RawText.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            (r.AppName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
        ).ToList();
    }

    /// <summary>
    /// Performs purge old records.
    /// </summary>
    public void PurgeOldRecords(TimeSpan? retention)
    {
        if (retention is null) return;
        var cutoff = DateTime.UtcNow - retention.Value;
        RemoveMatching(record => (record.OriginSource == "textInput" && record.EngineUsed == "Own Text"
            ? record.ContentUpdatedAt ?? record.Timestamp
            : record.CreatedAt) < cutoff);
    }

    /// <summary>
    /// Exports to text.
    /// </summary>
    public string ExportToText(IReadOnlyList<TranscriptionRecord> records, ExportLabels? labels = null)
    {
        var l = labels ?? ExportLabels.Default;
        var sb = new StringBuilder();
        sb.AppendLine(l.Header);
        sb.AppendLine($"{l.Exported}: {DateTime.Now:dd.MM.yyyy HH:mm}");
        sb.AppendLine($"{l.Entries}: {records.Count}");
        sb.AppendLine(new string('─', 60));
        sb.AppendLine();

        foreach (var r in records)
        {
            sb.AppendLine($"[{r.Timestamp:dd.MM.yyyy HH:mm}] {r.AppProcessName ?? "–"} ({r.DurationSeconds.ToString("F1", CultureInfo.InvariantCulture)}s)");
            sb.AppendLine(r.DisplayText);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Exports to csv.
    /// </summary>
    public string ExportToCsv(IReadOnlyList<TranscriptionRecord> records, ExportLabels? labels = null)
    {
        var l = labels ?? ExportLabels.Default;
        var sb = new StringBuilder();
        sb.AppendLine($"{l.Timestamp},{l.App},{l.Text},{l.Duration},{l.Words},{l.Language}");

        foreach (var r in records)
        {
            var text = "\"" + r.DisplayText.Replace("\"", "\"\"") + "\"";
            sb.AppendLine($"{r.Timestamp:yyyy-MM-dd HH:mm:ss},{r.AppProcessName ?? ""},{text},{r.DurationSeconds.ToString("F1", CultureInfo.InvariantCulture)},{r.WordCount},{r.Language ?? ""}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Exports to markdown.
    /// </summary>
    public string ExportToMarkdown(IReadOnlyList<TranscriptionRecord> records, ExportLabels? labels = null)
    {
        var l = labels ?? ExportLabels.Default;
        var sb = new StringBuilder();
        sb.AppendLine($"# {l.Header}");
        sb.AppendLine();
        sb.AppendLine($"- **{l.Exported}:** {DateTime.Now:dd.MM.yyyy HH:mm}");
        sb.AppendLine($"- **{l.Entries}:** {records.Count}");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();

        foreach (var r in records)
        {
            sb.AppendLine($"## {r.Timestamp:dd.MM.yyyy HH:mm}");
            sb.AppendLine();
            if (!string.IsNullOrEmpty(r.AppProcessName))
                sb.AppendLine($"- **{l.App}:** {r.AppProcessName}");
            sb.AppendLine($"- **{l.Duration}:** {r.DurationSeconds.ToString("F1", CultureInfo.InvariantCulture)}s");
            if (!string.IsNullOrEmpty(r.Language))
                sb.AppendLine($"- **{l.Language}:** {r.Language}");
            sb.AppendLine();
            sb.AppendLine(r.DisplayText);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Exports the current data as JSON.
    /// </summary>
    public string ExportToJson(IReadOnlyList<TranscriptionRecord> records)
    {
        var data = records.Select(r => new
        {
            id = r.Id,
            timestamp = r.Timestamp.ToString("o"),
            text = r.DisplayText,
            raw_text = r.RawText,
            app = r.AppProcessName,
            duration_seconds = r.DurationSeconds,
            language = r.Language,
            engine = r.EngineUsed,
            model = r.ModelUsed,
            profile = r.ProfileName,
            workflow_id = r.WorkflowId,
            status = r.Status.ToString(),
            workflow_failure = r.WorkflowFailureMessage,
            recovery_audio_file = r.RecoveryAudioFileName,
            transcription_task = r.TranscriptionTaskUsed,
            used_transcription_fallback = r.UsedTranscriptionFallback,
            words = r.WordCount
        });

        return JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <inheritdoc />
    public bool TryReplaceAll(IReadOnlyList<TranscriptionRecord> records)
    {
        using var mutation = ProfileMutationCoordinator.Enter();
        EnsureCacheLoaded();
        var replacement = records
            .OrderByDescending(record => record.Timestamp)
            .ToList();
        if (!SaveToDisk(replacement))
            return false;

        Publish(replacement);
        RaiseRecordsChanged();
        return true;
    }

    private void EnsureCacheLoaded()
    {
        if (_cacheLoaded) return;

        _loadLock.Wait();
        try
        {
            if (_cacheLoaded) return;
            var records = LoadFromDisk();
            lock (_gate)
            {
                _cache = records;
                RebuildStats();
            }
            // Before the first save may start: its new audio is not referenced yet and would be removed here.
            _audioStore?.Reconcile(AudioReferences());
            _cacheLoaded = true;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private List<TranscriptionRecord> LoadFromDisk()
    {
        try
        {
            if (!ThrowOnLoadFailure && _audioStore is null && !File.Exists(_filePath)) return [];

            return ReadFile() ?? [];
        }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }
        catch when (!ThrowOnLoadFailure && _audioStore is null)
        {
            return [];
        }
    }

    // Read as one text, a long History leaves several times its size behind in memory, so the entries come straight
    // from the file. That way accepts only valid UTF-8. A file with damaged characters or in UTF-16 is still read as
    // text: otherwise it would not load any more, and where a failed load counts as empty, the next save would
    // replace all its entries.
    private List<TranscriptionRecord>? ReadFile()
    {
        try
        {
            using var file = File.OpenRead(_filePath);
            return JsonSerializer.Deserialize<List<TranscriptionRecord>>(file);
        }
        catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OutOfMemoryException))
        {
            return JsonSerializer.Deserialize<List<TranscriptionRecord>>(File.ReadAllText(_filePath));
        }
    }

    private bool SaveToDisk(IReadOnlyList<TranscriptionRecord> records)
    {
        byte[] json;
        try { json = JsonSerializer.SerializeToUtf8Bytes(records, SaveOptions); }
        catch { return false; }
        return AtomicFileWriter.TryWriteAllBytes(_filePath, json);
    }

    // Only called within a profile mutation, after the save.
    private void Publish(List<TranscriptionRecord> records)
    {
        lock (_gate)
        {
            _cache = records;
            RebuildStats();
        }
    }

    private void RebuildStats()
    {
        // Every replacement of the cache passes through here under the gate, so this is where the version advances.
        _version++;
        _totalRecords = _cache.Count;
        _totalWords = null;
        _totalDuration = _cache.Sum(r => r.DurationSeconds);
        _distinctApps = null;
    }

    private void RaiseRecordsChanged()
    {
        ProfileMutationCoordinator.Notify(RecordsChanged);
    }

    private List<string> DistinctApps() => _cache
        .Select(r => r.AppProcessName)
        .Where(a => !string.IsNullOrEmpty(a))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order()
        .ToList()!;

    private void DeleteAudioFile(string? audioFileName)
    {
        if (string.IsNullOrEmpty(audioFileName) || string.IsNullOrEmpty(_audioDirectory)) return;
        try
        {
            if (audioFileName != Path.GetFileName(audioFileName) || audioFileName.IndexOfAny(['/', '\\', ':']) >= 0 || audioFileName is "." or "..")
                throw new IOException("Unsafe legacy audio filename.");
            var directory = Path.GetFullPath(_audioDirectory);
            for (var parent = new DirectoryInfo(directory); parent is not null; parent = parent.Parent)
                if (parent.Exists && (parent.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked audio directory.");
            var path = Path.Combine(directory, audioFileName);
            if (File.Exists(path))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Linked audio file.");
                File.Delete(path);
            }
        }
        catch (Exception ex) when (HistoryAudioStore.Recoverable(ex))
        { _legacyAudioError = Loc.T("Some legacy audio could not be removed. The text History has already been updated."); }
    }

    private void DeleteAudioFiles(IEnumerable<string?> audioFileNames)
    {
        foreach (var audioFileName in audioFileNames)
            DeleteAudioFile(audioFileName);
    }
}
