using System.Text.Json;
using TypeWhisper.Plugin.Cohere;

public sealed partial class ProviderTests
{
    private const string Marker = ProviderConnection.ModelMigrationKey;

    [Fact]
    public async Task Transcribe032026SavedByAnOlderVersionMovesToTranscribe2Once()
    {
        var host = new Host(); using var plugin = new CoherePlugin(); await plugin.ActivateAsync(host); await Configure(plugin);
        RestoreFromOlderVersion(host, new() { ["model"] = Transcribe032026, ["language"] = "de", ["llmModel"] = "command-r7b-12-2024" });
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);

        Assert.Equal(Transcribe2, plugin.SelectedModelId);
        Assert.Equal(Transcribe2, plugin.TextSettings.Single(s => s.Id == "model").Value);
        Assert.True(plugin.IsConfigured);
        Assert.Equal(new Dictionary<string, string>
        {
            ["model"] = Transcribe2, ["language"] = "de", ["llmModel"] = "command-r7b-12-2024", [Marker] = "1.2.0"
        }, SavedValues(host));

        // The next start finds the marker and writes nothing.
        var saved = JsonSerializer.Serialize(host.Settings);
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal(saved, JsonSerializer.Serialize(host.Settings));
        Assert.Equal(Transcribe2, plugin.SelectedModelId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transcribe032026ChosenAfterTheMigrationStays(bool inDictation)
    {
        var host = new Host(); using var plugin = new CoherePlugin(); await plugin.ActivateAsync(host); await Configure(plugin);
        RestoreFromOlderVersion(host, new() { ["model"] = Transcribe032026 });
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal(Transcribe2, plugin.SelectedModelId);

        if (inDictation) await plugin.SelectModelAsync(Transcribe032026, default);
        else await plugin.SaveTextSettingAsync("model", Transcribe032026, default);
        for (var start = 0; start < 2; start++) { await plugin.DeactivateAsync(); await plugin.ActivateAsync(host); }

        Assert.Equal(Transcribe032026, plugin.SelectedModelId);
        Assert.Equal(Transcribe032026, SavedValues(host)["model"]);
        // Removing the key keeps the nonsecret preferences, the marker among them.
        await plugin.SetApiKeyAsync(""); await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal(Transcribe032026, plugin.SelectedModelId);
        Assert.Equal("1.2.0", SavedValues(host)[Marker]);
    }

    [Fact]
    public async Task FreshInstallationWritesNothingOnStartAndKeepsALaterTranscribe032026Choice()
    {
        var host = new Host(); using var plugin = new CoherePlugin(); await plugin.ActivateAsync(host);
        Assert.Empty(host.Settings);
        Assert.Equal(Transcribe2, plugin.SelectedModelId);

        await Configure(plugin); await plugin.SelectModelAsync(Transcribe032026, default);
        Assert.Equal("1.2.0", SavedValues(host)[Marker]);
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal(Transcribe032026, plugin.SelectedModelId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(Transcribe2)]
    [InlineData(Transcribe2Nano)]
    [InlineData("COHERE-TRANSCRIBE-03-2026")]
    [InlineData("whisper-1")]
    [InlineData("universal-3-pro")]
    [InlineData("nova-3")]
    public async Task MigrationLeavesOtherSavedModelIdsAlone(string? saved)
    {
        var host = new Host(); using var plugin = new CoherePlugin(); await plugin.ActivateAsync(host); await Configure(plugin);
        var values = new Dictionary<string, string> { ["language"] = "de", ["llmModel"] = Transcribe032026 };
        if (saved is not null) values["model"] = saved;
        RestoreFromOlderVersion(host, values);
        var before = JsonSerializer.Serialize(host.Settings);
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);

        // Nothing to move: the start writes nothing, and only the text model setting holds the 03-2026 ID.
        Assert.Equal(before, JsonSerializer.Serialize(host.Settings));
        Assert.Equal(saved is Transcribe2Nano ? Transcribe2Nano : Transcribe2, plugin.SelectedModelId);

        // The next save carries the marker and keeps every saved ID as it was.
        await plugin.SaveTextSettingAsync("language", "fr", default);
        var after = SavedValues(host);
        Assert.Equal("1.2.0", after[Marker]);
        Assert.Equal(saved, after.GetValueOrDefault("model"));
        Assert.Equal(Transcribe032026, after["llmModel"]);
    }

    [Fact]
    public async Task FailedMigrationWriteUsesTranscribe2NowAndMovesAgainOnTheNextStart()
    {
        var host = new Host(); using var plugin = new CoherePlugin(); await plugin.ActivateAsync(host); await Configure(plugin);
        RestoreFromOlderVersion(host, new() { ["model"] = Transcribe032026 });
        var before = JsonSerializer.Serialize(host.Settings);

        host.FailSetting = true;
        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal(Transcribe2, plugin.SelectedModelId);
        Assert.True(plugin.IsConfigured);
        Assert.Equal(before, JsonSerializer.Serialize(host.Settings));

        await plugin.DeactivateAsync(); await plugin.ActivateAsync(host);
        Assert.Equal(Transcribe2, plugin.SelectedModelId);
        Assert.Equal(Transcribe2, SavedValues(host)["model"]);
        Assert.Equal("1.2.0", SavedValues(host)[Marker]);
    }

    [Fact]
    public async Task MigrationMarkerIsNoSetting()
    {
        var host = new Host(); using var plugin = new CoherePlugin(); await plugin.ActivateAsync(host); await Configure(plugin);
        Assert.DoesNotContain(plugin.TextSettings, s => s.Id == Marker);
        await Assert.ThrowsAsync<ArgumentException>(() => plugin.SaveTextSettingAsync(Marker, "0", default));
        Assert.Equal("1.2.0", SavedValues(host)[Marker]);
    }

    private static Dictionary<string, string> SavedValues(Host host) =>
        host.Settings["configuration"].GetProperty("Values").Deserialize<Dictionary<string, string>>()!;
}
