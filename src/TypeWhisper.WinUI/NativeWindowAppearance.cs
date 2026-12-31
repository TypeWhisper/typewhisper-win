using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

internal static class NativeWindowAppearance
{
    // Apply before showing every app window, including secondary windows. XAML's
    // RequestedTheme alone does not theme the native Windows caption.
    internal static void ApplyAppTitleBar(Window window)
    {
        if (!AppWindowTitleBar.IsCustomizationSupported()) return;
        var titleBar = window.AppWindow.TitleBar;
        titleBar.PreferredTheme = Application.Current.RequestedTheme == ApplicationTheme.Dark
            ? TitleBarTheme.Dark : TitleBarTheme.Light;
        var background = ((SolidColorBrush)Application.Current.Resources["InkBrush"]).Color;
        var foreground = ((SolidColorBrush)Application.Current.Resources["TextBrush"]).Color;
        var muted = ((SolidColorBrush)Application.Current.Resources["MutedBrush"]).Color;
        titleBar.BackgroundColor = titleBar.InactiveBackgroundColor = background;
        titleBar.ForegroundColor = foreground;
        titleBar.InactiveForegroundColor = muted;
        titleBar.ButtonBackgroundColor = titleBar.ButtonInactiveBackgroundColor = background;
        titleBar.ButtonForegroundColor = titleBar.ButtonHoverForegroundColor = titleBar.ButtonPressedForegroundColor = foreground;
        titleBar.ButtonInactiveForegroundColor = muted;
        titleBar.ButtonHoverBackgroundColor = ((SolidColorBrush)Application.Current.Resources["ElevatedBrush"]).Color;
        titleBar.ButtonPressedBackgroundColor = ((SolidColorBrush)Application.Current.Resources["HairlineBrush"]).Color;
    }

    private const int GwlStyle = -16;
    private const int GwlExstyle = -20;
    private const long WsCaption = 0x00C00000L;
    private const long WsThickframe = 0x00040000L;
    private const long WsSysmenu = 0x00080000L;
    private const long WsMinimizebox = 0x00020000L;
    private const long WsMaximizebox = 0x00010000L;
    private const long WsPopup = unchecked((long)0x80000000L);
    private const long WsExToolwindow = 0x00000080L;
    private const long WsExNoactivate = 0x08000000L;
    private const long WsExTransparent = 0x00000020L;
    private const long WsExLayered = 0x00080000L;
    private const uint LwaAlpha = 0x0002;
    private const uint WdaExcludeFromCapture = 0x11;
    private const uint SwpNosize = 0x0001;
    private const uint SwpNomove = 0x0002;
    private const uint SwpNozorder = 0x0004;
    private const uint SwpNoactivate = 0x0010;
    private const uint SwpFramechanged = 0x0020;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaBorderColor = 34;
    private const int DwmwcpDoNotRound = 1;
    private const int DwmwcpRound = 2;
    private const int DwmColorNone = unchecked((int)0xFFFFFFFE);

    // Keeps a floating window such as the overlay or a notice out of the taskbar and
    // Alt+Tab, and stops it from taking focus away from the app the user works in.
    internal static void MakeNonActivatingToolWindow(Window window, bool clicksPassThrough = false)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var style = NativeMethods.GetWindowLongPtr(hwnd, GwlExstyle).ToInt64();
        _ = NativeMethods.SetWindowLongPtr(hwnd, GwlExstyle, new IntPtr((clicksPassThrough ? style | WsExTransparent | WsExLayered : style & ~WsExTransparent) | WsExNoactivate | WsExToolwindow));
        // Windows shows a layered window only after its opacity is set.
        if (clicksPassThrough) _ = SetLayeredWindowAttributes(hwnd, 0, 255, LwaAlpha);
    }

    /// <summary>Whether screenshots, recordings and shared screens show the window. The user always sees it.</summary>
    internal static void ShowInCaptures(Window window, bool visible) =>
        _ = SetWindowDisplayAffinity(WinRT.Interop.WindowNative.GetWindowHandle(window), visible ? 0u : WdaExcludeFromCapture);

    /// <summary>A small window without a caption that floats over other apps and stays out of the taskbar and Alt+Tab.</summary>
    internal static void MakeFloatingPanel(Window window)
    {
        window.AppWindow.IsShownInSwitchers = false;
        if (window.AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(false, false);
            presenter.IsResizable = false;
            presenter.IsMaximizable = presenter.IsMinimizable = false;
            presenter.IsAlwaysOnTop = true;
        }
        RemoveSystemBorder(window);
    }

    internal static void RemoveSystemBorder(Window window, bool resizable = false)
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        var style = NativeMethods.GetWindowLongPtr(hwnd, GwlStyle).ToInt64();
        style &= ~(WsCaption | WsThickframe | WsSysmenu | WsMinimizebox | WsMaximizebox);
        style |= WsPopup;
        if (resizable) style |= WsThickframe;
        _ = NativeMethods.SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(style));
        _ = SetWindowPos(
            hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNomove | SwpNosize | SwpNozorder | SwpNoactivate | SwpFramechanged);

        var borderColor = DwmColorNone;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
        var cornerPreference = DwmwcpRound;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));
    }

    internal static void RemoveOverlayFrame(Window window)
    {
        RemoveSystemBorder(window);
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);

        // TransparentTintBackdrop supplies per-pixel alpha, so neither a GDI
        // region nor a DWM corner/border should contribute pixels of its own.
        _ = SetWindowRgn(hwnd, IntPtr.Zero, true);
        var style = NativeMethods.GetWindowLongPtr(hwnd, GwlStyle).ToInt64() & ~WsPopup;
        _ = NativeMethods.SetWindowLongPtr(hwnd, GwlStyle, new IntPtr(style));
        _ = SetWindowPos(
            hwnd,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            SwpNomove | SwpNosize | SwpNozorder | SwpNoactivate | SwpFramechanged);
        var cornerPreference = DwmwcpDoNotRound;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref cornerPreference, sizeof(int));
        var borderColor = DwmColorNone;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderColor, sizeof(int));
    }

    /// <summary>How much Windows enlarges a window; 1 at 100 %.</summary>
    internal static double Scale(Window window) => Scale(NativeMethods.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)));

    /// <summary>The part of a display that windows may cover.</summary>
    internal static DisplayWorkArea WorkArea(DisplayArea area) =>
        new(area.WorkArea.X, area.WorkArea.Y, area.WorkArea.Width, area.WorkArea.Height, Scale(area));

    /// <summary>Gives a new window a size in units of 100 % scaling and keeps it on its display.</summary>
    internal static void Resize(Window window, double width, double height)
    {
        var at = window.AppWindow.Position;
        var bounds = WindowPlacement.At(WorkArea(DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest)), at.X, at.Y, width, height);
        window.AppWindow.MoveAndResize(new(bounds.X, bounds.Y, bounds.Width, bounds.Height));
    }

    /// <summary>How much Windows enlarges windows on a display; 1 at 100 %.</summary>
    internal static double Scale(DisplayArea area) =>
        Scale(GetDpiForMonitor(Microsoft.UI.Win32Interop.GetMonitorFromDisplayId(area.DisplayId), 0, out var dpi, out _) == 0 ? dpi : 0);

    private static double Scale(uint dpi) => dpi == 0 ? 1 : dpi / 96.0;

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int kind, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hwnd,
        IntPtr hwndInsertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(
        IntPtr hwnd,
        IntPtr region,
        [MarshalAs(UnmanagedType.Bool)] bool redraw);
}
