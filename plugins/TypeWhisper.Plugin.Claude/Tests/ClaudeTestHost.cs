using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
public partial class ClaudeTests {
    private sealed class TestPluginHostServices : IPluginHostServices
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly Dictionary<string, JsonElement> _settings = [];
        public bool FailWrites;
        public bool FailSettings;
        public int SettingWrites;
        /// <summary>Runs before a secret is stored, so a test can hold a save between its secret and settings writes.</summary>
        public Func<Task>? BeforeStoreSecret;
        public Dictionary<string, string?> Secrets { get; } = [];
        public System.Collections.Concurrent.ConcurrentQueue<(PluginLogLevel Level, string Message)> Logs { get; } = new();
        private int _notifyCapabilitiesChangedCount;
        // The background model refresh notifies from another thread.
        public int NotifyCapabilitiesChangedCount => Volatile.Read(ref _notifyCapabilitiesChangedCount);

        public async Task StoreSecretAsync(string key, string value)
        {
            if (BeforeStoreSecret is { } before) await before();
            if (FailWrites) throw new IOException();
            Secrets[key] = value;
        }

        public Task<string?> LoadSecretAsync(string key) =>
            Task.FromResult(Secrets.TryGetValue(key, out var value) ? value : null);

        public Task DeleteSecretAsync(string key)
        {
            if (FailWrites) throw new IOException();
            Secrets.Remove(key);
            return Task.CompletedTask;
        }

        public T? GetSetting<T>(string key) =>
            _settings.TryGetValue(key, out var value)
                ? value.Deserialize<T>(JsonOptions)
                : default;

        public void SetSetting<T>(string key, T value)
        {
            if (FailWrites || FailSettings) throw new IOException();
            SettingWrites++;
            _settings[key] = JsonSerializer.SerializeToElement(value, JsonOptions);
        }

        public string PluginDataDirectory => Path.GetTempPath();
        public string? ActiveAppProcessName => null;
        public string? ActiveAppName => null;
        public IPluginEventBus EventBus { get; } = new TestPluginEventBus();
        public IReadOnlyList<string> AvailableProfileNames => [];
        public void Log(PluginLogLevel level, string message) => Logs.Enqueue((level, message));
        public void NotifyCapabilitiesChanged() => Interlocked.Increment(ref _notifyCapabilitiesChangedCount);
        public IPluginLocalization Localization { get; init; } = new TestPluginLocalization();
    }

    private sealed class TestPluginLocalization(string language = "en") : IPluginLocalization
    {
        public string CurrentLanguage => language;
        public IReadOnlyList<string> AvailableLanguages => [language];
        public string GetString(string key) => key;
        public string GetString(string key, params object[] args) => string.Format(key, args);
    }

    private sealed class TestPluginEventBus : IPluginEventBus
    {
        public void Publish<T>(T pluginEvent) where T : PluginEvent { }

        public IDisposable Subscribe<T>(Func<T, Task> handler) where T : PluginEvent =>
            new NoOpDisposable();
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
