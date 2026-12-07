using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Cohere;

/// <summary>The Cohere Transcribe models, in the order the settings and the dictation picker show them.</summary>
internal static class CohereModels
{
    internal const string Transcribe2 = "cohere-transcribe-2.0";
    internal const string Transcribe2Nano = "cohere-transcribe-2.0-nano";
    internal const string Transcribe032026 = "cohere-transcribe-03-2026";

    /// <summary>The languages of Cohere Transcribe; every model takes the same 14.</summary>
    internal static readonly IReadOnlyList<string> Languages = ["ar", "de", "el", "en", "es", "fr", "it", "ja", "ko", "nl", "pl", "pt", "vi", "zh"];

    internal static readonly IReadOnlyList<PluginModelInfo> All =
    [
        Model(Transcribe2, "Cohere Transcribe 2", recommended: true),
        Model(Transcribe2Nano, "Cohere Transcribe 2 Nano"),
        Model(Transcribe032026, "Cohere Transcribe 03-2026"),
    ];

    /// <summary>
    /// The saved model, or Cohere Transcribe 2 when nothing or an unknown ID is saved, so existing installations that never
    /// chose a model move to Transcribe 2.
    /// </summary>
    internal static string Resolve(string? id) => All.Any(model => model.Id == id) ? id! : Transcribe2;

    internal static bool IsKnown(string? id) => All.Any(model => model.Id == id);

    /// <summary>
    /// Transcribe 2 and 2 Nano take <c>language=auto</c> and detect the language. Cohere Transcribe 03-2026 needs an
    /// explicit language.
    /// </summary>
    internal static bool DetectsLanguage(string id) => id != Transcribe032026;

    /// <summary>
    /// Transcribe 2 and 2 Nano return word times with <c>response_format=verbose_json</c>. Cohere Transcribe 03-2026
    /// rejects verbose_json with HTTP 400.
    /// </summary>
    internal static bool ReportsWordTimes(string id) => id != Transcribe032026;

    /// <summary>
    /// The <c>transcript_mode</c> sent with every request: <c>clean</c> for Transcribe 2 and 2 Nano, which drops fillers
    /// such as "um" and repetitions. Cohere Transcribe 03-2026 rejects it with HTTP 422, so it gets none and keeps the API
    /// default <c>verbatim</c>. Fixed per model; there is no setting.
    /// </summary>
    internal static string? TranscriptMode(string id) => id != Transcribe032026 ? "clean" : null;

    private static PluginModelInfo Model(string id, string name, bool recommended = false) => new(id, name)
    {
        IsRecommended = recommended, LanguageCodes = Languages, LanguageCount = Languages.Count
    };
}
