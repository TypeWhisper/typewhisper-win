using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>
/// When the words of a text were said. Engines time what they heard, and the text was corrected after that, so the words of
/// both are matched. A word nobody heard like this counts as said with the one before it.
/// </summary>
public sealed class SpokenTimes
{
    // How far apart the text and the sound may be to go on together, and how many words must then agree.
    private const int Near = 20, Far = 60, Farthest = 2_000;
    private readonly (int At, int Milliseconds)[] _places;

    private SpokenTimes((int At, int Milliseconds)[] places)
    {
        _places = places;
        // A word can be several places: letters that stand alone, and pieces between combining marks. They are close together,
        // the words of a sentence with only one time are not.
        var (pieces, letters) = (0, 0L);
        for (var index = 0; index < places.Length; index++)
            if (index == 0 || places[index].Milliseconds != places[index - 1].Milliseconds) pieces++;
            else letters += places[index].At - places[index - 1].At;
        KnowsWords = pieces * 2 > places.Length || letters < pieces * 6L;
    }

    /// <summary>Whether nobody knows when any of the words was said.</summary>
    public bool IsEmpty => _places.Length == 0;

    /// <summary>Whether the words have times of their own. Otherwise only the beginning of a sentence or a longer piece is known.</summary>
    public bool KnowsWords { get; }

    /// <summary>Matches a text with what was heard.</summary>
    /// <param name="text">The text as it is shown.</param>
    /// <param name="heard">Words or sentences with their times. The words of a sentence count as said when it began.</param>
    public static SpokenTimes Of(string text, IReadOnlyList<TranscriptionSegment> heard)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(heard);
        var words = Words(text);
        var said = new List<(string Word, int Milliseconds)>();
        foreach (var piece in heard)
            if (double.IsFinite(piece.Start) && piece.Start is >= 0 and < 1_000_000)
                foreach (var (_, word) in Words(piece.Text)) said.Add((word, (int)Math.Round(piece.Start * 1000)));
        var pairs = new Dictionary<(string, string), List<int>>();
        for (var index = 0; index + 1 < said.Count; index++)
            (CollectionsMarshal.GetValueRefOrAddDefault(pairs, (said[index].Word, said[index + 1].Word), out _) ??= []).Add(index);

        var places = new List<(int, int)>();
        for (int at = 0, next = 0; at < words.Count && next < said.Count;)
        {
            if (words[at].Word == said[next].Word) { places.Add((words[at++].At, said[next++].Milliseconds)); continue; }
            if (GoOn(at, next) is not { } found) { at++; continue; }
            (at, next) = found;
        }
        return new([.. places]);

        // The nearest place where both say the same again. One word can agree by chance, and further away several can.
        (int, int)? GoOn(int at, int next)
        {
            (int At, int Next)? best = null;
            var nearest = Farthest + 1;
            // A long word right behind does not agree by chance.
            for (var skip = 0; skip <= 3; skip++)
                for (var index = 0; skip + index <= 3; index++)
                    if (skip + index < nearest && at + skip < words.Count && next + index < said.Count && words[at + skip].Word is { Length: >= 4 } word && word == said[next + index].Word)
                        (best, nearest) = ((at + skip, next + index), skip + index);
            for (var skip = 0; skip <= Far && skip < nearest && at + skip + 1 < words.Count; skip++)
            {
                if (!pairs.TryGetValue((words[at + skip].Word, words[at + skip + 1].Word), out var candidates)) continue;
                var first = candidates.BinarySearch(next);
                for (var index = first < 0 ? ~first : first; index < candidates.Count && skip + candidates[index] - next < nearest; index++)
                {
                    var distance = skip + candidates[index] - next;
                    if (!Agree(at + skip, candidates[index], distance <= Near ? 2 : distance <= Far ? 3 : 5)) continue;
                    (best, nearest) = ((at + skip, candidates[index]), distance);
                    break;
                }
            }
            return best;
        }

        bool Agree(int at, int next, int count)
        {
            if (at + count > words.Count || next + count > said.Count) return false;
            for (var index = 0; index < count; index++) if (words[at + index].Word != said[next + index].Word) return false;
            return true;
        }
    }

    /// <summary>Reads what <see cref="Saved"/> gave. Anything else gives no times.</summary>
    public static SpokenTimes Read(IReadOnlyList<int> saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        if (saved.Count % 2 != 0) return new([]);
        var places = new (int At, int Milliseconds)[saved.Count / 2];
        long at = 0, milliseconds = 0;
        for (var index = 0; index < places.Length; index++)
        {
            (at, milliseconds) = (at + saved[index * 2], milliseconds + saved[index * 2 + 1]);
            if (saved[index * 2] < 0 || at > int.MaxValue || milliseconds is < 0 or > int.MaxValue) return new([]);
            places[index] = ((int)at, (int)milliseconds);
        }
        return new(places);
    }

    /// <summary>The times in few characters: for each word how many letters and milliseconds it is after the one before it.</summary>
    public IReadOnlyList<int> Saved
    {
        get
        {
            var saved = new int[_places.Length * 2];
            var before = (At: 0, Milliseconds: 0);
            for (var index = 0; index < _places.Length; index++)
            {
                (saved[index * 2], saved[index * 2 + 1]) = (_places[index].At - before.At, _places[index].Milliseconds - before.Milliseconds);
                before = _places[index];
            }
            return saved;
        }
    }

    /// <summary>When the word at this place of the text was said, or null when nobody knows.</summary>
    /// <param name="offset">A place in the text.</param>
    public TimeSpan? At(int offset)
    {
        if (IsEmpty) return null;
        int low = 0, high = _places.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_places[middle].At <= offset) low = middle + 1; else high = middle;
        }
        return TimeSpan.FromMilliseconds(_places[Math.Max(0, low - 1)].Milliseconds);
    }

    /// <summary>The place in the text of what is said at this time, or null before the first word.</summary>
    /// <param name="time">A time in the sound.</param>
    public int? PlaceAt(TimeSpan time)
    {
        // Engines can put a word before the one that precedes it, so the order of the times is not relied on.
        (int At, int Milliseconds)? latest = null;
        foreach (var place in _places)
            if (place.Milliseconds <= time.TotalMilliseconds && (latest is not { } known || place.Milliseconds >= known.Milliseconds)) latest = place;
        return latest?.At;
    }

    /// <summary>The first and the last place of the word that is said at this time, or null when the words have no times.</summary>
    /// <param name="time">A time in the sound.</param>
    public (int First, int Last)? WordAt(TimeSpan time)
    {
        if (!KnowsWords || PlaceAt(time) is not { } last) return null;
        var first = Array.FindIndex(_places, place => place.At == last);
        while (first > 0 && _places[first - 1].Milliseconds == _places[first].Milliseconds) first--;
        return (_places[first].At, last);
    }

    /// <summary>The word around a place of the text, or the one that begins there. It has no length between two words.</summary>
    /// <param name="text">The text.</param>
    /// <param name="offset">A place in it.</param>
    public static (int Start, int Length) Word(string text, int offset)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (offset < 0 || offset >= text.Length || !Belongs(offset)) return (Math.Clamp(offset, 0, text.Length), 0);
        if (offset > 0 && char.IsSurrogatePair(text[offset - 1], text[offset])) offset--;
        var (start, end) = (offset, offset + 1);
        if (StandsAlone(text, offset))
        {
            // The signs above and below a letter belong to it.
            while (start > 0 && IsMark(start) && Belongs(start - 1)) start--;
            if (start > 0 && char.IsSurrogatePair(text[start - 1], text[start])) start--;
            end = start + Math.Max(1, LetterAt(text, start));
            while (end < text.Length && IsMark(end)) end++;
            return (start, end - start);
        }
        while (start > 0 && Belongs(start - 1) && !StandsAlone(text, start - 1)) start--;
        while (end < text.Length && Belongs(end) && !StandsAlone(text, end)) end++;
        return (start, end - start);

        // What stands between two letters or digits belongs to them: don’t, 3.50, e-mail.
        bool Belongs(int at) => char.IsLetterOrDigit(text[at]) || char.IsSurrogate(text[at]) || IsMark(at)
            || text[at] is '\'' or '’' or '-' or '.' or ',' && at > 0 && at + 1 < text.Length && char.IsLetterOrDigit(text[at - 1]) && char.IsLetterOrDigit(text[at + 1]);
        bool IsMark(int at) => char.GetUnicodeCategory(text[at]) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
    }

    /// <summary>The sentence around a place of the text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="offset">A place in it.</param>
    public static (int Start, int Length) Sentence(string text, int offset)
    {
        ArgumentNullException.ThrowIfNull(text);
        offset = Math.Clamp(offset, 0, text.Length);
        var start = offset;
        while (start > 0 && !Ends(text, start - 1)) start--;
        while (start < offset && char.IsWhiteSpace(text[start])) start++;
        var end = offset;
        while (end < text.Length && !Ends(text, end)) end++;
        if (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return (start, end - start);
    }

    // A point inside of a number or an address ends nothing.
    private static bool Ends(string text, int at) => text[at] switch
    {
        '\n' or '。' or '！' or '？' => true,
        '.' or '!' or '?' or '…' => at + 1 == text.Length || char.IsWhiteSpace(text[at + 1]),
        _ => false
    };

    private static List<(int At, string Word)> Words(string text)
    {
        var words = new List<(int, string)>();
        for (var at = 0; at < text.Length;)
        {
            var letter = LetterAt(text, at);
            if (letter == 0) { at++; continue; }
            var end = at + letter;
            // Nothing separates the words of these languages.
            if (!StandsAlone(text, at)) while (end < text.Length && (letter = LetterAt(text, end)) > 0 && !StandsAlone(text, end)) end += letter;
            words.Add((at, text[at..end].ToLower(CultureInfo.InvariantCulture)));
            at = end;
        }
        return words;
    }

    // How many characters the letter or digit at this place takes, or 0 when there is none. Rare letters take two.
    private static int LetterAt(string text, int at) => Rune.TryGetRuneAt(text, at, out var rune) && Rune.IsLetterOrDigit(rune) ? rune.Utf16SequenceLength : 0;

    // At either half of a letter that takes two characters.
    private static bool StandsAlone(string text, int at) => char.IsSurrogate(text[at])
        ? Rune.TryGetRuneAt(text, char.IsLowSurrogate(text[at]) && at > 0 ? at - 1 : at, out var rune) && Rune.IsLetterOrDigit(rune) && rune.Value is >= 0x20000 and <= 0x3ffff
        : StandsAlone(text[at]);

    private static bool StandsAlone(char letter) => letter is (>= '\u0e00' and <= '\u0eff') or (>= '\u1000' and <= '\u109f') or (>= '\u1780' and <= '\u17ff')
        or (>= '\u3040' and <= '\u30ff') or (>= '\u3400' and <= '\u4dbf') or (>= '\u4e00' and <= '\u9fff');
}
