using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace TypeWhisper.WinUI;

public sealed record Choice(string Id, string Label, string Description, bool Enabled = true)
{
    public string? PluginId { get; init; }
    /// <summary>An icon for a choice without a plugin, in a list where others show the logo of theirs.</summary>
    public string? Icon { get; init; }
    /// <summary>Belongs to the first entries that a long list shows.</summary>
    public bool Likely { get; init; }
}

/// <summary>
/// One choice out of several. In a settings row the choices unfold under the row, and only one row is open at a time;
/// anywhere else they open in a flyout.
/// </summary>
public sealed class ChoicePicker : UserControl
{
    private static WeakReference<ChoicePicker>? _unfolded;
    private readonly DisclosureButton _button = new();
    private readonly TextBlock _label = Look.Text("", 13);
    private readonly TypeWhisperGlyph _icon = new() { Width = 18, Height = 18 };
    private readonly TypeWhisperGlyph _chevron = new() { Kind = "chevron-down", Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid _content = new() { ColumnSpacing = 10 };
    private PluginBrandIcon? _brandIcon;
    private IReadOnlyList<Choice> _options = [];
    private IReadOnlyList<string> _selectedIds = [];
    private bool _several;
    private bool _keyboard;
    private string _heading = "";
    private string _automationName = Loc.T("Choice");
    private ChoiceList? _list;
    // What the list was built for, because the name of a picker can change.
    private string? _listName;
    private Flyout? _flyout;
    // The place under the row where the choices unfold; null for a picker with a flyout.
    private Border? _fold;
    private bool _inRow, _tile;
    // Stands under the choices, such as the order of several chosen ones.
    private UIElement? _footer;
    // Opened at another element, which gets the focus back from the flyout.
    private bool _elsewhere;

    internal string SelectedId { get; private set; } = "";
    internal bool IsPopupOpen { get; private set; }
    /// <summary>Shows no value beside the title, for a row that says elsewhere what is chosen.</summary>
    internal bool HideValue { set => _label.Visibility = value ? Visibility.Collapsed : Visibility.Visible; }
    /// <summary>Shows another text for the choice, such as the microphone behind the Windows default.</summary>
    internal void ShowValue(string text) => ShowSelection(text);
    internal event Action<string>? SelectionChanged;
    // Several choices can be selected: a click reports the choice and leaves the list open. The owner decides what is
    // selected then and passes it to SetOptions.
    internal event Action<string>? Toggled;

    public ChoicePicker()
    {
        _content.ColumnDefinitions.Add(new() { Width = new GridLength(20) });
        _content.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _content.ColumnDefinitions.Add(new() { Width = new GridLength(12) });
        _content.Children.Add(_icon);
        _label.VerticalAlignment = VerticalAlignment.Center; _label.TextWrapping = TextWrapping.NoWrap; _label.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(_label, 1); _content.Children.Add(_label);
        Grid.SetColumn(_chevron, 2); _content.Children.Add(_chevron);
        _button.Content = _content;
        _button.Style = Look.Style("SecondaryButtonStyle");
        _button.MinHeight = 42;
        _button.HorizontalAlignment = HorizontalAlignment.Stretch; _button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        _button.Click += (_, _) => Toggle();
        _button.Pressed += Toggle;
        Content = _button;
        // A page that goes away takes its open row with it.
        Unloaded += (_, _) => { if (!IsLoaded && _fold is not null && IsPopupOpen) Fold(focus: false); };
    }

    internal void Configure(string heading, string icon, string automationName)
    {
        _heading = heading;
        _icon.Kind = icon;
        _automationName = automationName;
        AutomationProperties.SetName(_button, automationName);
    }

    /// <summary>How wide the list is when it opens over the page. Set before it opens the first time.</summary>
    internal double ListWidth { get; init; } = 262;

    // Beside a settings row's title the picker is as high as a button.
    internal void UseRowHeight() => _button.MinHeight = 36;

    /// <summary>Shows the value large over what it is, for the small window.</summary>
    internal void UseTile(string caption)
    {
        _tile = true;
        _content.Children.Remove(_label);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        words.Children.Add(_label);
        var name = Look.Caption(caption); name.FontWeight = Microsoft.UI.Text.FontWeights.Normal; name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis;
        words.Children.Add(name);
        Grid.SetColumn(words, 1); _content.Children.Add(words);
        _content.ColumnSpacing = 6;
        _content.ColumnDefinitions[0].Width = new GridLength(18); _content.ColumnDefinitions[2].Width = new GridLength(10); _icon.Width = _icon.Height = 17; _chevron.Width = _chevron.Height = 10;
        _icon.Foreground = Look.Brush("AccentBrush");
        _button.Padding = new Thickness(9, 6, 8, 7); _button.MinHeight = 52; _button.CornerRadius = new CornerRadius(7);
        _button.Background = Look.Brush("SurfaceBrush"); _button.BorderThickness = new Thickness(Look.HighContrast ? 1 : 0);
    }

    internal void SetOptions(IReadOnlyList<Choice> options, string selectedId, string? placeholder = null)
    {
        _several = false;
        Show(options, [selectedId], options.FirstOrDefault(option => option.Id == selectedId)?.Label ?? placeholder ?? Loc.T("Choose a model"));
    }

    internal void SetOptions(IReadOnlyList<Choice> options, IReadOnlyList<string> selectedIds, string label)
    {
        _several = true;
        Show(options, selectedIds, label);
    }

    private void Show(IReadOnlyList<Choice> options, IReadOnlyList<string> selectedIds, string label)
    {
        _options = options; _selectedIds = selectedIds;
        SelectedId = selectedIds.FirstOrDefault() ?? "";
        ShowSelection(label);
        if (IsPopupOpen) _list!.Update(_options, _selectedIds, _several);
    }

    private void ShowSelection(string label)
    {
        _label.Text = label;
        // The value is part of what the control is, so a screen reader reads both.
        AutomationProperties.SetItemStatus(_button, label);
        ToolTipService.SetToolTip(_button, _inRow && label.Length > 28 || _tile && label.Length > 11 ? label : null);
        if (_inRow) return;
        var pluginId = _options.FirstOrDefault(option => option.Id == SelectedId)?.PluginId;
        var branded = !string.IsNullOrEmpty(pluginId);
        if (branded)
        {
            if (_brandIcon is null) _content.Children.Add(_brandIcon = new PluginBrandIcon(pluginId!) { Width = 18, Height = 18 });
            else _brandIcon.PluginId = pluginId!;
        }
        if (_brandIcon is not null) _brandIcon.Visibility = branded ? Visibility.Visible : Visibility.Collapsed;
        _icon.Visibility = branded ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// Shows the value as plain text beside the title of a settings row. The returned element goes under the title and
    /// holds the choices while the row is open.
    /// </summary>
    internal FrameworkElement UnfoldInRow()
    {
        if (_fold is not null) return _fold;
        _inRow = true;
        _icon.Visibility = Visibility.Collapsed;
        if (_brandIcon is not null) _brandIcon.Visibility = Visibility.Collapsed;
        _content.ColumnDefinitions[0].Width = new GridLength(0);
        _content.ColumnSpacing = _label.Visibility == Visibility.Visible ? 8 : 0;
        _label.FontSize = Look.BodySize; _label.Foreground = Look.Brush("MutedBrush"); _label.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        _label.TextAlignment = TextAlignment.Right;
        _button.Style = Look.Style("QuietButtonStyle");
        // The chevron ends where the other rows end; the button reaches a little further, so it sits in its middle.
        _button.Padding = new Thickness(8, 5, 8, 5); _button.Margin = new Thickness(0, 0, -8, 0);
        _button.HorizontalAlignment = HorizontalAlignment.Right;
        return _fold = new Border { Visibility = Visibility.Collapsed, Background = Look.Brush("InkBrush"), CornerRadius = new CornerRadius(10), Padding = new Thickness(4) };
    }

    /// <summary>Shows something under the choices of a picker in a settings row while the row is open.</summary>
    internal void Footer(UIElement element) => _footer = element;

    /// <summary>Opens or closes the choices, like a click on the picker.</summary>
    internal void Toggle()
    {
        if (!IsEnabled) return;
        if (IsPopupOpen) { ClosePopup(); return; }
        _keyboard = _button.FocusState == FocusState.Keyboard; _elsewhere = false;
        if (_list is null || _listName != _automationName) _list = CreateList();
        _list.Open(_options, _selectedIds, _several);
        IsPopupOpen = _button.IsOpen = true;
        if (_fold is null) { _flyout!.ShowAt(_button); return; }
        ChoicePicker? open = null;
        if (_unfolded?.TryGetTarget(out open) == true && ReferenceEquals(open, this)) open = null;
        _unfolded = new(this);
        if (open is { IsPopupOpen: true }) open.MarkClosed(); else open = null;
        if (_footer is null) _fold.Child = _list;
        else if (_fold.Child is null) _fold.Child = new StackPanel { Children = { _list, _footer } };
        Unfold.Turn(_chevron, true);
        Unfold.Run(_fold, open?._fold, () => { if (IsPopupOpen) _list.FocusFirst(_keyboard ? FocusState.Keyboard : FocusState.Programmatic); });
    }

    private ChoiceList CreateList()
    {
        var list = new ChoiceList(_listName = _automationName, _inRow);
        list.Chosen += Choose;
        list.Dismissed += ClosePopup;
        if (_inRow) return list;
        var panel = new StackPanel { Width = ListWidth, Spacing = 6 };
        var heading = Look.Caption(_heading); heading.Margin = new Thickness(12, 6, 12, 4);
        panel.Children.Add(heading); panel.Children.Add(list);
        _flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft, FlyoutPresenterStyle = Look.Style("ChoiceFlyoutStyle") };
        _flyout.Opened += (_, _) => list.FocusFirst(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        _flyout.Closed += (_, _) => { IsPopupOpen = _button.IsOpen = false; if (!_elsewhere) FocusButton(); };
        return list;
    }

    /// <summary>Opens the choices at a place on the page, for a word in a sentence instead of a button.</summary>
    internal void OpenAt(FrameworkElement target, Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions options, bool keyboard)
    {
        if (!IsEnabled || IsPopupOpen || _inRow) return;
        _keyboard = keyboard; _elsewhere = true;
        if (_list is null || _listName != _automationName) _list = CreateList();
        _list.Open(_options, _selectedIds, _several);
        IsPopupOpen = true;
        _flyout!.ShowAt(target, options);
    }

    private void Choose(Choice option)
    {
        if (!option.Enabled) return;
        if (_several) { Toggled?.Invoke(option.Id); return; }
        var changed = SelectedId != option.Id;
        SelectedId = option.Id;
        _selectedIds = [option.Id];
        ShowSelection(option.Label);
        if (_fold is null) _flyout!.Hide(); else Fold(focus: true);
        if (changed) SelectionChanged?.Invoke(option.Id);
    }

    private void MarkClosed()
    {
        IsPopupOpen = _button.IsOpen = false;
        Unfold.Turn(_chevron, false);
    }

    private void Fold(bool focus)
    {
        MarkClosed();
        Unfold.Run(null, _fold);
        if (focus) FocusButton();
    }

    private void FocusButton() => _button.Focus(_keyboard ? FocusState.Keyboard : FocusState.Programmatic);

    internal void ClosePopup()
    {
        if (!IsPopupOpen) return;
        if (_fold is null) { _keyboard = true; _flyout!.Hide(); }
        else Fold(focus: true);
    }

    internal void FocusEntry() => _button.Focus(FocusState.Programmatic);
}
