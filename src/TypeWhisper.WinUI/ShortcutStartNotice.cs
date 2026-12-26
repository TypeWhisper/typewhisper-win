using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>The one notice at the end of the start about all shortcuts that do not work.</summary>
internal static class ShortcutStartNotice
{
    // From here on a list is too long for a notice.
    private const int Many = 4;

    /// <summary>What does not work, with the main dictation first and the workflows last, or null when everything works.</summary>
    /// <param name="shortcuts">The shortcuts of the app in their order.</param>
    /// <param name="problem">What is wrong with the shortcut of a setting, or null.</param>
    /// <param name="cancelFailure">Why there is no shortcut for cancelling at all, or null.</param>
    /// <param name="workflows">What is wrong with the shortcuts of workflows, by their names.</param>
    /// <param name="workflowFailure">Why no shortcut of a workflow works, or null.</param>
    internal static string? Text(IEnumerable<GlobalShortcut> shortcuts, Func<string, ShortcutProblem?> problem, string? cancelFailure,
        IReadOnlyList<(string Name, ShortcutProblem Problem)> workflows, string? workflowFailure)
    {
        // What the notice says about each one, among others and alone.
        var found = new List<(string Line, string Alone, int Count)>();
        foreach (var shortcut in shortcuts)
        {
            if (problem(shortcut.Key) is { } known)
                found.Add((shortcut.Label + ": " + known.Reason, shortcut.Key == GlobalShortcuts.MainDictation
                    ? Loc.T("{0} Assign a different dictation shortcut in Settings.", known.Reason) : known.Reason, known.Count));
            else if (shortcut.Key == GlobalShortcuts.CancelProcessing && cancelFailure is not null) found.Add((cancelFailure, cancelFailure, 1));
        }
        foreach (var (name, known) in workflows) found.Add((name + ": " + known.Reason, name + ": " + known.Reason, known.Count));
        if (workflowFailure is not null) found.Add((workflowFailure, workflowFailure, 1));
        if (found.Count == 0) return null;
        if (found.Sum(item => item.Count) is >= Many and var count)
            return Loc.T("{0} shortcuts do not work. See \"{1}\" in the settings.", count, Loc.T("All shortcuts"));
        return found.Count == 1 ? found[0].Alone : string.Join("\n", found.Select(item => item.Line));
    }
}
