using System.Text.Json.Serialization;

namespace TypeWhisper.Core.Models;

/// <summary>
/// Describes whether a transcription record completed successfully.
/// </summary>
public enum TranscriptionRecordStatus
{
    /// <summary>
    /// The complete dictation pipeline succeeded.
    /// </summary>
    Succeeded = 0,
    /// <summary>
    /// Speech-to-text succeeded, but workflow post-processing failed.
    /// </summary>
    WorkflowPostProcessingFailed,
    /// <summary>A configured text processor failed; the preceding text remains available for review.</summary>
    TextProcessorFailed
}

/// <summary>
/// Represents transcription record data.
/// </summary>
public sealed record TranscriptionRecord
{
    /// <summary>
    /// Gets or sets the id value.
    /// </summary>
    public required string Id { get; init; }
    /// <summary>
    /// Gets or sets the UTC timestamp when the transcription was recorded.
    /// </summary>
    public required DateTime Timestamp { get; init; }
    /// <summary>
    /// Gets or sets the raw text value.
    /// </summary>
    public required string RawText { get; init; }
    /// <summary>
    /// Gets or sets the final text value.
    /// </summary>
    public required string FinalText { get; init; }
    /// <summary>
    /// Gets the explicitly recorded local source kind: dictation, recording, or file.
    /// Missing and unfamiliar values do not imply a source kind. This optional field
    /// does not define a cross-platform history synchronization contract.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceKind { get; init; }
    /// <summary>Optional processor identities, versions and sanitized execution statuses, saved only with History.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TextProcessorProvenance>? TextProcessors { get; init; }
    /// <summary>
    /// Gets or sets the app name value.
    /// </summary>
    public string? AppName { get; init; }
    /// <summary>
    /// Gets or sets the app process name value.
    /// </summary>
    public string? AppProcessName { get; init; }
    /// <summary>
    /// Gets or sets the app url value.
    /// </summary>
    public string? AppUrl { get; init; }
    /// <summary>
    /// Gets or sets the duration seconds value.
    /// </summary>
    public double DurationSeconds { get; init; }
    /// <summary>
    /// Gets or sets the language value.
    /// </summary>
    public string? Language { get; init; }
    /// <summary>
    /// Gets or sets the profile name value.
    /// </summary>
    public string? ProfileName { get; init; }
    /// <summary>
    /// Gets or sets the workflow id used for post-processing.
    /// </summary>
    public string? WorkflowId { get; init; }
    /// <summary>
    /// Gets or sets the record status.
    /// </summary>
    public TranscriptionRecordStatus Status { get; init; } = TranscriptionRecordStatus.Succeeded;
    /// <summary>
    /// Gets or sets the sanitized workflow failure message.
    /// </summary>
    public string? WorkflowFailureMessage { get; init; }
    /// <summary>
    /// Gets or sets the engine used value.
    /// </summary>
    public string EngineUsed { get; init; } = "whisper";
    /// <summary>
    /// Gets or sets the model used value.
    /// </summary>
    public string? ModelUsed { get; init; }
    /// <summary>
    /// Gets or sets the audio file name value.
    /// </summary>
    public string? AudioFileName { get; init; }
    /// <summary>
    /// Gets or sets the separate recovery audio file name.
    /// </summary>
    public string? RecoveryAudioFileName { get; init; }
    /// <summary>
    /// Gets or sets the transcription task that was used.
    /// </summary>
    public string? TranscriptionTaskUsed { get; init; }
    /// <summary>
    /// Gets or sets whether the configured transcription fallback was used.
    /// </summary>
    public bool UsedTranscriptionFallback { get; init; }
    /// <summary>
    /// Gets how many seconds speech-to-text took after the recording ended. Missing for older entries and entries
    /// from other devices. Saved only with local History.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? TranscriptionSeconds { get; init; }
    /// <summary>Gets the display name of the LLM provider a workflow used, if one ran.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LlmProvider { get; init; }
    /// <summary>Gets the display name of the LLM model a workflow used, if one ran.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LlmModel { get; init; }
    /// <summary>Gets how many seconds the workflow's LLM took, including retries; missing when it failed or did not run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? LlmSeconds { get; init; }
    /// <summary>
    /// Gets or sets the created at value.
    /// </summary>
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
    /// <summary>
    /// Gets the History Inbox state: <c>open</c> or <c>completed</c>. Missing means the entry was never in the
    /// Inbox; as on macOS, local dictations start outside it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InboxState { get; init; }
    /// <summary>Gets the UTC time an Inbox entry was marked complete.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? InboxCompletedAt { get; init; }
    /// <summary>Gets when the Inbox state last changed; missing means it never changed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? InboxUpdatedAt { get; init; }
    /// <summary>Gets the Inbox kind reported by another device, kept so it can be sent back unchanged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InboxKind { get; init; }
    /// <summary>Gets the Inbox completion policy reported by another device.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InboxCompletionPolicy { get; init; }
    /// <summary>Gets the suggested Inbox action reported by another device, as its original JSON.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? InboxSafeAction { get; init; }
    /// <summary>Gets when the transcript text or its metadata last changed; missing means at <see cref="Timestamp"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? ContentUpdatedAt { get; init; }
    /// <summary>
    /// Gets when this PC restored the entry from a backup. It keeps its old dates, so History sync needs this to tell it
    /// from an entry that was deleted elsewhere. Saved only with local History.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? RestoredAt { get; init; }
    /// <summary>Gets the history device identity of the device that created the entry; missing means this PC.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginDeviceId { get; init; }
    /// <summary>Gets the platform of the originating device, such as macOS or iOS.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginPlatform { get; init; }
    /// <summary>Gets the synchronized capture source of an entry from another device, such as mac or iPhone.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginSource { get; init; }
    /// <summary>Gets the synchronized processing state of an entry from another device: importing, transcribing, ready or failed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProcessingState { get; init; }

    /// <summary>
    /// Returns final text when available, otherwise the preserved raw text.
    /// </summary>
    [JsonIgnore]
    public string DisplayText => string.IsNullOrWhiteSpace(FinalText) ? RawText : FinalText;
    /// <summary>
    /// Returns the word count based on the displayed text.
    /// </summary>
    [JsonIgnore]
    public int WordCount => DisplayText.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    /// <summary>
    /// Returns the preview.
    /// </summary>
    [JsonIgnore]
    public string Preview => DisplayText.Length > 100
        ? string.Concat(DisplayText.AsSpan(0, 100), "...")
        : DisplayText;
}
