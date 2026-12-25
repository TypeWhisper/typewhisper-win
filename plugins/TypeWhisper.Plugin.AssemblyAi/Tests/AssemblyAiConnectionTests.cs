using PortableMigration.Tests;
using TypeWhisper.Plugin.AssemblyAi;
using Xunit;

public sealed class AssemblyAiConnectionTests
{
    [Theory]
    [InlineData("live", "https://sync.assemblyai.com/")]
    [InlineData("sync", "https://sync.assemblyai.com/")]
    [InlineData("dictation", "https://dictation.assemblyai.com/")]
    [InlineData("async", "https://api.assemblyai.com/")]
    public Task PrepareConnection_OpensOnlyTheServerOfTheTranscription(string mode, string server) =>
        ConnectionWarmupCheck.RunAsync(http => new AssemblyAiPlugin(http), (plugin, key) => plugin.SetApiKeyAsync(key), server,
            plugin => plugin.SaveTextSettingAsync("transcriptionMode", mode, default));
}
