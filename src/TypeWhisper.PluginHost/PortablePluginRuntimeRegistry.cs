using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

/// <summary>One installed package's runtime state. Enablement is separate from provider readiness.</summary>
/// <param name="BuiltIn">Whether the plugin's code is part of the host (<see cref="PortablePluginRuntimeRegistry.RegisterBuiltIn"/>).</param>
public sealed record PortablePluginRuntimeState(string PluginId, bool Enabled, string? Error, bool HasApiKeySettings = false, bool HasTextSettings = false, bool ApiKeyConfigured = false,
    bool BuiltIn = false);
/// <summary>A transcription role's UI snapshot, without exposing its package lifetime.</summary>
public sealed record PortableTranscriptionProvider(string PluginId, string SelectionId, string Name,
    bool Ready, string? SelectedModelId, IReadOnlyList<PluginModelInfo> Models, bool SupportsTranslation, bool SupportsPcm,
    IReadOnlyList<string>? SupportedLanguages = null, string? EngineId = null, bool SupportsLanguageHints = false)
{
    /// <summary>Actual per-model asset states captured under the package lease; independent of provider readiness.</summary>
    /// <summary>Local snapshot preview explicitly supported by the engine.</summary>
    public bool SupportsLocalLivePreview { get; init; }
    /// <summary>Live audio with an awaited, complete final transcript.</summary>
    public bool SupportsStreaming { get; init; }
    /// <summary>Whether the engine takes dictionary terms along with the audio.</summary>
    public bool SupportsDictionaryTerms { get; init; }
    /// <summary>Whether the models are packs of languages that work together, so the user chooses languages instead.</summary>
    public bool ModelsAreLanguagePacks { get; init; }
    /// <summary>Whether the list of languages stands for this model. One that needs a token does not, because the token is entered at the model.</summary>
    public bool ListsAsLanguage(PortableDownloadableModel model) => ModelsAreLanguagePacks && SelectionId == model.SelectionId
        && !model.Requirements.Any(requirement => requirement.Kind == PluginModelDownloadRequirementKind.Credential);
    /// <summary>Downloaded asset snapshots.</summary>
    public IReadOnlyList<PortableDownloadableModel> ModelStates { get; init; } = [];
    /// <summary>Where the owning package processes audio, as declared by its manifest.</summary>
    public ContentLocality Locality { get; init; }
}
/// <summary>An LLM role's UI snapshot, without exposing its package lifetime.</summary>
public sealed record PortableLlmProvider(string PluginId, string SelectionId, string Name,
    bool Ready, IReadOnlyList<PluginModelInfo> Models)
{
    /// <summary>Whether the owning package declares local processing.</summary>
    public bool IsLocal { get; init; }
    /// <summary>Where the owning package processes text, as declared by its manifest.</summary>
    public ContentLocality Locality { get; init; }
    /// <summary>Whether the package downloads and loads its own local text models.</summary>
    public bool ManagesLocalModels { get; init; }
    /// <summary>Downloaded local text models that are not in <see cref="Models"/> yet because they are not loaded.</summary>
    public IReadOnlyList<PluginModelInfo> LoadableModels { get; init; } = [];
}

/// <summary>An enabled text processor bound to one exact package activation.</summary>
public sealed record PortablePostProcessor(string PluginId, string Name, string Version, int Priority, long Generation);

/// <summary>An action identity bound to one exact package activation.</summary>
public sealed record PortablePluginAction(string PluginId, string ActionId, string Name, string Version, long Generation);

/// <summary>The known completion state of an explicitly invoked action.</summary>
public enum PortableActionStatus
{
    /// <summary>The plugin confirmed successful completion, even if cancellation arrived after its commit.</summary>
    Succeeded,
    /// <summary>The plugin explicitly reported failure.</summary>
    Failed,
    /// <summary>The invocation started but did not provide a reliable result; side effects may have occurred.</summary>
    CompletionUnknown
}

/// <summary>An action result without an automatically followed URL or retry instruction.</summary>
public sealed record PortableActionOutcome(PortableActionStatus Status, string Message);

/// <summary>
/// Owns each activated package once and serializes all capability/configuration calls.
/// The host initializes package storage first and must route runtime calls through this owner.
/// </summary>
public sealed partial class PortablePluginRuntimeRegistry(PortablePluginStore store, Version hostVersion,
    Func<string, IPluginHostServices> createServices, Func<string, bool>? ownsPlugin = null,
    Func<ManagedProviderPolicy>? policy = null) : IAsyncDisposable
{
    private sealed class Slot(string id, IPluginHostServices services)
    {
        internal readonly string Id = id;
        internal readonly IPluginHostServices Services = services;
        // A plugin whose code is part of the host, registered with RegisterBuiltIn; null for an installed package.
        internal ITypeWhisperPlugin? BuiltIn;
        // Releases the idle model of a built-in transcription engine, which runs in this process.
        internal ModelIdleTimer? BuiltInIdle;
        internal PortablePluginPackage? Package;
        internal bool Accepting;
        internal bool IsLocal;
        // Declared by the manifest; Unknown counts as not local under restrictive policy.
        internal ContentLocality Locality = ContentLocality.Unknown;
        internal IReadOnlyList<string>? Categories;
        internal long Generation;
        internal string? Error;
        // Whether Error names a policy refusal; such a package loads again once the policy allows it.
        internal bool PolicyRefused;
        // Marked for a policy unload that has not run yet: no capability rebuild touches the package meanwhile.
        internal bool Stopping;
        // A model download of this package is running; the download policy cancels it when it turns off.
        internal bool Downloading;
        // The model whose newer version is being downloaded beside other calls, and what ends that. Guarded by _sync.
        internal (string ModelId, CancellationTokenSource Cancellation)? Update;
        internal bool CapabilityError;
        internal bool ApiKeyConfigured;
        internal CancellationTokenSource? Request;
        // The role and model of the running transcription or LLM request, so the policy pass judges the complete pair.
        // Read from the SDK under the lease and published under _sync.
        internal (string SelectionId, string? Model)? RunningTranscription;
        internal (string SelectionId, string? Model)? RunningLlm;
        internal Task CancellationCallbacks = Task.CompletedTask;
        internal string? Directory;
        // Releases this activation's idle local text model; created once a model is loaded.
        internal ModelIdleTimer? LocalLlmIdle;
        // Worker adapters for this activation, keyed by the in-process engine they present. Locked for readers
        // outside the gate; only gate holders change it.
        internal readonly Dictionary<ITranscriptionEnginePlugin, IsolatedTranscriptionEngine> Isolated = new(ReferenceEqualityComparer.Instance);
        // Dictation target calls and connection preparation run beside the gate. Their count keeps the package loaded
        // until they return, and the lifetime cancels them when the package stops accepting. Guarded by _sync.
        internal int TargetCalls;
        internal TaskCompletionSource? TargetIdle;
        internal CancellationTokenSource TargetLifetime = new();
    }
    private sealed record TranscriptionRole(Slot Owner, ITranscriptionEnginePlugin Engine);
    private sealed record LlmRole(Slot Owner, ILlmProviderPlugin Provider);
    private sealed record ActionRole(Slot Owner, IActionPlugin Action, PortablePluginAction Snapshot);
    private sealed record PostProcessorRole(Slot Owner, IPostProcessorPlugin Processor, PortablePostProcessor Snapshot);
    private sealed record Index(Dictionary<string, TranscriptionRole> Transcription, Dictionary<string, LlmRole> Llm,
        PortableTranscriptionProvider[] TranscriptionSnapshots, PortableLlmProvider[] LlmSnapshots)
    {
        internal Dictionary<string, PostProcessorRole> PostProcessors { get; init; } = new(StringComparer.Ordinal);
        internal PortableTtsProvider[] TtsSnapshots { get; init; } = [];
        internal Dictionary<string, DiarizationRole> Diarization { get; init; } = new(StringComparer.OrdinalIgnoreCase);
        internal PortableDiarizationProvider[] DiarizationSnapshots { get; init; } = [];
        internal Dictionary<string, ActionRole> Actions { get; init; } = new(StringComparer.Ordinal);
        internal Dictionary<string, DictationTargetRole> DictationTargets { get; init; } = new(StringComparer.Ordinal);
        // The activation each included package's entries were read from.
        internal Dictionary<Slot, PortablePluginPackage> Members { get; init; } = new();
    }
    // The inventory's inspection of a package directory, handed to that package's activation in the startup pass.
    // A built-in plugin has neither, so it is started with BuiltInStartup.
    private sealed record StartupPackage(string? Directory, InstalledPluginPackage? Inspection);
    private static readonly StartupPackage BuiltInStartup = new(null, null);
    private readonly OperationGate _gate = new();
    private readonly object _sync = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    // Which package served each transcription or LLM selection ID, kept after the role is gone so a refused and
    // unloaded package can still be judged for the selection the user made.
    private readonly Dictionary<string, string> _selectionOwners = new(StringComparer.OrdinalIgnoreCase);
    private Index _index = new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), [], []);
    private bool _disposed;
    private int _refreshRequested;
    private int _refreshRunning;
    private volatile Task _refresh = Task.CompletedTask;
    // While InitializeAsync activates the saved packages, a capability notification only marks a refresh for after
    // the pass, so it neither rebuilds the index between activations nor announces a change of its own.
    private bool _startupPass;
    private bool _refreshAfterStartup;

    /// <summary>Raised after state changes; UI subscribers must dispatch to their UI thread.</summary>
    public event Action? Changed;
    /// <summary>The machine policy consulted before packages load and before content reaches a plugin.</summary>
    private ManagedProviderPolicy Policy => policy?.Invoke() ?? ManagedProviderPolicy.None;

    /// <summary>Why policy refuses a package as a whole, or null. A package the registry has not seen is judged by the allowlist only.</summary>
    public string? PackageRefusal(string pluginId)
    {
        lock (_sync) return _slots.TryGetValue(pluginId, out var slot) && slot.Categories is not null
            ? Policy.PackageRefusal(pluginId, slot.Locality, slot.Categories) : Policy.PluginRefusal(pluginId);
    }

    /// <summary>
    /// Why policy refuses the package behind a transcription or LLM selection ID, or null. The selection is resolved
    /// through the package that last served it, or through a known package of the same ID; a selection the registry
    /// has never seen is not judged, since a profile ID is not a plugin ID.
    /// </summary>
    public string? SelectionPackageRefusal(string selectionId)
    {
        lock (_sync) return _selectionOwners.TryGetValue(selectionId, out var owner) ? PackageRefusal(owner)
            : _slots.ContainsKey(selectionId) ? PackageRefusal(selectionId) : null;
    }

    /// <summary>Why policy refuses audio for an enabled transcription role, or null. Unknown roles return null.</summary>
    public string? TranscriptionRefusal(string selectionId) => TranscriptionRefusal(selectionId, null);

    /// <summary>Why audio may not be sent to a transcription role with the given model, or null for an unknown role.</summary>
    public string? TranscriptionRefusal(string selectionId, string? modelId)
    {
        lock (_sync) return _index.Transcription.TryGetValue(selectionId, out var role)
            ? Policy.TranscriptionRefusal(selectionId, role.Owner.Id, role.Owner.Locality, modelId) : null;
    }

    /// <summary>
    /// Why policy refuses prompt text, such as dictionary terms, alongside audio for an enabled transcription role,
    /// or null. Audio itself follows <see cref="TranscriptionRefusal"/>. Unknown roles return null.
    /// </summary>
    public string? TranscriptionPromptRefusal(string selectionId)
    {
        lock (_sync) return _index.Transcription.TryGetValue(selectionId, out var role)
            ? Policy.TextTransferRefusal(role.Owner.Id, role.Owner.Locality) : null;
    }

    /// <summary>Why policy refuses text for an enabled LLM role, or null. Unknown roles return null.</summary>
    public string? LlmRefusal(string selectionId) => LlmRefusal(selectionId, null);

    /// <summary>Why text may not be sent to an LLM role with the given model, or null for an unknown role.</summary>
    public string? LlmRefusal(string selectionId, string? modelId)
    {
        lock (_sync) return _index.Llm.TryGetValue(selectionId, out var role)
            ? Policy.LlmRefusal(selectionId, role.Owner.Id, role.Owner.Locality, modelId) : null;
    }

    /// <summary>Why policy refuses handing text to an enabled package, or null. Unknown packages return null.</summary>
    public string? TextTransferRefusal(string pluginId)
    {
        lock (_sync) return _slots.TryGetValue(pluginId, out var slot) ? Policy.TextTransferRefusal(pluginId, slot.Locality) : null;
    }
    /// <summary>Runs selected local engines in worker processes; null keeps every engine in process.</summary>
    public TranscriptionIsolation? TranscriptionIsolation { get; init; }
    /// <summary>Whether a serialized runtime operation is currently executing.</summary>
    public bool IsBusy => _gate.CurrentCount == 0;
    /// <summary>
    /// Raised on any thread after a serialized operation ended, also one that changed nothing and so raises no
    /// <see cref="Changed"/>. <see cref="IsBusy"/> can be true again when the next one followed at once.
    /// </summary>
    public event Action? OperationEnded { add => _gate.Released += value; remove => _gate.Released -= value; }

    /// <summary>
    /// Whether a serialized runtime operation other than an LLM request is executing. An LLM request ends on its own,
    /// so work queued behind it is only delayed, while a change of packages or a held recording session can last.
    /// </summary>
    public bool IsBusyBeyondLlmRequest
    {
        get
        {
            if (_gate.CurrentCount > 0) return false;
            lock (_sync) return !_slots.Values.Any(slot => slot.RunningLlm is not null);
        }
    }

    /// <summary>Returns the last published metadata snapshots of enabled transcription roles.</summary>
    public IReadOnlyList<PortableTranscriptionProvider> TranscriptionProviders
    {
        get { lock (_sync) return _index.TranscriptionSnapshots.Where(item => _slots[item.PluginId].Accepting)
            .Select(item => item with { ModelStates = Array.AsReadOnly(item.ModelStates.Select(model => model with
                { Generation = _slots[item.PluginId].Generation }).ToArray()) }).ToArray(); }
    }
    /// <summary>Returns the last published metadata snapshots of enabled LLM roles.</summary>
    public IReadOnlyList<PortableLlmProvider> LlmProviders
    {
        get { lock (_sync) return _index.LlmSnapshots.Where(item => _slots[item.PluginId].Accepting).ToArray(); }
    }
    /// <summary>Returns enabled processors in deterministic priority and identifier order.</summary>
    public IReadOnlyList<PortablePostProcessor> PostProcessors
    {
        get
        {
            lock (_sync) return _index.PostProcessors.Values.Where(role => role.Owner.Accepting)
                .Select(role => role.Snapshot with { Generation = role.Owner.Generation }).OrderBy(item => item.Priority)
                .ThenBy(item => item.PluginId, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>Returns explicit manual actions; listing never invokes an action.</summary>
    public IReadOnlyList<PortablePluginAction> Actions
    {
        get
        {
            lock (_sync) return _index.Actions.Values.Where(role => role.Owner.Accepting)
                .Select(role => role.Snapshot with { Generation = role.Owner.Generation })
                .OrderBy(item => item.PluginId, StringComparer.Ordinal).ThenBy(item => item.ActionId, StringComparer.Ordinal).ToArray();
        }
    }

    /// <summary>Returns known installed packages and their visible activation/capability errors.</summary>
    public IReadOnlyList<PortablePluginRuntimeState> Snapshot()
    {
        lock (_sync) return _slots.Values.Select(slot => new PortablePluginRuntimeState(slot.Id, slot.Accepting, slot.Error, slot.Package?.Plugin is IApiKeyPlugin, slot.Package?.Plugin is IPluginTextSettings or IPluginSettingsActions, slot.Package is not null && slot.ApiKeyConfigured,
            slot.BuiltIn is not null)).ToArray();
    }

    /// <summary>
    /// Registers a plugin whose code is part of the host, such as a module's transcription engine, with the manifest
    /// it would have as a package. Call it before <see cref="InitializeAsync"/>. The registry then treats it like an
    /// installed package: it activates it unless the user disabled it, judges it by the policy, lists its roles and
    /// never runs it in a worker process. Disabling it, or a policy that refuses it, only deactivates it; its code
    /// stays loaded and the same instance is activated again. No installed package with the same identifier, compared
    /// ignoring case, loads. Returns false when the identifier is taken already.
    /// </summary>
    public bool RegisterBuiltIn(PluginManifest manifest, ITypeWhisperPlugin plugin)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(plugin);
        if (!string.Equals(plugin.PluginId, manifest.Id, StringComparison.Ordinal))
            throw new ArgumentException("The built-in plugin's identity does not match its manifest.", nameof(plugin));
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_slots.Keys.Any(id => string.Equals(id, manifest.Id, StringComparison.OrdinalIgnoreCase))) return false;
            _slots.Add(manifest.Id, new(manifest.Id, new RuntimePluginHostServices(createServices(manifest.Id), QueueRefresh))
            {
                BuiltIn = plugin,
                Locality = PluginLocalityMap.ToContentLocality(manifest.ResolvedLocality),
                Categories = manifest.ResolvedCategories ?? [],
                IsLocal = manifest.ResolvedLocality == PluginLocality.Local
            });
            return true;
        }
    }

    /// <summary>Whether a built-in plugin uses this identifier, compared ignoring case.</summary>
    public bool IsBuiltIn(string pluginId)
    {
        lock (_sync) return BuiltInSlot(pluginId) is not null;
    }

    // Callers hold _sync.
    private Slot? BuiltInSlot(string pluginId) =>
        _slots.Values.FirstOrDefault(slot => slot.BuiltIn is not null && string.Equals(slot.Id, pluginId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Restores only explicit saved enablement. Missing preferences never activate a package.</summary>
    public async Task InitializeAsync()
    {
        if (!store.Initialized) throw new InvalidOperationException("Initialize plugin storage before the runtime.");
        var refresh = false;
        lock (_sync) _startupPass = true;
        try { await ActivateSavedPackagesAsync(); }
        finally { lock (_sync) { _startupPass = false; refresh = _refreshAfterStartup; _refreshAfterStartup = false; } }
        // A package that reported a change while it activated is read again, once for the whole pass; that refresh
        // announces the pass.
        if (refresh) await RefreshCapabilitiesAsync();
        else NotifyChanged();
    }

    private async Task ActivateSavedPackagesAsync()
    {
        // Built-in plugins start enabled; only the user's explicit choice turns one off.
        Slot[] builtIns;
        lock (_sync) builtIns = _slots.Values.Where(slot => slot.BuiltIn is not null).ToArray();
        foreach (var slot in builtIns)
        {
            try
            {
                if (slot.Services.GetSetting<bool?>("Enabled") != false) await SetEnabledAsync(slot.Id, true, BuiltInStartup);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { lock (_sync) slot.Error = "Plugin enablement could not be loaded: " + ex.GetType().Name; }
        }
        foreach (var (package, directory) in store.InspectInstalled())
        {
            if (package.Manifest is not { } manifest) continue;
            if (ownsPlugin?.Invoke(manifest.Id) == false) continue;
            // A package never takes the identifier of a built-in plugin; none of its code runs.
            if (IsBuiltIn(manifest.Id)) continue;
            // A package policy does not allow is never loaded; its slot only carries the reason.
            var refused = Policy.PackageRefusal(manifest.Id, PluginLocalityMap.ToContentLocality(manifest.ResolvedLocality), manifest.ResolvedCategories);
            Slot slot;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (!_slots.TryGetValue(manifest.Id, out slot!))
                    _slots.Add(manifest.Id, slot = new(manifest.Id, new RuntimePluginHostServices(createServices(manifest.Id), QueueRefresh)));
                slot.Locality = PluginLocalityMap.ToContentLocality(manifest.ResolvedLocality);
                slot.Categories = manifest.ResolvedCategories ?? [];
                slot.Error = package.Error ?? refused;
                slot.PolicyRefused = package.Error is null && refused is not null;
            }
            if (package.Error is not null || refused is not null) continue;
            try
            {
                // Each activation reads only its own package's capabilities; subscribers hear of the whole pass once below.
                if (slot.Services.GetSetting<bool?>("Enabled") == true)
                {
                    var activation = System.Diagnostics.Stopwatch.StartNew();
                    await SetEnabledAsync(slot.Id, true, new(directory, package));
                    PluginHostDiagnostics.Write($"startup.plugin plugin={slot.Id} delayMs={activation.ElapsedMilliseconds}");
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { lock (_sync) slot.Error = "Plugin enablement could not be loaded: " + ex.GetType().Name; }
        }
    }

    /// <summary>
    /// Enables a verified installed package, or cancels and drains it before disabling.
    /// Returns a visible error; failed persistence does not report a changed preference.
    /// </summary>
    public Task<string?> SetEnabledAsync(string pluginId, bool enabled) => SetEnabledAsync(pluginId, enabled, null);

    // A startup activation reuses the inventory's inspection of the same directory, reads only its own package's
    // capabilities into the index and leaves the change notification to the end of the startup pass.
    private async Task<string?> SetEnabledAsync(string pluginId, bool enabled, StartupPackage? startup)
    {
        if (ownsPlugin?.Invoke(pluginId) == false) return "This package is managed by its existing runtime owner.";
        Slot slot;
        long generation;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(pluginId, out slot!))
            {
                if (BuiltInSlot(pluginId) is not null) return BuiltInIdentifierTaken;
                if (!store.IsInstalled(pluginId)) return "This plugin is not installed.";
                _slots.Add(pluginId, slot = new(pluginId, new RuntimePluginHostServices(createServices(pluginId), QueueRefresh)));
            }
            if (enabled && slot.Accepting) return null;
            // Policy is checked before any code of the package loads; disabling is always allowed.
            if (enabled && PackageRefusal(pluginId) is { } refused) { slot.Error = refused; slot.PolicyRefused = true; return refused; }
            generation = ++slot.Generation;
            slot.Accepting = false;
            CancelRequest(slot);
        }
        await _gate.WaitAsync();
        try
        {
            lock (_sync) if (_disposed || slot.Generation != generation) return "This plugin operation was superseded.";
            if (!enabled)
            {
                try { slot.Services.SetSetting("Enabled", false); }
                catch
                {
                    lock (_sync) slot.Accepting = slot.Package is not null && !_disposed && slot.Generation == generation;
                    throw;
                }
                var old = slot.Package; slot.Package = null;
                try { Publish(BuildIndex()); }
                catch { Publish(new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), [], [])); throw; }
                finally { if (old is not null) await ReleasePackageAsync(slot, old); }
                lock (_sync) { slot.Error = null; slot.PolicyRefused = false; slot.Stopping = false; }
                return null;
            }
            if (slot.BuiltIn is { } builtIn) return await EnableBuiltInAsync(slot, builtIn, generation, startup);
            var directory = store.Resolve(pluginId); // Inventory paths are display identities, not loadable directories.
            // Installed package directories never change, so the startup pass's inspection of the same one still holds.
            var inspection = startup is { Inspection: { } inspected } && startup.Directory == directory
                ? inspected : PortablePluginInventory.Inspect(directory, hostVersion);
            if (inspection.Error is { } invalid) throw new InvalidDataException(invalid);
            if (inspection.Manifest?.Id != pluginId) throw new InvalidDataException("Installed package identity does not match its registration.");
            // Judged again with the manifest on disk and the policy of this moment, before any package code loads:
            // the wait for the gate may have outlasted a policy change. A package still held from an earlier
            // activation is released rather than kept beside the refusal.
            var locality = PluginLocalityMap.ToContentLocality(inspection.Manifest.ResolvedLocality);
            var categories = inspection.Manifest.ResolvedCategories ?? [];
            lock (_sync) { slot.Locality = locality; slot.Categories = categories; }
            if (Policy.PackageRefusal(pluginId, locality, categories) is { } refusedPackage)
            {
                var stale = slot.Package; slot.Package = null;
                lock (_sync) { slot.Error = refusedPackage; slot.PolicyRefused = true; }
                if (stale is not null) { try { Publish(BuildIndex()); } finally { await ReleasePackageAsync(slot, stale); } }
                return refusedPackage;
            }
            var loadedHere = slot.Package is null;
            var package = slot.Package ?? await PortablePluginPackage.LoadAsync(directory, inspection.Manifest, slot.Services, hostVersion);
            // Judged once more after activation: a policy that changed during the await releases the package
            // instead of publishing it.
            if (Policy.PackageRefusal(pluginId, locality, categories) is { } refusedAfterLoad)
            {
                slot.Package = null;
                lock (_sync) { slot.Error = refusedAfterLoad; slot.PolicyRefused = true; }
                await ReleasePackageAsync(slot, package);
                return refusedAfterLoad;
            }
            slot.Package = package;
            slot.Directory = directory;
            // Locality is authoritative; the legacy flag only feeds it for manifests that predate the field.
            slot.IsLocal = inspection.Manifest.ResolvedLocality == PluginLocality.Local;
            // A mark left by a superseded policy unload must not hide this activation from the index.
            lock (_sync) slot.Stopping = false;
            try
            {
                var next = BuildIndex(startup is null ? null : slot);
                lock (_sync)
                {
                    if (_disposed || slot.Generation != generation) throw new OperationCanceledException("Plugin activation was superseded.");
                    // Judged a last time as part of the publication, under the same lock the policy pass takes: a
                    // package refused in the meantime is released below instead of published.
                    if (SlotRefusal(slot) is { } refusedAtPublish) throw new ManagedPolicyDeniedException("plugin", refusedAtPublish);
                    slot.Services.SetSetting("Enabled", true);
                    slot.Accepting = true;
                    slot.Stopping = false;
                    slot.Error = null;
                    slot.PolicyRefused = false;
                    _index = next;
                }
            }
            catch
            {
                slot.Package = null;
                if (loadedHere) await ReleasePackageAsync(slot, package);
                else slot.Package = package;
                throw;
            }
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var message = ex is CapabilityCollisionException or ManagedPolicyDeniedException ? ex.Message : "Plugin operation failed: " + ex.GetType().Name;
            lock (_sync) { slot.Error = message; slot.PolicyRefused = ex is ManagedPolicyDeniedException; }
            return message;
        }
        finally { _gate.Release(); if (startup is null) NotifyChanged(); }
    }

    /// <summary>Why an installed package cannot use an identifier: a built-in plugin uses it already.</summary>
    public const string BuiltInIdentifierTaken = "This identifier belongs to an engine that is part of TypeWhisper.";

    // The enable path of a built-in plugin, with the gate held: there is no package directory to inspect, and the
    // instance stays the same across activations.
    private async Task<string?> EnableBuiltInAsync(Slot slot, ITypeWhisperPlugin plugin, long generation, StartupPackage? startup)
    {
        if (SlotRefusal(slot) is { } refused)
        {
            var stale = slot.Package; slot.Package = null;
            lock (_sync) { slot.Error = refused; slot.PolicyRefused = true; }
            if (stale is not null) { try { Publish(BuildIndex()); } finally { await ReleasePackageAsync(slot, stale); } }
            return refused;
        }
        var loadedHere = slot.Package is null;
        var package = slot.Package ?? await PortablePluginPackage.ActivateBuiltInAsync(plugin, slot.Services);
        if (SlotRefusal(slot) is { } refusedAfterLoad)
        {
            slot.Package = null;
            lock (_sync) { slot.Error = refusedAfterLoad; slot.PolicyRefused = true; }
            await ReleasePackageAsync(slot, package);
            return refusedAfterLoad;
        }
        slot.Package = package;
        lock (_sync) slot.Stopping = false;
        try
        {
            var next = BuildIndex(startup is null ? null : slot);
            lock (_sync)
            {
                if (_disposed || slot.Generation != generation) throw new OperationCanceledException("Plugin activation was superseded.");
                if (SlotRefusal(slot) is { } refusedAtPublish) throw new ManagedPolicyDeniedException("plugin", refusedAtPublish);
                slot.Services.SetSetting("Enabled", true);
                slot.Accepting = true;
                slot.Stopping = false;
                slot.Error = null;
                slot.PolicyRefused = false;
                _index = next;
            }
        }
        catch
        {
            slot.Package = null;
            if (loadedHere) await ReleasePackageAsync(slot, package);
            else slot.Package = package;
            throw;
        }
        // An engine may hold a model from before this activation; it is released after the idle time like any other.
        TouchBuiltInIdle(slot);
        return null;
    }

    private string? SlotRefusal(Slot slot) => slot.Categories is null
        ? Policy.PluginRefusal(slot.Id) : Policy.PackageRefusal(slot.Id, slot.Locality, slot.Categories);

    /// <summary>
    /// Re-evaluates the policy after it changed. A loaded package the policy now refuses is unloaded while its saved
    /// preference stays as it is; a package whose refusal was lifted loads again when that preference enables it.
    /// A running operation of a role the policy now refuses is cancelled; new calls are judged at their lease. One
    /// package that fails to unload does not stop enforcement for the others. Returns the IDs whose state changed.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReapplyPolicyAsync()
    {
        List<(Slot Slot, string? Refused, long? Marked)> slots;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // Every refused package stops accepting at once, before any unload waits for the gate: a queued call of
            // a later package then fails at its lease instead of running the package's code.
            slots = _slots.Values.Select(slot =>
            {
                var refused = SlotRefusal(slot);
                long? marked = null;
                if (refused is not null && slot.Package is not null)
                {
                    marked = ++slot.Generation;
                    slot.Accepting = false;
                    slot.Stopping = true;
                    CancelRequest(slot);
                }
                return (slot, refused, marked);
            }).ToList();
            CancelRefusedRoles();
        }
        // A worker may be downloading files for its device while it loads a model; that load starts again without them.
        // A graphics card that had to wait for a refusal is set up once it ends, unless its package is refused now.
        foreach (var (slot, refused, _) in slots)
        {
            IsolatedTranscriptionEngine[] isolated;
            lock (slot.Isolated) isolated = slot.Isolated.Values.ToArray();
            foreach (var engine in isolated) engine.ApplyDownloadRule(refused is not null);
        }
        var changed = new List<string>();
        foreach (var (slot, refused, marked) in slots)
        {
            if (refused is not null)
            {
                if (marked is { } generation)
                {
                    try { if (await UnloadMarkedAsync(slot, generation)) changed.Add(slot.Id); }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // The package is detached before its release can fail: the refusal stands and the others follow.
                        changed.Add(slot.Id);
                    }
                }
                lock (_sync) if (slot.Package is null && (slot.Error is null || slot.PolicyRefused)) { slot.Error = refused; slot.PolicyRefused = true; }
                continue;
            }
            bool reload;
            lock (_sync)
            {
                reload = slot.PolicyRefused && slot.Package is null;
                if (reload) { slot.PolicyRefused = false; slot.Error = null; }
            }
            if (!reload) continue;
            try
            {
                // A built-in plugin the policy refused at startup never saved its preference; it is enabled unless turned off.
                var enabled = slot.Services.GetSetting<bool?>("Enabled");
                if ((slot.BuiltIn is null ? enabled == true : enabled != false) && await SetEnabledAsync(slot.Id, true) is null) changed.Add(slot.Id);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { lock (_sync) slot.Error = "Plugin enablement could not be loaded: " + ex.GetType().Name; }
        }
        NotifyChanged();
        return changed;
    }

    /// <summary>
    /// Ends the model list refresh of every loaded package that runs one on its own (<see cref="AutomaticModelRefresh"/>).
    /// Waits for an activation in progress, which may have read the switch before it changed.
    /// </summary>
    public async Task StopAutomaticModelRefreshAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ITypeWhisperPlugin[] plugins;
            lock (_sync) plugins = [.. _slots.Values.Select(slot => slot.Package?.Plugin).OfType<ITypeWhisperPlugin>()];
            foreach (var plugin in plugins)
                try { AutomaticModelRefresh.Stop(plugin); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { PluginHostDiagnostics.Write("plugin.model-refresh.stop-failed", ex); }
        }
        finally { _gate.Release(); }
    }

    // Cancels the running request of a package whose active role the policy now refuses. A package that serves
    // several roles loses its current request even when the running role is still allowed; its next call is judged
    // again at the lease. Callers hold _sync.
    private void CancelRefusedRoles()
    {
        var policy = Policy;
        // A transcription may carry dictionary terms as a prompt, so the text rule cancels a running one as well.
        // Judged with the running request's model, so a pair that moved to another model cancels it.
        foreach (var (selectionId, role) in _index.Transcription)
            if (policy.TranscriptionRefusal(selectionId, role.Owner.Id, role.Owner.Locality, RunningModel(role.Owner.RunningTranscription, selectionId)) is not null
                || policy.TextTransferRefusal(role.Owner.Id, role.Owner.Locality) is not null)
                CancelRequest(role.Owner);
        foreach (var (selectionId, role) in _index.Llm)
            if (policy.LlmRefusal(selectionId, role.Owner.Id, role.Owner.Locality, RunningModel(role.Owner.RunningLlm, selectionId)) is not null)
                CancelRequest(role.Owner);
        // Diarization receives audio, so the audio rule cancels a running one.
        foreach (var role in _index.Diarization.Values.Where(role => policy.DiarizationRefusal(role.Owner.Id, role.Owner.Locality) is not null))
            CancelRequest(role.Owner);
        // A running model download stops once the download policy refuses it.
        if (policy.ModelDownloadRefusal() is not null)
            foreach (var slot in _slots.Values)
            {
                if (slot.Downloading) CancelRequest(slot);
                // Runs beside the package's requests, which go on.
                if (slot.Update is { } update) _ = ObserveCancellationAsync(update.Cancellation.CancelAsync());
            }
        // Text reaches processors, actions, speech and memory sources: judged by the activated plugin, since a
        // manifest need not declare categories.
        foreach (var slot in _slots.Values)
            if (slot.Package?.Plugin is IPostProcessorPlugin or IActionPlugin or ITtsProviderPlugin or IMemoryStoragePlugin or IDictationTargetPlugin
                && policy.TextTransferRefusal(slot.Id, slot.Locality) is not null)
                CancelRequest(slot);
    }

    private static string? RunningModel((string SelectionId, string? Model)? running, string selectionId) =>
        running is { } request && string.Equals(request.SelectionId, selectionId, StringComparison.OrdinalIgnoreCase) ? request.Model : null;

    // The disable path without the preference write for a slot ReapplyPolicyAsync marked: the user's choice
    // survives the policy. False when a newer operation superseded the mark or the policy allowed the package again
    // meanwhile.
    private async Task<bool> UnloadMarkedAsync(Slot slot, long generation)
    {
        await _gate.WaitAsync();
        try
        {
            string? refused;
            var kept = false;
            lock (_sync)
            {
                if (_disposed || slot.Generation != generation) return false;
                // Judged again under the gate: a policy that relaxed during the wait keeps the package running.
                refused = SlotRefusal(slot);
                slot.Stopping = false;
                if (refused is null) { slot.Accepting = slot.Package is not null; kept = true; }
                else { slot.Error = refused; slot.PolicyRefused = true; }
            }
            // A package kept after all is published again: an earlier unload may have left it out of the index.
            if (kept) { Publish(BuildIndex()); return false; }
            var old = slot.Package; slot.Package = null;
            try { Publish(BuildIndex()); }
            catch { Publish(new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), [], [])); throw; }
            finally { if (old is not null) await ReleasePackageAsync(slot, old); }
            return true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Uses a transcription role while its package is retained. Do not retain SDK references
    /// beyond the callback; cancellation and superseded results are checked before publication.
    /// </summary>
    public Task<T> UseTranscriptionAsync<T>(string selectionId,
        Func<ITranscriptionEnginePlugin, CancellationToken, Task<T>> use, CancellationToken cancellationToken = default)
    {
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(selectionId, out var role))
            {
                // A selection whose package the policy unloaded meanwhile reports the policy, not a missing provider.
                if (SelectionPackageRefusal(selectionId) is { } refusedPackage) throw new ManagedPolicyDeniedException("transcription", refusedPackage);
                throw new InvalidOperationException("Transcription provider is unavailable.");
            }
            owner = role.Owner;
        }
        // Checked before queuing and again once the lease is held, so a policy that arrived meanwhile still wins.
        // Under the lease the engine's selected model is known, so an enforced pair is checked completely.
        DenyTranscriptionIfRefused(selectionId, owner, null);
        string? model = null;
        return RefusedWhenPolicyCancelsAsync(UseAsync(owner, async token =>
        {
            if (!_index.Transcription.TryGetValue(selectionId, out var current) || current.Owner != owner)
                throw new InvalidOperationException("Transcription provider changed.");
            model = current.Engine.SelectedModelId;
            lock (_sync) owner.RunningTranscription = (selectionId, model);
            try
            {
                DenyTranscriptionIfRefused(selectionId, owner, model);
                return await NamingDownloadRefusalAsync(() => use(current.Engine, token)).ConfigureAwait(false);
            }
            finally
            {
                lock (_sync) owner.RunningTranscription = null;
                TouchBuiltInIdle(owner);
            }
        }, cancellationToken), () =>
        {
            DenyTranscriptionIfRefused(selectionId, owner, model);
            // The text rule cancels a transcription that may carry a prompt, so its reason is reported as well.
            DenyTextTransferIfRefused(owner, "transcription-prompt");
        }, cancellationToken);
    }

    private void DenyTranscriptionIfRefused(string selectionId, Slot owner, string? modelId)
    {
        if (Policy.TranscriptionRefusal(selectionId, owner.Id, owner.Locality, modelId) is { } refused)
            throw new ManagedPolicyDeniedException("transcription", refused);
    }

    private void DenyLlmIfRefused(string selectionId, Slot owner, string? modelId)
    {
        if (Policy.LlmRefusal(selectionId, owner.Id, owner.Locality, modelId) is { } refused)
            throw new ManagedPolicyDeniedException("llm", refused);
    }

    private void DenyTextTransferIfRefused(Slot owner, string capability)
    {
        if (Policy.TextTransferRefusal(owner.Id, owner.Locality) is { } refused)
            throw new ManagedPolicyDeniedException(capability, refused);
    }

    /// <summary>
    /// Uses an LLM role within its owning package's serialized request lifetime. With <paramref name="modelId"/> an
    /// enforced pair is judged completely, before the lease and while the request runs.
    /// </summary>
    public Task<T> UseLlmAsync<T>(string selectionId,
        Func<ILlmProviderPlugin, CancellationToken, Task<T>> use, CancellationToken cancellationToken = default, string? modelId = null)
        => UseLlmCoreAsync(selectionId, use, false, modelId, cancellationToken);

    /// <summary>Uses an LLM only when its active package declares local processing; never falls back to cloud.</summary>
    public Task<T> UseLocalLlmAsync<T>(string selectionId,
        Func<ILlmProviderPlugin, CancellationToken, Task<T>> use, CancellationToken cancellationToken = default, string? modelId = null)
        => UseLlmCoreAsync(selectionId, use, true, modelId, cancellationToken);

    private Task<T> UseLlmCoreAsync<T>(string selectionId,
        Func<ILlmProviderPlugin, CancellationToken, Task<T>> use, bool requireLocal, string? modelId, CancellationToken cancellationToken)
    {
        Slot owner;
        lock (_sync)
        {
            if (!_index.Llm.TryGetValue(selectionId, out var role)) throw new InvalidOperationException("LLM provider is unavailable.");
            owner = role.Owner;
        }
        DenyLlmIfRefused(selectionId, owner, modelId);
        return RefusedWhenPolicyCancelsAsync(UseAsync(owner, async token =>
        {
            if (!_index.Llm.TryGetValue(selectionId, out var current) || current.Owner != owner)
                throw new InvalidOperationException("LLM provider changed.");
            lock (_sync) owner.RunningLlm = (selectionId, modelId);
            try
            {
                DenyLlmIfRefused(selectionId, owner, modelId);
                if (requireLocal && !owner.IsLocal)
                    throw new InvalidOperationException("Choose a local LLM for alias suggestions.");
                await RestoreLocalLlmAsync(owner, current.Provider, token).ConfigureAwait(false);
                return await use(current.Provider, token).ConfigureAwait(false);
            }
            finally
            {
                lock (_sync) owner.RunningLlm = null;
                if (owner.Package?.Plugin is ILocalLlmModelManagement local) TouchLocalLlm(owner, local);
            }
        }, cancellationToken), () => DenyLlmIfRefused(selectionId, owner, modelId), cancellationToken);
    }

    /// <summary>Processes text only with the exact activation captured at operation start.</summary>
    public Task<string> ProcessTextAsync(PortablePostProcessor expected, string text,
        PostProcessingContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        Slot owner;
        lock (_sync)
        {
            if (!_index.PostProcessors.TryGetValue(expected.PluginId, out var role)
                || (role.Snapshot with { Generation = role.Owner.Generation }) != expected || !role.Owner.Accepting || role.Owner.Generation != expected.Generation)
            {
                // A processor whose package the policy unloaded meanwhile reports the policy, not a missing processor.
                if (PackageRefusal(expected.PluginId) is { } refusedPackage) throw new ManagedPolicyDeniedException("text-processor", refusedPackage);
                throw new InvalidOperationException("The captured text processor is no longer available.");
            }
            owner = role.Owner;
        }
        DenyTextTransferIfRefused(owner, "text-processor");
        return UseAsync(owner, async token =>
        {
            if (!_index.PostProcessors.TryGetValue(expected.PluginId, out var current)
                || current.Owner != owner || (current.Snapshot with { Generation = owner.Generation }) != expected || owner.Generation != expected.Generation)
                throw new InvalidOperationException("The captured text processor changed.");
            DenyTextTransferIfRefused(owner, "text-processor");
            try { return await current.Processor.ProcessAsync(text, context, token).ConfigureAwait(false); }
            // A cancellation the policy pass caused is reported as the refusal, so the transcript survives with the reason.
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { DenyTextTransferIfRefused(owner, "text-processor"); throw; }
        }, cancellationToken);
    }

    /// <summary>
    /// Invokes one manually selected action. Cancellation before invocation prevents it; after invocation,
    /// a confirmed result is preserved and an exception reports uncertain completion. No URL is opened or action retried.
    /// </summary>
    public Task<PortableActionOutcome> ExecuteActionAsync(PortablePluginAction expected, string text,
        ActionContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        Slot owner;
        lock (_sync)
        {
            if (!_index.Actions.TryGetValue(expected.PluginId, out var role) || !role.Owner.Accepting
                || (role.Snapshot with { Generation = role.Owner.Generation }) != expected)
                throw new InvalidOperationException("The selected action is no longer available.");
            owner = role.Owner;
        }
        DenyTextTransferIfRefused(owner, "action");
        return UseAsync(owner, async token =>
        {
            if (!_index.Actions.TryGetValue(expected.PluginId, out var current) || current.Owner != owner
                || (current.Snapshot with { Generation = owner.Generation }) != expected)
                throw new InvalidOperationException("The selected action changed before execution.");
            DenyTextTransferIfRefused(owner, "action");
            token.ThrowIfCancellationRequested();
            try
            {
                var result = await current.Action.ExecuteAsync(text, context, token).ConfigureAwait(false);
                return new PortableActionOutcome(result.Success ? PortableActionStatus.Succeeded : PortableActionStatus.Failed,
                    string.IsNullOrWhiteSpace(result.Message) ? result.Success ? "Action completed." : "The action reported a failure." : result.Message);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return new PortableActionOutcome(PortableActionStatus.CompletionUnknown,
                    "The action's completion could not be confirmed. Check its destination before running it again.");
            }
        }, cancellationToken, preserveCompletedResult: true);
    }

    /// <summary>
    /// Serializes host-rendered configuration with requests, including IApiKeyPlugin operations.
    /// The callback must not retain the plugin reference or activate/dispose the plugin itself.
    /// Set preserveCompletedResult for write operations whose completion metadata must survive late cancellation.
    /// Read-only snapshots may suppress the completion refresh to avoid notification feedback loops.
    /// </summary>
    public Task<T> UseConfigurationAsync<T>(string pluginId,
        Func<ITypeWhisperPlugin, CancellationToken, Task<T>> use, CancellationToken cancellationToken = default,
        bool preserveCompletedResult = false, bool refreshCapabilities = true)
    {
        Slot owner;
        lock (_sync)
        {
            if (!_slots.TryGetValue(pluginId, out var slot) || slot.Package is null) throw new InvalidOperationException("Enable this plugin first.");
            owner = slot;
        }
        return UseAsync(owner, token => use(owner.Package!.Plugin, token), cancellationToken, preserveCompletedResult, refreshCapabilities);
    }

    private async Task<T> UseAsync<T>(Slot slot, Func<CancellationToken, Task<T>> use, CancellationToken cancellationToken, bool preserveCompletedResult = false, bool refreshCapabilities = true)
    {
        long generation;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!slot.Accepting) throw new InvalidOperationException("This plugin is disabled or stopping.");
            generation = slot.Generation;
        }
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        CancellationTokenSource? request = null;
        try
        {
            lock (_sync)
            {
                if (_disposed || !slot.Accepting || generation != slot.Generation) throw new OperationCanceledException("Plugin selection changed.");
                // Every lease runs package code: the package itself is judged again once the gate is held, before the
                // role-specific rules of the operation.
                if (SlotRefusal(slot) is { } refused) throw new ManagedPolicyDeniedException("plugin", refused);
                request = slot.Request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            }
            var result = await use(request.Token).ConfigureAwait(false);
            if (!preserveCompletedResult)
            {
                request.Token.ThrowIfCancellationRequested();
                lock (_sync)
                    if (_disposed || !slot.Accepting || generation != slot.Generation) throw new OperationCanceledException("Plugin selection changed.");
            }
            return result;
        }
        finally
        {
            Task callbacks;
            lock (_sync) { slot.Request = null; callbacks = slot.CancellationCallbacks; slot.CancellationCallbacks = Task.CompletedTask; }
            await callbacks.ConfigureAwait(false);
            request?.Dispose();
            _gate.Release();
            if (refreshCapabilities) QueueRefresh();
        }
    }

    // A cancellation the policy pass caused is reported as the refusal, not as a plain cancellation. Wraps the whole
    // lease, so the lease's own check after the callback returned is covered as well; a cancellation by the caller
    // passes through unchanged.
    private static async Task<T> RefusedWhenPolicyCancelsAsync<T>(Task<T> lease, Action denyIfRefused, CancellationToken cancellationToken)
    {
        try { return await lease.ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { denyIfRefused(); throw; }
    }

    /// <summary>What a plugin's transcription worker last reported about how it runs, or null before a worker ran.</summary>
    public TranscriptionAccelerationStatus? IsolatedAccelerationStatus(string pluginId)
    {
        Slot? slot;
        lock (_sync) _slots.TryGetValue(pluginId, out slot);
        if (slot is null) return null;
        lock (slot.Isolated) return slot.Isolated.Values.Select(engine => engine.ReportedAccelerationStatus).FirstOrDefault(status => status is not null);
    }

    /// <summary>The device a plugin's loaded model runs on and why it is not the graphics card the user chose; null when it is.</summary>
    public string? DeviceInsteadOfChosen(string pluginId)
    {
        Slot? slot;
        lock (_sync) _slots.TryGetValue(pluginId, out slot);
        if (slot is null) return null;
        lock (slot.Isolated) return slot.Isolated.Values.Select(engine => engine.DeviceInsteadOfChosen).FirstOrDefault(text => text is not null);
    }

    /// <summary>Ends the plugin's transcription workers, which release their models and model files.</summary>
    public async Task StopTranscriptionWorkersAsync(string pluginId)
    {
        Slot? slot;
        lock (_sync) _slots.TryGetValue(pluginId, out slot);
        if (slot is null) return;
        IsolatedTranscriptionEngine[] isolated;
        lock (slot.Isolated) isolated = slot.Isolated.Values.ToArray();
        foreach (var engine in isolated) await engine.UnloadModelAsync().ConfigureAwait(false);
    }

    /// <summary>Refreshes capability indices after plugin notifications without invoking plugins under the state lock.</summary>
    public async Task RefreshCapabilitiesAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_sync) if (_disposed) return;
            Publish(BuildIndex());
            lock (_sync)
                foreach (var slot in _slots.Values.Where(slot => slot.CapabilityError)) { slot.Error = null; slot.CapabilityError = false; }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            lock (_sync)
            {
                foreach (var slot in _slots.Values.Where(slot => slot.Package is not null))
                {
                    slot.Error = ex is CapabilityCollisionException ? ex.Message : "Plugin capabilities could not be refreshed: " + ex.GetType().Name;
                    slot.CapabilityError = true;
                }
                _index = new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), [], []);
            }
        }
        finally { _gate.Release(); NotifyChanged(); }
    }

    // Reads the capabilities of every included package. With a package given, as in the startup pass, only that one
    // is read: a package the published index read for the same activation keeps its entries from there. A change
    // since that read asks for a refresh, which reads every package again once the startup pass has ended.
    private Index BuildIndex(Slot? only = null)
    {
        Slot[] slots;
        Index previous;
        // A package marked for a policy unload is left out: reading its capabilities would run its code.
        lock (_sync) { slots = _slots.Values.Where(slot => slot.Package is not null && !slot.Stopping).ToArray(); previous = _index; }
        var transcription = new Dictionary<string, TranscriptionRole>(StringComparer.OrdinalIgnoreCase);
        var llm = new Dictionary<string, LlmRole>(StringComparer.OrdinalIgnoreCase);
        var transcriptionSnapshots = new List<PortableTranscriptionProvider>();
        var llmSnapshots = new List<PortableLlmProvider>();
        var ttsSnapshots = new List<PortableTtsProvider>();
        var diarization = new Dictionary<string, DiarizationRole>(StringComparer.OrdinalIgnoreCase);
        var diarizationSnapshots = new List<PortableDiarizationProvider>();
        var postProcessors = new Dictionary<string, PostProcessorRole>(StringComparer.Ordinal);
        var actions = new Dictionary<string, ActionRole>(StringComparer.Ordinal);
        var dictationTargets = new Dictionary<string, DictationTargetRole>(StringComparer.Ordinal);
        var members = new Dictionary<Slot, PortablePluginPackage>();
        foreach (var slot in slots)
        {
            // Judged once more right before its capabilities are read: a package marked or refused since the slots
            // were captured contributes nothing, and its code is not called.
            bool skip;
            lock (_sync) skip = slot.Package is null || slot.Stopping || SlotRefusal(slot) is not null;
            if (skip) continue;
            var package = slot.Package!;
            members.Add(slot, package);
            if (only is not null && slot != only && previous.Members.GetValueOrDefault(slot) == package)
            {
                // Added through the same checks as a fresh read, so a collision with the package read now is still found.
                ttsSnapshots.AddRange(previous.TtsSnapshots.Where(item => item.PluginId == slot.Id));
                foreach (var reused in previous.DiarizationSnapshots.Where(item => item.PluginId == slot.Id))
                {
                    if (!diarization.TryAdd(reused.ProviderId, previous.Diarization[reused.ProviderId]))
                        throw new CapabilityCollisionException("Diarization capability identity collision: " + reused.ProviderId);
                    diarizationSnapshots.Add(reused);
                }
                if (previous.Actions.TryGetValue(slot.Id, out var reusedAction)) actions.Add(slot.Id, reusedAction);
                if (previous.PostProcessors.TryGetValue(slot.Id, out var reusedProcessor)) postProcessors.Add(slot.Id, reusedProcessor);
                if (previous.DictationTargets.TryGetValue(slot.Id, out var reusedTarget)) dictationTargets.Add(slot.Id, reusedTarget);
                foreach (var reused in previous.TranscriptionSnapshots.Where(item => item.PluginId == slot.Id))
                {
                    if (!transcription.TryAdd(reused.SelectionId, previous.Transcription[reused.SelectionId]))
                        throw new CapabilityCollisionException("Transcription capability identity collision or invalid owner: " + reused.SelectionId);
                    transcriptionSnapshots.Add(reused);
                }
                foreach (var reused in previous.LlmSnapshots.Where(item => item.PluginId == slot.Id))
                {
                    if (!llm.TryAdd(reused.SelectionId, previous.Llm[reused.SelectionId]))
                        throw new CapabilityCollisionException("LLM capability identity collision or invalid owner: " + reused.SelectionId);
                    llmSnapshots.Add(reused);
                }
                continue;
            }
            var plugin = package.Plugin;
            if (plugin is ITtsProviderPlugin tts && tts.SupportsPlaybackSelection)
                ttsSnapshots.Add(new(slot.Id, tts.ProviderDisplayName, tts.IsConfigured, Array.AsReadOnly(tts.AvailableVoices.ToArray())) { IsLocal = slot.IsLocal });
            if (plugin is IAudioDiarizationProvider diarizer)
            {
                var snapshot = DiarizationSnapshot(slot, diarizer);
                if (!diarization.TryAdd(snapshot.ProviderId, new(slot, diarizer)))
                    throw new CapabilityCollisionException("Diarization capability identity collision: " + snapshot.ProviderId);
                diarizationSnapshots.Add(snapshot);
            }
            if (plugin is IActionPlugin action)
            {
                if (action.PluginId != slot.Id || string.IsNullOrWhiteSpace(action.ActionId))
                    throw new CapabilityCollisionException("Action identity is invalid or does not match its package.");
                actions.Add(slot.Id, new(slot, action, new(slot.Id, action.ActionId, action.ActionName, action.PluginVersion, slot.Generation)));
            }
            if (plugin is IPostProcessorPlugin processor)
            {
                if (processor.PluginId != slot.Id)
                    throw new CapabilityCollisionException("Text processor identity does not match its package.");
                var snapshot = new PortablePostProcessor(slot.Id, processor.ProcessorName,
                    processor.PluginVersion, processor.Priority, slot.Generation);
                postProcessors.Add(slot.Id, new(slot, processor, snapshot));
            }
            if (plugin is IDictationTargetPlugin target)
            {
                if (target.PluginId != slot.Id)
                    throw new CapabilityCollisionException("Dictation target identity does not match its package.");
                var processes = (target.TargetProcessNames ?? []).Where(name => !string.IsNullOrWhiteSpace(name)).Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                dictationTargets.Add(slot.Id, new(slot, target, new(slot.Id, target.PluginName, Array.AsReadOnly(processes), slot.Generation)));
            }
            slot.ApiKeyConfigured = plugin is IApiKeyPlugin { IsConfigured: true };
            var engines = (plugin is ITranscriptionEnginePlugin direct ? new[] { direct } : [])
                .Concat(plugin is IAdditionalTranscriptionEnginesProvider additional ? additional.AdditionalTranscriptionEngines : [])
                .Distinct(ReferenceEqualityComparer.Instance).Cast<ITranscriptionEnginePlugin>();
            foreach (var engine in engines.Select(candidate => Isolate(slot, candidate)))
            {
                var id = engine.GetTranscriptionSelectionId();
                if (string.IsNullOrWhiteSpace(id) || engine.PluginId != slot.Id || !transcription.TryAdd(id, new(slot, engine)))
                    throw new CapabilityCollisionException("Transcription capability identity collision or invalid owner: " + id);
                lock (_sync) _selectionOwners[id] = slot.Id;
                transcriptionSnapshots.Add(new(slot.Id, id, engine.ProviderDisplayName, engine.IsConfigured,
                    engine.SelectedModelId, Array.AsReadOnly(engine.TranscriptionModels.ToArray()), engine.SupportsTranslation, engine is IPcmTranscriptionEnginePlugin,
                    Array.AsReadOnly(engine.SupportedLanguages.ToArray()), engine.ProviderId, LanguageHintTranscription.AcceptsLanguageHints(engine))
                    { ModelStates = CaptureModelStates(slot, id, engine), SupportsLocalLivePreview = engine.SupportsLocalLivePreview, SupportsStreaming = engine.SupportsStreaming && engine.SupportsStreamingCompletion,
                      SupportsDictionaryTerms = engine.SupportsDictionaryTerms, ModelsAreLanguagePacks = engine.ModelsAreLanguagePacks, Locality = slot.Locality });
            }
            var providers = (plugin is ILlmProviderPlugin directLlm ? new[] { directLlm } : [])
                .Concat(plugin is IAdditionalLlmProvidersProvider additionalLlm ? additionalLlm.AdditionalLlmProviders : [])
                .Distinct(ReferenceEqualityComparer.Instance).Cast<ILlmProviderPlugin>();
            foreach (var provider in providers)
            {
                var id = provider.GetLlmSelectionId();
                if (string.IsNullOrWhiteSpace(id) || provider.PluginId != slot.Id || !llm.TryAdd(id, new(slot, provider)))
                    throw new CapabilityCollisionException("LLM capability identity collision or invalid owner: " + id);
                lock (_sync) _selectionOwners[id] = slot.Id;
                // A remembered local model loads on the next request, so its provider stays selectable while released.
                var restorable = RestorableModel(slot, provider);
                var offered = restorable is null ? provider.SupportedModels.ToArray() : [restorable];
                var managed = plugin is ILocalLlmModelManagement local && ReferenceEquals(local, provider);
                llmSnapshots.Add(new(slot.Id, id, provider.ProviderName, provider.IsAvailable || restorable is not null, Array.AsReadOnly(offered))
                    { IsLocal = slot.IsLocal, Locality = slot.Locality, ManagesLocalModels = managed,
                      LoadableModels = managed ? LoadableLocalLlmModels((ILocalLlmModelManagement)plugin, offered) : [] });
            }
        }
        return new(transcription, llm, transcriptionSnapshots.ToArray(), llmSnapshots.ToArray())
            { PostProcessors = postProcessors, Actions = actions, TtsSnapshots = ttsSnapshots.ToArray(), DictationTargets = dictationTargets, Members = members,
              Diarization = diarization, DiarizationSnapshots = diarizationSnapshots.ToArray() };
    }

    private void Publish(Index index) { lock (_sync) _index = index; }

    // Callers hold _gate. The adapter is created once per activation so model state identities stay stable.
    private ITranscriptionEnginePlugin Isolate(Slot slot, ITranscriptionEnginePlugin engine)
    {
        // A built-in engine is part of the host; there is no package a worker could load.
        if (slot.BuiltIn is not null) return engine;
        lock (slot.Isolated) if (slot.Isolated.TryGetValue(engine, out var existing)) return existing;
        if (TranscriptionIsolation is not { } isolation || slot.Directory is null
            || isolation.TryIsolate(engine, slot.Directory, slot.Services) is not { } isolated) return engine;
        // The engine raises this while it, and perhaps this registry, holds its gate.
        isolated.DeviceChanged += () => _ = Task.Run(NotifyChanged);
        lock (slot.Isolated) slot.Isolated.Add(engine, isolated);
        return isolated;
    }

    // Ends the package's workers before its in-process instances are deactivated. Dictation target calls were
    // cancelled when the package stopped accepting; their code returns before the package is released.
    private async Task ReleasePackageAsync(Slot slot, PortablePluginPackage package)
    {
        await DictationTargetCallsReturnedAsync(slot).ConfigureAwait(false);
        slot.LocalLlmIdle?.Dispose();
        slot.LocalLlmIdle = null;
        slot.BuiltInIdle?.Dispose();
        slot.BuiltInIdle = null;
        IsolatedTranscriptionEngine[] isolated;
        lock (slot.Isolated) { isolated = slot.Isolated.Values.ToArray(); slot.Isolated.Clear(); }
        try
        {
            foreach (var engine in isolated)
                try { await engine.DisposeAsync(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        finally { await package.DisposeAsync(); }
    }
    private sealed class CapabilityCollisionException(string message) : Exception(message);
    /// <summary>
    /// Waits for the refresh that every operation queues when it ends. Until then <see cref="IsBusy"/> can be true, which
    /// refuses the next step of whoever ran the operation.
    /// </summary>
    public async Task WaitForRefreshAsync()
    {
        while (Volatile.Read(ref _refreshRequested) != 0 || Volatile.Read(ref _refreshRunning) != 0)
        {
            // A request left behind by the shutdown is never carried out.
            lock (_sync) if (_disposed) return;
            await _refresh.ConfigureAwait(false);
            await Task.Yield();
        }
    }

    private void QueueRefresh()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_startupPass) { _refreshAfterStartup = true; return; }
        }
        Interlocked.Exchange(ref _refreshRequested, 1);
        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0) return;
        _refresh = Task.Run(async () =>
        {
            try { while (Interlocked.Exchange(ref _refreshRequested, 0) != 0) await RefreshCapabilitiesAsync(); }
            finally
            {
                Interlocked.Exchange(ref _refreshRunning, 0);
                if (Volatile.Read(ref _refreshRequested) != 0) QueueRefresh();
            }
        });
    }
    private static void CancelRequest(Slot slot)
    {
        if (slot.Request is { IsCancellationRequested: false } request)
            slot.CancellationCallbacks = ObserveCancellationAsync(request.CancelAsync());
        CancelDictationTargetCalls(slot);
    }
    private static async Task ObserveCancellationAsync(Task task)
    {
        try { await task.ConfigureAwait(false); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }
    private void NotifyChanged()
    {
        foreach (var subscriber in Changed?.GetInvocationList() ?? [])
            try { ((Action)subscriber)(); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    /// <summary>Stops new calls, cancels and drains existing calls, then releases all packages once.</summary>
    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var slot in _slots.Values) { slot.Accepting = false; ++slot.Generation; CancelRequest(slot); }
        }
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var slot in _slots.Values)
            {
                var package = slot.Package; slot.Package = null;
                if (package is not null)
                    try { await ReleasePackageAsync(slot, package); } catch (Exception ex) when (ex is not OutOfMemoryException) { slot.Error = "Plugin shutdown failed: " + ex.GetType().Name; }
            }
            Publish(new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), [], []));
        }
        finally { _gate.Release(); NotifyChanged(); }
    }
}
