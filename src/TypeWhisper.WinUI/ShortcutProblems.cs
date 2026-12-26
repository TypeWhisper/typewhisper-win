using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>Shortcuts from the profile that do not work.</summary>
/// <param name="Key">The setting it belongs to.</param>
/// <param name="Saved">What the profile holds, or empty when that is no shortcut.</param>
/// <param name="Working">Those of the saved shortcuts that work, or empty when none does.</param>
/// <param name="Chord">The keys it is about: the first ones that do not work.</param>
/// <param name="Reason">Why they do not work, as a sentence. It names only the ones another app uses.</param>
internal sealed record ShortcutProblem(string Key, string Saved, string Working, string Chord, string Reason)
{
    /// <summary>How many of the saved shortcuts do not work.</summary>
    internal int Count => Math.Max(1, ShortcutRules.Split(Saved).Length - ShortcutRules.Split(Working).Length);

    /// <summary>What is wrong with some of the saved shortcuts, or null when all work.</summary>
    internal static ShortcutProblem? Of(string key, IReadOnlyList<string> saved, IReadOnlyList<RefusedShortcut> refused)
    {
        if (refused.Count == 0) return null;
        // Text that is no shortcut would only confuse as one.
        var chords = saved.Where(IsShortcut).ToArray();
        // The words for a refused change end with the shortcuts that stay, so they do not fit here.
        var taken = refused.Where(shortcut => shortcut.Taken).Select(shortcut => ShortcutKeys.Display(shortcut.Chord, ShortcutKeys.LayoutCharacter)).ToArray();
        string[] reasons = taken.Length switch
        {
            0 => [], 1 => [Loc.T("{0} is used by another app.", taken[0])], _ => [Loc.T("Used by other apps: {0}.", string.Join(", ", taken))]
        };
        return new(key, string.Join(",", chords), string.Join(",", chords.Except(refused.Select(shortcut => shortcut.Chord))),
            refused.Select(shortcut => shortcut.Chord).FirstOrDefault(IsShortcut) ?? "",
            string.Join(" ", reasons.Concat(refused.Where(shortcut => !shortcut.Taken).Select(shortcut => shortcut.Error)).Distinct()));
    }

    internal static bool IsShortcut(string chord) => ShortcutRules.Validate(chord, allowModifiersOnly: true) is null;
}

/// <summary>
/// The shortcuts from the profile that do not work, until the user changes them. A new choice that is refused does not
/// count, because everything stays as it was.
/// </summary>
internal sealed class ShortcutProblems
{
    // In the order in which the settings show them.
    private static readonly string[] Dictation = [GlobalShortcuts.MainDictation, GlobalShortcuts.PushToTalk, GlobalShortcuts.ToggleOnly, GlobalShortcuts.HoldOnly];
    private readonly Dictionary<string, ShortcutProblem> _all = [];

    /// <summary>Remembers how loading a shortcut went.</summary>
    /// <param name="saved">What the profile holds.</param>
    /// <param name="refused">What of it does not work, while the rest does.</param>
    /// <param name="error">Why nothing of it could be used, when that is not up to single shortcuts.</param>
    internal ShortcutProblem? Loaded(string key, string saved, IReadOnlyList<RefusedShortcut> refused, string? error)
    {
        var chords = ShortcutRules.Split(WorkflowShortcutCatalog.Canonical(saved));
        var problem = ShortcutProblem.Of(key, chords, refused);
        if (problem is null && error is not null)
        {
            if (saved.Length > 256 || !chords.All(ShortcutProblem.IsShortcut)) chords = [];
            problem = new(key, string.Join(",", chords), "", chords.FirstOrDefault() ?? "", error);
        }
        if (problem is null) _all.Remove(key); else _all[key] = problem;
        return problem;
    }

    /// <summary>The user chose other shortcuts, which may have been refused.</summary>
    /// <param name="saved">What the profile holds now.</param>
    /// <param name="refused">What of it does not work.</param>
    /// <param name="error">Why the choice was refused, or null when it applies.</param>
    internal void Changed(string key, string saved, IReadOnlyList<RefusedShortcut> refused, string? error)
    {
        if (error is null || refused.Count > 0) Loaded(key, saved, refused, null);
    }

    internal ShortcutProblem? Of(string key) => _all.GetValueOrDefault(key);

    /// <summary>What the settings show for a shortcut: everything that is saved, also what does not work.</summary>
    internal string Shown(string key, string registered) => Of(key) is { Saved.Length: > 0 } problem ? problem.Saved : registered;

    /// <summary>The problem to show while no shortcut starts a dictation, or null when none was saved.</summary>
    internal ShortcutProblem? Blocking => Dictation.Select(Of).FirstOrDefault(problem => problem is not null);

    /// <summary>The problem the start page shows on its row: that of the main shortcut, or of another one while nothing starts a dictation.</summary>
    internal ShortcutProblem? ForStart(bool anotherWorks) => Of(GlobalShortcuts.MainDictation) ?? (anotherWorks ? null : Blocking);

    /// <summary>Why the shortcuts behind "Advanced" do not work. The main one has its row on the start page.</summary>
    internal IReadOnlyList<string> Others => [.. _all.Values.Where(problem => problem.Key != GlobalShortcuts.MainDictation).Select(problem => problem.Reason).Distinct()];
}
