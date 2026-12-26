namespace TypeWhisper.WinUI;

/// <param name="AlsoCalled">Other names that people know this by, such as the ones it had before, each on a line of its own.</param>
internal sealed record SettingSearchEntry(string Category, string Key, string Label, string Description, string Icon, string Keywords = "", string AlsoCalled = "");

internal static class SettingsSearchIndex
{
    /// <summary>
    /// The settings that fit, the ones whose name fits best first. Among equally good ones, those of the start page
    /// come first in its order: they are what most people look for.
    /// </summary>
    internal static IReadOnlyList<SettingSearchEntry> Find(IEnumerable<SettingSearchEntry> entries, string query)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0) return [];
        var phrase = string.Join(' ', terms);
        return entries.Where(entry => terms.All(term =>
                $"{entry.Label} {entry.Category} {SettingsPlaces.Name(entry.Category)} {entry.Description} {entry.Keywords} {entry.AlsoCalled}".Contains(term, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(entry => Match(entry, phrase))
            .ThenBy(StartPlace)
            .ThenBy(entry => entry.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static int StartPlace(SettingSearchEntry entry)
    {
        for (var place = 0; place < SettingsPlaces.StartSettings.Count; place++)
            if (SettingsPlaces.StartSettings[place] == entry.Key) return place;
        return int.MaxValue;
    }

    /// <summary>The name is what the user typed.</summary>
    internal const int Exact = 3;

    /// <summary>How well the name of a setting fits what the user typed, up to <see cref="Exact"/>. Another name counts one step less.</summary>
    internal static int Match(SettingSearchEntry entry, string phrase) => entry.AlsoCalled.Split('\n').Select(name => Match(name, phrase) - 1).Append(Match(entry.Label, phrase)).Max();

    private static int Match(string name, string phrase) => name.Equals(phrase, StringComparison.OrdinalIgnoreCase) ? Exact
        : name.StartsWith(phrase, StringComparison.OrdinalIgnoreCase) ? 2
        : name.Contains(phrase, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
}
