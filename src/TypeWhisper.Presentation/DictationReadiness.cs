namespace TypeWhisper.Presentation;

/// <summary>What the user can do right now, or the one thing that is still missing.</summary>
public enum DictationReadiness
{
    /// <summary>The app is still loading its speech recognition.</summary>
    Starting,
    /// <summary>A dictation records.</summary>
    Recording,
    /// <summary>A dictation is being written.</summary>
    Writing,
    /// <summary>Speech recognition is being installed or downloaded.</summary>
    Installing,
    /// <summary>Windows denies the app the microphone.</summary>
    MicrophoneBlocked,
    /// <summary>No microphone is connected.</summary>
    NoMicrophone,
    /// <summary>No speech recognition is ready.</summary>
    NoSpeechRecognition,
    /// <summary>No shortcut starts a dictation.</summary>
    NoShortcut,
    /// <summary>No shortcut starts a dictation, because the saved one could not be used.</summary>
    ShortcutUnavailable,
    /// <summary>The user paused the dictation shortcuts.</summary>
    Paused,
    /// <summary>Press the shortcut and speak.</summary>
    Ready
}

/// <summary>What the app knows about dictation at this moment.</summary>
public readonly record struct DictationFacts
{
    /// <summary>A dictation records.</summary>
    public bool Recording { get; init; }
    /// <summary>A dictation is being written.</summary>
    public bool Writing { get; init; }
    /// <summary>The app is starting or changing its speech recognition.</summary>
    public bool Busy { get; init; }
    /// <summary>A model or plugin is being changed. No dictation starts before that is done, not even with another model.</summary>
    public bool Changing { get; init; }
    /// <summary>Speech recognition is being installed or downloaded.</summary>
    public bool Installing { get; init; }
    /// <summary>Windows denies the app the microphone.</summary>
    public bool MicrophoneBlocked { get; init; }
    /// <summary>A microphone is connected.</summary>
    public bool HasMicrophone { get; init; }
    /// <summary>A speech recognition is ready to use.</summary>
    public bool ModelReady { get; init; }
    /// <summary>A shortcut starts a dictation.</summary>
    public bool HasShortcut { get; init; }
    /// <summary>A saved shortcut for dictation could not be used, for example because another app has it.</summary>
    public bool ShortcutRefused { get; init; }
    /// <summary>The user paused the dictation shortcuts.</summary>
    public bool Paused { get; init; }

    /// <summary>
    /// Whether a dictation has a speech recognition: the selected one, or the one its workflow brings along. That one
    /// loads at the start, unless the organization fixed the selection.
    /// </summary>
    public static bool HasModel(bool selectedReady, bool selectionLocked, string? workflowModel) =>
        selectedReady || !selectionLocked && !string.IsNullOrWhiteSpace(workflowModel);

    /// <summary>
    /// The one state to show. A running dictation comes first. Then the steps in the order in which setup asks for
    /// them, so the user never sees two problems at once.
    /// </summary>
    public DictationReadiness Readiness =>
        Recording ? DictationReadiness.Recording
        : Writing ? DictationReadiness.Writing
        : !ModelReady && Installing ? DictationReadiness.Installing
        : !ModelReady && Busy || Changing ? DictationReadiness.Starting
        : MicrophoneBlocked ? DictationReadiness.MicrophoneBlocked
        : !HasMicrophone ? DictationReadiness.NoMicrophone
        : !ModelReady ? DictationReadiness.NoSpeechRecognition
        : !HasShortcut ? ShortcutRefused ? DictationReadiness.ShortcutUnavailable : DictationReadiness.NoShortcut
        : Paused ? DictationReadiness.Paused
        : DictationReadiness.Ready;
}
