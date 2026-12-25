using PortableMigration.Tests;
using TypeWhisper.Plugin.Cohere;
using Xunit;

public sealed class CohereConnectionTests
{
    [Fact]
    public Task PrepareConnection_OpensOnlyTheServerOfTheTranscription() =>
        ConnectionWarmupCheck.RunAsync(http => new CoherePlugin(http), (plugin, key) => plugin.SetApiKeyAsync(key), "https://api.cohere.com/");
}
