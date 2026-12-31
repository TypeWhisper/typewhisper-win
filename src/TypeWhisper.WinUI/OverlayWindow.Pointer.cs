using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using TypeWhisper.WinUI.Platform;
using global::Windows.Graphics;

namespace TypeWhisper.WinUI;

// The pointer over the pill. Its window lets every click through to the app behind, so it hears of no pointer. While the
// pointer is over the pill itself, the window takes the clicks: to move it, to change its size and to read back.
public sealed partial class OverlayWindow
{
    private const double DragThreshold = 4;
    private bool _hovered;
    private PointInt32? _pressed;
    private PointInt32 _pressedWindow;
    private (double Width, int Lines) _pressedArea;
    private double _pressedRoom;
    private bool _dragging, _sizing;
    private int _button;

    /// <summary>The user moved the overlay or changed its size.</summary>
    internal event Action<Func<OverlayPreferences, OverlayPreferences>>? LayoutChosen;

    private void InitializePointer()
    {
        _panel.PointerPressed += (_, e) => Press(_panel, e, false);
        foreach (var grip in _panel.Grips) grip.PointerPressed += (_, e) => Press(grip, e, true);
        _panel.PointerMoved += (_, e) => { if (_pressed is not null) { Drag(); e.Handled = true; } };
        _panel.PointerReleased += (_, e) => { Release(); _panel.ReleasePointerCaptures(); e.Handled = true; };
        // Windows gives the pointer only to the window in front, and the overlay never is. So the button counts, not the capture.
        _panel.PointerCaptureLost += (_, _) => { if (_button == 0) Release(); };
        _panel.PointerWheelChanged += (_, e) =>
        {
            var delta = e.GetCurrentPoint(_panel).Properties.MouseWheelDelta;
            _wheel += delta;
            // A touchpad sends many small steps.
            var lines = _wheel / 40;
            _wheel -= lines * 40;
            if (lines != 0) _panel.ScrollBack(lines);
            e.Handled = true;
        };
    }
    private int _wheel;

    // Called with every frame, and a few times a second while the overlay waits.
    private void FollowPointer()
    {
        if (_pressed is not null)
        {
            if (_button != 0 && !Held(_button)) Release();
            else Drag();
            return;
        }
        SetHovered(_previewVisible && _mode == OverlayMode.Overlay && !IsCorrectionFeedbackVisible
            && NativeMethods.GetCursorPos(out var point) && PillBounds().Contains(point.X, point.Y));
    }

    private void SetHovered(bool hovered)
    {
        if (_hovered == hovered) return;
        _hovered = hovered;
        if (!hovered) { _wheel = 0; EndDrag(); }
        _panel.Hovered = hovered;
        NativeWindowAppearance.MakeNonActivatingToolWindow(this, clicksPassThrough: ClicksPassThrough);
        // Leaving has to show soon, also while nothing else moves.
        if (_restTimer is not null) _restTimer.Interval = RestInterval;
    }

    private bool ClicksPassThrough => _mode != OverlayMode.Minimal && !_hovered;
    private TimeSpan RestInterval => TimeSpan.FromMilliseconds(_pressed is not null ? 15 : _hovered ? 60 : 250);
    private static bool Held(int button) => (NativeMethods.GetAsyncKeyState(button) & 0x8000) != 0;

    // Where the pill is on the desktop, without the room around it.
    private OverlayBounds PillBounds()
    {
        var (position, size) = (AppWindow.Position, AppWindow.Size);
        var edge = (int)Math.Round(OverlayPlacement.Edge * _scale);
        var (width, height) = ((int)Math.Round(_panel.ShownSize.Width * _scale), (int)Math.Round(_panel.ShownSize.Height * _scale));
        return new(_layout.HorizontalIndex switch { 0 => position.X + edge, 2 => position.X + size.Width - edge - width, _ => position.X + (size.Width - width) / 2 },
            _layout.AtTop ? position.Y + edge : position.Y + size.Height - edge - height, width, height);
    }

    private void Press(UIElement on, PointerRoutedEventArgs e, bool sizing)
    {
        if (e.Handled || _pressed is not null || !e.GetCurrentPoint(on).Properties.IsLeftButtonPressed || !NativeMethods.GetCursorPos(out var point)) return;
        e.Handled = true;
        _ = _panel.CapturePointer(e.Pointer);
        // The left button, or the right one for who swapped them. Neither while the app in front runs as administrator.
        _button = Held(1) ? 1 : Held(2) ? 2 : 0;
        _pressed = point; _pressedWindow = AppWindow.Position; _pressedArea = (_panel.WithText, _layout.Lines);
        _sizing = sizing;
        if (_restTimer is not null) _restTimer.Interval = RestInterval;
        if (!sizing) return;
        _panel.Sizing = true;
        // One large window for all sizes: moving its edges with every step would let the pill tremble.
        var work = WorkArea();
        var (pill, room) = (PillBounds(), RoomFor(work, _layout));
        var width = Math.Min((int)Math.Round((OverlayPreferences.MaximumTextWidth + 2 * OverlayPlacement.Edge) * _scale), work.Width * 2);
        var height = (int)Math.Round((Math.Min(room, _panel.HeightFor(OverlayPreferences.MaximumLines)) + 2 * OverlayPlacement.Edge) * _scale);
        var edge = (int)Math.Round(OverlayPlacement.Edge * _scale);
        AppWindow.MoveAndResize(new RectInt32(_layout.HorizontalIndex switch { 0 => pill.X - edge, 2 => pill.Right + edge - width, _ => pill.X + (pill.Width - width) / 2 },
            _layout.AtTop ? pill.Y - edge : pill.Bottom + edge - height, width, height));
        _pressedRoom = _layout.Place is null ? work.Width / _scale - 2 * OverlayPlacement.Edge : OverlayPlacement.RoomAround(work, pill, _scale);
        _panel.Tallest = height / _scale - 2 * OverlayPlacement.Edge;
        _panel.Widest = _pressedRoom;
    }

    private void Drag()
    {
        if (_pressed is not { } start || !NativeMethods.GetCursorPos(out var point)) return;
        var (dx, dy) = (point.X - start.X, point.Y - start.Y);
        if (!_dragging && Math.Max(Math.Abs(dx), Math.Abs(dy)) < DragThreshold * _scale) return;
        _dragging = true;
        if (!_sizing) { AppWindow.Move(new PointInt32(_pressedWindow.X + dx, _pressedWindow.Y + dy)); return; }
        var (width, lines) = Resized(dx, dy);
        _panel.SetTextArea(width, lines);
    }

    private (double Width, int Lines) Resized(int dx, int dy) => OverlayPlacement.Resize(_pressedArea.Width, _pressedArea.Lines, _layout.HorizontalIndex, _layout.AtTop,
        dx / _scale, dy / _scale, _panel.Line, _pressedRoom);

    private void Release()
    {
        if (_pressed is not { } start) return;
        // The last way since the frame before.
        Drag();
        var (dragged, sizing) = (_dragging && NativeMethods.GetCursorPos(out _), _sizing);
        _ = NativeMethods.GetCursorPos(out var point);
        var pill = PillBounds();
        EndDrag();
        if (dragged && sizing)
        {
            var (width, lines) = Resized(point.X - start.X, point.Y - start.Y);
            LayoutChosen?.Invoke(layout => layout with { TextWidth = width, Lines = lines });
        }
        else if (dragged)
        {
            var work = WorkArea();
            var scale = _scale;
            LayoutChosen?.Invoke(layout => OverlayPlacement.Drop(work, pill, layout, scale));
        }
        // Without a new choice the window goes back to its size.
        if (sizing && !_closed && _previewVisible) SetMode(_mode, Area());
    }

    private void EndDrag()
    {
        _pressed = null;
        _dragging = false;
        if (_restTimer is not null) _restTimer.Interval = RestInterval;
        if (!_sizing) return;
        _sizing = false;
        _panel.Sizing = false;
    }

    private DisplayArea Area() => DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
    private OverlayBounds WorkArea() => Bounds(Area());
    private static OverlayBounds Bounds(DisplayArea area) => new(area.WorkArea.X, area.WorkArea.Y, area.WorkArea.Width, area.WorkArea.Height);

    // How high the pill can get from where it stands.
    private double RoomFor(OverlayBounds work, OverlayPreferences layout) =>
        (layout.Place is { } place ? work.Height * (place.AtTop ? 1 - place.Y : place.Y) / _scale - OverlayPlacement.Edge : work.Height / _scale - 2 * OverlayPlacement.Edge);
}
