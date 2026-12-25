using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

/// <summary>
/// Shortcuts drawn as keys. While <see cref="Listening"/> is on, each key lights up as long as it is really held, no
/// matter which part of Windows takes the key press.
/// </summary>
internal sealed class KeyCaps : UserControl
{
    private const int ShownShortcuts = 2;
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly List<List<Cap>> _shortcuts = [];
    private readonly double _size;
    private DispatcherQueueTimer? _timer;
    private bool _listening;

    private sealed class Cap(Border border, TextBlock text, int[] keys)
    {
        internal int[] Keys { get; } = keys;
        internal bool Down { get; private set; }

        internal void Show(bool down)
        {
            if (Down == down) return;
            Down = down;
            border.Background = Look.Brush(down ? "SelectionFillBrush" : "SurfaceBrush");
            border.BorderBrush = Look.Brush(down ? "SelectionFillBrush" : "ControlBorderBrush");
            text.Foreground = Look.Brush(down ? "OnSelectionBrush" : "TextBrush");
        }
    }

    /// <summary>Raised once each time a whole shortcut is held.</summary>
    internal event Action? Pressed;

    internal KeyCaps(double size = 60)
    {
        _size = size;
        IsTabStop = false;
        Content = _row;
        Loaded += (_, _) => Poll();
        Unloaded += (_, _) => _timer?.Stop();
    }

    /// <summary>Whether the keys show that they are pressed.</summary>
    internal bool Listening { set { _listening = value; Poll(); } }

    /// <summary>Shows the first shortcuts of a comma-separated list.</summary>
    internal void Show(string shortcuts)
    {
        _row.Children.Clear(); _shortcuts.Clear();
        var all = ShortcutRules.Split(shortcuts);
        foreach (var shortcut in all.Take(ShownShortcuts))
        {
            if (_shortcuts.Count > 0) _row.Children.Add(Between(Loc.T("or"), 14));
            var caps = new List<Cap>();
            foreach (var part in shortcut.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                if (caps.Count > 0) _row.Children.Add(Between("+", 6));
                caps.Add(Add(part));
            }
            _shortcuts.Add(caps);
        }
        AutomationProperties.SetName(this, string.Join(", ", all.Select(shortcut => ShortcutKeys.Display(shortcut, ShortcutKeys.LayoutCharacter))));
    }

    private Cap Add(string part)
    {
        var label = ShortcutKeys.Label(part, ShortcutKeys.LayoutCharacter);
        var text = Look.Text(label, Math.Round(_size * 0.3));
        text.TextWrapping = TextWrapping.NoWrap;
        text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        text.HorizontalAlignment = HorizontalAlignment.Center; text.VerticalAlignment = VerticalAlignment.Center;
        var border = new Border
        {
            Child = text, MinWidth = _size, Height = _size, Padding = new Thickness(_size * 0.24, 0, _size * 0.24, 0),
            CornerRadius = new CornerRadius(_size * 0.2), Background = Look.Brush("SurfaceBrush"),
            BorderBrush = Look.Brush("ControlBorderBrush"), BorderThickness = new Thickness(1, 1, 1, 3)
        };
        AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw);
        _row.Children.Add(border);
        return new(border, text, Codes(part));
    }

    private TextBlock Between(string text, double margin)
    {
        var between = Look.Text(text, Math.Round(_size * 0.3), "MutedBrush");
        between.Margin = new Thickness(margin, 0, margin, 0); between.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetAccessibilityView(between, AccessibilityView.Raw);
        return between;
    }

    private static int[] Codes(string part) => part.ToUpperInvariant() switch
    {
        "CTRL" or "CONTROL" => [0x11], "SHIFT" => [0x10], "ALT" => [0x12], "WIN" => [0x5B, 0x5C],
        _ => ShortcutKeys.TryParse(part, out var key) ? [key] : []
    };

    /// <summary>Whether the user is in the window with these keys.</summary>
    internal bool InFront => IsLoaded && XamlRoot?.ContentIslandEnvironment is { } island
        && Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId) == NativeMethods.GetForegroundWindow();

    private void Poll()
    {
        if (!_listening || !IsLoaded) { _timer?.Stop(); return; }
        if (_timer is null)
        {
            _timer = DispatcherQueue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(30);
            _timer.Tick += (_, _) => Read();
        }
        _timer.Start();
    }

    // A shortcut that Windows or the keyboard hook takes reaches no control, so the state of the keys is read instead.
    private void Read()
    {
        var inFront = InFront;
        foreach (var caps in _shortcuts)
        {
            var before = caps.All(cap => cap.Down);
            foreach (var cap in caps) cap.Show(inFront && cap.Keys.Any(key => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0));
            if (!before && caps.Count > 0 && caps.All(cap => cap.Down)) Pressed?.Invoke();
        }
    }
}
