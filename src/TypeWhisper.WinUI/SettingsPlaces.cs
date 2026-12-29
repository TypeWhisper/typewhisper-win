namespace TypeWhisper.WinUI;

/// <summary>A tile of the start page or a row of the page with everything else, and the pages behind it.</summary>
/// <param name="Name">What the user reads on it.</param>
/// <param name="Detail">A few words about what is there.</param>
/// <param name="Pages">The names that --page, links and the search use. More than one are tabs on the page.</param>
internal sealed record SettingsPlace(string Name, string Detail, string Icon, params string[] Pages)
{
    /// <summary>Pages that only a link on the first page leads to.</summary>
    internal string[] Behind { get; init; } = [];

    internal bool Has(string page) => Pages.Contains(page) || Behind.Contains(page);
}

/// <summary>A heading of the page with everything else, and its rows.</summary>
internal sealed record SettingsTopic(string Name, SettingsPlace[] Places);

/// <summary>
/// Where every page of the large window is reached from. The pages keep the names that --page, saved links and the
/// search use; the user reads the ones from <see cref="Name"/>.
/// </summary>
internal static class SettingsPlaces
{
    internal const string Start = "Start", More = "More", Memory = "Memory";
    /// <summary>The page with the plugins that can be installed, a tab beside the installed ones.</summary>
    internal const string Discover = "Discover";
    /// <summary>The page with the models that write, a tab beside the ones that hear the user.</summary>
    internal const string TextModels = "Text models";
    /// <summary>The row of the watched folder among the recordings.</summary>
    internal const string WatchedFolder = "RecorderWatchFolder";
    private const string PluginPrefix = "plugin:";
    /// <summary>Setup, which covers the pages while it is open.</summary>
    internal const string Setup = "Setup";

    /// <summary>The page with the settings of a plugin.</summary>
    internal static string PluginPage(string pluginId) => PluginPrefix + pluginId;

    /// <summary>The plugin whose page this is, or null for any other page.</summary>
    internal static string? PluginOf(string page) => page.StartsWith(PluginPrefix, StringComparison.Ordinal) ? page[PluginPrefix.Length..] : null;

    internal static IReadOnlyList<SettingsPlace> Tiles { get; } =
    [
        new(Loc.Mark("History"), "", "history", "Home"),
        new(Loc.Mark("Workflows"), "", "workflow", "Workflows"),
        new(Loc.Mark("Words"), "", "dictionary", "Dictionary", "Snippets"),
        new(Loc.Mark("Recordings"), Loc.Mark("Calls, videos and files as text"), "recordings", "Recorder") { Behind = ["Files & recovery"] }
    ];

    internal static IReadOnlyList<SettingsTopic> Topics { get; } =
    [
        new(Loc.Mark("Dictating"),
        [
            new(Loc.Mark("All shortcuts"), Loc.Mark("Palette, last dictation, recorder"), "keyboard", "Shortcuts"),
            new(Loc.Mark("Text and pasting"), Loc.Mark("Formatting, numbers, clipboard"), "text-file", "Dictation"),
            new(Loc.Mark("Sound and silence"), Loc.Mark("Signals, other apps quieter, auto stop"), "speaker", "Audio"),
            new(Loc.Mark("Set up the display"), Loc.Mark("Style, position, live text"), "desktop", "Appearance")
        ]),
        new(Loc.Mark("Models and plugins"),
        [
            new(Loc.Mark("Models"), Loc.Mark("Download, cloud keys, rewriting"), "packs", "Models", TextModels),
            new(Loc.Mark("Plugins"), Loc.Mark("Installed and discover"), "plugin", "Integrations"),
            new(Loc.Mark("Memory and reading aloud"), Loc.Mark("Unload models, voice"), "headphones", Memory)
        ]),
        new(Loc.Mark("Your data"),
        [
            new(Loc.Mark("Privacy"), Loc.Mark("History, how long it stays, audio"), "shield", "Privacy"),
            new(Loc.Mark("Sync & backup"), Loc.Mark("Folder, backup"), "cloud-sync", "Sync & backup"),
            new(Loc.Mark("Statistics"), Loc.Mark("Words, apps, models"), "stats", "Statistics")
        ]),
        new(Loc.Mark("App"),
        [
            new(Loc.Mark("Look and app language"), "", "contrast", "General"),
            new(Loc.Mark("Premium, account and updates"), Loc.Mark("Version, license"), "diamond", "Premium", "Account & about"),
            new(Loc.Mark("For developers"), Loc.Mark("API, command line, diagnostics"), "developer", "Advanced")
        ])
    ];

    private static readonly SettingsPlace[] All = [.. Tiles, .. Topics.SelectMany(topic => topic.Places)];

    /// <summary>The page that stands for another one, such as the plugins for the page of one plugin.</summary>
    internal static string PageOf(string page) => page == Discover || page.StartsWith(PluginPrefix, StringComparison.Ordinal) ? "Integrations" : page;

    /// <summary>The tile or row a page belongs to, or null for the start page and the one with everything else.</summary>
    internal static SettingsPlace? Of(string page) => All.FirstOrDefault(place => place.Has(PageOf(page)));

    /// <summary>Whether the window has this page.</summary>
    internal static bool Has(string page) => page is Start or More || Of(page) is not null;

    /// <summary>The pages beside this one, itself included, or none.</summary>
    internal static IReadOnlyList<string> Tabs(string page) => Of(page) is { Pages: { Length: > 1 } pages } && pages.Contains(page) ? pages : [];

    /// <summary>Whether two pages are tabs of one another, so that going between them is no step to go back.</summary>
    internal static bool Beside(string page, string other) => Tabs(page).Contains(other)
        || page is "Integrations" or Discover && other is "Integrations" or Discover;

    /// <summary>What the user reads for a page.</summary>
    internal static string Name(string page) => page switch
    {
        Start => Loc.T("Settings"),
        More => Loc.T("Advanced"),
        "Home" => Loc.T("History"),
        "Files & recovery" => Loc.T("Recovery"),
        "Appearance" => Loc.T("Display while dictating"),
        "Account & about" => Loc.T("Account and updates"),
        TextModels => Loc.T("Models"),
        _ when PluginOf(page) is not null => Loc.T("Plugins"),
        _ => Of(page) is { Pages: [var only] } place && only == page ? Loc.T(place.Name) : Loc.T(page)
    };

    /// <summary>What the tab of a page says, beside the title they share.</summary>
    internal static string Tab(string page) => page switch
    {
        "Models" => Loc.T("Dictation"),
        TextModels => Loc.T("Workflows"),
        _ => Name(page)
    };

    /// <summary>The title of a page. Tabs share the one of what they belong to.</summary>
    internal static string Title(string page) => Tabs(page).Count > 0 ? Loc.T(Of(page)!.Name) : Name(page);

    // Rows that left the page they were on. Links from before still name the old one.
    private static readonly Dictionary<string, string[]> Moved = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DefaultTextModel"] = ["Models", TextModels],
        ["AutostartEnabled"] = ["General", Start],
        ["Language"] = ["Dictation", Start],
        ["DictationModel"] = ["Dictation", Start],
        ["SelectedMicrophoneDevice"] = ["Audio", Start],
        ["Mode"] = ["Dictation", "Shortcuts"],
        ["CancellationBehavior"] = ["Advanced", "Shortcuts"],
        ["WhisperModeEnabled"] = ["Advanced", "Audio"],
        ["MicrophonePrerollEnabled"] = ["Advanced", "Audio"],
        ["TranscribeShortQuietClipsAggressively"] = ["Advanced", "Audio"],
        ["ModelAutoUnloadSeconds"] = ["Advanced", Memory],
        ["SpokenFeedbackEnabled"] = ["Advanced", Memory],
        ["SpokenFeedbackProviderId"] = ["Advanced", Memory],
        ["SpokenFeedbackVoiceId"] = ["Advanced", Memory]
    };

    /// <summary>The row with the styles of the display while dictating.</summary>
    internal const string DisplayStyle = "OverlayStyle";

    /// <summary>The settings of the start page in its order, by the keys that the search has for them.</summary>
    internal static IReadOnlyList<string> StartSettings { get; } =
        ["MainDictationHotkeys", "SelectedMicrophoneDevice", "Language", "DictationModel", DisplayStyle, "AutostartEnabled"];

    /// <summary>The card on the page with the recordings that says what is recorded.</summary>
    internal const string RecorderSources = "RecorderSources";

    private static readonly Dictionary<string, string> Rows = new(StringComparer.OrdinalIgnoreCase)
    {
        ["StageChoice"] = DisplayStyle, ["StandardChoice"] = DisplayStyle, ["CompactChoice"] = DisplayStyle, ["MinimalChoice"] = DisplayStyle,
        ["RecorderMicEnabled"] = RecorderSources, ["RecorderSystemAudioEnabled"] = RecorderSources, ["RecorderTrackMode"] = RecorderSources,
        ["RecorderOutputFormat"] = RecorderSources, ["RecorderSystemAudioDeviceId"] = RecorderSources, ["RecorderMicrophoneDevice"] = RecorderSources,
        ["RecorderLiveText"] = "RecorderTranscribeAfterStopping", ["RecorderSpeakers"] = "RecorderTranscribeAfterStopping"
    };

    /// <summary>The row to go to for a setting. A former style and the settings of a recording share one.</summary>
    internal static string RowOf(string key) => Rows.GetValueOrDefault(key, key);

    /// <summary>The page a row is on now, for a link that may name the one it used to be on.</summary>
    internal static string PageOfRow(string page, string? key) => page is "File transcription" or "Watch folder" ? "Recorder" : key is not null && Moved.TryGetValue(key, out var move) && move[0] == page ? move[1] : page;
}

/// <summary>What a step back does: clear the search of the settings, close what is open on the page, or go to the page before.</summary>
internal enum BackStep { None, Search, Inside, Page }

/// <summary>The pages the user came through, so that each step back leads to the one before and the last to the start page.</summary>
internal sealed class PageTrail<TPlace> where TPlace : class
{
    private readonly List<(string Page, TPlace? From)> _steps = [];

    /// <summary>Where a step back leads, or null on the start page.</summary>
    internal string? Previous(string current) => current is SettingsPlaces.Start or "" ? null : _steps.Count == 0 ? SettingsPlaces.Start : _steps[^1].Page;

    /// <summary>What a step back does now. The arrow, the keys and the mouse all follow this.</summary>
    /// <param name="searching">Whether found settings cover the page.</param>
    /// <param name="open">Whether something is open on the page, such as an entry of its list.</param>
    internal BackStep Next(string current, bool searching, bool open) => searching ? BackStep.Search : open ? BackStep.Inside : Previous(current) is null ? BackStep.None : BackStep.Page;

    /// <summary>The user goes to another page.</summary>
    /// <param name="from">What on the open page led there.</param>
    /// <returns>For a page that the user came from, what led away from it then.</returns>
    internal TPlace? Go(string current, string next, TPlace? from)
    {
        if (next == SettingsPlaces.Start)
        {
            var first = _steps.Count > 0 && _steps[0].Page == next ? _steps[0].From : null;
            _steps.Clear();
            return first;
        }
        if (current is "" || current == next || SettingsPlaces.Beside(current, next)) return null;
        if (_steps.Count > 0 && _steps[^1].Page == next)
        {
            var led = _steps[^1].From;
            _steps.RemoveAt(_steps.Count - 1);
            return led;
        }
        _steps.Add((current, from));
        // Links lead in circles, and nobody goes back further than this.
        if (_steps.Count > 20) _steps.RemoveAt(1);
        return null;
    }
}
