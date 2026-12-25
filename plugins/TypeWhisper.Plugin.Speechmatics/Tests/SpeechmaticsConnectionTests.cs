using PortableMigration.Tests;
using TypeWhisper.Plugin.Speechmatics;
using Xunit;

public sealed class SpeechmaticsConnectionTests
{
    [Theory]
    [InlineData("eu", "https://eu1.asr.api.speechmatics.com/")]
    [InlineData("us", "https://us1.asr.api.speechmatics.com/")]
    public Task PrepareConnection_OpensOnlyTheServerOfTheTranscription(string region, string server) =>
        ConnectionWarmupCheck.RunAsync(http => new SpeechmaticsPlugin(http), (plugin, key) => plugin.SetApiKeyAsync(key), server,
            plugin => plugin.SaveTextSettingAsync("region", region, default));
}
