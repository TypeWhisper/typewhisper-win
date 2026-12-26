namespace TypeWhisper.WinUI;

internal sealed record SettingSearchEntry(string Category, string Key, string Label, string Description, string Icon, string Keywords = "");

internal static class SettingsSearchIndex
{
    internal static IReadOnlyList<SettingSearchEntry> Find(IEnumerable<SettingSearchEntry> entries, string query)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (terms.Length == 0) return [];
        var phrase = string.Join(' ', terms);
        return entries.Where(entry => terms.All(term =>
                $"{entry.Label} {entry.Category} {SettingsPlaces.Name(entry.Category)} {entry.Description} {entry.Keywords}".Contains(term, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(entry => Match(entry, phrase))
            .ThenBy(entry => entry.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The name is what the user typed.</summary>
    internal const int Exact = 3;

    /// <summary>How well the name of a setting fits what the user typed, up to <see cref="Exact"/>.</summary>
    internal static int Match(SettingSearchEntry entry, string phrase) => entry.Label.Equals(phrase, StringComparison.OrdinalIgnoreCase) ? Exact
        : entry.Label.StartsWith(phrase, StringComparison.OrdinalIgnoreCase) ? 2
        : entry.Label.Contains(phrase, StringComparison.OrdinalIgnoreCase) ? 1 : 0;
}
