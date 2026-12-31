using TypeWhisper.PluginHost;
using TypeWhisper.WinUI;
using Xunit;

public sealed class SpokenLanguageSelectionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("typewhisper-languages-").FullName;
    private readonly VocabularyHostServices _settings;
    public SpokenLanguageSelectionTests() => _settings = new(_root);
    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    // Every selected language the engine lists, in the user's order and the engine's spelling.
    [InlineData("fr,de,en", "en,de,fr", true, "auto", "fr,de,en")]
    [InlineData("fr,xx,EN", "en,de,fr", true, "auto", "fr,en")]
    [InlineData("fr,de,en", "", true, "auto", "fr,de,en")]
    // One language is asked for directly, also when only one of several is supported.
    [InlineData("de", "en,de", true, "de", "")]
    [InlineData("xx,de", "en,de", true, "de", "")]
    // An engine that accepts one language gets the first it supports.
    [InlineData("fr,de,en", "en,de", false, "de", "")]
    // A regional language is asked for as listed, otherwise without the region, and only once.
    [InlineData("pt-BR", "pt,pt-BR", true, "pt-BR", "")]
    [InlineData("en-US", "de,en", false, "en", "")]
    [InlineData("en-US,de,en-GB", "de,en", true, "auto", "en,de")]
    [InlineData("zh-Hant", "zh-Hans,en", true, "auto", "")]
    // Nothing usable is automatic detection, also for an engine that takes no language at all.
    [InlineData("", "en,de", true, "auto", "")]
    [InlineData("xx", "en,de", false, "auto", "")]
    [InlineData("de,en", "", false, "auto", "")]
    public void ResolvesWhatTheEngineGets(string selected, string supported, bool acceptsHints, string language, string hints)
    {
        var request = SpokenLanguageSelection.Resolve(Codes(selected), Codes(supported), acceptsHints);
        Assert.Equal(language, request.Language);
        Assert.Equal(Codes(hints), request.Hints);
    }

    [Theory]
    [InlineData("", "auto")]
    [InlineData("de", "de")]
    // Earlier versions read only this setting and then detect the language.
    [InlineData("de,en,fr", "auto")]
    public void KeepsTheSelectionAndTheSettingOfEarlierVersions(string selected, string earlier)
    {
        SpokenLanguageSelection.Save(_settings, ["es", "it"]);
        SpokenLanguageSelection.Save(_settings, Codes(selected));
        Assert.Equal(Codes(selected), SpokenLanguageSelection.Read(new VocabularyHostServices(_root), ["pl"]));
        Assert.Equal(earlier, _settings.GetSetting<string>("Language"));
    }

    [Fact]
    public void EarlierPreferredLanguagesApplyUntilASelectionIsSaved()
    {
        Assert.Equal(["de", "en"], SpokenLanguageSelection.Read(_settings, ["de", "en"]));
        _settings.SetSetting("Language", "auto");
        Assert.Equal(["de", "en"], SpokenLanguageSelection.Read(_settings, ["de", "en"]));
        _settings.SetSetting("Language", "fr");
        Assert.False(SpokenLanguageSelection.IsSaved(new VocabularyHostServices(_root + "-new")));
        Assert.Equal(["fr"], SpokenLanguageSelection.Read(_settings, ["de", "en"]));
        Assert.True(SpokenLanguageSelection.IsSaved(_settings));
        SpokenLanguageSelection.Save(_settings, []);
        Assert.Empty(SpokenLanguageSelection.Read(_settings, ["de", "en"]));
        Assert.True(SpokenLanguageSelection.IsSaved(_settings));
    }

    [Fact]
    public void ToggleAddsAtTheEndAndRemovesWithoutChangingTheOrder()
    {
        Assert.Equal(["de", "en", "fr"], SpokenLanguageSelection.Toggle(["de", "en"], "fr"));
        Assert.Equal(["de", "fr"], SpokenLanguageSelection.Toggle(["de", "en", "fr"], "EN"));
    }

    private static string[] Codes(string value) => value.Split(',', StringSplitOptions.RemoveEmptyEntries);
}
