using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSDK;

/// <summary>
/// Plugin that provides audio transcription capabilities via a cloud or local engine.
/// </summary>
public interface ITranscriptionEnginePlugin : ITypeWhisperPlugin
{
    /// <summary>Unique provider identifier (e.g. "openai", "groq").</summary>
    string ProviderId { get; }

    /// <summary>Maximum encoded WAV bytes accepted by this engine, including headers.</summary>
    int MaximumAudioUploadBytes => int.MaxValue;

    /// <summary>Human-readable provider name for the UI.</summary>
    string ProviderDisplayName { get; }

    /// <summary>Whether the provider is configured and ready (API key set, etc.).</summary>
    bool IsConfigured { get; }

    /// <summary>Available transcription models for this provider.</summary>
    IReadOnlyList<PluginModelInfo> TranscriptionModels { get; }

    /// <summary>Currently selected model ID, or null if none selected.</summary>
    string? SelectedModelId { get; }

    /// <summary>Whether this provider supports translation (audio to English).</summary>
    bool SupportsTranslation { get; }

    /// <summary>Selects a transcription model by ID.</summary>
    void SelectModel(string modelId);

    /// <summary>
    /// Selects a transcription model by ID without blocking the caller. Engines that persist the
    /// selection through asynchronous storage or wait for an asynchronous gate override this member
    /// as a public method; the default forwards to <see cref="SelectModel"/>, which stays the entry
    /// point for hosts that predate this member.
    /// </summary>
    Task SelectModelAsync(string modelId, CancellationToken ct)
    {
        SelectModel(modelId);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Opens the connection the next transcription uses, so that it does not wait for it. The host calls this when a
    /// dictation with this engine starts recording and its final text will come from a transcription request. It runs
    /// beside other calls to the plugin and must not send audio, text or the API key. Failures belong to the transcription.
    /// Engines override this member as a public method, so packages also load in hosts that predate it. Plugin API 1.4.2.
    /// </summary>
    Task PrepareConnectionAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Transcribes WAV audio data and returns the result.</summary>
    Task<PluginTranscriptionResult> TranscribeAsync(
        byte[] wavAudio, string? language, bool translate, string? prompt, CancellationToken ct);

    /// <summary>Whether the selected model consumes multiple ordered language hints through the WAV method.</summary>
    /// <remarks>
    /// The user can select any number of spoken languages. An engine that returns true gets all of them it lists in
    /// <see cref="SupportedLanguages"/>, in the user's order, through the methods that take language hints; an engine
    /// without a language list gets every selected language. False by default: the host then passes the first selected
    /// language as the only one. Read when the host refreshes the engine's capabilities, so it may differ per model.
    /// Local engines that take PCM samples opt in through
    /// <see cref="IPcmTranscriptionEnginePlugin.SupportsPcmLanguageHints"/> instead.
    /// </remarks>
    bool SupportsLanguageHints => false;

    /// <summary>Transcribes WAV audio with ordered language hints. A single selected language arrives through <see cref="TranscribeAsync"/>.</summary>
    Task<PluginTranscriptionResult> TranscribeWithLanguageHintsAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt, CancellationToken ct) =>
        TranscribeAsync(wavAudio, FirstLanguageHint(languageHints), translate, prompt, ct);

    /// <summary>Whether this engine supports downloading and managing local model files.</summary>
    bool SupportsModelDownload => false;

    /// <summary>Whether the given model's files are downloaded and ready to use.</summary>
    bool IsModelDownloaded(string modelId) => true;

    /// <summary>Downloads model files for the given model ID, reporting progress 0.0–1.0.</summary>
    Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>
    /// How many bytes a newer version of a downloaded model takes to download, or null when the installed files are the
    /// current ones. Reads only what is on this PC. The installed version has to stay usable, also offline, until the
    /// newer one is complete. The host offers the newer version and never downloads it on its own. Plugin API 1.4.4.
    /// </summary>
    /// <remarks>
    /// Engines override this member and the three below as public methods, so packages also load in hosts that predate them.
    /// </remarks>
    long? ModelUpdateBytes(string modelId) => null;

    /// <summary>What the newer version does better, as one English sentence that the host can translate, or null. Plugin API 1.4.4.</summary>
    string? ModelUpdateSummary(string modelId) => null;

    /// <summary>
    /// Downloads the newer version beside the installed one and verifies it. The host runs this beside other calls to the
    /// engine, such as transcriptions with the same model, so it neither waits for them nor holds them up, and it leaves
    /// the installed files alone. A cancellation or failure changes nothing for the user. Plugin API 1.4.4.
    /// </summary>
    Task DownloadModelUpdateAsync(string modelId, IProgress<double>? progress, CancellationToken ct) =>
        throw new NotSupportedException("This transcription engine has no newer versions of its models.");

    /// <summary>
    /// Takes a downloaded newer version into use: loads the model again if it is loaded, and deletes the files it replaces.
    /// The host calls this while the engine does nothing else. Plugin API 1.4.4.
    /// </summary>
    Task FinishModelUpdateAsync(string modelId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Whether this engine can remove downloaded files for an individual model.</summary>
    bool SupportsModelRemoval => false;

    /// <summary>Removes downloaded files for the given model ID.</summary>
    Task RemoveModelAsync(string modelId, CancellationToken ct) =>
        throw new NotSupportedException("This transcription engine does not support model removal.");

    /// <summary>Loads a downloaded model into memory, preparing it for transcription.</summary>
    Task LoadModelAsync(string modelId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Whether this engine supports real-time streaming transcription via <see cref="IStreamingSession"/>.</summary>
    bool SupportsStreaming => false;

    /// <summary>FinalizeAsync waits for all confirmed segments; interrupted streams fail instead of returning partial success.</summary>
    bool SupportsStreamingCompletion => false;

    /// <summary>Allows repeated local PCM snapshots during capture. Must not upload audio or mutate final results.</summary>
    bool SupportsLocalLivePreview => false;

    /// <summary>
    /// Whether the models are packs of languages that work together, instead of alternatives to choose from. The host then
    /// asks for the spoken languages, downloads the packs they need and shows the engine as one model. The engine uses every
    /// downloaded pack, whichever is selected, and selects one itself while a downloaded pack is there. Each model lists its
    /// languages in <see cref="PluginModelInfo.LanguageCodes"/>, and of two with the same language the first is preferred. Plugin API 1.4.3.
    /// </summary>
    bool ModelsAreLanguagePacks => false;

    /// <summary>
    /// Whether the host may pass active TypeWhisper dictionary terms through the transcription prompt.
    /// </summary>
    bool SupportsDictionaryTerms => false;

    /// <summary>
    /// Provider-specific limits applied by the host before dictionary terms are added to a prompt.
    /// </summary>
    DictionaryTermsBudget DictionaryTermsBudget => DictionaryTermsBudget.Default;

    /// <summary>Accepts versioned structured dictionary prompts and decodes them before calling the provider.
    /// Defaults to false so existing packages continue to receive plain comma-separated prompts.</summary>
    bool SupportsStructuredDictionaryTerms => false;

    /// <summary>
    /// Whether this engine can use real-time streaming for the supplied prompt.
    /// Defaults to <see cref="SupportsStreaming"/> for backward compatibility.
    /// Plugins that opt into <see cref="SupportsDictionaryTerms"/> must override this when
    /// their streaming transport cannot preserve prompt terms.
    /// </summary>
    bool SupportsStreamingForPrompt(string? prompt) => SupportsStreaming;

    /// <summary>
    /// Whether the host may stream a dictation whose prompt <see cref="SupportsStreamingForPrompt"/> rejects,
    /// only to show live preview text. The host then opens the stream without the prompt and transcribes the
    /// complete recording with the prompt for the final text, so prompt terms are never lost.
    /// Defaults to false; hosts that predate this member keep transcribing such dictations without preview.
    /// </summary>
    bool SupportsStreamingPreviewForPrompt(string? prompt) => false;

    /// <summary>
    /// Opens a real-time streaming session (e.g. WebSocket). The host feeds PCM16 audio via the session.
    /// Only called when <see cref="SupportsStreaming"/> is true.
    /// </summary>
    Task<IStreamingSession> StartStreamingAsync(string? language, CancellationToken ct)
        => throw new NotSupportedException();

    /// <summary>
    /// Opens a real-time streaming session with ordered language hints: none for automatic detection, one for an
    /// explicit language, several only for engines that opt into <see cref="SupportsLanguageHints"/>.
    /// </summary>
    Task<IStreamingSession> StartStreamingWithLanguageHintsAsync(
        IReadOnlyList<string> languageHints, CancellationToken ct) =>
        StartStreamingAsync(FirstLanguageHint(languageHints), ct);

    /// <summary>
    /// Opens a real-time streaming session with ordered language hints and provider-specific
    /// prompt context. The default implementation preserves compatibility with plugins whose
    /// streaming transport does not consume prompt context.
    /// </summary>
    Task<IStreamingSession> StartStreamingWithLanguageHintsAndPromptAsync(
        IReadOnlyList<string> languageHints,
        string? prompt,
        CancellationToken ct) =>
        StartStreamingWithLanguageHintsAsync(languageHints, ct);

    /// <summary>Unloads the currently loaded model from memory to free resources.</summary>
    Task UnloadModelAsync() => Task.CompletedTask;

    /// <summary>ISO language codes supported by this engine, or empty for all.</summary>
    IReadOnlyList<string> SupportedLanguages => [];

    /// <summary>Acceleration backends supported by this engine.</summary>
    IReadOnlyList<TranscriptionAccelerationBackend> SupportedAccelerationBackends =>
        [TranscriptionAccelerationBackend.Cpu];

    /// <summary>Preferred acceleration mode requested by the host.</summary>
    TranscriptionAccelerationPreference AccelerationPreference =>
        TranscriptionAccelerationPreference.Auto;

    /// <summary>Current acceleration backend and user-facing status.</summary>
    TranscriptionAccelerationStatus AccelerationStatus =>
        new(TranscriptionAccelerationBackend.Cpu, "Using CPU");

    /// <summary>Applies a host-selected acceleration preference.</summary>
    void SetAccelerationPreference(TranscriptionAccelerationPreference preference) { }

    /// <summary>
    /// Transcribes audio with streaming progress updates. Default delegates to <see cref="TranscribeAsync"/>.
    /// </summary>
    /// <param name="wavAudio">WAV audio data to transcribe.</param>
    /// <param name="language">Target language code, or null for auto-detect.</param>
    /// <param name="translate">Whether to translate the result to English.</param>
    /// <param name="prompt">Optional prompt/context hint for the engine.</param>
    /// <param name="onProgress">Callback invoked with partial transcription text. Return false to cancel.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<PluginTranscriptionResult> TranscribeStreamingAsync(
        byte[] wavAudio, string? language, bool translate, string? prompt,
        Func<string, bool> onProgress, CancellationToken ct)
        => TranscribeAsync(wavAudio, language, translate, prompt, ct);

    /// <summary>Transcribes audio with progress updates and ordered language hints.</summary>
    Task<PluginTranscriptionResult> TranscribeStreamingWithLanguageHintsAsync(
        byte[] wavAudio, IReadOnlyList<string> languageHints, bool translate, string? prompt,
        Func<string, bool> onProgress, CancellationToken ct) =>
        TranscribeStreamingAsync(wavAudio, FirstLanguageHint(languageHints), translate, prompt, onProgress, ct);

    private static string? FirstLanguageHint(IReadOnlyList<string> languageHints) =>
        languageHints.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();
}
