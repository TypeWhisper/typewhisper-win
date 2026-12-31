using System.Globalization;

namespace TypeWhisper.Presentation;

/// <summary>A model that holds a few languages of an engine whose models are language packs.</summary>
/// <param name="ModelId">The model of the engine.</param>
/// <param name="Languages">The codes of its languages.</param>
/// <param name="Downloaded">Whether it is on this PC.</param>
public sealed record LanguagePack(string ModelId, IReadOnlyList<string> Languages, bool Downloaded);

/// <summary>
/// The list of spoken languages of an engine whose models are language packs. The user chooses languages, and this says
/// which packs they need. All of it follows the order of the engine, which lists the pack it prefers first.
/// </summary>
public static class LanguagePacks
{
    /// <summary>
    /// The languages the user speaks: those chosen, or while the engine detects the language on its own, all of the packs
    /// on this PC, because those are the ones it tells apart.
    /// </summary>
    public static IReadOnlyList<string> Spoken(IReadOnlyList<string> selected, IReadOnlyList<LanguagePack> packs) =>
        selected.Count > 0 ? selected : [.. packs.Where(pack => pack.Downloaded).SelectMany(Names).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The languages to start with while the user has chosen none for this engine. A pack brings languages along that
    /// nobody asked for, so of each pack on this PC only those count that fit this PC. A pack without any of them was
    /// downloaded for another reason and counts with all of its languages.
    /// </summary>
    /// <param name="hints">Languages chosen in an earlier version for all engines; those the engine knows come first.</param>
    /// <param name="likely">The languages of this PC, see <see cref="Likely"/>.</param>
    /// <param name="packs">All packs of the engine.</param>
    /// <returns>The languages, or none when nothing speaks for some of them.</returns>
    public static IReadOnlyList<string> Preset(IReadOnlyList<string> hints, IReadOnlyList<string> likely, IReadOnlyList<LanguagePack> packs)
    {
        var known = hints.Where(language => For(language, packs) is not null).ToArray();
        if (known.Length > 0) return known;
        var fitting = packs.Where(pack => pack.Downloaded)
            .Select(pack => (All: Names(pack).ToArray(), Likely: Names(pack).Where(code => likely.Contains(code.Split('-')[0], StringComparer.OrdinalIgnoreCase)).ToArray())).ToArray();
        return fitting.All(pack => pack.Likely.Length == 0) ? []
            : [.. fitting.SelectMany(pack => pack.Likely.Length > 0 ? pack.Likely : pack.All).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The languages that go with a PC: those set in Windows and those of its region.</summary>
    /// <param name="tags">Language tags such as de-DE.</param>
    /// <param name="region">The two letters of the region, such as DE.</param>
    public static IReadOnlyList<string> Likely(IEnumerable<string> tags, string region) =>
        [.. tags.Concat(CultureInfo.GetCultures(CultureTypes.SpecificCultures).Select(culture => culture.Name)
                .Where(name => region.Length == 2 && name.EndsWith("-" + region, StringComparison.OrdinalIgnoreCase)))
            .Select(tag => tag.Split('-', '_')[0].ToLowerInvariant()).Where(code => code.Length > 0).Distinct()];

    /// <summary>The languages that can still be added.</summary>
    /// <param name="spoken">The languages in the list.</param>
    /// <param name="packs">All packs of the engine.</param>
    /// <param name="download">Whether packs may be downloaded; without that only those on this PC count.</param>
    public static IReadOnlyList<string> Offered(IReadOnlyList<string> spoken, IReadOnlyList<LanguagePack> packs, bool download) =>
        [.. packs.Where(pack => download || pack.Downloaded).SelectMany(Names).Distinct(StringComparer.OrdinalIgnoreCase).Except(spoken, StringComparer.OrdinalIgnoreCase)];

    /// <summary>The pack that transcribes a language: one on this PC, otherwise the preferred one, or null when none knows it.</summary>
    public static LanguagePack? For(string language, IReadOnlyList<LanguagePack> packs)
    {
        var knowing = packs.Where(pack => Knows(pack, language)).ToArray();
        return knowing.FirstOrDefault(pack => pack.Downloaded) ?? knowing.FirstOrDefault();
    }

    /// <summary>
    /// The packs on this PC that only served a language the user no longer speaks. A pack the removed language had nothing
    /// to do with stays, unless no language is left at all.
    /// </summary>
    public static IReadOnlyList<LanguagePack> Unneeded(string removed, IReadOnlyList<string> remaining, IReadOnlyList<LanguagePack> packs)
    {
        var needed = remaining.Select(language => For(language, packs)).ToHashSet();
        return [.. packs.Where(pack => pack.Downloaded && !needed.Contains(pack)
            && (remaining.Count == 0 || Knows(pack, removed)))];
    }

    /// <summary>
    /// Removes packs one after the other. The session is busy with a removal for a moment longer than it takes and refuses
    /// the next one until then, so each waits for it. A pack that cannot be removed does not keep the others.
    /// </summary>
    /// <param name="packs">The packs, see <see cref="Unneeded"/>.</param>
    /// <param name="ready">Whether the session takes a removal now.</param>
    /// <param name="remove">Removes the pack of a model and says why it could not, or null.</param>
    /// <param name="pause">How long to wait before asking again, at most a hundred times for each pack.</param>
    /// <returns>The first reason, or null when all are gone.</returns>
    public static async Task<string?> RemoveAsync(IReadOnlyList<LanguagePack> packs, Func<bool> ready, Func<string, Task<string?>> remove, TimeSpan pause)
    {
        string? error = null;
        foreach (var pack in packs)
        {
            for (var waited = 0; waited < 100 && !ready(); waited++) await Task.Delay(pause);
            var refused = await remove(pack.ModelId);
            error ??= refused;
        }
        return error;
    }

    /// <summary>
    /// The languages that stay after one was removed with its packs. Without any language all packs on this PC would be used
    /// again, so after the last one a pack that could not be removed keeps its languages.
    /// </summary>
    /// <param name="before">The languages before.</param>
    /// <param name="remaining">Those the user keeps.</param>
    /// <param name="packs">The packs as they are now.</param>
    public static IReadOnlyList<string> AfterRemoval(IReadOnlyList<string> before, IReadOnlyList<string> remaining, IReadOnlyList<LanguagePack> packs) =>
        remaining.Count > 0 ? remaining : [.. before.Where(language => For(language, packs) is { Downloaded: true })];

    /// <summary>Whether one of the languages is transcribed by this pack, so its download goes on when another language is removed.</summary>
    public static bool Need(IReadOnlyList<string> languages, string modelId, IReadOnlyList<LanguagePack> packs) =>
        languages.Any(language => For(language, packs)?.ModelId == modelId);

    // "en-US" is transcribed by a pack that lists "en", as everywhere a language is asked for.
    private static bool Knows(LanguagePack pack, string language) =>
        pack.Languages.Contains(language, StringComparer.OrdinalIgnoreCase) || pack.Languages.Contains(language.Split('-', '_')[0], StringComparer.OrdinalIgnoreCase);

    // A script of a language that is listed on its own needs no second entry.
    private static IEnumerable<string> Names(LanguagePack pack) =>
        pack.Languages.Where(code => code.Split('-') is not [var language, _, ..] || !pack.Languages.Contains(language, StringComparer.OrdinalIgnoreCase));
}
