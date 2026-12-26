using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using TypeWhisper.Presentation;
using global::Windows.Graphics;

namespace TypeWhisper.WinUI;

// The window itself: the buttons of Windows on our own title bar, and the place and size the user gave it.
public sealed partial class SettingsWindow
{
    private const double DefaultWidth = 1120, DefaultHeight = 860, MinimumWidth = 740, MinimumHeight = 520;
    // Reproducible logical-viewport test, deliberately not an OS DPI override.
    private static readonly bool SmallWindow = Environment.GetCommandLineArgs().Contains("--settings-small");
    private static string PlacementPath => WinUIProfile.DataPath("settings-window.json");
    private WindowPlacement? _placement, _savedPlacement;
    private bool _placing;

    private OverlappedPresenter? Overlapped => AppWindow.Presenter as OverlappedPresenter;

    private void BuildFrame()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(SettingsDragRegion);
        NativeWindowAppearance.ApplyAppTitleBar(this);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "app.ico"));
        var small = SmallWindowButton.Create(async () =>
        {
            // An answer that keeps this window open keeps the small one closed.
            var closed = false;
            void Left(object sender, WindowEventArgs args) => closed = true;
            Closed += Left;
            await RequestCloseAsync();
            Closed -= Left;
            if (closed) SmallRequested?.Invoke();
        });
        _small = small;
        _dictate.Requested += state => DictationRequested?.Invoke(state);
        TitleButtons.Children.Add(_dictate); TitleButtons.Children.Add(small);
        small.LayoutUpdated += LetTitleBarBeClicked;
        // It comes with every layout on this thread, also in other windows and after this one closed.
        this.WhenClosed(() => small.LayoutUpdated -= LetTitleBarBeClicked);
        PaintCaption();
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidPositionChange || args.DidSizeChange || args.DidPresenterChange) RememberPlacement();
        };
        // Saved when the user turns to another window too, because the app can end without closing this one.
        this.WhenActivated((_, args) => { if (args.WindowActivationState == WindowActivationState.Deactivated) SavePlacement(); });
        SettingsRoot.SizeChanged += (_, e) => PagesPanel.Width = e.NewSize.Width < 900 ? 200 : 236;
    }

    /// <summary>Raised after the window closed for the small one.</summary>
    internal event Action? SmallRequested;
    /// <summary>The user pressed the button that starts and stops a dictation; the state says what it stands for.</summary>
    internal event Action<DictationReadiness>? DictationRequested;
    private readonly DictationButton _dictate = new();
    private HandCursorButton? _small;
    private RectInt32[] _titleBarRegions = [];

    // The title bar takes every click in its row but the ones in these regions.
    private void LetTitleBarBeClicked(object? sender, object args)
    {
        if (SettingsRoot.XamlRoot is not { } root || _small is not { } small) return;
        var regions = new FrameworkElement[] { _dictate, small, SearchFrame }.Where(part => part.ActualWidth > 0 && part.Parent is FrameworkElement { Visibility: Visibility.Visible } && part.Visibility == Visibility.Visible)
            .Select(part => SmallWindowButton.Region(part, root.RasterizationScale)).ToArray();
        if (regions.SequenceEqual(_titleBarRegions)) return;
        _titleBarRegions = regions;
        Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
            .SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Passthrough, regions);
    }

    // The buttons lie on the page, or on the blue stage of setup.
    private void PaintCaption()
    {
        var bar = AppWindow.TitleBar;
        var glyph = Look.Color(SetupHost.Child is null && SettingsBody.Visibility == Visibility.Visible ? "TextBrush" : "OnStageBrush");
        var clear = global::Windows.UI.Color.FromArgb(0, glyph.R, glyph.G, glyph.B);
        bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = clear;
        bar.ButtonForegroundColor = bar.ButtonHoverForegroundColor = bar.ButtonPressedForegroundColor = bar.ButtonInactiveForegroundColor = glyph;
        bar.ButtonHoverBackgroundColor = clear with { A = 28 };
        bar.ButtonPressedBackgroundColor = clear with { A = 48 };
        if (_small is { } small) small.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(glyph);
        // Setup has its own way out.
        TitleButtons.Visibility = SetupHost.Child is null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Brings the window to the front. It opens where the user left it, or in the middle of the display in use.</summary>
    internal void ShowOn(DisplayArea area)
    {
        if (!AppWindow.IsVisible) Place(area);
        else if (Overlapped is { State: OverlappedPresenterState.Minimized } minimized) minimized.Restore();
        AppWindow.Show();
        Activate();
    }

    private void Place(DisplayArea area)
    {
        _placing = true;
        try
        {
            var saved = SmallWindow ? null : WindowPlacement.Read(PlacementPath);
            var bounds = saved?.Fit(Displays()) ?? WindowPlacement.Center(WorkArea(area), SmallWindow ? 740 : DefaultWidth, SmallWindow ? 560 : DefaultHeight);
            // First on the display, because the size in pixels depends on its scaling.
            AppWindow.Move(new PointInt32(bounds.X, bounds.Y));
            AppWindow.MoveAndResize(new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
            _placement = WindowPlacement.From(bounds, Scale, false);
            _savedPlacement = saved;
            LimitSize();
            if (saved is { Maximized: true }) Overlapped?.Maximize();
        }
        finally { _placing = false; }
        RememberPlacement();
    }

    private double Scale => NativeWindowAppearance.Scale(this);

    private void LimitSize()
    {
        var (width, height) = ((int)(MinimumWidth * Scale), (int)(MinimumHeight * Scale));
        if (Overlapped is not { } presenter || presenter.PreferredMinimumWidth == width && presenter.PreferredMinimumHeight == height) return;
        presenter.PreferredMinimumWidth = width;
        presenter.PreferredMinimumHeight = height;
    }

    private void RememberPlacement()
    {
        if (_placing || Overlapped is not { } presenter || !AppWindow.IsVisible) return;
        LimitSize();
        // A maximized window goes back to the size it had before.
        if (presenter.State == OverlappedPresenterState.Maximized) _placement = _placement is null ? null : _placement with { Maximized = true };
        else if (presenter.State == OverlappedPresenterState.Restored)
            _placement = WindowPlacement.From(new(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height), Scale, false);
    }

    private void SavePlacement()
    {
        if (SmallWindow || _placement is null || _placement == _savedPlacement) return;
        _savedPlacement = _placement;
        _placement.Save(PlacementPath);
    }

    private static DisplayWorkArea WorkArea(DisplayArea area) =>
        new(area.WorkArea.X, area.WorkArea.Y, area.WorkArea.Width, area.WorkArea.Height, NativeWindowAppearance.Scale(area));

    private static List<DisplayWorkArea> Displays()
    {
        var found = DisplayArea.FindAll();
        var displays = new List<DisplayWorkArea>();
        // The list can only be read by index; enumerating it throws.
        for (var i = 0; i < found.Count; i++) displays.Add(WorkArea(found[i]));
        return displays;
    }
}
