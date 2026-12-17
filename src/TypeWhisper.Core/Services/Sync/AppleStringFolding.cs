using System.Globalization;
using System.Text;

namespace TypeWhisper.Core.Services.Sync;

/// <summary>
/// Folds text like Foundation's <c>folding(options: [.caseInsensitive, .diacriticInsensitive], locale: en_US_POSIX)</c>
/// on the Mac, so both apps derive the same sync item IDs. It follows CoreFoundation's
/// <c>__CFStringFoldCharacterClusterAtIndex</c>: only letters below U+0510 (Latin, Greek, Cyrillic) lose their
/// diacritics, so Japanese voiced kana, Hebrew points and Thai vowel signs stay, and case folding falls back to the
/// lowercase mapping where Unicode has no folding.
/// </summary>
internal static class AppleStringFolding
{
    // Below this scalar a decomposed letter keeps only its base and drops the marks that follow it.
    private const int DiacriticLimit = 0x0510;

    // Foundation's whitespacesAndNewlines: .NET white space plus ZERO WIDTH SPACE.
    private static readonly char[] Whitespace =
    [
        '\u0009', '\u000A', '\u000B', '\u000C', '\u000D', '\u0020', '\u0085', '\u00A0', '\u1680',
        '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005', '\u2006', '\u2007', '\u2008', '\u2009', '\u200A',
        '\u200B', '\u2028', '\u2029', '\u202F', '\u205F', '\u3000'
    ];

    // Case foldings that differ from .NET's lowercase mapping, for characters without a canonical decomposition
    // (decomposable ones are folded through their base letter). Checked against keys recorded on macOS 27, which
    // does not fold Cherokee small letters to capitals or the Cyrillic variants U+1C80 to U+1C88 at all.
    private static readonly Dictionary<int, int[]> SpecialFoldings = CreateSpecialFoldings();

    private static Dictionary<int, int[]> CreateSpecialFoldings()
    {
        var foldings = new Dictionary<int, int[]>
        {
            [0x00B5] = [0x03BC], [0x00DF] = [0x73, 0x73], [0x0149] = [0x02BC, 0x6E], [0x017F] = [0x73],
            [0x0345] = [0x03B9], [0x03C2] = [0x03C3], [0x03D0] = [0x03B2], [0x03D1] = [0x03B8], [0x03D5] = [0x03C6],
            [0x03D6] = [0x03C0], [0x03F0] = [0x03BA], [0x03F1] = [0x03C1], [0x03F5] = [0x03B5], [0x0587] = [0x0565, 0x0582],
            [0x1E9A] = [0x61, 0x02BE], [0x1E9E] = [0x73, 0x73], [0xFB00] = [0x66, 0x66], [0xFB01] = [0x66, 0x69],
            [0xFB02] = [0x66, 0x6C], [0xFB03] = [0x66, 0x66, 0x69], [0xFB04] = [0x66, 0x66, 0x6C], [0xFB05] = [0x73, 0x74],
            [0xFB06] = [0x73, 0x74], [0xFB13] = [0x0574, 0x0576], [0xFB14] = [0x0574, 0x0565], [0xFB15] = [0x0574, 0x056B],
            [0xFB16] = [0x057E, 0x0576], [0xFB17] = [0x0574, 0x056D]
        };
        // Capital letters of Unicode 16 and 17, which the Mac lowercases but .NET's casing data does not know yet.
        (int First, int Last, int Offset)[] newerCapitals =
        [
            (0x1C89, 0x1C89, 1), (0xA7CB, 0xA7CB, 0x0264 - 0xA7CB), (0xA7CC, 0xA7CC, 1), (0xA7CE, 0xA7CE, 1),
            (0xA7D2, 0xA7D2, 1), (0xA7D4, 0xA7D4, 1), (0xA7DA, 0xA7DA, 1), (0xA7DC, 0xA7DC, 0x019B - 0xA7DC),
            (0x10D50, 0x10D65, 0x20), (0x16EA0, 0x16EB8, 0x1B)
        ];
        foreach (var (first, last, offset) in newerCapitals)
            for (var scalar = first; scalar <= last; scalar++) foldings[scalar] = [scalar + offset];
        return foldings;
    }

    // Grapheme_Extend beyond the Mn and Me categories (Other_Grapheme_Extend, Unicode 17), as inclusive ranges.
    private static readonly (int First, int Last)[] OtherGraphemeExtend =
    [
        (0x09BE, 0x09BE), (0x09D7, 0x09D7), (0x0B3E, 0x0B3E), (0x0B57, 0x0B57), (0x0BBE, 0x0BBE), (0x0BD7, 0x0BD7),
        (0x0CC0, 0x0CC0), (0x0CC2, 0x0CC2), (0x0CC7, 0x0CC8), (0x0CCA, 0x0CCB), (0x0CD5, 0x0CD6), (0x0D3E, 0x0D3E),
        (0x0D57, 0x0D57), (0x0DCF, 0x0DCF), (0x0DDF, 0x0DDF), (0x1715, 0x1715), (0x1734, 0x1734), (0x1B35, 0x1B35),
        (0x1B3B, 0x1B3B), (0x1B3D, 0x1B3D), (0x1B43, 0x1B44), (0x1BAA, 0x1BAA), (0x1BF2, 0x1BF3), (0x200C, 0x200C),
        (0x302E, 0x302F), (0xA953, 0xA953), (0xA9C0, 0xA9C0), (0xFF9E, 0xFF9F), (0x111C0, 0x111C0), (0x11235, 0x11235),
        (0x1133E, 0x1133E), (0x1134D, 0x1134D), (0x11357, 0x11357), (0x113B8, 0x113B8), (0x113C2, 0x113C2),
        (0x113C5, 0x113C5), (0x113C7, 0x113C9), (0x113CF, 0x113CF), (0x114B0, 0x114B0), (0x114BD, 0x114BD),
        (0x115AF, 0x115AF), (0x116B6, 0x116B6), (0x11930, 0x11930), (0x1193D, 0x1193D), (0x11F41, 0x11F41),
        (0x16FF0, 0x16FF1), (0x1D165, 0x1D166), (0x1D16D, 0x1D172), (0xE0020, 0xE007F)
    ];

    /// <summary>Trims the characters Foundation's <c>whitespacesAndNewlines</c> contains.</summary>
    public static string Trim(string value) => value.Trim(Whitespace);

    /// <summary>Folds case and diacritics. The result still needs canonical composition (NFC).</summary>
    public static string Fold(string value)
    {
        if (Ascii.IsValid(value)) return value.ToLowerInvariant();

        var scalars = Scalars(value);
        var output = new List<int>(scalars.Count);
        var cluster = new List<int>(4);
        var index = 0;
        while (index < scalars.Count)
        {
            var consumed = FoldCluster(scalars, index, cluster);
            if (consumed == 0)
            {
                output.Add(scalars[index++]);
                continue;
            }
            output.AddRange(cluster);
            index += consumed;
        }

        var builder = new StringBuilder(value.Length);
        foreach (var scalar in output)
        {
            if (Rune.IsValid(scalar)) builder.Append(new Rune(scalar).ToString());
            else builder.Append((char)scalar);
        }
        return builder.ToString();
    }

    // Folds the cluster that starts at index into result. Returns how many scalars it replaces, or 0 when it stays.
    private static int FoldCluster(List<int> scalars, int index, List<int> result)
    {
        result.Clear();
        var character = scalars[index];
        var current = index + 1;
        var filled = 0;

        if (character < 0x80)
        {
            if (character is >= 'A' and <= 'Z')
            {
                character += 'a' - 'A';
                result.Add(character);
                filled = 1;
            }
        }
        else
        {
            if (Decompose(character) is { } decomposition)
            {
                if (decomposition[0] < DiacriticLimit)
                {
                    character = decomposition[0];
                    result.Add(character);
                    filled = 1;
                }
            }

            if (CaseFolding(character) is { } folding)
            {
                var filterMarks = character < DiacriticLimit;
                result.Clear();
                filled = 0;
                foreach (var folded in folding)
                {
                    character = folded;
                    if (filterMarks && IsGraphemeExtend(folded)) continue;
                    result.Add(folded);
                    filled++;
                }
            }
        }

        // Marks after a letter below U+0510 are dropped. Other letters keep their marks, except a first mark below
        // U+0510 right after an unchanged letter, which CoreFoundation consumes without copying.
        var keepMarks = character >= DiacriticLimit;
        if (filled == 0)
        {
            result.Clear();
            result.Add(character);
            if (keepMarks)
            {
                var next = Peek(scalars, current);
                if (IsGraphemeExtend(next))
                {
                    filled = 1;
                    if (next >= DiacriticLimit) result.Add(next);
                    current++;
                }
                else keepMarks = false;
            }
        }

        while (Peek(scalars, current) is var mark && IsGraphemeExtend(mark))
        {
            if (keepMarks) result.Add(mark);
            else if (filled == 0) filled = 1;
            current++;
        }

        return filled == 0 ? 0 : current - index;
    }

    private static int Peek(List<int> scalars, int index) => index < scalars.Count ? scalars[index] : 0;

    private static int[]? Decompose(int scalar)
    {
        if (!Rune.IsValid(scalar)) return null;
        var text = new Rune(scalar).ToString();
        var decomposed = text.Normalize(NormalizationForm.FormD);
        return decomposed == text ? null : [.. Scalars(decomposed)];
    }

    private static int[]? CaseFolding(int scalar)
    {
        if (SpecialFoldings.TryGetValue(scalar, out var special)) return special;
        if (!Rune.IsValid(scalar)) return null;
        var lower = Rune.ToLowerInvariant(new Rune(scalar)).Value;
        return lower == scalar ? null : [lower];
    }

    private static bool IsGraphemeExtend(int scalar)
    {
        if (scalar == 0 || !Rune.IsValid(scalar)) return false;
        if (Rune.GetUnicodeCategory(new Rune(scalar)) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            return true;
        foreach (var (first, last) in OtherGraphemeExtend)
        {
            if (scalar < first) return false;
            if (scalar <= last) return true;
        }
        return false;
    }

    // Unpaired surrogates stay as single values, as they do in the UTF-16 text.
    private static List<int> Scalars(string value)
    {
        var scalars = new List<int>(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
            {
                scalars.Add(char.ConvertToUtf32(value[i], value[i + 1]));
                i++;
            }
            else scalars.Add(value[i]);
        }
        return scalars;
    }
}
