using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

// Retains the existing profile's settings/secrets and forwards capability changes to its owner. Disposed once the
// package is released, so the host never calls a handler of code that is unloaded.
internal sealed class RuntimePluginHostServices(IPluginHostServices inner, Action changed, IPluginLocalization? localization = null) : IPluginHostServices, IDisposable
{
    private readonly object _premiumSync = new();
    private Action? _premiumAccessChanged;
    private bool _forwardingPremium;
    private bool _disposed;

    public Task StoreSecretAsync(string key, string value) => inner.StoreSecretAsync(key, value);
    public Task<string?> LoadSecretAsync(string key) => inner.LoadSecretAsync(key);
    public Task DeleteSecretAsync(string key) => inner.DeleteSecretAsync(key);
    public T? GetSetting<T>(string key) => inner.GetSetting<T>(key);
    public void SetSetting<T>(string key, T value) => inner.SetSetting(key, value);
    public string PluginDataDirectory => inner.PluginDataDirectory;
    public string PluginAssetDirectory => inner.PluginAssetDirectory;
    public bool IsUiAutomation => inner.IsUiAutomation;
    public bool AllowLegacyDataMigration => inner.AllowLegacyDataMigration;
    public string? ActiveAppProcessName => inner.ActiveAppProcessName;
    public string? ActiveAppName => inner.ActiveAppName;
    public IPluginEventBus EventBus => inner.EventBus;
    public IReadOnlyList<string> AvailableProfileNames => inner.AvailableProfileNames;
    public void Log(PluginLogLevel level, string message) => inner.Log(level, message);
    public void NotifyCapabilitiesChanged() { try { inner.NotifyCapabilitiesChanged(); } finally { changed(); } }
    public IPluginLocalization Localization => localization ?? inner.Localization;
    public void SetStreamingDisplayActive(bool active) => inner.SetStreamingDisplayActive(active);
    public PluginLlmStatus? DefaultLlm => inner.DefaultLlm;
    public bool HasPremiumAccess => inner.HasPremiumAccess;
    public bool HasCommercialLicense => inner.HasCommercialLicense;
    public string? SignedPremiumAccountEntitlement => inner.SignedPremiumAccountEntitlement;
    public void ShowPremiumAccess() => inner.ShowPremiumAccess();
    public event Action? PremiumAccessChanged
    {
        add
        {
            lock (_premiumSync)
            {
                if (_disposed || value is null) return;
                _premiumAccessChanged += value;
                if (_forwardingPremium) return;
                inner.PremiumAccessChanged += ForwardPremiumAccessChanged;
                _forwardingPremium = true;
            }
        }
        remove { lock (_premiumSync) _premiumAccessChanged -= value; }
    }

    // Each handler runs on its own, so one that throws neither stops the others nor reaches the host.
    private void ForwardPremiumAccessChanged()
    {
        Action? handlers;
        lock (_premiumSync) handlers = _premiumAccessChanged;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<Action>())
            try { handler(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                try { inner.Log(PluginLogLevel.Warning, "A Premium access handler failed: " + ex.GetType().Name); }
                catch (Exception logFailure) when (logFailure is not OutOfMemoryException) { }
            }
    }

    public void Dispose()
    {
        lock (_premiumSync)
        {
            _disposed = true;
            _premiumAccessChanged = null;
            if (!_forwardingPremium) return;
            inner.PremiumAccessChanged -= ForwardPremiumAccessChanged;
            _forwardingPremium = false;
        }
    }
}
