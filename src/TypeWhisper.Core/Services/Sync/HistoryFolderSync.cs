using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.Sync;

/// <summary>A device seen in the sync folder, for naming History origins.</summary>
/// <param name="Name">The device name it reported, if any.</param>
/// <param name="Platform">Its platform, such as macOS, iOS or Windows.</param>
public sealed record HistorySyncDevice(string? Name, string Platform);

/// <summary>Per-profile History sync progress, kept apart from dictionary and snippet sync.</summary>
public sealed record HistorySyncState
{
    /// <summary>Whether History and Inbox synchronize.</summary>
    public bool Enabled { get; set; }
    /// <summary>This PC's History origin identity (a lowercase UUID), distinct from the transport device id.</summary>
    public string HistoryDeviceId { get; set; } = Guid.NewGuid().ToString();
    /// <summary>This PC's device id in the folder that the progress below belongs to; missing until this version ran once.</summary>
    public string? TransportDeviceId { get; set; }
    /// <summary>The last published version per component state key, such as <c>history:&lt;uuid&gt;#content</c>.</summary>
    public Dictionary<string, string> ExportedVersions { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Operation ids already read, so they are never applied twice.</summary>
    public HashSet<string> AppliedOperationIds { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Entries the user explicitly deleted here, by History UUID, with the deletion time. Kept 90 days.</summary>
    public Dictionary<string, DateTime> ExplicitDeletions { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Devices found in the sync folder, by History origin identity.</summary>
    public Dictionary<string, HistorySyncDevice> Devices { get; set; } = new(StringComparer.Ordinal);
    /// <summary>When History last synchronized.</summary>
    public DateTime? LastSyncAt { get; set; }
    /// <summary>Whether audio of new entries synchronizes too.</summary>
    public bool AudioEnabled { get; set; }
    /// <summary>When audio sync was turned on; only entries created afterwards exchange audio, as on macOS.</summary>
    public DateTime? AudioSince { get; set; }
    /// <summary>
    /// Entries, by History UUID, whose audio was in an earlier folder. A new folder gets it too, even if audio sync was
    /// turned off and on again in between.
    /// </summary>
    public HashSet<string> SharedAudio { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>Access to local History audio for one sync pass.</summary>
/// <param name="LocalPath">Returns the verified local WAV file of a record, or null.</param>
/// <param name="Import">Copies a verified synchronized WAV (path, SHA-256, size) into local History and returns its file name.</param>
/// <param name="Since">Only entries created at or after this time exchange audio.</param>
public sealed record HistorySyncAudioAccess(Func<TranscriptionRecord, string?> LocalPath, Func<string, string, long, string?> Import, DateTime Since)
{
    internal CancellationToken Cancellation { get; init; }

    /// <summary>Whether the audio that a record names is gone from this PC.</summary>
    public Func<TranscriptionRecord, bool> IsMissing { get; init; } = _ => false;
}

/// <summary>What one History sync pass did.</summary>
/// <param name="Records">The merged local History, or null when nothing changed locally.</param>
/// <param name="OperationsWritten">Operations published by this PC.</param>
/// <param name="ChangesApplied">Remote changes merged into local History.</param>
public sealed record HistorySyncResult(IReadOnlyList<TranscriptionRecord>? Records, int OperationsWritten, int ChangesApplied)
{
    /// <summary>
    /// The component versions this PC published in this pass. Their operation files exist even when
    /// <see cref="Records"/> is not saved, so keep these versions to avoid publishing the same changes again.
    /// </summary>
    public IReadOnlyDictionary<string, string> Published { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>
/// Synchronizes History text and Inbox state through the shared cloud folder, in the operation format of the
/// macOS app: one write-once JSON file per component change, newest change wins per component, and only
/// explicit deletions propagate. Audio of new entries is exchanged as write-once WAV assets when enabled.
/// A deletion also outranks older changes that arrive after it. Text or transcript edited after the deletion keep the
/// entry or bring it back; Inbox and audio alone do neither.
/// </summary>
public static partial class HistoryFolderSync
{
    /// <summary>The only History generation macOS applies.</summary>
    public const string Generation = "history-v1";
    private const int PayloadVersion = 1;
    private static readonly TimeSpan DeletionRetention = TimeSpan.FromDays(90);
    private static readonly JsonSerializerOptions Json = new(CloudFolderSyncJson.Options)
    {
        // macOS omits missing optional keys instead of writing null.
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>The History identity of a local record: its id when that is a UUID, otherwise a stable derived UUID.</summary>
    public static Guid SyncId(TranscriptionRecord record) => SyncId(record.Id);

    /// <summary>The History identity for a local record id.</summary>
    public static Guid SyncId(string recordId) =>
        Guid.TryParse(recordId, out var parsed) && parsed != Guid.Empty
            ? parsed : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("history:" + recordId)).AsSpan(0, 16));

    /// <summary>The sync item id macOS uses for a History entry.</summary>
    public static string ItemId(Guid id) => "history:" + id.ToString().ToLowerInvariant();

    /// <summary>
    /// Publishes local History changes, reads every History operation in the folder and merges the winners.
    /// Mutates <paramref name="state"/>; persist it only after the returned records were committed.
    /// A <paramref name="cache"/> owned by the caller spares re-reading unchanged operation files on later passes.
    /// </summary>
    public static HistorySyncResult Sync(string folderPath, string transportDeviceId, HistorySyncState state,
        IReadOnlyList<TranscriptionRecord> records, string deviceName, string appVersion, DateTime now, CancellationToken cancellationToken = default,
        HistorySyncAudioAccess? audio = null, HistorySyncOperationCache? cache = null)
    {
        now = Utc(now);
        var package = CloudFolderSyncEngine.PackagePath(folderPath);
        var ownOperations = Path.Combine(package, "ops", Segment(transportDeviceId));
        foreach (var directory in new[] { package, Path.Join(package, "ops"), ownOperations, Path.Join(package, "devices") })
            CloudFolderSyncFiles.EnsureNotLinked(directory);
        Directory.CreateDirectory(ownOperations);
        WriteDevice(package, transportDeviceId, state.HistoryDeviceId, deviceName, appVersion, now, cancellationToken);
        ReadDevices(package, state);
        var folder = new FolderContents(transportDeviceId, ReadOperations(Path.Join(package, "ops"), cancellationToken, cache), state, records, now);
        var outbox = new Outbox(ownOperations, transportDeviceId, state, folder, now, cancellationToken);
        audio = audio is null ? null : audio with { Cancellation = cancellationToken };

        var exported = new Dictionary<string, string>(state.ExportedVersions, StringComparer.Ordinal);
        var known = records;
        records = DateAfterKnownChanges(records, folder, state);
        Publish(folder, outbox, state, records, now);
        // The recording of an entry that is on other devices already can go only after the merge, or it would stay in the
        // folder when the deletion of its entry just arrived.
        PublishAudio(package, outbox, state, records, audio, id => !exported.ContainsKey(ItemId(id) + "#content") && !folder.HasDeletion(id));
        var published = state.ExportedVersions.Where(pair => !exported.TryGetValue(pair.Key, out var version) || version != pair.Value)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        // Only now: a deletion that waited longer than this for the folder still has to reach the other devices.
        foreach (var expired in state.ExplicitDeletions.Where(pair => now - pair.Value > DeletionRetention).Select(pair => pair.Key).ToArray())
            state.ExplicitDeletions.Remove(expired);
        cancellationToken.ThrowIfCancellationRequested();
        var (merged, applied, waiting) = Merge(package, records, folder, outbox, transportDeviceId, state, now, audio);
        PublishAudio(package, outbox, state, merged ?? records, audio, id => !folder.HeldDeletions.Contains(id));
        if (merged is null && !ReferenceEquals(records, known)) merged = records;
        // What waits is read again on the next pass. Transcripts are not marked: this version does not take them over.
        state.AppliedOperationIds.UnionWith(folder.Operations.Where(operation => operation.HistoryComponent != "transcript" && !waiting.Contains(operation.OperationId))
            .Select(operation => operation.OperationId));
        state.LastSyncAt = now;
        return new HistorySyncResult(merged, outbox.Written, applied) { Published = published };
    }

    // Publishing --------------------------------------------------------------------------------

    /// <summary>
    /// Dates a text edited here after the deletions of its entry this PC knows, or the edit would lose against one from a
    /// clock that runs ahead. An unknown deletion is not outbid: it can have been made while this PC was off.
    /// </summary>
    private static IReadOnlyList<TranscriptionRecord> DateAfterKnownChanges(IReadOnlyList<TranscriptionRecord> records, FolderContents folder, HistorySyncState state)
    {
        TranscriptionRecord[]? dated = null;
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            // Unknown entries are new, and unchanged ones keep their date.
            if (record.ContentUpdatedAt is not { } editedAt || !state.ExportedVersions.TryGetValue(ItemId(SyncId(record)) + "#content", out var exported)
                || exported == Version(editedAt)) continue;
            var deletion = folder.KnownDeletion(SyncId(record));
            // An earlier pass can have sent the edit and ended before it was saved here with its new date.
            var sent = folder.NewestOwnText(SyncId(record));
            if ((sent?.UpdatedAt > deletion?.UpdatedAt ? sent : deletion ?? sent) is not { } newest || TextDate(record) > newest.UpdatedAt) continue;
            var isSent = newest.HistoryContent is { } content && SpokenText(content) == record.RawText && ShownText(content) == record.FinalText;
            dated ??= [.. records];
            dated[i] = record with { ContentUpdatedAt = isSent ? newest.UpdatedAt : newest.UpdatedAt.AddMilliseconds(1) };
        }
        return dated ?? records;
    }

    private static void Publish(FolderContents folder, Outbox outbox, HistorySyncState state, IReadOnlyList<TranscriptionRecord> records, DateTime now)
    {
        foreach (var record in records.OrderBy(record => record.Id, StringComparer.Ordinal))
        {
            // Entries without their text wait for it and send nothing.
            if (AwaitsText(record)) continue;
            var id = SyncId(record);
            var content = Content(record, id, state.HistoryDeviceId);
            // An edit here changes only the text, so what this version does not know about the entry still applies.
            if (folder.Text(id)?.OtherFields is { } fields) content = WithoutUnusableDate(content with { OtherFields = fields }, now);
            outbox.Send(id, content);
            // The originating device owns the Inbox state of its entries until someone here changes it.
            var local = record.OriginDeviceId is null || record.OriginDeviceId == state.HistoryDeviceId;
            if (!local && record.InboxUpdatedAt is null) continue;
            outbox.Send(id, Inbox(record, id));
        }
        if (state.ExplicitDeletions.Count == 0) return;
        var present = records.Select(SyncId).ToHashSet();
        foreach (var (uuid, deletedAt) in state.ExplicitDeletions.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            if (Guid.TryParse(uuid, out var id)) outbox.SendDeletion(id, deletedAt, isGone: !present.Contains(id));
    }

    private static void PublishAudio(string package, Outbox outbox, HistorySyncState state, IReadOnlyList<TranscriptionRecord> records,
        HistorySyncAudioAccess? audio, Func<Guid, bool> includes)
    {
        if (audio is null) return;
        // Received audio is known to its folder already, so this sends it to a new folder only.
        foreach (var record in records.Where(record => record.AudioFileName is not null && !AwaitsText(record)
            && (Utc(record.Timestamp) >= Utc(audio.Since) || state.SharedAudio.Contains(SyncId(record).ToString()))))
        {
            var id = SyncId(record);
            if (state.ExportedVersions.ContainsKey(ItemId(id) + "#audio") || !includes(id)) continue;
            if (PublishAsset(package, id, record, audio) is { } payload) outbox.Send(id, payload);
        }
    }

    /// <summary>The date of the last deletion this PC sent for an entry, which later ones have to exceed.</summary>
    public static DateTime? LastDeletion(HistorySyncState state, Guid id) =>
        state.ExportedVersions.TryGetValue(ItemId(id) + "#delete", out var version) && CloudFolderSyncTime.TryParse(version, out var deletedAt) ? deletedAt : null;

    /// <summary>The content payload macOS expects for a local record.</summary>
    public static HistorySyncContent Content(TranscriptionRecord record, Guid id, string historyDeviceId) => new()
    {
        RecordId = id.ToString().ToUpperInvariant(),
        CreatedAt = Utc(record.Timestamp),
        UpdatedAt = Utc(record.ContentUpdatedAt ?? record.Timestamp),
        OriginDeviceId = record.OriginDeviceId ?? historyDeviceId,
        OriginPlatform = record.OriginPlatform ?? "Windows",
        // File transcriptions use the source macOS lists as Imported Files; dictation and recordings are Windows-specific.
        Source = record.OriginSource ?? record.SourceKind switch { "file" => "importedFile", "recording" => "recorder", _ => "windows" },
        ProcessingState = StateOf(record),
        RawTranscript = record.RawText,
        FinalText = record.FinalText,
        DurationSeconds = double.IsFinite(record.DurationSeconds) ? Math.Max(0, record.DurationSeconds) : 0,
        // macOS cannot read an entry without this field, so an unknown engine is sent as an empty name.
        EngineDisplayName = record.EngineUsed,
        ModelDisplayName = Blank(record.ModelUsed),
        AppDisplayName = Blank(record.AppName),
        DetectedLanguage = Blank(record.Language),
        ProcessingFailureMessage = record.Status == TranscriptionRecordStatus.Succeeded ? null : Blank(record.WorkflowFailureMessage)
    };

    /// <summary>The Inbox payload macOS expects for a local record; entries never in the Inbox report <c>none</c>.</summary>
    public static HistorySyncInbox Inbox(TranscriptionRecord record, Guid id) => new()
    {
        RecordId = id.ToString().ToUpperInvariant(),
        UpdatedAt = Utc(record.InboxUpdatedAt ?? record.Timestamp),
        State = record.InboxState ?? "none",
        Kind = record.InboxKind,
        CompletionPolicy = record.InboxCompletionPolicy ?? "explicit",
        CompletedAt = record.InboxCompletedAt is { } completed ? Utc(completed) : null,
        SafeAction = record.InboxSafeAction
    };

    // Copies local audio into the package once per content hash, then verifies the copy.
    private static HistorySyncAudio? PublishAsset(string package, Guid id, TranscriptionRecord record, HistorySyncAudioAccess audio)
    {
        try
        {
            if (audio.LocalPath(record) is not { } source) return null;
            var bytes = File.ReadAllBytes(source);
            var sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            var relative = $"assets/history/{Generation}/{id.ToString().ToLowerInvariant()}/{sha}.wav";
            CopyAsset(package, AssetPath(package, relative)!, bytes, sha, audio.Cancellation);
            var at = Utc(record.Timestamp);
            return new HistorySyncAudio
            {
                RecordId = id.ToString().ToUpperInvariant(), UpdatedAt = at, CreatedAt = at, RelativeAssetPath = relative, MediaType = "audio/wav",
                ByteCount = bytes.LongLength, Sha256 = sha, DurationSeconds = double.IsFinite(record.DurationSeconds) ? Math.Max(0, record.DurationSeconds) : null
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // The text still synchronizes; audio is retried on the next pass.
            System.Diagnostics.Trace.TraceWarning("History audio was not published: {0}", ex.Message);
            return null;
        }
    }

    private static void CopyAsset(string package, string destination, byte[] bytes, string sha, CancellationToken cancellationToken)
    {
        if (CloudFolderSyncFiles.HasLinkedFolder(package, destination)) throw new IOException("The audio folder in the sync folder is a link.");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        // Assets are named by their content hash, so when two devices publish the same recording at once either
        // flushed copy may win; the check below still verifies what ended up in the folder.
        if (!File.Exists(destination))
            CloudFolderSyncFiles.Write(destination, bytes, cancellationToken);
        if (!Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(destination))).Equals(sha, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The published audio does not match the local recording.");
    }

    // Puts a recording the folder lost back where its description says. A file the cloud provider only lists counts as there.
    private static void RestoreAsset(string package, TranscriptionRecord record, HistorySyncAudio described, HistorySyncAudioAccess audio)
    {
        if (AssetPath(package, described.RelativeAssetPath) is not { } destination || File.Exists(destination)) return;
        try
        {
            if (audio.LocalPath(record) is not { } source || new FileInfo(source) is not { Exists: true } file || file.Length != described.ByteCount) return;
            var bytes = File.ReadAllBytes(source);
            if (Convert.ToHexString(SHA256.HashData(bytes)).Equals(described.Sha256, StringComparison.OrdinalIgnoreCase))
                CopyAsset(package, destination, bytes, described.Sha256, audio.Cancellation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("History audio was not put back: {0}", ex.Message);
        }
    }

    // Resolves a package-relative asset path, refusing anything that could leave the package.
    private static string? AssetPath(string package, string relative)
    {
        if (!relative.StartsWith("assets/history/", StringComparison.Ordinal) || relative.Contains('\\') || relative.Contains(':')
            || relative.Split('/').Any(part => part is "" or "." or "..")) return null;
        var root = Path.GetFullPath(package) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(package, relative.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    // Reading and merging -------------------------------------------------------------------------

    private static List<HistorySyncOperation> ReadOperations(string operationsPath, CancellationToken cancellationToken, HistorySyncOperationCache? cache)
    {
        var operations = new List<HistorySyncOperation>();
        if (!Directory.Exists(operationsPath)) return operations;
        cache?.BeginPass(operationsPath);
        // Linked folders and files are not followed, and each device folder is read up to a fixed number of files.
        foreach (var device in CloudFolderSyncFiles.DeviceDirectories(operationsPath))
            foreach (var file in CloudFolderSyncFiles.OperationFiles(device))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Path.GetFileName(file).StartsWith('.')) continue;
                try
                {
                    // Operation files are write-once, so an unchanged size and time means an unchanged file.
                    var info = new FileInfo(file);
                    var stamp = (info.Length, info.LastWriteTimeUtc);
                    if (cache is not null && cache.TryGet(file, stamp, out var cached)) { if (cached is { } hit) operations.Add(hit); continue; }
                    // Dictionary and snippet operations share the folder; only History operations matter here.
                    // Oversized files are remembered as unusable, so they are not opened again while unchanged.
                    var text = CloudFolderSyncFiles.ReadSmallFile(file);
                    if (text is null) { cache?.Set(file, stamp, null); continue; }
                    var operation = text.Contains("\"history\"", StringComparison.Ordinal) ? JsonSerializer.Deserialize<HistorySyncOperation>(text, Json) : null;
                    if (operation is not null && !IsValid(operation)) operation = null;
                    cache?.Set(file, stamp, operation);
                    if (operation is not null) operations.Add(operation);
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or NotSupportedException)
                {
                    // Cloud providers can leave partial or placeholder files; skip them until they are complete.
                }
            }
        return operations;
    }

    /// <summary>Returns whether an operation is a well-formed History operation this version can apply.</summary>
    public static bool IsValid(HistorySyncOperation operation)
    {
        if (operation is not { SchemaVersion: 1, Collection: "history", HistoryGeneration: Generation } || string.IsNullOrWhiteSpace(operation.OperationId)
            || string.IsNullOrWhiteSpace(operation.DeviceId) || operation.UpdatedAt == default || RecordUuid(operation.ItemId) is not { } id) return false;
        return operation.Kind switch
        {
            "delete" => operation.DeletedAt is not null,
            "upsert" => operation.HistoryComponent switch
            {
                "content" => operation.HistoryContent is { } c && Same(c.RecordId, id),
                "inbox" => operation.HistoryInbox is { } i && Same(i.RecordId, id) && !string.IsNullOrWhiteSpace(i.State),
                "audio" => operation.HistoryAudio is { } a && Same(a.RecordId, id) && a.IsValid,
                // Only its date matters here: it says that the entry was edited.
                "transcript" => true,
                _ => false
            },
            _ => false
        };
    }

    private static bool IsPlausible(HistorySyncOperation operation, DateTime now) =>
        CloudFolderSyncFiles.IsPlausible(operation.UpdatedAt, now) && CloudFolderSyncFiles.IsPlausible(operation.DeletedAt, now) &&
        CloudFolderSyncFiles.IsPlausible(operation.HistoryContent?.UpdatedAt, now) &&
        CloudFolderSyncFiles.IsPlausible(operation.HistoryInbox?.UpdatedAt, now) &&
        CloudFolderSyncFiles.IsPlausible(operation.HistoryAudio?.UpdatedAt, now);

    private static (IReadOnlyList<TranscriptionRecord>? Records, int Applied, HashSet<string> Waiting) Merge(string package, IReadOnlyList<TranscriptionRecord> local,
        FolderContents folder, Outbox outbox, string transportDeviceId, HistorySyncState state, DateTime now, HistorySyncAudioAccess? audio)
    {
        var waiting = new HashSet<string>(StringComparer.Ordinal);
        var records = local.ToList();
        var byId = new Dictionary<Guid, int>();
        for (var i = 0; i < records.Count; i++) byId[SyncId(records[i])] = i;
        var applied = 0;
        var changed = false;
        var removed = new HashSet<Guid>();
        bool IsNew(HistorySyncOperation operation) => !state.AppliedOperationIds.Contains(operation.OperationId);
        bool IsForeign(HistorySyncOperation operation) => operation.DeviceId != transportDeviceId;
        // A date further ahead than any clock difference to allow for comes from a wrong clock and outranks nothing.
        DateTime Trusted(DateTime at) => ChangeDate.IsFarAhead(at, now) ? DateTime.MinValue : at;

        foreach (var (id, entry) in folder.Entries)
        {
            var index = byId.TryGetValue(id, out var found) ? found : -1;
            var current = index >= 0 ? records[index] : null;
            var isNewHere = false;
            // An entry from a backup keeps its old date, but was restored after every deletion handled here before.
            var isAlive = entry.Delete is not { } deletion || entry.IsEditedAfterDeletion
                || current is not null && !AwaitsText(current) && (!IsEmpty(current) && Trusted(TextDate(current)) > deletion.UpdatedAt
                    || current.RestoredAt is { } restoredAt && (Trusted(CloudFolderSyncTime.Round(Utc(restoredAt))) >= deletion.UpdatedAt
                        || !IsForeign(deletion) || !IsNew(deletion)));
            // A deletion made or handled here before removes nothing a second time: an entry that came back stays until
            // someone deletes it again.
            if (current is not null && !isAlive && (IsForeign(entry.Delete!) && IsNew(entry.Delete!) || AwaitsText(current)))
            {
                removed.Add(id);
                applied++;
                changed = true;
                continue;
            }

            if (entry.Content is { } content)
            {
                var hasText = !IsEmpty(content.HistoryContent!);
                if (current is null)
                {
                    // Only the text adds an entry, and not one that was cleaned up here.
                    if (IsForeign(content) && IsNew(content) && entry.Outlives(content))
                    {
                        current = ApplyContent(null, content.HistoryContent!, id);
                        isNewHere = true;
                    }
                }
                // Nothing replaces a text with an empty one, and an entry without a text takes even an older one.
                else if ((isAlive || entry.Outlives(content)) && (hasText && IsEmpty(current)
                    || (hasText || IsEmpty(current)) && Replaces(content, TextDate(current)) && !HasText(current, content)))
                    current = ApplyContent(current, content.HistoryContent!, id);
                if (current is not null && (index < 0 || !ReferenceEquals(current, records[index])))
                    Received("#content", Version(content.UpdatedAt));
            }
            if (current is null)
            {
                // The folder delivers files in any order. The other parts wait for the text.
                foreach (var part in new[] { entry.Inbox, entry.Audio })
                    if (part is not null) waiting.Add(part.OperationId);
                continue;
            }

            // Older parts come first, or an outdated part here would get the later date below. A new entry takes only what
            // outlives the deletion; whoever edited it still has the rest.
            bool Counts(HistorySyncOperation part) => entry.Outlives(part) || isAlive && !isNewHere;
            // An Inbox state that never changed here always yields to the device that set one, even when macOS stamps it
            // with the creation time.
            if (entry.Inbox is { } inbox && Counts(inbox) && (current.InboxUpdatedAt is not { } inboxAt
                || Replaces(inbox, CloudFolderSyncTime.Round(Utc(inboxAt))) && !(inbox.UpdatedAt == CloudFolderSyncTime.Round(Utc(inboxAt)) && SameInbox(Inbox(current, id), inbox.HistoryInbox!))))
            {
                current = ApplyInbox(current, inbox.HistoryInbox!);
                Received("#inbox", Version(inbox.UpdatedAt));
            }
            // As on macOS, audio of entries created before audio sync was turned on stays on its device.
            // Audio received before that is gone here is fetched again, for example after versions up to 1.3.1 lost it. A
            // recording made here is not, as on macOS.
            var wantsAudio = audio is not null && entry.Audio is { HistoryAudio: { } described }
                && (current.AudioFileName is null ? isNewHere || IsNew(entry.Audio)
                    : current.OriginDeviceId is { } origin && origin != state.HistoryDeviceId && audio.IsMissing(current))
                && Utc(described.CreatedAt) >= Utc(audio.Since).AddMinutes(-5);
            if (wantsAudio && Counts(entry.Audio!) && ReceiveAudio(package, entry.Audio!.HistoryAudio!, audio!) is { } name)
            {
                current = current with { AudioFileName = name };
                Received("#audio", AudioVersion(entry.Audio.HistoryAudio!));
            }
            // An entry that was just added sends nothing yet. If this pass ended before it is saved, the next one would take
            // the files for proof that this PC had the entry, and not add it.
            if (isAlive && !isNewHere && Raise(package, id, current, entry, outbox, state, audio, now) is var raised && !ReferenceEquals(raised, records[index]))
            {
                records[index] = raised;
                changed = true;
            }
            // Only here, where a deletion that just arrived has taken its entry already.
            if (isAlive && audio is not null && current.AudioFileName is not null && entry.Audio is { HistoryAudio: { } shared }
                && !folder.HeldDeletions.Contains(id))
                RestoreAsset(package, current, shared, audio);
            // Not downloaded yet, or not for this PC: keep it for a later pass, also when this PC just described it again.
            if (wantsAudio && current.AudioFileName is null)
            {
                waiting.Add(entry.Audio!.OperationId);
                state.AppliedOperationIds.Remove(entry.Audio.OperationId);
            }

            bool Replaces(HistorySyncOperation operation, DateTime at)
            {
                at = Trusted(at);
                // What was changed here is in the folder by now, so with equal dates the folder's winner counts on every device.
                if (operation.UpdatedAt == at) return IsForeign(operation) && IsNew(operation);
                // A change that lost against the deletion was only marked as read, and counts once the entry is back. A backup
                // can be older than any change handled here before.
                return operation.UpdatedAt > at && (IsNew(operation) || current!.RestoredAt is not null
                    || IsForeign(operation) && entry.Delete is { } deleted && at <= deleted.UpdatedAt);
            }

            // What was just received is already current everywhere; do not publish it back.
            void Received(string part, string version)
            {
                if (index >= 0) records[index] = current!;
                else { records.Add(current!); index = records.Count - 1; byId[id] = index; }
                state.ExportedVersions[ItemId(id) + part] = version;
                applied++;
                changed = true;
            }
        }
        if (removed.Count > 0) records.RemoveAll(record => removed.Contains(SyncId(record)));
        return (changed ? records.OrderByDescending(record => record.Timestamp).ToList() : null, applied, waiting);
    }

    /// <summary>
    /// Sends the parts of an entry again that are not newer than its deletion, because the entry was edited afterwards.
    /// They would lose against the deletion on every device that applied it. A text older than an empty one is sent again
    /// too, because earlier versions show the empty one. All devices use the same date right after the deletion or the
    /// empty text, so a change made later still wins.
    /// </summary>
    private static TranscriptionRecord Raise(string package, Guid id, TranscriptionRecord record, FolderEntry entry,
        Outbox outbox, HistorySyncState state, HistorySyncAudioAccess? audio, DateTime now)
    {
        if (entry.Delete is null && entry.EmptyAt is null || AwaitsText(record) || IsEmpty(record)) return record;
        var textAt = TextDate(record);
        var raisedAt = entry.Delete is { } deleted && deleted.UpdatedAt >= textAt ? deleted.UpdatedAt.AddMilliseconds(1) : textAt;
        // Not with a text that is itself outdated.
        if (entry.EmptyAt is { } emptyAt && emptyAt >= raisedAt && !(entry.Content is { } newest && newest.UpdatedAt >= textAt
                && !IsEmpty(newest.HistoryContent!) && !HasText(record, newest)))
            raisedAt = emptyAt.AddMilliseconds(1);
        if (raisedAt > textAt)
        {
            // The file in the folder can hold fields this version does not know.
            var content = entry.Content is { } sent && HasText(record, sent) ? WithoutUnusableDate(sent.HistoryContent!, now) : Content(record, id, state.HistoryDeviceId);
            outbox.Send(id, content with { UpdatedAt = raisedAt });
            record = record with { ContentUpdatedAt = raisedAt };
        }
        if (entry.Delete is not { } deletion) return record;
        var at = deletion.UpdatedAt.AddMilliseconds(1);
        // Without a state there is nothing to send, and it could win against a real one.
        if (record.InboxState is not null && record.InboxUpdatedAt is { } inboxAt && CloudFolderSyncTime.Round(Utc(inboxAt)) < at)
        {
            record = record with { InboxUpdatedAt = at };
            outbox.Send(id, Inbox(record, id));
        }
        if (!(entry.Audio?.UpdatedAt >= at) && !WasSent(ItemId(id) + "#audio") && Describe() is { } payload)
            outbox.Send(id, payload with { UpdatedAt = at });
        return record;

        // The recording is copied again when the folder lost it. If its file cannot be read now, only the audio waits for the
        // next pass, because the description would name a file that is not in the folder. Without a recording here, the
        // description still has to reach the devices that have it.
        HistorySyncAudio? Describe()
        {
            var described = entry.Audio?.HistoryAudio;
            var isInFolder = described is not null && AssetPath(package, described.RelativeAssetPath) is { } path
                && new FileInfo(path) is { Exists: true } file && file.Length == described.ByteCount;
            var canCopy = audio is not null && record.AudioFileName is not null && (described is not null || Utc(record.Timestamp) >= Utc(audio.Since));
            return !isInFolder && canCopy ? PublishAsset(package, id, record, audio!) : described;
        }

        bool WasSent(string key) => state.ExportedVersions.TryGetValue(key, out var version) && version.IndexOf('@') is var date and >= 0
            && string.CompareOrdinal(version[(date + 1)..], Version(at)) >= 0;
    }

    // Macs hold back a whole file while any date in it is too far ahead, and skip it if they cannot read the date. The new
    // text would not reach them, so this date, which Windows does not use, is only passed on if it can be right.
    private static HistorySyncContent WithoutUnusableDate(HistorySyncContent content, DateTime now)
    {
        const string name = "alignmentResetAt";
        if (content.OtherFields is not { } fields || !fields.TryGetValue(name, out var value)) return content;
        try { if (value.Deserialize<DateTime?>(CloudFolderSyncJson.Options) is not { } at || !ChangeDate.IsFarAhead(at, now)) return content; }
        catch (JsonException) { }
        return content with { OtherFields = fields.Where(field => field.Key != name).ToDictionary() };
    }

    // Installs remote audio only once the file is complete and matches its size and hash.
    private static string? ReceiveAudio(string package, HistorySyncAudio payload, HistorySyncAudioAccess audio)
    {
        if (AssetPath(package, payload.RelativeAssetPath) is not { } path || CloudFolderSyncFiles.HasLinkedFolder(package, path)) return null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != payload.ByteCount || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            return audio.Import(path, payload.Sha256, payload.ByteCount);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Trace.TraceWarning("History audio was not received yet: {0}", ex.Message);
            return null;
        }
    }

    // When the text last changed, as the folder shows it.
    private static DateTime TextDate(TranscriptionRecord record) => CloudFolderSyncTime.Round(Utc(record.ContentUpdatedAt ?? record.Timestamp));

    private static bool HasText(TranscriptionRecord record, HistorySyncOperation file) =>
        file.UpdatedAt == TextDate(record) && SpokenText(file.HistoryContent!) == record.RawText && ShownText(file.HistoryContent!) == record.FinalText;

    // Earlier versions added an empty entry for an Inbox state that arrived before its text, or took over the empty text
    // of an entry whose text was still on its way.
    private static bool AwaitsText(TranscriptionRecord record) =>
        record.ContentUpdatedAt == DateTime.UnixEpoch || IsEmpty(record) && !IsFailedRecording(StateOf(record), record.EngineUsed);

    private static string StateOf(TranscriptionRecord record) =>
        record.ProcessingState ?? (record.Status == TranscriptionRecordStatus.Succeeded ? "ready" : "failed");

    // An entry here keeps the shown text only.
    private static bool IsEmpty(TranscriptionRecord record) => record.RawText.Length == 0 && record.FinalText.Length == 0;
    private static bool IsEmpty(HistorySyncContent content) => SpokenText(content).Length == 0 && ShownText(content).Length == 0;

    // The same on all platforms: without a text, only a recording that could not be transcribed is an entry. Everything
    // else is still being processed, or keeps the place of a text that has not arrived ("remote").
    private static bool IsFailedRecording(string? processingState, string? engine) => processingState == "failed" && engine != "remote";

    private static bool Prefers(HistorySyncOperation candidate, HistorySyncOperation existing)
    {
        if (candidate.HistoryContent is { } text && existing.HistoryContent is { } other && IsEmpty(text) != IsEmpty(other)) return IsEmpty(other);
        if (candidate.UpdatedAt != existing.UpdatedAt) return candidate.UpdatedAt > existing.UpdatedAt;
        var device = string.CompareOrdinal(candidate.DeviceId, existing.DeviceId);
        return device != 0 ? device > 0 : string.CompareOrdinal(candidate.OperationId, existing.OperationId) > 0;
    }

    private static TranscriptionRecord ApplyContent(TranscriptionRecord? current, HistorySyncContent content, Guid id)
    {
        var failed = content.ProcessingState == "failed";
        var baseRecord = current ?? new TranscriptionRecord
        {
            Id = id.ToString(), Timestamp = Utc(content.CreatedAt), CreatedAt = Utc(content.CreatedAt), RawText = "", FinalText = ""
        };
        return baseRecord with
        {
            Timestamp = Utc(content.CreatedAt),
            CreatedAt = AwaitsText(baseRecord) ? Utc(content.CreatedAt) : baseRecord.CreatedAt,
            RawText = SpokenText(content),
            FinalText = ShownText(content),
            DurationSeconds = double.IsFinite(content.DurationSeconds) ? Math.Max(0, content.DurationSeconds) : 0,
            // Without a name the entry must not look like the place of a text that has not arrived.
            EngineUsed = content.EngineDisplayName ?? "",
            ModelUsed = content.ModelDisplayName,
            AppName = content.AppDisplayName,
            Language = content.DetectedLanguage,
            OriginDeviceId = content.OriginDeviceId,
            OriginPlatform = content.OriginPlatform,
            OriginSource = content.Source,
            ProcessingState = content.ProcessingState,
            Status = failed ? TranscriptionRecordStatus.WorkflowPostProcessingFailed : TranscriptionRecordStatus.Succeeded,
            WorkflowFailureMessage = failed ? content.ProcessingFailureMessage ?? "Processing failed on the originating device." : null,
            ContentUpdatedAt = Utc(content.UpdatedAt),
            SourceKind = current?.SourceKind
        };
    }

    private static TranscriptionRecord ApplyInbox(TranscriptionRecord current, HistorySyncInbox inbox) => current with
    {
        InboxState = inbox.State is "none" ? null : inbox.State,
        InboxKind = inbox.Kind,
        InboxCompletionPolicy = inbox.CompletionPolicy,
        InboxCompletedAt = inbox.CompletedAt is { } completed ? Utc(completed) : null,
        InboxSafeAction = inbox.SafeAction,
        InboxUpdatedAt = Utc(inbox.UpdatedAt)
    };

    // Devices -------------------------------------------------------------------------------------

    private static void WriteDevice(string package, string transportId, string historyId, string name, string appVersion, DateTime now, CancellationToken cancellationToken) =>
        WriteJson(new HistorySyncDeviceRecord(transportId, historyId, "Windows", appVersion, now, name),
            Path.Combine(package, "devices", Segment(transportId) + ".json"), cancellationToken);

    private static void ReadDevices(string package, HistorySyncState state)
    {
        var devices = new DirectoryInfo(Path.Join(package, "devices"));
        if (!devices.Exists || CloudFolderSyncFiles.IsLink(devices)) return;
        foreach (var file in devices.EnumerateFiles("*.json").Select(file => file.FullName))
        {
            try
            {
                if (CloudFolderSyncFiles.ReadSmallFile(file) is not { } text
                    || JsonSerializer.Deserialize<HistorySyncDeviceRecord>(text, Json) is not { } device
                    || string.IsNullOrWhiteSpace(device.DeviceId) || string.IsNullOrWhiteSpace(device.Platform)) continue;
                var key = string.IsNullOrWhiteSpace(device.HistoryOriginDeviceId) ? "transport:" + device.DeviceId : device.HistoryOriginDeviceId.Trim();
                state.Devices[key] = new HistorySyncDevice(string.IsNullOrWhiteSpace(device.Name) ? null : device.Name.Trim(), device.Platform);
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        }
    }

    // Helpers -------------------------------------------------------------------------------------

    private static Guid? RecordUuid(string itemId) =>
        itemId.StartsWith("history:", StringComparison.Ordinal) && Guid.TryParse(itemId["history:".Length..], out var id) ? id : null;
    private static bool Same(string? recordId, Guid id) => Guid.TryParse(recordId, out var parsed) && parsed == id;
    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };
    // Only compared on this device. It truncates as earlier versions did, so an update publishes nothing again.
    private static string Version(DateTime value) => Utc(value).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string Segment(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or ".." || value.Any(character => char.IsControl(character) || "\\/<>:\"|?*".Contains(character)))
            throw new ArgumentException("Expected a relative file name segment.", nameof(value));
        return value;
    }

    // Two writers of one device file must not share a temporary name on a shared folder, and the flushed move
    // shows readers a whole file. macOS skips hidden files and reads only .json, so it never sees the temporary file.
    private static void WriteJson<T>(T value, string path, CancellationToken cancellationToken) =>
        CloudFolderSyncFiles.Write(path, JsonSerializer.Serialize(value, Json), cancellationToken);
}

/// <summary>A History operation file, compatible with macOS.</summary>
public sealed record HistorySyncOperation
{
    /// <summary>Always 1.</summary>
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; init; } = 1;
    /// <summary>A unique operation id (an uppercase UUID).</summary>
    [JsonPropertyName("operationId")] public string OperationId { get; init; } = "";
    /// <summary>The transport device id of the writer.</summary>
    [JsonPropertyName("deviceId")] public string DeviceId { get; init; } = "";
    /// <summary>Always <c>history</c>.</summary>
    [JsonPropertyName("collection")] public string Collection { get; init; } = "history";
    /// <summary><c>history:&lt;uuid&gt;</c>.</summary>
    [JsonPropertyName("itemId")] public string ItemId { get; init; } = "";
    /// <summary><c>upsert</c> or <c>delete</c>.</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "upsert";
    /// <summary>The component's change time; for deletes the deletion time.</summary>
    [JsonPropertyName("updatedAt")] public DateTime UpdatedAt { get; init; }
    /// <summary>The deletion time of a delete.</summary>
    [JsonPropertyName("deletedAt")] public DateTime? DeletedAt { get; init; }
    /// <summary>Always 1.</summary>
    [JsonPropertyName("historyPayloadVersion")] public int? HistoryPayloadVersion { get; init; }
    /// <summary>Always <see cref="HistoryFolderSync.Generation"/>.</summary>
    [JsonPropertyName("historyGeneration")] public string? HistoryGeneration { get; init; }
    /// <summary><c>content</c>, <c>inbox</c> or <c>audio</c> for upserts; <c>transcript</c> is only read for its date.</summary>
    [JsonPropertyName("historyComponent")] public string? HistoryComponent { get; init; }
    /// <summary>The content payload.</summary>
    [JsonPropertyName("historyContent")] public HistorySyncContent? HistoryContent { get; init; }
    /// <summary>The Inbox payload.</summary>
    [JsonPropertyName("historyInbox")] public HistorySyncInbox? HistoryInbox { get; init; }
    /// <summary>The audio payload.</summary>
    [JsonPropertyName("historyAudio")] public HistorySyncAudio? HistoryAudio { get; init; }
}

/// <summary>History text and metadata, compatible with macOS.</summary>
public sealed record HistorySyncContent
{
    /// <summary>The History UUID.</summary>
    [JsonPropertyName("recordID")] public string RecordId { get; init; } = "";
    /// <summary>When the entry was created.</summary>
    [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; init; }
    /// <summary>When the content last changed.</summary>
    [JsonPropertyName("updatedAt")] public DateTime UpdatedAt { get; init; }
    /// <summary>The History origin device identity.</summary>
    [JsonPropertyName("originDeviceID")] public string OriginDeviceId { get; init; } = "";
    /// <summary>The origin platform.</summary>
    [JsonPropertyName("originPlatform")] public string OriginPlatform { get; init; } = "";
    /// <summary>The capture source, such as mac or iPhone.</summary>
    [JsonPropertyName("source")] public string Source { get; init; } = "other";
    /// <summary>importing, transcribing, ready or failed.</summary>
    [JsonPropertyName("processingState")] public string ProcessingState { get; init; } = "ready";
    /// <summary>The spoken text.</summary>
    [JsonPropertyName("rawTranscript")] public string? RawTranscript { get; init; }
    /// <summary>The final text.</summary>
    [JsonPropertyName("finalText")] public string? FinalText { get; init; }
    /// <summary>A rendered document, when the originating workflow produced one.</summary>
    [JsonPropertyName("renderedDocument")] public string? RenderedDocument { get; init; }
    /// <summary>A structured document from macOS, kept as received.</summary>
    [JsonPropertyName("structuredDocument")] public JsonElement? StructuredDocument { get; init; }
    /// <summary>The recording length.</summary>
    [JsonPropertyName("durationSeconds")] public double DurationSeconds { get; init; }
    /// <summary>The app the text was dictated into.</summary>
    [JsonPropertyName("appDisplayName")] public string? AppDisplayName { get; init; }
    /// <summary>The detected language.</summary>
    [JsonPropertyName("detectedLanguage")] public string? DetectedLanguage { get; init; }
    /// <summary>The transcription engine.</summary>
    [JsonPropertyName("engineDisplayName")] public string? EngineDisplayName { get; init; }
    /// <summary>The transcription model.</summary>
    [JsonPropertyName("modelDisplayName")] public string? ModelDisplayName { get; init; }
    /// <summary>A failure category from the originating device.</summary>
    [JsonPropertyName("processingFailureCategory")] public string? ProcessingFailureCategory { get; init; }
    /// <summary>A failure message from the originating device.</summary>
    [JsonPropertyName("processingFailureMessage")] public string? ProcessingFailureMessage { get; init; }
    /// <summary>Fields of newer app versions, kept as received.</summary>
    [JsonExtensionData] public Dictionary<string, JsonElement>? OtherFields { get; init; }
}

/// <summary>History Inbox state, compatible with macOS.</summary>
public sealed record HistorySyncInbox
{
    /// <summary>The History UUID.</summary>
    [JsonPropertyName("recordID")] public string RecordId { get; init; } = "";
    /// <summary>When the Inbox state last changed.</summary>
    [JsonPropertyName("updatedAt")] public DateTime UpdatedAt { get; init; }
    /// <summary>none, open or completed.</summary>
    [JsonPropertyName("state")] public string State { get; init; } = "none";
    /// <summary>What kind of Inbox item this is, such as watchRecording.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    /// <summary>onOpen, explicit or afterAction.</summary>
    [JsonPropertyName("completionPolicy")] public string CompletionPolicy { get; init; } = "explicit";
    /// <summary>When the item was completed.</summary>
    [JsonPropertyName("completedAt")] public DateTime? CompletedAt { get; init; }
    /// <summary>A suggested action, kept as received.</summary>
    [JsonPropertyName("safeAction")] public JsonElement? SafeAction { get; init; }
}

/// <summary>A History audio asset description, compatible with macOS.</summary>
public sealed record HistorySyncAudio
{
    /// <summary>The History UUID.</summary>
    [JsonPropertyName("recordID")] public string RecordId { get; init; } = "";
    /// <summary>When the audio changed.</summary>
    [JsonPropertyName("updatedAt")] public DateTime UpdatedAt { get; init; }
    /// <summary>When the audio was created.</summary>
    [JsonPropertyName("createdAt")] public DateTime CreatedAt { get; init; }
    /// <summary>The package-relative path, <c>assets/history/&lt;generation&gt;/&lt;uuid&gt;/&lt;sha256&gt;.wav</c>.</summary>
    [JsonPropertyName("relativeAssetPath")] public string RelativeAssetPath { get; init; } = "";
    /// <summary>Always <c>audio/wav</c>.</summary>
    [JsonPropertyName("mediaType")] public string MediaType { get; init; } = "audio/wav";
    /// <summary>The file size.</summary>
    [JsonPropertyName("byteCount")] public long ByteCount { get; init; }
    /// <summary>The lowercase hex SHA-256 of the file.</summary>
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    /// <summary>The recording length.</summary>
    [JsonPropertyName("durationSeconds")] public double? DurationSeconds { get; init; }

    /// <summary>The same checks macOS applies before trusting a description.</summary>
    [JsonIgnore]
    public bool IsValid => ByteCount >= 0 && RelativeAssetPath.StartsWith("assets/history/", StringComparison.Ordinal)
        && !RelativeAssetPath.Split('/').Any(part => part is "" or "." or "..")
        && Sha256.Length == 64 && Sha256.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f')
        && (DurationSeconds is null || double.IsFinite(DurationSeconds.Value) && DurationSeconds >= 0);
}

/// <summary>A device file of the sync folder, including the fields macOS uses to name History devices.</summary>
public sealed record HistorySyncDeviceRecord(
    [property: JsonPropertyName("deviceId")] string DeviceId,
    [property: JsonPropertyName("historyOriginDeviceID")] string? HistoryOriginDeviceId,
    [property: JsonPropertyName("platform")] string Platform,
    [property: JsonPropertyName("appVersion")] string AppVersion,
    [property: JsonPropertyName("updatedAt")] DateTime UpdatedAt,
    [property: JsonPropertyName("name")] string? Name);
