namespace TypeWhisper.Presentation;

/// <summary>
/// A speech recognition that setup can install, download and start in one step. It runs on this PC and needs no
/// account. The facts are known before its plugin is installed, so setup can name the size of the download.
/// </summary>
/// <param name="PluginId">The plugin that brings the model.</param>
/// <param name="ModelId">The model setup downloads. A plugin that no longer lists it uses the one it recommends.</param>
/// <param name="Name">The name of the model.</param>
/// <param name="SizeMegabytes">The approximate size of the download.</param>
/// <param name="Languages">The languages it recognizes, as two- or three-letter codes.</param>
public sealed record SetupEngine(string PluginId, string ModelId, string Name, int SizeMegabytes, IReadOnlyList<string> Languages)
{
    /// <summary>Whether it recognizes the language, or detects one by itself for "auto".</summary>
    public bool Recognizes(string language) => language == "auto" || Languages.Contains(language, StringComparer.OrdinalIgnoreCase);

    /// <summary>Parakeet: the best choice for European languages.</summary>
    public static SetupEngine Parakeet { get; } = new("com.typewhisper.sherpa-onnx", "parakeet-ultra-0.6b", "Parakeet Ultra 0.6B", 900,
        ["bg", "hr", "cs", "da", "nl", "en", "et", "fi", "fr", "de", "el", "hu", "it", "lv", "lt", "mt", "pl", "pt", "ro", "sk", "sl", "es", "sv", "ru", "uk"]);

    /// <summary>Qwen3-ASR: Asian languages, Arabic, Turkish and more.</summary>
    public static SetupEngine Qwen { get; } = new("com.typewhisper.qwen3-local", "qwen3-asr-0.6b-int8", "Qwen3-ASR 0.6B", 880,
        ["zh", "en", "yue", "ar", "de", "fr", "es", "pt", "id", "it", "ko", "ru", "th", "vi", "ja", "tr", "hi", "ms", "nl", "sv",
            "da", "fi", "pl", "cs", "fil", "fa", "el", "hu", "mk", "ro"]);

    /// <summary>Whisper: every other language.</summary>
    public static SetupEngine Whisper { get; } = new("com.typewhisper.whisper-cpp", "large-v3-turbo-q5_0", "Whisper Large V3 Turbo", 684,
        ["en", "zh", "de", "es", "ru", "ko", "fr", "ja", "pt", "tr", "pl", "ca", "nl", "ar", "sv", "it", "id", "hi", "fi", "vi",
            "he", "uk", "el", "ms", "cs", "ro", "da", "hu", "ta", "no", "th", "ur", "hr", "bg", "lt", "mi", "ml", "cy", "sk", "te",
            "fa", "lv", "bn", "sr", "az", "sl", "kn", "et", "mk", "br", "eu", "is", "hy", "ne", "mn", "bs", "kk", "sq", "sw", "gl",
            "mr", "pa", "si", "km", "sn", "yo", "so", "af", "oc", "ka", "be", "tg", "sd", "gu", "am", "yi", "lo", "uz", "fo", "ht",
            "ps", "tk", "nn", "mt", "lb", "my", "bo", "mg", "as", "tt", "haw", "ln", "ha", "ba", "su", "la", "sa", "tl", "jw"]);

    /// <summary>All of them, in the order setup offers them.</summary>
    public static IReadOnlyList<SetupEngine> All { get; } = [Parakeet, Qwen, Whisper];

    /// <summary>Every language setup offers.</summary>
    public static IReadOnlyList<string> AllLanguages { get; } = All.SelectMany(engine => engine.Languages).Distinct().ToArray();

    /// <summary>The recommended engine for a spoken language, or for automatic detection.</summary>
    public static SetupEngine For(string language) => language == "auto" ? Parakeet
        : All.FirstOrDefault(engine => engine.Recognizes(language)) ?? Whisper;

    /// <summary>The engine whose plugin offers this provider, or null. It is known before the plugin is installed.</summary>
    public static SetupEngine? ForProvider(string providerId) => All.FirstOrDefault(engine => engine.PluginId.Equals(providerId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The spoken language setup starts with. Automatic detection covers the European languages, so only someone whose
    /// Windows or TypeWhisper is in another language starts with that language.
    /// </summary>
    public static string StartLanguage(string interfaceLanguage) => Parakeet.Languages.Contains(interfaceLanguage, StringComparer.OrdinalIgnoreCase)
        || !AllLanguages.Contains(interfaceLanguage, StringComparer.OrdinalIgnoreCase) ? "auto" : interfaceLanguage;
}
