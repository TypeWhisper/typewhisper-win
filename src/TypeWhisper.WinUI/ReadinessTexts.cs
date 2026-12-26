using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>How dictation stands.</summary>
/// <param name="Shortcut">The shortcut that starts a dictation, shown while everything is ready.</param>
/// <param name="Detail">How far a download is, or what is missing, in a few words.</param>
/// <param name="Progress">How much of a download is done, from 0 to 1.</param>
internal sealed record ReadinessView(DictationReadiness State, string Shortcut = "", string Detail = "", double? Progress = null);

/// <summary>What the app says about the readiness for a dictation.</summary>
internal static class ReadinessTexts
{
    internal static string Title(DictationReadiness state) => state switch
    {
        DictationReadiness.Starting => Loc.T("Getting ready…"),
        DictationReadiness.Recording => Loc.T("Listening…"),
        DictationReadiness.Writing => Loc.T("Writing…"),
        DictationReadiness.Installing => Loc.T("Setting up speech recognition"),
        DictationReadiness.MicrophoneBlocked => Loc.T("Microphone blocked"),
        DictationReadiness.NoMicrophone => Loc.T("No microphone"),
        DictationReadiness.NoSpeechRecognition => Loc.T("Speech recognition missing"),
        DictationReadiness.NoShortcut => Loc.T("No shortcut yet"),
        DictationReadiness.ShortcutUnavailable => Loc.T("Shortcut unavailable"),
        DictationReadiness.Paused => Loc.T("Shortcut paused"),
        _ => Loc.T("Ready to dictate")
    };

    /// <summary>What is missing, for a place with only one line: the title, or the words that name the shortcut.</summary>
    internal static string Why(ReadinessView view) => view is { State: DictationReadiness.ShortcutUnavailable, Detail.Length: > 0 } ? view.Detail : Title(view.State);

    /// <summary>What the overlay says while it waits for a dictation. Ready only when one would start.</summary>
    /// <param name="loadingModel">Whether the app loads a model, which says more than that it gets ready.</param>
    internal static string Waiting(DictationReadiness state, bool loadingModel) => state switch
    {
        DictationReadiness.Ready => Loc.T("Ready"),
        DictationReadiness.Starting when loadingModel => Loc.T("Loading model…"),
        _ => Title(state)
    };

    /// <summary>The button for the step that is missing, or null when none is.</summary>
    internal static string? Action(DictationReadiness state) => state switch
    {
        DictationReadiness.MicrophoneBlocked => Loc.T("Allow microphone"),
        DictationReadiness.NoMicrophone => Loc.T("Choose a microphone"),
        DictationReadiness.NoSpeechRecognition => Loc.T("Set up now"),
        DictationReadiness.NoShortcut => Loc.T("Choose a shortcut"),
        DictationReadiness.ShortcutUnavailable => Loc.T("Choose another"),
        DictationReadiness.Paused => Loc.T("Turn on again"),
        _ => null
    };
}
