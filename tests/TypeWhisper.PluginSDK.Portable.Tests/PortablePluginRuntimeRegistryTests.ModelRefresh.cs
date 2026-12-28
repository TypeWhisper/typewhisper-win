using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.PortableFixture;

// The switch belongs to the whole process, so both directions are one test.
public sealed partial class PortablePluginRuntimeRegistryTests
{
    [Fact]
    public async Task TurnedOffModelRefreshEndsInRunningPluginsAndDoesNotStartInNewOnes()
    {
        var bundles = Path.Combine(_root, "bundles");
        Package(bundles, Id, typeof(ModelRefreshProbePlugin));
        var store = new PortablePluginStore(Path.Combine(_root, "store"), Version, _http);
        await store.InitializeAsync(bundles);
        await using var registry = Registry(store);
        try
        {
            Assert.Null(await registry.SetEnabledAsync(Id, true));
            Assert.True(Host(Id).GetSetting<bool>("refresh-started"));
            await SaveKeyAsync();
            Assert.True(Host(Id).GetSetting<bool>("refresh-started-by-key"));
            // The new refresh replaced the first one.
            await RefreshEndedAsync();
            Host(Id).SetSetting("refresh-ended", false);

            AutomaticModelRefresh.Allow(false);
            await registry.StopAutomaticModelRefreshAsync();
            await RefreshEndedAsync();
            // Nor does a new API key start one, as it does while the refresh is allowed.
            await SaveKeyAsync();
            Assert.False(Host(Id).GetSetting<bool>("refresh-started-by-key"));
            // The plugin itself keeps running.
            Assert.True(registry.Snapshot().Single(state => state.PluginId == Id).Enabled);

            Assert.Null(await registry.SetEnabledAsync(Id, false));
            Assert.Null(await registry.SetEnabledAsync(Id, true));
            Assert.False(Host(Id).GetSetting<bool>("refresh-started"));

            // Allowed again, nothing starts at once: the next activation follows the normal schedule.
            AutomaticModelRefresh.Allow(true);
            Assert.False(Host(Id).GetSetting<bool>("refresh-started"));
            Assert.Null(await registry.SetEnabledAsync(Id, false));
            Assert.Null(await registry.SetEnabledAsync(Id, true));
            Assert.True(Host(Id).GetSetting<bool>("refresh-started"));
        }
        finally { AutomaticModelRefresh.Allow(true); }

        async Task RefreshEndedAsync()
        {
            for (var i = 0; i < 100 && !Host(Id).GetSetting<bool>("refresh-ended"); i++) await Task.Delay(50);
            Assert.True(Host(Id).GetSetting<bool>("refresh-ended"));
        }
        Task SaveKeyAsync() => registry.UseConfigurationAsync(Id, async (plugin, _) =>
        {
            await ((IApiKeyPlugin)plugin).SetApiKeyAsync("test-key");
            return true;
        });
    }
}
