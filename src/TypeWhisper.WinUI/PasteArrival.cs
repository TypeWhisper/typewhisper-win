using System.Text;

namespace TypeWhisper.WinUI;

/// <summary>What is known about a sent paste. <paramref name="Arrived"/> needs evidence: the text shows in the field, or
/// the target app opened the clipboard after Ctrl+V. <paramref name="SameField"/> tells whether an Enter would still
/// reach the field the paste went to.</summary>
internal readonly record struct PasteArrival(bool Arrived, bool SameField);

/// <summary>The decisions about a paste, apart from UI Automation and the clipboard.</summary>
internal static class PasteEvidence
{
    /// <summary>Letters and digits at the end of the pasted text that have to show up. Fields change spaces, quotes and
    /// line breaks, so nothing else is compared.</summary>
    private const int TailLength = 24;

    /// <summary>Whether the text before the caret now shows the pasted text. Text that merely changed can come from the
    /// user or from the app, so it does not count.</summary>
    internal static bool Shows(string? before, string? after, string pasted)
    {
        if (after is null || after == before) return false;
        var tail = Letters(pasted);
        if (tail.Length == 0) return true;
        if (tail.Length > TailLength) tail = tail[^TailLength..];
        return Letters(after).Contains(tail, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>One look at the field after a paste.</summary>
    /// <param name="Readable">The field showed its text before the paste.</param>
    /// <param name="TakesText">False for elements such as a list or a read-only page. An app can read the clipboard for
    /// them without inserting anything.</param>
    /// <param name="Shown">The pasted text shows in the field, or in the field the app moved the focus to.</param>
    /// <param name="Changed">The text before the caret differs from before the paste.</param>
    /// <param name="TargetRead">The target app opened the clipboard after Ctrl+V.</param>
    /// <param name="FocusKnown">The focused element could be read.</param>
    /// <param name="SameField">The focus is still in the field the paste went to.</param>
    internal readonly record struct Look(bool Readable, bool TakesText, bool Shown, bool Changed, bool TargetRead, bool FocusKnown, bool SameField);

    /// <summary>The verdict, or null to look again. Without <paramref name="submit"/> a read by the target is enough, since
    /// editors such as VS Code never show their text. Enter waits for the text itself where the field can show it.</summary>
    internal static PasteArrival? Decide(Look look, bool submit, bool last)
    {
        if (look.Shown) return new(true, look.SameField);
        var read = look.TargetRead && look.TakesText;
        if (read && (!submit || look.FocusKnown && (!look.SameField || !look.Readable || look.Changed))) return new(true, look.SameField);
        // A field that shows its text and did not change never gets Enter. One that cannot be read keeps the rule it had.
        return last ? new(read, look.SameField && !look.Readable) : null;
    }

    private static string Letters(string text)
    {
        var letters = new StringBuilder(text.Length);
        foreach (var character in text) if (char.IsLetterOrDigit(character)) letters.Append(character);
        return letters.ToString();
    }
}
