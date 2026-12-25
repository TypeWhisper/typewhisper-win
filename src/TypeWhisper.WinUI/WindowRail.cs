using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TypeWhisper.Presentation;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>
/// The narrow bar at the left of the large window. Each entry stands for one page or for a few that belong together.
/// </summary>
internal sealed class WindowRail : UserControl
{
    internal const string SettingsGroup = "settings";

    private sealed class Entry
    {
        internal required RailGroup Group { get; init; }
        internal required NavigationButton Button { get; init; }
        internal required TypeWhisperGlyph Icon { get; init; }
        internal required TextBlock Title { get; init; }
        internal required Border Mark { get; init; }
        internal required Border Dot { get; init; }
    }

    private readonly List<Entry> _entries = [];
    private readonly LogoBars _bars = new(26, Look.Color("AccentBrush")) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _logo = new() { Height = 60, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly StackPanel _top = new(), _bottom = new();
    private readonly StageLevel _level;
    // The page each group showed last, so that it opens there again.
    private readonly Dictionary<string, string> _last = [];
    private Entry? _selected;
    private bool? _low;

    /// <summary>Raised with the page to show.</summary>
    internal event Action<string>? Requested;

    /// <param name="level">How loud the microphone is while a dictation records.</param>
    internal WindowRail(Func<float> level)
    {
        IsTabStop = false;
        HorizontalContentAlignment = HorizontalAlignment.Stretch; VerticalContentAlignment = VerticalAlignment.Stretch;
        _level = new StageLevel(this, _bars, level);
        AutomationProperties.SetName(this, Loc.T("Pages"));
        _logo.Child = _bars;
        foreach (var group in RailGroup.All) (group.Below ? _bottom : _top).Children.Add(Add(group).Button);
        _entries[0].Button.IsTabStop = true;
        var shell = new Grid { Padding = new Thickness(8, 0, 8, 8) };
        shell.RowDefinitions.Add(new() { Height = GridLength.Auto }); shell.RowDefinitions.Add(new()); shell.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(_top, 1); Grid.SetRow(_bottom, 2);
        shell.Children.Add(_logo); shell.Children.Add(_top); shell.Children.Add(_bottom);
        Content = shell;
        SizeChanged += (_, e) => Arrange(e.NewSize.Height);
        KeyDown += MoveFocus;
        Arrange(800);
    }

    // All entries fit into the smallest window; a taller one gives them more room.
    private void Arrange(double height)
    {
        var low = height < 640;
        if (_low == low) return;
        _low = low;
        _logo.Height = low ? 48 : 60;
        _top.Spacing = _bottom.Spacing = low ? 2 : 6;
        foreach (var entry in _entries) entry.Button.Height = low ? 48 : 58;
    }

    private Entry Add(RailGroup group)
    {
        var name = Loc.T(group.Name);
        var icon = new TypeWhisperGlyph { Kind = group.Icon, Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center };
        var title = Look.Text(name, 12); title.TextWrapping = TextWrapping.NoWrap; title.TextTrimming = TextTrimming.CharacterEllipsis; title.HorizontalAlignment = HorizontalAlignment.Center;
        var words = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(icon); words.Children.Add(title);
        var mark = new Border { Width = 3, Height = 22, CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Background = Look.Brush(Look.HighContrast ? "OnNavigationSelectedBrush" : "AccentBrush"), Opacity = 0 };
        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(24, 8, 0, 0), Visibility = Visibility.Collapsed };
        var face = new Grid(); face.Children.Add(words); face.Children.Add(mark); face.Children.Add(dot);
        var button = new NavigationButton
        {
            Content = face, Tag = group.Id, Style = Look.Style("MenuButtonStyle"), IsTabStop = false, CornerRadius = Look.ControlRadius, Padding = new Thickness(0), MinHeight = 0,
            FontWeight = Microsoft.UI.Text.FontWeights.Normal, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch
        };
        AutomationProperties.SetName(button, name);
        AutomationProperties.SetAutomationId(button, "Rail " + group.Id);
        ToolTipService.SetPlacement(button, Microsoft.UI.Xaml.Controls.Primitives.PlacementMode.Right);
        var entry = new Entry { Group = group, Button = button, Icon = icon, Title = title, Mark = mark, Dot = dot };
        button.Click += (_, _) => Open(entry);
        button.Chosen += () => Open(entry);
        _entries.Add(entry);
        Paint(entry);
        return entry;
    }

    // A second click on the open group leads back to its first page.
    private void Open(Entry entry) =>
        Requested?.Invoke(ReferenceEquals(entry, _selected) ? entry.Group.Pages[0] : _last.GetValueOrDefault(entry.Group.Id, entry.Group.Pages[0]));

    /// <summary>Marks the group of the open page.</summary>
    internal void Select(string page)
    {
        var entry = _entries.First(item => item.Group == RailGroup.Of(page));
        _last[entry.Group.Id] = page;
        if (ReferenceEquals(entry, _selected)) return;
        var previous = _selected;
        _selected = entry;
        if (previous is not null) Paint(previous);
        Paint(entry);
        Enter(entry);
    }

    /// <summary>Says whether dictation is ready, and marks the groups where something waits.</summary>
    internal void Show(NavigationStatus status)
    {
        _level.Show(status.Readiness);
        var ready = ReadinessTexts.Title(status.Readiness.State);
        ToolTipService.SetToolTip(_logo, ready);
        Mark("models", status.Model.Text, status.Model.Problem, status.Model.Problem);
        Mark("plugins", status.Plugins, status.Plugins.Length > 0, false);
        var problem = status.Microphone.Problem;
        Mark(SettingsGroup, problem ? SettingsWindow.DisplayName("Audio") + ": " + status.Microphone.Text : status.App, problem || status.App.Length > 0, problem);
    }

    private void Mark(string group, string text, bool marked, bool problem)
    {
        var entry = _entries.First(item => item.Group.Id == group);
        entry.Dot.Visibility = marked ? Visibility.Visible : Visibility.Collapsed;
        entry.Dot.Background = Look.Brush(problem ? "DangerBrush" : "AccentBrush");
        AutomationProperties.SetItemStatus(entry.Button, marked ? text : "");
        ToolTipService.SetToolTip(entry.Button, text.Length == 0 ? null : text);
    }

    internal void FocusPage(string page, FocusState state)
    {
        // An entry that already has the focus keeps showing how it got it.
        if (_entries.First(item => item.Group == RailGroup.Of(page)) is { } entry && (state == FocusState.Keyboard || entry.Button.FocusState == FocusState.Unfocused)) Focus(entry, state);
    }

    private void Paint(Entry entry)
    {
        var selected = ReferenceEquals(entry, _selected);
        entry.Button.IsSelected = selected;
        if (selected) entry.Button.Background = Look.Brush("NavigationSelectedBrush"); else entry.Button.ClearValue(Control.BackgroundProperty);
        entry.Mark.Opacity = selected ? 1 : 0;
        entry.Icon.Foreground = Look.Brush(!selected ? "MutedBrush" : Look.HighContrast ? "OnNavigationSelectedBrush" : "AccentBrush");
        entry.Title.Foreground = Look.Brush(selected ? "OnNavigationSelectedBrush" : "MutedBrush");
        entry.Title.FontWeight = selected ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
    }

    // Tab reaches the bar once, at the open group; the arrow keys move within it.
    private void Enter(Entry entry)
    {
        foreach (var item in _entries) if (item.Button.IsTabStop && !ReferenceEquals(item, entry)) item.Button.IsTabStop = false;
        entry.Button.IsTabStop = true;
    }

    private void Focus(Entry entry, FocusState state) { Enter(entry); entry.Button.Focus(state); }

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
