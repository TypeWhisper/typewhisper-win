using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.MicrosoftAi;

/// <summary>A MAI Transcribe model with its languages and phrase list limit.</summary>
internal sealed record MicrosoftAiModel(string Id, string Name, IReadOnlyList<string> Languages, DictionaryTermsBudget Budget);

/// <summary>The MAI Transcribe models of LLM speech, as documented on December 3, 2026.</summary>
internal static class MicrosoftAiModels
{
    private static readonly string[] Mai2Languages =
    [
        "af", "ar", "as", "az", "bg", "bn", "bs", "ca", "cs", "da", "de", "el", "en", "es", "et", "fa", "fi", "fil", "fr", "gl",
        "gu", "he", "hi", "hu", "hy", "id", "is", "it", "ja", "kk", "kn", "ko", "lt", "lv", "mk", "ml", "mr", "ms", "nb", "ne",
        "nl", "or", "pa", "pl", "pt", "ro", "ru", "sk", "sl", "sv", "sw", "ta", "te", "th", "tr", "uk", "ur", "vi", "yue", "zh"
    ];

    /// <summary>MAI-Transcribe-2.5 adds Welsh, Croatian, Javanese, Burmese and Serbian.</summary>
    private static readonly string[] Mai25Languages = [.. Mai2Languages.Concat(["cy", "hr", "jv", "my", "sr"]).Order(StringComparer.Ordinal)];

    /// <summary>
    /// MAI-Transcribe-2.5 takes phrase lists of up to 10,000 words. The plugin sends at most 500 terms within 20,000
    /// characters, as the macOS plugin does.
    /// </summary>
    internal static readonly MicrosoftAiModel Mai25 = new("MAI-Transcribe-2.5", "MAI Transcribe 2.5", Mai25Languages,
        new DictionaryTermsBudget(MaxTerms: 500, MaxTotalChars: 20_000));

    /// <summary>MAI-Transcribe-2 takes up to 200 keywords.</summary>
    internal static readonly MicrosoftAiModel Mai2 = new("MAI-Transcribe-2", "MAI Transcribe 2", Mai2Languages,
        new DictionaryTermsBudget(MaxTerms: 200, MaxTotalChars: 20_000));

    internal static readonly IReadOnlyList<MicrosoftAiModel> All = [Mai25, Mai2];
    internal static MicrosoftAiModel Default => Mai25;

    internal static MicrosoftAiModel? Find(string? id) =>
        All.FirstOrDefault(model => string.Equals(model.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The MAI language code of a dictation language such as <c>de-DE</c>, <c>pt_BR</c> or <c>zh-Hans</c>, when
    /// <paramref name="model"/> transcribes it. Null lets MAI detect the language.
    /// </summary>
    internal static string? LanguageCode(string? language, MicrosoftAiModel model)
    {
        var value = language?.Trim().Replace('_', '-').ToLowerInvariant();
        if (string.IsNullOrEmpty(value) || value == "auto") return null;
        var code = value.Split('-')[0] switch
        {
            "no" or "nn" => "nb",
            "tl" => "fil",
            "iw" => "he",
            var primary => primary
        };
        // Cantonese is its own MAI language; zh-HK and zh-Hant are written Chinese, which MAI detects.
        if (code == "zh" && value is not ("zh" or "zh-cn" or "zh-sg" or "zh-hans" or "zh-hans-cn")) return null;
        return model.Languages.Contains(code) ? code : null;
    }

    /// <summary>
    /// One language for the request when the hints name exactly one that the model transcribes; several or none let MAI
    /// detect the language, as on macOS.
    /// </summary>
    internal static string? LanguageCode(IEnumerable<string?> languageHints, MicrosoftAiModel model)
    {
        var codes = languageHints.Where(hint => !string.IsNullOrWhiteSpace(hint)).Select(hint => LanguageCode(hint, model)).Distinct().ToArray();
        return codes is [{ } single] ? single : null;
    }
}
