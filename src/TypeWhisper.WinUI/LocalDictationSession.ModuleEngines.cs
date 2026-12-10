using TypeWhisper.ModuleKit;
using TypeWhisper.PluginHost;

namespace TypeWhisper.WinUI;

// Transcription engines that modules add (ModuleKit 1.3). Each engine becomes a built-in plugin of the registry, so
// it appears wherever the engines of local plugins do and follows the same rules: enablement, managed settings, model
// downloads, idle release and the dictionary. Its code stays loaded for the whole run; turning it off or a managed
// setting that refuses it only takes it out of the lists.
internal sealed partial class LocalDictationSession
{
    private readonly Dictionary<string, ModuleTranscriptionEngineAdapter> _moduleEngines = new(StringComparer.OrdinalIgnoreCase);
    // Set once startup applies the saved selection; until then the saved provider is not judged yet.
    private volatile bool _moduleFallbackLive;

    /// <summary>
    /// Registers the engines of the loaded modules. Call it once, before <see cref="InitializeAsync"/> activates the
    /// plugins. An engine whose identifier is taken by the host's own engines or by another built-in engine is left
    /// out and reported.
    /// </summary>
    internal void UseModuleTranscriptionEngines(IEnumerable<IModuleTranscriptionEngine> engines)
    {
        foreach (var engine in engines)
        {
            string id;
            try { id = engine.Id; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure(ModuleContributionCatalog.RejectionStage("transcription-engine", null, "failed"), ex); continue; }
            if (IsHostTranscriptionId(id))
            {
                AppDiagnostics.Write(ModuleContributionCatalog.RejectionStage("transcription-engine", id, "reserved"));
                continue;
            }
            try
            {
                var adapter = new ModuleTranscriptionEngineAdapter(engine, LocalCtcVocabulary.HostVersion.ToString(), ModelDownloadRefusal,
                    () => TextPreferences.Current.PreferredLanguageHints.Split(',', StringSplitOptions.RemoveEmptyEntries), AppDiagnostics.WriteFailure);
                if (!PluginRuntime.RegisterBuiltIn(adapter.Manifest, adapter))
                {
                    AppDiagnostics.Write(ModuleContributionCatalog.RejectionStage("transcription-engine", id, "duplicate"));
                    continue;
                }
                _moduleEngines[id] = adapter;
                adapter.StateChanged += () => { ModuleEnginesChanged?.Invoke(); OnModuleEngineChanged(); };
                ModuleEngineIcons.Register(id, adapter.CreateIcon);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { AppDiagnostics.WriteFailure(ModuleContributionCatalog.RejectionStage("transcription-engine", id, "failed"), ex); }
        }
    }

    // Identifiers the session gives a meaning of its own: its provider names and the plugins it runs outside the registry.
    private static bool IsHostTranscriptionId(string id) =>
        new[] { "local", "groq", LocalTranscriptionPlugin.PluginId, LocalCtcVocabulary.PluginId, CloudTranscriptionPlugin.PluginId }
            .Contains(id, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Raised on the engine's thread when a module's engine changed beyond download progress, also while it is disabled
    /// and has no registry host, which then raises nothing.
    /// </summary>
    internal event Action? ModuleEnginesChanged;

    /// <summary>The adapters of the modules' engines, in the order they were registered.</summary>
    internal IReadOnlyList<ModuleTranscriptionEngineAdapter> ModuleEngines => [.. _moduleEngines.Values];

    /// <summary>The adapter of a module's engine registered under this plugin identifier, or null.</summary>
    internal ModuleTranscriptionEngineAdapter? ModuleEngine(string pluginId) =>
        _moduleEngines.TryGetValue(pluginId, out var adapter) ? adapter : null;

    /// <summary>
    /// The plugins Integrations lists: the modules' engines under the directory a package with their identifier would
    /// have, then the installed packages. A package that uses an engine's identifier never loads, so it is left out.
    /// </summary>
    internal IReadOnlyList<InstalledPluginPackage> PluginInventory()
    {
        var root = Packages.Store.InventoryRoot;
        return [.. _moduleEngines.Values.Select(adapter => new InstalledPluginPackage(Path.Join(root, adapter.Id), adapter.Manifest, null)),
            .. Packages.Store.Inventory().Where(package => package.Manifest is not { } manifest || !PluginRuntime.IsBuiltIn(manifest.Id))];
    }

    // An installed package, or a built-in plugin such as a module's engine.
    private bool IsPluginPresent(string pluginId) => Packages.Store.IsInstalled(pluginId) || PluginRuntime.IsBuiltIn(pluginId);

    private string? ModuleEngineUnavailableReason(string providerId) => ModuleEngine(RegistrySelectionId(providerId))?.UnavailableReason;

    // The provider dictation uses for the user's saved choice (see ModuleEngineFallback).
    private string EffectiveProviderId(string saved) =>
        _moduleEngines.Count == 0 ? saved : ModuleEngineFallback.Choose(saved, ModuleEngineUnavailableReason, DictationProviders);

    // An engine's state changed, which may be its availability. When the user chose a module's engine, the selection
    // is applied again once the gate is free, which moves to a stand-in or back to the engine (see EffectiveProviderId).
    // The engine raises this on any thread, so only thread-safe state is read here.
    private void OnModuleEngineChanged()
    {
        if (_disposed || !_moduleFallbackLive || TranscriptionSelectionLocked) return;
        try
        {
            // The saved choice, or the provider policy recommends while there is none, as the selection pass resolves it.
            var chosen = _selection.GetSetting<string>("Provider");
            var saved = chosen is not null ? SessionProviderId(chosen)
                : ProviderPolicy.RecommendedTranscription is { } suggested ? PolicyProviderId(suggested.ProviderId) : null;
            if (saved is null || ModuleEngine(RegistrySelectionId(saved)) is null) return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.Write("modules.transcription-engine.fallback-failed", ex); return; }
        // Queued on the session's thread, never run inside the engine's notification: the pass can call back into the
        // engine (to prepare its model) before an await yields, and an engine is not called while it notifies.
        _fileDispatcher.TryEnqueue(() => _ = ApplySelectionPolicyAsync());
    }

    // Starts loading the module engine's model while the user speaks, as the engine itself decides.
    private void PrewarmModuleEngine(string providerId)
    {
        if (ModuleEngine(RegistrySelectionId(providerId)) is { } adapter) _ = Task.Run(adapter.Prewarm);
    }
}
