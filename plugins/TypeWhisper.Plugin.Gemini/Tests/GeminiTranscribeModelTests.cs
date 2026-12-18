using TypeWhisper.Plugin.Gemini;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public sealed partial class GeminiPluginTests
{
    private const string GoogleTranscriptionModelList = """
        {"models":[
            {"name":"models/gemini-3.7-flash","supportedGenerationMethods":["generateContent"]},
            {"name":"models/gemini-3.5-transcribe","displayName":"Gemini 3.5 Transcribe","supportedGenerationMethods":["generateContent","countTokens"]},
            {"name":"models/gemini-3.5-transcribe-live","displayName":"Gemini 3.5 Transcribe Live","supportedGenerationMethods":["bidiGenerateContent"]},
            {"name":"models/gemini-transcribe-1","displayName":"Gemini Transcribe 1","supportedGenerationMethods":["generateContent","countTokens"]},
            {"name":"models/gemini-transcribe-live-1","displayName":"Gemini Transcribe Live 1","supportedGenerationMethods":["bidiGenerateContent"]}
        ]}
        """;

    [Fact]
    public async Task ModelCatalogPairsBothLiveNamingSchemesAndPrefersTranscribe1()
    {
        using var http = new HttpClient(new CapturingHandler((_, _) => JsonResponse(GoogleTranscriptionModelList)));
        using var plugin = new GeminiPlugin(http);
        await plugin.ActivateAsync(HostWithKey());

        var catalog = await plugin.FetchModelCatalogAsync();

        Assert.NotNull(catalog);
        Assert.Equal(
            [("gemini-transcribe-1", "gemini-transcribe-live-1"), ("gemini-3.5-transcribe", "gemini-3.5-transcribe-live")],
            catalog!.TranscriptionModels.Select(model => (model.Id, model.LiveModelId)).ToArray());

        Assert.True(await plugin.SetFetchedModelCatalogAsync(catalog));
        Assert.Equal("gemini-transcribe-1", plugin.SelectedModelId);
        Assert.True(plugin.SupportsStreaming);
        var recommended = Assert.Single(plugin.TranscriptionModels, model => model.IsRecommended);
        Assert.Equal("gemini-transcribe-1", recommended.Id);
        Assert.Equal("Gemini Transcribe 1", recommended.DisplayName);
    }

    [Theory]
    [InlineData("""{"models":[{"name":"models/gemini-transcribe-1"},{"name":"models/gemini-3.5-transcribe-live"}]}""")]
    [InlineData("""{"models":[{"name":"models/gemini-transcribe-1"},{"name":"models/gemini-transcribe-1-live"}]}""")]
    [InlineData("""{"models":[{"name":"models/gemini-transcribe-1"},{"name":"models/gemini-transcribe-live-2"}]}""")]
    public async Task ModelCatalogLeavesTranscribe1WithoutLiveModelWhenTheListLacksItsSibling(string json)
    {
        using var http = new HttpClient(new CapturingHandler((_, _) => JsonResponse(json)));
        using var plugin = new GeminiPlugin(http);
        await plugin.ActivateAsync(HostWithKey());

        var catalog = await plugin.FetchModelCatalogAsync();

        var model = Assert.Single(catalog!.TranscriptionModels, model => model.Id == "gemini-transcribe-1");
        Assert.Null(model.LiveModelId);
    }

    [Theory]
    [InlineData("gemini-transcribe-1", "gemini-transcribe-live-1", true)]
    [InlineData("gemini-transcribe-1", "models/GEMINI-TRANSCRIBE-LIVE-1", true)]
    [InlineData("gemini-transcribe-1", "gemini-transcribe-1-live", false)]
    [InlineData("gemini-transcribe-1", "gemini-transcribe-live-2", false)]
    [InlineData("gemini-transcribe-1", "gemini-3.5-transcribe-live", false)]
    [InlineData("gemini-3.5-transcribe", "gemini-3.5-transcribe-live", true)]
    [InlineData("gemini-3.5-transcribe", "gemini-transcribe-live-1", false)]
    public async Task CachedCatalogKeepsOnlyTheSelectedModelsOwnLiveSibling(
        string batchModel,
        string liveModel,
        bool supported)
    {
        var host = HostWithKey();
        host.SetSetting("fetchedTranscriptionModels.v1", new List<GeminiFetchedTranscriptionModel>
        {
            new(batchModel, null, liveModel),
        });
        using var plugin = CreateOfflinePlugin();

        await plugin.ActivateAsync(host);

        Assert.Equal(batchModel, plugin.SelectedModelId);
        Assert.Equal(supported, plugin.SupportsStreaming);
    }

    [Fact]
    public async Task CachedCatalogWithTranscribe1KeepsTheLiveModelAfterRestart()
    {
        var host = HostWithKey();
        using (var http = new HttpClient(new CapturingHandler((_, _) => JsonResponse(GoogleTranscriptionModelList))))
        using (var first = new GeminiPlugin(http))
        {
            await first.ActivateAsync(host);
            Assert.True(await first.SetFetchedModelCatalogAsync((await first.FetchModelCatalogAsync())!));
        }

        using var restarted = CreateOfflinePlugin();
        await restarted.ActivateAsync(host);

        Assert.Equal("gemini-transcribe-1", restarted.SelectedModelId);
        Assert.True(restarted.SupportsStreaming);
    }

    [Fact]
    public async Task CatalogSavedBy140KeepsLiveDictationUntilTheRefreshPairsTranscribe1()
    {
        var host = HostWithKey();
        host.SetSetting("fetchedTranscriptionModels.v1", new List<GeminiFetchedTranscriptionModel>
        {
            new("gemini-transcribe-1", "Gemini Transcribe 1", null),
            new("gemini-3.5-transcribe", "Gemini 3.5 Transcribe", "gemini-3.5-transcribe-live"),
        });
        host.SetSetting<DateTimeOffset?>("modelCatalogFetchedAtUtc", DateTimeOffset.UtcNow);
        using var http = new HttpClient(new CapturingHandler((_, _) => JsonResponse(GoogleTranscriptionModelList)));
        using var plugin = new GeminiPlugin(http);
        await plugin.ActivateAsync(host);

        Assert.Equal("gemini-3.5-transcribe", plugin.SelectedModelId);
        Assert.True(plugin.SupportsStreaming);

        Assert.True(await plugin.SetFetchedModelCatalogAsync((await plugin.FetchModelCatalogAsync())!));

        Assert.Equal("gemini-transcribe-1", plugin.SelectedModelId);
        Assert.True(plugin.SupportsStreaming);
    }

    [Fact]
    public async Task ExplicitlySelected35StaysSelectedWhenTranscribe1Appears()
    {
        var host = HostWithKey();
        host.SetSetting("selectedTranscriptionModel", "gemini-3.5-transcribe");
        using var http = new HttpClient(new CapturingHandler((_, _) => JsonResponse(GoogleTranscriptionModelList)));
        using var plugin = new GeminiPlugin(http);
        await plugin.ActivateAsync(host);

        Assert.True(await plugin.SetFetchedModelCatalogAsync((await plugin.FetchModelCatalogAsync())!));

        Assert.Equal("gemini-3.5-transcribe", plugin.SelectedModelId);
        Assert.True(plugin.SupportsStreaming);
        Assert.Contains(plugin.TranscriptionModels, model => model.Id == "gemini-transcribe-1");
    }

    [Fact]
    public async Task WithoutCatalogTranscribe1IsTheDefaultAnd35StaysSelectable()
    {
        using var plugin = CreateOfflinePlugin();
        await plugin.ActivateAsync(HostWithKey());

        Assert.Equal("gemini-transcribe-1", plugin.SelectedModelId);
        Assert.True(plugin.SupportsStreaming);
        Assert.Equal(
            ["gemini-transcribe-1", "gemini-3.5-transcribe"],
            plugin.TranscriptionModels.Select(model => model.Id).ToArray());

        plugin.SelectModel("gemini-3.5-transcribe");
        Assert.Equal("gemini-3.5-transcribe", plugin.SelectedModelId);
        Assert.True(plugin.SupportsStreaming);
    }

    [Theory]
    [InlineData("gemini-transcribe-1", true)]
    [InlineData("models/gemini-transcribe-1", true)]
    [InlineData("gemini-transcribe-live-1", false)]
    public void IsCompatibleTranscriptionModelId_AcceptsNumberedNames(string modelId, bool expected)
    {
        Assert.Equal(expected, GeminiPlugin.IsCompatibleTranscriptionModelId(modelId));
    }

    private static TestPluginHostServices HostWithKey()
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "gemini-key";
        return host;
    }
}
