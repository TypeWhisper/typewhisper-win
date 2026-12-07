using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Cohere;

/// <summary>Independent portable Cohere provider, compared with Windows 4db8f6ac and macOS ac00e39e.</summary>
public sealed partial class CoherePlugin : ITranscriptionEnginePlugin, ILlmProviderPlugin, ILlmRequestHedgingSupport, IApiKeyPlugin, IPluginTextSettings
{
    private readonly ProviderConnection Connection;
    /// <summary>Creates a provider with isolated HTTP transport.</summary>
    public CoherePlugin() : this(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(5) }) { }
    internal CoherePlugin(HttpClient http) => Connection = new(http);
    /// <inheritdoc />
    public string PluginId => "com.typewhisper.cohere";
    /// <inheritdoc />
    public string PluginName => "Cohere";
    /// <inheritdoc />
    public string PluginVersion => "1.2.0";
    /// <inheritdoc />
    /// <remarks>
    /// On the first start of 1.2.0, a Cohere Transcribe 03-2026 choice saved by an older version moves to Cohere Transcribe 2;
    /// choosing 03-2026 afterwards keeps it.
    /// </remarks>
    public async Task ActivateAsync(IPluginHostServices host)
    {
        await Connection.ActivateAsync(host).ConfigureAwait(false);
        await Connection.MigrateSavedModelAsync(CohereModels.Transcribe032026, CohereModels.Transcribe2).ConfigureAwait(false);
    }
    /// <inheritdoc />
    public Task DeactivateAsync() { Connection.Deactivate(); return Task.CompletedTask; }
    /// <inheritdoc />
    public bool IsConfigured => Connection.Configured;
    /// <inheritdoc />
    public Task SetApiKeyAsync(string apiKey) => Connection.SetKeyAsync(apiKey);
    /// <inheritdoc />
    public void Dispose() => Connection.Dispose();

    private PluginTextSetting Field(string id, string en, string de, string fallback, PluginSettingsSection section,
        params PluginSettingChoice[] choices) => new(id, Connection.L(en, de), "", Connection.Get(id, fallback)) { Section = section, Choices = choices };
    /// <inheritdoc />
    public Task SaveTextSettingAsync(string id, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var field = TextSettings.FirstOrDefault(f => f.Id == id) ?? throw new ArgumentException("Unknown setting.");
        value = value.Trim();
        if (value.Length > 2048 || value.Any(char.IsControl) || (field.Choices.Count > 0 && !field.Choices.Any(c => c.Value == value)))
            throw new ArgumentException("Invalid setting value.");
        ValidateValue(id, value);
        return Connection.SaveAsync(id, value, cancellationToken);
    }
    private static void ValidateValue(string id, string value)
    {
        if (id == "temperature" && (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number) || number < 0 || number > 2))
            throw new ArgumentException("Temperature must be a number from 0 to 2.");
        if (id == "accountId" && value.Length != 0 && (value.Length != 32 || !value.All(char.IsAsciiHexDigit)))
            throw new ArgumentException("Account ID must contain 32 hexadecimal characters.");
        if (id is "teamId" or "projectId" && value.Length != 0 && !Guid.TryParse(value, out _))
            throw new ArgumentException("Enter a valid UUID.");
        if (id == "baseUrl") _ = Endpoint(value);
        if (id is "llmModel" or "apiModel" && (value.Length == 0 || value.Length > 256 || value.Any(char.IsWhiteSpace))) throw new ArgumentException("Enter a model ID.");
    }
    private static string Endpoint(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Use an HTTPS URL, or HTTP on localhost, without credentials, query or fragment.");
        return uri.AbsoluteUri.TrimEnd('/');
    }
    /// <inheritdoc />
    public string ProviderId => "cohere";
    /// <inheritdoc />
    public string ProviderDisplayName => PluginName;
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> TranscriptionModels => CohereModels.All;
    /// <inheritdoc />
    /// <remarks>A missing or unknown saved ID resolves to Cohere Transcribe 2.</remarks>
    public string? SelectedModelId => CohereModels.Resolve(Connection.Get("model"));
    /// <inheritdoc />
    public void SelectModel(string modelId)
    {
        // Hosts that predate SelectModelAsync call this member and still block on the save.
        if (!CohereModels.IsKnown(modelId)) throw new ArgumentException("Unknown transcription model.");
        Connection.SaveAsync("model", modelId, default).GetAwaiter().GetResult();
    }
    // Implemented implicitly: an explicit interface implementation would reference a member older SDKs lack and fail to load there.
    /// <inheritdoc />
    public Task SelectModelAsync(string modelId, CancellationToken ct)
    {
        if (!CohereModels.IsKnown(modelId)) throw new ArgumentException("Unknown transcription model.");
        return Connection.SaveAsync("model", modelId, ct);
    }
}
