using PortableMigration.Tests;
using TypeWhisper.Plugin.Deepgram;
using Xunit;

public sealed class DeepgramConnectionTests
{
    [Fact]
    public Task PrepareConnection_OpensOnlyTheServerOfTheTranscription() =>
        ConnectionWarmupCheck.RunAsync(http => new DeepgramPlugin(http), (plugin, key) => plugin.SetApiKeyAsync(key), "https://api.deepgram.com/");
}
