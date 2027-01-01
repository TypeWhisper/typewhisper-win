using TypeWhisper.Core;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

[Collection(ModelDownloadRequirementLanguageCollection.Name)]
public sealed class PluginTextsTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public PluginTextsTests() => Loc.Use("en");
    public void Dispose() => Loc.Use(_language);

    private const string Own = "Words of the developer";

    private static string PluginFolder([System.Runtime.CompilerServices.CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "plugins"));

    [Theory]
    [InlineData("transcription", "speech")]
    [InlineData("LLM", "rewrite")]
    [InlineData("tts", "aloud")]
    [InlineData("post-processor", "finish")]
    [InlineData("post-processing", "finish")]
    [InlineData("action", "apps")]
    [InlineData("integrations", "apps")]
    [InlineData("something new", "other")]
    public void EveryCategoryHasAPurpose(string category, string purpose)
    {
        Assert.Equal(purpose, PluginTexts.Purpose(category));
        Assert.Contains(purpose, PluginTexts.Purposes);
    }

    [Fact]
    public void PurposesAreNamedOnceAndInTheOrderOfTheTabs() =>
        Assert.Equal("Speech recognition, Rewrite text, Other apps", PluginTexts.Names(["action", "llm", "integrations", "transcription"]));

    [Fact]
    public void KnownPluginsAreDescribedForUsersAndOthersKeepTheirOwnWords()
    {
        Assert.Equal("Rewrites text with Claude.", PluginTexts.Description("com.typewhisper.claude", Own));
        Assert.Equal(Own, PluginTexts.Description("com.example.claude", Own));
        Assert.Equal("", PluginTexts.Description("com.typewhisper.unknown", null));
    }

    // A plugin that TypeWhisper itself publishes and forgets here would be described in English in every language.
    [Fact]
    public void PluginsOfThisRepositoryAreDescribedInTheLanguageOfTheApp()
    {
        Assert.All(Manifests(), plugin => Assert.NotEqual(Own, PluginTexts.Description(plugin.Id, Own)));
    }

    private static (string Id, string Name)[] Manifests() => [.. Directory.EnumerateFiles(PluginFolder(), "manifest.json", SearchOption.AllDirectories)
        .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
        .Select(file => System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement)
        .Where(manifest => !(manifest.TryGetProperty("isInternalDependency", out var inner) && inner.GetBoolean()))
        .Select(manifest => (manifest.GetProperty("id").GetString()!, manifest.GetProperty("name").GetString()!))];

    // Names of products and services stay as they are. A new plugin is either one of them or needs a translated name.
    private static readonly string[] Products =
    [
        "AssemblyAI", "Cerebras", "Claude", "Cloudflare Workers AI", "Cohere", "Deepgram", "ElevenLabs", "Fireworks AI", "Fish Audio",
        "GigaAM", "GitHub Copilot", "Gladia", "Google Gemini", "Groq", "Linear", "Meta", "Microsoft AI", "Mistral", "NVIDIA Parakeet",
        "Obsidian", "OpenAI / ChatGPT", "OpenRouter", "Reson8", "Smallest AI", "Soniox", "Speechify", "Speechmatics", "Supertonic TTS",
        "TinyASR", "Webhook", "xAI / Grok", "Zoom Scribe"
    ];

    [Theory]
    [InlineData("de"), InlineData("ja"), InlineData("ru"), InlineData("zh-Hans")]
    public void PluginsNamedAfterWhatTheyDoAreNamedInTheLanguageOfTheApp(string language)
    {
        Loc.Use(language);
        Assert.Equal(Products, Manifests().Where(plugin => PluginTexts.Name(plugin.Id, plugin.Name) == plugin.Name).Select(plugin => plugin.Name).Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void InEnglishEveryPluginKeepsItsName() =>
        Assert.All(Manifests(), plugin => Assert.Equal(plugin.Name, PluginTexts.Name(plugin.Id, plugin.Name)));

    [Fact]
    public void ThePlaceInANameIsTranslatedAndTheProductIsNot()
    {
        Loc.Use("de");
        Assert.Equal("Füllwörter", PluginTexts.Name("com.typewhisper.filler-words", "Filler Words"));
        Assert.Equal("Whisper (lokal)", PluginTexts.Name("com.typewhisper.whisper-cpp", "Whisper (Local)"));
        // Somebody else's plugin keeps the name its developer gave it.
        Assert.Equal("Games", PluginTexts.Name("com.example.games", "Games"));
    }

    [Theory]
    [InlineData("füllw", true), InlineData("filler", true), InlineData("ähm", true), InlineData("groq", false)]
    public void ASearchFindsBothNames(string query, bool found) =>
        Assert.Equal(found, new Plugin("com.typewhisper.filler-words", "Füllwörter", "Entfernt Füllwörter wie „ähm“ und „äh“.", "plugin", "", "", "1.0.0", "1.0.0") { OwnName = "Filler Words" }.Matches(query));

    [Fact]
    public void TheSettingsOfAPluginWithoutProfilesAreNamedOnce()
    {
        Loc.Use("de");
        Assert.Equal("Einstellungen", PluginTexts.SettingsOf(null));
        Assert.Equal("Einstellungen für „Arbeit“", PluginTexts.SettingsOf("Arbeit"));
    }

    [Fact]
    public void AMissingTokenIsNamedUntilItIsSaved()
    {
        Loc.Use("de");
        PluginModelDownloadRequirement Token(bool required, bool saved) => new("en", "English", "token", PluginModelDownloadRequirementKind.Credential, "Zugriffstoken", "Dieses Paket verlangt ein Token.", required, saved);
        PortableDownloadableModel Model(params PluginModelDownloadRequirement[] requirements) => new("plugin", "plugin", "1.0.0", 1, Guid.Empty, "en", "English", null, true, false, requirements);
        Assert.Equal("Zugriffstoken erforderlich · Dieses Paket verlangt ein Token.", PluginTexts.MissingFor(Model(Token(required: true, saved: false))));
        Assert.Equal("", PluginTexts.MissingFor(Model(Token(required: true, saved: true), Token(required: false, saved: false))));
        Assert.Equal("", PluginTexts.MissingFor(Model()));
    }
}
