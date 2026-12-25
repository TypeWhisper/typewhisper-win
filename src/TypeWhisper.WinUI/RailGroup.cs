namespace TypeWhisper.WinUI;

/// <summary>An entry of the bar at the left of the large window, and the pages behind it.</summary>
/// <param name="Pages">The names that --page, links and the search use.</param>
/// <param name="Below">Whether it stands at the bottom, with what is set up once.</param>
internal sealed record RailGroup(string Id, string Name, string Icon, string[] Pages, bool Below = false)
{
    internal static IReadOnlyList<RailGroup> All { get; } =
    [
        new("history", Loc.Mark("History"), "history", ["Home"]),
        new("workflows", Loc.Mark("Workflows"), "workflow", ["Workflows"]),
        new("words", Loc.Mark("Words"), "dictionary", ["Dictionary", "Snippets"]),
        new("recordings", Loc.Mark("Recordings"), "recorder", ["Recorder", "File transcription", "Files & recovery"]),
        new("statistics", Loc.Mark("Statistics"), "stats", ["Statistics"]),
        new("models", Loc.Mark("Models"), "packs", ["Models"], true),
        new("plugins", Loc.Mark("Plugins"), "plugin", ["Integrations"], true),
        new("settings", Loc.Mark("Settings"), "settings",
            ["General", "Dictation", "Shortcuts", "Audio", "Appearance", "Privacy", "Sync & backup", "Advanced", "Premium", "Account & about"], true)
    ];

    /// <summary>The entry a page belongs to. A page without an entry of its own counts as a setting.</summary>
    internal static RailGroup Of(string page) => All.FirstOrDefault(group => group.Pages.Contains(page)) ?? All[^1];
}
