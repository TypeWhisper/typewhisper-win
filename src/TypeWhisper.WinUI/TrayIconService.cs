using System.Windows.Input;
using H.NotifyIcon;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace TypeWhisper.WinUI;

// A module entry for the tray menu. Shortcut reads the chord to show beside it, or null.
internal sealed record TrayModuleItem(string Title, string? Glyph, Func<string?> Shortcut, Action Run);

// What the icon and its menu run.
internal sealed record TrayActions
{
    /// <summary>A click on the icon, or Enter while it has the keyboard focus.</summary>
    internal required Action Open { get; init; }
    /// <summary>The mouse went down on the icon, before the click counts.</summary>
    internal required Action Pressed { get; init; }
    internal required Action Settings { get; init; }
    internal required Action History { get; init; }
    internal required Action FinishDictation { get; init; }
    internal required Action CancelProcessing { get; init; }
    internal required Action ToggleRecorder { get; init; }
    internal required Action Files { get; init; }
    internal required Action TogglePause { get; init; }
    internal required Action PasteLast { get; init; }
    internal required Action CopyLast { get; init; }
    internal required Action ReadLast { get; init; }
    internal required Action Updates { get; init; }
    internal required Action Exit { get; init; }
}

// Host integration only: commands are supplied by the application lifetime owner.
internal sealed class TrayIconService : IDisposable
{
    private readonly TaskbarIcon _icon;
    private readonly TrayMenuWindow _menuWindow;
    internal nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(_menuWindow);
    private readonly MenuFlyoutItem _recorderAction;
    private readonly MenuFlyoutItem _recordingAction;
    private readonly MenuFlyoutItem _cancelProcessing;
    private readonly MenuFlyoutItem _exitAction;
    private readonly MenuFlyoutSeparator _dictationSeparator;
    private long _lastKeySelect;
    private bool _closing;
    private readonly MenuFlyoutItem _pauseHotkeys;
    private string _dictationStatus = Loc.T("Loading…");
    private bool _hotkeysPaused;
    private string? _pauseError;
    private Action? _notificationClicked;
    // While the Recorder captures audio: its sources for the tooltip, and the marked icon shown in the tray.
    private string? _recorderStatus;
    private TrayMark _markShown;
    private bool _dictating;
    private System.Drawing.Icon? _shownIcon;
    private readonly List<(MenuFlyoutItem Item, TrayModuleItem Module)> _moduleItems = [];

    internal TrayIconService(TrayActions actions, IReadOnlyList<TrayModuleItem>? moduleItems = null)
    {
        var menu = new MenuFlyout();
        var presenterStyle = new Style(typeof(MenuFlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, Light ? ElementTheme.Light : ElementTheme.Dark));
        presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Light ? Rgb(249, 249, 249) : Rgb(43, 43, 43))));
        presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Light ? Rgb(209, 209, 214) : Rgb(69, 69, 69))));
        presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(8)));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0, 5, 0, 5)));
        presenterStyle.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 304d));
        menu.MenuFlyoutPresenterStyle = presenterStyle;
        // Dictation actions stand first while they apply, and nowhere otherwise.
        _recordingAction = CreateItem(Loc.T("Finish dictation"), "\uE720", actions.FinishDictation);
        _recordingAction.Visibility = Visibility.Collapsed;
        menu.Items.Add(_recordingAction);
        _cancelProcessing = CreateItem(Loc.T("Cancel processing"), "\uE711", actions.CancelProcessing);
        _cancelProcessing.Visibility = Visibility.Collapsed;
        menu.Items.Add(_cancelProcessing);
        _dictationSeparator = new MenuFlyoutSeparator { Visibility = Visibility.Collapsed };
        menu.Items.Add(_dictationSeparator);
        menu.Items.Add(CreateItem(Loc.T("Settings\u2026"), "\uE713", actions.Settings));
        menu.Items.Add(CreateItem(Loc.T("History"), "\uE81C", actions.History));
        // Module entries follow History, as on macOS.
        foreach (var module in moduleItems ?? [])
        {
            var item = CreateItem(module.Title, module.Glyph ?? "", module.Run);
            item.Tag = TrayMenuWindow.ShortcutTag;
            _moduleItems.Add((item, module));
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        _recorderAction = CreateItem(Loc.T("Start recorder"), "\uE7C8", actions.ToggleRecorder);
        menu.Items.Add(_recorderAction);
        menu.Items.Add(CreateItem(Loc.T("Transcribe file…"), "\uE8A5", actions.Files));
        _pauseHotkeys = CreateItem(Loc.T("Pause dictation hotkeys"), "\uE769", actions.TogglePause);
        _pauseHotkeys.IsEnabled = false;
        menu.Items.Add(_pauseHotkeys);
        menu.Items.Add(new MenuFlyoutSeparator());
        // Pasting targets the app window used before the menu opened.
        menu.Items.Add(CreateItem(Loc.T("Paste last transcription"), "\uE77F", actions.PasteLast));
        menu.Items.Add(CreateItem(Loc.T("Copy last transcription"), "\uE8C8", actions.CopyLast));
        menu.Items.Add(CreateItem(Loc.T("Read back last transcription"), "\uE767", actions.ReadLast));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(CreateItem(Loc.T("Check for updates…"), "\uE895", actions.Updates));
        _exitAction = CreateItem(Loc.T("Exit"), "\uE7E8", actions.Exit);
        menu.Items.Add(_exitAction);

        _menuWindow = new TrayMenuWindow(menu);
        _icon = new TaskbarIcon
        {
            ToolTipText = WinUIProfile.DisplayName,
            IconSource = new BitmapImage(new Uri("ms-appx:///app.ico")),
            RightClickCommand = new TrayCommand(PresentMenu),
            LeftClickCommand = new TrayCommand(actions.Open),
            NoLeftClickDelay = true,
        };
        _icon.ForceCreate(enablesEfficiencyMode: false);
        _icon.TrayIcon.MessageWindow.MouseEventReceived += (_, e) =>
        {
            if (_closing) return;
            if (e.MouseEvent == H.NotifyIcon.Core.MouseEvent.BalloonToolTipClicked) _notificationClicked?.Invoke();
            else if (e.MouseEvent == H.NotifyIcon.Core.MouseEvent.IconLeftMouseDown) actions.Pressed();
        };
        // Win+B and Enter. Windows also reports Select for the mouse, so only the key counts, and it can come twice.
        _icon.TrayIcon.MessageWindow.KeyboardEventReceived += (_, e) =>
        {
            if (e.KeyboardEvent != H.NotifyIcon.Core.KeyboardEvent.KeySelect || _closing) return;
            var now = Environment.TickCount64;
            if (now - _lastKeySelect < 400) return;
            _lastKeySelect = now;
            actions.Open();
        };
    }

    private void PresentMenu()
    {
        RefreshModuleShortcuts();
        _menuWindow.Present();
    }

    /// <summary>Where the icon is on the desktop; null when Windows keeps it in the overflow area or does not answer.</summary>
    internal ScreenRect? Bounds()
    {
        var identifier = new NotifyIconIdentifier { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<NotifyIconIdentifier>(), Window = _icon.TrayIcon.WindowHandle, Item = _icon.TrayIcon.Id };
        return Shell_NotifyIconGetRect(ref identifier, out var bounds) == 0 && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top
            ? new(bounds.Left, bounds.Top, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top) : null;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NotifyIconIdentifier { internal uint Size; internal nint Window; internal uint Id; internal Guid Item; }
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativeRect { internal int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.DllImport("shell32.dll")] private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out NativeRect bounds);

    // Shortcuts can change in Settings while the menu is closed; each opening shows the current ones.
    private void RefreshModuleShortcuts()
    {
        foreach (var (item, module) in _moduleItems)
        {
            string? chord = null;
            try { chord = module.Shortcut(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("tray.module-shortcut.failed", ex); }
            item.KeyboardAcceleratorTextOverride = chord ?? "";
        }
    }

    public void Dispose()
    {
        _icon.Dispose();
        _shownIcon?.Dispose();
        _menuWindow.Close();
    }

    internal void UpdateDictation(string status, bool recording)
    {
        if (_closing) return;
        _dictationStatus = recording ? Loc.T("Recording") : status;
        _recordingAction.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
        ShowDictationSeparator();
        _dictating = recording;
        ShowMark();
        RefreshToolTip();
    }

    internal void UpdateHotkeyPause(bool paused, bool canChange, string? error)
    {
        if (_closing) return;
        _hotkeysPaused = paused; _pauseError = error;
        _pauseHotkeys.Text = paused ? Loc.T("Resume dictation hotkeys") : Loc.T("Pause dictation hotkeys");
        _pauseHotkeys.IsEnabled = canChange;
        RefreshToolTip();
    }

    private void ShowDictationSeparator() => _dictationSeparator.Visibility =
        _recordingAction.Visibility == Visibility.Visible || _cancelProcessing.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;

    // The Recorder's sources come first, so a long dictation status never cuts them off. Windows shows at most 127
    // characters.
    private void RefreshToolTip()
    {
        var status = _pauseError ?? (_hotkeysPaused ? Loc.T("Dictation hotkeys paused. Resume them from the tray menu.") : _dictationStatus);
        var text = _recorderStatus is { } recorder ? recorder + " · " + status : status;
        _icon.ToolTipText = WinUIProfile.DisplayName + " · " + text[..Math.Min(text.Length, 100)];
    }

    internal void SetShutdownState(string status)
    {
        _closing = true;
        _menuWindow.DisableActions();
        _icon.ToolTipText = WinUIProfile.DisplayName + " · " + status;
    }

    internal void UpdateProcessing(bool canCancel)
    {
        if (_closing) return;
        _cancelProcessing.Visibility = canCancel ? Visibility.Visible : Visibility.Collapsed;
        ShowDictationSeparator();
    }

    internal void UpdateRecorder(bool recording, bool canToggle, bool microphone = false, bool systemAudio = false)
    {
        if (_closing) return;
        _recorderAction.Text = recording ? Loc.T("Stop recorder") : Loc.T("Start recorder");
        ((FontIcon)_recorderAction.Icon).Glyph = recording ? "" : "";
        _recorderAction.IsEnabled = canToggle;
        var status = recording ? RecorderIndicator.Status(microphone, systemAudio) : null;
        // A mark that could not be shown is tried again on the next update, even when the status did not change.
        if (status == _recorderStatus && _markShown == Mark) return;
        _recorderStatus = status;
        ShowMark();
        RefreshToolTip();
    }

    private TrayMark Mark => _recorderStatus is not null ? TrayMark.Recorder : _dictating ? TrayMark.Dictation : TrayMark.None;

    // A record button instead of the app icon: red while the Recorder captures audio, as a lasting sign next to the
    // notification, which Do Not Disturb may hold back, and blue during a dictation.
    private void ShowMark()
    {
        var mark = Mark;
        if (mark == _markShown) return;
        try
        {
            var icon = CreateTrayIcon(mark);
            if (!_icon.UpdateIcon(icon))
            {
                icon.Dispose();
                AppDiagnostics.Write("tray.recording-mark.not-updated");
                return;
            }
            _shownIcon?.Dispose();
            _shownIcon = icon;
            _markShown = mark;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The tooltip still names the recording.
            AppDiagnostics.Write("tray.recording-mark.failed", ex);
        }
    }

    private static System.Drawing.Icon CreateTrayIcon(TrayMark mark)
    {
        var size = Math.Max(16, GetSystemMetricsForDpi(SmallIconWidth, GetDpiForSystem()));
        using var source = new System.Drawing.Icon(Path.Join(AppContext.BaseDirectory, "app.ico"), size, size);
        if (mark == TrayMark.None) return (System.Drawing.Icon)source.Clone();
        using var bitmap = source.ToBitmap();
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            // A corner dot was too small to notice in the tray, so the whole icon becomes a record button.
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            graphics.Clear(System.Drawing.Color.Transparent);
            if (mark == TrayMark.Dictation) DrawBars(graphics, bitmap.Width);
            else
            {
            var diameter = bitmap.Width - 1f;
            var ring = Math.Max(1f, bitmap.Width / 10f);
            var x = 0.5f;
            var y = 0.5f;
            using var white = new System.Drawing.SolidBrush(System.Drawing.Color.White);
            using var red = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(232, 17, 35));
            graphics.FillEllipse(white, x, y, diameter, diameter);
            graphics.FillEllipse(red, x + ring, y + ring, diameter - 2 * ring, diameter - 2 * ring);
            }
        }
        var handle = bitmap.GetHicon();
        try
        {
            using var borrowed = System.Drawing.Icon.FromHandle(handle);
            return (System.Drawing.Icon)borrowed.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    // The bars of the app on its blue, as in the dictation view.
    private static void DrawBars(System.Drawing.Graphics graphics, int size)
    {
        using var blue = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(0, 120, 215));
        using var white = new System.Drawing.SolidBrush(System.Drawing.Color.White);
        graphics.FillRectangle(blue, 0, 0, size, size);
        // Whole pixels keep the bars sharp at 16 pixels.
        var thickness = Math.Max(1, (int)Math.Round(size * 0.1));
        var step = Math.Max(thickness + 1, (int)Math.Round(size * 0.18));
        var left = (size - (4 * step + thickness)) / 2;
        graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.None;
        foreach (var (height, index) in new[] { 0.3, 0.52, 0.72, 0.52, 0.3 }.Select((height, index) => (height, index)))
        {
            var pixels = (int)Math.Round(size * height / 2) * 2;
            graphics.FillRectangle(white, left + index * step, (size - pixels) / 2, thickness, pixels);
        }
    }

    private enum TrayMark { None, Recorder, Dictation }

    private const int SmallIconWidth = 49;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    internal void AllowShutdownRetry() => _exitAction.IsEnabled = true;

    // A Windows notification from the tray icon, shown at the bottom right like in TypeWhisper 1.0.
    // Windows keeps it quiet during Do Not Disturb; clicking it runs the latest action.
    internal void ShowNotification(string title, string message, Action clicked)
    {
        if (_closing) return;
        _notificationClicked = clicked;
        _icon.ShowNotification(title, message);
    }

    private static MenuFlyoutItem CreateItem(string text, string glyph, Action action) => new()
    {
        Text = text,
        Command = new TrayCommand(action),
        FontFamily = (FontFamily)Application.Current.Resources["InterfaceFont"],
        FontSize = 14,
        Foreground = new SolidColorBrush(Light ? Rgb(29, 29, 31) : Rgb(244, 247, 250)),
        Icon = new FontIcon
        {
            Glyph = glyph,
            FontSize = 16,
            Width = 16,
            Height = 16,
            Foreground = new SolidColorBrush(Light ? Rgb(72, 72, 76) : Rgb(205, 209, 214)),
        },
    };

    // The menu follows the app theme, which stays fixed for the lifetime of the process.
    internal static bool Light => Application.Current.RequestedTheme == ApplicationTheme.Light;

    private static global::Windows.UI.Color Rgb(byte r, byte g, byte b) => Microsoft.UI.ColorHelper.FromArgb(255, r, g, b);

    private sealed class TrayCommand(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }
}
