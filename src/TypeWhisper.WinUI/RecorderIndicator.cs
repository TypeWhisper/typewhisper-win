namespace TypeWhisper.WinUI;

// What the tray says while the Recorder captures audio. The tray icon carries a recording mark and its tooltip names the
// sources for as long as the recording runs, whichever way it was started; a recording that another app started through
// the local API also shows a notification, and so does a recording that stopped at the limit.
internal static class RecorderIndicator
{
    /// <summary>The tray tooltip status for a running recording.</summary>
    internal static string Status(bool microphone, bool systemAudio) => (microphone, systemAudio) switch
    {
        (true, true) => Loc.T("Recording microphone and system audio"),
        (false, true) => Loc.T("Recording system audio"),
        _ => Loc.T("Recording microphone"),
    };

    /// <summary>The notification title for a recording that another app started.</summary>
    internal static string ApiStartedTitle => Loc.T("Another app started a recording");

    /// <summary>The notification title for a recording that stopped at the recorder's limit.</summary>
    internal static string LimitReachedTitle => Loc.T("Recording stopped at the limit");

    /// <summary>Title of the notice about a source that went away while the recording goes on.</summary>
    internal static string SourceMissingTitle => Loc.T("Part of the recording is missing");

    /// <summary>The notification text for a recording that another app started.</summary>
    internal static string ApiStartedMessage(bool microphone, bool systemAudio) => (microphone, systemAudio) switch
    {
        (true, true) => Loc.T("TypeWhisper is recording the microphone and system audio. Stop it from the tray menu or under Recordings."),
        (false, true) => Loc.T("TypeWhisper is recording the system audio. Stop it from the tray menu or under Recordings."),
        _ => Loc.T("TypeWhisper is recording the microphone. Stop it from the tray menu or under Recordings."),
    };
}
