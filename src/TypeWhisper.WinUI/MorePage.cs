using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The page behind "Advanced": everything that is not on the start page, open under four headings.</summary>
internal sealed class MorePage : UserControl
{
    private readonly Grid _topics = new() { ColumnSpacing = 20, RowSpacing = 20, MaxWidth = 896, Margin = new Thickness(32, 5, 32, 28) };
    private readonly List<(SettingsPlace Place, LinkRow Row)> _rows = [];

    /// <summary>Raised with the page to show.</summary>
    internal event Action<string>? Requested;

    internal MorePage()
    {
        IsTabStop = false; HorizontalContentAlignment = HorizontalAlignment.Stretch;
        foreach (var topic in SettingsPlaces.Topics)
        {
            var heading = Look.Text(Loc.T(topic.Name)); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; heading.Margin = new Thickness(4, 0, 0, 8);
            AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
            var card = new SettingsCard();
            foreach (var place in topic.Places)
            {
                var row = new LinkRow(new TypeWhisperGlyph { Kind = place.Icon, Width = 19, Height = 19, Foreground = Look.Brush("AccentBrush") }, Loc.T(place.Name)) { Tag = place.Pages[0], TitleLines = 2 };
                AutomationProperties.SetAutomationId(row, "More." + place.Pages[0]);
                row.Click += (_, _) => Requested?.Invoke(place.Pages[0]);
                _rows.Add((place, row)); card.Add(row);
            }
            _topics.Children.Add(new StackPanel { Children = { heading, card } });
        }
        _topics.SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        Arrange(double.MaxValue);
        // A scroll viewer places content with a maximum width beside the middle after a resize, a grid does not.
        Content = new Grid { Children = { _topics } };
    }

    internal void Show(NavigationStatus? status)
    {
        foreach (var (place, row) in _rows)
        {
            var notice = PlaceNotices.Of(status?.Notices ?? [], place);
            row.State(notice?.Text ?? (place.Pages[0] == "General" ? Appearance() : Loc.T(place.Detail)), notice?.Mood == NoticeMood.Problem, notice?.Mood == NoticeMood.News);
        }
    }

    // The choices themselves say more here than what can be chosen.
    private static string Appearance()
    {
        var theme = AppTheme.Store.Saved switch { InterfaceTheme.Light => Loc.T("Light"), InterfaceTheme.Dark => Loc.T("Dark"), _ => Loc.T("Like Windows") };
        return theme + ", " + SpokenLanguageEditor.LanguageName(Loc.Language);
    }

    // Two topics side by side, or one below the other in a narrow window.
    private void Arrange(double width)
    {
        var columns = SettingsWindow.TextRoom(width) < 660 ? 1 : 2;
        if (_topics.ColumnDefinitions.Count == columns) return;
        _topics.ColumnDefinitions.Clear(); _topics.RowDefinitions.Clear();
        for (var i = 0; i < columns; i++) _topics.ColumnDefinitions.Add(new());
        for (var i = 0; i < _topics.Children.Count; i++)
        {
            if (i % columns == 0) _topics.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var topic = (FrameworkElement)_topics.Children[i];
            Grid.SetColumn(topic, i % columns); Grid.SetRow(topic, i / columns);
        }
    }
}
