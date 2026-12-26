namespace TypeWhisper.WinUI;

/// <summary>A rectangle on the desktop in physical pixels.</summary>
internal readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    internal int Right => X + Width;
    internal int Bottom => Y + Height;
    internal bool Contains(int x, int y) => x >= X && x < Right && y >= Y && y < Bottom;
}

/// <summary>Where the small window and the dictation view open: in the corner of the work area next to the tray icon.</summary>
internal static class FlyoutPlacement
{
    /// <summary>The distance to the edges of the work area, in device-independent pixels.</summary>
    internal const double Margin = 12;

    /// <param name="display">The whole display.</param>
    /// <param name="work">The display without its taskbar.</param>
    /// <param name="icon">The tray icon, or null when it is not known. An icon on another display only says nothing.</param>
    /// <param name="width">The wanted width in device-independent pixels.</param>
    /// <param name="height">The wanted height in device-independent pixels.</param>
    internal static ScreenRect Place(ScreenRect display, ScreenRect work, ScreenRect? icon, double width, double height, double scale)
    {
        var margin = (int)Math.Round(Margin * scale);
        // A low or narrow display takes some of the window rather than cutting it off.
        var w = Math.Min((int)Math.Round(width * scale), Math.Max(1, work.Width - 2 * margin));
        var h = Math.Min((int)Math.Round(height * scale), Math.Max(1, work.Height - 2 * margin));
        var (left, top) = Corner(display, work, icon);
        return new(left ? work.X + margin : work.Right - margin - w, top ? work.Y + margin : work.Bottom - margin - h, w, h);
    }

    private static (bool Left, bool Top) Corner(ScreenRect display, ScreenRect work, ScreenRect? icon)
    {
        if (icon is { Width: > 0, Height: > 0 } known && display.Contains(known.X + known.Width / 2, known.Y + known.Height / 2))
        {
            // The icon stands at the end of its taskbar, so the nearest corner is right for each edge, also when the
            // taskbar hides itself and leaves no gap in the work area.
            return (known.X + known.Width / 2 < display.X + display.Width / 2, known.Y + known.Height / 2 < display.Y + display.Height / 2);
        }
        // Without an icon the gap tells where the taskbar is. The clock end is at the right, or at the bottom of an upright one.
        if (work.X > display.X) return (true, false);
        return (false, work.Y > display.Y);
    }
}
