namespace TypeWhisper.Presentation;

/// <summary>
/// Where "Get API key" and "Get token" send the user. The address is a redirect on app.typewhisper.com, so a provider's
/// key page can move without a new version of the app or the plugin.
/// </summary>
public static class ApiKeyPages
{
    // Plugin ID to add-on slug on typewhisper.com. The slug often differs from the ID ("voxtral" there is the local Mac
    // plugin), so it is listed, never derived. Plugins without a provider page, such as OpenAI Compatible, stay out.
    private static readonly Dictionary<string, string> Slugs = new(StringComparer.Ordinal)
    {
        ["com.typewhisper.assemblyai"] = "assemblyai",
        ["com.typewhisper.cerebras"] = "cerebras",
        ["com.typewhisper.claude"] = "claude",
        ["com.typewhisper.cloudflare-asr"] = "cloudflare-asr",
        ["com.typewhisper.cohere"] = "cohere",
        ["com.typewhisper.deepgram"] = "deepgram",
        ["com.typewhisper.elevenlabs"] = "elevenlabs",
        ["com.typewhisper.fireworks"] = "fireworks",
        ["com.typewhisper.fish-audio"] = "fish-audio",
        ["com.typewhisper.gemini"] = "gemini",
        ["com.typewhisper.gladia"] = "gladia",
        ["com.typewhisper.groq"] = "groq",
        ["com.typewhisper.linear"] = "linear",
        ["com.typewhisper.meta"] = "meta",
        ["com.typewhisper.microsoft-ai"] = "microsoft-ai",
        ["com.typewhisper.openai"] = "openai",
        ["com.typewhisper.openrouter"] = "openrouter",
        ["com.typewhisper.reson8"] = "reson8",
        ["com.typewhisper.smallest-ai"] = "smallest-pulse",
        ["com.typewhisper.soniox"] = "soniox",
        ["com.typewhisper.speechify"] = "speechify",
        ["com.typewhisper.speechmatics"] = "speechmatics",
        ["com.typewhisper.voxtral"] = "mistral",
        ["com.typewhisper.xai"] = "xai-grok",
        ["com.typewhisper.zoom"] = "zoom",
    };

    // Local models: the field (text setting or model download requirement) that takes an optional Hugging Face token.
    private static readonly Dictionary<(string PluginId, string FieldId), string> TokenSlugs = new()
    {
        [("com.typewhisper.cohere-transcribe", "huggingFaceToken")] = "cohere-local",
        [("com.typewhisper.supertonic-tts", "hugging-face-token")] = "supertonic",
    };

    /// <summary>The page to open for the plugin's API key, or null when it gets no button.</summary>
    public static Uri? For(string pluginId) => Slugs.TryGetValue(pluginId, out var slug) ? Page(slug) : null;

    /// <summary>The page to open for an optional token field of the plugin, or null when it gets no button.</summary>
    public static Uri? ForToken(string pluginId, string fieldId) =>
        TokenSlugs.TryGetValue((pluginId, fieldId), out var slug) ? Page(slug) : null;

    private static Uri Page(string slug) => new("https://app.typewhisper.com/go/api-key/" + slug);
}
