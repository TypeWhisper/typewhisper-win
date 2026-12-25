using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace TypeWhisper.WinUI;

/// <summary>
/// The choices of a <see cref="ChoicePicker"/>, in its flyout or unfolded in a settings row. A long list starts with a
/// few entries in a row and has a search field once all are shown.
/// </summary>
internal sealed class ChoiceList : UserControl
{
    // Long lists such as spoken languages or provider models get a search field.
    private const int SearchThreshold = 10;
    // What a row shows of a long list before "Show all".
    private const int ShortLength = 6;
    private readonly bool _inRow;
    private readonly StackPanel _choices = new() { Spacing = 2 };
    private readonly ScrollViewer _scroll;
    private readonly Border _searchBox;
    private readonly TextBox _search = new() { FontSize = 13, IsSpellCheckEnabled = false };
    private readonly TextBlock _placeholder = Look.Text(Loc.T("Search…"), 13, "MutedBrush");
    private readonly TextBlock _noMatches = Look.Caption(Loc.T("No matches."));
    private readonly HandCursorButton _showAll;
    private readonly List<(Choice Option, ChoiceButton Button, TypeWhisperGlyph Check)> _rows = [];
    private IReadOnlyList<Choice> _options = [];
    private IReadOnlyList<string> _selectedIds = [];
    private bool _several;
    private bool _complete = true;
    private ChoiceButton? _selectedButton;

    internal event Action<Choice>? Chosen;
    internal event Action? Dismissed;

    internal ChoiceList(string automationName, bool inRow)
    {
        _inRow = inRow;
        _search.Style = Look.Style("SearchTextBoxStyle");
        AutomationProperties.SetName(_search, Loc.T("Search {0}", automationName));
        _search.TextChanged += (_, _) => { ApplyFilter(); _scroll!.ChangeView(null, 0, null, true); };
        _placeholder.Margin = new Thickness(10, 0, 0, 0);
        _placeholder.VerticalAlignment = VerticalAlignment.Center; _placeholder.IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(_placeholder, AccessibilityView.Raw);
        var searchRow = new Grid { MinHeight = 34, Padding = new Thickness(10, 0, 3, 0) };
        searchRow.ColumnDefinitions.Add(new() { Width = new GridLength(16) }); searchRow.ColumnDefinitions.Add(new());
        searchRow.Children.Add(new TypeWhisperGlyph { Kind = "search", Width = 14, Height = 14 });
        Grid.SetColumn(_search, 1); searchRow.Children.Add(_search);
        Grid.SetColumn(_placeholder, 1); searchRow.Children.Add(_placeholder);
        _searchBox = new Border { Child = searchRow, Margin = new Thickness(4, 2, 4, 4), Background = Look.Brush(inRow ? "SurfaceBrush" : "InkBrush"),
            BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(1), CornerRadius = Look.ControlRadius };
        _scroll = new ScrollViewer { Content = _choices, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false };
        _noMatches.Margin = new Thickness(12, 4, 12, 8);
        AutomationProperties.SetLiveSetting(_noMatches, AutomationLiveSetting.Polite);
        _showAll = Look.Button(Loc.T("Show all"), "QuietButtonStyle", () => { _complete = true; Rebuild(); FocusFirst(FocusState.Keyboard); });
        _showAll.HorizontalAlignment = HorizontalAlignment.Left;
        var panel = new StackPanel { Spacing = 2 };
        panel.Children.Add(_searchBox); panel.Children.Add(_scroll); panel.Children.Add(_noMatches); panel.Children.Add(_showAll);
        Content = panel;
        PreviewKeyDown += Keys;
        CharacterReceived += Typed;
    }

    private bool Searchable => _options.Count >= SearchThreshold && _complete;

    /// <summary>Shows a list from its start, for a picker that opens.</summary>
    internal void Open(IReadOnlyList<Choice> options, IReadOnlyList<string> selectedIds, bool several)
    {
        _complete = !_inRow || options.Count < SearchThreshold;
        _search.Text = "";
        (_options, _selectedIds, _several) = (options, selectedIds, several);
        Rebuild();
    }

    /// <summary>Takes over a change while the list is open. With the same choices the rows stay, and with them focus and scroll position.</summary>
    internal void Update(IReadOnlyList<Choice> options, IReadOnlyList<string> selectedIds, bool several)
    {
        var sameRows = several == _several && options.SequenceEqual(_options);
        (_options, _selectedIds, _several) = (options, selectedIds, several);
        if (sameRows) { UpdateSelection(); return; }
        var focused = Focused as ChoiceButton;
        var focusedId = focused?.Tag as string;
        var state = focused?.FocusState ?? FocusState.Programmatic;
        Rebuild();
        if (focusedId is null) return;
        (Visible.FirstOrDefault(button => button.IsEnabled && button.Tag as string == focusedId) ?? First)?.Focus(state);
    }

    internal void FocusFirst(FocusState state)
    {
        if (Searchable)
        {
            _search.Focus(state);
            _selectedButton?.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.5, AnimationDesired = false });
            return;
        }
        First?.Focus(state);
    }

    private object? Focused => XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot);
    private IEnumerable<ChoiceButton> Visible => _choices.Children.OfType<ChoiceButton>();
    private ChoiceButton? First => _selectedButton is not null && _choices.Children.Contains(_selectedButton) ? _selectedButton : Visible.FirstOrDefault(button => button.IsEnabled);

    // The selected entries and those marked as likely, then the first ones, in the order of the list.
    private HashSet<string>? Short()
    {
        if (_complete) return null;
        var ids = _options.Where(option => _selectedIds.Contains(option.Id)).Concat(_options.Where(option => option.Likely)).Concat(_options)
            .Select(option => option.Id).Distinct().Take(ShortLength);
        return [.. ids];
    }

    private void Rebuild()
    {
        _rows.Clear();
        var shown = Short();
        var described = _options.Select(option => option.Description).Distinct().Count() > 1;
        foreach (var option in _options)
        {
            if (shown is not null && !shown.Contains(option.Id)) continue;
            var grid = new Grid { ColumnSpacing = 12 };
            var branded = !string.IsNullOrEmpty(option.PluginId) || option.Icon is not null;
            if (branded)
            {
                grid.ColumnDefinitions.Add(new() { Width = new GridLength(20) });
                grid.Children.Add(option.Icon is { } icon
                    ? new TypeWhisperGlyph { Kind = icon, Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center }
                    : new PluginBrandIcon(option.PluginId!) { Width = 18, Height = 18, VerticalAlignment = VerticalAlignment.Center });
            }
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new() { Width = new GridLength(16) });
            var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            var label = Look.Text(option.Label, _inRow ? 14 : 13); label.TextWrapping = TextWrapping.NoWrap; label.TextTrimming = TextTrimming.CharacterEllipsis;
            label.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            labels.Children.Add(label);
            // A description that is the same on every row says nothing about the choice.
            if (described && option.Description.Length > 0)
            {
                var description = Look.Caption(option.Description); description.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
                labels.Children.Add(description);
            }
            Grid.SetColumn(labels, branded ? 1 : 0); grid.Children.Add(labels);
            var check = new TypeWhisperGlyph { Kind = "check", Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(check, branded ? 2 : 1); grid.Children.Add(check);
            var button = new ChoiceButton(_several)
            {
                Content = grid, Style = Look.Style("MenuButtonStyle"), MinHeight = 40, Padding = new Thickness(12, 7, 12, 7),
                HorizontalAlignment = HorizontalAlignment.Stretch, Tag = option.Id, IsEnabled = option.Enabled
            };
            AutomationProperties.SetName(button, option.Label);
            AutomationProperties.SetAutomationId(button, option.Id);
            AutomationProperties.SetHelpText(button, option.Description);
            button.Click += (_, _) => Chosen?.Invoke(option);
            button.Chosen += () => Chosen?.Invoke(option);
            _rows.Add((option, button, check));
        }
        UpdateSelection();
        _searchBox.Visibility = Searchable ? Visibility.Visible : Visibility.Collapsed;
        _showAll.Visibility = _complete ? Visibility.Collapsed : Visibility.Visible;
        // Only a list with a search field scrolls by itself; a short one belongs to the page.
        _scroll.MaxHeight = Searchable || !_inRow ? 300 : double.PositiveInfinity;
        _scroll.VerticalScrollMode = Searchable || !_inRow ? ScrollMode.Auto : ScrollMode.Disabled;
        _scroll.Padding = Searchable ? new Thickness(0, 0, 14, 0) : new Thickness(0);
        ApplyFilter();
    }

    private void UpdateSelection()
    {
        _selectedButton = null;
        foreach (var (option, button, check) in _rows)
        {
            var selected = _selectedIds.Contains(option.Id);
            check.Opacity = selected ? 1 : 0;
            button.IsSelected = selected;
            if (selected && option.Enabled) _selectedButton ??= button;
        }
    }

    // Matches at the start of the name or code come first, then matches at a word start.
    private void ApplyFilter()
    {
        var query = Searchable ? _search.Text.Trim() : "";
        _placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _choices.Children.Clear();
        foreach (var row in _rows.Select(row => (Rank: MatchRank(row.Option, query), row.Button)).Where(row => row.Rank >= 0).OrderBy(row => row.Rank))
            _choices.Children.Add(row.Button);
        var empty = _choices.Children.Count == 0 && query.Length > 0;
        var announce = empty && _noMatches.Visibility == Visibility.Collapsed;
        _noMatches.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        // LiveSetting alone does not make Narrator read the message.
        if (announce) Look.Announce(_noMatches);
    }

    // 0 name prefix, 1 code prefix, 2 word prefix, 3 inside a word, -1 no match.
    private static int MatchRank(Choice option, string query)
    {
        if (query.Length == 0) return 0;
        // Labels follow the interface language, which can differ from the regional format (Turkish i).
        var compare = CultureInfo.CurrentUICulture.CompareInfo;
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;
        if (compare.IsPrefix(option.Label, query, options)) return 0;
        if (option.Id.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
        var rank = -1;
        for (var index = compare.IndexOf(option.Label, query, options); index >= 0;
            index = index + 1 < option.Label.Length ? compare.IndexOf(option.Label, query, index + 1, options) : -1)
        {
            if (index == 0 || !char.IsLetterOrDigit(option.Label[index - 1])) return 2;
            rank = 3;
        }
        return rank;
    }

    private void Keys(object sender, KeyRoutedEventArgs e)
    {
        var focused = Focused;
        var inSearch = ReferenceEquals(focused, _search);
        var buttons = Visible.Where(button => button.IsEnabled).Cast<Control>().ToList();
        if (_showAll.Visibility == Visibility.Visible) buttons.Add(_showAll);
        if (e.Key == global::Windows.System.VirtualKey.Escape) { Dismissed?.Invoke(); e.Handled = true; }
        else if (e.Key == global::Windows.System.VirtualKey.Enter && inSearch)
        {
            // Enter takes the best match, so typing "ger" and Enter picks German.
            // A disabled best match (an unavailable saved language) is not skipped for a weaker one.
            if (_search.Text.Trim().Length > 0 && Visible.FirstOrDefault() is { IsEnabled: true } best)
            {
                Chosen?.Invoke(_rows.First(row => ReferenceEquals(row.Button, best)).Option);
                // The next word typed replaces this one, so several choices can be added in a row.
                if (_several) _search.SelectAll();
            }
            e.Handled = true;
        }
        else if (e.Key == global::Windows.System.VirtualKey.Space && !inSearch && ContinuesSearch)
            e.Handled = true; // The space goes on in the search field (Typed), not to the focused choice.
        else if (e.Key is global::Windows.System.VirtualKey.Down or global::Windows.System.VirtualKey.Up)
        {
            var down = e.Key == global::Windows.System.VirtualKey.Down;
            var index = inSearch ? -1 : buttons.FindIndex(button => ReferenceEquals(button, focused));
            if (Searchable && !down && index <= 0) _search.Focus(FocusState.Keyboard);
            else if (buttons.Count > 0) buttons[Math.Clamp(index + (down ? 1 : -1), 0, buttons.Count - 1)].Focus(FocusState.Keyboard);
            e.Handled = true;
        }
    }

    // Typing while a choice has focus continues in the search field.
    private void Typed(UIElement sender, CharacterReceivedRoutedEventArgs e)
    {
        if (!Searchable || char.IsControl(e.Character) || char.IsWhiteSpace(e.Character) && !ContinuesSearch || ReferenceEquals(Focused, _search)) return;
        _search.Text += e.Character;
        _search.Select(_search.Text.Length, 0);
        _search.Focus(FocusState.Keyboard);
        e.Handled = true;
    }

    // Space selects a choice, unless a search is underway: then it separates words such as "United States".
    private bool ContinuesSearch => Searchable && _search.Text.Trim().Length > 0;
}
