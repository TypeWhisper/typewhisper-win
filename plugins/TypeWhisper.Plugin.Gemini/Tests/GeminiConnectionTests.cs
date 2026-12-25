using PortableMigration.Tests;
using TypeWhisper.Plugin.Gemini;
using Xunit;

public sealed class GeminiConnectionTests
{
    [Fact]
    public Task PrepareConnection_OpensOnlyTheServerOfTheTranscription() =>
        ConnectionWarmupCheck.RunAsync(http => new GeminiPlugin(http), (plugin, key) => plugin.SetApiKeyAsync(key), "https://generativelanguage.googleapis.com/");
}
