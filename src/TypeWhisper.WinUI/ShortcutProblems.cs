using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>A shortcut from the profile that could not be used at startup.</summary>
/// <param name="Key">The setting it belongs to.</param>
/// <param name="Saved">What the profile holds, or empty when that is no shortcut.</param>
/// <param name="Chord">The keys it is about: the ones another app uses, or the first saved ones.</param>
/// <param name="Reason">Why it does not work, as a sentence.</param>
internal sealed record ShortcutProblem(string Key, string Saved, string Chord, string Reason);

/// <summary>
/// The shortcuts from the profile that could not be used, until the user changes them. A new choice that is refused does
/// not count, because everything stays as it was.
/// </summary>
internal sealed class ShortcutProblems
{
    // In the order in which the settings show them.
    private static readonly string[] Dictation = [GlobalShortcuts.MainDictation, GlobalShortcuts.PushToTalk, GlobalShortcuts.ToggleOnly, GlobalShortcuts.HoldOnly];
    private readonly Dictionary<string, ShortcutProblem> _all = [];

    /// <summary>Remembers how loading a shortcut went.</summary>
    /// <param name="saved">What the profile holds.</param>
    /// <param name="error">Why it could not be used, or null when it works.</param>
    /// <param name="taken">The keys another app uses already, or null when it failed for another reason.</param>
    internal ShortcutProblem? Loaded(string key, string saved, string? error, string? taken)
    {
        if (error is null) { _all.Remove(key); return null; }
        var chords = saved.Length > 256 ? [] : ShortcutRules.Split(WorkflowShortcutCatalog.Canonical(saved));
        // Text that is no shortcut would only confuse as one.
        if (chords.Any(chord => ShortcutRules.Validate(chord, allowModifiersOnly: true) is not null)) chords = [];
        // The words for a refused change end with the shortcuts that stay, and there are none at startup.
        var reason = taken is null ? error : Loc.T("{0} is used by another app.", ShortcutKeys.Display(taken, ShortcutKeys.LayoutCharacter));
        return _all[key] = new(key, string.Join(",", chords), taken ?? chords.FirstOrDefault() ?? "", reason);
    }

    /// <summary>The user chose another shortcut or removed it.</summary>
    internal void Solved(string key) => _all.Remove(key);

    internal ShortcutProblem? Of(string key) => _all.GetValueOrDefault(key);

    /// <summary>What the settings show for a shortcut: the one that works, or the saved one that does not.</summary>
    internal string Shown(string key, string registered) => registered.Length > 0 ? registered : Of(key)?.Saved ?? "";

    /// <summary>The problem to show while no shortcut starts a dictation, or null when none was saved.</summary>
    internal ShortcutProblem? Blocking => Dictation.Select(Of).FirstOrDefault(problem => problem is not null);

    /// <summary>The problem the start page shows on its row: that of the main shortcut, or of another one while nothing starts a dictation.</summary>
    internal ShortcutProblem? ForStart(bool anotherWorks) => Of(GlobalShortcuts.MainDictation) ?? (anotherWorks ? null : Blocking);

    /// <summary>Why the shortcuts behind "Advanced" do not work. The main one has its row on the start page.</summary>
    internal IReadOnlyList<string> Others => [.. _all.Values.Where(problem => problem.Key != GlobalShortcuts.MainDictation).Select(problem => problem.Reason).Distinct()];
}
