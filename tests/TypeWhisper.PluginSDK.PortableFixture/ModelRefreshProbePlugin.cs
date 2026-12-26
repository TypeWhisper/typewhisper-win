using TypeWhisper.Plugin.Shared;

namespace TypeWhisper.PluginSDK.PortableFixture;

/// <summary>Loads a model list on its own, with the refresh the published plugins share. The request never answers.</summary>
public sealed class ModelRefreshProbePlugin : ITypeWhisperPlugin
{
    private readonly ModelCatalogAutoRefresh _modelRefresh = new(ModelCatalogAutoRefresh.AllowedInThisProcess);
    public string PluginId => "test.typewhisper.runtime";
    public string PluginName => "Model refresh fixture";
    public string PluginVersion => "1.0.0";
    public Task ActivateAsync(IPluginHostServices host)
    {
        host.SetSetting("refresh-started", _modelRefresh.Start(async token =>
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { host.SetSetting("refresh-ended", true); }
        }, _ => { }));
        return Task.CompletedTask;
    }
    public Task DeactivateAsync() => Task.CompletedTask;
    public void Dispose() { }
}
