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
        var split = pieces.Skip(1).Any(piece => Begins(piece.Text));
        var words = new List<TranscriptionSegment>();
        foreach (var piece in pieces)
        {
            var text = piece.Text.Replace('\u2581', ' ').Trim();
            if (text.Length == 0) continue;
            if (split && words.Count > 0 && !Begins(piece.Text)) words[^1] = words[^1] with { Text = words[^1].Text + text, End = Math.Max(words[^1].End, piece.End) };
            else words.Add(new(text, piece.Start, piece.End));
        }
        return words;
    }

    private static bool Begins(string piece) => piece.Length > 0 && (piece[0] == '\u2581' || char.IsWhiteSpace(piece[0]));
}
