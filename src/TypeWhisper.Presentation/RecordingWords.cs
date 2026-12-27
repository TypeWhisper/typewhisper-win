using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>Makes words with times out of what engines return.</summary>
public static class RecordingWords
{
    /// <summary>Puts the pieces of words together. Engines that split words mark where one begins with a space before it; the
    /// others return whole words.</summary>
    /// <param name="pieces">The pieces in the order they were said.</param>
    public static IReadOnlyList<TranscriptionSegment> Of(IReadOnlyList<TranscriptionSegment> pieces)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        var split = pieces.Any(piece => piece.Text.Length > 0 && IsSpace(piece.Text[0]));
        var words = new List<TranscriptionSegment>();
        // Some engines return the space as a piece of its own, or behind the word before it.
        var begins = false;
        foreach (var piece in pieces)
        {
            var text = piece.Text.Replace('\u2581', ' ').Trim();
            begins |= piece.Text.Length > 0 && IsSpace(piece.Text[0]);
            if (text.Length == 0) continue;
            if (split && words.Count > 0 && !begins) words[^1] = words[^1] with { Text = words[^1].Text + text, End = Math.Max(words[^1].End, piece.End) };
            else words.Add(new(text, piece.Start, piece.End));
            begins = IsSpace(piece.Text[^1]);
        }
        return words;
    }

    private static bool IsSpace(char letter) => letter == '\u2581' || char.IsWhiteSpace(letter);
}
