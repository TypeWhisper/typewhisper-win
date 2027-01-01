namespace TypeWhisper.Core.Services.NumberNormalization;

/// <summary>
/// The words around a number expression, lowercased and without diacritics. A word is null when punctuation or the
/// end of the text comes first.
/// </summary>
/// <param name="BeforePrevious">The word before <paramref name="Previous"/>.</param>
/// <param name="Previous">The word directly before the number.</param>
/// <param name="Next">The word directly behind the number.</param>
/// <param name="AfterNext">The word behind <paramref name="Next"/>.</param>
/// <param name="PreviousAcrossComma">The word before a comma, as in "eins, zwei, drei".</param>
/// <param name="NextAcrossComma">The word behind a comma.</param>
/// <param name="IsCapitalizedInsideSentence">
/// Written with one capital letter although the sentence did not start with it, as in "die Elf".
/// </param>
/// <param name="BeforePreviousIsNumber">
/// Whether <paramref name="BeforePrevious"/> ends a number, as in "one hundred and two hundred" but not in "a hundred
/// and twenty".
/// </param>
/// <param name="BeforePreviousIsClockTime">
/// Whether <paramref name="BeforePrevious"/> ends a clock time, as in "at one thirty or two fifteen".
/// </param>
/// <param name="EndsRangeFromHour">Whether "from" and an hour stand in front, as in "from nine to five thirty".</param>
/// <param name="FollowsMonth">Whether a month stands in front, as in "June nineteen eighty four".</param>
internal sealed record NumberWordSurroundings(
    string? BeforePrevious,
    string? Previous,
    string? Next,
    string? AfterNext,
    string? PreviousAcrossComma,
    string? NextAcrossComma,
    bool IsCapitalizedInsideSentence,
    bool BeforePreviousIsNumber,
    bool BeforePreviousIsClockTime,
    bool EndsRangeFromHour,
    bool FollowsMonth);

/// <summary>
/// Decides from the sentence whether a number word counts something or is an ordinary word.
/// </summary>
/// <remarks>
/// A spelled-out number is always correct, a digit in place of "no one" is not. So where the sentence leaves room for
/// doubt, the word stays. The Mac app uses the same rules, and both apps test them with the same list of cases
/// (<c>number-words.json</c>).
/// </remarks>
internal static class NumberWordContext
{
    /// <summary>Words for 1 that are pronouns or idioms as often as numbers.</summary>
    public static bool IsOne(string word, string language) =>
        (language, word) is ("en", "one") or ("de", "eins") or ("es", "uno");

    /// <summary>Articles that only read as 1 in the middle of a run of digits, such as a phone number.</summary>
    public static bool IsArticleOne(string word, string language) => (language, word) is ("fr", "un");

    /// <summary>"no one", "this one", "the last one": the word stands for a person or thing.</summary>
    public static bool IsPronounOne(string? previous, string language) =>
        language == "en" && previous is not null && WordsBeforePronounOne.Contains(previous);

    /// <summary>Whether a lone "one" or "eins" is clearly a number.</summary>
    public static bool CountsOne(NumberWordSurroundings around, string language, Func<string, long?> valueOf)
    {
        if (language is not ("en" or "de") || IsPronounOne(around.Previous, language))
            return false;

        long? Value(string? word) => word is null ? null : valueOf(word);
        bool IsOtherNumber(string? word) => Value(word) is { } value && value != 1;

        // "one, two, three" and "three, two, one"
        if (Value(around.NextAcrossComma) is 2 || Value(around.PreviousAcrossComma) is 0 or 2)
            return true;

        if (language == "de")
        {
            if (around.Previous is not null && GermanLabels.Contains(around.Previous))
                return true;

            // "eins bis zehn", "zwei zu eins", but not "eins zu eins" and "eins oder zwei".
            return (IsGermanLink(around.Next) && IsOtherNumber(around.AfterNext)) ||
                   (IsGermanLink(around.Previous) && IsOtherNumber(around.BeforePrevious));
        }

        if (around.Next is not null && EnglishUnits.Contains(around.Next))
            return true;

        // "one am", but not "I for one am" or "which one am I"
        if (around.Next is "am")
            return around.Previous is not "for" && around.AfterNext is not "i";

        // "chapter one", but not "the version one would expect"
        if (around.Previous is not null && EnglishLabels.Contains(around.Previous))
            return around.Next is null || !VerbsAfterPronounOne.Contains(around.Next);

        if ((IsOperator(around.Next) && IsOtherNumber(around.AfterNext)) ||
            (IsOperator(around.Previous) && IsOtherNumber(around.BeforePrevious)))
        {
            return true;
        }

        // "ten to one"
        if (around is { Previous: "to", Next: null } && IsOtherNumber(around.BeforePrevious))
            return true;
        if (!IsOtherNumber(around.AfterNext))
            return false;
        if (around.Previous == "between")
            return around.Next == "and";
        return around.Next is "to" or "through" &&
               (around.Previous is null || WordsBeforeRange.Contains(around.Previous));
    }

    /// <summary>
    /// "at one point five people left", where "one point" is no decimal. "at one point five percent" is one.
    /// </summary>
    public static bool KeepsDecimal(string value, NumberWordSurroundings around, string language) =>
        language == "en" &&
        value.StartsWith("1.", StringComparison.Ordinal) &&
        around is { Previous: "at", Next: not (null or "million" or "times" or "x") } &&
        !EnglishUnits.Contains(around.Next);

    /// <summary>The "oh" in "eleven oh five" and "nineteen oh five".</summary>
    public static bool IsSpokenZero(string word) => word is "oh" or "o";

    /// <param name="hour">The first number.</param>
    /// <param name="minute">The second number.</param>
    /// <param name="hasSpokenZero">Whether "oh" stands in front of the minute, as in "eleven oh five".</param>
    /// <param name="around">The words around both numbers.</param>
    /// <param name="valueOf">The value of a single word, such as 2 for "two".</param>
    public static bool IsHourAndMinute(
        long hour,
        long minute,
        bool hasSpokenZero,
        NumberWordSurroundings around,
        Func<string, long?> valueOf)
    {
        if (hour is not (>= 1 and <= 12) || !(hasSpokenZero ? minute is >= 1 and <= 9 : minute is >= 10 and <= 59))
            return false;
        if (IsBeforeHalfOfDay(around))
            return true;

        var numberAfterNext = around.AfterNext is null ? null : valueOf(around.AfterNext);
        return around.Next switch
        {
            // "at two ten by twelve inches"
            "by" => numberAfterNext is null,
            // "at seven thirty for eight people", but not "at two fifty for two bottles" or "at two fifty for a coffee"
            "for" when minute == 30 && numberAfterNext is not null => numberAfterNext > 1,
            "for" => minute is 15 or 30 or 45 && around.AfterNext is "breakfast" or "brunch" or "lunch" or "dinner",
            _ => StandsAlone(around)
        };
    }

    /// <summary>
    /// "at one thirty", "five fifteen pm", but not "at two fifty a share" or "priced at five fifty".
    /// </summary>
    public static bool IsClockTime(NumberWordSurroundings around)
    {
        if (IsBeforeHalfOfDay(around))
            return true;
        if (around.Previous is null || PrecedesAmount(around.BeforePrevious))
            return false;
        if (around.EndsRangeFromHour)
            return true;

        // "at one thirty or two fifteen", "from nine thirty until eleven fifteen"
        if (around is { BeforePreviousIsClockTime: true, Previous: "and" or "or" or "to" or "until" or "till" })
            return true;
        if (around.Previous is "at" or "by" or "until" or "till")
            return !around.BeforePreviousIsNumber;

        // "we arrived around nine twenty", but not "he weighs around two thirty"
        return around.Previous is "around" &&
               around.BeforePrevious is "arrive" or "arrives" or "arrived" or "arriving" or
                   "meet" or "meets" or "met" or "wake" or "woke";
    }

    /// <summary>"from one thirty to …"</summary>
    public static bool StartsClockRange(NumberWordSurroundings around) =>
        around is { Previous: "from", Next: "to" or "until" or "till" } && !PrecedesAmount(around.BeforePrevious);

    /// <summary>
    /// "in nineteen eighty four", "June twenty twenty six", but not "in twenty twenty minute sessions".
    /// </summary>
    /// <param name="century">The first number.</param>
    /// <param name="year">The second number.</param>
    /// <param name="hasSpokenZero">Whether "oh" stands in front of the year, as in "nineteen oh five".</param>
    /// <param name="around">The words around both numbers.</param>
    /// <param name="valueOf">The value of a single word, such as 2 for "two".</param>
    public static bool IsYear(
        long century,
        long year,
        bool hasSpokenZero,
        NumberWordSurroundings around,
        Func<string, long?> valueOf) =>
        century is >= 17 and <= 20 &&
        (hasSpokenZero ? year is >= 1 and <= 9 : year is >= 10 and <= 99) &&
        (StandsAlone(around) || around.Next is "for" or "during" or "under") &&
        IsBeforeYear(year, around) &&
        // "in twenty thirty or forty minutes"
        (around.Next is not ("and" or "or" or "to" or "by" or "for") ||
         around.AfterNext is null ||
         valueOf(around.AfterNext) is null);

    private static bool IsBeforeYear(long year, NumberWordSurroundings around) =>
        around.FollowsMonth || around.Previous switch
        {
            "in" or "since" or "year" => true,
            // "the summer of nineteen sixty nine", "the end of twenty twenty six"
            "of" => around.BeforePrevious is "spring" or "summer" or "autumn" or "winter" or
                "beginning" or "start" or "middle" or "end" or
                "january" or "february" or "april" or "june" or "july" or "august" or "september" or "october" or
                "november" or "december",
            // "by twenty thirty" is also an amount or a time, "by nineteen eighty four" is not.
            "by" => year >= 60 && !PrecedesAmount(around.BeforePrevious) && !around.BeforePreviousIsNumber,
            _ => false
        };

    /// <summary>
    /// Whether nothing is counted: the sentence ends or goes on with a word that no number stands in front of.
    /// </summary>
    public static bool StandsAlone(NumberWordSurroundings around) =>
        around.Next is null || WordsAfterClockTimeOrYear.Contains(around.Next);

    public static bool IsBeforeHalfOfDay(NumberWordSurroundings around) => around.Next is "am" or "pm";

    /// <summary>"sold at two fifty", "up by one fifty", "prices from two fifty"</summary>
    public static bool PrecedesAmount(string? word) => word is not null && WordsBeforeAmount.Contains(word);

    /// <summary>
    /// "acht Uhr dreißig" is a time in front of these words and at the end, "acht Uhr dreißig Leute" is not.
    /// </summary>
    public static bool FollowsGermanClockTime(string word, string writtenWord) =>
        WordsAfterGermanClockTime.Contains(word) ||
        // "klingelt", "gibt", "fällt": a counted noun is capitalized, and an adjective in front of it does not end in t.
        (word.EndsWith('t') && char.IsLower(writtenWord[0]) && !WordsInCountsEndingInT.Contains(word));

    /// <summary>"May" and "March" are also verbs, so only the capitalized form counts.</summary>
    public static bool IsMonth(string word, string writtenWord) =>
        EnglishMonths.Contains(word) && (word is not ("may" or "march") || char.IsUpper(writtenWord[0]));

    /// <summary>A word of a day, such as "first" or both words of "twenty-first".</summary>
    public static bool IsDayOfMonth(string word) => DaysOfMonth.Contains(word);

    /// <summary>Whether a word counts hundreds, thousands or more, as "tausend" in "17 tausend".</summary>
    public static bool IsScale(string word, long? value)
    {
        if (Scales.Contains(word))
            return true;
        if (value is not >= 100)
            return false;
        var rest = value.Value;
        while (rest % 10 == 0)
            rest /= 10;
        return rest == 1;
    }

    /// <summary>
    /// Whether a number behind this word belongs to the digits in front of it, as in "3 hundred fifty" and "3 virgule
    /// cinq".
    /// </summary>
    public static bool ContinuesDigits(string word) =>
        Scales.Contains(word) || word is "point" or "komma" or "virgule" or "coma" or "punto";

    /// <summary>Whether an ordinal stays spelled out in this sentence.</summary>
    public static bool KeepsOrdinal(string lastWord, bool isSingleWord, NumberWordSurroundings around)
    {
        var followsArticle = around.Previous is "a" or "an";

        // "a tenth of the price"
        if (isSingleWord)
            return followsArticle;

        // "a thirty second timer" is 30 seconds, "her thirty-second birthday" the 32nd.
        if (lastWord != "second" ||
            (around.Next is not null && WordsAfterOrdinalSecond.Contains(around.Next)) ||
            (around.Previous is not null && EnglishMonths.Contains(around.Previous)))
        {
            return false;
        }

        return around.Next is not null || followsArticle;
    }

    /// <summary>Whether a number other than 1 stays spelled out in this sentence.</summary>
    public static bool KeepsCardinal(
        long value,
        string? word,
        NumberWordSurroundings around,
        string language,
        Func<string, long?> valueOf)
    {
        // "one or two", "ein oder zwei"
        if (value == 2 && IsOneOr(around.BeforePrevious, around.Previous, language))
            return true;

        switch (language)
        {
            case "en":
                // "two thirds", "the nineteen eighties"
                if (around.Next is not null && EnglishFractionsAndDecades.Contains(around.Next))
                    return true;

                // "a hundred and twenty" has no digit form here, so its end must not get one either.
                if (around is
                    { BeforePreviousIsNumber: false, Previous: "and", BeforePrevious: "hundred" or "thousand" or "million" })
                {
                    return true;
                }

                // "the two of us"
                return around is { Previous: "the", Next: "of", AfterNext: "us" or "you" or "them" };

            case "de":
                // "die Elf", "mehrere Hundert", "die Million"
                if (around.IsCapitalizedInsideSentence &&
                    (around.Previous is null || !GermanLabels.Contains(around.Previous)))
                {
                    return true;
                }

                return word switch
                {
                    "tausend" => around.Next == "dank",
                    "null" => around.Next is "ahnung" or "bock" or "problemo",
                    // "gib acht", "hab acht auf dich", but not "gib acht Euro"
                    "acht" => around.Previous is "gib" or "gebt" or "gab" or "geben" or "hab" or "habt" &&
                              around.Next is null or "auf" or "dass",
                    _ => false
                };

            case "fr":
                return word switch
                {
                    // "les deux" also means "both".
                    "deux" => around.Previous == "les",
                    "mille" => around.Next is "mercis" or "excuses",
                    // "neuf" also means "new".
                    "neuf" => !IsNumber(around.PreviousAcrossComma) && !IsNumber(around.NextAcrossComma) &&
                              (around.Next is null || FrenchWordsAfterNew.Contains(around.Next)),
                    _ => false
                };

            case "es":
                return word switch
                {
                    // "los dos" also means "both", "a las dos" is a time.
                    "dos" => around.Previous == "los" || (around.Previous == "las" && around.BeforePrevious != "a"),
                    "mil" => around.Next == "gracias",
                    _ => false
                };

            default:
                return false;
        }

        bool IsNumber(string? candidate) => candidate is not null && valueOf(candidate) is not null;
    }

    /// <summary>
    /// Ordinary words of a language that a parser of another language reads as a number, such as English "once"
    /// (Spanish 11). They matter when a text is tried in several languages.
    /// </summary>
    public static IReadOnlyList<string> OrdinaryWords(string language) =>
        OrdinaryWordsByLanguage.TryGetValue(language, out var words) ? words : [];

    private static bool IsGermanLink(string? word) => word is "bis" or "zu" or "und" or "plus" or "minus" or "mal";

    private static bool IsOperator(string? word) => word is "plus" or "minus" or "times";

    private static bool IsOneOr(string? one, string? link, string language) => language switch
    {
        "en" => link == "or" && one == "one",
        "de" => link == "oder" && one is "ein" or "eine" or "einen" or "einem" or "einer" or "eins",
        "fr" => link == "ou" && one is "un" or "une",
        "es" => link == "o" && one is "un" or "uno" or "una",
        _ => false
    };

    private static readonly Dictionary<string, string[]> OrdinaryWordsByLanguage = new(StringComparer.Ordinal)
    {
        ["en"] = ["once", "elf", "cent", "mille", "mil", "million", "seize", "sept", "null", "dos", "tres"],
        ["de"] = ["cent", "mille", "once", "mil", "dos"],
        ["fr"] = ["once", "mil", "dos", "tres", "très", "nul", "elf"],
        ["es"] = ["ten", "once"]
    };

    private static readonly HashSet<string> WordsBeforePronounOne = new(StringComparer.Ordinal)
    {
        "no", "any", "every", "each", "some", "which", "whichever", "what", "another", "other",
        "this", "that", "these", "those", "the", "a", "an", "my", "your", "his", "her", "its", "our", "their",
        "last", "next", "only", "first", "second", "third", "same", "right", "wrong", "new", "old",
        "big", "small", "good", "bad", "best", "better", "loved", "not", "or"
    };

    private static readonly HashSet<string> VerbsAfterPronounOne = new(StringComparer.Ordinal)
    {
        "can", "cannot", "could", "should", "would", "will", "may", "might", "must", "needs", "wants", "gets",
        "expects", "uses", "sees"
    };

    private static readonly HashSet<string> EnglishLabels = new(StringComparer.Ordinal)
    {
        "chapter", "page", "number", "step", "part", "section", "volume", "phase", "episode", "season", "level",
        "version", "question", "option", "item", "figure", "table", "slide", "lesson", "round", "line", "room",
        "gate", "grade", "stage", "unit", "exercise", "paragraph", "article", "appendix", "act", "scene",
        "channel", "track", "type"
    };

    private static readonly HashSet<string> EnglishUnits = new(StringComparer.Ordinal)
    {
        "percent", "dollar", "euro", "cent", "billion", "trillion", "degree",
        "kilometer", "kilometre", "meter", "metre", "centimeter", "centimetre", "millimeter", "millimetre",
        "kilogram", "gram", "liter", "litre", "megabyte", "gigabyte", "terabyte",
        // "one o'clock", "one pm"
        "o", "pm"
    };

    private static readonly HashSet<string> WordsBeforeAmount = new(StringComparer.Ordinal)
    {
        "price", "prices", "priced", "cost", "costs", "sell", "sells", "sold", "selling", "buy", "bought", "buying",
        "trade", "trades", "traded", "trading", "valued", "listed", "look", "looks", "looking", "looked",
        "fares", "fees", "rates",
        "up", "down", "off", "over", "under", "increase", "increased", "increases", "rise", "rises", "rose", "grew",
        "fell", "falls", "drop", "dropped", "drops", "raise", "raised", "reduced", "lowered", "went", "goes",
        "jumped", "range", "ranges", "ranging", "anywhere", "multiplied", "divided", "weight", "weighed", "capped"
    };

    private static readonly HashSet<string> WordsAfterClockTimeOrYear = new(StringComparer.Ordinal)
    {
        "and", "or", "but", "to", "until", "till", "on", "in", "at", "by", "with", "without", "because", "so", "if",
        "when", "while", "where", "which", "who", "that", "then", "before", "after", "since", "as", "instead", "please",
        "i", "we", "you", "he", "she", "it", "they", "there", "the", "this", "my", "our", "your", "his", "her", "their",
        "is", "was", "are", "were", "will", "would", "can", "could", "should", "had", "has", "have", "not", "just",
        "today", "tomorrow", "tonight", "yesterday", "every", "sharp",
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"
    };

    private static readonly HashSet<string> WordsAfterGermanClockTime = new(StringComparer.Ordinal)
    {
        "und", "oder", "aber", "bis", "am", "an", "ab", "auf", "in", "im", "bei", "beim", "mit", "zu", "zum", "zur",
        "vor", "nach", "von", "vom", "los", "statt", "da", "dann", "wenn", "weil", "dass", "sondern", "als",
        "ich", "du", "er", "sie", "es", "wir", "ihr", "man", "der", "die", "das", "den", "dem",
        "fur", "gegen", "ohne", "durch", "um", "wegen", "trotz", "seit", "wahrend", "bevor", "nachdem", "sobald", "falls",
        "ob", "obwohl", "denn", "doch", "also", "damit", "hier", "dort", "schon", "wieder", "immer", "wo", "was", "wer",
        "ein", "eine", "einen", "einem", "einer", "kein", "keine", "keinen", "jeden", "jede", "jedes",
        "mein", "meine", "meinen", "dein", "deine", "deinen", "seine", "seinen", "unser", "unsere", "unseren",
        "mich", "mir", "dich", "dir", "uns", "euch", "sich", "ihn", "ihm", "ihnen", "alle", "alles",
        "wurde", "wurden", "hatte", "hatten", "konnte", "konnten", "wollte", "wollten", "sollte", "sollten",
        "musste", "mussten", "darf", "durfen", "will", "wollen", "gab", "ging", "gingen", "gehen", "kam", "kamen",
        "kommen", "fing", "fangen", "begann", "beginnen", "fuhr", "fuhren", "fahren", "starten", "startete", "endete",
        "fiel", "klingelte", "stand", "stehen", "rief", "traf", "trafen",
        "ist", "war", "sind", "waren", "wird", "werden", "hat", "habe", "haben", "kann", "konnen", "muss", "mussen",
        "soll", "sollen", "geht", "kommt", "beginnt", "startet", "fahrt", "treffen", "sein", "nicht", "noch",
        "heute", "morgen", "ubermorgen", "gestern", "morgens", "vormittags", "mittags", "nachmittags", "abends",
        "nachts", "fruh", "montags", "dienstags", "mittwochs", "donnerstags", "freitags", "samstags", "sonntags"
    };

    // Units and the adverbs of "dreißig gut gelaunte Gäste".
    private static readonly HashSet<string> WordsInCountsEndingInT = new(StringComparer.Ordinal)
    {
        "prozent", "watt", "kilowatt", "megawatt", "gigawatt", "volt", "kilovolt", "cent", "punkt", "blatt",
        "bit", "kilobit", "megabit", "gigabit",
        "gut", "leicht", "schlecht", "schlicht", "echt", "recht", "fast", "meist", "weit", "direkt", "absolut",
        "komplett", "hochst", "ausserst", "bekannt", "insgesamt", "privat", "selbst"
    };

    private static readonly HashSet<string> DaysOfMonth = new(StringComparer.Ordinal)
    {
        "first", "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth", "eleventh",
        "twelfth", "thirteenth", "fourteenth", "fifteenth", "sixteenth", "seventeenth", "eighteenth", "nineteenth",
        "twentieth", "thirtieth", "twenty", "thirty"
    };

    private static readonly HashSet<string> WordsBeforeRange = new(StringComparer.Ordinal)
    {
        "from", "of", "about", "around", "in", "within", "takes", "take"
    };

    private static readonly HashSet<string> GermanLabels = new(StringComparer.Ordinal)
    {
        "kapitel", "seite", "nummer", "schritt", "teil", "version", "abschnitt", "punkt", "stufe", "phase",
        "folge", "staffel", "band", "option", "frage", "tabelle", "abbildung", "folie", "lektion", "runde",
        "zeile", "raum", "zimmer", "gleis", "level", "typ", "klasse", "aufgabe", "ubung", "paragraph", "artikel",
        "anhang", "akt", "szene", "kanal", "formel", "platz", "liga", "tor", "ziffer"
    };

    private static readonly HashSet<string> Scales = new(StringComparer.Ordinal)
    {
        "hundred", "thousand", "million", "billion", "trillion",
        "hundert", "tausend", "millionen", "milliarde", "milliarden", "billionen",
        "cent", "cents", "mille", "millions", "milliard", "milliards", "billions",
        "cien", "ciento", "cientos", "mil", "millon", "millones", "billon", "billones"
    };

    private static readonly HashSet<string> EnglishMonths = new(StringComparer.Ordinal)
    {
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october",
        "november", "december"
    };

    private static readonly HashSet<string> WordsAfterOrdinalSecond = new(StringComparer.Ordinal)
    {
        "of", "birthday", "anniversary", "century", "floor", "street", "avenue", "president", "amendment",
        "place", "edition", "annual", "congress", "chapter", "element", "row", "day", "week", "psalm",
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october",
        "november", "december"
    };

    private static readonly HashSet<string> EnglishFractionsAndDecades = new(StringComparer.Ordinal)
    {
        "thirds", "quarters", "fourths", "fifths", "sixths", "sevenths", "eighths", "ninths", "tenths",
        "hundredths", "thousandths",
        "twenties", "thirties", "forties", "fifties", "sixties", "seventies", "eighties", "nineties"
    };

    private static readonly HashSet<string> FrenchWordsAfterNew = new(StringComparer.Ordinal)
    {
        "et", "ou", "de", "a", "pour", "est", "qui", "que", "dans", "avec", "mais", "sur", "en", "chez", "au",
        "par", "sans"
    };
}
