using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// Copied: the text was not inserted but is on the clipboard, a notice rather than an error. A copy the user chose
// with Copy to clipboard is Completed with CopyChosen, so it is handled and coloured like any finished dictation.
// The same goes for a text that its workflow could not tidy up, which only reads differently.
internal enum DictationPhase { Idle, Recording, Processing, Error, Configuring, Completed, LoadingModel, Copied }
/// <summary>What the overlay is there for right now.</summary>
internal enum OverlayPresence { Hidden, Waiting, Dictation }
internal sealed record DictationOverlayState(DictationPhase Phase, TimeSpan Duration, string Message, string TargetApp, uint TargetProcessId = 0,
    RecordingMode RecordingMode = RecordingMode.Hybrid, string? CancelWarning = null, bool Cancelled = false, bool CopyChosen = false, string Workflow = "", bool NotTidiedUp = false, string Warning = "")
{
    // A pending Escape warning replaces the phase label until it is confirmed or expires. The owner clears it
    // once nothing is cancellable, so it also shows while capture is still starting from an earlier phase.
    internal bool ShowsCancelWarning => CancelWarning is not null && Phase is not (DictationPhase.Error or DictationPhase.Copied);
    // After an Escape cancellation the idle overlay briefly confirms it, as on macOS.
    internal bool ShowsCancelled => Cancelled && Phase == DictationPhase.Idle;
    internal string AccessibleMessage => ShowsCancelWarning ? CancelWarning! : ShowsCancelled ? Loc.T("Cancelled") : Message;

    /// <summary>
    /// Whether a dictation that ends needs a word, such as one whose microphone went away: it stopped by itself, and its
    /// text ends early.
    /// </summary>
    internal bool ShowsWarning => Warning.Length > 0 && Phase is DictationPhase.Processing or DictationPhase.Completed;

    /// <summary>Whether the user has to hear about it even with the overlay switched off.</summary>
    internal bool IsImportant => ShowsCancelWarning || Phase is DictationPhase.Error or DictationPhase.Copied || ShowsWarning;

    /// <summary>
    /// What the overlay shows after something other than the dictation changed, such as a setting or a preview that ended.
    /// A running dictation shows at once. A message shows only while it is still on the screen, so one whose time is over
    /// does not come back.
    /// </summary>
    internal OverlayPresence PresenceAfterChange(OverlayVisibility visibility, bool onScreen)
    {
        var running = ShowsCancelWarning || Phase is DictationPhase.Recording or DictationPhase.Processing or DictationPhase.LoadingModel;
        if ((running || onScreen) && (visibility != OverlayVisibility.Never || IsImportant)) return OverlayPresence.Dictation;
        return PresenceBetweenDictations(visibility);
    }

    /// <summary>Between two dictations, and once a message had its time: only Always keeps the overlay there.</summary>
    internal static OverlayPresence PresenceBetweenDictations(OverlayVisibility visibility) =>
        visibility == OverlayVisibility.Always ? OverlayPresence.Waiting : OverlayPresence.Hidden;

    // Capture that starts while the model loads shows as recording until the user finishes speaking,
    // then as loading until the model can transcribe it.
    internal static DictationPhase VisiblePhase(DictationPhase phase, bool dictationAttempted, bool earlyCapture = false, bool earlyStop = false) =>
        earlyCapture && phase is DictationPhase.LoadingModel or DictationPhase.Idle or DictationPhase.Recording
            ? !earlyStop ? DictationPhase.Recording
                // Idle means that no model loads: the dictation waits for a recording that is being transcribed.
                : phase == DictationPhase.Idle ? DictationPhase.Processing : DictationPhase.LoadingModel
            : phase == DictationPhase.LoadingModel && !dictationAttempted ? DictationPhase.Configuring : phase;

    /// <summary>Whether the words show. They go when the recording ends.</summary>
    internal bool ShouldShowTranscript(OverlayMode mode, bool enabled, bool supportsLiveTranscription) =>
        enabled && supportsLiveTranscription && mode != OverlayMode.Minimal && Phase == DictationPhase.Recording;

    internal string RecordingModeLabel => RecordingMode switch
    {
        RecordingMode.Toggle => Loc.T("Toggle"),
        RecordingMode.Hold => Loc.T("Hold"),
        _ => Loc.T("Hybrid")
    };
    internal string Label => ShowsCancelWarning ? Loc.T("PRESS ESC AGAIN") : ShowsCancelled ? Loc.T("CANCELLED") : Phase switch
    {
        DictationPhase.LoadingModel => Loc.T("LOADING MODEL"),
        DictationPhase.Recording => Loc.T("RECORDING"),
        DictationPhase.Processing => Loc.T("TRANSCRIBING"),
        DictationPhase.Error => Loc.T("ERROR"),
        DictationPhase.Copied => Loc.T("COPIED"),
        DictationPhase.Completed => NotTidiedUp ? Loc.T("NOT TIDIED UP") : CopyChosen ? Loc.T("COPIED") : Loc.T("DONE"),
        _ => Loc.T("READY")
    };
}
