namespace TypeWhisper.WinUI;

/// <summary>Where the user put the overlay, in parts of the work area, so that it fits every display.</summary>
/// <param name="X">The middle of the overlay, from 0 on the left to 1.</param>
/// <param name="Y">The edge that stays while it grows: the upper one in the upper half of the display, otherwise the lower one.</param>
internal sealed record OverlayPlace(double X, double Y)
{
    internal bool AtTop => Y < 0.5;
    internal bool IsValid => double.IsFinite(X) && double.IsFinite(Y) && X is >= 0 and <= 1 && Y is >= 0 and <= 1;
}

/// <summary>A rectangle on the desktop, in pixels.</summary>
internal readonly record struct OverlayBounds(int X, int Y, int Width, int Height)
{
    internal int Right => X + Width;
    internal int Bottom => Y + Height;
    internal bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;
}

/// <summary>Where the window of the overlay goes, and what a new place means that the user dragged it to.</summary>
internal static class OverlayPlacement
{
    /// <summary>The room around the pill inside its window, for the shadow. It is also the distance from the edge of the display.</summary>
    internal const double Edge = 20;
    // How close to the edge of the display the user can put it, and how close to a corner it goes back there.
    private const double Closest = 8, SnapDistance = 24;

    /// <summary>The window for a pill that can be as large as given, in device-independent pixels.</summary>
    internal static OverlayBounds Window(OverlayBounds work, OverlayPreferences layout, double pillWidth, double pillHeight, double scale)
    {
        int Pixels(double value) => (int)Math.Round(value * scale);
        var width = Math.Min(Pixels(pillWidth + 2 * Edge), work.Width);
        var height = Math.Min(Pixels(pillHeight + 2 * Edge), work.Height);
        if (layout.Place is not { } place)
            return new(layout.HorizontalIndex switch { 0 => work.X, 2 => work.Right - width, _ => work.X + (work.Width - width) / 2 },
                layout.AtTop ? work.Y : work.Bottom - height, width, height);
        // The shadow may leave the work area, the pill may not.
        var outside = Pixels(Edge - Closest);
        var x = Math.Clamp(work.X + (int)Math.Round(place.X * work.Width) - width / 2, work.X - outside, Math.Max(work.X - outside, work.Right + outside - width));
        var edge = work.Y + (int)Math.Round(place.Y * work.Height);
        var y = place.AtTop ? edge - Pixels(Edge) : edge + Pixels(Edge) - height;
        return new(x, Math.Clamp(y, work.Y - outside, Math.Max(work.Y - outside, work.Bottom + outside - height)), width, height);
    }

    /// <summary>The choices after the user dropped the pill. Close to one of the usual places it goes back to that one.</summary>
    internal static OverlayPreferences Drop(OverlayBounds work, OverlayBounds pill, OverlayPreferences layout, double scale)
    {
        var top = pill.Y + pill.Height / 2 < work.Y + work.Height / 2;
        var (edge, snap) = (Edge * scale, SnapDistance * scale);
        if (Math.Abs(top ? pill.Y - work.Y - edge : work.Bottom - pill.Bottom - edge) <= snap)
        {
            int? side = Math.Abs(pill.X + pill.Width / 2.0 - work.X - work.Width / 2.0) <= snap ? 1 : pill.X - work.X - edge <= snap ? 0 : work.Right - pill.Right - edge <= snap ? 2 : null;
            if (side is { } at) return layout with { Anchor = (OverlayAnchor)((top ? 0 : 3) + at), Place = null };
        }
        var y = Math.Clamp(((top ? pill.Y : pill.Bottom) - work.Y) / (double)Math.Max(1, work.Height), 0, 1);
        return layout with
        {
            Place = new(Math.Clamp((pill.X + pill.Width / 2.0 - work.X) / Math.Max(1, work.Width), 0, 1), top ? Math.Min(y, 0.499) : Math.Max(y, 0.5))
        };
    }

    /// <summary>The largest pill that still fits on the display when both sides move and its middle stays.</summary>
    internal static double RoomAround(OverlayBounds work, OverlayBounds pill, double scale)
    {
        var middle = pill.X + pill.Width / 2.0;
        return 2 * Math.Min(middle - work.X, work.X + work.Width - middle) / scale - 2 * Edge;
    }

    /// <summary>The size of the live text while the user drags its corner.</summary>
    /// <param name="side">The side the pill keeps to: 0 left, 1 the middle, 2 right.</param>
    /// <param name="dx">How far the pointer went, in device-independent pixels.</param>
    /// <param name="room">The largest pill that the display has room for.</param>
    internal static (double Width, int Lines) Resize(double width, int lines, int side, bool atTop, double dx, double dy, double line, double room)
    {
        var wider = side switch { 0 => dx, 2 => -dx, _ => 2 * dx };
        var higher = (int)Math.Round((atTop ? dy : -dy) / line);
        return (Math.Round(Math.Clamp(width + wider, OverlayPreferences.MinimumTextWidth, Math.Clamp(room, OverlayPreferences.MinimumTextWidth, OverlayPreferences.MaximumTextWidth))),
            Math.Clamp(lines + higher, OverlayPreferences.MinimumLines, OverlayPreferences.MaximumLines));
    }
}
