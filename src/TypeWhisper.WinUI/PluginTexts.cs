using TypeWhisper.Core.Models;

namespace TypeWhisper.WinUI;

/// <summary>
/// What plugins are for, in the language of the app. The catalog and the packages describe them in English and in the
/// words of their developers.
/// </summary>
internal static class PluginTexts
{
    /// <summary>What a plugin can be for, in the order of the tabs.</summary>
    internal static readonly string[] Purposes = ["speech", "rewrite", "aloud", "speakers", "finish", "apps", "other"];

    /// <summary>What a screen reader calls the settings of a profile, or of the plugin when it has no profiles.</summary>
    internal static string SettingsOf(string? profile) => profile is null ? Loc.T("Settings") : Loc.T("Settings for “{0}”", profile);

    /// <summary>What a model still needs before it can be downloaded, such as a token, or an empty text.</summary>
    internal static string MissingFor(PluginHost.PortableDownloadableModel model) => string.Join("\n", model.Requirements
        .Where(requirement => requirement.IsRequired && !requirement.IsSatisfied).Select(requirement => Loc.T("{0} required · {1}", requirement.Title, requirement.Description)));

    /// <summary>The purpose a category of the catalog stands for.</summary>
    internal static string Purpose(string category) => category.ToLowerInvariant() switch
    {
        "transcription" => "speech",
        "llm" => "rewrite",
        "tts" => "aloud",
        "diarization" => "speakers",
        "post-processing" or "post-processor" => "finish",
        "integrations" or "action" => "apps",
        _ => "other"
    };

    internal static string PurposeName(string purpose) => purpose switch
    {
        "speech" => Loc.T("Speech recognition"),
        "rewrite" => Loc.T("Rewrite text"),
        "aloud" => Loc.T("Read aloud"),
        "speakers" => Loc.T("Tell speakers apart"),
        "finish" => Loc.T("Finish text"),
        "apps" => Loc.T("Other apps"),
        _ => Loc.T("More")
    };

    /// <summary>The purposes of a plugin as a list for the user.</summary>
    internal static string Names(IEnumerable<string> categories)
    {
        var purposes = categories.Select(Purpose).ToHashSet();
        return string.Join(", ", Purposes.Where(purposes.Contains).Select(PurposeName));
    }

    /// <summary>Where a plugin works, or nothing when that depends on how it is set up.</summary>
    internal static string Place(ContentLocality locality) => locality switch
    {
        ContentLocality.Local => Loc.T("On this PC"),
        ContentLocality.Cloud => Loc.T("In the cloud"),
        _ => ""
    };

    internal static string PlaceIcon(ContentLocality locality) => locality == ContentLocality.Cloud ? "cloud" : "desktop";

    /// <summary>The name of a plugin. One that says what the plugin does is translated, the name of a product is not.</summary>
    internal static string Name(string id, string own) => id.StartsWith(Prefix, StringComparison.Ordinal) ? Name(own) : own;

    /// <summary>The name of a plugin from the catalog of TypeWhisper.</summary>
    internal static string Name(string own) => own switch
    {
        "Authenticated Provider CLIs" => Loc.T("Authenticated Provider CLIs"),
        "File Memory" => Loc.T("File Memory"),
        "Filler Words" => Loc.T("Filler Words"),
        "Games" => Loc.T("Games"),
        "Local LLM" => Loc.T("Local LLM"),
        "NVIDIA Nemotron Diarization" => Loc.T("NVIDIA Nemotron Diarization"),
        "OpenAI Compatible" => Loc.T("OpenAI Compatible"),
        "Script Runner" => Loc.T("Script Runner"),
        _ => own.EndsWith(Local, StringComparison.Ordinal) ? Loc.T("{0} (Local)", own[..^Local.Length]) : own
    };

    private const string Local = " (Local)";

    /// <summary>What the plugin does in one sentence, or its own description when TypeWhisper does not know it.</summary>
    internal static string Description(string id, string? own) => (id.StartsWith(Prefix, StringComparison.Ordinal) ? id[Prefix.Length..] : "") switch
    {
        "cohere-transcribe" => OfflineSpeech("Cohere Transcribe"),
        "granite-speech" => OfflineSpeech("IBM Granite"),
        "qwen3-local" => OfflineSpeech("Qwen3"),
        "sherpa-onnx" => OfflineSpeech("NVIDIA Parakeet"),
        "tinyasr" => OfflineSpeech("TinyASR"),
        "voxtral-local" => OfflineSpeech("Voxtral"),
        "whisper-cpp" => OfflineSpeech("Whisper"),
        "elevenlabs" => LiveSpeech("ElevenLabs Scribe"),
        "fish-audio" => LiveSpeech("Fish Audio"),
        "gladia" => LiveSpeech("Gladia"),
        "reson8" => LiveSpeech("Reson8"),
        "speechmatics" => LiveSpeech("Speechmatics"),
        "zoom" => LiveSpeech("Zoom Scribe"),
        "cloudflare-asr" => Loc.T("Turns speech into text with {0}.", "Cloudflare"),
        "deepgram" => Loc.T("Turns speech into text with {0}.", "Deepgram Nova"),
        "microsoft-ai" => Loc.T("Turns speech into text with {0}.", "Microsoft Azure"),
        "assemblyai" => Loc.T("Turns speech into text with {0}, also live, and tells speakers apart.", "AssemblyAI"),
        "cohere" => SpeechAndText("Cohere"),
        "fireworks" => SpeechAndText("Fireworks AI"),
        "gemini" => SpeechAndText("Google Gemini"),
        "groq" => SpeechAndText("Groq"),
        "meta" => SpeechAndText("Meta"),
        "openrouter" => SpeechAndText("OpenRouter"),
        "voxtral" => SpeechAndText("Mistral"),
        "cerebras" => Loc.T("Rewrites text with {0}.", "Cerebras"),
        "claude" => Loc.T("Rewrites text with {0}.", "Claude"),
        "github-copilot" => Loc.T("Rewrites text with {0}.", "GitHub Copilot"),
        "gemma-local" => Loc.T("Rewrites text with {0}, without the internet.", "Google Gemma 3"),
        "local-llm-llamacpp" => Loc.T("Rewrites text with {0}, without the internet.", "Gemma & Qwen"),
        "openai" => Loc.T("Turns speech into text, rewrites it and reads it aloud with {0}.", "OpenAI"),
        "xai" => Loc.T("Turns speech into text, rewrites it and reads it aloud with {0}.", "Grok"),
        "smallest-ai" => Loc.T("Turns speech into text and reads text aloud with {0}.", "Smallest AI"),
        "soniox" => Loc.T("Turns speech into text and reads text aloud with {0}.", "Soniox"),
        "supertonic-tts" => Loc.T("Reads text aloud, without the internet."),
        "gigaam" => Loc.T("Turns Russian speech into text, without the internet."),
        "speechify" => Loc.T("Turns English speech into text and leaves out filler words."),
        "nemotron-diarization" => Loc.T("Finds out who spoke when in a recording."),
        "filler-words" => Loc.T("Removes filler words such as “um” and “uh”."),
        "script" => Loc.T("Changes your texts with your own scripts."),
        "authenticated-cli" => Loc.T("Rewrites text with Codex, Claude and other command line tools you are signed in to."),
        "openai-compatible" => Loc.T("Uses models on your own server, such as Ollama or LM Studio."),
        "file-memory" => Loc.T("Remembers facts and uses them in the workflows you choose."),
        "games" => Loc.T("Writes into the chat of World of Warcraft and other games."),
        "linear" => Loc.T("Creates issues in Linear from what you say."),
        "obsidian" => Loc.T("Saves what you say as notes in Obsidian."),
        "webhook" => Loc.T("Sends what you say to your own automations."),
        _ => own ?? ""
    };

    private const string Prefix = "com.typewhisper.";
    private static string OfflineSpeech(string name) => Loc.T("Turns speech into text with {0}, without the internet.", name);
    private static string LiveSpeech(string name) => Loc.T("Turns speech into text with {0}, also live.", name);
    private static string SpeechAndText(string name) => Loc.T("Turns speech into text and rewrites it with {0}.", name);
}
