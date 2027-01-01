using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What the overlay says about a dictation.</summary>
internal static class OverlayContents
{
    /// <param name="paused">Only the preview in the settings can pause.</param>
    /// <param name="text">The words recognized so far, or empty when they do not show here.</param>
    internal static OverlayContent For(DictationOverlayState state, OverlayPreferences layout, bool paused, string text)
    {
        if (state.ShowsCancelWarning) return new(OverlayMark.Warning, Message: state.AccessibleMessage, Transcript: state.Phase == DictationPhase.Recording ? text : "");
        if (state.ShowsCancelled) return new(OverlayMark.App, Status: state.AccessibleMessage);
        return state.Phase switch
        {
            DictationPhase.Recording => new(paused ? OverlayMark.Paused
                // The picture of the app leads the line, unless the user put it in one of the places.
                : layout.Left == OverlayWidget.AppIcon || layout.Right == OverlayWidget.AppIcon ? OverlayMark.Dot : OverlayMark.App,
                layout.Left, layout.Right, Transcript: text),
            DictationPhase.Processing when state.ShowsWarning => new(OverlayMark.Warning, Message: state.Warning + " · " + Loc.T("Transcribing…")),
            DictationPhase.Processing => new(OverlayMark.App, Status: Loc.T("Transcribing…"), Busy: true),
            DictationPhase.LoadingModel => new(OverlayMark.App, Status: Loc.T("Loading model…"), Busy: true),
            DictationPhase.Error => new(OverlayMark.Error, Message: Words(state)),
            DictationPhase.Copied => new(OverlayMark.Warning, Message: Words(state)),
            DictationPhase.Completed when state.ShowsWarning => new(OverlayMark.Warning,
                Message: Outcome(state) + " · " + state.Warning),
            DictationPhase.Completed => new(OverlayMark.Done, Status: Outcome(state)),
            _ => new(OverlayMark.App, Status: state.Message)
        };
    }

    private static string Outcome(DictationOverlayState state) =>
        state.NotTidiedUp ? Loc.T("Not tidied up") : state.CopyChosen ? Loc.T("Copied") : Loc.T("Done");

    private static string Words(DictationOverlayState state) => string.IsNullOrWhiteSpace(state.Message) ? state.Label : state.Message;
}
