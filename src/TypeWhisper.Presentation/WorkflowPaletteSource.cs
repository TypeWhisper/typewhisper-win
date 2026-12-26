using TypeWhisper.Core;

namespace TypeWhisper.Presentation;

/// <summary>Where the text of the workflow palette comes from.</summary>
public enum WorkflowPaletteSourceKind
{
    /// <summary>There is no text.</summary>
    None,
    /// <summary>The text selected in the app in front.</summary>
    Selection,
    /// <summary>The text that was already in the clipboard.</summary>
    Clipboard,
    /// <summary>The selected text exceeds the limit, so no text is used.</summary>
    SelectionTooLong,
    /// <summary>The app that copied the clipboard text marked it as private, so no text is used.</summary>
    PrivateClipboard
}

/// <summary>Text read for the workflow palette.</summary>
/// <param name="Text">The text, or null when there is none.</param>
/// <param name="IsPrivate">Whether the app that copied it keeps it out of the clipboard history, as password managers do.</param>
public readonly record struct WorkflowPaletteText(string? Text, bool IsPrivate = false);

/// <summary>The selected text exceeds the limit for one workflow run.</summary>
public sealed class SelectionTooLongException(string message) : InvalidOperationException(message);

/// <summary>The text a workflow from the palette would process, and how the palette names it.</summary>
public sealed record WorkflowPaletteSource
{
    private const int MaxPreviewCharacters = 160;

    private WorkflowPaletteSource(WorkflowPaletteSourceKind kind, WorkflowPaletteText text = default)
    {
        Kind = kind;
        Text = text.Text ?? "";
        IsPrivate = text.IsPrivate;
    }

    /// <summary>Where the text comes from.</summary>
    public WorkflowPaletteSourceKind Kind { get; }
    /// <summary>The complete text for the workflow.</summary>
    public string Text { get; }
    /// <summary>Whether the text itself must not be shown.</summary>
    public bool IsPrivate { get; }
    /// <summary>Whether a workflow can run.</summary>
    public bool HasText => Kind is WorkflowPaletteSourceKind.Selection or WorkflowPaletteSourceKind.Clipboard;

    /// <summary>
    /// Prefers the selection and falls back to the clipboard. A selection that is too long never falls back,
    /// because the workflow would then process other text than the user selected. Private text in the clipboard, such as
    /// a password, is not used at all: the user did not choose it for a workflow, as with a selection.
    /// </summary>
    /// <param name="selection">Copies the selection, or null without an app in front.</param>
    /// <param name="clipboard">Reads the clipboard.</param>
    public static async Task<WorkflowPaletteSource> ReadAsync(Func<Task<WorkflowPaletteText>>? selection, Func<Task<WorkflowPaletteText>> clipboard)
    {
        if (selection is not null)
            try
            {
                var selected = await selection();
                if (!string.IsNullOrWhiteSpace(selected.Text)) return new(WorkflowPaletteSourceKind.Selection, selected);
            }
            catch (SelectionTooLongException) { return new(WorkflowPaletteSourceKind.SelectionTooLong); }
            catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or System.Runtime.InteropServices.COMException) { }
        try
        {
            var copied = await clipboard();
            return string.IsNullOrWhiteSpace(copied.Text) ? new(WorkflowPaletteSourceKind.None)
                : copied.IsPrivate ? new(WorkflowPaletteSourceKind.PrivateClipboard) : new(WorkflowPaletteSourceKind.Clipboard, copied);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new(WorkflowPaletteSourceKind.None); }
    }

    /// <summary>The name of the source, for example "Selection:".</summary>
    public string Label => Kind switch
    {
        WorkflowPaletteSourceKind.Selection => Loc.T("Selection:"),
        WorkflowPaletteSourceKind.Clipboard => Loc.T("From the clipboard:"),
        _ => ""
    };

    /// <summary>The start of the text on one line, or a note instead of private text.</summary>
    public string Preview
    {
        get
        {
            if (!HasText) return "";
            if (IsPrivate) return Loc.T("Private content");
            var line = new System.Text.StringBuilder(MaxPreviewCharacters + 1);
            foreach (var character in Text)
            {
                if (char.IsWhiteSpace(character) || char.IsControl(character))
                {
                    if (line.Length > 0 && line[^1] != ' ') line.Append(' ');
                }
                else line.Append(character);
                if (line.Length <= MaxPreviewCharacters) continue;
                line.Length = MaxPreviewCharacters;
                // Never cut a surrogate pair, such as an emoji, in half.
                if (char.IsHighSurrogate(line[^1])) line.Length--;
                return line.ToString().TrimEnd() + "\u2026";
            }
            return line.ToString().TrimEnd();
        }
    }

    /// <summary>What to say when no workflow can run.</summary>
    /// <param name="canInsertRecent">Whether recent transcriptions are offered instead.</param>
    public string Message(bool canInsertRecent) => (Kind, canInsertRecent) switch
    {
        (WorkflowPaletteSourceKind.SelectionTooLong, true) => Loc.T("The selected text is too long for a workflow. Select less text, or choose a recent transcription to insert."),
        (WorkflowPaletteSourceKind.SelectionTooLong, false) => Loc.T("The selected text is too long for a workflow. Select less text."),
        (WorkflowPaletteSourceKind.PrivateClipboard, true) => Loc.T("The clipboard content is private and is not used. Select some text, or choose a recent transcription to insert."),
        (WorkflowPaletteSourceKind.PrivateClipboard, false) => Loc.T("The clipboard content is private and is not used. Select some text first."),
        (WorkflowPaletteSourceKind.None, true) => Loc.T("No text is selected or copied. Choose a recent transcription to insert."),
        (WorkflowPaletteSourceKind.None, false) => Loc.T("Please select or copy some text first."),
        _ => ""
    };
}
