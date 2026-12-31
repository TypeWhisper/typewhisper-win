using System.Collections.ObjectModel;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.Presentation;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace TypeWhisper.WinUI;

public sealed partial class MarketplaceView : UserControl
{
    private IReadOnlyList<MarketplaceItem> _catalog = [];
    private LocalDictationSession? _runtime;
    private IReadOnlyList<PortableCatalogEntry> _entries = [];
    private bool _fetching;
    private bool _fetchFailed;
    // The catalog of the shared update state this page has dealt with last, or null before the first one.
    private IReadOnlyList<PortableCatalogEntry>? _seen;
    private bool _restarting;
    internal Func<Task<string?>>? RestartRequested { get; set; }
    private string? _error;
    private string? _operationMessage;
    private Func<string, bool> _isInstalled = _ => false;
    private MarketplaceItem? _opened;
    private string _query = string.Empty;
    private string _categoriesFilter = string.Empty;
    private bool _reviewing;
    private CancellationTokenSource? _installation;
    internal bool IsDetail { get; private set; }
    internal bool IsInstalling => _installation is not null;
    private bool IsPageVisible() => ViewSubscriptions.IsShown(this);
    // The view lives as long as the app and hears every change, also while Settings is closed or shows another page.
    private readonly TypeWhisper.Presentation.DeferredPageRefresh _pageRefresh = new();
    internal ObservableCollection<MarketplaceItem> FilteredItems { get; } = [];
    internal event EventHandler? ClearSearchRequested;
    internal event Action<bool>? DetailModeChanged;
    internal event Action<string>? ManageRequested;
    internal event Action? PremiumRequested;

    public MarketplaceView()
    {
        InitializeComponent();
        OngoingWorkBar.KeepClear(ContextActionsFooter);
        AutomationProperties.SetName(MarketList, Loc.T("Available plugins"));
        AutomationProperties.SetName(InstallProgress, Loc.T("Plugin installation progress"));
        MarketAccessHeading.Text = Loc.T("Good to know");
        MarketUpdateAllButton.Content = Loc.T("Update all");
        MarketCancelButton.Content = Loc.T("Cancel");
        AutomationProperties.SetName(MarketCancelButton, Loc.T("Cancel installation"));
        MarketPrimaryButton.Content = Loc.T("Install");
        Look.CollapseWhenEmpty(ContextActionsFooter, MarketUpdateAllButton, UpdateNotice);
        EntryActionMenu.Attach(this, () => EntryActionMenu.FromButtons(MarketActions).Concat(EntryActionMenu.FromButtons(ContextActionsFooter)));
        CatalogFilters.SelectionChanged += id => { _categoriesFilter = id == "all" ? "" : id; Filter(_query); };
        UpdateCategories();
        Filter(string.Empty);
    }

    internal void ConfigureRuntime(LocalDictationSession runtime)
    {
        _runtime = runtime;
        runtime.Packages.Updates.Changed += () => DispatcherQueue.Enqueue(RefreshWhenShown);
        _isInstalled = runtime.Packages.Store.IsInstalled;

        Loaded += async (_, _) => await RefreshCatalogAsync(automatic: true);
        runtime.Changed += () => DispatcherQueue.Enqueue(RefreshWhenShown);
        runtime.ActionsAvailable += RefreshWhenShown;
        WinUIManagedPolicy.Changed += _ => DispatcherQueue.Enqueue(RefreshWhenShown);
        PremiumView.Access.Changed += () => DispatcherQueue.Enqueue(RefreshWhenShown);
    }

    // Like the Premium page, Discover offers nothing that needs Premium while the organization provides the license or
    // policy suppresses optional prompts.
    private static bool OffersPremium => !WinUILicensing.Managed
        && !TypeWhisper.Presentation.OnboardingPolicy.SuppressOptionalPrompts(WinUIManagedPolicy.Current);

    private bool CanDownloadPremium => _runtime?.Packages.Store.CanDownloadPremium == true;

    // The modules' engines that would run on this PC with Premium.
    private MarketplaceItem[] PremiumItems() => _runtime is null || !OffersPremium ? [] :
        [.. _runtime.ModuleEngines.Where(engine => engine.NeedsPremium).Select(engine => engine.Manifest).Select(manifest =>
            new MarketplaceItem(new(manifest.Id, PluginTexts.Name(manifest.Id, manifest.Name), PluginTexts.Description(manifest.Id, manifest.Description), "plugin", PluginTexts.Names(["transcription"]),
                Loc.T("Part of TypeWhisper Premium. It runs on this PC, so audio stays on the PC."), "", "") { OwnName = manifest.Name }, "TypeWhisper")
            { CategoriesIds = ["transcription"], Locality = ContentLocality.Local, Premium = true, ModuleEngine = true, PremiumLocked = true })];

    // A Premium engine follows the catalog entries that share the first word of its name, such as the free plugin of
    // the same model, and leads the list when there are none.
    private static List<MarketplaceItem> WithPremium(IEnumerable<MarketplaceItem> catalog, IEnumerable<MarketplaceItem> premium)
    {
        var items = catalog.ToList();
        foreach (var item in premium)
        {
            var brand = item.Title.Split(' ', 2)[0];
            var last = items.FindLastIndex(other => !other.Premium && other.Title.Split(' ', 2)[0].Equals(brand, StringComparison.CurrentCultureIgnoreCase));
            items.Insert(last + 1, item);
        }
        return items;
    }

    // A change refreshes the page while it is shown; a hidden page catches up when Present shows it again.
    private void RefreshWhenShown()
    {
        if (!_pageRefresh.OnChange(IsPageVisible())) return;
        if (IsDetail) UpdateDetail();
        else Filter(_query);
    }

    /// <summary>Shows the list for the search text, or brings an open detail page up to date after it was hidden.</summary>
    internal void Present(string query)
    {
        if (!IsDetail)
        {
            Filter(query);
            // The page was loaded while automatic checks were off, and they are on by now.
            if (IsLoaded && _seen is null && !_fetchFailed) _ = RefreshCatalogAsync(automatic: true);
        }
        else if (_pageRefresh.OnShown()) UpdateDetail();
    }

    // Policy judges a catalog entry by its ID, locality and categories; an installed package is judged on its own page.
    private string? Refusal(MarketplaceItem item) => _runtime is not null && _entries.FirstOrDefault(entry => entry.Id == item.Plugin.Id) is { } entry
        ? _runtime.Packages.Store.InstallRefusal(entry) : null;

    // Why the installed plugins could not be loaded, or null. Nothing can be installed then. A startup that fails before
    // it reaches the plugin storage leaves only the session's error.
    private string? StorageError => _runtime is null || _runtime.Packages.Store.Initialized ? null
        : _runtime.Packages.Store.InitializationError ?? _runtime.LocalPluginError;

    private async Task RefreshCatalogAsync(bool automatic)
    {
        if (_runtime is null || _fetching || _installation is not null) return;
        var updates = _runtime.Packages.Updates;
        if (updates.Refusal is not null || automatic && updates.AutomaticChecksOff) { Filter(_query); return; }
        _fetching = true; _fetchFailed = false; _error = null;
        ShowEmptyState(0);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            updates.AcceptCatalog(await _runtime.Packages.Catalog.FetchAsync(timeout.Token));
            ShowCatalog(updates.Entries);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _catalog = []; _entries = [];
            _fetchFailed = true;
            _seen = updates.Entries;
            AppDiagnostics.Write("plugin.catalog.failed", ex);
        }
        finally { _fetching = false; UpdateCategories(); Filter(_query); }
    }

    private void ShowCatalog(IReadOnlyList<PortableCatalogEntry> entries)
    {
        _entries = _seen = entries;
        _fetchFailed = false;
        _catalog = _entries.Select(entry => new MarketplaceItem(new(entry.Id, PluginTexts.Name(entry.Id, entry.Name), PluginTexts.Description(entry.Id, entry.Description),
                "plugin", PluginTexts.Names(entry.Categories), Loc.T("Plugins run with your Windows user's permissions. Install only publishers you trust."),
                entry.Version, entry.MinHostVersion) { OwnName = entry.Name }, entry.Author)
                { CategoriesIds = entry.Categories, Locality = PluginLocalityMap.ToContentLocality(entry.ResolvedLocality), Supported = entry.Supports(LocalCtcVocabulary.HostVersion, PortablePluginCatalog.Architecture),
                  Premium = entry.RequiresPremium }).OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        UpdateCategories();
    }

    // Why the list shows no plugin, and the button that helps. Beside Premium offers, which need no catalog, the same is
    // said above the list.
    private void ShowEmptyState(int available)
    {
        var updates = _runtime?.Packages.Updates;
        var refusal = updates?.Refusal;
        var (title, description, button) =
            _fetching ? (Loc.T("Loading plugins…"), "", null)
            : _catalog.Count > 0 ? available == 0
                ? (Loc.T("All available plugins are installed"), Loc.T("You find them under Installed. Check again later for new plugins."), refusal is null ? Loc.T("Refresh catalog") : null)
                : (Loc.T("No matching plugins"), Loc.T("Try another search or category."), Loc.T("Reset filters"))
            : refusal is not null ? (Loc.T("Catalog unavailable"), refusal, null)
            : _fetchFailed ? (Loc.T("Catalog unavailable"), Loc.T("The plugin catalog could not be loaded. Your installed plugins remain available. Try again shortly."), Loc.T("Retry"))
            : _seen is not null ? (Loc.T("No plugins published yet"), Loc.T("The catalog is ready. Plugins will appear here when they are published."), Loc.T("Retry"))
            : updates is { AutomaticChecksOff: true } ? (Loc.T("Plugins not loaded yet"),
                WinUIManagedPolicy.AutomaticOnlineChecksRefusal + " " + Loc.T("You can load the list of plugins yourself."), Loc.T("Load plugins"))
            // The organization has just allowed online checks again. The list loads when the page is opened next.
            : (Loc.T("Plugins not loaded yet"), "", (string?)Loc.T("Load plugins"));
        EmptyTitle.Text = CatalogNoticeTitle.Text = title;
        EmptyDescription.Text = CatalogNoticeDescription.Text = description;
        CatalogNoticeDescription.Visibility = description.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MarketEmptyState.Visibility = FilteredItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // A first load that runs on its own is not announced: the notice would only move the offers for a moment.
        if (_catalog.Count > 0 || FilteredItems.Count == 0) CatalogNotice.Visibility = Visibility.Collapsed;
        else if (!_fetching) CatalogNotice.Visibility = Visibility.Visible;
        foreach (var action in new[] { ResetFiltersButton, CatalogNoticeButton })
        {
            action.Visibility = button is null ? Visibility.Collapsed : Visibility.Visible;
            if (button is null) continue;
            action.Content = button;
            AutomationProperties.SetName(action, button);
        }
    }

    internal void Filter(string query)
    {
        if (IsDetail) return;
        _pageRefresh.OnRefreshed();
        // Without automatic checks this page shows what a check under Account & about has loaded meanwhile.
        if (!_fetching && _runtime?.Packages.Updates is { AutomaticChecksOff: true, Checked: true } updates && !ReferenceEquals(updates.Entries, _seen))
            ShowCatalog(updates.Entries);
        UpdateAllAction();
        _query = query;
        // A plugin only Premium can download is offered to a PC that can download it, and otherwise where Discover may
        // offer Premium.
        var canDownloadPremium = CanDownloadPremium;
        var available = _catalog.Where(item => !_isInstalled(item.Plugin.Id) && (!item.Premium || canDownloadPremium || OffersPremium)).ToArray();
        bool Matches(MarketplaceItem item) => (_categoriesFilter.Length == 0 || item.CategoriesIds.Any(id => PluginTexts.Purpose(id) == _categoriesFilter))
            && (item.Plugin.Matches(query) || item.Categories.Contains(query, StringComparison.OrdinalIgnoreCase));
        var storageFailed = StorageError is not null;
        var listed = available.Where(Matches)
            .Select(item => item with { Installed = _isInstalled(item.Plugin.Id), Refusal = Refusal(item),
                UpdateAvailable = HasUpdate(item), PendingRestart = _runtime?.Packages.Store.PendingRestart(item.Plugin.Id) == true,
                PremiumLocked = item.Premium && !canDownloadPremium, StorageFailed = storageFailed }).ToArray();
        var items = WithPremium(listed.Where(item => !item.Premium), [.. listed.Where(item => item.Premium), .. PremiumItems().Where(Matches)]);
        // An unchanged list keeps its rows; rebuilding it would create every row and decode its logo again.
        if (!items.SequenceEqual(FilteredItems))
        {
            FilteredItems.Clear();
            foreach (var item in items) FilteredItems.Add(item);
        }
        ShowEmptyState(available.Length);
    }

    /// <summary>Moves on from the search field: an arrow key into the list, Enter to the first plugin found.</summary>
    internal void EnterResults(int move)
    {
        if (IsDetail || FilteredItems.Count == 0) return;
        if (move == 0) Open(FilteredItems[0]);
        else FocusItem(FilteredItems[0], FocusState.Keyboard);
    }

    private void FocusItem(MarketplaceItem item, FocusState state)
    {
        MarketList.ScrollIntoView(item);
        MarketList.UpdateLayout();
        (MarketList.ContainerFromItem(item) as Control ?? MarketList).Focus(state);
    }

    private void Open(MarketplaceItem item)
    {
        _opened = item; _error = null;
        IsDetail = true;
        UpdateAllAction();
        MarketListPage.Visibility = Visibility.Collapsed;
        MarketDetailPage.Visibility = MarketHeader.Visibility = Visibility.Visible;
        DetailModeChanged?.Invoke(true);
        UpdateDetail();
        MarketDetailPage.ChangeView(null, 0, null, true);
        MarketPrimaryButton.Focus(FocusState.Programmatic);
    }

    private void Item_Click(object sender, ItemClickEventArgs e) => Open((MarketplaceItem)e.ClickedItem);

    private bool HasUpdate(MarketplaceItem item) => _runtime?.Packages.Store.InstalledVersion(item.Plugin.Id) is { } current &&
        Version.TryParse(current, out var installed) && Version.TryParse(item.Plugin.Version, out var available) && available > installed;

    private void UpdateDetail()
    {
        if (_opened is not { } item || _runtime is null) return;
        if (item.ModuleEngine) { UpdatePremiumDetail(item); return; }
        if (item.Premium && !CanDownloadPremium && !_isInstalled(item.Plugin.Id)) { UpdateLockedDetail(item); return; }
        var installed = _isInstalled(item.Plugin.Id);
        var update = HasUpdate(item);
        var pending = _runtime.Packages.Store.PendingRestart(item.Plugin.Id);
        var busy = _installation is not null || _runtime.Packages.Updates.Busy;
        // An installed package with an update is judged like a new install: the update is a download.
        var refusal = installed && !update ? null : Refusal(item);
        var storageError = StorageError;
        var loading = storageError is null && !_runtime.Packages.Store.Initialized;
        ShowHeader(item);
        MarketCompatibility.Text = Loc.T("The download is encrypted and checked before it is installed. Version {0} needs TypeWhisper {1} or newer.", item.Plugin.Version, item.Plugin.MinimumHostVersion);
        MarketStatus.Text = busy ? Loc.T("Installing…") : _error is not null ? pending ? Loc.T("Restart unavailable") : Loc.T("Installation failed") : pending ? Loc.T("Restart required") : !item.Supported ? Loc.T("Not compatible") : refusal is not null ? Loc.T("Not allowed") : storageError is not null ? Loc.T("Unavailable") : loading ? Loc.T("Loading installed plugins…") : update ? Loc.T("Update available") : installed ? Loc.T("Installed") : "";
        MarketStatusExplanation.Text = _error ?? (busy ? _runtime.Packages.Updates.Busy ? PluginUpdateStatus.Text(_runtime.Packages.Updates) : _operationMessage ?? Loc.T("Preparing installation…")
            : pending ? Loc.T("Restart TypeWhisper to use the update. The current version remains available until then.")
            : !item.Supported ? Loc.T("This package does not support your TypeWhisper version or Windows architecture.")
            : refusal is not null ? refusal
            : storageError is not null ? Loc.T("The installed plugins could not be loaded, so nothing can be installed. Restart TypeWhisper. If this message stays, export a support report under For developers and report the problem. Details: {0}", storageError)
            : installed && !update ? Loc.T("Open plugin settings to finish setup or manage its models.")
            : "");
        MarketState.Visibility = MarketStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        MarketPrimaryButton.Visibility = refusal is null ? Visibility.Visible : Visibility.Collapsed;
        MarketPrimaryButton.Content = _restarting ? Loc.T("Restarting…") : busy ? Loc.T("Installing…") : pending ? Loc.T("Restart now · Enter") : update ? Loc.T("Update") : installed ? Loc.T("Open settings") : Loc.T("Install");
        AutomationProperties.SetName(MarketPrimaryButton, MarketPrimaryButton.Content + ", " + item.Title);
        MarketPrimaryButton.IsEnabled = !_restarting && !busy && item.Supported && _runtime.Packages.Store.Initialized
            && (!pending || RestartRequested is not null);
        MarketCancelButton.Visibility = _installation is not null ? Visibility.Visible : Visibility.Collapsed;
        InstallProgress.Visibility = _installation is not null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowHeader(MarketplaceItem item)
    {
        MarketIcon.PluginId = item.Plugin.Id;
        MarketTitle.Text = item.Title;
        MarketMeta.Text = string.Join(" · ", new[] { item.Categories, PluginTexts.Place(item.Locality), item.Publisher }.Where(part => part.Length > 0));
        MarketDescription.Text = item.Description;
        MarketAccess.Text = item.Plugin.Permissions;
    }

    // A module's engine installs nothing: it leads to Premium, or to its settings once Premium is there.
    private void UpdatePremiumDetail(MarketplaceItem item)
    {
        var engine = _runtime?.ModuleEngine(item.Plugin.Id);
        var needsPremium = engine is { NeedsPremium: true };
        ShowHeader(item);
        MarketState.Visibility = Visibility.Visible;
        MarketCompatibility.Text = Loc.T("Included with TypeWhisper Premium.");
        MarketStatus.Text = needsPremium ? Loc.T("Premium") : Loc.T("Installed");
        MarketStatusExplanation.Text = needsPremium ? engine!.UnavailableReason ?? "" : Loc.T("Open plugin settings to finish setup or manage its models.");
        // Once the offer is withdrawn, an open detail keeps only the way to the settings of an engine that runs.
        MarketPrimaryButton.Visibility = needsPremium && !OffersPremium ? Visibility.Collapsed : Visibility.Visible;
        MarketPrimaryButton.Content = needsPremium ? Loc.T("Show Premium") : Loc.T("Open settings");
        AutomationProperties.SetName(MarketPrimaryButton, (string)MarketPrimaryButton.Content);
        MarketPrimaryButton.IsEnabled = engine is not null;
        MarketCancelButton.Visibility = InstallProgress.Visibility = Visibility.Collapsed;
    }

    // A plugin only Premium can download, on a PC without Premium: it leads to the Premium page instead of installing.
    private void UpdateLockedDetail(MarketplaceItem item)
    {
        ShowHeader(item);
        MarketState.Visibility = Visibility.Visible;
        MarketCompatibility.Text = Loc.T("Included with TypeWhisper Premium.");
        MarketStatus.Text = Loc.T("Premium");
        MarketStatusExplanation.Text = _error ?? Loc.T("Install it with a commercial license or a Premium account.");
        // A detail that stays open after the offer was withdrawn no longer leads to Premium.
        MarketPrimaryButton.Visibility = OffersPremium ? Visibility.Visible : Visibility.Collapsed;
        MarketPrimaryButton.Content = Loc.T("Show Premium");
        AutomationProperties.SetName(MarketPrimaryButton, Loc.T("Show Premium"));
        MarketPrimaryButton.IsEnabled = !_restarting;
        MarketCancelButton.Visibility = InstallProgress.Visibility = Visibility.Collapsed;
    }

    private void ShowList(bool reset)
    {
        CancelPending();
        _reviewing = false;
        IsDetail = false;
        MarketListPage.Visibility = Visibility.Visible;
        // The heading is the name of an open plugin. Above the list the page has its own.
        MarketDetailPage.Visibility = MarketHeader.Visibility = Visibility.Collapsed;
        MarketPrimaryButton.Visibility = MarketCancelButton.Visibility = Visibility.Collapsed;
        DetailModeChanged?.Invoke(false);
        if (reset)
        {
            _query = _categoriesFilter = string.Empty;
            UpdateCategories();
            ClearSearchRequested?.Invoke(this, EventArgs.Empty);
        }
        Filter(_query);
        if (FilteredItems.FirstOrDefault(item => item.Plugin.Id == _opened?.Plugin.Id) is { } left) FocusItem(left, FocusState.Programmatic);
        else MarketList.Focus(FocusState.Programmatic);
    }

    internal void GoBack()
    {
        if (_reviewing || _installation is not null) CancelInstall();
        else if (IsDetail) ShowList(false);
    }

    private void CancelPending()
    {
        _installation?.Cancel();
    }

    private void CancelInstall()
    {
        CancelPending();
        _reviewing = false;
        UpdateDetail();
        MarketPrimaryButton.Focus(FocusState.Programmatic);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelInstall();

    private async void Primary_Click(object sender, RoutedEventArgs e)
    {
        if (_runtime is null || _opened is not { } item || _installation is not null || _runtime.Packages.Updates.Busy || _restarting) return;
        if (item.ModuleEngine)
        {
            if (_runtime.ModuleEngine(item.Plugin.Id) is not { } engine) return;
            if (!engine.NeedsPremium) ManageRequested?.Invoke(item.Plugin.Id);
            else if (OffersPremium) PremiumRequested?.Invoke();
            return;
        }
        if (item.Premium && !CanDownloadPremium && !_isInstalled(item.Plugin.Id))
        {
            if (OffersPremium) PremiumRequested?.Invoke();
            return;
        }
        if (_runtime.Packages.Store.PendingRestart(item.Plugin.Id))
        {
            if (RestartRequested is null) return;
            _restarting = true; _error = null; UpdateDetail();
            try { _error = await RestartRequested(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { _error = Loc.T("Restart could not finish. Close and reopen TypeWhisper to apply the update."); }
            finally { _restarting = false; if (IsDetail) UpdateDetail(); }
            return;
        }
        if (_isInstalled(item.Plugin.Id) && !HasUpdate(item)) { ManageRequested?.Invoke(item.Plugin.Id); return; }
        if (!item.Supported || Refusal(item) is not null) return;
        if (_isInstalled(item.Plugin.Id) && HasUpdate(item))
        {
            await _runtime.Packages.Updates.UpdateAsync(item.Plugin.Id);
            if (IsDetail) UpdateDetail();
            return;
        }
        // The catalog can be gone since this page opened, after it could not be loaded again.
        if (_entries.FirstOrDefault(entry => entry.Id == item.Plugin.Id) is not { } entry)
        {
            _error = Loc.T("The plugin catalog could not be loaded. Your installed plugins remain available. Try again shortly.");
            UpdateDetail();
            return;
        }
        using var operation = new CancellationTokenSource();
        _installation = operation; _error = null; _operationMessage = Loc.T("Preparing installation…"); SetProgress(0);
        // The button turns off, and Windows would send its focus to the start of the page.
        var focused = MarketPrimaryButton.FocusState;
        MarketCancelButton.Visibility = Visibility.Visible;
        MarketCancelButton.UpdateLayout();
        if (focused != FocusState.Unfocused) MarketCancelButton.Focus(focused);
        UpdateDetail();
        var openSettings = false;
        try
        {
            var restart = await _runtime.Packages.Store.InstallInBackgroundAsync(entry, new Progress<PluginInstallationProgress>(value =>
            {
                if (!ReferenceEquals(_installation, operation)) return;
                // The store words its steps in English.
                _operationMessage = value.Fraction is { } part ? Loc.T("Downloading · {0:0}%", part * 100) : Loc.T("Almost done…");
                SetProgress(value.Fraction);
                if (IsDetail) MarketStatusExplanation.Text = _operationMessage;
            }), operation.Token);
            openSettings = !restart && !operation.IsCancellationRequested && ReferenceEquals(_installation, operation);
            // A new install starts enabled so its settings page can show what it provides.
            // If enabling is refused (e.g. while recording), the page still offers Enable.
            if (openSettings && _runtime.GetPluginBinding(item.Plugin.Id) is { } binding && !binding.IsEnabled())
            {
                _operationMessage = Loc.T("Enabling {0}…", item.Plugin.Title);
                SetProgress(null);
                if (IsDetail) MarketStatusExplanation.Text = _operationMessage;
                if (await binding.ChangeEnabledAsync(true) is not null)
                    AppDiagnostics.Write($"plugin.install.enable-failed plugin={item.Plugin.Id}");
                // Enabling cannot be interrupted, but Cancel still keeps the user on this page.
                openSettings = !operation.IsCancellationRequested;
            }
        }
        catch (OperationCanceledException) { }
        catch (DownloadStalledException) { _error = Loc.T("The download stopped because no more data arrived. Check your internet connection and try again."); }
        catch (PremiumPluginDownloadException ex)
        {
            _error = ex.SessionEnded ? Loc.T("Your Premium account session has ended. Sign in again to install this plugin.")
                : Loc.T("This plugin needs TypeWhisper Premium.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure("plugin.install.failed", ex);
            _error = DownloadFailure.PluginText(ex);
        }
        finally
        {
            if (ReferenceEquals(_installation, operation))
            {
                _installation = null;
                if (openSettings && IsPageVisible())
                {
                    ShowList(true);
                    ManageRequested?.Invoke(item.Plugin.Id);
                }
                else if (IsDetail) { UpdateDetail(); if (IsPageVisible()) MarketPrimaryButton.Focus(FocusState.Programmatic); }
                else Filter(_query);
            }
        }
    }

    private void UpdateCategories()
    {
        var offered = _catalog.SelectMany(item => item.CategoriesIds).Select(PluginTexts.Purpose).ToHashSet();
        if (!offered.Contains(_categoriesFilter)) _categoriesFilter = "";
        CatalogFilters.SetItems([new Tab("all", Loc.T("All")), .. PluginTexts.Purposes.Where(offered.Contains).Select(purpose => new Tab(purpose, PluginTexts.PurposeName(purpose)))],
            _categoriesFilter.Length == 0 ? "all" : _categoriesFilter);
    }

    private async void Reset_Click(object sender, RoutedEventArgs e) { ShowList(true); await RefreshCatalogAsync(automatic: false); }
    private void SetProgress(double? progress)
    {
        InstallProgress.IsIndeterminate = progress is null || !double.IsFinite(progress.Value);
        if (!InstallProgress.IsIndeterminate) InstallProgress.Value = Math.Clamp(progress!.Value, 0, 1);
    }
    internal void ResetNavigation() => ShowList(true);
}
