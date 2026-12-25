using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Cohere;

public sealed partial class CoherePlugin
{

    /// <inheritdoc />
    public bool SupportsTranslation => false;
    /// <inheritdoc />
    public int MaximumAudioUploadBytes => 25 * 1024 * 1024;
    /// <inheritdoc />
    public IReadOnlyList<string> SupportedLanguages => CohereModels.Languages;
    /// <inheritdoc />
    public string ProviderName => PluginName;
    /// <inheritdoc />
    public bool IsAvailable => IsConfigured;
    /// <inheritdoc />
    public bool SupportsRequestHedging => true;
    /// <inheritdoc />
    public IReadOnlyList<PluginModelInfo> SupportedModels => ProviderConnection.ValidModelId(Connection.Get("llmModel","command-a-03-2025"))
        ? [new(Connection.Get("llmModel","command-a-03-2025"),"Command / custom model")] : [];
    /// <inheritdoc />
    public IReadOnlyList<PluginTextSetting> TextSettings => [
        new("model", Connection.L("Transcription model", "Transkriptionsmodell"), Connection.L(
            "Cohere Transcribe 2 and 2 Nano detect the spoken language when the dictation language is Automatic and return word times. " +
            "Cohere Transcribe 03-2026 needs a language and uses the default transcription language when the dictation language is Automatic.",
            "Cohere Transcribe 2 und 2 Nano erkennen die gesprochene Sprache, wenn die Diktiersprache Automatisch ist, und liefern Wortzeiten. " +
            "Cohere Transcribe 03-2026 braucht eine Sprache und nutzt die Standardsprache für Transkription, wenn die Diktiersprache Automatisch ist."),
            SelectedModelId!)
        {
            Section = PluginSettingsSection.Transcription,
            Choices = TranscriptionModels.Select(m => new PluginSettingChoice(m.Id, m.DisplayName)).ToArray()
        },
        Field("language", "Default transcription language", "Standardsprache für Transkription", "en", PluginSettingsSection.Transcription, SupportedLanguages.Select(l => new PluginSettingChoice(l,l)).ToArray())
            with { VisibleWhen = new("model", [CohereModels.Transcribe032026]) },
        Field("llmModel", "Text model ID", "Textmodell-ID", "command-a-03-2025", PluginSettingsSection.TextProcessing),
        Field("temperatureMode", "Temperature", "Temperatur", "providerDefault", PluginSettingsSection.TextProcessing, new("providerDefault","Provider default"),new("custom","Custom")),
        Field("temperature", "Custom temperature (0–2)", "Eigene Temperatur (0–2)", "0.3", PluginSettingsSection.TextProcessing) with { VisibleWhen = new("temperatureMode",["custom"]) }
    ];
    /// <inheritdoc />
    public Task PrepareConnectionAsync(CancellationToken ct) =>
        IsConfigured ? ConnectionWarmup.OpenAsync(Connection.Http,"https://api.cohere.com",ct) : Task.CompletedTask;
    /// <inheritdoc />
    public Task<PluginTranscriptionResult> TranscribeAsync(byte[] wavAudio,string? language,bool translate,string? prompt,CancellationToken ct)
    {
        ProviderConnection.Audio(wavAudio,translate,false,ct);
        if (wavAudio.Length > MaximumAudioUploadBytes) throw new PluginRequestException("Cohere audio uploads must not exceed 25 MB.", PluginRequestFailureKind.RequestTooLarge);
        var model = SelectedModelId!;
        return Connection.MultipartAsync("https://api.cohere.com/v2/audio/transcriptions",model,wavAudio,RequestLanguage(model,language),null,ct,
            wordTimestamps: CohereModels.ReportsWordTimes(model));
    }
    /// <summary>
    /// The <c>language</c> field Cohere requires: the base ISO 639-1 code of an explicit language, <c>auto</c> for models
    /// that detect the language, and the saved default transcription language for Cohere Transcribe 03-2026.
    /// </summary>
    internal string RequestLanguage(string model, string? language)
    {
        static string Base(string value) => value.Split('-','_')[0].ToLowerInvariant();
        if (ProviderConnection.Language(language) is { } explicitLanguage)
        {
            var code = Base(explicitLanguage);
            return SupportedLanguages.Contains(code) ? code : throw new ArgumentException("Unsupported Cohere transcription language.");
        }
        if (CohereModels.DetectsLanguage(model)) return ProviderConnection.AutoLanguage;
        var saved = ProviderConnection.Language(Connection.Get("language","en")) is { } value ? Base(value) : null;
        if (saved is null || !SupportedLanguages.Contains(saved))
            throw new PluginRequestException(Connection.L(
                "The saved Cohere transcription language is unsupported. Choose a default transcription language, or Cohere Transcribe 2 or 2 Nano, which detect the language.",
                "Die gespeicherte Cohere-Transkriptionssprache wird nicht unterstützt. Wähle eine Standardsprache für Transkription oder Cohere Transcribe 2 bzw. 2 Nano, die die Sprache erkennen."),
                PluginRequestFailureKind.Configuration);
        return saved;
    }
    /// <inheritdoc />
    public Task<string> ProcessAsync(string systemPrompt,string userText,string model,CancellationToken ct) => Connection.ChatAsync(
        "https://api.cohere.com/compatibility/v1/chat/completions",string.IsNullOrWhiteSpace(model) ? RequireSavedModel() : model.Trim(),systemPrompt,userText,ct);
    private string RequireSavedModel()
    {
        var model = Connection.Get("llmModel", "command-a-03-2025");
        if (!ProviderConnection.ValidModelId(model)) throw new PluginRequestException("The saved Cohere text model ID is invalid.", PluginRequestFailureKind.Configuration);
        return model;
    }
    /// <inheritdoc />
    public async Task ValidateConfigurationAsync(CancellationToken ct)
    {
        using var request = Connection.Request(HttpMethod.Get,"https://api.cohere.com/v1/models");
        using var response = await Connection.ReadAsync(request,ct); _ = ProviderConnection.Required(response.RootElement,"models",JsonValueKind.Array);
    }

}
