using TypeWhisper.PluginSDK.Models;

// A dictation opens its provider's connection while the user speaks, beside the queue that serializes other plugin calls.
public sealed partial class PortablePluginRuntimeRegistryTests
{
    [Fact]
    public async Task PrepareConnection_RunsWhileTheSharedQueueIsHeld_AndATranscriptionDoesNotWaitForIt()
    {
        await using var registry = Registry(await Store());
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        Host(Id).SetSetting("HoldConnection", true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = registry.UseConfigurationAsync(Id, async (_, _) => { await release.Task; return true; });
        while (!registry.IsBusy) await Task.Delay(10);

        using var cancel = new CancellationTokenSource();
        var preparing = registry.PrepareTranscriptionConnectionAsync(Id, cancel.Token);
        // A held queue would also block the registry's disposal after a failed wait.
        try { await Host(Id).Started.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        finally { release.SetResult(); }
        Assert.True(await holding);

        // The connection still opens; the transcription goes ahead on its own.
        var result = await registry.UseTranscriptionAsync(Id, (engine, ct) => engine.TranscribeAsync([], "en", false, null, ct))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("transcribed", result.Text);
        Assert.False(preparing.IsCompleted);
        await cancel.CancelAsync();
        await preparing.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Disable_CancelsAConnectionBeingPrepared_AndReleasesThePackageAfterItReturned()
    {
        await using var registry = Registry(await Store());
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        Host(Id).SetSetting("HoldConnection", true);
        var preparing = registry.PrepareTranscriptionConnectionAsync(Id);
        await Host(Id).Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Null(await registry.SetEnabledAsync(Id, false).WaitAsync(TimeSpan.FromSeconds(5)));

        await preparing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Host(Id).GetSetting<int>("disposalsWhenConnectionEnded"));
        Assert.Equal(1, Host(Id).GetSetting<int>("disposals"));
    }

    [Fact]
    public async Task PrepareConnection_IgnoresFailuresAndProvidersThatAreNotThere()
    {
        await using var registry = Registry(await Store());
        await registry.PrepareTranscriptionConnectionAsync(Id);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        await registry.PrepareTranscriptionConnectionAsync("test.typewhisper.unknown");
        Assert.Equal(0, Host(Id).GetSetting<int>("connections"));

        Host(Id).SetSetting("ConnectionThrows", true);
        await registry.PrepareTranscriptionConnectionAsync(Id);

        Assert.Equal(1, Host(Id).GetSetting<int>("connections"));
        Assert.Null(Assert.Single(registry.Snapshot(), state => state.PluginId == Id).Error);
    }

    [Fact]
    public async Task PrepareConnection_ContactsNoProviderThePolicyRefuses()
    {
        var policy = Policy();
        await using var registry = PolicyRegistry(await LocalityStore("cloud"), () => policy);
        Assert.Null(await registry.SetEnabledAsync(Id, true));
        await registry.PrepareTranscriptionConnectionAsync(Id);
        Assert.Equal(1, Host(Id).GetSetting<int>("connections"));

        policy = Policy(cloudTranscription: false);
        await registry.PrepareTranscriptionConnectionAsync(Id);
        Assert.Equal(1, Host(Id).GetSetting<int>("connections"));

        // The provider is allowed, but not with the model selected in it.
        policy = Policy(transcription: new(Id, "another-model"));
        await registry.PrepareTranscriptionConnectionAsync(Id);
        Assert.Equal(1, Host(Id).GetSetting<int>("connections"));

        policy = Policy(transcription: new(Id, "transcription"));
        await registry.PrepareTranscriptionConnectionAsync(Id);
        Assert.Equal(2, Host(Id).GetSetting<int>("connections"));
    }
}
