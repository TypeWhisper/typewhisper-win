using System.Text;
using System.Text.RegularExpressions;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Core.Services;

/// <summary>
/// Writes a dictated email address the user keeps in the dictionary in its written form: with <c>anna@examplelabs.com</c>
/// stored, "Anna at Example Labs dot com" becomes <c>anna@examplelabs.com</c>. The rules are those of TypeWhisper for Mac.
/// </summary>
/// <remarks>
/// <para>A match covers the whole stored address: every letter and digit in order, the <c>@</c> as "at", "ät" or "@", and
/// every dot of the domain as "dot", "Punkt" or ".", so sentences that merely contain "at" or "dot" never change. Spaces and
/// hyphens between letters and letter case do not count, and separators inside the local part may go unspoken ("anna lee"
/// for <c>anna.lee</c>).</para>
/// <para>A local part that only sounds like the stored one counts as well, because engines spell rare names by ear. The domain
/// still has to be spoken in full, the stored local part needs at least six letters or digits, and both have to give the same
/// <see cref="SoundKey"/>. If another stored address of that domain sounds alike, however short, the text stays as it is.</para>
/// <para>An address the engine already wrote becomes the stored one by the same rule. Any other written address stays: it may
/// be a different recipient.</para>
/// </remarks>
public sealed partial class SpokenEmailAddressRewriter
{
    private sealed record Matcher(string Address, string Domain, Regex Expression);
    // An address whose local part is too short to go by sound is not written, but it still makes a match ambiguous.
    private sealed record SoundAlike(string Address, string Key, bool Eligible);

    /// <summary>A local part spoken in more than eight words is not looked for.</summary>
    private const int MaximumLocalPartWords = 8;

    /// <summary>Shorter local parts are usually common names that engines spell right, and a changed vowel in them more likely means a different person.</summary>
    private const int MinimumSoundAlikeLength = 6;

    private const int TimeoutMilliseconds = 1000;
    private const RegexOptions Spoken = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(TimeoutMilliseconds);

    // Start of Supplementary Private Use Area-B; speech engines never emit these characters.
    private const int PlaceholderBase = 0x100000, MaximumPlaceholders = 0xFFFE;

    private readonly Matcher[] _matchers;
    // The spoken "at" and domain alone, for every stored domain.
    private readonly Dictionary<string, Regex> _domains = new(StringComparer.Ordinal);
    private readonly (string Domain, SoundAlike[] Addresses)[] _soundAlikes;

    /// <summary>Compiles the email addresses among <paramref name="candidates"/>; everything else is ignored.</summary>
    public SpokenEmailAddressRewriter(IEnumerable<string> candidates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchers = new List<Matcher>();
        var soundAlikes = new SortedDictionary<string, List<SoundAlike>>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            var address = candidate.Trim();
            if (!IsEmailAddress(address) || !seen.Add(address)) continue;
            var at = address.IndexOf('@');
            var localPart = address[..at];
            var domain = address[(at + 1)..].ToLowerInvariant();
            matchers.Add(new(address, domain, new(LocalPartStart + SpokenPattern(localPart, isDomain: false) + SpokenDomainPattern(domain), Spoken, Timeout)));
            _domains.TryAdd(domain, new(SpokenDomainPattern(domain), Spoken, Timeout));
            if (!soundAlikes.TryGetValue(domain, out var known)) soundAlikes[domain] = known = [];
            known.Add(new(address, SoundKey(localPart), FoldedLettersAndDigits(localPart).Length >= MinimumSoundAlikeLength));
        }
        // The longer address first, so anna.lee@example.com is not cut to lee@example.com.
        _matchers = [.. matchers.OrderByDescending(matcher => matcher.Address.Length)];
        _soundAlikes = [.. soundAlikes.Where(pair => pair.Value.Any(entry => entry.Eligible)).Select(pair => (pair.Key, pair.Value.ToArray()))];
    }

    /// <summary>The addresses a dictionary knows: its enabled terms and the replacements of its enabled plain corrections.</summary>
    public static SpokenEmailAddressRewriter ForDictionary(IEnumerable<DictionaryEntry> entries) => new(entries
        .Where(entry => entry.IsEnabled)
        .Select(entry => entry.EntryType == DictionaryEntryType.Term ? entry.Original : entry.IsRegex ? null : entry.Replacement)
        .OfType<string>());

    /// <summary>Writes the stored addresses in <paramref name="text"/>. Text that takes too long to search stays as it is.</summary>
    public string Rewrite(string text)
    {
        if (_matchers.Length == 0 || text.Length == 0) return text;
        try
        {
            var result = RewriteSpelledOut(text);
            foreach (var (domain, addresses) in _soundAlikes) result = RewriteSoundAlikes(result, _domains[domain], addresses);
            return _soundAlikes.Length == 0 ? result : RewriteWrittenSoundAlikes(result);
        }
        catch (RegexMatchTimeoutException) { return text; }
    }

    private string RewriteSpelledOut(string text)
    {
        // Looking for a domain once spares a search for each of its addresses, which most dictations do not contain.
        var spoken = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var matcher in _matchers)
        {
            if (!spoken.TryGetValue(matcher.Domain, out var found)) spoken[matcher.Domain] = found = _domains[matcher.Domain].IsMatch(text);
            if (!found) continue;
            var matches = matcher.Expression.Matches(text);
            if (matches.Count == 0) continue;
            var written = WrittenAddress().Matches(text);
            var before = text;
            // From the end, so replacing one keeps the places of the earlier ones valid.
            foreach (var match in matches.Reverse())
                if (!written.Any(address => Overlap(address, match.Index, match.Length)) && !IsEmailAddress(match.Value))
                    text = Replace(text, match.Index, match.Length, matcher.Address);
            if (!ReferenceEquals(before, text)) spoken.Clear();
        }
        return text;
    }

    // Writes the stored address for a spoken "at" and domain whose preceding words sound like the local part of exactly one
    // stored address of that domain.
    private static string RewriteSoundAlikes(string text, Regex domain, SoundAlike[] addresses)
    {
        var anchors = domain.Matches(text);
        if (anchors.Count == 0) return text;
        var written = WrittenAddress().Matches(text);
        var words = Word().Matches(text);
        var result = text;
        for (var index = anchors.Count - 1; index >= 0; index--)
        {
            var anchor = anchors[index];
            // The local part comes after an earlier address of this domain and after any written address.
            var floor = index > 0 ? End(anchors[index - 1]) : 0;
            foreach (Match address in written)
                if (End(address) <= anchor.Index) floor = Math.Max(floor, End(address));
            if (Preceding(text, words, anchor.Index, floor, addresses) is not var (start, stored)) continue;
            var length = End(anchor) - start;
            if (!written.Any(address => Overlap(address, start, length))) result = Replace(result, start, length, stored);
        }
        return result;
    }

    // Where the words before the "at" begin that sound like the local part of exactly one stored address, and that address. The
    // shortest such run of words counts, so "My email is Annalise Vandenberg" keeps "My email is".
    private static (int Start, string Address)? Preceding(string text, MatchCollection words, int anchor, int floor, SoundAlike[] addresses)
    {
        var last = words.Count - 1;
        while (last >= 0 && End(words[last]) > anchor) last--;
        // The last word has to end where the "at" begins, not run into it ("karney@outlook dot com").
        if (last < 0 || End(words[last]) != anchor) return null;

        var starts = new Dictionary<string, int>(StringComparer.Ordinal);
        var localPart = "";
        for (var index = last; index >= 0 && last - index < MaximumLocalPartWords && words[index].Index >= floor; index--)
        {
            var word = words[index].Value;
            if (IsSeparatorWord(word)) continue;
            if (!IsLocalPartWord(word)) break;
            localPart = word + localPart;
            // Not the tail of a longer spoken or written local part ("bob dot anna", "bob_ anna").
            if (index > 0 && ContinuesLocalPart(words[index - 1].Value)) continue;
            var key = SoundKey(localPart);
            var start = words[index].Index + word.TakeWhile(character => !IsLetterOrNumber(character)).Count();
            foreach (var entry in addresses)
                if (entry.Key == key) starts.TryAdd(entry.Address, start);
        }
        if (starts.Count != 1) return null;
        var (address, place) = starts.First();
        return addresses.Any(entry => entry.Address == address && entry.Eligible) ? (place, address) : null;
    }

    // Replaces an address the engine wrote with the stored address of the same domain whose local part sounds the same, if no
    // other stored address of that domain does.
    private string RewriteWrittenSoundAlikes(string text)
    {
        if (!text.Contains('@')) return text;
        var result = text;
        foreach (var match in WrittenAddress().Matches(text).Reverse())
        {
            var at = match.Value.IndexOf('@');
            var domain = match.Value[(at + 1)..].ToLowerInvariant();
            if (_matchers.Any(matcher => matcher.Address.Equals(match.Value, StringComparison.OrdinalIgnoreCase))) continue;
            var addresses = _soundAlikes.FirstOrDefault(entry => entry.Domain == domain).Addresses;
            // Only part of a longer address: "example.com dot au", "bob dot annalee@", "o'annalee@".
            if (addresses is null || ContinuesDomain().IsMatch(text, End(match)) || !StartsLocalPart(text, match.Index)) continue;
            var key = SoundKey(match.Value[..at]);
            if (addresses.Where(entry => entry.Key == key).ToArray() is [{ Eligible: true } stored])
                result = Replace(result, match.Index, match.Length, stored.Address);
        }
        return result;
    }

    /// <summary>
    /// Runs <paramref name="transform"/> with every written email address in <paramref name="text"/> swapped for a placeholder,
    /// so text rules such as spoken punctuation cannot change part of an address.
    /// </summary>
    internal static string PreservingWrittenAddresses(string text, Func<string, string> transform)
    {
        if (!text.Contains('@')) return transform(text);
        MatchCollection matches;
        try { matches = WrittenAddress().Matches(text); if (matches.Count is 0 or > MaximumPlaceholders) return transform(text); }
        catch (RegexMatchTimeoutException) { return transform(text); }
        var masked = text;
        for (var index = matches.Count - 1; index >= 0; index--)
            masked = Replace(masked, matches[index].Index, matches[index].Length, char.ConvertFromUtf32(PlaceholderBase + index));
        var result = transform(masked);
        // The transform can hand back text without placeholders when it dropped the address.
        for (var index = 0; index < matches.Count; index++)
            result = result.Replace(char.ConvertFromUtf32(PlaceholderBase + index), matches[index].Value, StringComparison.Ordinal);
        return result;
    }

    // Words ----------------------------------------------------------------------------------

    private static readonly HashSet<string> SpokenSeparators = new(StringComparer.OrdinalIgnoreCase)
        { "dot", "punkt", "plus", "dash", "hyphen", "bindestrich", "underscore", "unterstrich" };

    private const string OpeningMarks = "([{<\"'“‘«";

    private static bool IsLetterOrNumber(char character) => char.IsLetter(character) || char.IsNumber(character);

    // A spoken separator ("dot") or one written on its own (".", "_").
    private static bool IsSeparatorWord(string word) => SpokenSeparators.Contains(word) || word.All("._%+-".Contains);

    // A word that can be part of a spoken local part: letters and digits, with ".", "_", "%", "+", "-" or an apostrophe between
    // them, and at most an opening bracket or quote before it. A word with other punctuation ("address.", "Anna,Lee") or with a
    // separator in front ("_anna", the tail of a longer local part) ends the search.
    private static bool IsLocalPartWord(string word)
    {
        var body = word.TrimStart(OpeningMarks.ToCharArray());
        return body.Length > 0 && IsLetterOrNumber(body[0]) && IsLetterOrNumber(body[^1])
            && body.All(character => IsLetterOrNumber(character) || "._%+-'’".Contains(character));
    }

    // Whether a written address holds the whole local part: after the last space, comma or semicolon, nothing but opening marks or
    // a label ending in ":" ("mailto:") is attached in front of it, and the word before is no separator ("bob dot annalee@…").
    private static bool StartsLocalPart(string text, int start)
    {
        static bool Ends(char character) => char.IsWhiteSpace(character) || character is ',' or ';';
        var attached = start;
        while (attached > 0 && !Ends(text[attached - 1])) attached--;
        var label = text[attached..start].TrimEnd(OpeningMarks.ToCharArray());
        if (label.Length > 0 && label[^1] != ':') return false;
        var end = attached;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        var begin = end;
        while (begin > 0 && !Ends(text[begin - 1])) begin--;
        return begin == end || !ContinuesLocalPart(text[begin..end]);
    }

    private static bool ContinuesLocalPart(string word) => IsSeparatorWord(word) || "_%+-@".Contains(word[^1]);

    private static int End(Match match) => match.Index + match.Length;
    private static bool Overlap(Match match, int start, int length) => match.Index < start + length && start < End(match);
    private static string Replace(string text, int start, int length, string with) => string.Concat(text.AsSpan(0, start), with, text.AsSpan(start + length));

    // Sound ----------------------------------------------------------------------------------

    // The letters and digits in lowercase ASCII: "ä" becomes "ae", "ß" becomes "ss", other accents are dropped, and every other
    // character is left out.
    private static string FoldedLettersAndDigits(string text)
    {
        var spelled = text.Normalize(NormalizationForm.FormC).ToLowerInvariant()
            .Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue").Replace("ß", "ss");
        var result = new StringBuilder(spelled.Length);
        foreach (var character in spelled.Normalize(NormalizationForm.FormD))
            if (character is >= 'a' and <= 'z' or >= '0' and <= '9') result.Append(character);
        return result.ToString();
    }

    /// <summary>
    /// A rough key for how a local part sounds, so spellings by ear match: "Annalise Vandenberg" and "anneliese.vandenberg" both
    /// give "analasafantanbark". It is the same key as in TypeWhisper for Mac.
    /// </summary>
    /// <remarks>
    /// On the folded letters and digits, in this order: "qu" becomes "k"; a leading "x" becomes "s" and any other "ks"; "c" before
    /// "e", "i" or "y" becomes "s"; "sch", "ph", "ck", "dt", "th", "sh", "ch", "gh" and "wh" become "s", "f", "k", "t", "t", "s",
    /// "k", "g" and "w"; a "w" after "c", "k" or "q", or with no vowel or "y" after it, is dropped. Then letter by letter: an "h" is
    /// dropped unless it comes first; vowels, "y" and "j" become "a"; "c", "g" and "q" become "k", "d" becomes "t", "p" becomes
    /// "b", "v" and "w" become "f", and "z" becomes "s"; a letter that repeats the one before is dropped, digits are kept. Last,
    /// when the key is longer than three characters, a final "ar" loses its "r".
    /// </remarks>
    internal static string SoundKey(string text)
    {
        var spelled = FoldedLettersAndDigits(text).Replace("qu", "k");
        if (spelled.StartsWith('x')) spelled = "s" + spelled[1..];
        spelled = SoftC().Replace(spelled.Replace("x", "ks"), "s");
        foreach (var (spelling, sound) in SoundSpellings) spelled = spelled.Replace(spelling, sound);
        spelled = SilentW().Replace(spelled, "");

        var key = new StringBuilder(spelled.Length);
        for (var index = 0; index < spelled.Length; index++)
        {
            if (spelled[index] == 'h' && index > 0) continue;
            var sound = spelled[index] switch
            {
                'e' or 'i' or 'o' or 'u' or 'y' or 'j' => 'a',
                'c' or 'g' or 'q' => 'k',
                'd' => 't',
                'p' => 'b',
                'v' or 'w' => 'f',
                'z' => 's',
                var other => other
            };
            if (sound is >= 'a' and <= 'z' && key.Length > 0 && key[^1] == sound) continue;
            key.Append(sound);
        }
        if (key.Length > 3 && key[^1] == 'r' && key[^2] == 'a') key.Length--;
        return key.ToString();
    }

    private static readonly (string Spelling, string Sound)[] SoundSpellings =
        [("sch", "s"), ("ph", "f"), ("ck", "k"), ("dt", "t"), ("th", "t"), ("sh", "s"), ("ch", "k"), ("gh", "g"), ("wh", "w")];

    [GeneratedRegex("c(?=[eiy])", RegexOptions.CultureInvariant)]
    private static partial Regex SoftC();

    [GeneratedRegex("(?<=[ckq])w|w(?![aeiouy])", RegexOptions.CultureInvariant)]
    private static partial Regex SilentW();

    // Patterns -------------------------------------------------------------------------------

    // Horizontal whitespace; .NET has no \h.
    private const string Blank = @"\t\p{Zs}", Gap = "[" + Blank + "]";

    private const string LocalPart = @"[\p{L}\p{N}](?:[\p{L}\p{N}._%+\-]*[\p{L}\p{N}])?";
    // Every domain label starts and ends with a letter or digit, and the top-level domain has at least two letters.
    private const string Domain = @"(?:[\p{L}\p{N}](?:[\p{L}\p{N}\-]*[\p{L}\p{N}])?\.)+\p{L}{2,}";

    /// <summary>Whether the whole of <paramref name="candidate"/> is a written email address.</summary>
    public static bool IsEmailAddress(string candidate) => candidate.Contains('@') && WholeAddress().IsMatch(candidate);

    [GeneratedRegex("^" + LocalPart + "@" + Domain + @"\z", RegexOptions.CultureInvariant, TimeoutMilliseconds)]
    private static partial Regex WholeAddress();

    [GeneratedRegex(@"(?<![\p{L}\p{N}._%+\-@])" + LocalPart + "@" + Domain + @"(?![\p{L}\p{N}@])", RegexOptions.CultureInvariant, TimeoutMilliseconds)]
    private static partial Regex WrittenAddress();

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant, TimeoutMilliseconds)]
    private static partial Regex Word();

    // Not the tail of a longer word or address, written ("bob.anna", "bob . anna") or spoken ("bob dot anna"). A sentence period
    // before the address ("My address. anna at …") is fine.
    private const string LocalPartStart = @"(?<![\p{L}\p{N}._%+\-@])(?<!" + Gap + "[._%+@]" + Gap + "{1,4})"
        + @"(?<!\b(?:dot|punkt|plus|dash|hyphen|bindestrich|underscore|unterstrich)" + Gap + "{1,4})";

    // The start of a longer address after a domain, written (".com.au", " . au", "-labs") or spoken ("dot com dot au", "Punkt com
    // Punkt au"). A sentence period does not count, and neither does a dictated "Punkt" that ends the sentence: after "Punkt", only
    // a top-level domain at the end of the text or line, before punctuation or before another dot continues the address. A
    // top-level domain is in lowercase or all capitals, unlike the capitalized word that starts a new sentence ("Punkt Danke").
    // Spoken words may be split across lines; a written "-" or "." at the start of a line starts a list item.
    private const string DomainContinuation = @"[\p{L}\p{N}_@]|" + Gap + "*-" + Gap + @"*[\p{L}\p{N}]|\.[\p{L}\p{N}]|" + Gap + @"+\." + Gap + @"*[\p{L}\p{N}]"
        + @"|\s+(?:dot|dash|hyphen|bindestrich)\s+[\p{L}\p{N}]"
        + @"|\s+punkt\s+(?-i:[a-z]{2,}|[A-Z]{2,})(?:" + Gap + @"*(?:[.,;:!?)]|(?=[\r\n]|\z))|\s+(?:dot|punkt)\s)";

    [GeneratedRegex(@"\G(?:" + DomainContinuation + ")", Spoken, TimeoutMilliseconds)]
    private static partial Regex ContinuesDomain();

    private static string SpokenDomainPattern(string domain) =>
        "(?:" + Gap + "*@" + Gap + "*|" + Gap + "+(?:at|ät)" + Gap + "+)" + SpokenPattern(domain, isDomain: true) + "(?!" + DomainContinuation + ")";

    // Between two letters: nothing, spaces or hyphens ("Example Labs", "Example-Labs").
    private const string LetterGap = "[" + Blank + @"\-]*";

    private static string SpokenPattern(string part, bool isDomain)
    {
        var pattern = new StringBuilder();
        var follows = false;
        foreach (var character in part)
        {
            if (IsLetterOrNumber(character)) pattern.Append(follows ? LetterGap : "").Append(Regex.Escape(character.ToString()));
            else pattern.Append(SeparatorPattern(character, isDomain));
            follows = IsLetterOrNumber(character);
        }
        return pattern.ToString();
    }

    private static string SeparatorPattern(char separator, bool isDomain)
    {
        const string spokenDot = Gap + @"*\." + Gap + "*|" + Gap + "+(?:dot|punkt)" + Gap + "+";
        return separator switch
        {
            // A domain dot has to be said; the one in anna.lee may be left out.
            '.' => isDomain ? $"(?:{spokenDot})" : $"(?:{spokenDot}|{LetterGap})",
            '-' => $"(?:{Gap}+(?:dash|hyphen|bindestrich){Gap}+|{LetterGap})",
            '_' => $"(?:{Gap}*_{Gap}*|{Gap}+(?:underscore|unterstrich){Gap}+|{LetterGap})",
            '+' => $@"(?:{Gap}*\+{Gap}*|{Gap}+plus{Gap}+|{LetterGap})",
            // Only the local part has other separators ("%"); they may go unspoken as well.
            _ => $"(?:{Gap}*{Regex.Escape(separator.ToString())}{Gap}*|{LetterGap})"
        };
    }
}
