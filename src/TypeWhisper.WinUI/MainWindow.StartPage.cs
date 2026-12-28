using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What the start page of the large window shows and does, and what the search finds beside the settings.
public sealed partial class MainWindow
{
    private int _startCounts;

    private StartPage CreateStartPage() => new(new(_dictation, _settingsValues, value =>
        {
            var error = ChangeGlobalShortcut(GlobalShortcuts.MainDictation, value);
            QueueNavigationStatus();
            return error;
        }, TakeMissingStep, mode => _settingsWindow?.ChooseDisplay(mode), ChangeStartupFromUserAsync, ApplyStartupPolicyAsync, CountForStart, _shortcutProblems.Of));

    // Reads the files in the background. The page is there before, with room for the numbers.
    private void CountForStart()
    {
        var generation = ++_startCounts;
        _ = Task.Run(() =>
        {
            try
            {
                var saves = _dictation.OutputPreferences.Current.SaveToHistory;
                var workflows = ReadWorkflows();
                var counts = new Dictionary<string, string>
                {
                    ["Home"] = StartPageCounts.History(saves ? _historyService.TotalRecords : 0, saves),
                    ["Workflows"] = StartPageCounts.Workflows(workflows.Count, workflows.Count(workflow => workflow.IsEnabled)),
                    ["Dictionary"] = StartPageCounts.Words(new Lexicon(DictationDictionarySnapshot.StoragePath, DictationSnippetSnapshot.StoragePath).Entries.Count)
                };
                DispatcherQueue.Enqueue(() => { if (generation == _startCounts && !_closing) _settingsWindow?.ShowCounts(counts); });
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("start.counts.failed", ex); }
        });
    }

    // The pages of the installed plugins, and the sections that a module adds to a page.
    private IEnumerable<SettingSearchEntry> InstalledSearchEntries()
    {
        foreach (var (id, title) in PluginsView.Installed)
            yield return new("plugin:" + id, "", title, Loc.T("Plugin settings"), "plugin", "API key account login");
        foreach (var section in ModuleCatalog.SettingsSections.Where(section => !string.IsNullOrWhiteSpace(section.Title)))
            yield return new(ModuleContributionCatalog.SettingsCategory(section.Page), ModuleContributionCatalog.SettingsSectionKey(section.Id), section.Title, "", "plugin");
        // Only there with a module that tells speakers apart.
        if (ModuleCatalog.SpeakerTexts is not null) yield return new("Recorder", "RecorderSpeakers", Loc.T("Tell speakers apart"), Loc.T("Shows who said what."), "people");
    }

    private readonly ShortcutProblems _shortcutProblems = new();

    // The settings go on showing a saved shortcut that could not be used, so it does not look lost.
    private ShortcutProblem? ShortcutLoaded(string key, string registered, string saved, IReadOnlyList<RefusedShortcut> refused, string? error)
    {
        var problem = _shortcutProblems.Loaded(key, saved, refused, error);
        _settingsValues[key] = _shortcutProblems.Shown(key, registered);
        return problem;
    }

    // Once at the end of the start, because every notice takes the place of the one before.
    private void ShowShortcutProblemsAtStart()
    {
        if (!_closing && ShortcutStartNotice.Text(BrokenShortcuts()) is { } text) ShowNotice(new AppNotice(text));
    }

    // Why there is no shortcut for cancelling at all, until the user assigns one.
    private string? _cancelShortcutFailure;

    private IReadOnlyList<BrokenShortcut> BrokenShortcuts() => ShortcutStartNotice.Find([.. GlobalShortcuts.All, .. _moduleGlobalShortcuts], _shortcutProblems.Of,
        _cancelShortcutFailure, _workflowShortcuts?.Problems ?? [], _workflowShortcuts?.Error);

    private void ShortcutChanged(string key, string registered, string saved, IReadOnlyList<RefusedShortcut> refused, string? error)
    {
        _shortcutProblems.Changed(key, saved, refused, error);
        if (key == GlobalShortcuts.CancelProcessing && error is null) _cancelShortcutFailure = null;
        _settingsValues[key] = _shortcutProblems.Shown(key, registered);
    }

    // Everything on the pages behind "Advanced" that the user should know about before opening them.
    private List<PlaceNotice> Notices()
    {
        var notices = new List<PlaceNotice>();
        var broken = _dictation.PluginRuntime.Snapshot().Where(plugin => plugin.Enabled && !string.IsNullOrEmpty(plugin.Error)).ToArray();
        // The CTC package is an internal part of another plugin and not in the list.
        var name = broken.Length == 1 ? PluginsView.Installed.FirstOrDefault(plugin => plugin.Id == broken[0].PluginId).Title : null;
        if (name is not null) notices.Add(new("Integrations", Loc.T("{0} does not work", name), NoticeMood.Problem));
        else if (broken.Length == 1) notices.Add(new("Integrations", Loc.T("A plugin does not work"), NoticeMood.Problem));
        else if (broken.Length > 1) notices.Add(new("Integrations", Loc.T("{0} plugins do not work", broken.Length), NoticeMood.Problem));
        if (_shortcutProblems.AnyOther) notices.Add(new("Shortcuts", Loc.T("A shortcut does not work"), NoticeMood.Problem));
        var updates = _dictation.Packages.Updates;
        if (updates.RestartRequired) notices.Add(new("Integrations", Loc.T("Plugin updates are ready. Restart to use them."), NoticeMood.News));
        else if (updates.Available.Count is > 0 and var count)
            notices.Add(new("Integrations", count == 1 ? Loc.T("{0} plugin update", count) : Loc.T("{0} plugin updates", count), NoticeMood.News));
        if (ApplicationUpdates.Offer is { IsDowngrade: false } offer) notices.Add(new("Account & about", Loc.T("TypeWhisper {0} is ready", offer.Version), NoticeMood.News));
        if (PremiumView.Access.Current.Any) notices.Add(new("Premium", Loc.T("Premium is active"), NoticeMood.Plain));
        return notices;
    }
}
