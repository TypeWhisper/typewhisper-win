using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using global::Windows.System;
using global::Windows.UI.Core;

namespace TypeWhisper.WinUI;

/// <summary>What the search field does on a page with a search of its own.</summary>
/// <param name="Hint">What stands in the empty field.</param>
/// <param name="Text">What the page is searched for now.</param>
/// <param name="Enter">Moves on into the results, down or up.</param>
internal sealed record PageSearch(string Hint, Func<string> Text, Action<string> Search, Action<int>? Enter = null);

// The title bar with the way back, the head of a page with its title and the search, and the start page.
public sealed partial class SettingsWindow
{
    // What the user pressed to leave a page. The page may be drawn again until they come back, so the name counts too.
    private sealed record PageOrigin(WeakReference<Control> Control, string Id);

    internal const double DisplayWidth = 656;
    private const double PageWidth = 768, MoreWidth = 896, PluginsWidth = 1076, WideWidth = 1176;
    private static readonly global::Windows.UI.ViewManagement.UISettings TextSettings = new();
    private readonly PageTrail<PageOrigin> _trail = new();
    private StageLevel _level = null!;
    private StartPage? _start;
    private MorePage? _more;
    private NavigationStatus? _status;
    private Thickness _workspaceMargin;
    private double _workspaceWidth;

    /// <summary>Makes the start page the first time it is shown.</summary>
    internal Func<StartPage>? CreateStartPage { get; set; }
    /// <summary>The search of a page, or null for a page where the field finds settings.</summary>
    internal Func<string, PageSearch?>? SearchOf { get; set; }
    /// <summary>The buttons beside the title of a page, or null for a page without any.</summary>
    internal Func<string, FrameworkElement?>? HeadActionsOf { get; set; }
    /// <summary>Whether a page shows one entry of its list, such as a workflow that is being edited.</summary>
    internal Func<string, bool>? ShowsDetail { get; set; }
    /// <summary>Whether something is open on a page that a step back closes first, such as an entry or the result of a file.</summary>
    internal Func<string, bool>? ShowsStep { get; set; }
    private BackStep NextStep => _trail.Next(_currentCategory, _searchActive, ShowsStep?.Invoke(_currentCategory) == true);
    private PageSearch? Searched => WorkspaceHost.Visibility == Visibility.Visible || IntegrationsHost.Visibility == Visibility.Visible ? SearchOf?.Invoke(_currentCategory) : null;
    private bool Detail => !_searchActive && ShowsDetail?.Invoke(_currentCategory) == true;

    /// <summary>How much room a text gets, less when Windows shows larger text.</summary>
    internal static double TextRoom(double width) => width / TextSettings.TextScaleFactor;

    /// <summary>How wide a column for a short text is, wider when Windows shows larger text.</summary>
    internal static double TextColumn(double width) => width * TextSettings.TextScaleFactor;

    private void BuildNavigation(Func<float> level)
    {
        var bars = new LogoBars(16, Look.Color("AccentBrush"));
        BrandBars.Child = bars; BrandName.Text = "TypeWhisper";
        _level = new StageLevel(BrandBars, bars, level);
        _workspaceMargin = WorkspaceHost.Margin; _workspaceWidth = WorkspaceHost.MaxWidth;
        GroupTabs.SelectionChanged += async category =>
        {
            if (!await TryShowCategoryAsync(category)) GroupTabs.SetSelected(_currentCategory);
            else GroupTabs.SelectedControl.Focus(FocusState.Programmatic);
        };
        SettingsBody.SizeChanged += (_, e) => ArrangeHead(e.NewSize.Width);
        // The back button of a mouse. A shortcut can be recorded with it, and then it does nothing else.
        SettingsRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (ShortcutRecorder.AnyEditing || !e.GetCurrentPoint(null).Properties.IsXButton1Pressed) return;
            e.Handled = true;
            GoBack();
        }), true);
        SettingsRoot.Loaded += (_, _) => { if (SetupHost.Child is null && !Look.HasFocus(SettingsBody)) FocusPage(FocusState.Programmatic); };
    }

    // The search moves under a long title when both do not fit side by side.
    private void ArrangeHead(double width)
    {
        var actions = HeadActions.Visibility == Visibility.Visible;
        var narrow = TextRoom(width) < (actions ? 760 : 660);
        Grid.SetRow(SearchFrame, narrow ? 1 : 0); Grid.SetColumn(SearchFrame, narrow ? 0 : 2); Grid.SetColumnSpan(SearchFrame, narrow ? 4 : 1);
        // The tabs of a page stand beside its title, or below it when there is no room.
        var beside = GroupTabs.Visibility == Visibility.Visible && TextRoom(width) >= 900 && TabsFit(width);
        Grid.SetColumnSpan(PageTitle, narrow && !actions ? 4 : narrow ? 3 : beside ? 1 : 2);
        Grid.SetRow(GroupTabs, beside ? 0 : 2); Grid.SetColumn(GroupTabs, beside ? 1 : 0); Grid.SetColumnSpan(GroupTabs, beside ? 1 : 4);
        GroupTabs.Margin = new Thickness(0, beside ? 2 : 12, 0, 0);
        GroupTabs.VerticalAlignment = VerticalAlignment.Center;
        // Without actions beside it, the search ends where the page ends: the grid keeps the distance to an empty column.
        SearchFrame.Margin = new Thickness(0, narrow ? 12 : 0, narrow || actions ? 0 : -PageHead.ColumnSpacing, 0);
        SearchFrame.Width = narrow ? double.NaN : 260;
        SearchFrame.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
    }

    // Whether the title in one line, all tabs and the search fit into the first row. A page can be narrower than the window.
    private bool TabsFit(double width)
    {
        var endless = new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
        PageTitle.Measure(endless); GroupTabs.Measure(endless);
        var needed = PageTitle.DesiredSize.Width + GroupTabs.DesiredSize.Width + 260 + 2 * PageHead.ColumnSpacing;
        // They were measured without a limit and get their real place again.
        PageTitle.InvalidateMeasure(); GroupTabs.InvalidateMeasure();
        return needed <= Math.Min(width - PageHead.Margin.Left - PageHead.Margin.Right, PageHead.MaxWidth);
    }

    private static double WidthOf(string category) => category switch
    {
        "Home" => double.PositiveInfinity,
        SettingsPlaces.More => MoreWidth,
        "Appearance" => DisplayWidth,
        "Files & recovery" => WideWidth,
        _ when SettingsPlaces.PageOf(category) == "Integrations" => PluginsWidth,
        _ when WorkspaceCategories.Contains(category) => WideWidth,
        _ => PageWidth
    };

    // The title bar and the head of the open page.
    private void ShowPlace()
    {
        var page = _currentCategory;
        var start = page == SettingsPlaces.Start;
        var detail = Detail;
        Brand.Visibility = start ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = start ? Visibility.Collapsed : Visibility.Visible;
        if (_trail.Previous(page) is { } previous)
        {
            var to = NextStep == BackStep.Page ? previous : page;
            BackName.Text = SettingsPlaces.PluginOf(to) is { } plugin && PluginTitle?.Invoke(plugin) is { } title ? title : SettingsPlaces.Title(to);
            AutomationProperties.SetName(BackButton, Loc.T("Back to {0}", BackName.Text));
            ToolTipService.SetToolTip(BackButton, Loc.T("Back to {0}", BackName.Text) + "\n" + ShortcutKeys.Display("Alt+Left", ShortcutKeys.LayoutCharacter));
        }
        var beside = _searchActive ? null : HeadActionsOf?.Invoke(page);
        if (!ReferenceEquals(HeadActions.Child, beside)) HeadActions.Child = beside;
        HeadActions.Visibility = beside is null ? Visibility.Collapsed : Visibility.Visible;
        TilesHost.Visibility = start ? Visibility.Visible : Visibility.Collapsed;
        // An entry of a list has a title of its own.
        PageHead.Visibility = !_searchActive && (detail || page.StartsWith("plugin:", StringComparison.Ordinal)) ? Visibility.Collapsed : Visibility.Visible;
        PageHead.MaxWidth = WidthOf(page);
        PageHead.Margin = page == "Home" ? new Thickness(24, 10, 24, 12) : new Thickness(32, start ? 14 : 10, 32, 12);
        PageHead.TabIndex = start ? int.MaxValue : 0;
        PageTitle.Text = _searchActive ? Loc.T("Settings") : SettingsPlaces.Title(page);
        var tabs = _searchActive ? [] : SettingsPlaces.Tabs(page);
        GroupTabs.Visibility = tabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (tabs.Count > 0 && GroupTabs.Tag as string == tabs[0]) GroupTabs.SetSelected(page);
        else if (tabs.Count > 0)
        {
            GroupTabs.Tag = tabs[0];
            GroupTabs.SetItems([.. tabs.Select(item => new Tab(item, SettingsPlaces.Tab(item)))], page);
        }
        ArrangeHead(SettingsBody.ActualWidth);
    }

    // The pages this window draws itself.
    private void ShowOwnPage(string category)
    {
        if (category == SettingsPlaces.Start && CreateStartPage is not null)
        {
            if (_start is null)
            {
                _start = CreateStartPage();
                _start.Requested += page => ShowCategory(page);
                _start.ShowDisplay(_preferences.Mode);
                TilesHost.Child = _start.Tiles;
                StartScroll.Content = _start;
            }
            _start.Present(_status);
        }
        if (category == SettingsPlaces.More)
        {
            if (_more is null)
            {
                _more = new MorePage();
                _more.Requested += page => ShowCategory(page);
                MoreScroll.Content = _more;
            }
            _more.Show(_status);
        }
        StartScroll.Visibility = category == SettingsPlaces.Start ? Visibility.Visible : Visibility.Collapsed;
        MoreScroll.Visibility = category == SettingsPlaces.More ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Shows the start page unless somebody asks for another one in the same breath.</summary>
    internal void ShowStartUnlessAsked()
    {
        if (_currentCategory.Length > 0) return;
        DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () =>
        {
            if (_currentCategory.Length == 0 && SetupHost.Child is null && !_allowClose) ShowCategory(SettingsPlaces.Start);
        });
    }

    // Where the user goes on after a page changed: on the start page at its beginning, elsewhere at the way back.
    private void FocusPage(FocusState state)
    {
        if (_currentCategory == SettingsPlaces.Start) _start?.FocusFirst(state);
        else if (_currentCategory.Length > 0) BackButton.Focus(state);
    }

    private PageOrigin? Focused() => Look.HasFocus(SettingsBody) && FocusManager.GetFocusedElement(SettingsRoot.XamlRoot) is Control control
        ? new(new(control), AutomationProperties.GetAutomationId(control)) : null;

    private bool FocusOrigin(PageOrigin origin)
    {
        SettingsRoot.UpdateLayout();
        if (origin.Control.TryGetTarget(out var control) && control.IsLoaded && OnShownPage(control) && IsVisible(control) && control.Focus(FocusState.Programmatic)) return true;
        return origin.Id.Length > 0 && Descendants(SettingsBody).OfType<Control>()
            .FirstOrDefault(item => AutomationProperties.GetAutomationId(item) == origin.Id && OnShownPage(item) && IsVisible(item))?.Focus(FocusState.Programmatic) == true;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    /// <summary>One step back: from the found settings to the page, from an entry to its list, then to the page before, and in the end to the start page.</summary>
    internal void GoBack()
    {
        if (SetupHost.Child is not null) return;
        switch (NextStep)
        {
            case BackStep.Search: ClearSearch_Click(this, new RoutedEventArgs()); break;
            case BackStep.Inside when IntegrationsHost.Visibility == Visibility.Visible: NavigateIntegrationBack?.Invoke(); break;
            case BackStep.Inside: WorkspaceBack?.Invoke(_currentCategory); break;
            case BackStep.Page: ShowCategory(_trail.Previous(_currentCategory)!); break;
        }
    }

    private static bool IsBackKey(KeyRoutedEventArgs e) => e.Key == VirtualKey.GoBack
        || e.Key == VirtualKey.Left && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);

    // The field searches the open page if that can be searched, and the settings otherwise.
    private void ShowSearch()
    {
        var search = Searched;
        var hint = search?.Hint ?? Loc.T("Search settings…");
        // A page whose list is empty has nothing to search, and settings are searched elsewhere.
        SearchFrame.Visibility = !_searchActive && HeadActions.Visibility == Visibility.Visible && search is null ? Visibility.Collapsed : Visibility.Visible;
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

    /// <summary>Shows what the field searches, and where a step back leads, after the page changed that by itself.</summary>
    internal void RefreshSearch() { if (_searchActive || _currentCategory.Length == 0) return; ShowPlace(); ShowSearch(); }

    /// <summary>Searches the settings for the text, from a page whose own search found nothing.</summary>
    internal async void SearchSettings(string text)
    {
        if (!await TryShowCategoryAsync(SettingsPlaces.Start)) return;
        SettingsSearch.Text = text;
        FocusSearch(FocusState.Programmatic);
        SettingsSearch.SelectionStart = text.Length;
    }

    // An entry of a list has no search, so the start page gives it.
    private async void FocusSearch(FocusState state)
    {
        if ((PageHead.Visibility == Visibility.Collapsed || SearchFrame.Visibility == Visibility.Collapsed) && !await TryShowCategoryAsync(SettingsPlaces.Start)) return;
        SettingsSearch.Focus(state);
        SettingsSearch.SelectAll();
    }

    internal void ShowStatus(NavigationStatus status)
    {
        _status = status;
        _level.Show(status.Readiness);
        if (_currentCategory == SettingsPlaces.Start) _start?.Show(status);
        else if (_currentCategory == SettingsPlaces.More) _more?.Show(status);
    }

    /// <summary>Shows dictations in another way from now on, like a click on the page for that.</summary>
    internal void ChooseDisplay(OverlayMode mode) => Publish(_preferences with { Mode = mode });

    /// <summary>Whether the start page is open.</summary>
    internal bool ShowsStart => _currentCategory == SettingsPlaces.Start;
    /// <summary>Shows how much there is behind the tiles of the start page.</summary>
    internal void ShowCounts(IReadOnlyDictionary<string, string> counts) => _start?.ShowCounts(counts);

    // The history has the whole room for its list and its text. Other pages keep a margin.
    private void ShowWide(bool wide)
    {
        WorkspaceHost.Margin = wide ? new Thickness(0) : _workspaceMargin;
        WorkspaceHost.MaxWidth = wide ? double.PositiveInfinity : _workspaceWidth;
    }

    // Setup covers the whole window. What is behind it takes part in neither focus nor search.
    private void ShowFrame(bool settings)
    {
        TitlePlace.Visibility = SettingsBody.Visibility = settings ? Visibility.Visible : Visibility.Collapsed;
        PaintCaption();
    }
}
