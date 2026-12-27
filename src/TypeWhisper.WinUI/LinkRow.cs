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
    private readonly TypeWhisperGlyph _arrow = new() { Kind = "chevron-right", Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center };

    /// <param name="lead">The icon, or null for a row that is all text.</param>
    internal LinkRow(FrameworkElement? lead, string title)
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
        // As far from a tile as on the other rows with one.
        var row = new Grid { ColumnSpacing = lead is IconTile ? 14 : 12 };
        if (lead is not null) row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var copy = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(_title); copy.Children.Add(_state);
        var arrow = _arrow;
        if (lead is not null) { lead.VerticalAlignment = VerticalAlignment.Center; row.Children.Add(lead); }
        Grid.SetColumn(copy, row.ColumnDefinitions.Count - 2); Grid.SetColumn(arrow, row.ColumnDefinitions.Count - 1);
        row.Children.Add(copy); row.Children.Add(arrow);
        Content = row;
        AutomationProperties.SetName(this, title);
        State("");
    }

    internal string Title { set { _title.Text = value; AutomationProperties.SetName(this, value); } }

    /// <summary>Points down on a row that unfolds more rows.</summary>
    internal string Arrow { set => _arrow.Kind = value; }

    /// <summary>Whether the row leads to more. A row of a menu that does something at once has no arrow.</summary>
    internal bool Leads { set => _arrow.Visibility = value ? Visibility.Visible : Visibility.Collapsed; }

    /// <summary>How many lines a long title may take.</summary>
    internal int TitleLines { set => _title.MaxLines = value; }

    /// <summary>Shows how things stand; a problem in red, and something new in the accent color.</summary>
    internal void State(string text, bool problem = false, bool news = false)
    {
        _state.Text = text;
        _state.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _state.Foreground = Look.Brush(problem ? "DangerBrush" : news ? "AccentBrush" : "MutedBrush");
        AutomationProperties.SetItemStatus(this, text);
    }

    /// <summary>The icon of a plugin on a light tile, so that every brand color stays readable.</summary>
    internal static Border PluginIcon(string pluginId) => new()
    {
        Width = 32, Height = 32, CornerRadius = Look.TileRadius, Background = Look.Brush("InkBrush"), Child = new PluginBrandIcon(pluginId) { Width = 18, Height = 18 },
        BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(1)
    };
}
