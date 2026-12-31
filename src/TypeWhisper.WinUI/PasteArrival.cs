using System.Text;

namespace TypeWhisper.WinUI;

/// <summary>What is known about a sent paste. <paramref name="Arrived"/> needs evidence: the text shows in the field, or
/// the target app opened the clipboard after Ctrl+V. <paramref name="SameField"/> tells whether an Enter would still
/// reach the field the paste went to. <paramref name="Unchecked"/> means that the app shows neither, and that nothing
/// suggests the paste failed.</summary>
internal readonly record struct PasteArrival(bool Arrived, bool SameField, bool Unchecked = false);

/// <summary>The decisions about a paste, apart from UI Automation and the clipboard.</summary>
internal static class PasteEvidence
{
    /// <summary>Letters and digits at the end of the pasted text that have to show up. Fields change spaces, quotes and
    /// line breaks, so nothing else is compared.</summary>
    private const int TailLength = 24;

    /// <summary>Whether the text before the caret now shows the pasted text. Text that merely changed can come from the
    /// user or from the app, so it does not count. Where the same text stood there already, only
    /// <paramref name="added"/> counts, the text between the caret before the paste and the caret now.</summary>
    internal static bool Shows(string? before, string? after, string pasted, string? added = null)
    {
        if (after is null) return false;
        var tail = Letters(pasted);
        // Without letters the marks themselves count, and without marks only a line break or a space that is new.
        Func<string, string> of = tail.Length > 0 ? Letters : Marks;
        if (tail.Length == 0) tail = Marks(pasted);
        if (tail.Length == 0) return IsSpace(added ?? (before is not null && after.StartsWith(before, StringComparison.Ordinal) ? after[before.Length..] : null));
        if (tail.Length > TailLength) tail = tail[^TailLength..];
        return Holds(after) && (!Holds(before) || Holds(added));

        bool Holds(string? text) => text is not null && of(text).Contains(tail, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSpace(string? text) => text is { Length: > 0 } && string.IsNullOrWhiteSpace(text);

    /// <summary>One look at the field after a paste.</summary>
    /// <param name="Readable">The field showed its text before the paste.</param>
    /// <param name="TakesText">False for elements such as a list or a read-only page. An app can read the clipboard for
    /// them without inserting anything.</param>
    /// <param name="Shown">The pasted text shows in the field, or in the field the app moved the focus to.</param>
    /// <param name="Changed">The text before the caret differs from before the paste, or the caret moved on.</param>
    /// <param name="TargetRead">The target app opened the clipboard after Ctrl+V. It can still fail to get the text when it
    /// opens the clipboard a second time.</param>
    /// <param name="ShowsPastes">A paste into this kind of field showed its text before, so one that arrives shows. False
    /// where the same text stood before the caret already.</param>
    /// <param name="TimeToShow">Long enough since the read for a field to show the text.</param>
    /// <param name="FocusKnown">The focused element could be read.</param>
    /// <param name="SameField">The focus is still in the field the paste went to.</param>
    /// <param name="Disturbed">Another app kept the clipboard open around the paste.</param>
    /// <param name="KeysRefused">The app has higher rights, so Windows kept Ctrl+V from it.</param>
    /// <param name="ReadExpected">Earlier pastes into this app were seen being read.</param>
    internal readonly record struct Look(bool Readable, bool TakesText, bool Shown, bool Changed, bool TargetRead,
        bool ShowsPastes, bool TimeToShow, bool FocusKnown, bool SameField, bool Disturbed = false, bool KeysRefused = false,
        bool ReadExpected = false);

    /// <summary>The verdict, or null to look again. A read by the target counts where the field cannot show the
    /// text. Editors such as VS Code look like a field that can and never do, so a field has to have shown a paste before
    /// its silence means that the text is missing. Enter waits for the text itself where the field can show it.</summary>
    internal static PasteArrival? Decide(Look look, bool submit, bool last)
    {
        if (look.Shown) return new(true, look.SameField);
        var read = look.TargetRead && look.TakesText && (!look.Readable || look.Changed || !look.ShowsPastes && look.TimeToShow);
        if (read && (!submit || look.FocusKnown && (!look.SameField || !look.Readable || look.Changed))) return new(true, look.SameField);
        // A field that shows its text and did not change never gets Enter. One that cannot be read keeps the rule it had.
        return last ? new(read, look.SameField && !look.Readable, !read && Unchecked(look.Readable || !look.TakesText, look.Disturbed, look.KeysRefused, look.ReadExpected)) : null;
    }

    /// <summary>Whether missing evidence says nothing. Some apps, such as Alacritty, neither show their text nor tell that
    /// they opened the clipboard, and a warning after every dictation there would soon be ignored everywhere.</summary>
    /// <param name="canTell">The field shows its text, or takes none.</param>
    /// <param name="disturbed">Another app kept the clipboard open around the paste.</param>
    /// <param name="keysRefused">The app has higher rights, so Windows kept Ctrl+V from it without an error.</param>
    /// <param name="readExpected">Earlier pastes into this app were seen being read, so one that is not says something.</param>
    internal static bool Unchecked(bool canTell, bool disturbed, bool keysRefused, bool readExpected = false) =>
        !canTell && !disturbed && !keysRefused && !readExpected;

    private static string Letters(string text) => Only(text, char.IsLetterOrDigit);
    private static string Marks(string text) => Only(text, character => !char.IsWhiteSpace(character) && !char.IsLetterOrDigit(character));

    private static string Only(string text, Func<char, bool> kept)
    {
        var characters = new StringBuilder(text.Length);
        foreach (var character in text) if (kept(character)) characters.Append(character);
        return characters.ToString();
    }
}
