using System.Runtime.CompilerServices;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

/// <summary>A detached model state bound to an exact package activation and engine instance.</summary>
public sealed record PortableDownloadableModel(string PluginId, string SelectionId, string Version, long Generation,
    Guid EngineIdentity, string ModelId, string DisplayName, string? SizeDescription, bool SupportsDownload,
    bool Downloaded, IReadOnlyList<PluginModelDownloadRequirement> Requirements)
{
    /// <summary>Whether the engine explicitly supports removing individual downloaded models.</summary>
    public bool SupportsRemoval { get; init; }
    /// <summary>Why removal is currently blocked: an unsupported provider or a model a request override uses.</summary>
    public string? RemovalBlockedReason { get; init; }
    /// <summary>How many bytes a newer version of the downloaded model takes, or null when there is none.</summary>
    public long? UpdateBytes { get; init; }
    /// <summary>What the newer version does better, in the plugin's own words.</summary>
    public string? UpdateSummary { get; init; }
}

public sealed partial class PortablePluginRuntimeRegistry
{
    private sealed class ModelEngineIdentity
    {
        internal readonly Guid Value = Guid.NewGuid();
        // The SDK has no loaded-model query. Even a failed or canceled load can retain native resources.
        internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> PossiblyLoaded = new(StringComparer.Ordinal);
        // The model the plugin reported before a request override replaced it; set and cleared under the package lease.
        internal string? SavedDuringOverride;
        // Whether a request override is applied; the saved model above can be null while one is.
        internal bool Overriding;
    }
    private readonly ConditionalWeakTable<ITranscriptionEnginePlugin, ModelEngineIdentity> _modelEngineIdentities = new();

    /// <summary>Reads actual model and prerequisite states under a lease, including providers that are not yet ready.</summary>
    public Task<IReadOnlyList<PortableDownloadableModel>> GetModelStatesAsync(string selectionId,
        CancellationToken cancellationToken = default)
    {
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(selectionId, out var role))
                throw new InvalidOperationException("The model provider is unavailable.");
            owner = role.Owner;
        }
        return UseAsync<IReadOnlyList<PortableDownloadableModel>>(owner, token =>
        {
            token.ThrowIfCancellationRequested();
            if (!_index.Transcription.TryGetValue(selectionId, out var role) || role.Owner != owner)
                throw new InvalidOperationException("The model provider changed.");
            return Task.FromResult(CaptureModelStates(owner, selectionId, role.Engine));
        }, cancellationToken);
    }

    /// <summary>Updates a model download credential under the captured activation lease. Null clears it; the result then has no message.</summary>
    public Task<PluginModelDownloadRequirementResult> UpdateModelDownloadCredentialAsync(
        PortableDownloadableModel expected, string requirementId, string? credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role) || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider is no longer available.");
            owner = role.Owner;
        }
        return UseAsync(owner, async token =>
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role) || role.Owner != owner
                || !MatchesModelOwner(role, expected) || role.Engine.PluginVersion != expected.Version
                || !role.Engine.TranscriptionModels.Any(model => model.Id == expected.ModelId))
                throw new InvalidOperationException("The captured model provider changed.");
            var providers = new[] { owner.Package!.Plugin as IModelDownloadRequirementsProvider, role.Engine as IModelDownloadRequirementsProvider }
                .Where(provider => provider is not null).Distinct().Where(provider => provider!.ModelDownloadRequirements.Any(requirement =>
                    requirement.ModelId == expected.ModelId && requirement.Id == requirementId
                    && requirement.Kind == PluginModelDownloadRequirementKind.Credential)).ToArray();
            if (providers.Length != 1) throw new InvalidOperationException("The download credential requirement changed.");
            token.ThrowIfCancellationRequested();
            if (credential is not null)
                return await providers[0]!.SaveModelDownloadCredentialAsync(expected.ModelId, requirementId, credential, token).ConfigureAwait(false);
            await providers[0]!.ClearModelDownloadCredentialAsync(expected.ModelId, requirementId, token).ConfigureAwait(false);
            if (providers[0]!.ModelDownloadRequirements.Any(requirement => requirement.ModelId == expected.ModelId
                && requirement.Id == requirementId && requirement.Kind == PluginModelDownloadRequirementKind.Credential && requirement.IsSatisfied))
                return new PluginModelDownloadRequirementResult(false);
            return new PluginModelDownloadRequirementResult(true);
        }, cancellationToken, preserveCompletedResult: true);
    }

    private IReadOnlyList<PortableDownloadableModel> CaptureModelStates(Slot owner, string selectionId, ITranscriptionEnginePlugin engine)
    {
        var requirements = ReadModelRequirements(owner, engine);
        var identity = _modelEngineIdentities.GetValue(engine, static _ => new()).Value;
        return Array.AsReadOnly(engine.TranscriptionModels.Select(model => new PortableDownloadableModel(owner.Id,
            selectionId, engine.PluginVersion, owner.Generation, identity, model.Id, model.DisplayName,
            model.SizeDescription, engine.SupportsModelDownload, engine.IsModelDownloaded(model.Id),
            Array.AsReadOnly(requirements.Where(item => item.ModelId == model.Id).ToArray()))
            { SupportsRemoval = engine.SupportsModelRemoval, RemovalBlockedReason = RemovalBlock(owner, engine, model.Id),
                UpdateBytes = engine.ModelUpdateBytes(model.Id), UpdateSummary = engine.ModelUpdateSummary(model.Id) }).ToArray());
    }

    private string? RemovalBlock(Slot owner, ITranscriptionEnginePlugin engine, string modelId)
    {
        lock (_sync) if (owner.Update?.ModelId == modelId) return "A newer version of this model is being downloaded. Cancel that first.";
        if (!engine.SupportsModelRemoval) return "This provider does not support removing model files.";
        // A request override uses the reported model and returns to the saved one when it ends.
        if (_modelEngineIdentities.TryGetValue(engine, out var identity) && identity.Overriding
            && (engine.SelectedModelId == modelId || identity.SavedDuringOverride == modelId))
            return "A request is using this model. Try again when it finishes.";
        return null;
    }

    /// <summary>
    /// Removes an explicitly captured model under its exact package lease. A selected or possibly loaded model is
    /// unloaded first; whether the plugin keeps it selected is up to the plugin, and without its files the provider
    /// is no longer ready. Cancellation drains the actual plugin operation; it does not guarantee that partially
    /// removed files can be restored.
    /// </summary>
    public Task RemoveModelAsync(PortableDownloadableModel expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role) || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider is no longer available.");
            owner = role.Owner;
        }
        return UseAsync(owner, async token =>
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role)
                || role.Owner != owner || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider changed.");
            var engine = role.Engine;
            if (engine.PluginVersion != expected.Version)
                throw new InvalidOperationException("The captured model provider version changed.");
            if (!engine.TranscriptionModels.Any(model => model.Id == expected.ModelId))
                throw new InvalidOperationException("The model is no longer available.");
            if (RemovalBlock(owner, engine, expected.ModelId) is { } blocked)
                throw new InvalidOperationException(blocked);
            token.ThrowIfCancellationRequested();
            // The SDK has no loaded-model query, and even a failed or canceled load can retain native resources. A
            // selected model can also load lazily on the next transcription. Both are released before their files go.
            var identity = _modelEngineIdentities.GetValue(engine, static _ => new());
            if (engine.SelectedModelId == expected.ModelId || identity.PossiblyLoaded.ContainsKey(expected.ModelId))
            {
                await engine.UnloadModelAsync().ConfigureAwait(false);
                identity.PossiblyLoaded.Clear();
                token.ThrowIfCancellationRequested();
            }
            if (engine.IsModelDownloaded(expected.ModelId))
                await engine.RemoveModelAsync(expected.ModelId, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (engine.IsModelDownloaded(expected.ModelId))
                throw new InvalidOperationException("The plugin did not confirm that the model files were removed. Refresh model status before trying again.");
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// Downloads an explicitly captured model under its package lease. Rechecks prerequisites and actual files;
    /// never selects or loads a model. Cancellation drains the plugin and rejects its late result.
    /// </summary>
    public Task DownloadModelAsync(PortableDownloadableModel expected, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (Policy.ModelDownloadRefusal() is { } refused) throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("model-download", refused);
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role)
                || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider is no longer available.");
            owner = role.Owner;
        }
        return RefusedWhenPolicyCancelsAsync(UseAsync(owner, async token =>
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role)
                || role.Owner != owner || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider changed.");
            var engine = role.Engine;
            if (engine.PluginVersion != expected.Version)
                throw new InvalidOperationException("The captured model provider version changed.");
            if (!engine.SupportsModelDownload || !engine.TranscriptionModels.Any(model => model.Id == expected.ModelId))
                throw new InvalidOperationException("This model is not available for download.");
            if (ReadModelRequirements(owner, engine).Any(item => item.ModelId == expected.ModelId && item.IsRequired && !item.IsSatisfied))
                throw new InvalidOperationException("Complete this model's required configuration before downloading.");
            token.ThrowIfCancellationRequested();
            using var reports = new ModelDownloadProgress(progress, token);
            // Marked before the final check, so a policy pass between the check and the download finds and cancels it.
            lock (_sync) owner.Downloading = true;
            try
            {
                // Rechecked under the lease: a policy that changed during the wait wins before any byte is downloaded.
                if (Policy.ModelDownloadRefusal() is { } refusedNow) throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("model-download", refusedNow);
                if (!engine.IsModelDownloaded(expected.ModelId))
                    await engine.DownloadModelAsync(expected.ModelId, reports, token).ConfigureAwait(false);
            }
            finally
            {
                lock (_sync) owner.Downloading = false;
                // A built-in engine may load the model it downloaded; it is released after the idle time like any other.
                TouchBuiltInIdle(owner);
            }
            token.ThrowIfCancellationRequested();
            if (!engine.IsModelDownloaded(expected.ModelId))
                throw new InvalidOperationException("The plugin did not confirm that the model was downloaded.");
            return true;
        }, cancellationToken), () =>
        {
            // A cancellation the policy pass caused is reported as the refusal, not as a cancelled download.
            if (Policy.ModelDownloadRefusal() is { } refusedMeanwhile)
                throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("model-download", refusedMeanwhile);
        }, cancellationToken);
    }

    /// <summary>
    /// Downloads the newer version of a captured model beside the queue that serializes other plugin calls, so neither a
    /// transcription nor another model waits for it. The installed version stays in use until
    /// <see cref="FinishModelUpdateAsync"/>. Disabling or unloading the package cancels the download, and its release waits
    /// until the plugin returned.
    /// </summary>
    public async Task DownloadModelUpdateAsync(PortableDownloadableModel expected, IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        TranscriptionRole? role;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationToken lifetime;
        lock (_sync)
        {
            if (_disposed || !_index.Transcription.TryGetValue(expected.SelectionId, out role) || !MatchesModelOwner(role, expected)
                || !role.Owner.Accepting || role.Owner.Stopping)
                throw new InvalidOperationException("The captured model provider is no longer available.");
            if (role.Owner.Update is not null) throw new InvalidOperationException("Another newer version is already being downloaded.");
            if (SlotRefusal(role.Owner) is { } refusedPackage) throw new ManagedPolicyDeniedException("plugin", refusedPackage);
            // Judged and published under one lock, so a policy pass either is seen here or finds the download to cancel.
            if (Policy.ModelDownloadRefusal() is { } refused) throw new ManagedPolicyDeniedException("model-download", refused);
            role.Owner.Update = (expected.ModelId, request);
            role.Owner.TargetCalls++;
            lifetime = role.Owner.TargetLifetime.Token;
        }
        try
        {
            using var running = CancellationTokenSource.CreateLinkedTokenSource(request.Token, lifetime);
            using var reports = new ModelDownloadProgress(progress, running.Token);
            // CancelAsync reaches the linked token a moment later than its sources.
            bool Ended() => cancellationToken.IsCancellationRequested || request.IsCancellationRequested || lifetime.IsCancellationRequested;
            // Plugins read files before they first wait, which is not for the caller's thread.
            try { await Task.Run(() => role.Engine.DownloadModelUpdateAsync(expected.ModelId, reports, running.Token), running.Token).ConfigureAwait(false); }
            // HttpClient reports a timeout as a cancellation nobody asked for.
            catch (OperationCanceledException ex) when (!Ended()) { throw new TimeoutException(ex.Message, ex); }
            if (Ended()) throw new OperationCanceledException();
            if (role.Engine.ModelUpdateBytes(expected.ModelId) is not null)
                throw new InvalidOperationException("The plugin did not confirm that the newer version was downloaded.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Policy.ModelDownloadRefusal() is { } refusedMeanwhile)
        { throw new ManagedPolicyDeniedException("model-download", refusedMeanwhile); }
        finally
        {
            lock (_sync) role.Owner.Update = null;
            ExitDictationTarget(role.Owner);
            QueueRefresh();
        }
    }

    /// <summary>
    /// Takes the newer version of a captured model into use, under the package lease: a loaded model is loaded again, and
    /// the files it replaces are deleted.
    /// </summary>
    public Task FinishModelUpdateAsync(PortableDownloadableModel expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role) || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider is no longer available.");
            owner = role.Owner;
        }
        return UseAsync(owner, async token =>
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role) || role.Owner != owner || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider changed.");
            await role.Engine.FinishModelUpdateAsync(expected.ModelId, token).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// Explicitly selects the captured model under its exact activation lease. Local assets must already exist;
    /// loading is drained on cancellation and a canceled load cannot publish a model selection.
    /// </summary>
    public Task SelectModelAsync(PortableDownloadableModel expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role)
                || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider is no longer available.");
            owner = role.Owner;
        }
        // An enforced pair fixes the selection: another model of the required provider, or any model of another
        // provider, cannot become the selection.
        DenyTranscriptionIfRefused(expected.SelectionId, owner, expected.ModelId);
        return UseAsync(owner, async token =>
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role)
                || role.Owner != owner || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider changed.");
            DenyTranscriptionIfRefused(expected.SelectionId, owner, expected.ModelId);
            var engine = role.Engine;
            if (engine.PluginVersion != expected.Version)
                throw new InvalidOperationException("The captured model provider version changed.");
            if (!engine.TranscriptionModels.Any(model => model.Id == expected.ModelId))
                throw new InvalidOperationException("The selected model is no longer available.");
            token.ThrowIfCancellationRequested();
            if (engine.SupportsModelDownload)
            {
                if (!engine.IsModelDownloaded(expected.ModelId))
                    throw new InvalidOperationException("Download this model before selecting it.");
                _modelEngineIdentities.GetValue(engine, static _ => new()).PossiblyLoaded.TryAdd(expected.ModelId, 0);
                try { await NamingDownloadRefusalAsync(() => LoadAsync(engine, expected.ModelId, token)).ConfigureAwait(false); }
                finally { TouchBuiltInIdle(owner); }
            }
            else if (!engine.IsConfigured)
                throw new InvalidOperationException("Complete the provider configuration before selecting this model.");
            token.ThrowIfCancellationRequested();
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var current)
                || current.Owner != owner || !MatchesModelOwner(current, expected))
                throw new OperationCanceledException("The selected model provider changed during loading.", token);
            token.ThrowIfCancellationRequested();
            // A pair enforced during the load is judged before the plugin saves the selection.
            DenyTranscriptionIfRefused(expected.SelectionId, owner, expected.ModelId);
            // The package lease remains held. SDK code may notify or wait for a worker that reads registry state;
            // never call it under _sync. UseAsync drains and rejects results superseded by concurrent disable.
            // Engines that persist the selection asynchronously no longer block a thread here.
            await engine.SelectModelAsync(expected.ModelId, token).ConfigureAwait(false);
            // A selection ends any request override, so the model saved before it needs no protection any longer.
            if (_modelEngineIdentities.TryGetValue(engine, out var identity)) { identity.SavedDuringOverride = null; identity.Overriding = false; }
            return true;
        }, cancellationToken);
    }

    private static async Task<bool> LoadAsync(ITranscriptionEnginePlugin engine, string modelId, CancellationToken ct, bool forRequest = false)
    {
        await (forRequest && engine is IsolatedTranscriptionEngine isolated ? isolated.LoadModelForRequestAsync(modelId, ct) : engine.LoadModelAsync(modelId, ct)).ConfigureAwait(false);
        return true;
    }

    // A plugin in the app process that asks PluginHostSettings.ModelDownloadRefusal fails with the host's own text. That
    // text is the policy's, so it is reported as one; any other message stays the plugin's.
    private async Task<T> NamingDownloadRefusalAsync<T>(Func<Task<T>> use)
    {
        try { return await use().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not ManagedPolicyDeniedException && Policy.ModelDownloadRefusal() is { } refused && ex.Message == refused)
        { throw new ManagedPolicyDeniedException("model-download", refused); }
    }

    /// <summary>Whether the provider can use a model for one request without saving it (<see cref="ITranscriptionModelOverride"/>).</summary>
    public bool SupportsModelOverride(string selectionId)
    {
        lock (_sync) return _index.Transcription.TryGetValue(selectionId, out var role) && role.Owner.Accepting && ModelOverrideOf(role.Engine) is not null;
    }

    /// <summary>
    /// Uses the captured model for the provider's transcriptions without saving it, under the checks of
    /// <see cref="SelectModelAsync"/>; local assets must already exist. A failed or canceled load clears the
    /// override again. <see cref="ClearModelOverrideAsync"/> returns to the user's saved model.
    /// </summary>
    public async Task OverrideModelAsync(PortableDownloadableModel expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role)
                || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider is no longer available.");
            owner = role.Owner;
        }
        DenyTranscriptionIfRefused(expected.SelectionId, owner, expected.ModelId);
        var applied = false;
        try { await UseAsync(owner, async token =>
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role)
                || role.Owner != owner || !MatchesModelOwner(role, expected))
                throw new InvalidOperationException("The captured model provider changed.");
            DenyTranscriptionIfRefused(expected.SelectionId, owner, expected.ModelId);
            var engine = role.Engine;
            var overriding = ModelOverrideOf(engine) ?? throw new NotSupportedException("This provider cannot use a model without saving it.");
            if (engine.PluginVersion != expected.Version)
                throw new InvalidOperationException("The captured model provider version changed.");
            if (!engine.TranscriptionModels.Any(model => model.Id == expected.ModelId))
                throw new InvalidOperationException("The selected model is no longer available.");
            if (engine.SupportsModelDownload && !engine.IsModelDownloaded(expected.ModelId))
                throw new InvalidOperationException("Download this model before selecting it.");
            if (!engine.SupportsModelDownload && !engine.IsConfigured)
                throw new InvalidOperationException("Complete the provider configuration before selecting this model.");
            token.ThrowIfCancellationRequested();
            // While the override is active the plugin reports the request's model as selected, so the saved model
            // is remembered here and stays protected from removal.
            var identity = _modelEngineIdentities.GetValue(engine, static _ => new());
            identity.SavedDuringOverride ??= engine.SelectedModelId;
            // Marked before the call, so a plugin that applies the override and then throws is cleared as well.
            applied = true; identity.Overriding = true;
            // The override comes before the load: an isolated engine copies a model its worker loaded into the
            // plugin's selection, which would save it, unless the plugin already reports that model.
            await overriding.SetModelOverrideAsync(expected.ModelId, token).ConfigureAwait(false);
            if (engine.SupportsModelDownload)
            {
                identity.PossiblyLoaded.TryAdd(expected.ModelId, 0);
                await NamingDownloadRefusalAsync(() => LoadAsync(engine, expected.ModelId, token, forRequest: true)).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var current)
                || current.Owner != owner || !MatchesModelOwner(current, expected))
                throw new OperationCanceledException("The selected model provider changed during loading.", token);
            DenyTranscriptionIfRefused(expected.SelectionId, owner, expected.ModelId);
            return true;
        }, cancellationToken).ConfigureAwait(false); }
        // Any failure once the override was applied, including a cancellation that the lease reports after the call
        // returned, clears it again.
        catch (Exception failure) when (applied)
        {
            try { await ClearModelOverrideAsync(expected, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception clearFailure) when (clearFailure is not OutOfMemoryException) { throw new AggregateException(failure, clearFailure); }
            throw;
        }
    }

    /// <summary>
    /// Ends an override from <see cref="OverrideModelAsync"/>, so the provider uses the user's saved model again.
    /// A package that was disabled, reloaded or updated meanwhile has no override left, and nothing happens.
    /// </summary>
    public async Task ClearModelOverrideAsync(PortableDownloadableModel expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        Slot owner;
        lock (_sync)
        {
            if (!_index.Transcription.TryGetValue(expected.SelectionId, out var role) || !MatchesModelOwner(role, expected)) return;
            owner = role.Owner;
        }
        try
        {
            await UseAsync(owner, async token =>
            {
                if (_index.Transcription.TryGetValue(expected.SelectionId, out var role) && role.Owner == owner
                    && MatchesModelOwner(role, expected) && ModelOverrideOf(role.Engine) is { } overriding)
                {
                    await overriding.SetModelOverrideAsync(null, token).ConfigureAwait(false);
                    if (_modelEngineIdentities.TryGetValue(role.Engine, out var identity)) { identity.SavedDuringOverride = null; identity.Overriding = false; }
                }
                return true;
            }, cancellationToken).ConfigureAwait(false);
        }
        // The activation ended while the clear waited for its lease, and the override ended with it.
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException && !cancellationToken.IsCancellationRequested
            && !IsActivation(owner, expected))
        {
            return;
        }
    }

    private bool IsActivation(Slot owner, PortableDownloadableModel expected)
    {
        lock (_sync) return _index.Transcription.TryGetValue(expected.SelectionId, out var role) && role.Owner == owner && MatchesModelOwner(role, expected);
    }

    // An isolated engine forwards the interface only when the plugin's own engine implements it.
    private static ITranscriptionModelOverride? ModelOverrideOf(ITranscriptionEnginePlugin engine) => engine switch
    {
        IsolatedTranscriptionEngine isolated => isolated.SupportsModelOverride ? isolated : null,
        ITranscriptionModelOverride overriding => overriding,
        _ => null
    };

    private sealed class ModelDownloadProgress(IProgress<double>? target, CancellationToken token) : IProgress<double>, IDisposable
    {
        private readonly object _sync = new();
        private bool _finished;
        public void Report(double value)
        {
            lock (_sync)
                if (!_finished && !token.IsCancellationRequested && double.IsFinite(value) && value >= 0 && value <= 1)
                    target?.Report(value);
        }
        public void Dispose() { lock (_sync) _finished = true; }
    }

    private bool MatchesModelOwner(TranscriptionRole role, PortableDownloadableModel expected) =>
        role.Owner.Accepting && role.Owner.Id == expected.PluginId && role.Owner.Generation == expected.Generation
        && _modelEngineIdentities.TryGetValue(role.Engine, out var identity)
        && identity.Value == expected.EngineIdentity;

    private static PluginModelDownloadRequirement[] ReadModelRequirements(Slot owner, ITranscriptionEnginePlugin engine)
    {
        var result = new List<PluginModelDownloadRequirement>();
        if (owner.Package!.Plugin is IModelDownloadRequirementsProvider packageRequirements)
            result.AddRange(packageRequirements.ModelDownloadRequirements);
        if (!ReferenceEquals(owner.Package.Plugin, engine) && engine is IModelDownloadRequirementsProvider engineRequirements)
            result.AddRange(engineRequirements.ModelDownloadRequirements);
        return result.ToArray();
    }
}
