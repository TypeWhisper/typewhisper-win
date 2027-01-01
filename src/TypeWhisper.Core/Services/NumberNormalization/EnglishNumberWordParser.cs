using System.Globalization;

namespace TypeWhisper.Core.Services.NumberNormalization;

internal static class EnglishNumberWordParser
{
    private static readonly Dictionary<string, int> UnitValues = new(StringComparer.Ordinal)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4,
        ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9
    };

    private static readonly Dictionary<string, int> TeenValues = new(StringComparer.Ordinal)
    {
        ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14,
        ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19
    };

    private static readonly Dictionary<string, int> TensValues = new(StringComparer.Ordinal)
    {
        ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50,
        ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90
    };

    private static readonly Dictionary<string, int> ScaleValues = new(StringComparer.Ordinal)
    {
        ["thousand"] = 1_000,
        ["million"] = 1_000_000
    };

    // Spoken zeros inside a digit sequence, as in "four oh two one". They never start or end one, so a bare "oh" stays.
    private static readonly HashSet<string> SequenceZeroWords = new(StringComparer.Ordinal) { "oh", "o" };

    // Runs of at least this many single digits are one sequence, such as a phone number. Counting such as
    // "one two three" stays split.
    private const int MinDigitSequenceLength = 4;

    private static readonly Dictionary<string, int> OrdinalUnitValues = new(StringComparer.Ordinal)
    {
        ["first"] = 1, ["second"] = 2, ["third"] = 3, ["fourth"] = 4, ["fifth"] = 5,
        ["sixth"] = 6, ["seventh"] = 7, ["eighth"] = 8, ["ninth"] = 9
    };

    // "first", "second" and "third" are missing: on their own they are ordinary words too often
    // ("first, let's start", "wait a second"). They still convert inside a compound ("twenty first").
    private static readonly Dictionary<string, int> StandaloneOrdinalValues = new(StringComparer.Ordinal)
    {
        ["fourth"] = 4, ["fifth"] = 5, ["sixth"] = 6, ["seventh"] = 7, ["eighth"] = 8, ["ninth"] = 9,
        ["tenth"] = 10, ["eleventh"] = 11, ["twelfth"] = 12, ["thirteenth"] = 13, ["fourteenth"] = 14,
        ["fifteenth"] = 15, ["sixteenth"] = 16, ["seventeenth"] = 17, ["eighteenth"] = 18, ["nineteenth"] = 19,
        ["twentieth"] = 20, ["thirtieth"] = 30, ["fortieth"] = 40, ["fiftieth"] = 50,
        ["sixtieth"] = 60, ["seventieth"] = 70, ["eightieth"] = 80, ["ninetieth"] = 90,
        ["hundredth"] = 100, ["thousandth"] = 1_000
    };

    private static readonly Dictionary<string, int> OrdinalScales = new(StringComparer.Ordinal)
    {
        ["hundredth"] = 100, ["thousandth"] = 1_000, ["millionth"] = 1_000_000
    };

    public static NumberWordNormalizer.ParsedWords? Parse(IReadOnlyList<string> words) =>
        words.Count == 0 ? null : ParseNormalized([.. words.Select(NumberWordNormalizer.NormalizeWord)]);

    /// <summary>Parses words that already went through <see cref="NumberWordNormalizer.NormalizeWord"/>.</summary>
    /// <param name="normalizedWords">The words from the start of the number to the next punctuation mark.</param>
    /// <param name="joinsAnd">Whether "and" may link the parts of one number, as in "one hundred and five".</param>
    internal static NumberWordNormalizer.ParsedWords? ParseNormalized(string[] normalizedWords, bool joinsAnd = true)
    {
        if (normalizedWords.Length == 0)
            return null;

        if (ParseDigitSequence(normalizedWords) is { } sequence)
            return sequence;

        var index = 0;
        var isNegative = false;

        if (normalizedWords[index] is "minus" or "negative")
        {
            isNegative = true;
            index++;
            if (index >= normalizedWords.Length)
                return null;
        }

        var integer = ParseInteger(normalizedWords, index, joinsAnd);
        if (integer is null)
        {
            return StandaloneOrdinalValues.TryGetValue(normalizedWords[index], out var ordinal)
                ? Ordinal(ordinal, isNegative, index + 1)
                : null;
        }

        index = integer.Value.NextIndex;

        // "two hundredth" is 200th, but "one hundredth" may also be a fraction.
        if (index < normalizedWords.Length &&
            OrdinalScales.TryGetValue(normalizedWords[index], out var ordinalScale) &&
            integer.Value.Value >= 2 && integer.Value.Value <= (ordinalScale == 100 ? 19 : 999))
        {
            return Ordinal(integer.Value.Value * ordinalScale, isNegative, index + 1);
        }

        if (index < normalizedWords.Length && OrdinalTail(normalizedWords[index], integer.Value.Value) is { } tail)
            return Ordinal(integer.Value.Value + tail, isNegative, index + 1);

        var replacement = integer.Value.Value.ToString(CultureInfo.InvariantCulture);
        long? magnitude = integer.Value.Value;

        if (index < normalizedWords.Length && normalizedWords[index] == "point")
        {
            var decimalPart = ParseDecimalDigits(normalizedWords, index + 1);
            if (decimalPart.Digits.Length > 0)
            {
                replacement += "." + decimalPart.Digits;
                index = decimalPart.NextIndex;
                magnitude = null;
            }
        }

        if (isNegative)
            replacement = "-" + replacement;

        return new NumberWordNormalizer.ParsedWords(replacement, index, magnitude);
    }

    private static NumberWordNormalizer.ParsedWords? ParseDigitSequence(string[] words)
    {
        if (!UnitValues.ContainsKey(words[0]))
            return null;

        var length = 0;
        for (var i = 0; i < words.Length; i++)
        {
            if (UnitValues.ContainsKey(words[i]))
                length = i + 1;
            else if (!SequenceZeroWords.Contains(words[i]))
                break;
        }

        if (length < MinDigitSequenceLength)
            return null;

        var digits = string.Concat(words.Take(length).Select(static word =>
            UnitValues.TryGetValue(word, out var digit) ? (char)('0' + digit) : '0'));
        return new NumberWordNormalizer.ParsedWords(digits, length, IsDigitSequence: true);
    }

    private static NumberWordNormalizer.ParsedWords Ordinal(long value, bool isNegative, int consumedWords)
    {
        var suffix = (value % 100) is >= 11 and <= 13
            ? "th"
            : (value % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
        return new NumberWordNormalizer.ParsedWords(
            string.Create(CultureInfo.InvariantCulture, $"{(isNegative ? "-" : "")}{value}{suffix}"),
            consumedWords,
            value,
            IsOrdinal: true);
    }

    /// <summary>
    /// The ordinal that completes a cardinal: "twenty" + "eighth" is 28th, "one hundred" + "twentieth" is 120th.
    /// Ten takes no unit, so "ten second" is not an ordinal.
    /// </summary>
    private static int? OrdinalTail(string word, long value)
    {
        if (value <= 0 || value % 10 != 0 || value % 100 == 10)
            return null;
        if (OrdinalUnitValues.TryGetValue(word, out var unit))
            return unit;
        return value % 100 == 0 && StandaloneOrdinalValues.TryGetValue(word, out var ordinal) && ordinal < 100
            ? ordinal
            : null;
    }

    private static (long Value, int NextIndex)? ParseInteger(IReadOnlyList<string> words, int startIndex, bool joinsAnd)
    {
        if (ParseGroup(words, startIndex, joinsAnd) is not { } first)
            return null;

        long total = 0;
        long current = first.Value;
        var index = first.NextIndex;
        int? lastScale = null;
        var largestScale = 0;
        var afterLargestScale = (Value: 0L, NextIndex: 0);

        while (index < words.Count && ScaleValues.TryGetValue(words[index], out var scale))
        {
            // In "five thousand million six thousand million" a second number starts behind the first "million".
            if (scale > lastScale && scale <= largestScale)
                return afterLargestScale;

            // "two thousand million": the larger scale counts everything before it.
            if (scale > lastScale)
                total = (total + current) * scale;
            else
                total += current * scale;

            lastScale = scale;
            current = 0;
            index++;
            if (scale > largestScale)
            {
                largestScale = scale;
                afterLargestScale = (total, index);
            }

            var groupIndex = joinsAnd ? IndexAfterAnd(words, index) : index;
            if (ParseGroup(words, groupIndex, joinsAnd) is { } group)
            {
                // In "two thousand three thousand" a second number starts here.
                if (group.NextIndex < words.Count &&
                    ScaleValues.TryGetValue(words[group.NextIndex], out var nextScale) &&
                    nextScale == scale)
                {
                    break;
                }

                current = group.Value;
                index = group.NextIndex;
            }
            else
            {
                index = groupIndex;
            }
        }

        return (total + current, index);
    }

    private static (int Value, int NextIndex)? ParseGroup(IReadOnlyList<string> words, int startIndex, bool joinsAnd)
    {
        if (startIndex >= words.Count)
            return null;

        var index = startIndex;
        var value = 0;
        var consumed = false;

        if (IsHundredCount(words, index))
        {
            value = SmallNumberValue(words[index])!.Value * 100;
            index += 2;
            consumed = true;
            if (joinsAnd && !IsHundredCount(words, index + 1))
                index = IndexAfterAnd(words, index);

            // In "two hundred three hundred" a second number starts here.
            if (IsHundredCount(words, index))
                return (value, index);
        }

        if (index < words.Count && TensValues.TryGetValue(words[index], out var tens))
        {
            value += tens;
            index++;
            consumed = true;

            if (index < words.Count &&
                UnitValues.TryGetValue(words[index], out var unit) &&
                unit > 0)
            {
                value += unit;
                index++;
            }
        }
        else if (index < words.Count && SmallNumberValue(words[index]) is { } small)
        {
            value += small;
            index++;
            consumed = true;
        }

        return consumed ? (value, index) : null;
    }

    /// <summary>
    /// Steps over an "and" only when it leads to the rest of the same number, so that "one hundred and counting"
    /// keeps its "and".
    /// </summary>
    private static int IndexAfterAnd(IReadOnlyList<string> words, int index)
    {
        var next = index + 1;
        if (next >= words.Count || words[index] != "and")
            return index;

        var word = words[next];
        return SmallNumberValue(word) is not null ||
               TensValues.ContainsKey(word) ||
               OrdinalUnitValues.ContainsKey(word) ||
               (StandaloneOrdinalValues.TryGetValue(word, out var ordinal) && ordinal < 100)
            ? next
            : index;
    }

    private static bool IsHundredCount(IReadOnlyList<string> words, int index) =>
        index + 1 < words.Count && words[index + 1] == "hundred" && SmallNumberValue(words[index]) is not null;

    private static (string Digits, int NextIndex) ParseDecimalDigits(IReadOnlyList<string> words, int startIndex)
    {
        var digits = "";
        var index = startIndex;

        while (index < words.Count &&
               UnitValues.TryGetValue(words[index], out var digit) &&
               digit is >= 0 and <= 9)
        {
            digits += digit.ToString();
            index++;
        }

        return (digits, index);
    }

    private static int? SmallNumberValue(string word) =>
        UnitValues.TryGetValue(word, out var unit)
            ? unit
            : TeenValues.TryGetValue(word, out var teen)
                ? teen
                : null;
}
