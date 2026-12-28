namespace TypeWhisper.ModuleKit;

/// <summary>
/// Knows who said what in transcribed recordings and files. The Recordings page shows it with the text of an entry, and
/// the option to tell speakers apart with the options for texts. Since ModuleKit 1.4.
/// </summary>
/// <remarks>
/// <para>The identifiers of texts are those of their History records, as <see cref="ModuleFileTranscription.RecordId"/> gives them.</para>
/// <para>The host calls the members on the UI thread, some of them each time it draws the page, so they return quickly. A
/// module that shows its option here contributes no <see cref="ModuleFileTranscriptionOption"/> for it.</para>
/// </remarks>
public interface IModuleSpeakerTexts
{
    /// <summary>
    /// A stable identifier; see <see cref="ModuleContributions"/>. The page leaves out a <see cref="ModuleRecordAction"/> of
    /// the same identifier, because it offers <see cref="Open"/> itself.
    /// </summary>
    string Id { get; }

    /// <summary>The option as it is now.</summary>
    ModuleSpeakerOption Option { get; }

    /// <summary>Turns the option on or off. Returns why that did not work, or null.</summary>
    string? SetOn(bool on);

    /// <summary>Shows how the user gets access, while <see cref="ModuleSpeakerOption.NeedsAccess"/>.</summary>
    void ShowAccess();

    /// <summary>
    /// Calls <paramref name="handler"/> with the identifier of a text when its speakers, its progress or its problem changed,
    /// and with null when <see cref="Option"/> changed, on any thread, until the result is disposed.
    /// </summary>
    IDisposable ObserveChanges(Action<string?> handler);

    /// <summary>What there is to say about the speakers of a text without reading them.</summary>
    ModuleSpeakerState StateOf(string recordId);

    /// <summary>Reads who said what, or returns null when nothing is known about it.</summary>
    Task<ModuleSpeakerText?> ReadAsync(string recordId, CancellationToken cancellationToken = default);

    /// <summary>Gives a speaker a name in this text only. An empty name takes it back.</summary>
    /// <param name="recordId">The text.</param>
    /// <param name="speakerId">A <see cref="ModuleSpeaker.Id"/> of it.</param>
    /// <param name="name">The name.</param>
    /// <returns>Whether it was saved.</returns>
    Task<bool> RenameAsync(string recordId, string speakerId, string name);

    /// <summary>
    /// Whether voices can be recognized again in later recordings. A plugin that describes voices on this PC is needed for it.
    /// </summary>
    bool CanKnowVoices { get; }

    /// <summary>
    /// The voices the user wants to be recognized, by name. They can be read and removed without access as well, because
    /// they are biometric data.
    /// </summary>
    IReadOnlyList<ModuleKnownVoice> Voices { get; }

    /// <summary>
    /// Names a speaker and remembers the voice, so that the name is suggested in later recordings. Downloads what is needed
    /// for it once. Another recording of somebody known makes the voice more certain.
    /// </summary>
    /// <param name="recordId">The text.</param>
    /// <param name="speakerId">A <see cref="ModuleSpeaker.Id"/> of it with <see cref="ModuleSpeaker.SpeaksEnough"/>.</param>
    /// <param name="name">The name; not empty.</param>
    /// <param name="audioFilePath">Its sound, or null when only the History record knows it.</param>
    /// <returns>Why the voice is not remembered, to show, or null. The name can be saved nevertheless.</returns>
    Task<string?> RememberVoiceAsync(string recordId, string speakerId, string name, string? audioFilePath = null);

    /// <summary>Says whether a <see cref="ModuleSpeaker.SuggestedName"/> is right. A wrong one is not suggested for this speaker again.</summary>
    /// <returns>Whether it was saved.</returns>
    Task<bool> AnswerSuggestionAsync(string recordId, string speakerId, bool isRight, string? audioFilePath = null);

    /// <summary>Changes the name that is suggested for a voice. Names in texts stay.</summary>
    /// <returns>Whether it was saved.</returns>
    Task<bool> RenameVoiceAsync(string voiceId, string name);

    /// <summary>Removes a voice, or all of them with null. Names in texts stay.</summary>
    /// <returns>Whether nothing is left of it.</returns>
    Task<bool> ForgetVoicesAsync(string? voiceId);

    /// <summary>Tells the speakers of a text apart, also when the option is off. What went wrong is in <see cref="ModuleSpeakerState.Problem"/>.</summary>
    /// <param name="recordId">The text.</param>
    /// <param name="audioFilePath">Its sound, or null when only the History record knows it.</param>
    Task DetectAsync(string recordId, string? audioFilePath = null);

    /// <summary>Stops telling the speakers of a text apart.</summary>
    void Cancel(string recordId);

    /// <summary>Opens the module's own view, where the speakers of a text can be corrected.</summary>
    void Open(string recordId);
}

/// <summary>The option to tell speakers apart.</summary>
/// <param name="IsOn">Whether the speakers of each new text are told apart.</param>
public sealed record ModuleSpeakerOption(bool IsOn)
{
    /// <summary>Whether the user needs access first. The option then stays off.</summary>
    public bool NeedsAccess { get; init; }

    /// <summary>Whether a plugin is missing that can tell speakers apart on this PC. The host then offers to get it.</summary>
    public bool NeedsPlugin { get; init; }

    /// <summary>What has to be downloaded once before the first text, such as <c>"~380 MB"</c>, or null.</summary>
    public string? DownloadSize { get; init; }

    /// <summary>Whether speakers are told apart for new texts.</summary>
    public bool IsActive => IsOn && !NeedsAccess && !NeedsPlugin;
}

/// <summary>What there is to say about the speakers of a text.</summary>
public sealed record ModuleSpeakerState
{
    /// <summary>Whether they are being told apart, or wait for it.</summary>
    public bool IsRunning { get; init; }

    /// <summary>How far that is, from 0 to 1, or null when nobody knows.</summary>
    public double? Progress { get; init; }

    /// <summary>Whether something is downloaded first. <see cref="Progress"/> is about the download then.</summary>
    public bool IsDownloading { get; init; }

    /// <summary>Why the last attempt gave no speakers, or null.</summary>
    public string? Problem { get; init; }

    /// <summary>
    /// Whether <see cref="IModuleSpeakerTexts.DetectAsync"/> can be offered for it. Also when the speakers
    /// are known, for a text without times: another attempt can then find out which words are whose.
    /// </summary>
    public bool CanDetect { get; init; }

    /// <summary>Whether <see cref="IModuleSpeakerTexts.ReadAsync"/> has something to read.</summary>
    public bool IsKnown { get; init; }
}

/// <summary>Who said what in a text.</summary>
/// <param name="Speakers">The speakers in the order they first speak.</param>
/// <param name="Parts">
/// The whole text in order, cut wherever another speaker goes on. Empty when the speakers are known but the text has no
/// times, so that nobody knows which words are whose.
/// </param>
public sealed record ModuleSpeakerText(IReadOnlyList<ModuleSpeaker> Speakers, IReadOnlyList<ModuleSpeakerPart> Parts)
{
    /// <summary>
    /// What was heard when, in order and as precisely as the module knows it: words, or sentences. The page finds the place
    /// in the sound with it when the user clicks into the text. It need not agree with the parts letter by letter.
    /// </summary>
    public IReadOnlyList<ModuleTimedText> Heard { get; init; } = [];
}

/// <summary>Somebody who speaks in a text.</summary>
/// <param name="Id">The speaker's identifier within the text.</param>
/// <param name="Number">The number the speaker has while nobody gave a name, from 1.</param>
/// <param name="Name">The name, or null.</param>
/// <param name="SampleStart">Where the longest stretch of this speaker begins, in seconds, to listen to.</param>
/// <param name="SampleEnd">Where the sample ends.</param>
public sealed record ModuleSpeaker(string Id, int Number, string? Name, double SampleStart, double SampleEnd)
{
    /// <summary>The name of a known voice this may be, while nobody has said whether that is right. <see cref="Name"/> is null then.</summary>
    public string? SuggestedName { get; init; }

    /// <summary>Whether this voice is recognized in later recordings.</summary>
    public bool IsKnownVoice { get; init; }

    /// <summary>Whether the speaker says enough for <see cref="IModuleSpeakerTexts.RememberVoiceAsync"/>.</summary>
    public bool SpeaksEnough { get; init; }
}

/// <summary>A voice the user wants to be recognized.</summary>
/// <param name="Id">Its identifier.</param>
/// <param name="Name">The name that is suggested.</param>
/// <param name="LearnedSeconds">How much speech it was learned from.</param>
/// <param name="Recordings">In how many of the recordings that still exist.</param>
public sealed record ModuleKnownVoice(string Id, string Name, double LearnedSeconds, int Recordings)
{
    /// <summary>Whether it is not recognized until it is learned again, because the plugin works with another model now.</summary>
    public bool IsOutdated { get; init; }
}

/// <summary>What one speaker said without a break.</summary>
/// <param name="SpeakerId">A <see cref="ModuleSpeaker.Id"/>.</param>
/// <param name="StartSeconds">Where it begins in the sound.</param>
/// <param name="Text">What was said.</param>
public sealed record ModuleSpeakerPart(string SpeakerId, double StartSeconds, string Text);
