using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginSDK.PortableFixture;

/// <summary>A portable multi-capability package used only by runtime ownership tests.</summary>
public class RuntimeProbePlugin : ITranscriptionEnginePlugin, ILlmProviderPlugin, IApiKeyPlugin,
    ITranscriptionEngineSelectionIdentity, IAdditionalTranscriptionEnginesProvider, IAdditionalLlmProvidersProvider, IPostProcessorPlugin, IActionPlugin, IModelDownloadRequirementsProvider
{
    private IPluginHostServices? _host;
    private bool _active;
    private readonly ExtraRole _extra;
    /// <summary>Creates the fixture's additional roles without activating them separately.</summary>
    public RuntimeProbePlugin() => _extra = new(this);
    /// <inheritdoc />
    public virtual string PluginId => "test.typewhisper.runtime";
    /// <inheritdoc />
    public string PluginName => "Runtime fixture";
    /// <inheritdoc />
    public string PluginVersion
    {
        get
        {
            if (_host?.GetSetting<bool>("VersionWorkerNotification") == true)
            {
                if (!Task.Run(_host.NotifyCapabilitiesChanged).Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Registry state was locked during a plugin version notification.");
            }
            return "1.0.0";
        }
    }
    /// <inheritdoc />
    public string ProviderId => PluginId;
    /// <inheritdoc />
    public string ProviderDisplayName => "Fixture transcription";
    /// <inheritdoc />
    public string ProviderName => "Fixture LLM";
    /// <inheritdoc />
    public string TranscriptionSelectionId => _host?.GetSetting<string>("SharedSelection") ?? PluginId;
    /// <inheritdoc />
    public bool IsConfigured => _active && _host?.GetSetting<bool>("NotReady") != true;
    /// <inheritdoc />
    public bool IsAvailable => _active;
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => [new("transcription", "Fixture transcription")];
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> SupportedModels => [new("llm", "Fixture LLM")];
    /// <inheritdoc />
    public string? SelectedModelId => _host?.GetSetting<bool>("NoSelectedModel") == true ? null : "transcription";
    /// <inheritdoc />
    public bool SupportsModelDownload => _host?.GetSetting<bool>("LocalModels") == true;
    /// <inheritdoc />
    public bool SupportsModelRemoval => _host?.GetSetting<bool>("ModelRemoval") == true;
    /// <inheritdoc />
    public async Task RemoveModelAsync(string modelId, CancellationToken ct)
    {
        _host!.SetSetting("removeCalls", _host.GetSetting<int>("removeCalls") + 1);
        await ProcessAsync("", "", "", ct);
        if (_host.GetSetting<bool>("RemoveThrows")) throw new IOException("private remove error");
        if (!_host.GetSetting<bool>("FilesRemainAfterRemove")) _host.SetSetting("Downloaded", false);
    }
    /// <inheritdoc />
    public bool IsModelDownloaded(string modelId) => !SupportsModelDownload || _host!.GetSetting<bool>("Downloaded");
    /// <inheritdoc />
    public async Task DownloadModelAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        _host!.SetSetting("downloadCalls", _host.GetSetting<int>("downloadCalls") + 1);
        progress?.Report(0.25);
        await ProcessAsync("", "", "", ct);
        if (_host.GetSetting<bool>("DownloadThrows")) throw new IOException("private download error");
        if (!_host.GetSetting<bool>("MissingAfterDownload")) _host.SetSetting("Downloaded", true);
        progress?.Report(1);
    }
    /// <inheritdoc />
    public long? ModelUpdateBytes(string modelId) => _host?.GetSetting<bool>("Updatable") == true ? 652_000_000 : null;
    /// <inheritdoc />
    public string? ModelUpdateSummary(string modelId) => ModelUpdateBytes(modelId) is null ? null : "Better.";
    /// <inheritdoc />
    public async Task DownloadModelUpdateAsync(string modelId, IProgress<double>? progress, CancellationToken ct)
    {
        progress?.Report(0.25);
        _host!.Log(PluginLogLevel.Info, "request-start");
        if (_host.GetSetting<bool>("HoldUpdate")) await _host.LoadSecretAsync("hold"); // Deliberately ignores cancellation until drained.
        ct.ThrowIfCancellationRequested();
        if (_host.GetSetting<bool>("UpdateTimesOut")) throw new TaskCanceledException("fixture timeout");
        if (!_host.GetSetting<bool>("UpdateMissing")) _host.SetSetting("Updatable", false);
    }
    /// <inheritdoc />
    public Task FinishModelUpdateAsync(string modelId, CancellationToken ct)
    { _host!.SetSetting("finishCalls", _host.GetSetting<int>("finishCalls") + 1); return Task.CompletedTask; }
    /// <inheritdoc />
    public async Task LoadModelAsync(string modelId, CancellationToken ct)
    {
        _host!.SetSetting("loadCalls", _host.GetSetting<int>("loadCalls") + 1);
        if (_host.GetSetting<bool>("HoldLoad")) await ProcessAsync("", "", "", ct);
        if (_host.GetSetting<bool>("LoadThrows")) throw new IOException("private load error");
        // A plugin that needs a download the host refuses fails with the host's text.
        if (_host.GetSetting<string>(PluginHostSettings.ModelDownloadRefusal) is { } refusal && _host.GetSetting<bool>("LoadDownloads"))
            throw new InvalidOperationException(refusal);
    }
    /// <inheritdoc />
    public Task UnloadModelAsync()
    { _host!.SetSetting("unloadCalls", _host.GetSetting<int>("unloadCalls") + 1); return Task.CompletedTask; }
    /// <inheritdoc />
    public event EventHandler? ModelDownloadRequirementsChanged { add { } remove { } }
    /// <inheritdoc />
    public IReadOnlyList<PluginModelDownloadRequirement> ModelDownloadRequirements =>
        _host?.GetSetting<bool>("CredentialRequirement") == true
        ? [new("transcription", "Fixture", "token", PluginModelDownloadRequirementKind.Credential,
            "Token", "Optional fixture credential", false, _host.GetSetting<string>("downloadCredential") is not null)]
        : [new("transcription", "Fixture", "license", PluginModelDownloadRequirementKind.License,
            "Fixture license", "Explicit agreement required", true, _host?.GetSetting<bool>("BlockedRequirement") != true)];
    /// <inheritdoc />
    public Task<PluginModelDownloadRequirementResult> SaveModelDownloadCredentialAsync(string modelId, string requirementId, string credential, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); _host!.SetSetting("downloadCredential", credential); return Task.FromResult(new PluginModelDownloadRequirementResult(true)); }
    /// <inheritdoc />
    public Task ClearModelDownloadCredentialAsync(string modelId, string requirementId, CancellationToken ct)
    { ct.ThrowIfCancellationRequested(); if (!_host!.GetSetting<bool>("IgnoreCredentialClear")) _host.SetSetting<string?>("downloadCredential", null); return Task.CompletedTask; }
    /// <inheritdoc />
    public bool SupportsTranslation => false;
    public bool SupportsDictionaryTerms => _host?.GetSetting<bool>("TakesTerms") == true;
    /// <inheritdoc />
    public IReadOnlyList<ITranscriptionEnginePlugin> AdditionalTranscriptionEngines => _host?.GetSetting<bool>("ExtraRole") == true ? [_extra] : [];
    /// <inheritdoc />
    public IReadOnlyList<ILlmProviderPlugin> AdditionalLlmProviders => _host?.GetSetting<bool>("ExtraRole") == true ? [_extra] : [];
    /// <inheritdoc />
    public Task ActivateAsync(IPluginHostServices host)
    {
        _host = host; _active = true;
        // Like most packages, a quiet activation neither writes settings nor notifies.
        if (host.GetSetting<bool>("QuietActivation")) return Task.CompletedTask;
        host.SetSetting("activations", host.GetSetting<int>("activations") + 1);
        host.NotifyCapabilitiesChanged(); // Synchronous activation notification must not deadlock the owner.
        return Task.CompletedTask;
    }
    /// <inheritdoc />
    public Task DeactivateAsync()
    {
        _active = false;
        _host!.SetSetting("deactivations", _host.GetSetting<int>("deactivations") + 1);
        return Task.CompletedTask;
    }
    /// <inheritdoc />
    public void Dispose() => _host?.SetSetting("disposals", _host.GetSetting<int>("disposals") + 1);
    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        _host!.SetSetting("selectCalls", _host.GetSetting<int>("selectCalls") + 1);
        if (_host.GetSetting<bool>("SelectWorkerNotification"))
        {
            if (!Task.Run(_host.NotifyCapabilitiesChanged).Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Registry state was locked during a plugin selection notification.");
        }
        else _host.NotifyCapabilitiesChanged();
    }
    /// <inheritdoc />
    public Task SelectModelAsync(string modelId, CancellationToken ct)
    {
        _host!.SetSetting("asyncSelectCalls", _host.GetSetting<int>("asyncSelectCalls") + 1);
        SelectModel(modelId);
        return Task.CompletedTask;
    }
    /// <inheritdoc />
    public async Task PrepareConnectionAsync(CancellationToken ct)
    {
        _host!.SetSetting("connections", _host.GetSetting<int>("connections") + 1);
        if (_host.GetSetting<bool>("ConnectionThrows")) throw new HttpRequestException("private connection error");
        if (!_host.GetSetting<bool>("HoldConnection")) return;
        _host.Log(PluginLogLevel.Info, "request-start");
        try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
        finally { _host.SetSetting("disposalsWhenConnectionEnded", _host.GetSetting<int>("disposals")); }
    }
    /// <inheritdoc />
    public async Task<PluginTranscriptionResult> TranscribeAsync(byte[] audio, string? language, bool translate, string? prompt, CancellationToken ct)
    {
        var text = await ProcessAsync("", "transcribed", "llm", ct);
        return new PluginTranscriptionResult(text, language, 1, null);
    }
    /// <inheritdoc />
    public async Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
    {
        if (!_active) throw new InvalidOperationException("Fixture is inactive.");
        _host!.Log(PluginLogLevel.Info, "request-start");
        if (_host.GetSetting<bool>("Hold")) await _host.LoadSecretAsync("hold"); // Deliberately ignores cancellation until drained.
        _host.NotifyCapabilitiesChanged();
        return userText;
    }
    /// <inheritdoc />
    public string ProcessorName => "Fixture text processor";
    /// <inheritdoc />
    public int Priority => 250;
    /// <inheritdoc />
    public Task<string> ProcessAsync(string text, PostProcessingContext context, CancellationToken ct)
        => ProcessAsync("", text, "llm", ct);

    /// <inheritdoc />
    public string ActionId => "write-fixture";
    /// <inheritdoc />
    public string ActionName => "Write fixture";
    /// <inheritdoc />
    public string? ActionIcon => null;
    /// <inheritdoc />
    public async Task<ActionResult> ExecuteAsync(string input, ActionContext context, CancellationToken ct)
    {
        await ProcessAsync("", input, "llm", ct);
        _host!.SetSetting("actionWrites", _host.GetSetting<int>("actionWrites") + 1);
        if (_host.GetSetting<bool>("ActionThrows")) throw new IOException("private action failure");
        return new(true, "Committed fixture", "https://must-not-open.invalid/");
    }

    /// <inheritdoc />
    public Task SetApiKeyAsync(string apiKey)
    {
        _host!.SetSetting("ExtraRole", apiKey == "extra");
        _host.SetSetting("Collision", apiKey == "collision");
        if (apiKey == "collision") _host.SetSetting("ExtraRole", true);
        _host.NotifyCapabilitiesChanged();
        return Task.CompletedTask;
    }
    /// <inheritdoc />
    public Task ValidateConfigurationAsync(CancellationToken ct) => Task.CompletedTask;

    private sealed class ExtraRole(RuntimeProbePlugin owner) : ITranscriptionEnginePlugin, ILlmProviderPlugin,
        ITranscriptionEngineSelectionIdentity, ILlmProviderSelectionIdentity
    {
        public string PluginId => owner.PluginId;
        public string PluginName => "Additional fixture role";
        public string PluginVersion => owner.PluginVersion;
        public string ProviderId => "extra";
        public string ProviderDisplayName => PluginName;
        public string ProviderName => PluginName;
        public string TranscriptionSelectionId => owner._host?.GetSetting<bool>("Collision") == true ? owner.TranscriptionSelectionId : owner.PluginId + "/extra";
        public string LlmSelectionId => owner.PluginId + "/extra";
        public bool IsConfigured => owner.IsConfigured;
        public bool IsAvailable => owner.IsAvailable;
        public IReadOnlyList<PluginModelInfo> TranscriptionModels => owner.TranscriptionModels;
        public IReadOnlyList<PluginModelInfo> SupportedModels => owner.SupportedModels;
        public string? SelectedModelId => owner.SelectedModelId;
        public bool SupportsTranslation => false;
        public Task ActivateAsync(IPluginHostServices host) => throw new InvalidOperationException("Additional roles must not be activated separately.");
        public Task DeactivateAsync() => throw new InvalidOperationException("Additional roles must not be deactivated separately.");
        public void Dispose() => throw new InvalidOperationException("Additional roles must not be disposed separately.");
        public void SelectModel(string modelId) => owner.SelectModel(modelId);
        public Task<PluginTranscriptionResult> TranscribeAsync(byte[] audio, string? language, bool translate, string? prompt, CancellationToken ct) => owner.TranscribeAsync(audio, language, translate, prompt, ct);
        public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct) => owner.ProcessAsync(systemPrompt, userText, model, ct);
    }
}

/// <summary>A second package identity for collision tests using the same fixture binary.</summary>
public sealed class OtherRuntimeProbePlugin : RuntimeProbePlugin
{
    /// <inheritdoc />
    public override string PluginId => "test.typewhisper.runtime-other";
}

/// <summary>A third package identity for startup tests using the same fixture binary.</summary>
public sealed class ThirdRuntimeProbePlugin : RuntimeProbePlugin
{
    /// <inheritdoc />
    public override string PluginId => "test.typewhisper.runtime-third";
}
