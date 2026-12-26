using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using global::Windows.Foundation;
using global::Windows.UI;

namespace TypeWhisper.WinUI;

/// <summary>What leads the status line of the overlay.</summary>
internal enum OverlayMark { None, App, Dot, Paused, Done, Warning, Error }

/// <summary>What the overlay says now. A message replaces the status line, whatever the user put there.</summary>
/// <param name="Status">Short words at the end of the line, such as while the text is written.</param>
/// <param name="Busy">Whether something is being worked on.</param>
internal sealed record OverlayContent(OverlayMark Mark, OverlayWidget Left = OverlayWidget.None, OverlayWidget Right = OverlayWidget.None,
    string Status = "", bool Busy = false, string Message = "", string Transcript = "");

/// <summary>
/// The floating pill that shows a dictation, with the live text above its status line, or below at the top of the screen.
/// It stands in a window that stays the same size, so growing never moves that window.
/// </summary>
internal sealed class OverlayPanel : UserControl
{
    internal const double Edge = 20, MaxHeightInWindow = 260, Narrow = 280, Wide = 400, BarHeight = 48;
    private const double Inset = 20, TextInset = 14, Radius = 24, IconSize = 18, Lines = 5;
    // The spring of the macOS indicator: response 0.38 s, damping 0.78.
    private const double SpringPeriod = 0.38, SpringDamping = 0.78;
    // Lines that are laid out although only the last ones show. More would cost time with every new word.
    private const int KeptLines = 24;
    private static readonly Color Red = Color.FromArgb(255, 255, 69, 58), Amber = Color.FromArgb(255, 244, 188, 106), Green = Color.FromArgb(255, 50, 190, 90);

    private readonly Grid _shell = new() { Width = Narrow, Height = BarHeight };
    private readonly OverlayShadow _shadow = new();
    private readonly Border _surface = new() { CornerRadius = new CornerRadius(Radius), BorderThickness = new Thickness(1) };
    private bool _glassIsLight, _glassIsSolid;
    private readonly SystemBackdropElement _glass = new() { CornerRadius = new CornerRadius(Radius), Visibility = Visibility.Collapsed };
    private readonly Grid _content = new();
    private readonly Grid _textHost = new();
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0.85 };
    private readonly Grid _bar = new() { MinHeight = BarHeight, Padding = new Thickness(Inset, 0, Inset, 0), ColumnSpacing = 12 };
    private readonly Grid _mark = new() { MinHeight = IconSize, VerticalAlignment = VerticalAlignment.Center };
    private readonly Slot _left = new(HorizontalAlignment.Left), _right = new(HorizontalAlignment.Right);
    private readonly TextBlock _details = Words(10, 0.6), _status = Words(12, 0.7), _message = Words(13, 1);
    private readonly ProgressRing _busy = new() { Width = 14, Height = 14, MinWidth = 0, MinHeight = 0, IsActive = false, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _end = new() { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _saved = new() { Spacing = 3, Padding = new Thickness(Inset, 12, Inset, 12), Visibility = Visibility.Collapsed };
    private readonly TextBlock _savedTitle = Words(12, 0.7), _savedText = Words(13, 1);
    private readonly Border _savedTime = new() { Height = 2, CornerRadius = new CornerRadius(1), Margin = new Thickness(0, 5, 0, 0), RenderTransformOrigin = new Point(0, 0.5) };
    private readonly ScaleTransform _savedLeft = new();
    private readonly SolidColorBrush _ink = new(Microsoft.UI.Colors.White);
    private readonly RectangleGeometry _contentClip = new(), _textClip = new();
    private OverlayContent _shown = new(OverlayMark.None);
    private ImageSource? _icon;
    private bool _atTop;
    private string _said = "";
    private int _gone;
    private Spring _width = new(Narrow), _height = new(BarHeight);
    private long _stepped;

    internal OverlayPanel()
    {
        IsTabStop = false; IsHitTestVisible = false;
        _message.TextWrapping = TextWrapping.Wrap; _message.TextTrimming = TextTrimming.CharacterEllipsis; _message.MaxLines = 8; _message.MaxHeight = MaxHeightInWindow - 20; _message.FontWeight = FontWeights.Medium;
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Assertive);
        AutomationProperties.SetName(_text, Loc.T("Live transcript text"));
        foreach (var text in new[] { _text, _details, _status, _message, _savedTitle, _savedText, _left.Text, _right.Text }) text.Foreground = _ink;
        _busy.Foreground = _savedTime.Background = _ink;
        _end.Children.Add(_status); _end.Children.Add(_busy);
        _bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); _bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _bar.ColumnDefinitions.Add(new()); _bar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _details.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(_left.Host, 1); Grid.SetColumn(_details, 2); Grid.SetColumn(_right.Host, 3); Grid.SetColumn(_end, 3);
        Grid.SetColumn(_message, 1); Grid.SetColumnSpan(_message, 3);
        foreach (var part in new FrameworkElement[] { _mark, _left.Host, _details, _right.Host, _end, _message }) _bar.Children.Add(part);
        _savedTime.RenderTransform = _savedLeft;
        _savedText.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetLiveSetting(_saved, AutomationLiveSetting.Polite);
        _saved.Children.Add(_savedTitle); _saved.Children.Add(_savedText); _saved.Children.Add(_savedTime);
        _textHost.Children.Add(_text);
        _content.Clip = _contentClip; _textHost.Clip = _textClip;
        _content.RowDefinitions.Add(new()); _content.RowDefinitions.Add(new());
        _content.Children.Add(_textHost); _content.Children.Add(_bar); _content.Children.Add(_saved);
        Grid.SetRowSpan(_saved, 2);
        foreach (var part in new UIElement[] { _shadow, _glass, _surface, _content }) _shell.Children.Add(part);
        Content = new Grid { Children = { _shell } };
        ApplyDesign(OverlayDesign.Classic);
        Place(false, 1);
    }

    /// <summary>The height on the screen once it stopped growing, in device-independent pixels.</summary>
    internal double ShownHeight => _height.Target;

    /// <summary>The picture of the app the text goes to, or null when Windows has none.</summary>
    internal ImageSource? Icon { set { _icon = value; ShowMark(_shown.Mark); } }

    internal string Details
    {
        set
        {
            if (_details.Text == value) return;
            // Its place is there from the start; only its coming and going changes the width.
            var arrange = _details.Text.Length == 0 || value.Length == 0;
            _details.Text = value;
            if (arrange) Arrange();
        }
    }

    internal double TextSize
    {
        set { _text.FontSize = value; _text.LineHeight = Math.Round(value * 1.45); _text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight; Arrange(); }
    }

    /// <summary>Which side of the window the pill keeps to while it grows.</summary>
    internal void Place(bool atTop, int horizontal)
    {
        _atTop = atTop;
        _shell.VerticalAlignment = atTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        _shell.HorizontalAlignment = horizontal switch { 0 => HorizontalAlignment.Left, 2 => HorizontalAlignment.Right, _ => HorizontalAlignment.Center };
        _shell.Margin = new Thickness(Edge);
        _content.RowDefinitions[atTop ? 0 : 1].Height = GridLength.Auto;
        _content.RowDefinitions[atTop ? 1 : 0].Height = new GridLength(1, GridUnitType.Star);
        Grid.SetRow(_bar, atTop ? 0 : 1); Grid.SetRow(_textHost, atTop ? 1 : 0);
    }

    internal void ApplyDesign(OverlayDesign design)
    {
        var contrast = Look.HighContrast;
        var light = design == OverlayDesign.Light || design == OverlayDesign.Glass && WindowsIsLight;
        RequestedTheme = light ? ElementTheme.Light : ElementTheme.Dark;
        _content.HighContrastAdjustment = ElementHighContrastAdjustment.None;
        _ink.Color = contrast ? Look.Color("TextBrush") : light ? Color.FromArgb(255, 20, 20, 22) : Microsoft.UI.Colors.White;
        _surface.Background = new SolidColorBrush(contrast ? Look.Color("InkBrush") : design switch
        {
            OverlayDesign.Glass => Color.FromArgb(light ? (byte)70 : (byte)50, light ? (byte)255 : (byte)28, light ? (byte)255 : (byte)32, light ? (byte)255 : (byte)40),
            OverlayDesign.Light => Color.FromArgb(245, 249, 250, 251),
            _ => Color.FromArgb(217, 0, 0, 0)
        });
        _surface.BorderBrush = new SolidColorBrush(contrast ? Look.Color("TextBrush") : design switch
        {
            OverlayDesign.Glass when !_glassIsSolid => Color.FromArgb(light ? (byte)150 : (byte)60, 255, 255, 255),
            _ when light => Color.FromArgb(26, 0, 0, 0),
            _ => Color.FromArgb(38, 255, 255, 255)
        });
        var glass = design == OverlayDesign.Glass && !contrast;
        _glass.Visibility = glass ? Visibility.Visible : Visibility.Collapsed;
        if (!glass) _glass.SystemBackdrop = null;
        else if (_glass.SystemBackdrop is null || _glassIsLight != light) _glass.SystemBackdrop = new OverlayGlass(_glassIsLight = light, GlassIsSolid);
        // Glass shows what is behind it, and a shadow under it would show too. The plain colour Windows puts in its place
        // while it saves energy needs one, and the edge of the other designs, or it is lost on a page of the same colour.
        _shadow.Strength = contrast || glass && !_glassIsSolid ? 0 : light ? 0.15f : 0.3f;
        _left.Ink = _right.Ink = _ink.Color;
        ShowMark(_shown.Mark);
    }

    // Windows can change this at any time, and tells it on a thread of its own.
    private void GlassIsSolid(bool solid) => DispatcherQueue.TryEnqueue(() =>
    {
        if (_glass.Visibility != Visibility.Visible || _glassIsSolid == solid) return;
        _glassIsSolid = solid;
        ApplyDesign(OverlayDesign.Glass);
    });

    /// <summary>Glass follows Windows, not the theme of the app.</summary>
    private static bool WindowsIsLight =>
        new global::Windows.UI.ViewManagement.UISettings().GetColorValue(global::Windows.UI.ViewManagement.UIColorType.Background) is { R: > 127 };

    internal void Show(OverlayContent content)
    {
        _saved.Visibility = Visibility.Collapsed;
        _bar.Visibility = Visibility.Visible;
        if (_shown == content) return;
        var words = _shown.Transcript != content.Transcript;
        var rest = _shown with { Transcript = content.Transcript } != content;
        if (rest)
        {
            var message = content.Message.Length > 0;
            if (_shown.Mark != content.Mark) ShowMark(content.Mark);
            _message.Text = content.Message; _message.Visibility = Seen(message);
            _left.Show(message ? OverlayWidget.None : content.Left); _right.Show(message ? OverlayWidget.None : content.Right);
            _status.Text = content.Status; _status.Visibility = Seen(content.Status.Length > 0);
            _busy.IsActive = content.Busy; _busy.Visibility = Seen(content.Busy);
            _end.Visibility = Seen(!message && (content.Busy || content.Status.Length > 0));
        }
        // The last words stay readable while the pill closes.
        if (words && content.Transcript.Length > 0) Say(content.Transcript);
        _shown = content;
        Arrange();
    }

    /// <summary>What the words of a slot are now; the bars and the picture of an app take none.</summary>
    internal void ShowSlots(string left, string right)
    {
        if (_left.Say(left) | _right.Say(right)) Arrange();
    }

    /// <summary>The corrections TypeWhisper learned, and how much of their time is left.</summary>
    internal void ShowSaved(string title, string text)
    {
        _savedTitle.Text = title; _savedText.Text = text; _savedLeft.ScaleX = 1;
        _shown = new(OverlayMark.None);
        _bar.Visibility = Visibility.Collapsed; _saved.Visibility = Visibility.Visible;
        Arrange();
    }

    /// <summary>Whether nobody calls <see cref="Step"/>, so a new size applies at once.</summary>
    internal bool Still { private get; set; }

    internal double SavedTimeLeft { set => _savedLeft.ScaleX = value; }

    /// <summary>How loud the voice is, from 0 to 1. Called once per frame while something is recorded.</summary>
    internal void Level(float level) { _left.Level(level); _right.Level(level); }

    /// <summary>Whether the bars move. Paused bars rest as dots.</summary>
    internal bool Listening { set => _left.Listening = _right.Listening = value; }

    // Leaves out lines that went out at the top long ago. The cut is where a line starts, so the ones that show break as before.
    private void Say(string text)
    {
        if (_gone > text.Length || !text.AsSpan(0, _gone).SequenceEqual(_said.AsSpan(0, _gone))) _gone = 0;
        var line = _text.LineHeight * TextScale;
        if (_text.ActualHeight > KeptLines * line && _text.Text.AsSpan().IndexOfAny('\n', '\r') < 0)
        {
            var above = _text.ActualHeight - (Lines + 2.5) * line;
            var (low, high) = (0, _text.Text.Length);
            while (low < high)
            {
                var middle = (low + high) / 2;
                // The text starts one position after the start of the block.
                if (_text.ContentStart.GetPositionAtOffset(middle + 1, LogicalDirection.Forward)?.GetCharacterRect(LogicalDirection.Forward).Top >= above) high = middle;
                else low = middle + 1;
            }
            // Not what was corrected since.
            if (_gone + low <= text.Length && text.AsSpan(0, _gone + low).SequenceEqual(_said.AsSpan(0, _gone + low))) _gone += low;
        }
        _said = text;
        _text.Text = text[_gone..];
    }

    // The size the content needs. The first words open the text; from then on it grows line by line.
    private void Arrange()
    {
        double width, height;
        if (_saved.Visibility == Visibility.Visible)
        {
            _saved.Measure(new(Wide, double.PositiveInfinity));
            (width, height) = (Math.Max(340, _saved.DesiredSize.Width), Math.Max(BarHeight, _saved.DesiredSize.Height));
        }
        else
        {
            var text = _shown.Transcript.Length > 0;
            _bar.Padding = new Thickness(Inset, _shown.Message.Length > 0 ? 10 : 0, Inset, _shown.Message.Length > 0 ? 10 : 0);
            _bar.Measure(new(Wide, double.PositiveInfinity));
            width = text ? Wide : Math.Clamp(Math.Ceiling(_bar.DesiredSize.Width), Narrow, Wide);
            height = Math.Max(BarHeight, Math.Ceiling(_bar.DesiredSize.Height));
            _text.Width = Wide - 2 * Inset;
            // Below the status line of a pill at the top the text needs its distance from the end instead.
            _text.Margin = _atTop ? new Thickness(Inset, 2, Inset, TextInset) : new Thickness(Inset, TextInset, Inset, 2);
            _text.Measure(new(_text.Width, double.PositiveInfinity));
            var line = _text.LineHeight * TextScale;
            // Whole lines only: an older one leaves completely. Large text shows fewer of them.
            var full = Math.Clamp(Math.Floor((MaxHeightInWindow - height - TextInset - 2) / line), 1, Lines) * line;
            var room = Math.Min(Math.Ceiling(_text.DesiredSize.Height - TextInset - 2), full);
            if (text) height += room + TextInset + 2;
            _textHost.Padding = default;
        }
        _width.Target = width; _height.Target = height;
        if (!Look.Motion || !_open || Still) { _width.Rest(); _height.Rest(); Resize(); }
    }

    private static double TextScale => new global::Windows.UI.ViewManagement.UISettings().TextScaleFactor;
    private bool _open;

    /// <summary>Lets the pill appear, or forgets the size it had when it goes.</summary>
    internal bool Open
    {
        set
        {
            _open = value;
            _width.Rest(); _height.Rest(); Resize();
            if (!value) { _shown = new(OverlayMark.None); _text.Text = _said = ""; _gone = 0; _busy.IsActive = false; Listening = false; return; }
            Appear();
        }
    }

    /// <summary>Moves the size on. Costs nothing once it stands still.</summary>
    internal void Step()
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = Math.Min((now - _stepped) / (double)Stopwatch.Frequency, 0.05);
        _stepped = now;
        if (_width.Move(seconds) | _height.Move(seconds)) Resize();
    }

    private void Resize()
    {
        _shell.Width = _width.Value; _shell.Height = _height.Value;
        // The text keeps its own width and is cut at the pill, so no line breaks differently while it grows.
        _contentClip.Rect = new(0, 0, _width.Value, _height.Value);
        var room = Math.Max(0, _height.Value - _bar.DesiredSize.Height);
        _textHost.Opacity = Math.Clamp(room / 30, 0, 1);
        // Lines that no longer fit go out at the top.
        _textClip.Rect = new(0, _atTop ? 0 : TextInset - 2, Wide, Math.Max(0, room - (_atTop ? 0 : TextInset - 2)));
    }

    private void Appear()
    {
        _stepped = Stopwatch.GetTimestamp();
        var visual = ElementCompositionPreview.GetElementVisual(_shell);
        if (!Look.Motion) { visual.Opacity = 1; visual.Scale = Vector3.One; return; }
        var compositor = visual.Compositor;
        visual.CenterPoint = new((float)_width.Value / 2, _atTop ? 0 : (float)_height.Value, 0);
        visual.Scale = new(0.92f, 0.92f, 1);
        var grow = compositor.CreateSpringVector3Animation();
        grow.FinalValue = Vector3.One; grow.Period = TimeSpan.FromSeconds(SpringPeriod / (2 * Math.PI) * 2); grow.DampingRatio = (float)SpringDamping;
        visual.StartAnimation("Scale", grow);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.Duration = TimeSpan.FromMilliseconds(140); fade.InsertKeyFrame(0, 0); fade.InsertKeyFrame(1, 1);
        visual.StartAnimation("Opacity", fade);
    }

    private void ShowMark(OverlayMark mark)
    {
        _mark.Children.Clear();
        _mark.Visibility = Seen(mark != OverlayMark.None);
        UIElement? part = mark switch
        {
            OverlayMark.App when _icon is not null => AppPicture(_icon),
            OverlayMark.App or OverlayMark.Dot => new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 8, Height = 8, Margin = new Thickness(5), Fill = new SolidColorBrush(Red) },
            OverlayMark.Paused => Sign("\uE769", Amber),
            OverlayMark.Done => Sign("\uE73E", Green),
            OverlayMark.Warning => Sign("\uE7BA", Amber),
            OverlayMark.Error => Sign("\uEA39", Red),
            _ => null
        };
        if (part is not null) { AutomationProperties.SetAccessibilityView(part, AccessibilityView.Raw); _mark.Children.Add(part); }
        _left.Icon = _right.Icon = _icon;
    }

    private static Border AppPicture(ImageSource source) => new()
    {
        Width = IconSize, Height = IconSize, CornerRadius = new CornerRadius(4), Child = new Image { Source = source, Stretch = Stretch.Uniform }
    };

    private static FontIcon Sign(string glyph, Color color) => new() { Glyph = glyph, FontSize = 16, Foreground = new SolidColorBrush(color) };

    private static Visibility Seen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;

    private static TextBlock Words(double size, double opacity) => new()
    {
        FontSize = size, Opacity = opacity, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center
    };

    /// <summary>One of the two places the user fills.</summary>
    private sealed class Slot
    {
        private readonly VoiceBars _bars = new() { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        private readonly Border _picture = new() { VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        private OverlayWidget _widget;

        internal Grid Host { get; } = new() { Visibility = Visibility.Collapsed };
        internal TextBlock Text { get; } = Words(12, 0.8);

        internal Slot(HorizontalAlignment side)
        {
            Host.HorizontalAlignment = side;
            Text.FontWeight = FontWeights.Medium; Text.TextTrimming = TextTrimming.CharacterEllipsis; Text.MaxWidth = 150;
            // Digits of one width, so the time does not tremble.
            Microsoft.UI.Xaml.Documents.Typography.SetNumeralAlignment(Text, FontNumeralAlignment.Tabular);
            Host.Children.Add(_bars); Host.Children.Add(_picture); Host.Children.Add(Text);
        }

        internal Color Ink { set => _bars.Ink = value; }
        internal ImageSource? Icon { set => _picture.Child = value is null ? null : AppPicture(value); }
        internal bool Listening { set => _bars.Listening = value && _widget == OverlayWidget.Waveform; }
        internal void Level(float level) { if (_widget == OverlayWidget.Waveform) _bars.Level(level); }

        internal void Show(OverlayWidget widget)
        {
            _widget = widget;
            Host.Visibility = Seen(widget != OverlayWidget.None);
            _bars.Visibility = Seen(widget == OverlayWidget.Waveform);
            _picture.Visibility = Seen(widget == OverlayWidget.AppIcon);
            Text.Visibility = Seen(widget is not (OverlayWidget.None or OverlayWidget.Waveform or OverlayWidget.AppIcon));
        }

        /// <returns>Whether the words need another place now.</returns>
        internal bool Say(string words)
        {
            if (Text.Text == words) return false;
            var resized = Text.Text.Length != words.Length;
            Text.Text = words;
            return resized;
        }
    }

    // A damped spring for one length. It ends exactly at its target.
    private struct Spring(double value)
    {
        private double _speed;
        internal double Value { get; private set; } = value;
        internal double Target { get; set; } = value;

        internal void Rest() => (Value, _speed) = (Target, 0);

        internal bool Move(double seconds)
        {
            if (Value == Target && _speed == 0) return false;
            const double pull = 2 * Math.PI / SpringPeriod;
            // Small steps keep the spring calm when a frame came late.
            for (var left = seconds; left > 0; left -= 0.004)
            {
                var step = Math.Min(left, 0.004);
                _speed += (pull * pull * (Target - Value) - 2 * SpringDamping * pull * _speed) * step;
                Value += _speed * step;
            }
            if (Math.Abs(Target - Value) < 0.2 && Math.Abs(_speed) < 4) Rest();
            return true;
        }
    }
}
