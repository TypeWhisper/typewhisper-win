using System.Reflection;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginHost;

/// <summary>
/// Keeps plugins from loading their model lists on their own. A plugin that does so carries the refresh shared by the
/// plugins of this repository (<c>plugins/shared/ModelCatalogAutoRefresh.cs</c>). It reads a switch of the process when
/// it is created, so the switch covers plugins that load later and <see cref="Stop"/> those that run already. A list the
/// user asks for with a button is loaded either way.
/// </summary>
public static class AutomaticModelRefresh
{
    /// <summary>The switch the shared refresh reads. Published plugins know it by this name.</summary>
    public const string DisableSwitchName = "TypeWhisper.Plugins.DisableAutomaticModelRefresh";
    private const string RefreshTypeName = "TypeWhisper.Plugin.Shared.ModelCatalogAutoRefresh";
    // What the shared refresh asks before each start. It has no setter, and published plugins cannot be changed.
    private const string EnabledFieldName = "<Enabled>k__BackingField";
    private static bool _turnedOff;

    /// <summary>
    /// Allows or refuses the refresh for plugins that are created from now on. Allowed again, a running plugin that was
    /// stopped refreshes once it is loaded again.
    /// </summary>
    public static void Allow(bool allowed)
    {
        // A process that set the switch itself, such as a test host, keeps it.
        if (allowed && !_turnedOff) return;
        _turnedOff = !allowed;
        AppContext.SetSwitch(DisableSwitchName, !allowed);
    }

    /// <summary>
    /// Ends the running refresh of a plugin and its hourly look at the age of the list, and keeps the plugin from starting
    /// another one, for example when a new API key is saved.
    /// </summary>
    internal static void Stop(ITypeWhisperPlugin plugin)
    {
        for (var type = plugin.GetType(); type is not null && type != typeof(object); type = type.BaseType)
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (field.FieldType.FullName != RefreshTypeName || field.GetValue(plugin) is not { } refresh) continue;
                field.FieldType.GetField(EnabledFieldName, BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(refresh, false);
                (refresh as IDisposable)?.Dispose();
            }
    }
}
