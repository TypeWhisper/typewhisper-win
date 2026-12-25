using PortableMigration.Tests;
using TypeWhisper.Plugin.Soniox;
using Xunit;

public sealed class SonioxConnectionTests
{
    [Fact]
    public Task PrepareConnection_OpensOnlyTheServerOfTheTranscription() =>
        ConnectionWarmupCheck.RunAsync(http => new SonioxPlugin(http), (plugin, key) => plugin.SetApiKeyAsync(key), "https://api.soniox.com/");
}
