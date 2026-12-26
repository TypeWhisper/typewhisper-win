using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TypeWhisper.WinUI;

/// <summary>
/// The icons of the app: the icon font of Windows, and a few marks of our own such as the TypeWhisper bars.
/// Both are drawn with the rest of the page, so a page full of icons needs no drawing surface of its own per icon.
/// </summary>
public sealed class TypeWhisperGlyph : UserControl
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(string), typeof(TypeWhisperGlyph), new PropertyMetadata("", (sender, _) => ((TypeWhisperGlyph)sender).Render()));
    // Drawn in the text color of an accent-filled surface, such as the selected sidebar row.
    public static readonly DependencyProperty InverseProperty = DependencyProperty.Register(
        nameof(Inverse), typeof(bool), typeof(TypeWhisperGlyph), new PropertyMetadata(false, (sender, _) => ((TypeWhisperGlyph)sender).Tint()));

    // Our own marks on a 20 by 20 field, drawn as strokes with round ends or as a filled shape.
    private static readonly Dictionary<string, (string Data, double Stroke)> Marks = new()
    {
        ["signal"] = ("M3.6,8.3 V11.7 M6.8,5.4 V14.6 M10,3.4 V16.6 M13.2,5.4 V14.6 M16.4,8.3 V11.7", 1.9),
        ["stats"] = ("M4.5,11.5 V16 M10,4.5 V16 M15.5,8 V16", 3),
        ["trophy"] = ("M6.5,3 H13.5 V8 A3.5,3.5 0 0 1 6.5,8 Z M10,11.5 V16 M6.5,17 H13.5 M6.5,4.5 H3.5 V5.5 A3,3 0 0 0 6.5,8.5 M13.5,4.5 H16.5 V5.5 A3,3 0 0 1 13.5,8.5", 1.4),
        ["sparkle"] = ("M8,2.5 C8.7,7 10.2,8.5 14.5,9.2 C10.2,9.9 8.7,11.4 8,15.9 C7.3,11.4 5.8,9.9 1.5,9.2 C5.8,8.5 7.3,7 8,2.5 Z M15.5,11.5 C15.8,13.6 16.4,14.2 18.5,14.5 C16.4,14.8 15.8,15.4 15.5,17.5 C15.2,15.4 14.6,14.8 12.5,14.5 C14.6,14.2 15.2,13.6 15.5,11.5 Z", 0),
        ["crown"] = ("M2.6,6 L6.4,9.2 L10,3.8 L13.6,9.2 L17.4,6 L15.8,15.4 H4.2 Z", 0)
    };

    public TypeWhisperGlyph()
    {
        IsHitTestVisible = false;
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        RegisterPropertyChangedCallback(WidthProperty, (_, _) => Fit());
        RegisterPropertyChangedCallback(HeightProperty, (_, _) => Fit());
        RegisterPropertyChangedCallback(ForegroundProperty, (_, _) => Tint());
    }

    /// <summary>The name of the icon. Nothing is drawn until it is set, so an icon is only built once.</summary>
    public string Kind
    {
        get => (string)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public bool Inverse
    {
        get => (bool)GetValue(InverseProperty);
        set => SetValue(InverseProperty, value);
    }

    // Code points that exist in Segoe Fluent Icons and in the Segoe MDL2 Assets of Windows 10.
    private static string? FontGlyph(string kind) => kind switch
    {
        "correction" => "\uE70F",
        "webhook" => "\uE71B",
        "terminal" => "\uE756",
        "packs" => "\uE7B8",
        "library" => "\uE8F1",
        "speech-history" => "\uE8BD",
        "wave-history" or "history" => "\uE81C",
        "discover" or "search" => "\uE721",
        "record-settings" => "\uE7C8",
        "globe" or "language" => "\uE774",
        "mail" => "\uE715",
        "home" => "\uE80F",
        "calendar" => "\uE787",
        "speed" => "\uEC4A",
        "flame" => "\uECAD",
        "folder" => "\uE8B7",
        "restore" => "\uE777",
        "keyboard" => "\uE765",
        "chip" => "\uE950",
        "layout" => "\uE8A1",
        "text" => "\uE8E4",
        "snippets" => "\uF0E3",
        "lock" => "\uE72E",
        "info" => "\uE946",
        "desktop" => "\uE7F4",
        "palette" => "\uE790",
        "laptop" => "\uE7F8",
        "phone" => "\uE8EA",
        "devices" => "\uE772",
        "sync" => "\uE895",
        "download" => "\uE896",
        "cloud" => "\uE753",
        "drive" => "\uEDA2",
        "check" => "\uE73E",
        "warning" => "\uE7BA",
        "chevron-up" => "\uE70E",
        "chevron-down" => "\uE70D",
        "chevron-right" => "\uE76C",
        "back" => "\uE72B",
        "microphone" => "\uE720",
        "speaker" => "\uE767",
        "play" or "run" => "\uE768",
        "pause" => "\uE769",
        "recorder" => "\uE8D6",
        "tape" => "\uE77C",
        "workflow" => "\uEF90",
        "plugin" => "\uEA86",
        "market" => "\uE719",
        "settings" => "\uE713",
        "sliders" => "\uE9E9",
        "file" => "\uE8A5",
        "dictionary" => "\uE82D",
        "account" => "\uE77B",
        "actions" => "\uE712",
        "headset" => "\uE95B",
        "expand" => "\uE740",
        "shrink" => "\uE73F",
        "copy" => "\uE8C8",
        "paste" => "\uE77F",
        "cancel" => "\uE711",
        "power" => "\uE7E8",
        "shield" => "\uEA18",
        "code" => "\uE943",
        "add" => "\uE710",
        "edit" => "\uE70F",
        "delete" => "\uE74D",
        "more" => "\uE712",
        _ => null
    };

    private Path? _mark;

    private void Render()
    {
        if (FontGlyph(Kind) is { } glyph)
        {
            // Changing the character keeps the element, so a chevron or a check mark costs nothing.
            if (Content is TextBlock existing) existing.Text = glyph;
            else
            {
                var text = new TextBlock
                {
                    Text = glyph, FontFamily = (FontFamily)Application.Current.Resources["IconFont"], IsTextScaleFactorEnabled = false,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    TextLineBounds = TextLineBounds.Full
                };
                AutomationProperties.SetAccessibilityView(text, AccessibilityView.Raw);
                Content = text;
            }
        }
        else
        {
            var (data, stroke) = Marks.GetValueOrDefault(Kind, Marks["signal"]);
            _mark = new Path
            {
                Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data), Tag = stroke, Stretch = Stretch.None,
                StrokeThickness = stroke, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
                RenderTransform = new ScaleTransform()
            };
            // A canvas lets the shape keep its own size until it is scaled; other panels cut off what does not fit.
            Content = new Canvas { Children = { _mark } };
        }
        Fit(); Tint();
    }

    private void Fit()
    {
        var size = double.IsNaN(Width) ? Height : double.IsNaN(Height) ? Width : Math.Min(Width, Height);
        if (double.IsNaN(size) || size <= 0) size = 20;
        if (Content is TextBlock text) text.FontSize = size;
        else if (Content is Canvas canvas && _mark?.RenderTransform is ScaleTransform scale)
        {
            canvas.Width = canvas.Height = size;
            scale.ScaleX = scale.ScaleY = size / 20;
        }
    }

    private void Tint()
    {
        var brush = Inverse ? Look.Brush("OnSelectionBrush")
            : ReadLocalValue(ForegroundProperty) != DependencyProperty.UnsetValue ? Foreground
            : Look.Brush(Kind is "chevron-down" or "chevron-up" or "chevron-right" or "search" ? "MutedBrush" : "AccentBrush");
        if (Content is TextBlock text) text.Foreground = brush;
        else if (_mark is { } path)
        {
            if (path.Tag is > 0d) path.Stroke = brush;
            else path.Fill = brush;
        }
    }
}

/// <summary>An icon on a tile, the same size and color on every row of a page.</summary>
internal sealed partial class IconTile : Grid
{
    internal IconTile(string kind, double size = 32) : this(new TypeWhisperGlyph { Kind = kind, Width = Math.Round(size * 0.56), Height = Math.Round(size * 0.56),
        Foreground = Look.Brush("OnTileBrush") }, size) { }

    internal IconTile(FrameworkElement icon, double size = 32)
    {
        Width = Height = size;
        CornerRadius = Look.TileRadius;
        Background = Look.Brush("TileBrush");
        // In a contrast theme the tile has the window color, so its outline shows the shape.
        if (Look.HighContrast) { BorderBrush = Look.Brush("OnTileBrush"); BorderThickness = new Thickness(1); }
        VerticalAlignment = VerticalAlignment.Center;
        icon.HorizontalAlignment = HorizontalAlignment.Center; icon.VerticalAlignment = VerticalAlignment.Center;
        Children.Add(icon);
    }
}
