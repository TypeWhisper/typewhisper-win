using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>
/// The pages of the settings window by topic. An entry can say in a few words how things stand, such as the model in
/// use, so the user need not open the page to find out.
/// </summary>
internal sealed class SettingsNavigation : StackPanel
{
    private sealed class Entry
    {
        internal required string Category { get; init; }
        internal required NavigationButton Button { get; init; }
        internal required TextBlock Title { get; init; }
        internal required TextBlock Below { get; init; }
        internal required TextBlock Beside { get; init; }
        internal required Border Mark { get; init; }
        internal bool Problem { get; set; }
    }

    // The heading of a topic, then its pages: the category that --page, search and links use, and its icon.
    private static readonly (string? Heading, (string Category, string Icon)[] Pages)[] Topics =
    [
        (null, [("Home", "home")]),
        (Loc.Mark("Dictation"), [("Dictation", "signal"), ("Shortcuts", "keyboard"), ("Audio", "microphone"), ("Appearance", "desktop")]),
        (Loc.Mark("Text"), [("Dictionary", "dictionary"), ("Snippets", "text"), ("Workflows", "workflow")]),
        (Loc.Mark("Recordings"), [("Privacy", "history"), ("File transcription", "file"), ("Recorder", "recorder"), ("Files & recovery", "restore"), ("Statistics", "stats")]),
        (Loc.Mark("App"), [("General", "settings"), ("Integrations", "plugin"), ("Sync & backup", "devices"), ("Advanced", "sliders"), ("Premium", "crown"), ("Account & about", "account")])
    ];

    private readonly List<Entry> _entries = [];
    private Entry? _selected;

    internal event Action<string>? Requested;

    internal SettingsNavigation()
    {
        Spacing = 2;
        AutomationProperties.SetName(this, Loc.T("Settings pages"));
        foreach (var (heading, pages) in Topics)
        {
            if (heading is not null)
            {
                var text = Look.Caption(Loc.T(heading));
                text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                text.Margin = new Thickness(12, 14, 12, 4);
                AutomationProperties.SetHeadingLevel(text, AutomationHeadingLevel.Level2);
                Children.Add(text);
            }
            foreach (var (category, icon) in pages) Children.Add(Add(category, icon).Button);
        }
        _entries[0].Button.IsTabStop = true;
        KeyDown += MoveFocus;
    }

    private Entry Add(string category, string icon)
    {
        var name = SettingsWindow.DisplayName(category);
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var mark = new Border { Width = 3, Height = 16, CornerRadius = new CornerRadius(1.5), Background = Look.Brush(Look.HighContrast ? "OnNavigationSelectedBrush" : "AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-8, 0, 0, 0), Opacity = 0 };
        var title = Look.Text(name); title.TextWrapping = TextWrapping.NoWrap; title.TextTrimming = TextTrimming.CharacterEllipsis;
        var below = State(); var beside = State();
        beside.VerticalAlignment = VerticalAlignment.Center;
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        copy.Children.Add(title); copy.Children.Add(below);
        Grid.SetColumn(copy, 1); Grid.SetColumn(beside, 2);
        row.Children.Add(new IconTile(icon, 24)); row.Children.Add(copy); row.Children.Add(beside); row.Children.Add(mark);
        var button = new NavigationButton
        {
            Content = row, Tag = category, Style = Look.Style("MenuButtonStyle"), IsTabStop = false, CornerRadius = Look.ControlRadius,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 36, Padding = new Thickness(10, 5, 12, 5)
        };
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetAutomationId(button, "Settings category " + category);
        var entry = new Entry { Category = category, Button = button, Title = title, Below = below, Beside = beside, Mark = mark };
        button.Click += (_, _) => Requested?.Invoke(category);
        button.Chosen += () => Requested?.Invoke(category);
        _entries.Add(entry);
        return entry;
    }

    private static TextBlock State()
    {
        var state = Look.Caption("");
        state.TextWrapping = TextWrapping.NoWrap; state.TextTrimming = TextTrimming.CharacterEllipsis; state.Visibility = Visibility.Collapsed;
        return state;
    }

    /// <summary>Marks the open page, or none while search results are shown.</summary>
    internal void Select(string? category)
    {
        var entry = _entries.FirstOrDefault(item => item.Category == category);
        if (ReferenceEquals(entry, _selected)) return;
        var previous = _selected;
        _selected = entry;
        if (previous is not null) Paint(previous);
        if (entry is null) return;
        Paint(entry);
        Enter(entry);
        // A link or a search result can open a page whose entry is out of sight.
        entry.Button.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
    }

    /// <summary>Says how things stand on a page: a name below the title, or a word or number beside it.</summary>
    internal void Show(string category, string state, bool beside = false, bool problem = false)
    {
        var entry = _entries.First(item => item.Category == category);
        var text = beside ? entry.Beside : entry.Below;
        if (text.Text == state && entry.Problem == problem) return;
        entry.Problem = problem;
        text.Text = state;
        text.Visibility = state.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        AutomationProperties.SetItemStatus(entry.Button, state);
        Paint(entry);
    }

    internal void FocusPage(string category, FocusState state)
    {
        // An entry that already has the focus keeps showing how it got it.
        if (_entries.FirstOrDefault(item => item.Category == category) is { } entry && (state == FocusState.Keyboard || entry.Button.FocusState == FocusState.Unfocused)) Focus(entry, state);
    }

    private void Paint(Entry entry)
    {
        var selected = ReferenceEquals(entry, _selected);
        entry.Button.IsSelected = selected;
        // Without a local value the style decides, so an entry that was never open costs nothing more.
        if (selected) entry.Button.Background = Look.Brush("NavigationSelectedBrush"); else entry.Button.ClearValue(Control.BackgroundProperty);
        entry.Mark.Opacity = selected ? 1 : 0;
        entry.Title.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        entry.Title.Foreground = Look.Brush(selected ? "OnNavigationSelectedBrush" : "TextBrush");
        // A contrast theme has only one color that is readable on the selected entry.
        entry.Below.Foreground = entry.Beside.Foreground = Look.Brush(selected && (Look.HighContrast || !entry.Problem) ? "OnNavigationSelectedBrush" : entry.Problem ? "DangerBrush" : "MutedBrush");
        entry.Below.Opacity = entry.Beside.Opacity = selected && !entry.Problem && !Look.HighContrast ? 0.72 : 1;
    }

    // Tab reaches the list once, at the open page; the arrow keys move within it.
    private void Enter(Entry entry)
    {
        foreach (var item in _entries) if (item.Button.IsTabStop && !ReferenceEquals(item, entry)) item.Button.IsTabStop = false;
        entry.Button.IsTabStop = true;
    }

    private void Focus(Entry entry, FocusState state)
    {
        Enter(entry);
        entry.Button.Focus(state);
    }

    private void MoveFocus(object sender, KeyRoutedEventArgs e)
    {
        var at = _entries.FindIndex(item => ReferenceEquals(item.Button, e.OriginalSource));
        if (at < 0) return;
        var to = e.Key switch { VirtualKey.Down => at + 1, VirtualKey.Up => at - 1, VirtualKey.Home => 0, VirtualKey.End => _entries.Count - 1, _ => -2 };
        if (to == -2) return;
        e.Handled = true;
        if (to >= 0 && to < _entries.Count) Focus(_entries[to], FocusState.Keyboard);
    }
}
