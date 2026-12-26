using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

// Settings rows divided by hairlines. The line follows the visible rows, so a hidden dependent row leaves none behind.
internal class SettingsRows : StackPanel
{
    // Showing or hiding a row measures the panel again.
    protected override global::Windows.Foundation.Size MeasureOverride(global::Windows.Foundation.Size availableSize)
    {
        var first = true;
        foreach (var child in Children)
        {
            if (child.Visibility != Visibility.Visible) continue;
            if (child is SettingsRow row) row.Divider = !first;
            first = false;
        }
        return base.MeasureOverride(availableSize);
    }

    // Anything that is not a row gets a row's place between the hairlines.
    internal void Add(UIElement element) => Children.Add(element is SettingsRow ? element : SettingsRow.Host(element));
}

// One card of settings rows, as on the plugin pages: an optional heading, then the rows.
internal sealed class SettingsCard : SettingsRows
{
    internal SettingsCard(string? heading = null, string? description = null)
    {
        Padding = new Thickness(18, 2, 18, 2);
        CornerRadius = Look.CardRadius;
        Background = Look.Brush("SurfaceBrush");
        // The card stands out by its color. A contrast theme has no second background, so it gets an outline.
        BorderBrush = Look.Brush("HairlineBrush");
        BorderThickness = new Thickness(Look.HighContrast ? 1 : 0);
        if (heading is null) return;
        var copy = new StackPanel { Spacing = 3, Padding = new Thickness(0, 12, 0, 12) };
        var title = new TextBlock { Text = heading, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        copy.Children.Add(title);
        if (!string.IsNullOrEmpty(description)) copy.Children.Add(new TextBlock
        {
            Text = description, FontSize = 12, TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["MutedBrush"]
        });
        Children.Add(copy);
    }

    // Module sections for a settings page, each in its own card under its heading. A section whose content cannot be
    // created is left out.
    internal static IEnumerable<SettingsCard> ModuleSections(TypeWhisper.ModuleKit.ModuleSettingsPage page)
    {
        var sections = HostModules.ActiveCatalog.SectionsFor(page)
            .Select(section => (section.Id, section.Title, Content: ModuleCalls.Get("settings-section", section.Id, section.CreateContent, AppDiagnostics.WriteFailure)))
            .Where(section => section.Content is not null);
        foreach (var (id, title, content) in sections)
        {
            // The key lets IModuleHost.ShowSettingsSection bring the card into view.
            var card = new SettingsCard(title) { Tag = ModuleContributionCatalog.SettingsSectionKey(id) };
            card.Add(content!);
            yield return card;
        }
    }

    internal static StackPanel PageTitle(string text, string help = "")
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        var title = Look.Title(text);
        title.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(title);
        if (help.Length > 0) row.Children.Add(SettingsHelp.Button(text, help));
        return row;
    }
}

// Title and description on the left, the control on the right. The tag is the settings search key.
internal sealed class SettingsRow : StackPanel
{
    // Explanations live behind the info button. Only a few words fit under a title without making the page a wall of text.
    private const int InlineHintLength = 60;
    private const double StackedBelowWidth = 460;
    private readonly RowHeader _header = new() { ColumnSpacing = 16 };
    // An optional icon before the text, as on the integration rows.
    private readonly Grid _lead = new();
    private readonly StackPanel _copy = new() { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
    // Left-aligned, the star column is as wide as the title but still wraps a long one.
    private readonly Grid _titleLine = new() { ColumnSpacing = 2, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBlock _title = Text(14, "TextBrush");
    private readonly TextBlock _description = Text(12, "MutedBrush");
    private readonly TextBlock _status = Text(12, "MutedBrush");
    private HandCursorButton? _help;
    // What unfolds under the title, such as the choices of a picker, and how a click on the row opens it.
    private FrameworkElement? _fold;
    private Action? _toggle;
    private double _controlWidth = double.NaN;

    internal SettingsRow(string? key = null)
    {
        Tag = key;
        Spacing = 10;
        Padding = new Thickness(0, 12, 0, 12);
        BorderBrush = (Brush)Application.Current.Resources["HairlineBrush"];
        _header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _header.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _header.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _titleLine.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        _titleLine.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _title.VerticalAlignment = VerticalAlignment.Center;
        _titleLine.Children.Add(_title);
        _copy.Children.Add(_titleLine); _copy.Children.Add(_description); _copy.Children.Add(_status);
        _lead.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        _lead.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(_copy, 1); _lead.Children.Add(_copy);
        _header.Children.Add(_lead);
        _description.Visibility = _status.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_description, AutomationLiveSetting.Polite);
        SizeChanged += (_, e) => Arrange(e.NewSize.Width);
        // The whole row opens its choices, not only the value on the right.
        _header.Tapped += (_, e) =>
        {
            if (_toggle is null) return;
            for (var source = e.OriginalSource as DependencyObject; source is not null && !ReferenceEquals(source, _header); source = VisualTreeHelper.GetParent(source))
                if (source is ButtonBase) return;
            _toggle();
        };
    }

    internal FrameworkElement? Control { get; private set; }

    internal bool Divider
    {
        set
        {
            var thickness = new Thickness(0, value ? 1 : 0, 0, 0);
            if (BorderThickness != thickness) BorderThickness = thickness;
        }
    }

    internal string Title { set => _title.Text = value; }

    internal string Description
    {
        get => _description.Text;
        set { _description.Text = value; _description.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible; }
    }

    /// <summary>Shows how things stand under the title; a problem in red.</summary>
    internal void State(string text, bool problem = false)
    {
        Description = text;
        _description.Foreground = Look.Brush(problem ? "DangerBrush" : "MutedBrush");
    }

    // For errors and states that need attention. A successful save shows nothing.
    internal string Status
    {
        get => _status.Text;
        set { _status.Text = value; _status.Visibility = value.Length == 0 ? Visibility.Collapsed : Visibility.Visible; }
    }

    /// <summary>Shows under the title in red why something did not work, and lets a screen reader say it once.</summary>
    internal void Problem(string text)
    {
        var added = text.Length > 0 && text != _status.Text;
        Status = text;
        _status.Foreground = Look.Brush(text.Length > 0 ? "DangerBrush" : "MutedBrush");
        if (added) Look.Announce(_status);
    }

    internal static SettingsRow Host(UIElement element)
    {
        var row = new SettingsRow { Padding = new Thickness(0) };
        row.Children.Add(element);
        return row;
    }

    // A short hint is shown under the title, a long one behind the info button.
    internal SettingsRow Set(string title, string hint, FrameworkElement? control) => hint.Length <= InlineHintLength
        ? Set(title, hint, "", control) : Set(title, "", hint, control);

    internal SettingsRow Set(string title, string description = "", string help = "", FrameworkElement? control = null)
    {
        // Set may run again on a row that is not in the visual tree yet, where Parent is still null.
        if (!Children.Contains(_header)) Children.Insert(0, _header);
        _title.Text = title;
        Description = description;
        if (_help is not null) _titleLine.Children.Remove(_help);
        _help = null;
        if (help.Length > 0)
        {
            _help = SettingsHelp.Button(title, help);
            // Smaller than on a page title, so a row with help is as high as one without.
            _help.Width = _help.MinWidth = 24; _help.Height = _help.MinHeight = 20;
            _help.Padding = new Thickness(4, 2, 4, 2);
            Grid.SetColumn(_help, 1); _titleLine.Children.Add(_help);
        }
        if (Control is not null) _header.Children.Remove(Control);
        Control = control;
        Opens((control as ChoicePicker)?.UnfoldInRow(), control is ChoicePicker opener ? opener.Toggle : null);
        if (control is null) return this;
        if (control is ChoicePicker picker) { picker.UseRowHeight(); picker.Width = double.NaN; }
        _controlWidth = control.Width;
        control.VerticalAlignment = VerticalAlignment.Center;
        _header.Children.Add(control);
        Arrange(ActualWidth);
        return this;
    }

    private void Opens(FrameworkElement? fold, Action? toggle)
    {
        if (!ReferenceEquals(fold, _fold) && _fold is not null) Children.Remove(_fold);
        _fold = fold; _toggle = toggle;
        if (fold is not null && !Children.Contains(fold)) Children.Insert(1, fold);
        _header.Clickable = fold is not null;
    }

    /// <summary>A row that unfolds <paramref name="content"/> under its title.</summary>
    internal SettingsRow Fold(string title, string description, FrameworkElement content, Action<bool>? opened = null)
    {
        var chevron = new TypeWhisperGlyph { Kind = "chevron-down", Width = 12, Height = 12 };
        var button = new DisclosureButton { Content = chevron, Style = Look.Style("QuietButtonStyle"), MinHeight = 36, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, -8, 0) };
        AutomationProperties.SetName(button, title);
        content.Visibility = Visibility.Collapsed;
        void Toggle()
        {
            button.IsOpen = !button.IsOpen;
            Unfold.Turn(chevron, button.IsOpen);
            opened?.Invoke(button.IsOpen);
            Unfold.Run(button.IsOpen ? content : null, button.IsOpen ? null : content);
        }
        // A search result in here opens it at once.
        content.Tag ??= (Action)(() =>
        {
            if (button.IsOpen) return;
            Toggle();
            content.Visibility = Visibility.Visible;
        });
        button.Click += (_, _) => Toggle();
        button.Pressed += Toggle;
        // In a grid, because the row sets the margin of its control.
        Set(title, description, "", new Grid { Children = { button } });
        Opens(content, Toggle);
        return this;
    }

    internal SettingsRow Icon(string kind) => Lead(new IconTile(kind));

    // A Segoe Fluent Icons code point before the text, in the place of Icon.
    internal SettingsRow FontIcon(string glyph) => Lead(new IconTile(
        new Microsoft.UI.Xaml.Controls.FontIcon { Glyph = glyph, FontSize = 18, Foreground = Look.Brush("OnTileBrush") }));

    // A picture before the text, such as a tile or the logo of a plugin.
    internal SettingsRow Lead(FrameworkElement element)
    {
        _lead.ColumnSpacing = 14;
        foreach (var previous in _lead.Children.Where(child => !ReferenceEquals(child, _copy)).ToArray()) _lead.Children.Remove(previous);
        _lead.Children.Add(element);
        return this;
    }

    // Full-width content under the title, such as dependent fields or actions.
    internal SettingsRow Below(UIElement element)
    {
        Children.Add(element);
        return this;
    }

    // Empties the row and takes its pickers out of the page's picker list.
    internal SettingsRow Reset(List<ChoicePicker> pickers)
    {
        foreach (var picker in Pickers(this).ToArray()) pickers.Remove(picker);
        if (Control is not null) _header.Children.Remove(Control);
        Control = null; _fold = null; _toggle = null;
        _header.Clickable = false;
        Children.Clear();
        Status = "";
        IsHitTestVisible = true;
        return this;
    }

    internal static SettingsRow? Find(DependencyObject root, string key)
    {
        if (root is SettingsRow row && Equals(row.Tag, key)) return row;
        foreach (var child in Nested(root)) if (Find(child, key) is { } found) return found;
        return null;
    }

    // Puts a row under this one. The panel is looked up from the page: a page is configured before it is
    // loaded, when a row does not know its parent yet.
    internal void InsertAfter(DependencyObject page, SettingsRow next)
    {
        var panel = Owner(page) ?? throw new InvalidOperationException("The settings row is not on this page.");
        panel.Children.Insert(panel.Children.IndexOf(this) + 1, next);
    }

    private Panel? Owner(DependencyObject root)
    {
        if (root is Panel panel && panel.Children.Contains(this)) return panel;
        foreach (var child in Nested(root)) if (Owner(child) is { } found) return found;
        return null;
    }

    // Settings are configured before loading, when visual children may not exist.
    private static IEnumerable<DependencyObject> Nested(DependencyObject root) => root switch
    {
        Panel panel => panel.Children.Cast<DependencyObject>(),
        Border { Child: { } child } => [child],
        ContentControl { Content: DependencyObject content } => [content],
        UserControl { Content: { } content } => [content],
        _ => []
    };

    internal static SettingsRow Require(DependencyObject root, string key) =>
        Find(root, key) ?? throw new InvalidOperationException("Missing settings row: " + key);

    private static IEnumerable<ChoicePicker> Pickers(DependencyObject root)
    {
        if (root is ChoicePicker picker) { yield return picker; yield break; }
        if (root is not Panel panel) yield break;
        foreach (var child in panel.Children) foreach (var found in Pickers(child)) yield return found;
    }

    // A wide control moves under the text in a narrow window; switches and buttons stay beside it.
    private void Arrange(double width)
    {
        if (Control is not { } control) return;
        // The value of a picker shares the line with the title and is cut off rather than pushing it away.
        if (control is ChoicePicker) control.MaxWidth = width > 0 ? Math.Max(120, width * 0.55) : 320;
        var stacked = width > 0 && width < StackedBelowWidth && control is not (ToggleSwitch or ButtonBase or ChoicePicker);
        Grid.SetRow(control, stacked ? 1 : 0);
        Grid.SetColumn(control, stacked ? 0 : 1);
        Grid.SetColumnSpan(control, stacked ? 2 : 1);
        Grid.SetColumnSpan(_lead, stacked ? 2 : 1);
        // The switch keeps room for a label on its right; without one it lines up with the other controls.
        control.Margin = new Thickness(0, stacked ? 10 : 0, control is ToggleSwitch ? -12 : 0, 0);
        control.Width = stacked ? double.NaN : _controlWidth;
        control.HorizontalAlignment = !stacked ? HorizontalAlignment.Right
            : double.IsNaN(_controlWidth) ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
    }

    private static TextBlock Text(double size, string brush) => Look.Text("", size, brush);

    // Shows the hand over a row that opens. The background makes the space between title and value clickable, too.
    private sealed partial class RowHeader : Grid
    {
        internal bool Clickable
        {
            set
            {
                ProtectedCursor = value ? Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand) : null;
                Background = value ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) : null;
            }
        }
    }
}
