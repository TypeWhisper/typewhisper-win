using TypeWhisper.Plugin.Shared;

namespace TypeWhisper.PluginSDK.PortableFixture;

/// <summary>
/// Loads a model list on its own, with the refresh the published plugins share, and again once a new API key is saved.
/// The request never answers.
/// </summary>
public sealed class ModelRefreshProbePlugin : IApiKeyPlugin
{
    private IPluginHostServices? _host;
    private readonly ModelCatalogAutoRefresh _modelRefresh = new(ModelCatalogAutoRefresh.AllowedInThisProcess);
    public string PluginId => "test.typewhisper.runtime";
    public string PluginName => "Model refresh fixture";
    public string PluginVersion => "1.0.0";
    public bool IsConfigured => true;
    public Task ActivateAsync(IPluginHostServices host)
    {
        _host = host;
        host.SetSetting("refresh-started", StartRefresh());
        return Task.CompletedTask;
    }
    public Task SetApiKeyAsync(string apiKey)
    {
        _host!.SetSetting("refresh-started-by-key", StartRefresh());
        return Task.CompletedTask;
    }
    public Task ValidateConfigurationAsync(CancellationToken ct) => Task.CompletedTask;
    private bool StartRefresh() => _modelRefresh.Start(async token =>
    {
        try { await Task.Delay(Timeout.Infinite, token); }
        finally { _host!.SetSetting("refresh-ended", true); }
    }, _ => { });
    public Task DeactivateAsync() => Task.CompletedTask;
    public void Dispose() { }
}
