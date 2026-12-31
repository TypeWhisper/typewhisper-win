using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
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
    internal const double Narrow = 280, BarHeight = 48;
    private const double Wide = 400, MessageHeight = 240, Inset = 20, TextInset = 14, Radius = 24, IconSize = 18;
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
    // A canvas, so the text can stand higher than the room it shows in.
    private readonly Canvas _textHost = new();
    private readonly TranslateTransform _shift = new();
    private readonly TextBlock _text = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    // The highest line fades while there is more above it.
    private readonly SolidColorBrush _faint = new();
    private readonly TextHighlighter _fading = new();
    private readonly Border _handle, _thumb, _corner = new() { Width = 12, Height = 12, Opacity = 0.55 };
    private readonly ResizeHandleGrid _rightGrip = new(InputSystemCursorShape.SizeNortheastSouthwest), _leftGrip = new(InputSystemCursorShape.SizeNorthwestSoutheast);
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
    private Spring _width = new(Narrow), _height = new(BarHeight), _scroll = new(0);
    private double _wide = Wide;
    private int _lines = 5, _side = 1;
    // How many lines there are, how many of them are above the pill at its end, and how many the user went back.
    private int _count, _above, _back;
    private bool _hovered, _sizing, _fadeQueued, _cut;
    private long _stepped;

    internal OverlayPanel()
    {
        IsTabStop = false; IsHitTestVisible = false;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeAll);
        _message.TextWrapping = TextWrapping.Wrap; _message.TextTrimming = TextTrimming.CharacterEllipsis; _message.MaxLines = 8; _message.MaxHeight = MessageHeight; _message.FontWeight = FontWeights.Medium;
        AutomationProperties.SetLiveSetting(_message, AutomationLiveSetting.Assertive);
        Look.AnnounceChanges(_message, opensWindow: true);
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
        AutomationProperties.SetLiveSetting(_savedText, AutomationLiveSetting.Polite);
        Look.AnnounceChanges(_savedText, opensWindow: true);
        _saved.Children.Add(_savedTitle); _saved.Children.Add(_savedText); _saved.Children.Add(_savedTime);
        _text.RenderTransform = _shift;
        _fading.Foreground = _faint; _fading.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _text.TextHighlighters.Add(_fading);
        _textHost.Children.Add(_text);
        _handle = new() { Width = 36, Height = 4, CornerRadius = new CornerRadius(2), Background = _ink, Opacity = 0.45, HorizontalAlignment = HorizontalAlignment.Center };
        _thumb = new() { Width = 3, CornerRadius = new CornerRadius(1.5), Background = _ink, Opacity = 0.45, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
        _corner.BorderBrush = _ink;
        foreach (var grip in new[] { _leftGrip, _rightGrip }) { grip.Width = grip.Height = 28; grip.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); }
        _content.Clip = _contentClip; _textHost.Clip = _textClip;
        _content.RowDefinitions.Add(new()); _content.RowDefinitions.Add(new());
        _content.Children.Add(_textHost); _content.Children.Add(_bar); _content.Children.Add(_saved);
        Grid.SetRowSpan(_saved, 2);
        foreach (var part in new FrameworkElement[] { _handle, _thumb, _leftGrip, _rightGrip }) { part.Visibility = Visibility.Collapsed; AutomationProperties.SetAccessibilityView(part, AccessibilityView.Raw); }
        foreach (var part in new UIElement[] { _shadow, _glass, _surface, _content, _handle, _thumb, _leftGrip, _rightGrip }) _shell.Children.Add(part);
        Content = new Grid { Children = { _shell } };
        ApplyDesign(OverlayDesign.Classic);
        Place(false, 1);
    }

    /// <summary>The height on the screen once it stopped growing, in device-independent pixels.</summary>
    internal double ShownHeight => _height.Target;

    /// <summary>How wide and high the pill is right now, in device-independent pixels.</summary>
    internal (double Width, double Height) ShownSize => (_width.Value, _height.Value);

    /// <summary>How high it can get, which is as much as its window has room for.</summary>
    internal double Tallest { private get; set { if (field == value) return; field = value; Arrange(); } } = 260;

    /// <summary>How wide it can get, which is less than the user chose on a small display.</summary>
    internal double Widest { private get; set { if (field == value) return; field = value; Arrange(); } } = OverlayPreferences.MaximumTextWidth;

    /// <summary>How wide the live text makes it on this display.</summary>
    internal double WithText => Math.Min(_wide, Widest);

    /// <summary>What it needs for so many lines of live text.</summary>
    internal double HeightFor(int lines) => Math.Max(MessageHeight + 20, Math.Ceiling(BarHeight + TextInset + 2 + lines * Line));

    internal double Line => Math.Max(1, _text.LineHeight * TextScale);

    /// <summary>The size of the live text.</summary>
    internal void SetTextArea(double width, int lines)
    {
        if (_wide == width && _lines == lines) return;
        (_wide, _lines) = (width, lines);
        Arrange();
    }

    /// <summary>The pointer is over the pill: it shows where to drag it and keeps all words, so the user can read back.</summary>
    internal bool Hovered
    {
        set
        {
            if (_hovered == value) return;
            _hovered = value;
            IsHitTestVisible = value;
            if (value && _gone > 0) { _gone = 0; _cut = true; _text.Text = _said; }
            // Without the pointer it follows the words again.
            else _back = 0;
            Arrange();
        }
    }

    /// <summary>While the user drags the corner, the pill shows how high it can get.</summary>
    internal bool Sizing { set { _sizing = value; Arrange(); } }

    /// <summary>What the user drags to change the size.</summary>
    internal IReadOnlyList<UIElement> Grips => [_leftGrip, _rightGrip];

    /// <summary>Goes back to earlier lines, or forward again.</summary>
    internal void ScrollBack(int lines)
    {
        var back = Math.Clamp(_back + lines, 0, _above);
        if (back == _back) return;
        _back = back;
        Arrange();
    }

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
        _atTop = atTop; _side = horizontal;
        _shell.VerticalAlignment = atTop ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        _shell.HorizontalAlignment = horizontal switch { 0 => HorizontalAlignment.Left, 2 => HorizontalAlignment.Right, _ => HorizontalAlignment.Center };
        _shell.Margin = new Thickness(OverlayPlacement.Edge);
        _content.RowDefinitions[atTop ? 0 : 1].Height = GridLength.Auto;
        _content.RowDefinitions[atTop ? 1 : 0].Height = new GridLength(1, GridUnitType.Star);
        Grid.SetRow(_bar, atTop ? 0 : 1); Grid.SetRow(_textHost, atTop ? 1 : 0);
        // The handle and the corner are where the pill grows to.
        var end = atTop ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        _handle.VerticalAlignment = _leftGrip.VerticalAlignment = _rightGrip.VerticalAlignment = end;
        _handle.Margin = new Thickness(0, 6, 0, 6);
        _leftGrip.HorizontalAlignment = HorizontalAlignment.Left; _rightGrip.HorizontalAlignment = HorizontalAlignment.Right;
        // The corner at the top right leads up to the right, as the one at the bottom left does.
        _leftGrip.Children.Clear(); _rightGrip.Children.Clear();
        _corner.HorizontalAlignment = horizontal == 2 ? HorizontalAlignment.Left : HorizontalAlignment.Right; _corner.VerticalAlignment = end;
        _corner.Margin = new Thickness(horizontal == 2 ? 11 : 0, atTop ? 0 : 11, horizontal == 2 ? 0 : 11, atTop ? 11 : 0);
        _corner.BorderThickness = new Thickness(horizontal == 2 ? 2 : 0, atTop ? 0 : 2, horizontal == 2 ? 0 : 2, atTop ? 2 : 0);
        _corner.CornerRadius = horizontal == 2 ? new CornerRadius(atTop ? 0 : 6, 0, 0, atTop ? 6 : 0) : new CornerRadius(0, atTop ? 0 : 6, atTop ? 6 : 0, 0);
        Grip.Children.Add(_corner);
        Arrange();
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
        _faint.Color = contrast ? _ink.Color : Color.FromArgb(110, _ink.Color.R, _ink.Color.G, _ink.Color.B);
        _left.Ink = _right.Ink = _ink.Color;
        ShowMark(_shown.Mark);
    }

    // Windows can change this at any time, and tells it on a thread of its own.
    private void GlassIsSolid(bool solid) => DispatcherQueue.Enqueue(() =>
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
        AutomationProperties.SetName(_savedText, $"{title}: {text}");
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
        if (_gone > text.Length || !text.AsSpan(0, _gone).SequenceEqual(_said.AsSpan(0, _gone))) (_gone, _cut) = (0, true);
        var line = Line;
        if (!_hovered && _text.ActualHeight > KeptLines * line && _text.Text.AsSpan().IndexOfAny('\n', '\r') < 0)
        {
            var low = LineStart(_text.ActualHeight - (_lines + 2.5) * line);
            // Not what was corrected since.
            if (_gone + low <= text.Length && text.AsSpan(0, _gone + low).SequenceEqual(_said.AsSpan(0, _gone + low))) { _gone += low; _cut = true; }
        }
        _said = text;
        _text.Text = text[_gone..];
    }

    // The first character at or below a height in the text.
    private int LineStart(double height)
    {
        var (low, high) = (0, _text.Text.Length);
        while (low < high)
        {
            var middle = (low + high) / 2;
            // The block and the run in it start with a position of their own.
            if (_text.ContentStart.GetPositionAtOffset(middle + 2, LogicalDirection.Forward)?.GetCharacterRect(LogicalDirection.Forward).Top >= height) high = middle;
            else low = middle + 1;
        }
        return low;
    }

    // The highest line that shows is faint while others are above it. The places of the characters are known after the layout.
    private void Fade()
    {
        if (_fadeQueued) return;
        _fadeQueued = DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _fadeQueued = false;
            var first = _above - _back;
            if (!_open || first <= 0 || _shown.Transcript.Length == 0) { if (_fading.Ranges.Count > 0) _fading.Ranges.Clear(); return; }
            var start = LineStart((first - 0.5) * Line);
            var end = LineStart((first + 0.5) * Line);
            if (_fading.Ranges is [var range] && range.StartIndex == start && range.Length == end - start) return;
            _fading.Ranges.Clear();
            _fading.Ranges.Add(new TextRange(start, end - start));
        });
    }

    private ResizeHandleGrid Grip => _side == 2 ? _leftGrip : _rightGrip;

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
            _bar.Measure(new(text ? WithText : Wide, double.PositiveInfinity));
            width = text ? WithText : Math.Clamp(Math.Ceiling(_bar.DesiredSize.Width), Narrow, Wide);
            height = Math.Max(BarHeight, Math.Ceiling(_bar.DesiredSize.Height));
            _text.Width = WithText - 2 * Inset;
            // Below the status line of a pill at the top the text needs its distance from the end instead.
            _text.Margin = _atTop ? new Thickness(Inset, 2, Inset, TextInset) : new Thickness(Inset, TextInset, Inset, 2);
            _text.Measure(new(WithText, double.PositiveInfinity));
            var line = Line;
            var words = _text.DesiredSize.Height - TextInset - 2;
            // Whole lines only: an older one leaves completely. Large text shows fewer of them.
            var full = Math.Clamp(Math.Floor((Tallest - height - TextInset - 2) / line), 1, _lines) * line;
            var room = _sizing ? full : Math.Min(Math.Ceiling(words), full);
            if (text) height += room + TextInset + 2;
            var count = (int)Math.Round(words / line);
            // Who reads further up stays there while new lines come.
            if (_back > 0) _back += count - _count;
            // The lines stay where they are and move up from there. Without its first lines the text only got shorter.
            if (_cut) _cut = false;
            else if (_shown.Transcript.Length > 0 && _count > 0) _scroll.Value += (_back > 0 ? count - _count : Math.Clamp(count - _count, -2, 2)) * line;
            _count = count;
            _above = text ? Math.Max(0, count - (int)Math.Round(room / line)) : 0;
            _back = Math.Clamp(_back, 0, _above);
            _scroll.Target = _back * line;
            Fade();
        }
        _handle.Visibility = Seen(_hovered);
        Grip.Visibility = Seen(_hovered && _shown.Transcript.Length > 0);
        (_side == 2 ? _rightGrip : _leftGrip).Visibility = Visibility.Collapsed;
        _thumb.Visibility = Seen(_hovered && _above > 0 && !_sizing);
        _width.Target = width; _height.Target = height;
        if (!Look.Motion || !_open || Still || _sizing) { _width.Rest(); _height.Rest(); _scroll.Rest(); }
        Resize();
    }

    private static double TextScale => new global::Windows.UI.ViewManagement.UISettings().TextScaleFactor;
    private bool _open;

    /// <summary>Lets the pill appear, or forgets the size it had when it goes.</summary>
    internal bool Open
    {
        set
        {
            _open = value;
            _width.Rest(); _height.Rest(); _scroll.Rest(); Resize();
            if (!value) { _shown = new(OverlayMark.None); _text.Text = _said = _message.Text = _savedText.Text = ""; _gone = _back = _above = _count = 0; _cut = false; _scroll = new(0); _fading.Ranges.Clear(); _busy.IsActive = false; Listening = false; return; }
            Appear();
        }
    }

    /// <summary>Moves the size on. Costs nothing once it stands still.</summary>
    internal void Step()
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = Math.Min((now - _stepped) / (double)Stopwatch.Frequency, 0.05);
        _stepped = now;
        if (_width.Move(seconds) | _height.Move(seconds) | _scroll.Move(seconds)) Resize();
    }

    private void Resize()
    {
        _shell.Width = _width.Value; _shell.Height = _height.Value;
        // The text keeps its own width and is cut at the pill, so no line breaks differently while it grows.
        _contentClip.Rect = new(0, 0, _width.Value, _height.Value);
        var room = Math.Max(0, _height.Value - _bar.DesiredSize.Height);
        _textHost.Opacity = Math.Clamp(room / 30, 0, 1);
        // Lines that no longer fit go out at the top.
        var top = _atTop ? 2 : TextInset;
        _textClip.Rect = new(0, top, WithText, Math.Max(0, room - top));
        // The end of the text stands at the end of its room, or as many lines lower as the user went back.
        _shift.Y = room - _text.DesiredSize.Height + _scroll.Value;
        if (_thumb.Visibility != Visibility.Visible) return;
        // Beside the text, as long as the part of it that shows. The corner to drag keeps its room.
        var corner = _side == 2 ? 0 : 14;
        var (length, words) = (room - TextInset - corner, Math.Max(1, _count * Line));
        _thumb.Height = Math.Max(16, length * Math.Min(1, length / words));
        _thumb.Margin = new Thickness(0, (_atTop ? _bar.DesiredSize.Height : TextInset + corner) + (length - _thumb.Height) * Math.Clamp(1 - _scroll.Value / Math.Max(1, _above * Line), 0, 1), 7, 0);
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

        // Only digits are all as wide as each other, so a running time needs no new layout.
        private static bool SameWidth(string before, string now)
        {
            if (before.Length != now.Length) return false;
            for (var i = 0; i < now.Length; i++)
                if (before[i] != now[i] && !(char.IsAsciiDigit(before[i]) && char.IsAsciiDigit(now[i]))) return false;
            return true;
        }

        /// <returns>Whether the words need another place now.</returns>
        internal bool Say(string words)
        {
            if (Text.Text == words) return false;
            var resized = !SameWidth(Text.Text, words);
            Text.Text = words;
            return resized;
        }
    }

    // A damped spring for one length. It ends exactly at its target.
    private struct Spring(double value)
    {
        private double _speed;
        internal double Value { get; set; } = value;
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
