using System.Net;
using TypeWhisper.Plugin.OpenAi;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public partial class OpenAiPluginTests
{
    [Theory]
    [InlineData("{")]
    [InlineData("null")]
    [InlineData("{}")]
    public async Task DamagedChatGptSignInKeepsApiUsable(string json)
    {
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "fixture-key";
        host.Secrets["chatgpt-login"] = json;
        using var plugin = CreateOfflinePlugin();
        await plugin.ActivateAsync(host);
        Assert.True(plugin.IsConfigured);
        Assert.Equal(OpenAiChatGptStatus.SignedOut, plugin.ChatGpt.Status);
        Assert.NotEmpty(plugin.TextSettings);
    }

    [Fact]
    public void ResponsesPreserveTextBlockBoundaries()
    {
        Assert.Equal("First paragraph\nSecond paragraph", OpenAiResponsesClient.ParseResponse(
            """{"output":[{"content":[{"type":"output_text","text":"First paragraph"},{"type":"output_text","text":"Second paragraph"}]}]}"""));
    }
}

