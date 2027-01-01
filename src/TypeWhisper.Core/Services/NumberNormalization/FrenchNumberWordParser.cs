using System.Globalization;

namespace TypeWhisper.Core.Services.NumberNormalization;

internal static class FrenchNumberWordParser
{
    private static readonly Dictionary<string, int> UnitValues = new(StringComparer.Ordinal)
    {
        ["zero"] = 0, ["un"] = 1, ["une"] = 1, ["deux"] = 2, ["trois"] = 3, ["quatre"] = 4,
        ["cinq"] = 5, ["six"] = 6, ["sept"] = 7, ["huit"] = 8, ["neuf"] = 9
    };

    private static readonly Dictionary<string, int> TeenValues = new(StringComparer.Ordinal)
    {
        ["dix"] = 10, ["onze"] = 11, ["douze"] = 12, ["treize"] = 13, ["quatorze"] = 14,
        ["quinze"] = 15, ["seize"] = 16
    };

    private static readonly Dictionary<string, int> TensValues = new(StringComparer.Ordinal)
    {
        ["vingt"] = 20, ["trente"] = 30, ["quarante"] = 40,
        ["cinquante"] = 50, ["soixante"] = 60
    };

    public static NumberWordNormalizer.ParsedWords? Parse(IReadOnlyList<string> words) =>
        words.Count == 0 ? null : ParseNormalized([.. words.Select(NumberWordNormalizer.NormalizeWord)]);

    /// <summary>Parses words that already went through <see cref="NumberWordNormalizer.NormalizeWord"/>.</summary>
    internal static NumberWordNormalizer.ParsedWords? ParseNormalized(string[] normalizedWords)
    {
        if (normalizedWords.Length == 0)
            return null;

        var index = 0;
        var isNegative = false;

        if (normalizedWords[index] == "moins")
        {
            isNegative = true;
            index++;
            if (index >= normalizedWords.Length)
                return null;
        }

        var integer = ParseInteger(
            normalizedWords,
            index,
            isNegative || StartsWithOneDecimal(index, normalizedWords));
        if (integer is null)
            return null;

        index = integer.Value.NextIndex;
        var replacement = integer.Value.Value.ToString(CultureInfo.InvariantCulture);
        long? magnitude = integer.Value.Value;

        if (index < normalizedWords.Length && normalizedWords[index] == "virgule")
        {
            var decimalPart = ParseDecimalDigits(normalizedWords, index + 1);
            if (decimalPart.Digits.Length > 0)
            {
                replacement += "," + decimalPart.Digits;
                index = decimalPart.NextIndex;
                magnitude = null;
            }
        }

        if (isNegative)
            replacement = "-" + replacement;

        return new NumberWordNormalizer.ParsedWords(replacement, index, magnitude);
    }

    private static (long Value, int NextIndex)? ParseInteger(
        IReadOnlyList<string> words,
        int startIndex,
        bool allowLeadingArticleOne)
    {
        var number = new NumberWordAccumulator();
        var index = startIndex;

        while (index < words.Count)
        {
            var word = words[index];

            if (word is "million" or "millions")
            {
                if (!number.ApplyScale(1_000_000))
                    break;
                index++;
            }
            else if (word == "mille")
            {
                if (!number.ApplyScale(1_000))
                    break;
                index++;
            }
            else if (word is "cent" or "cents")
            {
                if (!number.ApplyHundred())
                    break;
                index++;
            }
            else
            {
                var allowArticleOne =
                    (index == startIndex && allowLeadingArticleOne) ||
                    number.TakesUnit ||
                    (index + 1 < words.Count &&
                     words[index + 1] is "cent" or "cents" or "mille" or "million" or "millions");
                if (ParseUnderHundred(words, index, allowArticleOne) is not { } segment || !number.Add(segment.Value))
                    break;
                index = segment.NextIndex;
            }

            number.Advance(index);
        }

        return number.Result;
    }

    private static (int Value, int NextIndex)? ParseUnderHundred(
        IReadOnlyList<string> words,
        int startIndex,
        bool allowArticleOne)
    {
        if (startIndex >= words.Count)
            return null;

        var word = words[startIndex];
        if (word == "quatre" &&
            startIndex + 1 < words.Count &&
            words[startIndex + 1] is "vingt" or "vingts")
        {
            return AppendFrenchRemainder(80, words, startIndex + 2);
        }

        if (word == "dix" &&
            startIndex + 1 < words.Count &&
            UnitValue(words[startIndex + 1], true) is { } unit &&
            unit >= 7)
        {
            return (10 + unit, startIndex + 2);
        }

        if (TensValues.TryGetValue(word, out var ten))
            return AppendFrenchRemainder(ten, words, startIndex + 1);

        if (TeenValues.TryGetValue(word, out var teen))
            return (teen, startIndex + 1);

        if (UnitValue(word, allowArticleOne) is { } unitValue)
            return (unitValue, startIndex + 1);

        return null;
    }

    private static (int Value, int NextIndex) AppendFrenchRemainder(
        int baseValue,
        IReadOnlyList<string> words,
        int startIndex)
    {
        var index = startIndex;

        if (index < words.Count && words[index] == "et")
        {
            var afterEt = index + 1;
            if (afterEt < words.Count)
            {
                if (UnitValue(words[afterEt], true) is { } unit && unit == 1)
                    return (baseValue + unit, afterEt + 1);

                if (baseValue == 60 &&
                    TeenValues.TryGetValue(words[afterEt], out var teen) &&
                    teen == 11)
                {
                    return (baseValue + teen, afterEt + 1);
                }
            }

            return (baseValue, startIndex);
        }

        // "soixante-dix-sept" and "quatre-vingt-dix-sept" count on from ten.
        if (baseValue is 60 or 80 && index < words.Count)
        {
            if (words[index] == "dix" &&
                index + 1 < words.Count &&
                UnitValue(words[index + 1], true) is { } unit &&
                unit >= 7)
            {
                return (baseValue + 10 + unit, index + 2);
            }

            if (TeenValues.TryGetValue(words[index], out var teen))
                return (baseValue + teen, index + 1);
        }

        if (index < words.Count &&
            UnitValue(words[index], true) is { } remainderUnit &&
            remainderUnit > 0)
        {
            return (baseValue + remainderUnit, index + 1);
        }

        return (baseValue, startIndex);
    }

    private static (string Digits, int NextIndex) ParseDecimalDigits(IReadOnlyList<string> words, int startIndex)
    {
        var digits = "";
        var index = startIndex;

        while (index < words.Count && UnitValue(words[index], true) is { } digit)
        {
            digits += digit.ToString();
            index++;
        }

        return (digits, index);
    }

    private static int? UnitValue(string word, bool allowArticleOne)
    {
        if (!UnitValues.TryGetValue(word, out var value))
            return null;

        if (value == 1 && !allowArticleOne)
            return null;

        return value;
    }

    /// <summary>"un virgule cinq" is a number, "une virgule" is not.</summary>
    private static bool StartsWithOneDecimal(int index, IReadOnlyList<string> words) =>
        index + 2 < words.Count &&
        words[index] == "un" &&
        words[index + 1] == "virgule" &&
        UnitValue(words[index + 2], true) is not null;
}
