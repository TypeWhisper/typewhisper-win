using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

/// <summary>What the bar and the list of settings say about the app besides the names of the pages.</summary>
internal sealed record NavigationStatus(ReadinessView Readiness, (string Text, bool Problem) Model, string Shortcut,
    (string Text, bool Problem) Microphone, string Plugins, string Premium, string App);

/// <summary>What the search field in the title bar does on a page with a search of its own.</summary>
/// <param name="Hint">What stands in the empty field.</param>
/// <param name="Text">What the page is searched for now.</param>
/// <param name="Enter">Moves on into the results, down or up.</param>
internal sealed record PageSearch(string Hint, Func<string> Text, Action<string> Search, Action<int>? Enter = null);

// The narrow bar at the left, the tabs or the list of pages of the open group, and what the search field searches.
public sealed partial class SettingsWindow
{
    private readonly SettingsNavigation _navigation = new();
    private WindowRail _rail = null!;
    private Thickness _workspaceMargin;
    private double _workspaceWidth;

    /// <summary>The search of a page, or null for a page where the field finds settings.</summary>
    internal Func<string, PageSearch?>? SearchOf { get; set; }
    private PageSearch? Searched => WorkspaceHost.Visibility == Visibility.Visible || IntegrationsHost.Visibility == Visibility.Visible ? SearchOf?.Invoke(_currentCategory) : null;

    private void BuildSidebar(Func<float> level)
    {
        _rail = new WindowRail(level);
        _rail.Requested += category => ShowCategory(category);
        RailHost.Child = _rail;
        _workspaceMargin = WorkspaceHost.Margin; _workspaceWidth = WorkspaceHost.MaxWidth;
        GroupTabs.SelectionChanged += async category =>
        {
            if (!await TryShowCategoryAsync(category)) GroupTabs.SetSelected(_currentCategory);
            else GroupTabs.SelectedControl.Focus(FocusState.Programmatic);
        };
        _navigation.Requested += category => ShowCategory(category);
        SidebarScroll.Content = _navigation;
        SidebarScroll.ViewChanged += (_, _) => FadeSidebar();
        SidebarScroll.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, (_, _) => FadeSidebar());
        // An entry that gets the focus stops above the faded edge.
        _navigation.BringIntoViewRequested += (_, e) => e.TargetRect = e.TargetRect with { Height = e.TargetRect.Height + SidebarFade.Height };
        // Otherwise Windows starts in the search box, as if the user had chosen it.
        SettingsRoot.Loaded += (_, _) => { if (SetupHost.Child is null) FocusNavigation(_currentCategory, FocusState.Programmatic); };
        // The bar stands out by its color, which a contrast theme does not have.
        RailSurface.BorderThickness = new Thickness(0, 0, Look.HighContrast ? 1 : 0, 0);
    }

    private void FadeSidebar() => SidebarFade.Opacity = Math.Clamp((SidebarScroll.ScrollableHeight - SidebarScroll.VerticalOffset) / SidebarFade.Height, 0, 1);

    /// <summary>The page with the plugins that can be installed. It belongs to the plugins in the bar.</summary>
    internal const string DiscoverCategory = "Discover";

    /// <summary>The page that stands for a category in the bar, the tabs or the list of settings.</summary>
    private static string NavigationPage(string category) => category == "Overlay editor" ? "Appearance"
        : category == DiscoverCategory || category.StartsWith("plugin:", StringComparison.Ordinal) ? "Integrations" : category;

    private static bool IsSetting(string category) => RailGroup.Of(NavigationPage(category)).Id == WindowRail.SettingsGroup;

    // The group in the bar, and beside or above the page the way to its neighbors.
    private void ShowPlace(string category)
    {
        var page = NavigationPage(category);
        var group = RailGroup.Of(page);
        _rail.Select(page);
        var settings = group.Id == WindowRail.SettingsGroup;
        PagesPanel.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        _navigation.Select(settings ? page : null);
        var tabs = !settings && group.Pages.Length > 1;
        GroupTabs.Visibility = tabs ? Visibility.Visible : Visibility.Collapsed;
        if (!tabs) return;
        if (GroupTabs.Tag as string == group.Id) { GroupTabs.SetSelected(page); return; }
        GroupTabs.Tag = group.Id;
        GroupTabs.SetItems([.. group.Pages.Select(item => new Tab(item, DisplayName(item)))], page);
    }

    private void FocusNavigation(string category, FocusState state)
    {
        if (IsSetting(category)) _navigation.FocusPage(NavigationPage(category), state);
        else _rail.FocusPage(NavigationPage(category), state);
    }

    // The field searches the open page if that can be searched, and the settings otherwise.
    private void ShowSearch()
    {
        var search = Searched;
        var hint = search?.Hint ?? Loc.T("Search settings…");
        SearchPlaceholder.Text = hint;
        AutomationProperties.SetName(SettingsSearch, hint.TrimEnd('…'));
        FillSearch(search?.Text() ?? "");
    }

    private void FillSearch(string text)
    {
        _changingSearch = true;
        SettingsSearch.Text = text;
        _changingSearch = false;
        SearchPlaceholder.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSettingsSearch.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Shows what the field searches after the page changed that by itself.</summary>
    internal void RefreshSearch() { if (!_searchActive) ShowSearch(); }

    /// <summary>Searches the settings for the text, from a page whose own search found nothing.</summary>
    internal async void SearchSettings(string text)
    {
        if (!await TryShowCategoryAsync("General")) return;
        SettingsSearch.Text = text;
        SettingsSearch.Focus(FocusState.Programmatic);
        SettingsSearch.SelectionStart = text.Length;
    }

    internal void ShowStatus(NavigationStatus status)
    {
        _rail.Show(status);
        _dictate.Show(status.Readiness);
        _navigation.Show("Shortcuts", status.Shortcut);
        _navigation.Show("Audio", status.Microphone.Text, problem: status.Microphone.Problem);
        _navigation.Show("Premium", status.Premium, beside: true);
        _navigation.Show("Account & about", status.App);
    }

    // The history has the whole room beside the bar for its list and its text. Other pages keep a margin.
    private void ShowWide(bool wide)
    {
        WorkspaceHost.Margin = wide ? new Thickness(0) : _workspaceMargin;
        WorkspaceHost.MaxWidth = wide ? double.PositiveInfinity : _workspaceWidth;
    }

    // Setup covers the whole window. What is behind it takes part in neither focus nor search.
    private void ShowFrame(bool settings)
    {
        RailHost.Visibility = RailSurface.Visibility = SearchFrame.Visibility = SettingsBody.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        PaintCaption();
    }
}
