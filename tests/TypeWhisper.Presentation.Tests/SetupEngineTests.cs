using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class SetupEngineTests
{
    [Theory]
    [InlineData("auto", "com.typewhisper.sherpa-onnx")]
    [InlineData("de", "com.typewhisper.sherpa-onnx")]
    [InlineData("en", "com.typewhisper.sherpa-onnx")]
    [InlineData("ja", "com.typewhisper.qwen3-local")]
    [InlineData("zh", "com.typewhisper.qwen3-local")]
    [InlineData("tr", "com.typewhisper.qwen3-local")]
    [InlineData("he", "com.typewhisper.whisper-cpp")]
    [InlineData("xx", "com.typewhisper.whisper-cpp")]
    public void RecommendsAnEngineThatKnowsTheLanguage(string language, string pluginId) =>
        Assert.Equal(pluginId, SetupEngine.For(language).PluginId);

    [Theory]
    [InlineData("de", "auto")]
    [InlineData("en", "auto")]
    [InlineData("ja", "ja")]
    [InlineData("zh", "zh")]
    [InlineData("xx", "auto")]
    public void StartsWithTheInterfaceLanguageOnlyWhereAutomaticDetectionWouldMissIt(string interfaceLanguage, string expected) =>
        Assert.Equal(expected, SetupEngine.StartLanguage(interfaceLanguage));

    [Theory]
    [InlineData("com.typewhisper.qwen3-local", "Qwen3-ASR 0.6B")]
    [InlineData("COM.TypeWhisper.Whisper-Cpp", "Whisper Large V3 Turbo")]
    [InlineData("com.typewhisper.openai", null)]
    [InlineData("", null)]
    public void KnowsTheEngineOfAProviderThatIsNotInstalled(string providerId, string? name) =>
        Assert.Equal(name, SetupEngine.ForProvider(providerId)?.Name);

    [Fact]
    public void EveryOfferedLanguageHasAnEngineThatListsIt()
    {
        foreach (var language in SetupEngine.AllLanguages)
            Assert.Contains(language, SetupEngine.For(language).Languages);
    }

    [Theory]
    [InlineData("auto", true)]
    [InlineData("de", true)]
    [InlineData("DE", true)]
    [InlineData("ja", false)]
    [InlineData("", false)]
    public void RecognizesItsLanguagesAndDetectsThem(string language, bool expected) =>
        Assert.Equal(expected, SetupEngine.Parakeet.Recognizes(language));

    // The facts repeat what the plugins say, because setup shows them before a plugin is installed.
    [Theory]
    [InlineData("TypeWhisper.Plugin.SherpaOnnx", "SherpaOnnxPlugin.cs", 0)]
    [InlineData("TypeWhisper.Plugin.Qwen3Local", "Qwen3LocalPlugin.cs", 1)]
    [InlineData("TypeWhisper.Plugin.WhisperCpp", "WhisperCppPlugin.cs", 2)]
    public void ModelsExistInTheirPlugins(string project, string file, int index)
    {
        var plugins = Path.Combine(Root(), "plugins", project);
        var engine = SetupEngine.All[index];
        Assert.Contains($"\"{engine.PluginId}\"", File.ReadAllText(Path.Combine(plugins, "manifest.json")));
        Assert.Contains($"\"{engine.ModelId}\"", File.ReadAllText(Path.Combine(plugins, file)));
    }

    private static string Root()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "plugins")) && Directory.Exists(Path.Combine(directory.FullName, "src")))
                return directory.FullName;
        throw new DirectoryNotFoundException("The repository root was not found.");
    }
}
