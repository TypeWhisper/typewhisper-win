using PortableMigration.Tests;
using TypeWhisper.Plugin.Gladia;
using Xunit;

public sealed class GladiaConnectionTests
{
    [Fact]
    public Task PrepareConnection_OpensOnlyTheServerOfTheTranscription() =>
        ConnectionWarmupCheck.RunAsync(http => new GladiaPlugin(http), (plugin, key) => plugin.SetApiKeyAsync(key), "https://api.gladia.io/");
}
