using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// App views shown as pages of the settings window.
public sealed partial class MainWindow
{
    private readonly RecorderView RecorderView = new();
    private readonly WorkflowsView WorkflowsView = new();
    private string _workflowQuery = "";
    private ModelsView? _models;
    private ActivityView? _statistics;
    private SyncBackupView? _backup;
    private Grid? _backupPage;
    // The settings page now showing one of these views, or null.
    private string? _settingsPage;
    // Runs once the requested page is shown; a new window first shows the history.
    private (string Category, Action Run)? _afterSettingsPageShown;
    private bool _settingsPageExited;

    private void InitializeSettingsPages()
    {
        SettingsWindow.InstalledEntries = InstalledSearchEntries;
        _dictation.DownloadAgain = (plugin, model, name, speech) => EnsureModels().DownloadAgain(plugin, model, name, speech);
        // A dictation that starts on the history shows its text there. The view of a module takes its own.
        _dictation.PageTarget = window => _settingsWindow?.ShowsPage("Home", window) == true && _history?.ShowsModule != true ? _pageDictation : null;
        WorkflowsView.ClearSearchRequested += (_, _) => { SearchWorkflows(""); _settingsWindow?.RefreshSearch(); };
        WorkflowsView.DetailModeChanged += _ => _settingsWindow?.RefreshSearch();
        WorkflowsView.ExitRequested += (_, _) => _settingsPageExited = true;
    }

    private void SearchWorkflows(string query) { _workflowQuery = query; WorkflowsView.Filter(query.Trim()); }

    /// <summary>What the search field in the title bar finds on a page that has more than settings.</summary>
    private PageSearch? SearchOf(string category) => category switch
    {
        "Home" => _history?.Search,
        "Workflows" when !WorkflowsView.IsDetail => new(Loc.T("Search workflows…"), () => _workflowQuery, SearchWorkflows, move => { if (move != 0) WorkflowsView.MoveSelection(move); }),
        "Dictionary" or "Snippets" => _lexicon?.Search,
        "Integrations" or SettingsWindow.DiscoverCategory => PluginSearch,
        "Models" or SettingsPlaces.TextModels => _models?.Search,
        _ => null
    };

    private void OpenSettingsPage(string category, Action? afterShown = null, string? rowKey = null)
    {
        if (_profileRestoreClosing) return;
        _afterSettingsPageShown = afterShown is null ? null : (category, afterShown);
        OpenSettings();
        _settingsWindow?.ShowCategory(category, rowKey);
    }

    private FrameworkElement? SettingsPage(string category)
    {
        // Presenting resets a page; keep its state while it stays selected.
        var entering = _settingsPage != category;
        switch (category)
        {
            case "Home":
                var history = EnsureHistory();
                if (entering)
                {
                    if (_readiness is { } readiness) history.ShowReadiness(readiness);
                    history.Present();
                }
                return history;
            case "Workflows":
                if (entering && !WorkflowsView.IsDetail) SearchWorkflows("");
                if (entering) WorkflowsView.LoadExamples();
                return WorkflowsView;
            case "Dictionary" or "Snippets":
                EnsureLexicon();
                if (entering) _lexicon!.Present(category == "Snippets");
                return _lexicon;
            case "Models" or SettingsPlaces.TextModels:
                EnsureModels();
                if (entering) _models!.Present(category == SettingsPlaces.TextModels);
                return _models;
            case "Recorder":
                return RecorderView;
            case "File transcription":
                EnsureFileTranscription();
                if (entering) _fileTranscription!.Present();
                return _fileTranscription;
            case "Statistics":
                if (_statistics is null)
                {
                    _statistics = new ActivityView();
                    _statistics.Connect(_dictation.HistoryReader, () => _dictation.OutputPreferences.Current.SaveToHistory);
                    _statistics.NavigateRequested += NavigateFromSettingsPage;
                }
                if (entering) _statistics.Present();
                return _statistics;
            case "Sync & backup":
                return _backupPage ?? CreateBackupPage();
            default:
                return null;
        }
    }

    private Grid CreateBackupPage()
    {
        _backup = new SyncBackupView();
        _backup.StepChanged += () => _settingsWindow?.RefreshSearch();
        _backup.ConnectRestore(RestoreProfile);
        _backup.ConnectDeleteAllData(DeleteAllData);
        var page = _backupPage = new Grid();
        var body = new StackPanel { Spacing = 20 };
        body.Children.Add(_backup);
        page.Children.Add(new ScrollViewer { Content = body, Padding = new Thickness(12, 4, 12, 16),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        return page;
    }

    private void SettingsPageChanged(string? category)
    {
        var previous = _settingsPage;
        _settingsPage = category;
        if (previous == "Recorder" && category != "Recorder") RecorderView.SetPresented(false);
        if (category == "Recorder" && previous != "Recorder") RecorderView.SetPresented(true);
        if (category is null) { _afterSettingsPageShown = null; return; }
        if (_afterSettingsPageShown is not { } after || after.Category != category) return;
        _afterSettingsPageShown = null;
        after.Run();
    }

    // Whether a page shows one entry of its list, which has a title of its own and leads back to the list.
    private bool SettingsPageDetail(string category) => category == "Workflows" ? WorkflowsView.IsDetail
        : _openPlugin is null && _discoverSettings && MarketplaceView.IsDetail && SettingsPlaces.PageOf(category) == "Integrations";

    // Whether something is open on a page that a step back closes before it leaves the page. Lists of choices and a search
    // within the page do not count: they are closed or cleared with Esc.
    private bool SettingsPageStep(string category) => SettingsPageDetail(category) || category switch
    {
        "Home" => _history?.Editing == true,
        "File transcription" => _fileTranscription?.ShowsResult == true,
        "Sync & backup" => _backup?.ShowsPreview == true,
        _ => false
    };

    // Esc first leaves a page's detail view; on its top level it closes Settings as usual.
    private bool SettingsPageBack(string category)
    {
        _settingsPageExited = false;
        switch (category)
        {
            case "Home": return _history?.GoBack() == true;
            case "Workflows": WorkflowsView.GoBack(); break;
            case "Dictionary" or "Snippets": if (_lexicon is null) return false; _lexicon.GoBack(); break;
            case "File transcription": if (_fileTranscription is null) return false; _fileTranscription.GoBack(); break;
            case "Statistics": return _statistics?.CloseRangeIfOpen() == true;
            case "Sync & backup": return _backup?.ClosePreview() == true;
            default: return false;
        }
        return !_settingsPageExited;
    }

    private void SettingsPageKey(string category, KeyRoutedEventArgs e)
    {
        if (category == "File transcription") _fileTranscription?.HandleActionKey(e);
    }

    // The first section of the privacy page: what is kept can be seen there.
    private SettingsRow HistoryWorkspaceRow()
    {
        var open = new HandCursorButton { Content = Loc.T("Open History"), Style = (Style)Application.Current.Resources["PrimaryButtonStyle"] };
        open.Click += (_, _) => ShowHistoryFromTray();
        return new SettingsRow().Set(Loc.T("History workspace"),
            Loc.T("Search, review, edit, copy and export your transcriptions."), open);
    }

    private void NavigateFromSettingsPage(string destination)
    {
        if (destination == "History") ShowHistoryFromTray();
        else if (destination == "Setup") OpenSetup();
        else if (destination == "Statistics") OpenSettingsPage("Statistics");
        else OpenSettings();
    }

    private async Task RefreshSettingsPagesAsync()
    {
        if (_settingsPage == "Statistics" && _statistics is not null) await _statistics.RefreshAsync();
        else if (_settingsPage == "Home" && _history is not null) await _history.RefreshAsync();
    }

    private ModelsView EnsureModels()
    {
        if (_models is not null) return _models;
        _models = new ModelsView(_dictation);
        _models.PluginRequested += OpenProviderSettings;
        _models.PageRequested += page => OpenSettingsPage(page);
        _models.DefaultsSaved += WorkflowsView.DefaultModelChanged;
        return _models;
    }

    private void EnsureLexicon()
    {
        if (_lexicon is not null) return;
        _lexicon = new LexiconView();
        _lexicon.ConnectTraining(_dictation);
        _lexicon.SearchChanged += () => _settingsWindow?.RefreshSearch();
        _lexicon.ExitRequested += () => _settingsPageExited = true;
    }

    private void EnsureFileTranscription()
    {
        if (_fileTranscription is not null) return;
        _fileTranscription = new FileTranscriptionView();
        _fileTranscription.Connect(_dictation);
        _fileTranscription.StepChanged += () => _settingsWindow?.RefreshSearch();
        _fileTranscription.ExitRequested += () => _settingsPageExited = true;
    }

    internal void OpenLexicon(bool snippets = false, string? section = null) =>
        OpenSettingsPage(snippets ? "Snippets" : "Dictionary", section is null ? null : () => _lexicon?.Present(snippets, section));

    internal void OpenFileTranscription(Action? afterShown = null) => OpenSettingsPage("File transcription", afterShown);
    internal void OpenStatistics() => OpenSettingsPage("Statistics");
    internal void OpenSyncBackup() => OpenSettingsPage("Sync & backup");
    private void OpenWorkflows(Action? afterShown = null) => OpenSettingsPage("Workflows", afterShown);
    private void OpenRecorder(Action? afterShown = null) => OpenSettingsPage("Recorder", afterShown);
}
