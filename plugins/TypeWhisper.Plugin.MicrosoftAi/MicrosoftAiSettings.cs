using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.MicrosoftAi;

public sealed partial class MicrosoftAiPlugin
{
    /// <inheritdoc />
    public string ProfileSelectorId => "configurationProfile";
    /// <inheritdoc />
    public string? AddProfileActionId => null;
    /// <inheritdoc />
    public string? RemoveProfileActionId => null;
    /// <inheritdoc />
    public bool ShowApiKeySettings => true;
    /// <inheritdoc />
    public string ConnectionIdentity => ProviderId;

    private string L(string en, string de) => PluginLocalization.Get(_host, en, de);

    /// <inheritdoc />
    public IReadOnlyList<PluginTextSetting> TextSettings =>
    [
        new(ProfileSelectorId, "Microsoft AI", "", ProviderId)
        { Choices = [new(ProviderId, "Microsoft AI")], Section = PluginSettingsSection.Connection },
        new("endpoint", L("Endpoint or resource name", "Endpunkt oder Ressourcenname"),
            L("The endpoint shown for your Azure Speech resource, or only its resource name. MAI Transcribe runs in these regions: ",
              "Der Endpunkt deiner Azure-Speech-Ressource oder nur ihr Ressourcenname. MAI Transcribe läuft in diesen Regionen: ")
            + string.Join(", ", MicrosoftAiEndpoint.SupportedRegions) + ".",
            _configuration.Endpoint, MaxLength: 512)
        { Section = PluginSettingsSection.Connection, Placeholder = "https://westeurope.api.cognitive.microsoft.com" },
        new("model", L("Model", "Modell"),
            L("MAI Transcribe 2.5 knows 65 languages and up to 500 dictionary terms. MAI Transcribe 2 knows 60 languages and up to 200 terms.",
              "MAI Transcribe 2.5 kennt 65 Sprachen und bis zu 500 Wörterbuchbegriffe. MAI Transcribe 2 kennt 60 Sprachen und bis zu 200 Begriffe."),
            Model.Id)
        { Choices = [.. MicrosoftAiModels.All.Select(model => new PluginSettingChoice(model.Id, model.Name))], Section = PluginSettingsSection.Transcription },
        new("transcriptStyle", L("Transcript style", "Transkriptionsstil"),
            L("Clean leaves out filler words and repetitions. Verbatim keeps every word as spoken.",
              "Bereinigt lässt Füllwörter und Wiederholungen weg. Wortgetreu behält jedes gesprochene Wort."),
            _configuration.TranscriptStyle)
        {
            Choices = [new(MicrosoftAiTranscriptStyles.Clean, L("Clean", "Bereinigt")), new(MicrosoftAiTranscriptStyles.Verbatim, L("Verbatim", "Wortgetreu"))],
            Section = PluginSettingsSection.Transcription
        },
        new("speakerDiarizationEnabled", L("Speaker diarization", "Sprechertrennung"),
            L("Label speakers in recordings, files, watch folders and the HTTP API. Dictations leave the labels out.",
              "Sprecher in Aufnahmen, Dateien, überwachten Ordnern und der HTTP-API kennzeichnen. Diktate lassen die Kennzeichnung weg."),
            _configuration.SpeakerDiarizationEnabled ? "true" : "false")
        { Choices = [new("false", L("Off", "Aus")), new("true", L("On", "An"))], Section = PluginSettingsSection.Transcription },
        new("backupEndpoint", L("Backup endpoint", "Backup-Endpunkt"),
            L("Optional. When the first endpoint refuses a request (HTTP 429 or 5xx) or does not answer in time, TypeWhisper sends it to " +
              "this endpoint right away. Use a Speech resource in another region. Leave the field empty to remove the backup endpoint and its key.",
              "Optional. Lehnt der erste Endpunkt eine Anfrage ab (HTTP 429 oder 5xx) oder antwortet nicht rechtzeitig, schickt TypeWhisper " +
              "sie sofort an diesen Endpunkt. Nimm eine Speech-Ressource in einer anderen Region. Leere das Feld, um den Backup-Endpunkt und seinen Schlüssel zu entfernen."),
            _configuration.BackupEndpoint, MaxLength: 512)
        { Section = PluginSettingsSection.General, Placeholder = "https://swedencentral.api.cognitive.microsoft.com" },
        // The host shows a masked field that starts empty (plugin API 1.3.2); an empty field keeps the stored key.
        new("backupApiKey", L("Backup API key", "Backup-API-Schlüssel"),
            L("The API key of the backup endpoint's Speech resource. It is stored encrypted.",
              "Der API-Schlüssel der Speech-Ressource des Backup-Endpunkts. Er wird verschlüsselt gespeichert."),
            "", MaxLength: 1024)
        {
            Section = PluginSettingsSection.General, Kind = PluginTextSettingKind.Secret,
            Placeholder = _backupApiKey is null ? null : L("Key saved - enter a replacement", "Schlüssel gespeichert – Ersatz eingeben")
        }
    ];

    /// <inheritdoc />
    public IReadOnlyList<PluginSettingsAction> SettingsActions =>
    [
        new("checkConnection", L("Check connection", "Verbindung prüfen"),
            L("Send half a second of silence to the entered endpoint with the selected model, without saving changes. This checks the key, " +
              "the region and the model, and the backup endpoint when one is entered.",
              "Schickt eine halbe Sekunde Stille mit dem gewählten Modell an den eingegebenen Endpunkt, ohne Änderungen zu speichern. Das prüft " +
              "Schlüssel, Region und Modell, und den Backup-Endpunkt, wenn einer eingetragen ist."))
        { Section = PluginSettingsSection.Connection }
    ];

    private static string? NormalizeKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var value = key.Trim();
        if (value.Length > 1024 || value.Any(char.IsControl)) throw new ArgumentException("Invalid API key format.");
        return value;
    }

    private void Commit(Configuration value, bool notify = true)
    {
        var host = _host ?? throw new InvalidOperationException("Activate the plugin first.");
        host.SetSetting("configuration", value);
        _configuration = value;
        if (notify) host.NotifyCapabilitiesChanged();
    }

    /// <summary>
    /// Stores replacement keys under new names, then commits every field and both key references together. A null
    /// replacement keeps that key; an empty one removes it. Keys that are no longer referenced are deleted afterwards.
    /// </summary>
    private async Task CommitWithKeysAsync(Configuration value, string? replacementKey, string? replacementBackupKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var host = _host ?? throw new InvalidOperationException("Activate the plugin first.");
        var key = replacementKey is null ? _apiKey : NormalizeKey(replacementKey);
        var backupKey = replacementBackupKey is null ? _backupApiKey : NormalizeKey(replacementBackupKey);
        var previous = _configuration;
        var staged = new List<string>();
        try
        {
            if (replacementKey is not null)
                value = value with { SecretName = key is null ? null : await StageAsync(host, "api-key-", key, staged) };
            if (replacementBackupKey is not null)
                value = value with { BackupSecretName = backupKey is null ? null : await StageAsync(host, "backup-api-key-", backupKey, staged) };
            ct.ThrowIfCancellationRequested();
            // All fields and the encrypted-key references change at one settings commit point.
            Commit(value, notify: false);
        }
        catch
        {
            foreach (var name in staged) await DeleteInactiveSecretAsync(host, name);
            throw;
        }
        _apiKey = key;
        _backupApiKey = backupKey;
        host.NotifyCapabilitiesChanged();
        foreach (var name in new[] { previous.SecretName, previous.BackupSecretName })
            if (name is not null && name != value.SecretName && name != value.BackupSecretName) await DeleteInactiveSecretAsync(host, name);
    }

    private static async Task<string> StageAsync(IPluginHostServices host, string prefix, string key, List<string> staged)
    {
        var name = prefix + Guid.NewGuid().ToString("N");
        staged.Add(name);
        await host.StoreSecretAsync(name, key);
        return name;
    }

    private static async Task DeleteInactiveSecretAsync(IPluginHostServices host, string name)
    {
        try { await host.DeleteSecretAsync(name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { host.Log(PluginLogLevel.Warning, "An inactive encrypted Microsoft AI key could not be removed."); }
    }

    /// <inheritdoc />
    public Task SetApiKeyAsync(string apiKey) => CommitWithKeysAsync(_configuration, apiKey, null, default);

    /// <inheritdoc />
    public Task SaveTextSettingAsync(string id, string value, CancellationToken cancellationToken) =>
        id == ProfileSelectorId && value == ProviderId ? Task.CompletedTask :
        SaveProfileSettingsAsync(ProviderId, new Dictionary<string, string> { [id] = value }, null, cancellationToken);

    /// <inheritdoc />
    public Task SaveProfileSettingsAsync(string profileId, IReadOnlyDictionary<string, string> values, string? apiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (profileId != ProviderId) throw new ArgumentException("Unknown Microsoft AI configuration.");
        if (_host is null) throw new InvalidOperationException("Activate the plugin first.");
        var (next, backupKey) = Draft(values);
        // The host's empty replacement field means keep the key; Remove uses SetApiKeyAsync.
        return CommitWithKeysAsync(next, string.IsNullOrWhiteSpace(apiKey) ? null : apiKey, backupKey, cancellationToken);
    }

    /// <summary>
    /// The configuration the editor values describe, and the backup key to store: the typed key, an empty string to
    /// remove the stored one with the backup endpoint, or null to keep it.
    /// </summary>
    private (Configuration Next, string? BackupKey) Draft(IReadOnlyDictionary<string, string> values)
    {
        var next = _configuration;
        string? backupKey = null;
        foreach (var (id, value) in values)
        {
            switch (id)
            {
                case "endpoint":
                    next = next with { Endpoint = EndpointText(value, L(
                        "Enter the https endpoint of an Azure Speech resource, such as https://westeurope.api.cognitive.microsoft.com, or its resource name.",
                        "Gib den https-Endpunkt einer Azure-Speech-Ressource ein, etwa https://westeurope.api.cognitive.microsoft.com, oder ihren Ressourcennamen.")) };
                    break;
                case "backupEndpoint":
                    next = next with { BackupEndpoint = EndpointText(value, L(
                        "Enter the https endpoint of the backup Speech resource, or its resource name, or leave the field empty.",
                        "Gib den https-Endpunkt der Backup-Speech-Ressource oder ihren Ressourcennamen ein, oder lass das Feld leer.")) };
                    break;
                case "backupApiKey":
                    if (!string.IsNullOrWhiteSpace(value)) backupKey = value;
                    break;
                case "model" when MicrosoftAiModels.Find(value) is { } model:
                    next = next with { Model = model.Id };
                    break;
                case "transcriptStyle" when MicrosoftAiTranscriptStyles.All.Contains(value):
                    next = next with { TranscriptStyle = value };
                    break;
                case "speakerDiarizationEnabled" when value is "true" or "false":
                    next = next with { SpeakerDiarizationEnabled = value == "true" };
                    break;
                default:
                    throw new ArgumentException("Invalid Microsoft AI setting.");
            }
        }
        if (next.BackupEndpoint.Length == 0)
        {
            if (backupKey is not null)
                throw new ArgumentException(L("Enter the backup endpoint for the backup API key.", "Gib den Backup-Endpunkt zum Backup-API-Schlüssel ein."));
            // An emptied backup endpoint takes its key along.
            return (next, _backupApiKey is null && next.BackupSecretName is null ? null : "");
        }
        if (backupKey is null && _backupApiKey is null)
            throw new ArgumentException(L("Enter the API key of the backup endpoint.", "Gib den API-Schlüssel des Backup-Endpunkts ein."));
        return (next, backupKey);
    }

    /// <summary>The normalized endpoint text, or an empty string for an empty field.</summary>
    private static string EndpointText(string value, string error) =>
        string.IsNullOrWhiteSpace(value) ? "" : MicrosoftAiEndpoint.Normalize(value) is { } endpoint ? MicrosoftAiEndpoint.Text(endpoint) : throw new ArgumentException(error);

    /// <inheritdoc />
    public Task ValidateConfigurationAsync(CancellationToken ct) => CheckAsync(Connections(), Model, ct);

    /// <summary>
    /// Sends half a second of silence to each connection: that needs a valid key, a region that offers MAI Transcribe and
    /// the model, and bills half a second of audio.
    /// </summary>
    private async Task CheckAsync(IReadOnlyList<Connection> connections, MicrosoftAiModel model, CancellationToken ct)
    {
        var request = new MicrosoftAiRequest(model.Id, null, [], MicrosoftAiTranscriptStyles.Clean, false);
        foreach (var connection in connections)
        {
            using var message = TranscriptionRequest(connection, request, Silence);
            using var response = await ReadAsync(message, connection.Endpoint, ct, TimeSpan.FromSeconds(30));
            ParseResult(response.RootElement, request);
        }
    }

    /// <summary>Half a second of 16 kHz PCM16 silence as WAV.</summary>
    internal static byte[] Silence { get; } = SilentWav(8_000);

    private static byte[] SilentWav(int samples)
    {
        var data = samples * 2;
        var wav = new byte[44 + data];
        "RIFF"u8.CopyTo(wav); BitConverter.GetBytes(36 + data).CopyTo(wav, 4); "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BitConverter.GetBytes(16).CopyTo(wav, 16); BitConverter.GetBytes((short)1).CopyTo(wav, 20); BitConverter.GetBytes((short)1).CopyTo(wav, 22);
        BitConverter.GetBytes(16_000).CopyTo(wav, 24); BitConverter.GetBytes(32_000).CopyTo(wav, 28); BitConverter.GetBytes((short)2).CopyTo(wav, 32);
        BitConverter.GetBytes((short)16).CopyTo(wav, 34); "data"u8.CopyTo(wav.AsSpan(36)); BitConverter.GetBytes(data).CopyTo(wav, 40);
        return wav;
    }

    /// <inheritdoc />
    public async Task<string?> ExecuteSettingsActionAsync(string id, CancellationToken cancellationToken) =>
        (await ExecuteProfileActionAsync(ProviderId, id, new Dictionary<string, string>(), null, cancellationToken)).Message;

    /// <inheritdoc />
    /// <remarks>Checks the editor's endpoints, keys and model; the values are not saved.</remarks>
    public async Task<PluginProfileActionResult> ExecuteProfileActionAsync(string profileId, string actionId,
        IReadOnlyDictionary<string, string> values, string? apiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_host is null) throw new InvalidOperationException("Activate the plugin first.");
        if (profileId != ProviderId || actionId != "checkConnection") throw new ArgumentException("Unknown Microsoft AI action.");
        var (draft, typedBackupKey) = Draft(values);
        var key = NormalizeKey(apiKey) ?? _apiKey;
        if (MicrosoftAiEndpoint.Normalize(draft.Endpoint) is not { } endpoint || key is null)
            throw new ArgumentException(L("Enter the endpoint and the API key first.", "Gib zuerst den Endpunkt und den API-Schlüssel ein."));
        var connections = new List<Connection> { new(endpoint, key) };
        if (MicrosoftAiEndpoint.Normalize(draft.BackupEndpoint) is { } backup && (NormalizeKey(typedBackupKey) ?? _backupApiKey) is { } backupKey)
            connections.Add(new(backup, backupKey));
        var model = MicrosoftAiModels.Find(draft.Model) ?? MicrosoftAiModels.Default;
        try { await CheckAsync(connections, model, cancellationToken); }
        // The failures carry the plugin's own wording, never Azure's message, so the page can show them.
        catch (PluginRequestException ex) when (!cancellationToken.IsCancellationRequested) { throw new ArgumentException(ex.Message, ex); }
        return new(connections.Count > 1
            ? L($"Both endpoints accept {model.Name}. No changes saved.", $"Beide Endpunkte nehmen {model.Name} an. Keine Änderungen gespeichert.")
            : L($"Connection verified with {model.Name}. No changes saved.", $"Verbindung mit {model.Name} geprüft. Keine Änderungen gespeichert."));
    }
}
