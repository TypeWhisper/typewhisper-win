using TypeWhisper.Plugin.OpenAi;

namespace TypeWhisper.PluginSystem.Tests;

public partial class OpenAiPluginTests
{
    [Fact]
    public async Task ConnectionModeAndTextModelAreSavedTogether()
    {
        var host = new TestPluginHostServices();
        using var plugin = CreateOfflinePlugin();
        await plugin.ActivateAsync(host);
        plugin.SelectLlmModel("gpt-4o");
        host.FailSettingKey = "llmSelection";
        Assert.Throws<IOException>(() => plugin.SetAuthMode(OpenAiAuthMode.ChatGpt));
        Assert.Equal(OpenAiAuthMode.ApiKey, plugin.AuthMode);
        Assert.Equal("gpt-4o", plugin.SelectedLlmModelId);
        using var afterFailure = CreateOfflinePlugin();
        await afterFailure.ActivateAsync(host);
        Assert.Equal(OpenAiAuthMode.ApiKey, afterFailure.AuthMode);
        Assert.Equal("gpt-4o", afterFailure.SelectedLlmModelId);
        host.FailSettingKey = null;
        plugin.SetAuthMode(OpenAiAuthMode.ChatGpt);
        Assert.Contains(plugin.SupportedModels, model => model.Id == plugin.SelectedLlmModelId);
        using var afterSuccess = CreateOfflinePlugin();
        await afterSuccess.ActivateAsync(host);
        Assert.Equal(OpenAiAuthMode.ChatGpt, afterSuccess.AuthMode);
        Assert.Equal(plugin.SelectedLlmModelId, afterSuccess.SelectedLlmModelId);
    }

    [Fact]
    public async Task FailedTranscriptionSelectionKeepsThePreviousModel()
    {
        var host = new TestPluginHostServices();
        using var plugin = CreateOfflinePlugin();
        await plugin.ActivateAsync(host);
        plugin.SelectModel("whisper-1");
        host.FailSettingKey = "selectedModel";
        var other = plugin.TranscriptionModels.First(model => model.Id != "whisper-1").Id;
        Assert.Throws<IOException>(() => plugin.SelectModel(other));
        Assert.Equal("whisper-1", plugin.SelectedModelId);
        using var reloaded = CreateOfflinePlugin();
        await reloaded.ActivateAsync(host);
        Assert.Equal("whisper-1", reloaded.SelectedModelId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatGptModeRefreshesApiTranscriptionModelsIndependently(bool apiUnavailable)
    {
        using var openAi = new FakeOpenAi();
        // The same address answers with the account's models or with the plan's, depending on who asks.
        openAi.Answer = request => Reply(request.Authorization != "Bearer api-key" ? null
            : apiUnavailable ? new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable)
            : JsonResponse("""{"data":[{"id":"whisper-1"}]}"""));
        var host = ChatGptHost(SignedIn());
        host.Secrets["api-key"] = "api-key";
        using var plugin = CreateChatGptPlugin(openAi);
        await plugin.ActivateAsync(host);
        var result = await plugin.ExecuteSettingsActionAsync("refresh", default);
        if (apiUnavailable) Assert.Contains("Some models could not be refreshed", result);
        else Assert.Equal("Model list refreshed.", result);
        Assert.Equal(["Bearer api-key", "Bearer access-0"], openAi.To("/v1/models").Select(request => request.Authorization));
        if (!apiUnavailable) Assert.Equal("whisper-1", Assert.Single(plugin.TranscriptionModels).Id);
        Assert.Equal(["gpt-6.2-sol", "gpt-6-luna"], plugin.SupportedModels.Select(model => model.Id));
    }
}
