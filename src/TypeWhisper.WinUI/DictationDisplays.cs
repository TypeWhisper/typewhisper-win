namespace TypeWhisper.WinUI;

/// <summary>What can show while the user dictates. Every place that offers the choice takes the order and the words from here.</summary>
internal static class DictationDisplays
{
    /// <param name="Detail">What the user sees with it.</param>
    internal sealed record Display(OverlayMode Mode, string Name, string Detail, string Icon);

    internal static IReadOnlyList<Display> All =>
    [
        new(OverlayMode.Overlay, Loc.T("Overlay"), Loc.T("A small bar with time, voice and your words"), "desktop"),
        new(OverlayMode.Minimal, Loc.T("Minimal"), Loc.T("Just an indicator at the edge"), "recorder")
    ];
}
