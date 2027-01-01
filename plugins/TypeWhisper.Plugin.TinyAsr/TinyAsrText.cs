using System.Text;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.TinyAsr;

/// <summary>Makes text and results out of recognized words.</summary>
internal static class TinyAsrText
{
    internal static string Join(IEnumerable<TinyAsrWord> words)
    {
        var text = new StringBuilder();
        foreach (var word in words)
        {
            if (text.Length > 0 && !word.Joins) text.Append(' ');
            text.Append(word.Text);
        }
        return text.ToString();
    }

    internal static PluginTranscriptionResult Result(IReadOnlyList<TinyAsrWord> words, string? language, double seconds) =>
        new(Join(words), language, seconds, null)
        {
            Segments = Sentences(words),
            // A space marks where a word begins, as the app expects it from engines that return pieces.
            TokenTimings = [.. words.Select(word => new VocabularyTokenTiming(word.Joins ? word.Text : " " + word.Text, word.Start, word.End))]
        };

    private static PluginTranscriptionSegment[] Sentences(IReadOnlyList<TinyAsrWord> words)
    {
        var sentences = new List<PluginTranscriptionSegment>();
        var from = 0;
        for (var i = 0; i < words.Count; i++)
        {
            if (i < words.Count - 1 && !EndsSentence(words[i].Text)) continue;
            var sentence = words.Skip(from).Take(i + 1 - from).ToArray();
            sentences.Add(new(Join(sentence), sentence[0].Start, sentence[^1].End));
            from = i + 1;
        }
        return [.. sentences];
    }

    private static bool EndsSentence(string word) =>
        word.TrimEnd('"', '\u201D', '\u201C', '\u00BB', '\u00AB', '\u2019', '\'', ')', ']') is { Length: > 0 } text && ".!?\u2026\u3002\uFF1F\uFF01\u0964\u061F".Contains(text[^1]);
}

/// <summary>
/// The dictionary terms of one transcription. The engine prefers them while it listens but may write them like other words,
/// so terms with capitals inside, such as TypeWhisper, get their own spelling back afterwards. A term such as Notion or IT
/// stays as the engine wrote it, since it may be the ordinary word.
/// </summary>
internal sealed class TinyAsrTerms
{
    /// <summary>With more, the helper program listens twice to choose those that fit, which takes about twice the time.</summary>
    internal const int Maximum = 64;
    private readonly Dictionary<string, string> _spellings = new(StringComparer.OrdinalIgnoreCase);

    internal TinyAsrTerms(IEnumerable<string> terms)
    {
        Terms = [.. terms.Take(Maximum)];
        foreach (var term in Terms.Where(HasOwnSpelling)) _spellings[term] = term;
    }

    internal IReadOnlyList<string> Terms { get; }

    internal IReadOnlyList<TinyAsrWord> Spell(IReadOnlyList<TinyAsrWord> words)
    {
        if (_spellings.Count == 0) return words;
        var result = new List<TinyAsrWord>(words.Count);
        foreach (var word in words)
        {
            if (result.Count > 0 && !word.Joins && Together(result[^1], word) is { } term) result[^1] = term;
            else result.Add(word with { Text = Spell(word.Text) });
        }
        return result;
    }

    // A term the engine split at one of its capitals: "Type Whisper".
    private TinyAsrWord? Together(TinyAsrWord first, TinyAsrWord second)
    {
        var start = first.Text.Length;
        while (start > 0 && char.IsLetter(first.Text[start - 1])) start--;
        var end = 0;
        while (end < second.Text.Length && char.IsLetter(second.Text[end])) end++;
        var head = first.Text.Length - start;
        if (head == 0 || end == 0 || !_spellings.TryGetValue(first.Text[start..] + second.Text[..end], out var term) || !char.IsUpper(term[head])) return null;
        return first with { Text = first.Text[..start] + term + second.Text[end..], End = second.End };
    }

    // The term may stand in a compound such as "Typewhisper-App", between punctuation, or have a genitive s.
    private string Spell(string word) => string.Join('-', word.Split('-').Select(part =>
    {
        var start = 0;
        var end = part.Length;
        while (start < end && !char.IsLetterOrDigit(part[start])) start++;
        while (end > start && !char.IsLetterOrDigit(part[end - 1])) end--;
        var core = part[start..end];
        if (_spellings.TryGetValue(core, out var term)) return part[..start] + term + part[end..];
        return core.EndsWith('s') && _spellings.TryGetValue(core[..^1], out term) ? part[..start] + term + "s" + part[end..] : part;
    }));

    private static bool HasOwnSpelling(string term) =>
        !term.Any(letter => char.IsWhiteSpace(letter) || letter == '-') && term.Any(char.IsLower) && term.Skip(1).Any(char.IsUpper);
}
