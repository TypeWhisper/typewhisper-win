using TypeWhisper.PluginHost;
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
            Assert.False(Host(Id).GetSetting<bool>("refresh-ended"));

            AutomaticModelRefresh.Allow(false);
            await registry.StopAutomaticModelRefreshAsync();
            for (var i = 0; i < 100 && !Host(Id).GetSetting<bool>("refresh-ended"); i++) await Task.Delay(50);
            Assert.True(Host(Id).GetSetting<bool>("refresh-ended"));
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
    }
}
