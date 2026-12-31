using System.Text.Json;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Presentation;

/// <summary>The part of a display that windows may cover, in pixels, and how much Windows enlarges it.</summary>
public readonly record struct DisplayWorkArea(int X, int Y, int Width, int Height, double Scale);

/// <summary>A window in pixels.</summary>
public readonly record struct WindowBounds(int X, int Y, int Width, int Height);

/// <summary>
/// Where the user left a window. The position is in pixels, because displays with different scaling share one desktop.
/// The size is in units of 100 % scaling, so the window looks the same after the scaling changed.
/// </summary>
public sealed record WindowPlacement(int X, int Y, double Width, double Height, bool Maximized = false)
{
    // A small display that enlarges everything leaves little room for a window.
    private const double SmallestSize = 50, LargestSize = 20000;

    /// <summary>The placement of a window that is at <paramref name="bounds"/> on a display with this scaling.</summary>
    public static WindowPlacement From(WindowBounds bounds, double scale, bool maximized) =>
        new(bounds.X, bounds.Y, Math.Round(bounds.Width / Scale(scale), 1), Math.Round(bounds.Height / Scale(scale), 1), maximized);

    /// <summary>
    /// The window on the displays that are connected now, moved and shrunk so that it is completely visible. Null when
    /// the display it was on is gone.
    /// </summary>
    public WindowBounds? Fit(IEnumerable<DisplayWorkArea> displays)
    {
        // The display that shows most of the window. Both change with the display's scaling, so each is asked on its own.
        var best = displays.Where(area => area.Width > 0 && area.Height > 0)
            .Select(area => (Area: area, Bounds: On(area)))
            .Select(item => (item.Area, item.Bounds, Shown: Overlap(item.Area, item.Bounds)))
            .OrderByDescending(item => item.Shown).FirstOrDefault();
        // A few pixels at an edge are not enough to call it the same place.
        if (best.Shown < 0.25) return null;
        return Inside(best.Area, best.Bounds);
    }

    /// <summary>A window of this size, in units of 100 % scaling, at a place on a display. It is moved and shrunk so that it is completely visible.</summary>
    public static WindowBounds At(DisplayWorkArea display, int x, int y, double width, double height) =>
        Inside(display, new WindowPlacement(x, y, width, height).On(display));

    /// <summary>The smallest size in pixels that a window may get. A small display that enlarges everything has no room for more than itself.</summary>
    public static (int Width, int Height) Smallest(DisplayWorkArea display, double width, double height) =>
        (Pixels(width, display.Scale, display.Width), Pixels(height, display.Scale, display.Height));

    private static WindowBounds Inside(DisplayWorkArea display, WindowBounds bounds) => bounds with
    {
        X = Math.Clamp(bounds.X, display.X, Math.Max(display.X, display.X + display.Width - bounds.Width)),
        Y = Math.Clamp(bounds.Y, display.Y, Math.Max(display.Y, display.Y + display.Height - bounds.Height))
    };

    /// <summary>A window of this size in the middle of a display, with some room around it.</summary>
    public static WindowBounds Center(DisplayWorkArea display, double width, double height)
    {
        var room = (int)(48 * Scale(display.Scale));
        var size = (Width: Pixels(width, display.Scale, display.Width - room), Height: Pixels(height, display.Scale, display.Height - room));
        return new(display.X + (display.Width - size.Width) / 2, display.Y + (display.Height - size.Height) / 2, size.Width, size.Height);
    }

    private WindowBounds On(DisplayWorkArea display) =>
        new(X, Y, Pixels(Width, display.Scale, display.Width), Pixels(Height, display.Scale, display.Height));

    private static int Pixels(double size, double scale, int most) => Math.Clamp((int)Math.Round(size * Scale(scale)), 1, Math.Max(1, most));

    private static double Scale(double scale) => double.IsFinite(scale) && scale > 0 ? scale : 1;

    // How much of the window lies on the display, from 0 to 1.
    private static double Overlap(DisplayWorkArea display, WindowBounds bounds)
    {
        var width = Math.Min((long)bounds.X + bounds.Width, (long)display.X + display.Width) - Math.Max(bounds.X, display.X);
        var height = Math.Min((long)bounds.Y + bounds.Height, (long)display.Y + display.Height) - Math.Max(bounds.Y, display.Y);
        return width <= 0 || height <= 0 ? 0 : (double)width * height / ((double)bounds.Width * bounds.Height);
    }

    /// <summary>The saved placement, or null when there is none that can be used.</summary>
    public static WindowPlacement? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var saved = JsonSerializer.Deserialize<WindowPlacement>(File.ReadAllText(path));
            return saved is { Width: >= SmallestSize and <= LargestSize, Height: >= SmallestSize and <= LargestSize } ? saved : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Saves the placement. A window that opens in the middle again is no reason to bother the user.</summary>
    /// <returns>Whether it was saved.</returns>
    public bool Save(string path)
    {
        try { AtomicFileWriter.WriteAllText(path, JsonSerializer.Serialize(this)); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
