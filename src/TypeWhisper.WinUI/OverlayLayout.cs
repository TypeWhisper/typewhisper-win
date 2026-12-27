namespace TypeWhisper.WinUI;

internal enum OverlayScreen { ActiveScreen, PrimaryScreen }
// The numbers are those of earlier versions, where 0 was Standard and 1 Compact. See OverlayPreferencesStore.
internal enum OverlayMode { Overlay = 0, Minimal = 2 }
internal enum OverlayDesign { Classic, Glass, Light }
/// <summary>When the overlay shows. Errors and warnings show in any case.</summary>
internal enum OverlayVisibility { DuringActivity, Always, Never }
internal enum OverlayAnchor { TopLeft, TopCenter, TopRight, BottomLeft, BottomCenter, BottomRight }
internal enum OverlayWidget { None, Indicator, Waveform, Timer, Clock, Profile, HotkeyMode, AppName, AppIcon }

internal sealed record OverlayPreferences(OverlayMode Mode, bool LiveText, bool TechnicalDetails,
    OverlayAnchor Anchor = OverlayAnchor.BottomCenter,
    OverlayWidget Left = OverlayWidget.Waveform,
    OverlayWidget Right = OverlayWidget.Timer,
    double LiveTranscriptionFontSize = TypeWhisper.Core.Models.AppSettings.DefaultLiveTranscriptionFontSize,
    int PreviewBubbleAutoHideMilliseconds = TypeWhisper.Core.Models.AppSettings.DefaultPreviewBubbleAutoHideMilliseconds,
    OverlayScreen Screen = OverlayScreen.ActiveScreen,
    OverlayDesign Design = OverlayDesign.Classic,
    OverlayVisibility Visibility = OverlayVisibility.DuringActivity,
    bool ShowInCaptures = true,
    OverlayPlace? Place = null,
    double TextWidth = 400,
    int Lines = 5)
{
    internal const double MinimumTextWidth = 320, MaximumTextWidth = 900;
    internal const int MinimumLines = 2, MaximumLines = 14;

    /// <summary>What applies until the user changes something.</summary>
    internal static OverlayPreferences Default { get; } = new(OverlayMode.Overlay, true, false, Left: OverlayWidget.Timer, Right: OverlayWidget.Waveform);
    internal bool IsValid => Enum.IsDefined(Screen) && Enum.IsDefined(Mode) && Enum.IsDefined(Design) && Enum.IsDefined(Visibility) && Enum.IsDefined(Anchor) && Enum.IsDefined(Left) && Enum.IsDefined(Right)
        && double.IsFinite(LiveTranscriptionFontSize) && LiveTranscriptionFontSize is >= 10 and <= 18
        && PreviewBubbleAutoHideMilliseconds is >= 0 and <= 5000;
    /// <summary>Whether it stands in the upper half and grows down.</summary>
    internal bool AtTop => Place?.AtTop ?? Anchor is OverlayAnchor.TopLeft or OverlayAnchor.TopCenter or OverlayAnchor.TopRight;
    /// <summary>The side it keeps to while it grows: 0 left, 1 the middle, 2 right.</summary>
    internal int HorizontalIndex => Place is not null ? 1 : Anchor switch
    {
        OverlayAnchor.TopLeft or OverlayAnchor.BottomLeft => 0,
        OverlayAnchor.TopRight or OverlayAnchor.BottomRight => 2,
        _ => 1
    };

    internal OverlayPreferences SelectWidget(bool left, OverlayWidget widget)
    {
        if (widget != OverlayWidget.None && widget == (left ? Right : Left))
            return this with { Left = Right, Right = Left };
        return left ? this with { Left = widget } : this with { Right = widget };
    }
}
