using System.Collections.Concurrent;
using Microsoft.UI.Xaml;

namespace TypeWhisper.WinUI;

// The icons of the modules' transcription engines. PluginBrandIcon shows them wherever it shows a plugin's logo: in
// Integrations, at the head of a plugin page and in the pickers.
internal static class ModuleEngineIcons
{
    private static readonly ConcurrentDictionary<string, Func<UIElement?>> Factories = new(StringComparer.OrdinalIgnoreCase);

    internal static void Register(string engineId, Func<UIElement?> create) => Factories[engineId] = create;

    internal static void Unregister(string engineId) => Factories.TryRemove(engineId, out _);

    /// <summary>A new icon of the engine registered under this identifier, or null when there is none or it has none.</summary>
    internal static UIElement? Create(string? engineId) =>
        !string.IsNullOrEmpty(engineId) && Factories.TryGetValue(engineId, out var create) ? create() : null;
}
