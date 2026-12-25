using PortableMigration.Tests;
using TypeWhisper.Plugin.ElevenLabs;
using Xunit;

public sealed class ElevenLabsConnectionTests
{
    [Fact]
    public Task PrepareConnection_OpensOnlyTheServerOfTheTranscription() =>
        ConnectionWarmupCheck.RunAsync(http => new ElevenLabsPlugin(http), (plugin, key) => plugin.SetApiKeyAsync(key), "https://api.elevenlabs.io/");
}
