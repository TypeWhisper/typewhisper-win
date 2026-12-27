namespace TypeWhisper.PluginSDK;

/// <summary>
/// Setting names the host answers itself through <see cref="IPluginHostServices.GetSetting{T}"/>. They are never read
/// from the plugin's saved settings, and saving one is refused.
/// </summary>
public static class PluginHostSettings
{
    /// <summary>
    /// Why the plugin may not download models, runtimes or other files now, as a text for the user, or null when it may.
    /// Ask again before every download, since the answer can change while the app runs. A host before TypeWhisper 1.4
    /// knows nothing of this name and returns null, because no plugin saves a setting under it.
    /// </summary>
    public const string ModelDownloadRefusal = "$host.modelDownloadRefusal";
}
