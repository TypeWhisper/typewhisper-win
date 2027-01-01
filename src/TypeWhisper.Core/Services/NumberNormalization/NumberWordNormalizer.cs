using System.Globalization;
using System.Text;

namespace TypeWhisper.Core.Services.NumberNormalization;

/// <summary>
/// Normalizes supported spoken number words into digits.
/// </summary>
public static class NumberWordNormalizer
{
    private static readonly string[] SupportedLanguageCodeOrder = ["en", "de", "fr", "es", "zh", "ja"];
    private static readonly HashSet<string> SupportedLanguageCodes = [.. SupportedLanguageCodeOrder];
    private static readonly HashSet<char> CjkNumberCharacters = ['零', '〇', '一', '二', '两', '兩', '三', '四', '五', '六', '七', '八', '九', '十', '百', '千', '万', '萬', '亿', '億', '点', '點', '負', '负'];

    internal static IReadOnlyList<string> SupportedLanguages => SupportedLanguageCodeOrder;

    /// <summary>
    /// Normalizes supported number words in the supplied text for the requested language.
    /// </summary>
    public static string Normalize(string text, string? language) =>
        Normalize(text, language, null, 0);

    /// <param name="text">The text to normalize.</param>
    /// <param name="language">The language whose number words are read.</param>
    /// <param name="preservedWords">
    /// Words that stay unchanged when they form a number on their own. Longer expressions still convert.
    /// </param>
    /// <param name="minimumValue">The smallest whole number written as digits.</param>
    internal static string Normalize(
        string text,
        string? language,
        IReadOnlySet<string>? preservedWords,
        int minimumValue)
    {
        var languageCode = NormalizeLanguageCode(language);
        if (languageCode is null || !SupportedLanguageCodes.Contains(languageCode) || string.IsNullOrEmpty(text))
            return text;

        var tokens = Tokenize(text);
        if (!tokens.Any(static token => token.IsWord))
            return text;

        return languageCode is "zh" or "ja"
            ? NormalizeHan(tokens, languageCode, minimumValue)
            : new LatinNumberWordRewriter(tokens, languageCode, preservedWords, minimumValue).Rewrite();
    }

    private static string NormalizeHan(List<Token> tokens, string languageCode, int minimumValue)
    {
        var result = new StringBuilder();
        var index = 0;
        while (index < tokens.Count)
        {
            if (tokens[index].IsWord && ParseHanNumber(index, tokens, languageCode) is { } parsed)
            {
                if (parsed.Words.IsAtLeast(minimumValue) && !IsBesideDigits(tokens, index, parsed.EndIndex))
                    result.Append(parsed.Words.Value);
                else
                    result.AppendJoin("", tokens.Skip(index).Take(parsed.EndIndex - index).Select(static token => token.Text));
                index = parsed.EndIndex;
            }
            else
            {
                result.Append(tokens[index].Text);
                index++;
            }
        }

        return result.ToString();
    }

    /// <summary>
    /// Whether digits touch a Han number or only a space separates them, as in "17百万" and "17 百万". Then the number
    /// stays as it is, because "17 1000000" is two numbers.
    /// </summary>
    private static bool IsBesideDigits(List<Token> tokens, int startIndex, int endIndex)
    {
        return IsDigit(startIndex - 1) || IsDigit(endIndex) ||
               (IsSpace(startIndex - 1) && IsDigit(startIndex - 2)) ||
               (IsSpace(endIndex) && IsDigit(endIndex + 1));

        bool IsDigit(int index) => index >= 0 && index < tokens.Count && tokens[index].IsDigit;

        bool IsSpace(int index) =>
            index >= 0 && index < tokens.Count &&
            tokens[index].Text.All(static c => char.IsWhiteSpace(c) && c is not ('\r' or '\n'));
    }

    internal static string? NormalizeLanguageCode(string? language)
    {
        var trimmed = language?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        var separatorIndex = trimmed.IndexOfAny(['-', '_']);
        var primary = separatorIndex >= 0 ? trimmed[..separatorIndex] : trimmed;
        var normalized = primary.Trim().ToLowerInvariant();
        return normalized.Length == 0 ? null : normalized;
    }

    internal static bool IsSupportedLanguage(string language) => SupportedLanguageCodes.Contains(language);

    /// <param name="Value">The digits to write.</param>
    /// <param name="ConsumedWords">How many words the number spans.</param>
    /// <param name="Magnitude">The number without its sign, or null for decimals and digit sequences.</param>
    /// <param name="IsOrdinal">Whether this is an ordinal such as 21st.</param>
    /// <param name="IsDigitSequence">Whether this was spoken digit by digit.</param>
    internal sealed record ParsedWords(
        string Value,
        int ConsumedWords,
        long? Magnitude = null,
        bool IsOrdinal = false,
        bool IsDigitSequence = false)
    {
        /// <summary>Whether this is written as digits. Decimals and digit sequences always are.</summary>
        public bool IsAtLeast(int minimumValue) => Magnitude is null || IsDigitSequence || Magnitude >= minimumValue;
    }

    internal static string NormalizeWord(string word)
    {
        var normalized = word.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                builder.Append(c);
        }

        return builder.ToString().Normalize(NormalizationForm.FormC).ToLowerInvariant();
    }

    private static ParsedNumber? ParseHanNumber(int index, IReadOnlyList<Token> tokens, string languageCode)
    {
        var words = WordCandidates(index, tokens);
        if (words.Count == 0)
            return null;

        var texts = words.Select(static word => word.Text).ToArray();
        var parsed = languageCode == "zh" ? ChineseNumberWordParser.Parse(texts) : JapaneseNumberWordParser.Parse(texts);
        if (parsed is null || parsed.ConsumedWords <= 0 || parsed.ConsumedWords > words.Count)
            return null;

        var finalTokenIndex = words[parsed.ConsumedWords - 1].TokenIndex;
        return new ParsedNumber(parsed, finalTokenIndex + 1);
    }

    internal static List<WordCandidate> WordCandidates(int index, IReadOnlyList<Token> tokens)
    {
        var words = new List<WordCandidate>();
        var current = index;

        while (current < tokens.Count && tokens[current].IsWord)
        {
            words.Add(new WordCandidate(current, tokens[current].Text));

            var separatorIndex = current + 1;
            var nextWordIndex = current + 2;
            if (separatorIndex >= tokens.Count ||
                nextWordIndex >= tokens.Count ||
                !tokens[nextWordIndex].IsWord ||
                !IsWordConnector(tokens[separatorIndex].Text))
            {
                break;
            }

            current = nextWordIndex;
        }

        return words;
    }

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var current = new StringBuilder();
        TokenKind? currentKind = null;

        foreach (var character in text)
        {
            var kind = TokenKindFor(character);
            if (currentKind == kind)
            {
                current.Append(character);
                continue;
            }

            if (current.Length > 0 && currentKind is { } previousKind)
                tokens.Add(new Token(current.ToString(), previousKind));

            current.Clear();
            current.Append(character);
            currentKind = kind;
        }

        if (current.Length > 0 && currentKind is { } finalKind)
            tokens.Add(new Token(current.ToString(), finalKind));

        return tokens;
    }

    private static TokenKind TokenKindFor(char character)
    {
        if (CjkNumberCharacters.Contains(character))
            return TokenKind.CjkNumber;

        if (char.IsDigit(character))
            return TokenKind.Digit;

        return char.IsLetter(character) ? TokenKind.Word : TokenKind.Other;
    }

    internal static bool IsWordConnector(string text) =>
        text.Length > 0 && text.All(static c => char.IsWhiteSpace(c) || c == '-' || c == '\u2011');

    internal enum TokenKind
    {
        Word,
        CjkNumber,
        Digit,
        Other
    }

    internal sealed record Token(string Text, TokenKind Kind)
    {
        public bool IsWord => Kind is TokenKind.Word or TokenKind.CjkNumber;

        public bool IsDigit => Kind == TokenKind.Digit;
    }

    private sealed record ParsedNumber(ParsedWords Words, int EndIndex);
    internal sealed record WordCandidate(int TokenIndex, string Text);
}
