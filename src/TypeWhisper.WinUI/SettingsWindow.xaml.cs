using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;
using global::Windows.Graphics;
using global::Windows.UI;

namespace TypeWhisper.WinUI;

public sealed partial class SettingsWindow : Window
{
    private OverlayPreferences _preferences;
    internal Func<Action<string>, int?, SetupWizard>? CreateSetupWizard { get; set; }
    internal Func<string, string, string?>? CommitShortcut { get; set; }
    /// <summary>Why the saved shortcut of a setting does not work, or null.</summary>
    internal Func<string, ShortcutProblem?>? ShortcutProblem { get; set; }
    internal Action<string, StackPanel, List<ChoicePicker>>? ConfigureLiveSettings { get; set; }
    // Pages that host an app view instead of catalog settings. The same view instance
    // moves into whichever settings window is open.
    internal static readonly string[] WorkspaceCategories = ["Home", "File transcription", "Recorder", "Statistics", "Dictionary", "Snippets", "Workflows", "Models", SettingsPlaces.TextModels, "Sync & backup"];
    internal Func<string, FrameworkElement?>? WorkspacePage { get; set; }
    internal Func<string, bool>? WorkspaceBack { get; set; }
    internal Action<string, KeyRoutedEventArgs>? WorkspaceKey { get; set; }
    // The workspace category now shown, or null when none is.
    internal event Action<string?>? WorkspaceChanged;
    internal static string DisplayName(string category) => SettingsPlaces.Name(category);
    /// <summary>The page with the plugins that can be installed, a tab beside the installed ones.</summary>
    internal const string DiscoverCategory = SettingsPlaces.Discover;
    /// <summary>Whether this window shows the page, with nothing over it and no text field that would take the text.</summary>
    internal bool ShowsPage(string category, IntPtr window) => WinRT.Interop.WindowNative.GetWindowHandle(this) == window
        && _currentCategory == category && !_searchActive && SetupHost.Child is null
        && FocusManager.GetFocusedElement(SettingsRoot.XamlRoot) is not (TextBox or PasswordBox or RichEditBox);
    internal bool ShowsSetup => SetupHost.Child is not null;
    // Fetched and drawn as soon as it is in the window, so that waits until the user goes there.
    private UIElement? _integrationsContent;
    internal void SetIntegrationsContent(UIElement content) => _integrationsContent = content;
    internal void DetachIntegrationsContent() => IntegrationsHost.Child = _integrationsContent = null;
    internal Func<bool>? NavigateIntegrationBack { get; set; }
    internal Func<Task<bool>>? CanLeaveIntegrationAsync { get; set; }
    private bool _checkingNavigation;
    private bool _allowClose;
    // The category to show: the plugins, the catalog, or "plugin:" and the ID of one.
    internal event Action<string>? IntegrationRequested;
    internal event Action? IntegrationDismissed;
    private bool _liveTranscriptionAvailable = true;
    internal void SetLiveTranscriptionAvailability(bool available)
    {
        if (_liveTranscriptionAvailable == available) return;
        _liveTranscriptionAvailable = available;
        SetPreferences(_preferences);
    }
    private bool _changingSearch;
    private bool _searchActive;
    // Empty until the first page is shown.
    private string _currentCategory = "";
    private readonly List<LinkRow> _searchButtons = [];
    internal event Action<OverlayPreferences>? PreferencesChanged;
    internal event EventHandler? PreviewRequested;
    internal event EventHandler? PausePreviewRequested;
    internal event Action? PreviewDismissed;
    private bool _previewVisible, _previewPaused;
    private DisplayPage? _display;

    private readonly Dictionary<string, string> _values;
    private readonly List<ChoicePicker> _catalogPickers = [];
    /// <param name="level">How loud the microphone is while a dictation records.</param>
    internal SettingsWindow(OverlayPreferences preferences, Dictionary<string, string> values, Func<float> level)
    {
        this.Track();
        _values = values;
        _preferences = preferences;
        InitializeComponent();
        LocalizeXamlText();
        // Chooses the matching font for Japanese and Chinese, which share most characters.
        SettingsRoot.Language = Loc.Language;
        PageKeyboardNavigation.Attach(SettingsRoot);
        BuildNavigation(level);
        SessionHint.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateFooter());
        BuildFrame();
        this.WhenActivated((_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated || !ShortcutRecorder.AnyEditing) return;
            foreach (var recorder in Descendants(SettingsRoot).OfType<ShortcutRecorder>()) recorder.Cancel(false);
        });
        // A refresh after startup that waited for the user runs once focus has moved off the page or a change that
        // held it back was applied.
        CatalogContent.LostFocus += (_, _) => RetryRefreshAfterStartup();
        UnappliedEdits.Settled += RetryRefreshAfterStartup;
        SetPreferences(preferences);
        this.WhenClosed(() =>
        {
            UnappliedEdits.Settled -= RetryRefreshAfterStartup;
            SavePlacement();
            _ = ShutdownSetupImportAsync();
            // Release the hosted view so the next settings window can show it.
            WorkspaceHost.Child = null;
            WorkspaceChanged?.Invoke(null);
        });
        AppWindow.Closing += async (_, args) =>
        {
            if (_allowClose) return;
            args.Cancel = true;
            await RequestCloseAsync();
        };
    }

    // The XAML keeps the English text as a fallback.
    private void LocalizeXamlText()
    {
        Title = WinUIProfile.StoreBetaBuild ? "TypeWhisper Beta · " + Loc.T("Settings") : Loc.T("TypeWhisper Settings");
        AutomationProperties.SetName(SettingsSearch, Loc.T("Search settings"));
        SearchPlaceholder.Text = Loc.T("Search settings…");
        SearchField.ShowFocus(SettingsSearch, SearchFrame);
        AutomationProperties.SetName(ClearSettingsSearch, Loc.T("Clear search"));
    }

    internal void SetPreferences(OverlayPreferences preferences)
    {
        _preferences = preferences;
        _start?.ShowDisplay(preferences.Mode);
        _display?.Show(preferences, _liveTranscriptionAvailable);
    }

    private OngoingWorkBar? _ongoing;

    /// <summary>Shows what goes on elsewhere in a bar over the bottom of the page.</summary>
    /// <param name="open">Opens the page of an operation.</param>
    internal void ShowOngoingWork(LocalDictationSession session, Action<OngoingWorkItem> open)
    {
        _ongoing = new OngoingWorkBar(session, () => SetupHost.Child is not null ? SettingsPlaces.Setup : _searchActive ? null : _currentCategory);
        _ongoing.OpenRequested += open;
        OngoingWorkHost.Children.Add(_ongoing);
    }

    internal void SetPreviewVisible(bool visible, bool paused = false)
    {
        _previewVisible = visible; _previewPaused = paused;
        _display?.ShowPreview(visible, paused);
    }

    /// <summary>The page for the display while dictating, made the first time it is shown.</summary>
    private void ShowDisplayPage()
    {
        if (_display is null)
        {
            _display = new DisplayPage(Publish);
            _display.PreviewRequested += () => PreviewRequested?.Invoke(this, EventArgs.Empty);
            _display.PauseRequested += () => PausePreviewRequested?.Invoke(this, EventArgs.Empty);
            _display.Show(_preferences, _liveTranscriptionAvailable);
            _display.ShowPreview(_previewVisible, _previewPaused);
            DisplayScroll.Content = _display;
        }
    }

    private void Publish(OverlayPreferences preferences)
    {
        SetPreferences(preferences);
        PreferencesChanged?.Invoke(preferences);
    }

    internal void ShowOverlaySaveError(string error) => SessionHint.Text = error;

    private async Task RequestCloseAsync()
    {
        if (!await ConfirmLeaveIntegrationAsync()) return;
        await ShutdownSetupImportAsync();
        IntegrationDismissed?.Invoke();
        _allowClose = true;
        Close();
    }
    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Only one recorder edits at a time. Without one, skip walking the page on every key press.
        if (!ShortcutRecorder.AnyEditing)
        {
            if (e.Key == global::Windows.System.VirtualKey.Escape && SetupHost.Child is null && _ongoing?.Collapse() == true) { e.Handled = true; return; }
            // Before the control with the focus, because tabs move on with the arrow keys.
            if (SetupHost.Child is not null || !IsBackKey(e)) return;
            e.Handled = true;
            GoBack();
            return;
        }
        // On the start page Esc folds the whole field away.
        if (e.Key == global::Windows.System.VirtualKey.Escape && CloseStartShortcut()) { e.Handled = true; return; }
        var recorder = Descendants(SettingsRoot).OfType<ShortcutRecorder>().FirstOrDefault(control => control.IsEditing);
        if (recorder is not null && (recorder.IsCapturing || e.Key == global::Windows.System.VirtualKey.Escape)) recorder.CaptureKeyDown(e);
    }

    private bool CloseStartShortcut() => SetupHost.Child is null && !_searchActive && _currentCategory == SettingsPlaces.Start && _start?.CloseShortcut() == true;

    private void Root_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!ShortcutRecorder.AnyEditing) return;
        Descendants(SettingsRoot).OfType<ShortcutRecorder>().FirstOrDefault(control => control.IsCapturing)?.CaptureKeyUp(e);
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (SetupHost.Child is SetupWizard wizard)
        {
            if (e.Key == global::Windows.System.VirtualKey.Escape)
            {
                if (!wizard.CloseOpenPicker()) ExitSetup("Home");
                e.Handled = true;
            }
            return;
        }
        if (e.Key == global::Windows.System.VirtualKey.F &&
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Control).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            FocusSearch(FocusState.Keyboard);
            e.Handled = true;
            return;
        }
        if (WorkspaceHost.Visibility == Visibility.Visible)
        {
            WorkspaceKey?.Invoke(_currentCategory, e);
            if (e.Handled) return;
            if (e.Key == global::Windows.System.VirtualKey.Escape && WorkspaceBack?.Invoke(_currentCategory) == true)
            {
                e.Handled = true;
                return;
            }
        }
        if (e.Key == global::Windows.System.VirtualKey.Escape)
        {
            if (SettingsPlaces.PageOf(_currentCategory) == "Integrations" && !_searchActive && NavigateIntegrationBack?.Invoke() == true)
            {
                e.Handled = true;
                return;
            }
            var picker = _catalogPickers.Concat(_start?.Pickers ?? []).Concat(_display?.Pickers ?? []).FirstOrDefault(p => p.IsPopupOpen);
            if (picker is not null) picker.ClosePopup();
            else if (Descendants(CatalogContent).OfType<SyncBackupView>().FirstOrDefault()?.ClosePreview() == true) { }
            else if (SettingsSearch.Text.Length > 0) ClearSearch_Click(this, new RoutedEventArgs());
            else if (CloseStartShortcut()) { }
            // The press that closed something on the page can still be held.
            else if (!e.KeyStatus.WasKeyDown) _ = RequestCloseAsync();
            e.Handled = true;
        }
    }

    // With a row key the shown page scrolls to that row, as --page <page>/<row key> asks.
    internal async void ShowCategory(string category, string? rowKey = null)
    {
        category = SettingsPlaces.PageOfRow(category, rowKey);
        if (await TryShowCategoryAsync(category) && rowKey is { Length: > 0 }) RevealRow(SettingsPlaces.RowOf(rowKey), category, deepLink: true);
    }

    private async Task<bool> ConfirmLeaveIntegrationAsync()
    {
        if (_checkingNavigation) return false;
        _checkingNavigation = true;
        try { return CanLeaveIntegrationAsync is null || await CanLeaveIntegrationAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { SessionHint.Text = Loc.T("Could not leave this page. Save your profile changes and try again."); return false; }
        finally { _checkingNavigation = false; }
    }

    internal async Task<bool> TryShowCategoryAsync(string category)
    {
        if (_checkingNavigation || category != _currentCategory && !await ConfirmLeaveIntegrationAsync()) return false;
        ShowCategoryCore(category);
        return true;
    }

    private void ShowCategoryCore(string category)
    {
        if (category != "Appearance") PreviewDismissed?.Invoke();
        // Rendering a page also covers a refresh after startup that was still waiting.
        _startupRefreshPending = false;
        // TextChanged can arrive after the programmatic clear. It must not rebuild
        // this page again and remove the control focused by OpenSearchResult.
        _searchActive = false;
        // A link on a page takes the focus away with it. On the way back it returns there; the buttons in the title bar keep it.
        var changed = category != _currentCategory;
        var followFocus = changed && !SettingsPlaces.Beside(_currentCategory, category) && !Look.HasFocus(TitleButtons);
        var origin = changed ? _trail.Go(_currentCategory, category, Focused()) : null;
        _currentCategory = category;
        _searchButtons.Clear();
        // Status notes belong to the page that set them.
        SessionHint.Text = "";
        ShowOwnPage(category);
        if (category == "Appearance") ShowDisplayPage();
        DisplayScroll.Visibility = category == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        var integration = SettingsPlaces.PageOf(category) == "Integrations";
        if (integration) IntegrationsHost.Child ??= _integrationsContent;
        else IntegrationDismissed?.Invoke();
        IntegrationsHost.Visibility = integration ? Visibility.Visible : Visibility.Collapsed;
        var workspace = WorkspaceCategories.Contains(category);
        ShowWide(category == "Home");
        WorkspaceHost.Child = workspace ? WorkspacePage?.Invoke(category) : null;
        WorkspaceHost.Visibility = workspace ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceChanged?.Invoke(workspace ? category : null);
        ShowPlace();
        ShowSearch();
        _ongoing?.PageChanged();
        if (WorkspaceHost.Child is RecorderView recorder) RenderRecorderDefaults(recorder.DefaultsPanel);
        var catalog = category is not ("Appearance" or SettingsPlaces.Start or SettingsPlaces.More) && !integration && !workspace;
        CatalogScroll.Visibility = catalog ? Visibility.Visible : Visibility.Collapsed;
        if (integration) IntegrationRequested?.Invoke(category);
        if (catalog)
        {
            _catalogPickers.Clear();
            CatalogContent.MaxWidth = WidthOf(category);
            SettingsCatalog.Render(category, CatalogContent, _values, _catalogPickers, () => ShowCategory(category), CommitShortcut, ShortcutProblem);
            ConfigureLiveSettings?.Invoke(category, CatalogContent, _catalogPickers);
            if (category == "General" && CatalogContent.Children.OfType<SettingsCard>().FirstOrDefault() is { } general)
            {
                var setup = new HandCursorButton { Content = Loc.T("Open setup wizard"),
                    Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
                setup.Click += (_, _) => ShowSetup();
                general.Children.Add(new SettingsRow().Set(Loc.T("TypeWhisper Setup"), Loc.T("Set up voice typing in a few simple steps."), setup));
            }
            CatalogScroll.ChangeView(null, 0, null, true);
        }
        if (!followFocus) return;
        if (origin is null || !FocusOrigin(origin)) FocusPage(FocusState.Programmatic);
        Look.Announce(PageTitle);
    }

    // The footer only appears for a status message.
    private void UpdateFooter() => SettingsFooter.Visibility =
        SetupHost.Child is null && SessionHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void RenderRecorderDefaults(StackPanel panel)
    {
        _catalogPickers.Clear();
        SettingsCatalog.Render("Recorder", panel, _values, _catalogPickers, () => ShowCategory("Recorder"));
        ConfigureLiveSettings?.Invoke("Recorder", panel, _catalogPickers);
        panel.Children.Insert(0, SettingsHelp.Label(Loc.T("Defaults"), Loc.T("Source choices are saved for your next recording. Changes never switch sources during an active recording."), 16));
    }

    internal void ShowRecoveryFromTray(bool allowNavigation)
    {
        if (_currentCategory == "Files & recovery") return;
        if (allowNavigation) ShowCategory("Files & recovery");
        else SessionHint.Text = Loc.T("Your saved audio is under Recordings, Recovery. This page stays open so that nothing you changed is lost.");
    }
    internal void ShowAccount() => ShowCategory("Account & about");
    // The setup wizard covers the settings; it stays in front until the user finishes or leaves it.
    internal void ShowSetting(string category, string key)
    {
        if (SetupHost.Child is null) OpenSearchResult(new(category, key, "", "", ""));
    }

    // A page shown while the app started was rendered before startup registered shortcuts and loaded plugins and
    // policy problems. Render it again, unless the user is working on it: then when focus leaves the page, a change on
    // it was applied or a menu or other popup closed, or when the page is shown again anyway.
    private bool _startupRefreshPending;

    internal void RefreshAfterStartup()
    {
        if (ShowsStart) _start?.ReadStartup();
        _startupRefreshPending = true;
        TryRefreshAfterStartup();
    }

    private void RetryRefreshAfterStartup()
    {
        if (_startupRefreshPending) DispatcherQueue.Enqueue(TryRefreshAfterStartup);
    }

    private void RetryRefreshAfterPopup(object? sender, object e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Primitives.Popup popup) popup.Closed -= RetryRefreshAfterPopup;
        RetryRefreshAfterStartup();
    }

    private void TryRefreshAfterStartup()
    {
        if (!_startupRefreshPending || SetupHost.Child is not null || _searchActive || _checkingNavigation || CatalogScroll.Visibility != Visibility.Visible
            || ShortcutRecorder.AnyEditing || CatalogContent.XamlRoot is not { } root
            // A change waiting for Apply (HTTP API port or token, history retention, a license key before Activate)
            // would be lost with the page, and one still running would show the values from before it.
            || UnappliedEdits.Any(Descendants(CatalogContent))) return;
        // A tooltip is not the user's work; any other open popup is. Closing it can leave focus outside the page, as the
        // search box's menu does, so the refresh is tried again then.
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Where(popup => popup.Child is not ToolTip).ToList();
        foreach (var popup in popups)
        {
            popup.Closed -= RetryRefreshAfterPopup;
            popup.Closed += RetryRefreshAfterPopup;
        }
        if (popups.Count > 0) return;
        for (var focused = FocusManager.GetFocusedElement(root) as DependencyObject; focused is not null; focused = VisualTreeHelper.GetParent(focused))
            if (ReferenceEquals(focused, CatalogContent)) return;
        var offset = CatalogScroll.VerticalOffset;
        ShowCategoryCore(_currentCategory);
        CatalogScroll.UpdateLayout();
        CatalogScroll.ChangeView(null, offset, null, true);
    }


    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        if (Searched is not null) SettingsSearch.Text = "";
        else ShowCategory(_currentCategory);
        SettingsSearch.Focus(FocusState.Keyboard);
    }

    private bool _returnToTrayAfterSetup;
    internal Task ShutdownSetupImportAsync() => SetupHost.Child is SetupWizard wizard ? wizard.ShutdownImportAsync() : Task.CompletedTask;

    /// <param name="step">The step to open, or null for the one the user got to.</param>
    internal void ShowSetup(bool returnToTray = false, int? step = null)
    {
        if (CreateSetupWizard is null) return;
        PreviewDismissed?.Invoke();
        _returnToTrayAfterSetup = returnToTray;
        foreach (var picker in _catalogPickers.Concat(_start?.Pickers ?? []).Concat(_display?.Pickers ?? [])) if (picker.IsPopupOpen) picker.ClosePopup();
        CatalogContent.Children.Clear(); _catalogPickers.Clear();
        SettingsFooter.Visibility = Visibility.Collapsed;
        SetupHost.Child = CreateSetupWizard(ExitSetup, step);
        SetupHost.Visibility = Visibility.Visible;
        _ongoing?.PageChanged();
        // Last, because the title bar goes by what the window shows.
        ShowFrame(settings: false);
    }

    // The page is the one setup leads to, such as the plugins for a speech recognition of another kind. "Home" stands
    // for the end of setup.
    private void ExitSetup(string page)
    {
        SetupHost.Child = null; SetupHost.Visibility = Visibility.Collapsed;
        if (_returnToTrayAfterSetup && page == "Home") { _returnToTrayAfterSetup = false; Close(); return; }
        _returnToTrayAfterSetup = false;
        ShowFrame(settings: true);
        UpdateFooter();
        ShowCategory(page == "Home" ? SettingsPlaces.Start : page);
        FocusPage(FocusState.Programmatic);
    }

    private void SettingsSearch_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Searched is { } page)
        {
            if (page.Enter is null || e.Key is not (global::Windows.System.VirtualKey.Down or global::Windows.System.VirtualKey.Up or global::Windows.System.VirtualKey.Enter)) return;
            page.Enter(e.Key == global::Windows.System.VirtualKey.Up ? -1 : e.Key == global::Windows.System.VirtualKey.Down ? 1 : 0);
            e.Handled = true;
            return;
        }
        if (e.Key == global::Windows.System.VirtualKey.Down && _searchButtons.Count > 0)
        {
            _searchButtons[0].Focus(FocusState.Keyboard);
            e.Handled = true;
        }
        else if (e.Key == global::Windows.System.VirtualKey.Enter && _searchButtons.FirstOrDefault()?.Tag is SettingSearchEntry entry)
        {
            OpenSearchResult(entry);
            e.Handled = true;
        }
    }

    /// <summary>Entries of the search that depend on what is installed, such as the pages of plugins.</summary>
    internal static Func<IEnumerable<SettingSearchEntry>> InstalledEntries { get; set; } = () => [];

    /// <summary>Everything the search finds, here and in the small window.</summary>
    internal static IEnumerable<SettingSearchEntry> SearchEntries => SettingsCatalog.SearchEntries.Concat(InstalledEntries());

    private void SettingsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_changingSearch || SearchPlaceholder is null || CatalogContent is null) return;
        var query = SettingsSearch.Text;
        SearchPlaceholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSettingsSearch.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Searched is { } page) { page.Search(query); return; }
        if (string.IsNullOrWhiteSpace(query))
        {
            if (_searchActive) ShowCategory(_currentCategory);
            return;
        }
        PreviewDismissed?.Invoke();
        _searchActive = true;
        IntegrationsHost.Visibility = Visibility.Collapsed;
        WorkspaceHost.Child = null;
        WorkspaceHost.Visibility = Visibility.Collapsed;
        ShowWide(false);
        StartScroll.Visibility = MoreScroll.Visibility = Visibility.Collapsed;
        ShowPlace();
        CatalogContent.MaxWidth = double.IsInfinity(WidthOf(_currentCategory)) ? WideWidth : WidthOf(_currentCategory);
        WorkspaceChanged?.Invoke(null);
        DisplayScroll.Visibility = Visibility.Collapsed;
        CatalogScroll.Visibility = Visibility.Visible;
        _catalogPickers.Clear();
        _searchButtons.Clear();
        CatalogContent.Children.Clear();
        var results = SettingsSearchIndex.Find(SearchEntries, query);
        CatalogContent.Children.Add(SearchText(results.Count == 0 ? Loc.T("No matching settings. Try a shorter term, such as microphone, language or overlay.")
            : results.Count == 1 ? Loc.T("{0} matching setting · select one to open its page", results.Count)
            : Loc.T("{0} matching settings · select one to open its page", results.Count), 13, true));
        var list = new SettingsCard();
        foreach (var result in results)
        {
            var button = new LinkRow(new IconTile(result.Icon), result.Label) { Tag = result };
            // The page first, because the user learns there where to find it next time.
            var problem = ShortcutProblem?.Invoke(result.Key)?.Reason;
            button.State(string.Join(" · ", new[] { DisplayName(result.Category), problem ?? result.Description }
                .Where(part => part.Length > 0 && part != result.Label)), problem is not null);
            AutomationProperties.SetName(button, Loc.T("Open {0} in {1}", result.Label, DisplayName(result.Category)));
            button.Click += (_, _) => OpenSearchResult(result);
            button.KeyDown += (_, key) =>
            {
                if (key.Key is not (global::Windows.System.VirtualKey.Down or global::Windows.System.VirtualKey.Up)) return;
                var index = _searchButtons.IndexOf(button) + (key.Key == global::Windows.System.VirtualKey.Down ? 1 : -1);
                if (index < 0) SettingsSearch.Focus(FocusState.Keyboard);
                else _searchButtons[Math.Min(index, _searchButtons.Count - 1)].Focus(FocusState.Keyboard);
                key.Handled = true;
            };
            _searchButtons.Add(button); list.Add(button);
        }
        if (results.Count > 0) CatalogContent.Children.Add(list);
        CatalogScroll.ChangeView(null, 0, null, true);
    }

    private static TextBlock SearchText(string text, double size, bool muted = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
        FontWeight = muted ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = (Brush)Application.Current.Resources[muted ? "MutedBrush" : "TextBrush"]
    };

    internal async void OpenSearchResult(SettingSearchEntry entry)
    {
        var category = SettingsPlaces.PageOfRow(entry.Category, entry.Key);
        if (!await TryShowCategoryAsync(category)) return;
        RevealRow(SettingsPlaces.RowOf(entry.Key), category);
    }

    // Scrolls the shown page to the row with the settings search key; a --page activation and a search result
    // use the same lookup. A search result lands a quarter down the page and takes focus. A deep link puts the
    // row's card at the top and leaves focus alone. A window that is still opening has no visual tree yet, so
    // the lookup is retried at idle priority for a few frames before it falls back to the start of the page.
    internal void RevealRow(string key, string category, int attempt = 0, bool deepLink = false)
    {
        DispatcherQueue.Enqueue(attempt == 0 ? Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal : Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            SettingsRoot.UpdateLayout();
            // Only the shown page counts; the other page hosts stay in the tree while collapsed.
            var elements = Descendants(SettingsRoot).Where(OnShownPage).ToArray();
            var target = elements.FirstOrDefault(element => Matches(element, key));
            if (target is null && key.Length > 0 && attempt < 20) { RevealRow(key, category, attempt + 1, deepLink); return; }
            for (DependencyObject? ancestor = target; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
                if (ancestor is FrameworkElement { Tag: Action reveal }) reveal();
            SettingsRoot.UpdateLayout();
            var visible = target is not null && IsVisible(target);
            if (!visible)
            {
                // Hidden dependent fields lead to their enabling option without changing it.
                var parentKey = DependentRowParents.GetValueOrDefault(key, "");
                target = elements.FirstOrDefault(element => Matches(element, parentKey));
            }
            if (target is not null && deepLink)
            {
                // A deep link shows the row's whole card from the top and leaves focus where it is.
                FrameworkElement anchor = target;
                for (DependencyObject? ancestor = target; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
                    if (ancestor is SettingsCard card) { anchor = card; break; }
                anchor.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0, VerticalOffset = -16 });
                return;
            }
            if (target is not null)
            {
                BringRow(target);
                if (!FocusRow(target)) FocusPage(FocusState.Keyboard);
                HoldRow(target);
            }
            else FocusPage(FocusState.Keyboard);
        });
    }

    private static void BringRow(FrameworkElement row) =>
        row.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.25 });

    // The focus scrolls just far enough for the control it is on, which can cut off the rest of the row, and a page
    // that has just opened still grows. So the row goes to its place once more after each of the two.
    private void HoldRow(FrameworkElement row)
    {
        DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => BringRow(row));
        DependencyObject? ancestor = row;
        while (ancestor is not (null or ScrollViewer)) ancestor = VisualTreeHelper.GetParent(ancestor);
        if (ancestor is not ScrollViewer { Content: FrameworkElement page }) return;
        var opened = Environment.TickCount64;
        page.SizeChanged += Grown;
        void Grown(object sender, SizeChangedEventArgs args)
        {
            // Later the user may have scrolled on.
            if (Environment.TickCount64 - opened > 1000 || !row.IsLoaded) page.SizeChanged -= Grown;
            else BringRow(row);
        }
    }

    // The control of the row, a word of a sentence that can be changed, or at least the explanation of the row.
    private static bool FocusRow(FrameworkElement row)
    {
        if (row is Control own && own.Focus(FocusState.Keyboard)) return true;
        var controls = Descendants(row).OfType<Control>().Where(control => control is Button or TextBox or ToggleSwitch && control.IsTabStop && control.IsEnabled).ToArray();
        return controls.FirstOrDefault(control => !SettingsHelp.IsHelp(control))?.Focus(FocusState.Keyboard) == true
            || Descendants(row).OfType<TextBlock>().SelectMany(text => text.Inlines.OfType<Microsoft.UI.Xaml.Documents.Hyperlink>()).FirstOrDefault()?.Focus(FocusState.Keyboard) == true
            || controls.FirstOrDefault()?.Focus(FocusState.Keyboard) == true;
    }

    // Row keys come from the command line too, so names and tags match without regard to case.
    private static bool Matches(FrameworkElement element, string key) => key.Length > 0
        && (string.Equals(element.Name, key, StringComparison.OrdinalIgnoreCase) || string.Equals(element.Tag as string, key, StringComparison.OrdinalIgnoreCase));

    private static readonly Dictionary<string, string> DependentRowParents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AudioDuckingLevel"] = "AudioDuckingEnabled",
        ["SpokenFeedbackVoiceId"] = "SpokenFeedbackEnabled",
        ["SpokenFeedbackProviderId"] = "SpokenFeedbackEnabled",
        ["SilenceAutoStopSeconds"] = "SilenceAutoStopEnabled",
        ["TranslationTargetLanguage"] = "TranscriptionTask",
        ["LockPasteToFocusedField"] = "AutoPaste",
        ["VocabularyBoostingEnabledPackIds"] = "VocabularyBoostingEnabled",
        ["VocabularyBoostingSelectedIndustryPresetId"] = "VocabularyBoostingEnabled"
    };

    // False below a page host that is collapsed, true for the title bar and the shown page.
    private bool OnShownPage(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current == StartScroll || current == MoreScroll || current == DisplayScroll || current == IntegrationsHost || current == WorkspaceHost || current == CatalogScroll)
                return ((UIElement)current).Visibility == Visibility.Visible;
        return true;
    }

    private static bool IsVisible(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static IEnumerable<FrameworkElement> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element) yield return element;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
