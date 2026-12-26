using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class PluginTextsTests
{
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
        var undescribed = Directory.EnumerateFiles(PluginFolder(), "manifest.json", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .Select(file => System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement)
            .Where(manifest => !(manifest.TryGetProperty("isInternalDependency", out var inner) && inner.GetBoolean()))
            .Select(manifest => manifest.GetProperty("id").GetString()!)
            .Where(id => PluginTexts.Description(id, Own) == Own).ToArray();
        Assert.Empty(undescribed);
    }
}
