using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

/// <summary>A row that leads to another page: an icon, a title, how things stand there, and an arrow.</summary>
internal sealed partial class LinkRow : Button
{
    private readonly TextBlock _title = Look.Text("");
    private readonly TextBlock _state = Look.Caption("");

    internal LinkRow(FrameworkElement lead, string title)
    {
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.Hand);
        Style = Look.Style("MenuButtonStyle");
        HorizontalAlignment = HorizontalAlignment.Stretch;
        FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        // The highlight reaches a little over the text on both sides, and the text stays in line with other rows.
        Margin = new Thickness(-10, 3, -10, 3); Padding = new Thickness(10, 8, 10, 8); CornerRadius = Look.ControlRadius;
        _title.Text = title;
        _title.TextTrimming = _state.TextTrimming = TextTrimming.CharacterEllipsis;
        _state.MaxLines = 2;
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var copy = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(_title); copy.Children.Add(_state);
        var arrow = new TypeWhisperGlyph { Kind = "chevron-right", Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center };
        lead.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(copy, 1); Grid.SetColumn(arrow, 2);
        row.Children.Add(lead); row.Children.Add(copy); row.Children.Add(arrow);
        Content = row;
        AutomationProperties.SetName(this, title);
        State("");
    }

    /// <summary>Shows how things stand; a problem in red.</summary>
    internal void State(string text, bool problem = false)
    {
        _state.Text = text;
        _state.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _state.Foreground = Look.Brush(problem ? "DangerBrush" : "MutedBrush");
        AutomationProperties.SetItemStatus(this, text);
    }

    /// <summary>The icon of a plugin on a light tile, so that every brand color stays readable.</summary>
    internal static Border PluginIcon(string pluginId) => new()
    {
        Width = 32, Height = 32, CornerRadius = Look.TileRadius, Background = Look.Brush("InkBrush"), Child = new PluginBrandIcon(pluginId) { Width = 18, Height = 18 },
        BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(1)
    };
}
