using Microsoft.UI.Xaml;

namespace TypeWhisper.ModuleKit;

/// <summary>
/// A speech-to-text engine that runs on this PC, added through <see cref="ModuleContributions.TranscriptionEngines"/>.
/// Since ModuleKit 1.3.
/// </summary>
/// <remarks>
/// <para>
/// The host lists it with the transcription engines of its plugins, so dictation, file transcription, the local HTTP
/// API and the managed settings use it like the engine of a local plugin. It counts as local: managed settings that
/// keep audio on the PC allow it. Its page in the Integrations settings shows <see cref="CreateSettingsContent"/>.
/// </para>
/// <para>
/// The host reads <see cref="DisplayName"/>, <see cref="Availability"/>, <see cref="Models"/> and
/// <see cref="SelectedModelId"/> when it registers the engine, each time <see cref="Changed"/> is raised, on the
/// thread that raised it, and after its own calls that change them, and keeps a copy for the rest. Raise
/// <see cref="Changed"/> whenever one of them changed. The
/// host calls the other members from any thread, one plugin operation at a time: it runs <see cref="TranscribeAsync"/>,
/// <see cref="PrepareAsync"/>, <see cref="DeleteModelAsync"/> and <see cref="Unload"/> one after another, together with
/// the operations of its plugins, and never inside a handler of <see cref="Changed"/>. <see cref="Prewarm"/> is the
/// exception: it runs outside that order and may overlap any of them.
/// </para>
/// <para>
/// Models download only where the user or the local HTTP API asks for it, and only while the managed settings allow
/// model downloads. Before a transcription the host loads a downloaded model that is not loaded, for example after it
/// released the model while it was not used; it never downloads one for a transcription.
/// </para>
/// </remarks>
public interface IModuleTranscriptionEngine
{
    /// <summary>
    /// A stable identifier; the host stores the choice of engine under it. ASCII letters, digits, dots, hyphens and
    /// underscores, at most 128 characters, and usable as a folder name.
    /// </summary>
    /// <remarks>
    /// The host leaves out an engine with another identifier, or with one an earlier engine already uses, and loads
    /// no plugin with the same identifier. Identifiers are compared ignoring case, because each engine keeps its files
    /// in a folder named after it.
    /// </remarks>
    string Id { get; }

    /// <summary>The engine's name in pickers and settings.</summary>
    string DisplayName { get; }

    /// <summary>
    /// One or two sentences on what the engine does, in the user's language: the host shows them in the Integrations
    /// list, at the head of the engine's page and in Discover. The host reads them once, when it registers the engine.
    /// Empty shows a generic line.
    /// </summary>
    string Description => "";

    /// <summary>
    /// Whether the engine can transcribe now. While it cannot and the user chose it, dictation uses another engine that
    /// runs on this PC, when one is ready, and returns to this one once it is available again.
    /// </summary>
    ModuleTranscriptionAvailability Availability { get; }

    /// <summary>The models the user can choose from, downloaded or not.</summary>
    IReadOnlyList<ModuleTranscriptionModel> Models { get; }

    /// <summary>The model transcriptions use, or null when none is chosen.</summary>
    string? SelectedModelId { get; }

    /// <summary>
    /// Makes a model of <see cref="Models"/> the selected one and keeps that choice across launches. Unloads a loaded
    /// model that differs. Ignores an identifier the engine does not offer.
    /// </summary>
    void SelectModel(string id);

    /// <summary>Raised after <see cref="DisplayName"/>, <see cref="Availability"/>, <see cref="Models"/> or <see cref="SelectedModelId"/> changed. It may be raised on any thread.</summary>
    event EventHandler? Changed;

    /// <summary>
    /// Downloads the model when its files are missing, then loads it, and completes once it is loaded. Reports both in
    /// the model's <see cref="ModuleTranscriptionModel.State"/>. A call for a model that is already being prepared
    /// shares that preparation.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    Task PrepareAsync(string modelId, CancellationToken cancellationToken);

    /// <summary>
    /// Frees the memory of the loaded model; its state is no longer <see cref="ModuleTranscriptionModelStateKind.Loaded"/>
    /// when this returns. The host calls it after the time without use the user chose, and when it turns the engine off.
    /// </summary>
    void Unload();

    /// <summary>Deletes the downloaded files of a model, after unloading it.</summary>
    Task DeleteModelAsync(string id, CancellationToken cancellationToken);

    /// <summary>A dictation started recording with this engine. A loaded model can get ready for the transcription that follows.</summary>
    /// <remarks>
    /// The host calls it on a worker thread without waiting for it, outside the order of the other operations, so it may
    /// run while a model loads, unloads or transcribes. Only start work that is safe at any time, and return quickly.
    /// </remarks>
    void Prewarm() { }

    /// <summary>Transcribes with the loaded model <see cref="ModuleTranscriptionRequest.ModelId"/>.</summary>
    /// <param name="request">The audio and what to transcribe it with.</param>
    /// <param name="progress">
    /// Call it as the work advances. When it returns false, stop and throw <see cref="OperationCanceledException"/>.
    /// </param>
    /// <param name="cancellationToken">When it is cancelled, stop and throw <see cref="OperationCanceledException"/>.</param>
    Task<ModuleTranscriptionResult> TranscribeAsync(ModuleTranscriptionRequest request,
        Func<ModuleTranscriptionProgress, bool> progress, CancellationToken cancellationToken);

    /// <summary>
    /// Creates the engine's settings each time its page shows, on the UI thread. They make up the page below the
    /// engine's name and why it is unavailable, so they describe the engine and offer its models to download, choose
    /// and delete. Null, or settings that throw, show the host's list of the models instead.
    /// </summary>
    UIElement? CreateSettingsContent() => null;

    /// <summary>
    /// Creates the engine's icon on the UI thread, each time the host shows the engine: in the Integrations list, at
    /// the head of its settings page and in the model pickers. The host sets its size, from 18 to 24 pixels, so return
    /// an element that scales, such as an <c>Image</c> with <c>Stretch.Uniform</c>. It is created again when the theme
    /// changes. Null, or an icon that throws, shows the host's generic icon.
    /// </summary>
    UIElement? CreateIcon() => null;
}

/// <summary>Whether a transcription engine can be used. Since ModuleKit 1.3.</summary>
public sealed record ModuleTranscriptionAvailability
{
    private ModuleTranscriptionAvailability(string? unavailableReason, bool needsPremium = false)
    {
        UnavailableReason = unavailableReason;
        NeedsPremium = needsPremium;
    }

    /// <summary>The engine can transcribe.</summary>
    public static ModuleTranscriptionAvailability Available { get; } = new((string?)null);

    /// <summary>The engine cannot transcribe now; the host shows <paramref name="reason"/> where it offers the engine.</summary>
    public static ModuleTranscriptionAvailability Unavailable(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(reason);
    }

    /// <summary>
    /// The engine would run on this PC and only Premium is missing. The host shows <paramref name="reason"/> where it
    /// offers the engine and also offers the engine in Discover, where it leads to Premium. Use
    /// <see cref="Unavailable"/> when anything else stands in the way, so the engine is not offered where it cannot run.
    /// </summary>
    public static ModuleTranscriptionAvailability PremiumRequired(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(reason, needsPremium: true);
    }

    /// <summary>Why the engine cannot transcribe, or null when it can.</summary>
    public string? UnavailableReason { get; }

    /// <summary>Whether only Premium is missing (<see cref="PremiumRequired"/>).</summary>
    public bool NeedsPremium { get; }

    /// <summary>Whether the engine can transcribe.</summary>
    public bool IsAvailable => UnavailableReason is null;
}

/// <summary>A model of a transcription engine. Since ModuleKit 1.3.</summary>
/// <param name="Id">A stable identifier, unique within the engine. The local HTTP API names the model by it.</param>
/// <param name="DisplayName">The model's name in pickers and settings.</param>
/// <param name="Languages">The languages the model transcribes, as ISO 639-1 codes such as "en".</param>
/// <param name="DetectsLanguage">
/// Whether the model recognizes the spoken language itself. Otherwise the host always passes one of
/// <paramref name="Languages"/>, picked from the user's settings.
/// </param>
/// <param name="State">Where the model's files and memory are.</param>
public sealed record ModuleTranscriptionModel(string Id, string DisplayName, IReadOnlyList<string> Languages, bool DetectsLanguage,
    ModuleTranscriptionModelState State)
{
    /// <summary>A short line next to the name, such as the download size.</summary>
    public string Detail { get; init; } = "";

    /// <summary>What the model does beyond plain text.</summary>
    public ModuleTranscriptionFeatures Features { get; init; }
}

/// <summary>What a transcription model does beyond plain text. Since ModuleKit 1.3.</summary>
[Flags]
public enum ModuleTranscriptionFeatures
{
    /// <summary>Plain text only.</summary>
    None = 0,
    /// <summary>Returns when each word was spoken (<see cref="ModuleTranscriptionResult.Words"/>).</summary>
    WordTimestamps = 1 << 0,
    /// <summary>Favors the terms of the user's dictionary (<see cref="ModuleTranscriptionRequest.Vocabulary"/>).</summary>
    Vocabulary = 1 << 1
}

/// <summary>The kinds of <see cref="ModuleTranscriptionModelState"/>. Since ModuleKit 1.3.</summary>
public enum ModuleTranscriptionModelStateKind
{
    /// <summary>The model's files are not on this PC.</summary>
    NotDownloaded,
    /// <summary>The model's files are being downloaded.</summary>
    Downloading,
    /// <summary>The model's files are on this PC; the model is not in memory.</summary>
    Downloaded,
    /// <summary>The model is being loaded into memory.</summary>
    Loading,
    /// <summary>The model is in memory and can transcribe.</summary>
    Loaded
}

/// <summary>Where a model's files and memory are. Since ModuleKit 1.3.</summary>
public sealed record ModuleTranscriptionModelState
{
    private ModuleTranscriptionModelState(ModuleTranscriptionModelStateKind kind, double? downloadFraction)
    {
        Kind = kind;
        DownloadFraction = downloadFraction;
    }

    /// <summary>The model's files are not on this PC.</summary>
    public static ModuleTranscriptionModelState NotDownloaded { get; } = new(ModuleTranscriptionModelStateKind.NotDownloaded, null);

    /// <summary>The model's files are on this PC; the model is not in memory.</summary>
    public static ModuleTranscriptionModelState Downloaded { get; } = new(ModuleTranscriptionModelStateKind.Downloaded, null);

    /// <summary>The model is being loaded into memory.</summary>
    public static ModuleTranscriptionModelState Loading { get; } = new(ModuleTranscriptionModelStateKind.Loading, null);

    /// <summary>The model is in memory and can transcribe.</summary>
    public static ModuleTranscriptionModelState Loaded { get; } = new(ModuleTranscriptionModelStateKind.Loaded, null);

    /// <summary>The model's files are being downloaded.</summary>
    /// <param name="fraction">From 0 to 1, or null while it is not known.</param>
    public static ModuleTranscriptionModelState Downloading(double? fraction)
    {
        if (fraction is { } value && !(value >= 0 && value <= 1))
            throw new ArgumentOutOfRangeException(nameof(fraction), "A download fraction is between 0 and 1.");
        return new(ModuleTranscriptionModelStateKind.Downloading, fraction);
    }

    /// <summary>Which state this is.</summary>
    public ModuleTranscriptionModelStateKind Kind { get; }

    /// <summary>How much of a download is done, from 0 to 1; null when it is not known or nothing downloads.</summary>
    public double? DownloadFraction { get; }

    /// <summary>Whether the model's files are on this PC: downloaded, loading or loaded.</summary>
    public bool IsDownloaded => Kind is ModuleTranscriptionModelStateKind.Downloaded or ModuleTranscriptionModelStateKind.Loading
        or ModuleTranscriptionModelStateKind.Loaded;
}

/// <summary>One transcription. Since ModuleKit 1.3.</summary>
/// <param name="ModelId">The model to transcribe with, one of the engine's loaded models.</param>
/// <param name="Samples">Mono audio at <see cref="SampleRate"/>, from -1 to 1.</param>
public sealed record ModuleTranscriptionRequest(string ModelId, float[] Samples)
{
    /// <summary>The sample rate of <see cref="Samples"/>.</summary>
    public const int SampleRate = 16_000;

    /// <summary>One of the model's languages, or null to let the model detect the language.</summary>
    public string? Language { get; init; }

    /// <summary>Terms from the user's dictionary to favor. Empty unless the model has <see cref="ModuleTranscriptionFeatures.Vocabulary"/>.</summary>
    public IReadOnlyList<string> Vocabulary { get; init; } = [];

    /// <summary>
    /// Whether the host uses <see cref="ModuleTranscriptionResult.Words"/>. False unless the model has
    /// <see cref="ModuleTranscriptionFeatures.WordTimestamps"/>.
    /// </summary>
    public bool WantsWordTimestamps { get; init; }

    /// <summary>The length of <see cref="Samples"/> in seconds.</summary>
    public double Duration => (double)Samples.Length / SampleRate;
}

/// <summary>How far a transcription got. Since ModuleKit 1.3.</summary>
/// <param name="ProcessedSeconds">The seconds of audio transcribed so far.</param>
/// <param name="TotalSeconds">The seconds of audio in the request.</param>
/// <param name="PreviewText">The text so far, which the host may show as a preview; null when there is none yet.</param>
public sealed record ModuleTranscriptionProgress(double ProcessedSeconds, double TotalSeconds, string? PreviewText = null);

/// <summary>What a transcription returns. Since ModuleKit 1.3.</summary>
/// <param name="Text">The transcribed text.</param>
public sealed record ModuleTranscriptionResult(string Text)
{
    /// <summary>The language the model heard, as an ISO 639-1 code, or null.</summary>
    public string? DetectedLanguage { get; init; }

    /// <summary>Parts of <see cref="Text"/> with their time in the audio. May be empty.</summary>
    public IReadOnlyList<ModuleTimedText> Segments { get; init; } = [];

    /// <summary>The words with their time in the audio. Empty unless the request asked for them.</summary>
    public IReadOnlyList<ModuleTimedText> Words { get; init; } = [];
}
