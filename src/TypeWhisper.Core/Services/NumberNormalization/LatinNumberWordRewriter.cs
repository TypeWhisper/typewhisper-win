using System.Globalization;
using System.Text;
using static TypeWhisper.Core.Services.NumberNormalization.NumberWordNormalizer;

namespace TypeWhisper.Core.Services.NumberNormalization;

/// <summary>
/// Rewrites the number words of one text in a Latin-script language. Numbers that stand side by side are read as one
/// run and written in one way.
/// </summary>
internal sealed class LatinNumberWordRewriter
{
    private readonly IReadOnlyList<Token> _tokens;
    private readonly string _language;
    private readonly IReadOnlySet<string>? _preservedWords;
    private readonly Func<string, string> _normalizeWord;

    // Every word takes part in the attempts of all words before it up to the last punctuation mark, so each one is
    // normalized only once.
    private readonly string?[] _normalizedWords;

    public LatinNumberWordRewriter(IReadOnlyList<Token> tokens, string language, IReadOnlySet<string>? preservedWords)
    {
        _tokens = tokens;
        _language = language;
        _preservedWords = preservedWords;
        _normalizeWord = language == "de" ? GermanNumberWordParser.NormalizeWord : NormalizeWord;
        _normalizedWords = new string?[tokens.Count];
    }

    public string Rewrite()
    {
        var result = new StringBuilder();
        var index = 0;
        while (index < _tokens.Count)
        {
            if (_tokens[index].IsWord)
            {
                index = AppendWord(index, result);
            }
            else
            {
                result.Append(_tokens[index].Text);
                index++;
            }
        }

        return result.ToString();
    }

    /// <summary>One number in a run of numbers that stand side by side, such as "twenty twenty six".</summary>
    /// <param name="Words">The parsed number.</param>
    /// <param name="StartIndex">The index of its first token.</param>
    /// <param name="EndIndex">The index behind its last token.</param>
    /// <param name="SingleWord">The normalized word when the number is a single word.</param>
    /// <param name="LastWord">The normalized last word.</param>
    /// <param name="IsArticle">
    /// "un" in the middle of a run: an article unless the whole run is spoken digit by digit.
    /// </param>
    private sealed record RunNumber(
        ParsedWords Words,
        int StartIndex,
        int EndIndex,
        string? SingleWord,
        string LastWord,
        bool IsArticle)
    {
        public bool IsSingleDigit => SingleWord is not null && !Words.IsOrdinal && Words.Magnitude < 10;

        public bool IsOne => IsSingleDigit && Words.Magnitude == 1;

        public bool IsDecimal => Words.Magnitude is null && !Words.IsDigitSequence;
    }

    /// <summary>
    /// Appends the word at <paramref name="index"/>, or the whole run of numbers that starts there, and returns the next
    /// index.
    /// </summary>
    private int AppendWord(int index, StringBuilder result)
    {
        var run = ReadRun(index);

        if (!(run.Count >= 3 && run.TrueForAll(static number => number.IsSingleDigit)))
            Truncate(run, run.FindIndex(static number => number.IsArticle));

        if (run.Count == 0)
        {
            result.Append(_tokens[index].Text);
            return index + 1;
        }

        var first = run[0];

        // "no one two days ago": the pronoun is not part of the run.
        if (run.Count > 1 && first.IsOne &&
            NumberWordContext.IsPronounOne(Surroundings(first.StartIndex, first.EndIndex).Previous, _language))
        {
            Truncate(run, 1);
        }

        // A decimal stands on its own: "two one point five liter bottles".
        if (run.Count > 1 && run.FindIndex(static number => number.IsDecimal) is >= 0 and var decimalIndex)
            Truncate(run, Math.Max(decimalIndex, 1));

        var endIndex = run[^1].EndIndex;
        var around = Surroundings(first.StartIndex, endIndex);
        if (!IsBesideDigits(run, around) &&
            (run.Count == 1 ? !KeepsWords(first, around) : IsReadableRun(run, around)))
        {
            foreach (var number in run)
            {
                if (number.StartIndex > first.StartIndex)
                    result.Append(_tokens[number.StartIndex - 1].Text);
                result.Append(number.Words.Value);
            }
        }
        else
        {
            for (var i = first.StartIndex; i < endIndex; i++)
                result.Append(_tokens[i].Text);
        }

        return endIndex;
    }

    private static void Truncate(List<RunNumber> run, int count)
    {
        if (count >= 0)
            run.RemoveRange(count, run.Count - count);
    }

    private List<RunNumber> ReadRun(int index)
    {
        var run = new List<RunNumber>();
        while (ReadNumber(index) is { } number)
        {
            run.Add(number);

            // An ordinal ends a run, and so does a line break: a list has one number per line.
            if (number.Words.IsOrdinal ||
                number.EndIndex + 1 >= _tokens.Count ||
                !_tokens[number.EndIndex + 1].IsWord ||
                !IsWordConnector(_tokens[number.EndIndex].Text) ||
                _tokens[number.EndIndex].Text.AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                break;
            }

            index = number.EndIndex + 1;
        }

        return run;
    }

    /// <summary>
    /// Whether the run belongs to digits beside it, as in "17 tausend", "3 hundred fifty" and "two 10 minute calls". Then
    /// it stays spelled out, because "17 1000" is two numbers.
    /// </summary>
    private bool IsBesideDigits(List<RunNumber> run, NumberWordSurroundings around)
    {
        var start = run[0].StartIndex;
        var firstWord = NormalizedWord(start);
        var isScale = NumberWordContext.IsScale(firstWord, ValueOf(firstWord));

        // "555 one two three four" is a phone number.
        var isCode = run.Count > 2 || run.Exists(static number => number.Words.IsDigitSequence);
        if (isScale && start > 0)
        {
            // "17Tausend", "die 17. Million" and "17.Million"
            var separator = _tokens[start - 1].Text;
            if (_tokens[start - 1].IsDigit ||
                (start > 1 && _tokens[start - 2].IsDigit && separator[0] == '.' &&
                 (separator.Length == 1 || IsWordConnector(separator[1..])) && !HasLineBreak(separator)))
            {
                return true;
            }
        }
        else if (isCode)
        {
            return false;
        }

        for (var current = start; current > 1 && IsGap(current - 1); current -= 2)
        {
            if (_tokens[current - 2].IsDigit)
                return true;
            if (!_tokens[current - 2].IsWord || !NumberWordContext.ContinuesDigits(NormalizedWord(current - 2)))
                break;
        }

        // "December twenty 2026" and "the fifth 10 minute call"
        var end = run[^1].EndIndex;
        return !isCode && !NumberWordContext.FollowsMonth(around) && !run[^1].Words.IsOrdinal &&
               end + 1 < _tokens.Count && IsGap(end) && _tokens[end + 1].IsDigit;

        // "10-zwanzig Euro" is a range, "17-tausend" is not.
        bool IsGap(int index)
        {
            var text = _tokens[index].Text;
            return IsWordConnector(text) && !HasLineBreak(text) && (isScale || text.AsSpan().IndexOfAny('-', '\u2011') < 0);
        }

        static bool HasLineBreak(string text) => text.AsSpan().IndexOfAny('\r', '\n') >= 0;
    }

    /// <summary>
    /// Whether numbers side by side still make sense as separate digits. Two of them are ambiguous: "nineteen eighty four"
    /// is a year, "two ten minute calls" are two calls. Longer runs are codes and phone numbers.
    /// </summary>
    private bool IsReadableRun(List<RunNumber> run, NumberWordSurroundings around)
    {
        if (run.Count > 2 || run.Exists(static number => number.Words.IsDigitSequence))
            return true;
        if (run.TrueForAll(static number => number.IsSingleDigit))
            return !run.Exists(static number => number.IsOne);
        return !run[1].Words.IsOrdinal &&
               run[0].Words.Magnitude is { } hour &&
               run[1].Words.Magnitude is { } minute &&
               NumberWordContext.IsClockTime(hour, minute, around, _language);
    }

    private bool KeepsWords(RunNumber number, NumberWordSurroundings around)
    {
        if (number.Words.IsDigitSequence)
            return false;
        if (number.Words.IsOrdinal)
            return NumberWordContext.KeepsOrdinal(number.LastWord, number.SingleWord is not null, around);
        if (number.IsOne)
            return !NumberWordContext.CountsOne(around, _language, ValueOf);
        return number.Words.Magnitude is { } value
            ? NumberWordContext.KeepsCardinal(value, number.SingleWord, around, _language, ValueOf)
            : NumberWordContext.KeepsDecimal(number.Words.Value, around, _language);
    }

    /// <summary>How many words the number at the end of "between … and …" may have.</summary>
    private const int MaximumRangeEndWords = 16;

    private RunNumber? ReadNumber(int index)
    {
        var candidates = WordCandidates(index, _tokens);
        if (candidates.Count == 0)
            return null;

        var words = new string[candidates.Count];
        for (var i = 0; i < words.Length; i++)
            words[i] = NormalizedWord(candidates[i].TokenIndex);

        var parsed = Parse(words);
        if (parsed is { IsOrdinal: true, ConsumedWords: > 1 })
        {
            // "twenty first-class seats": "first" belongs to the word behind the hyphen.
            var lastIndex = candidates[parsed.ConsumedWords - 1].TokenIndex;
            if (lastIndex + 2 < _tokens.Count &&
                _tokens[lastIndex + 1].Text == "-" &&
                _tokens[lastIndex + 2].IsWord &&
                _tokens[lastIndex - 1].Text != "-")
            {
                parsed = Parse(words[..(parsed.ConsumedWords - 1)]);
            }
        }
        else if (parsed is not null &&
                 _language == "en" &&
                 index > 1 &&
                 IsWordConnector(_tokens[index - 1].Text) &&
                 NormalizedWord(index - 2) == "between" &&
                 EnglishNumberWordParser.ParseNormalized(words, joinsAnd: false) is { } first &&
                 first.ConsumedWords < parsed.ConsumedWords &&
                 !EndsRange(parsed, first))
        {
            // "between one hundred and one thousand": the "and" separates two numbers.
            parsed = first;
        }

        if (parsed is not null)
        {
            var isSingleWord = parsed.ConsumedWords == 1;
            if (isSingleWord && _preservedWords?.Contains(_tokens[index].Text.ToLowerInvariant()) == true)
                return null;

            return new RunNumber(
                parsed,
                index,
                candidates[parsed.ConsumedWords - 1].TokenIndex + 1,
                isSingleWord ? words[0] : null,
                words[parsed.ConsumedWords - 1],
                IsArticle: false);
        }

        var isArticle = NumberWordContext.IsArticleOne(words[0], _language);
        return isArticle || NumberWordContext.IsOne(words[0], _language)
            ? new RunNumber(new ParsedWords("1", 1, 1), index, index + 1, words[0], words[0], isArticle)
            : null;

        // Whether the "and" of "between … and …" is still to come behind the number, as in "between one hundred and fifty
        // dollars per night and two hundred dollars". "first" is the part of the number before its own "and".
        bool EndsRange(ParsedWords number, ParsedWords first)
        {
            if (number.ConsumedWords < words.Length && words[number.ConsumedWords] == "and")
                return true;
            if (first.Magnitude is not { } firstValue || number.Magnitude is not { } numberValue)
                return false;

            // "fifty" cannot end a range that starts with "one hundred", so any number behind a later "and" does. "One
            // thousand" can, and "between one hundred and one thousand people came and two left" has no other end.
            // A smaller number ends the range if it counts the same: "between one hundred and fifty thousand dollars and
            // twenty thousand dollars".
            var canEndRange = NumberBehind(first.ConsumedWords)?.Value > firstValue;
            var noun = number.ConsumedWords < words.Length ? words[number.ConsumedWords] : null;
            for (var i = number.ConsumedWords; i < words.Length; i++)
            {
                if (words[i] == "and" && NumberBehind(i) is { } last &&
                    (!canEndRange || last.Value > numberValue || (noun is not null && last.Noun == noun)))
                {
                    return true;
                }
            }

            return false;
        }

        // The value of the number, in words or digits, right behind the word at "position", and what it counts.
        (long Value, string? Noun)? NumberBehind(int position)
        {
            var next = candidates[position].TokenIndex + 2;
            if (next >= _tokens.Count)
                return null;
            if (_tokens[next].IsDigit)
                return ValueOf(NormalizedWord(next)) is { } digits ? (digits, Noun(next)) : null;
            var start = position + 1;
            return start < words.Length &&
                   Parse(words[start..Math.Min(start + MaximumRangeEndWords, words.Length)]) is { Magnitude: { } value } parsed
                ? (value, Noun(candidates[position + parsed.ConsumedWords].TokenIndex))
                : null;
        }

        string? Noun(int numberIndex) =>
            numberIndex + 2 < _tokens.Count && _tokens[numberIndex + 2].IsWord && IsWordConnector(_tokens[numberIndex + 1].Text)
                ? NormalizedWord(numberIndex + 2)
                : null;
    }

    private ParsedWords? Parse(string[] words) => _language switch
    {
        "en" => EnglishNumberWordParser.ParseNormalized(words),
        "de" => GermanNumberWordParser.ParseNormalized(words),
        "fr" => FrenchNumberWordParser.ParseNormalized(words),
        "es" => SpanishNumberWordParser.ParseNormalized(words),
        _ => null
    };

    /// <summary>The value of a single normalized word, such as 2 for "two" and for "2".</summary>
    private long? ValueOf(string word) =>
        long.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : Parse([word])?.Magnitude;

    private string NormalizedWord(int index) => _normalizedWords[index] ??= _normalizeWord(_tokens[index].Text);

    private NumberWordSurroundings Surroundings(int startIndex, int endIndex)
    {
        string? Word(int index) =>
            index >= 0 && index < _tokens.Count && (_tokens[index].IsWord || _tokens[index].IsDigit)
                ? NormalizedWord(index)
                : null;
        string Separator(int index) => index >= 0 && index < _tokens.Count ? _tokens[index].Text : "";
        static bool IsComma(string text) => text.Trim() == ",";

        var before = Separator(startIndex - 1);
        var previous = IsWordConnector(before) ? Word(startIndex - 2) : null;
        var after = Separator(endIndex);
        var next = IsWordConnector(after) ? Word(endIndex + 1) : null;
        var text = _tokens[startIndex].Text;

        return new NumberWordSurroundings(
            BeforePrevious: previous is not null && IsWordConnector(Separator(startIndex - 3)) ? Word(startIndex - 4) : null,
            Previous: previous,
            Next: next,
            AfterNext: next is not null && IsWordConnector(Separator(endIndex + 2)) ? Word(endIndex + 3) : null,
            PreviousAcrossComma: IsComma(before) ? Word(startIndex - 2) : null,
            NextAcrossComma: IsComma(after) ? Word(endIndex + 1) : null,
            IsCapitalizedInsideSentence: endIndex == startIndex + 1 &&
                                         previous is not null &&
                                         char.IsUpper(text[0]) &&
                                         !text.Skip(1).Any(char.IsUpper));
    }
}
