using System.Net;
using TypeWhisper.Plugin.Claude;
using TypeWhisper.PluginSDK;

public partial class ClaudeTests
{
    // Anthropic's answer to a key created for the whole organization instead of a workspace, as received on 2026-12-03.
    private const string UnscopedKeyBody = """{"type":"error","error":{"type":"invalid_request_error","message":"This API key is not scoped to a workspace, so this request must include the anthropic-workspace-id header with the ID of the workspace to use. Add the header, or use an API key that is scoped to a workspace…"}}""";
    private const string OtherBadRequestBody = """{"type":"error","error":{"type":"invalid_request_error","message":"max_tokens: Field required"}}""";
    private const string UnscopedKeyHint = "This API key isn't assigned to a workspace. In the Claude Console, create a key in a workspace such as Default.";

    [Theory]
    [InlineData(UnscopedKeyBody, true)]
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"Include the ANTHROPIC-WORKSPACE-ID header."}}""", true)]
    [InlineData("""{"type":"error","error":{"type":"invalid_request_error","message":"This key is Not Scoped To A Workspace."}}""", true)]
    [InlineData(OtherBadRequestBody, false)]
    [InlineData("""{"type":"error","error":{"type":"authentication_error","message":"This API key is not scoped to a workspace."}}""", false)]
    [InlineData("""{"type":"error","error":{"message":"This API key is not scoped to a workspace."}}""", false)]
    [InlineData("""{"type":"error","error":"This API key is not scoped to a workspace."}""", false)]
    [InlineData("This API key is not scoped to a workspace.", false)]
    [InlineData("", false)]
    public void UnscopedKeyErrorIsRecognizedByTypeAndMessage(string body, bool expected) =>
        Assert.Equal(expected, ClaudePlugin.IsUnscopedKeyError(body));

    [Fact]
    public async Task UnscopedKeyFailsTextProcessingWithTheWorkspaceHint()
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(UnscopedKeyBody, HttpStatusCode.BadRequest)));
        await Configure(plugin, new());
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.ProcessAsync("", "", "", default));
        Assert.Equal(UnscopedKeyHint, error.Message);
        Assert.Equal(PluginRequestFailureKind.Configuration, error.FailureKind);
        Assert.Equal(400, error.HttpStatusCode);
        Assert.False(error.IsTransient);
    }

    [Fact]
    public async Task WorkspaceHintFollowsTheAppLanguage()
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(UnscopedKeyBody, HttpStatusCode.BadRequest)));
        await Configure(plugin, new() { Localization = new TestPluginLocalization("de") });
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.ProcessAsync("", "", "", default));
        Assert.Equal("Dieser API-Schlüssel gehört zu keinem Arbeitsbereich. Erstelle in der Claude Console einen Schlüssel in einem Arbeitsbereich wie Default.",
            error.Message);
    }

    [Fact]
    public async Task OtherBadRequestKeepsTheProviderMessage()
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(OtherBadRequestBody, HttpStatusCode.BadRequest)));
        await Configure(plugin, new());
        var error = await Assert.ThrowsAsync<PluginRequestException>(() => plugin.ProcessAsync("", "", "", default));
        Assert.Equal("API error 400: max_tokens: Field required", error.Message);
        Assert.Equal(PluginRequestFailureKind.InvalidRequest, error.FailureKind);
        Assert.Equal(400, error.HttpStatusCode);
    }

    [Theory]
    [InlineData("checkConnection")]
    [InlineData("refreshModels")]
    public async Task SettingsActionsShowTheWorkspaceHintForAnUnscopedKey(string action)
    {
        var host = new TestPluginHostServices();
        using var plugin = Plugin((request, _) =>
        {
            Assert.Equal("/v1/models", request.RequestUri!.AbsolutePath);
            return Task.FromResult(Json(UnscopedKeyBody, HttpStatusCode.BadRequest));
        });
        await plugin.ActivateAsync(host);
        // The settings page shows an ArgumentException's message; other failures get a generic text.
        var error = await Assert.ThrowsAsync<ArgumentException>(() =>
            plugin.ExecuteProfileActionAsync("claude", action, Empty, "sk-ant-usr-fixture", default));
        Assert.Equal(UnscopedKeyHint, error.Message);
        Assert.Equal(0, host.SettingWrites);
        Assert.Empty(host.Secrets);
        Assert.Equal(4, plugin.SupportedModels.Count);
    }

    [Fact]
    public async Task OtherBadRequestInSettingsStaysAProviderFailure()
    {
        using var plugin = Plugin((_, _) => Task.FromResult(Json(OtherBadRequestBody, HttpStatusCode.BadRequest)));
        await plugin.ActivateAsync(new TestPluginHostServices());
        var error = await Assert.ThrowsAsync<PluginRequestException>(() =>
            plugin.ExecuteProfileActionAsync("claude", "checkConnection", Empty, "entered-key", default));
        Assert.Equal(PluginRequestFailureKind.InvalidRequest, error.FailureKind);
    }
}
