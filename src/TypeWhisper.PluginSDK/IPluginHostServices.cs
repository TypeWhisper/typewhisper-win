using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSDK;

/// <summary>
/// Services provided by the host application to plugins during activation.
/// </summary>
public interface IPluginHostServices
{
    /// <summary>Stores a secret value using DPAPI, scoped to the plugin.</summary>
    Task StoreSecretAsync(string key, string value);

    /// <summary>Loads a previously stored secret, or null if not found.</summary>
    Task<string?> LoadSecretAsync(string key);

    /// <summary>Deletes a stored secret.</summary>
    Task DeleteSecretAsync(string key);

    /// <summary>Gets a per-plugin setting value deserialized from JSON, or default if not found.</summary>
    T? GetSetting<T>(string key);

    /// <summary>Sets a per-plugin setting value (serialized to JSON).</summary>
    void SetSetting<T>(string key, T value);

    /// <summary>Directory where the plugin can store its own data files.</summary>
    string PluginDataDirectory { get; }

    /// <summary>Directory where the plugin can store large downloadable assets such as models and runtimes.</summary>
    string PluginAssetDirectory => PluginDataDirectory;

    /// <summary>
    /// Gets whether the plugin is running inside the host's isolated UI automation fixture.
    /// </summary>
    bool IsUiAutomation => false;

    /// <summary>Whether activation may migrate data from historical application directories.</summary>
    bool AllowLegacyDataMigration => true;

    /// <summary>Process name of the currently active foreground application, or null.</summary>
    string? ActiveAppProcessName { get; }

    /// <summary>Display name of the currently active foreground application, or null.</summary>
    string? ActiveAppName { get; }

    /// <summary>Event bus for publishing and subscribing to plugin events.</summary>
    IPluginEventBus EventBus { get; }

    /// <summary>Names of all available workflows. Kept as an SDK property name for existing plugins.</summary>
    IReadOnlyList<string> AvailableProfileNames { get; }

    /// <summary>Logs a message through the host logging system.</summary>
    void Log(PluginLogLevel level, string message);

    /// <summary>
    /// Notifies the host that the plugin's capabilities have changed (e.g. new models available).
    /// The host will rebuild its capability indices and update the UI accordingly.
    /// </summary>
    void NotifyCapabilitiesChanged();

    /// <summary>
    /// Localization service for the plugin. Loads strings from JSON files in the
    /// plugin's Localization/ subdirectory (e.g. Localization/en.json, Localization/de.json).
    /// </summary>
    IPluginLocalization Localization { get; }

    /// <summary>
    /// Sets whether the plugin is handling streaming text display itself.
    /// When active, the host suppresses its own streaming text overlay.
    /// </summary>
    void SetStreamingDisplayActive(bool active) { }

    /// <summary>
    /// The LLM that workflows use when they choose none, and whether it can run now; null when none is chosen or the
    /// host does not tell.
    /// </summary>
    PluginLlmStatus? DefaultLlm => null;

    /// <summary>True with a commercial license or a Premium account; false on hosts without Premium. Plugin API 1.4.0.</summary>
    /// <remarks>
    /// This is what the host shows. A plugin that gates a feature also checks <see cref="SignedPremiumAccountEntitlement"/>
    /// itself where it can, because a check only in the host is easy to bypass.
    /// </remarks>
    bool HasPremiumAccess => false;

    /// <summary>True with a commercial license the host verified itself; false on hosts without Premium. Plugin API 1.4.0.</summary>
    bool HasCommercialLicense => false;

    /// <summary>
    /// The Premium account entitlement exactly as the server signed it: the claims as JSON and their P-256 signature
    /// (IEEE P1363, SHA-256), both base64url without padding, joined by a dot. Null while no account is signed in or it
    /// holds no entitlement, and on hosts without Premium. A plugin verifies the signature with the key it trusts.
    /// Plugin API 1.4.0.
    /// </summary>
    string? SignedPremiumAccountEntitlement => null;

    /// <summary>Opens the settings where the user gets or manages Premium; does nothing on hosts without Premium. Plugin API 1.4.0.</summary>
    void ShowPremiumAccess() { }

    /// <summary>
    /// Raised after <see cref="HasPremiumAccess"/>, <see cref="HasCommercialLicense"/> or
    /// <see cref="SignedPremiumAccountEntitlement"/> changed, on the host's UI thread. Never raised on hosts without
    /// Premium. Plugin API 1.4.0.
    /// </summary>
    event Action? PremiumAccessChanged { add { } remove { } }
}

/// <summary>
/// Optional host-provided appearance values for plugins that render live preview text.
/// Values are already normalized by the host.
/// </summary>
public interface ILivePreviewAppearanceProvider
{
    /// <summary>
    /// Gets whether live transcription preview windows should be shown.
    /// </summary>
    bool LiveTranscriptionPreviewEnabled => true;

    /// <summary>
    /// Gets the live transcription font size in device-independent pixels.
    /// </summary>
    double LiveTranscriptionFontSize { get; }
    /// <summary>
    /// Gets the preview bubble auto hide milliseconds.
    /// </summary>
    int PreviewBubbleAutoHideMilliseconds { get; }
}
