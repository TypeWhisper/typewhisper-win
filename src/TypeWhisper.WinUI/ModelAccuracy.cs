using System.Globalization;

namespace TypeWhisper.WinUI;

/// <summary>How many of 100 words a model gets wrong. Two numbers for a service that does better with a whole recording than live, or the other way round.</summary>
internal readonly record struct ModelErrors(int From, int To)
{
    internal ModelErrors(int errors) : this(errors, errors) { }
}

/// <summary>
/// How often the models are wrong, for the page that lists them. A number is only here when TypeWhisper measured the very
/// file or service that this app uses, with all of the recordings below. Any other model shows nothing.
/// </summary>
internal static class ModelAccuracy
{
    // The benchmark's recordings of everyday speech: clean, accented, noisy, whispered, with numbers and with code. German ones in the
    // suites clean, MLS, accented, noisy, whispered, hard, numbers, punctuation, code and code-switching, English ones in the same without
    // code-switching and with LibriSpeech and Common Voice. The value is the mean word error rate after normalization.
    private static readonly Dictionary<string, int> Recordings = new() { ["de"] = 265, ["en"] = 340 };

    private const string Parakeet = "com.typewhisper.sherpa-onnx", CohereLocal = "com.typewhisper.cohere-transcribe",
        Cohere = "com.typewhisper.cohere", ElevenLabs = "com.typewhisper.elevenlabs",
        Soniox = "com.typewhisper.soniox", Zoom = "com.typewhisper.zoom", FishAudio = "com.typewhisper.fish-audio",
        MicrosoftAi = "com.typewhisper.microsoft-ai", Reson8 = "com.typewhisper.reson8", Speechify = "com.typewhisper.speechify",
        Gemini = "com.typewhisper.gemini", Groq = "com.typewhisper.groq";

    private static readonly Dictionary<(string PluginId, string ModelId), (ModelErrors? German, ModelErrors? English)> Measured = new()
    {
        // Measured with this app's engine on Windows.
        [(Parakeet, "parakeet-ultra-0.6b")] = (new(9), new(6)),
        [(Parakeet, "fluid-speech-pro")] = (new(8), new(6)),
        [(Parakeet, "parakeet-tdt-0.6b")] = (new(11), new(8)),
        [(Parakeet, "canary-180m-flash")] = (new(16), new(9)),
        [(CohereLocal, "cohere-transcribe-2-q8_0")] = (new(7), new(4)),
        [(CohereLocal, "cohere-transcribe-2-q5_k")] = (new(7), new(4)),
        [(CohereLocal, "cohere-transcribe-2-nano-q8_0")] = (new(8), new(5)),
        [(CohereLocal, "cohere-transcribe-03-2026-q8_0")] = (new(8), new(6)),
        [(CohereLocal, "cohere-transcribe-03-2026-q5_0")] = (new(8), new(6)),
        // Services, the same on every computer. Two numbers where the plugin can hear a dictation live and as a whole recording.
        [(ElevenLabs, "scribe_v3")] = (new(7, 9), new(5)),
        [(ElevenLabs, "scribe_v2")] = (new(7, 9), new(5, 7)),
        [(Cohere, "cohere-transcribe-2.0")] = (new(7), new(4)),
        [(Cohere, "cohere-transcribe-2.0-nano")] = (new(8), new(5)),
        [(Cohere, "cohere-transcribe-03-2026")] = (new(8), new(5)),
        [(Soniox, "default")] = (new(8), new(7)),
        [(Zoom, "zoom-scribe-multilingual")] = (new(6), new(5, 6)),
        [(FishAudio, "transcribe-2-pro")] = (new(6, 8), new(5, 6)),
        [(MicrosoftAi, "MAI-Transcribe-2.5")] = (new(7), new(5)),
        [(MicrosoftAi, "MAI-Transcribe-2")] = (new(7), new(6)),
        [(Reson8, "rumble-2")] = (new(8), new(4, 5)),
        [(Reson8, "rumble-2-flash")] = (new(11), new(5)),
        [(Reson8, "resonant-1")] = (new(8), new(6, 7)),
        [(Groq, "whisper-large-v3-turbo")] = (new(8), new(7)),
        [(Groq, "whisper-large-v3")] = (new(8), new(6)),
        // In Smart mode, the default, which writes spoken code and numbers in its own way. That is where most of the errors come from.
        [(Gemini, "gemini-transcribe-1")] = (new(8), new(8)),
        // English only. The higher number is the formatted text, the lower one the text word for word.
        [(Speechify, "homer-1.0")] = (null, new(5, 7))
    };

    /// <summary>The language of the recordings that say something about this user, or null when there are none.</summary>
    /// <param name="spoken">The languages the user dictates in, the most important one first. Without any the model finds out by itself.</param>
    /// <param name="app">The language of the app.</param>
    internal static string? Tested(IReadOnlyList<string> spoken, string app)
    {
        var language = (spoken.Count > 0 ? spoken[0] : app).Split('-')[0].ToLowerInvariant();
        return Recordings.ContainsKey(language) ? language : null;
    }

    internal static ModelErrors? Of(string pluginId, string? modelId, string language) =>
        modelId is not null && Measured.TryGetValue((pluginId, modelId), out var errors) ? language == "de" ? errors.German : errors.English : null;

    /// <summary>The number for the page, as short as the size of a file. Empty for a model that nobody measured.</summary>
    internal static string Short(ModelErrors? errors) => errors is not { } known ? ""
        : known.From == known.To ? Loc.T("{0}% errors", known.To) : Loc.T("{0}–{1}% errors", known.From, known.To);

    /// <summary>What the number means, for the tooltip and for screen readers.</summary>
    internal static string Text(ModelErrors? errors) => errors is not { } known ? ""
        : known.From == known.To ? Loc.T("{0} errors in 100 words", known.To) : Loc.T("{0} to {1} errors in 100 words", known.From, known.To);

    /// <summary>Where the numbers come from.</summary>
    internal static string Source(string language) => language == "de"
        ? Loc.T("Errors: measured by TypeWhisper with the same {0} German recordings for every model. Fewer is better.", Recordings[language].ToString(CultureInfo.InvariantCulture))
        : Loc.T("Errors: measured by TypeWhisper with the same {0} English recordings for every model. Fewer is better.", Recordings[language].ToString(CultureInfo.InvariantCulture));
}
