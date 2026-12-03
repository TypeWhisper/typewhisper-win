using System.Text;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.FishAudio;

// Models, languages and dictionary rules follow the macOS FishAudioPlugin.swift (Fish Audio 1.0.0).

/// <summary>How dictations are transcribed.</summary>
internal static class FishAudioModes
{
    /// <summary>Dictations stream to Transcribe Stream 2, which also writes the final text. Recordings and files use Transcribe 2 Pro.</summary>
    internal const string Live = "live";
    /// <summary>Every recording goes to Transcribe 2 Pro after it stops; no live preview from Fish Audio.</summary>
    internal const string Batch = "batch";
    internal static readonly IReadOnlyList<string> All = [Live, Batch];
    internal static string Normalize(string? mode) => All.Contains(mode) ? mode! : Live;
}

internal static class FishAudioModels
{
    /// <summary>
    /// The model for recordings and files, sent in the <c>model</c> header: a missing or misspelled header silently falls
    /// back to Transcribe 1. 5.74 % WER in English and 7.64 % in German in TypeWhisper's benchmark
    /// (TypeWhisper/typewhisper-benchmark#38).
    /// </summary>
    internal const string BatchModelId = "transcribe-2-pro";
    internal const string BatchModelName = "Transcribe 2 Pro";
    /// <summary>The model for live dictation; without the header the realtime endpoint uses Transcribe Stream 1.</summary>
    internal const string StreamModelId = "transcribe-stream-2";

    /// <summary>
    /// The languages Fish Audio's speech-to-text labels (<c>language_code</c> in the realtime reference). Transcribe 2 Pro
    /// takes more, but these are the ones both models know.
    /// </summary>
    internal static readonly IReadOnlyList<string> Languages = Array.AsReadOnly(new[]
    {
        "ar", "zh", "cs", "da", "nl", "en", "fi", "fr", "de", "el", "hi", "hu", "id", "it", "ja",
        "ko", "mk", "ms", "fa", "pl", "pt", "ro", "ru", "es", "sv", "tl", "th", "tr", "vi"
    });

    /// <summary><c>de</c> for <c>de</c>, <c>de-DE</c> or <c>de_AT</c>; null for none, <c>auto</c> or a language Fish Audio does not list.</summary>
    internal static string? LanguageCode(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        var code = language.Trim().Split('-', '_')[0].ToLowerInvariant();
        return Languages.Contains(code) ? code : null;
    }

    /// <summary>The codes Fish Audio knows from <paramref name="hints"/>, in order and without repeats; empty means detection.</summary>
    internal static IReadOnlyList<string> LanguageCodes(IEnumerable<string?> hints)
    {
        var codes = new List<string>();
        foreach (var hint in hints)
            if (LanguageCode(hint) is { } code && !codes.Contains(code)) codes.Add(code);
        return codes;
    }
}

/// <summary>Transcribe 2 Pro's <c>keyterms</c> and Transcribe Stream 2's <c>context.terms</c>.</summary>
internal static class FishAudioKeyterms
{
    /// <summary>
    /// Transcribe 2 Pro takes up to 128 terms of up to 50 characters and 8 words. The 1,000 characters keep the list under
    /// its 1,024 tokens also for Chinese and Japanese terms.
    /// </summary>
    internal static readonly DictionaryTermsBudget Budget = new(MaxTerms: 128, MaxCharsPerTerm: 50, MaxWordsPerTerm: 8, MaxTotalChars: 1_000);
    /// <summary>A live session takes up to 100 <c>context.terms</c> of up to 32 characters.</summary>
    internal const int MaximumStreamTermCount = 100;
    internal const int MaximumStreamTermLength = 32;

    private static readonly char[] ForbiddenCharacters = [',', '\\', '<', '>', '[', ']', '{', '}'];
    private static readonly string[] ReservedPrefixes = ["style:", "format:", "verbatim:", "tags:", "language hint:", "glossary:"];

    /// <summary>
    /// The dictionary terms in <paramref name="prompt"/> that Transcribe 2 Pro takes, within its limits. Fish Audio refuses
    /// the whole request for one bad term, so terms it would refuse are left out: commas, <c>\ &lt; &gt; [ ] { }</c>,
    /// control characters, reserved prefixes, and repeats that differ only in case or width.
    /// </summary>
    internal static IReadOnlyList<string> Terms(string? prompt)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var accepted = PluginDictionaryTerms.ParsePrompt(prompt, [',', ';', '\n', '\r']).Where(term =>
            term.IndexOfAny(ForbiddenCharacters) < 0
            && !term.Any(char.IsControl)
            && !ReservedPrefixes.Any(prefix => term.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            && seen.Add(term.Normalize(NormalizationForm.FormKC).ToUpperInvariant()));
        return PluginDictionaryTerms.Clip(accepted, Budget);
    }

    /// <summary>Whether a live session takes all <paramref name="terms"/>: at most 100, each of up to 32 characters.</summary>
    internal static bool FitLiveSession(IReadOnlyList<string> terms) =>
        terms.Count <= MaximumStreamTermCount && terms.All(term => term.Length <= MaximumStreamTermLength);
}

/// <summary>The settings of one Transcribe Stream 2 session.</summary>
/// <param name="LanguageHints"><c>language_hints</c>; empty when the model detects the language.</param>
/// <param name="Terms"><c>context.terms</c>.</param>
internal sealed record FishAudioStreamRequest(IReadOnlyList<string> LanguageHints, IReadOnlyList<string> Terms)
{
    /// <summary>The single hint, which is then the transcript's language when Fish Audio reports none.</summary>
    internal string? PinnedLanguage => LanguageHints.Count == 1 ? LanguageHints[0] : null;

    /// <summary>
    /// The <c>config</c> message: push-to-talk dictation with manual turn detection (the turn ends when the audio does),
    /// live drafts, and plain text without speaker markers or sound cues.
    /// </summary>
    internal Dictionary<string, object?> Config()
    {
        var config = new Dictionary<string, object?>
        {
            ["type"] = "config",
            ["audio"] = new Dictionary<string, object?> { ["format"] = "pcm_s16le", ["sample_rate"] = 16_000, ["channels"] = 1 },
            ["turn_detection"] = new Dictionary<string, object?> { ["mode"] = "manual" },
            ["results"] = new Dictionary<string, object?> { ["drafts"] = true, ["diarize"] = false, ["tag_audio_events"] = false }
        };
        if (LanguageHints.Count > 0) config["language_hints"] = LanguageHints.ToArray();
        if (Terms.Count > 0) config["context"] = new Dictionary<string, object?> { ["terms"] = Terms.ToArray() };
        return config;
    }

    /// <summary>The same session without dictionary terms, after Fish Audio refused the settings with them.</summary>
    internal FishAudioStreamRequest WithoutTerms() => this with { Terms = [] };
}
