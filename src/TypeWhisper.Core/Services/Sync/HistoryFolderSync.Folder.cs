using System.Globalization;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services.Sync;

public static partial class HistoryFolderSync
{
    /// <summary>The winning file of each part of one entry, across all devices.</summary>
    private sealed class FolderEntry
    {
        public HistorySyncOperation? Content, Inbox, Audio, Transcript, Delete;

        /// <summary>The date of the newest text file without a text. Earlier versions show it instead of an older text.</summary>
        public DateTime? EmptyAt;

        public ref HistorySyncOperation? Part(HistorySyncOperation operation)
        {
            if (operation.Kind == "delete") return ref Delete;
            switch (operation.HistoryComponent)
            {
                case "content": return ref Content;
                case "inbox": return ref Inbox;
                case "audio": return ref Audio;
                default: return ref Transcript;
            }
        }

        /// <summary>Whether an edit made after the deletion is in the folder. Only text and transcript count as one.</summary>
        public bool IsEditedAfterDeletion => Outlives(Content) || Outlives(Transcript);

        /// <summary>Whether a part is in the folder and wins against the deletion, if there is one. Only a text can.</summary>
        public bool Outlives(HistorySyncOperation? part) =>
            part is not null && (Delete is null || !(part.HistoryContent is { } content && IsEmpty(content)) && !Prefers(Delete, part));
    }

    /// <summary>The History files of the sync folder, including those this pass writes.</summary>
    private sealed class FolderContents
    {
        private readonly string _ownDeviceId;
        private readonly DateTime _now;
        private readonly HistorySyncState _state;
        private readonly Lazy<HashSet<Guid>> _present;
        private readonly IReadOnlyList<HistorySyncOperation> _files;
        private readonly Dictionary<Guid, FolderEntry> _entries = [];
        private ILookup<(Guid, string?, DateTime), HistorySyncOperation>? _versions;
        private ILookup<Guid, HistorySyncOperation>? _deletions, _ownTexts;

        public FolderContents(string ownDeviceId, IReadOnlyList<HistorySyncOperation> files, HistorySyncState state, IReadOnlyList<TranscriptionRecord> records, DateTime now)
        {
            (_ownDeviceId, _files, _state, _now) = (ownDeviceId, files, state, now);
            _present = new(() => records.Where(record => !AwaitsText(record)).Select(SyncId).ToHashSet());
            foreach (var file in files) Add(file);
        }

        /// <summary>Entries whose deletion is in the folder, but dated ahead and not carried out here.</summary>
        public HashSet<Guid> HeldDeletions { get; } = [];

        /// <summary>Whether a deletion of the entry is in the folder, applied here or not.</summary>
        public bool HasDeletion(Guid id) => HeldDeletions.Contains(id) || _entries.TryGetValue(id, out var entry) && entry.Delete is not null;

        /// <summary>The text of an entry that counts in the folder.</summary>
        public HistorySyncContent? Text(Guid id) => _entries.TryGetValue(id, out var entry) ? entry.Content?.HistoryContent : null;

        /// <summary>The changes that count now.</summary>
        public List<HistorySyncOperation> Operations { get; } = [];
        public IEnumerable<KeyValuePair<Guid, FolderEntry>> Entries => _entries;

        public void Add(HistorySyncOperation operation)
        {
            // Changes dated implausibly far ahead would win every later conflict, and a deletion would remove the entry
            // everywhere. They are ignored, and not marked as read, until the local clock reaches them.
            if (!IsPlausible(operation, _now) && !IsCarriedOut(operation))
            {
                if (operation.Kind == "delete" && !ChangeDate.IsFarAhead(operation.UpdatedAt, _now)) HeldDeletions.Add(RecordUuid(operation.ItemId)!.Value);
                return;
            }
            Operations.Add(operation);
            // This only says that nobody used the Inbox for the entry on this PC, so it never outranks a real state.
            if (operation.HistoryInbox?.State == "none" && operation.DeviceId == _ownDeviceId) return;
            var id = RecordUuid(operation.ItemId)!.Value;
            if (!_entries.TryGetValue(id, out var entry)) _entries[id] = entry = new FolderEntry();
            if (operation.HistoryContent is { } content && IsEmpty(content))
            {
                if (entry.EmptyAt is not { } emptyAt || operation.UpdatedAt > emptyAt) entry.EmptyAt = operation.UpdatedAt;
                if (!IsFailedRecording(content.ProcessingState, content.EngineDisplayName)) return;
            }
            ref var winner = ref entry.Part(operation);
            if (winner is null || Prefers(operation, winner)) winner = operation;
        }

        /// <summary>
        /// Whether this PC made or applied a deletion dated ahead already, because its clock was ahead then. It counts at
        /// once, or an older change that arrives now would bring the entry back on this PC alone. If the entry was brought
        /// back here, the deletion waits for its date like any other.
        /// </summary>
        private bool IsCarriedOut(HistorySyncOperation operation) =>
            (IsKnownDeletion(operation) || IsSentEarlier(operation)) && !ChangeDate.IsFarAhead(operation.UpdatedAt, _now)
            && !_present.Value.Contains(RecordUuid(operation.ItemId)!.Value);

        // In a folder this PC returns to, its own earlier files come from another device id. This one is not sent again.
        private bool IsSentEarlier(HistorySyncOperation file) => file.Kind == "delete"
            && _state.ExplicitDeletions.TryGetValue(RecordUuid(file.ItemId)!.Value.ToString(), out var deletedAt)
            && CloudFolderSyncTime.Round(Utc(deletedAt)) == file.UpdatedAt;

        private bool IsKnownDeletion(HistorySyncOperation file) =>
            file.Kind == "delete" && (file.DeviceId == _ownDeviceId || _state.AppliedOperationIds.Contains(file.OperationId));

        /// <summary>
        /// The newest deletion of an entry that was made or handled here, even while its own date still holds it back.
        /// </summary>
        public HistorySyncOperation? KnownDeletion(Guid id)
        {
            _deletions ??= Trusted(IsKnownDeletion);
            return Newest(_deletions[id]);
        }

        /// <summary>The newest text of an entry this PC sent.</summary>
        public HistorySyncOperation? NewestOwnText(Guid id)
        {
            _ownTexts ??= Trusted(file => file.HistoryContent is not null && file.DeviceId == _ownDeviceId);
            return Newest(_ownTexts[id]);
        }

        private ILookup<Guid, HistorySyncOperation> Trusted(Func<HistorySyncOperation, bool> matches) =>
            _files.Where(file => matches(file) && !ChangeDate.IsFarAhead(file.UpdatedAt, _now)).ToLookup(file => RecordUuid(file.ItemId)!.Value);

        private static HistorySyncOperation? Newest(IEnumerable<HistorySyncOperation> files)
        {
            HistorySyncOperation? newest = null;
            foreach (var file in files)
                if (newest is null || Prefers(file, newest)) newest = file;
            return newest;
        }

        /// <summary>Whether a file with the same date already says the same, from this PC or from the device the change came from.</summary>
        public bool Holds(HistorySyncOperation operation)
        {
            _versions ??= _files.ToLookup(Version);
            return _versions[Version(operation)].Any(file => SaysTheSame(file, operation));
            static (Guid, string?, DateTime) Version(HistorySyncOperation file) =>
                (RecordUuid(file.ItemId)!.Value, file.Kind == "delete" ? "delete" : file.HistoryComponent, file.UpdatedAt);
        }
    }

    /// <summary>
    /// Writes this PC's operation files. A pass can end before its progress is saved, so a change that is in the folder
    /// already is only remembered, not written a second time.
    /// </summary>
    private sealed class Outbox(string directory, string deviceId, HistorySyncState state, FolderContents folder, DateTime now, CancellationToken cancellationToken)
    {
        private readonly string _prefix = new DateTimeOffset(now).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

        public int Written { get; private set; }

        public void Send(Guid id, HistorySyncContent content) =>
            Send(Upsert(id, "content", content.UpdatedAt) with { HistoryContent = content }, "#content", HistoryFolderSync.Version(content.UpdatedAt));

        public void Send(Guid id, HistorySyncInbox inbox) =>
            Send(Upsert(id, "inbox", inbox.UpdatedAt) with { HistoryInbox = inbox }, "#inbox", HistoryFolderSync.Version(inbox.UpdatedAt));

        public void Send(Guid id, HistorySyncAudio audio) =>
            Send(Upsert(id, "audio", audio.UpdatedAt) with { HistoryAudio = audio }, "#audio", AudioVersion(audio));

        public void SendDeletion(Guid id, DateTime deletedAt, bool isGone)
        {
            // Saving the state rounds this time; the version must be the same before and after.
            deletedAt = CloudFolderSyncTime.Round(Utc(deletedAt));
            if (LastDeletion(state, id) is { } last && last >= deletedAt && !ChangeDate.IsFarAhead(last, now)) return;
            // The entry can have come back after a deletion this PC knows, which this one has to exceed. One made here that
            // is not remembered comes from a pass that ended early.
            if (folder.KnownDeletion(id) is { } known)
                deletedAt = known.DeviceId == deviceId && known.UpdatedAt >= deletedAt ? known.UpdatedAt : ChangeDate.Next(deletedAt, known.UpdatedAt);
            // A pass that ended early can also have sent the text with a later date than the entry here shows.
            if (isGone && folder.NewestOwnText(id) is { } sent) deletedAt = ChangeDate.Next(deletedAt, sent.UpdatedAt);
            Send(New(id, deletedAt) with { Kind = "delete", DeletedAt = deletedAt }, "#delete", HistoryFolderSync.Version(deletedAt));
        }

        private void Send(HistorySyncOperation operation, string part, string version)
        {
            var key = operation.ItemId + part;
            if (state.ExportedVersions.TryGetValue(key, out var exported) && exported == version) return;
            if (!folder.Holds(operation))
            {
                WriteJson(operation, Path.Combine(directory, $"{_prefix}-{operation.OperationId}.json"), cancellationToken);
                folder.Add(operation);
                Written++;
            }
            state.ExportedVersions[key] = version;
        }

        private HistorySyncOperation Upsert(Guid id, string component, DateTime updatedAt) =>
            New(id, updatedAt) with { Kind = "upsert", HistoryComponent = component };

        // Dated as readers of the file see it.
        private HistorySyncOperation New(Guid id, DateTime updatedAt) => new()
        {
            OperationId = Guid.NewGuid().ToString().ToUpperInvariant(), DeviceId = deviceId, ItemId = ItemId(id),
            UpdatedAt = CloudFolderSyncTime.Round(Utc(updatedAt)), HistoryPayloadVersion = PayloadVersion, HistoryGeneration = Generation
        };
    }

    private static bool SaysTheSame(HistorySyncOperation first, HistorySyncOperation second) => first.Kind == second.Kind && (first, second) switch
    {
        ({ HistoryContent: { } a }, { HistoryContent: { } b }) => SpokenText(a) == SpokenText(b) && ShownText(a) == ShownText(b),
        ({ HistoryInbox: { } a }, { HistoryInbox: { } b }) => SameInbox(a, b),
        ({ HistoryAudio: { } a }, { HistoryAudio: { } b }) => a.Sha256 == b.Sha256,
        _ => first.Kind == "delete"
    };

    private static bool SameInbox(HistorySyncInbox a, HistorySyncInbox b) =>
        a.State == b.State && a.Kind == b.Kind && a.CompletionPolicy == b.CompletionPolicy
        && (a.CompletedAt, b.CompletedAt) switch
        {
            ({ } first, { } second) => CloudFolderSyncTime.Round(Utc(first)) == CloudFolderSyncTime.Round(Utc(second)),
            var (first, second) => first is null && second is null
        };

    // A rendered document is what macOS shows when present.
    private static string ShownText(HistorySyncContent content) =>
        !string.IsNullOrEmpty(content.RenderedDocument) ? content.RenderedDocument : content.FinalText ?? "";
    private static string SpokenText(HistorySyncContent content) => content.RawTranscript ?? "";

    // The remembered version of the audio: earlier versions kept only the hash.
    private static string AudioVersion(HistorySyncAudio audio) => audio.Sha256 + "@" + Version(audio.UpdatedAt);
}
