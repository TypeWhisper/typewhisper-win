using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>What is said about a shortcut that does not work.</summary>
/// <param name="Line">With its name, for a list.</param>
/// <param name="Alone">When it is the only one.</param>
/// <param name="Count">How many of its keys do not work.</param>
internal sealed record BrokenShortcut(string Line, string Alone, int Count);

/// <summary>All shortcuts that do not work: the one notice at the end of the start, and the list on their page.</summary>
internal static class ShortcutStartNotice
{
    // From here on a list is too long for a notice.
    private const int Many = 4;

    /// <summary>What does not work, with the main dictation first and the workflows last.</summary>
    /// <param name="shortcuts">The shortcuts of the app in their order.</param>
    /// <param name="problem">What is wrong with the shortcut of a setting, or null.</param>
    /// <param name="cancelFailure">Why there is no shortcut for cancelling at all, or null.</param>
    /// <param name="workflows">What is wrong with the shortcuts of workflows, by their names.</param>
    /// <param name="workflowFailure">Why no shortcut of a workflow works, or null.</param>
    internal static IReadOnlyList<BrokenShortcut> Find(IEnumerable<GlobalShortcut> shortcuts, Func<string, ShortcutProblem?> problem, string? cancelFailure,
        IReadOnlyList<(string Name, ShortcutProblem Problem)> workflows, string? workflowFailure)
    {
        var found = new List<BrokenShortcut>();
        foreach (var shortcut in shortcuts)
        {
            if (problem(shortcut.Key) is { } known)
                found.Add(new(shortcut.Label + ": " + known.Reason, shortcut.Key == GlobalShortcuts.MainDictation
                    ? Loc.T("{0} Assign a different dictation shortcut in Settings.", known.Reason) : known.Reason, known.Count));
            else if (shortcut.Key == GlobalShortcuts.CancelProcessing && cancelFailure is not null) found.Add(new(cancelFailure, cancelFailure, 1));
        }
        foreach (var (name, known) in workflows) found.Add(new(name + ": " + known.Reason, name + ": " + known.Reason, known.Count));
        if (workflowFailure is not null) found.Add(new(workflowFailure, workflowFailure, 1));
        return found;
    }

    /// <summary>The words of the notice, or null when everything works.</summary>
    internal static string? Text(IReadOnlyList<BrokenShortcut> found)
    {
        if (found.Count == 0) return null;
        if (found.Sum(item => item.Count) is >= Many and var count)
            return Loc.T("{0} shortcuts do not work. See \"{1}\" in the settings.", count, Loc.T("All shortcuts"));
        return found.Count == 1 ? found[0].Alone : string.Join("\n", found.Select(item => item.Line));
    }
}
