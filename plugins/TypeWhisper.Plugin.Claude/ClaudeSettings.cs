using System.Globalization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Claude;

public sealed partial class ClaudePlugin
{
    private const string ProfileId = "claude";
    /// <inheritdoc />
    public string ProfileSelectorId => "configurationProfile";
    /// <inheritdoc />
    public string? AddProfileActionId => null;
    /// <inheritdoc />
    public string? RemoveProfileActionId => null;
    /// <inheritdoc />
    public bool ShowApiKeySettings => true;
    /// <inheritdoc />
    public string ConnectionIdentity => ProfileId;

    private string L(string en, string de) => PluginLocalization.Get(_host, en, de);

    /// <inheritdoc />
    public IReadOnlyList<PluginTextSetting> TextSettings
    {
        get
        {
            // One snapshot: the background refresh may replace the configuration meanwhile.
            var configuration = _configuration;
            var selected = SelectedModelOf(configuration);
            return
            [
                new(ProfileSelectorId, "Claude", "", ProfileId)
                { Section = PluginSettingsSection.Connection, Choices = [new(ProfileId, "Claude")] },
                new("selectedLlmModel", L("Default text model", "Standard-Textmodell"),
                    L("Used when a workflow does not specify a model. Refresh to load models available to your account.",
                      "Wird verwendet, wenn ein Workflow kein Modell vorgibt. Aktualisiere die Liste, um verfügbare Modelle für dein Konto zu laden."), selected)
                {
                    Section = PluginSettingsSection.TextProcessing,
                    // A pending draft from Refresh models is shown until Save, even when the saved list changes meanwhile.
                    Choices = (_draftModels ?? Models(configuration)).Append(selected).Distinct(StringComparer.Ordinal)
                        .Select(id => new PluginSettingChoice(id, DisplayName(id))).ToArray()
                },
                new("llmTemperatureMode", L("Temperature mode", "Temperaturmodus"),
                    L("Use the provider default or set a custom sampling temperature.", "Anbietervorgabe oder eigene Temperatur verwenden."), configuration.TemperatureMode)
                {
                    Section = PluginSettingsSection.TextProcessing,
                    Choices = [new("providerDefault", L("Provider default", "Anbietervorgabe")), new("custom", L("Custom", "Benutzerdefiniert"))]
                },
                new("llmTemperatureValue", L("Temperature", "Temperatur"),
                    L("A value between 0 and 1 for older models. Newer models always use the provider default.", "Ein Wert zwischen 0 und 1 für ältere Modelle. Neuere Modelle verwenden immer die Anbietervorgabe."),
                    configuration.Temperature.ToString(CultureInfo.InvariantCulture), 16)
                { Section = PluginSettingsSection.TextProcessing, VisibleWhen = new("llmTemperatureMode", ["custom"]) }
            ];
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<PluginSettingsAction> SettingsActions =>
    [
        new("checkConnection", L("Check connection", "Verbindung prüfen"),
            L("Test the entered key before saving.", "Den eingegebenen Key vor dem Speichern prüfen."))
        { Section = PluginSettingsSection.Connection },
        new("refreshModels", L("Refresh models", "Modelle aktualisieren"),
            L("Fetch available text models. Save settings to keep the list.", "Verfügbare Textmodelle laden. Zum Übernehmen die Einstellungen speichern."))
        { Section = PluginSettingsSection.TextProcessing }
    ];

    /// <inheritdoc />
    public Task SaveTextSettingAsync(string id, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (id == ProfileSelectorId && value == ProfileId) return Task.CompletedTask;
        return SaveProfileSettingsAsync(ProfileId, new Dictionary<string, string> { [id] = value }, null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task SaveProfileSettingsAsync(string profileId, IReadOnlyDictionary<string, string> values,
        string? apiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (profileId != ProfileId) throw new ArgumentException("Unknown Claude configuration.");
        var next = _configuration;
        var fields = TextSettings.Where(f => f.Id != ProfileSelectorId).ToDictionary(f => f.Id);
        foreach (var (id, value) in values)
        {
            if (!fields.TryGetValue(id, out var field) || value.Length > field.MaxLength
                || field.Choices.Count > 0 && !field.Choices.Any(choice => choice.Value == value))
                throw new ArgumentException("Invalid Claude setting.");
            next = id switch
            {
                "selectedLlmModel" => next with { Model = value },
                "llmTemperatureMode" => next with { TemperatureMode = value },
                "llmTemperatureValue" => next with { Temperature = ParseTemperature(value) },
                _ => throw new ArgumentException("Unknown Claude setting.")
            };
        }
        // A catalog fetched with an entered key belongs to that key, not to a later edit.
        var effectiveKey = NormalizeKey(apiKey) ?? _apiKey;
        if (_draftModels is not null && _draftModelsKey != effectiveKey)
            throw new ArgumentException("The API key changed after model refresh. Refresh models again.");
        await CommitAsync(next, NormalizeKey(apiKey), cancellationToken, draftModels: _draftModels, draftFetchedAt: _draftModelsFetchedAt);
        ClearDraft();
    }

    private static double ParseTemperature(string value) => double.TryParse(value.Replace(',', '.'), NumberStyles.Float,
        CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && number >= 0 && number <= 1
        ? number : throw new ArgumentException("Temperature must be between 0 and 1.");

    /// <inheritdoc />
    public async Task SetApiKeyAsync(string apiKey)
    {
        await CommitAsync(_configuration, NormalizeKey(apiKey), CancellationToken.None, replaceKey: true);
        ClearDraft();
    }

    /// <summary>
    /// Commits the settings in <paramref name="next"/>. The model list is decided at commit time, under the lock the
    /// background refresh uses: a draft from Refresh models wins because the user fetched it, a new key discards the
    /// old account's list, and otherwise the list saved now stays, so a save never undoes an automatic refresh that
    /// finished while the settings were open. A background refresh never touches a draft.
    /// </summary>
    private async Task CommitAsync(Configuration next, string? key, CancellationToken ct, bool replaceKey = false,
        string[]? draftModels = null, DateTimeOffset draftFetchedAt = default)
    {
        ct.ThrowIfCancellationRequested();
        var host = _host ?? throw new InvalidOperationException("Activate the plugin first.");
        replaceKey |= key is not null;
        var stagedSecret = replaceKey && key is not null ? "api-key-" + Guid.NewGuid().ToString("N") : null;
        string? oldSecret;
        bool keyChanged;
        try
        {
            if (stagedSecret is not null) await host.StoreSecretAsync(stagedSecret, key!);
            ct.ThrowIfCancellationRequested();
            lock (_configurationLock)
            {
                var current = _configuration;
                oldSecret = current.SecretName;
                keyChanged = replaceKey && !string.Equals(key, _apiKey, StringComparison.Ordinal);
                next = draftModels is not null ? next with { Models = draftModels, ModelsFetchedAtUtc = draftFetchedAt }
                    : keyChanged ? next with { Models = [], ModelsFetchedAtUtc = null }
                    : next with { Models = current.Models, ModelsFetchedAtUtc = current.ModelsFetchedAtUtc };
                if (replaceKey) next = next with { SecretName = stagedSecret };
                // One settings write commits the full configuration and the encrypted-key reference.
                host.SetSetting("configuration", next);
                _configuration = next;
                if (replaceKey) _apiKey = key;
                // A refresh that started after the user's Refresh models would replace the list just saved. Its result
                // is checked under this lock, so cancelling here drops it.
                if (draftModels is not null) _modelRefresh.Cancel();
            }
        }
        catch
        {
            if (stagedSecret is not null) await TryDeleteSecretAsync(host, stagedSecret);
            throw;
        }
        if (keyChanged)
        {
            // The old key's refresh must not finish; a cleared key starts none.
            _modelRefresh.Cancel();
            StartModelRefreshIfStale();
        }
        host.NotifyCapabilitiesChanged();
        if (replaceKey && oldSecret is not null) await TryDeleteSecretAsync(host, oldSecret);
    }

    private static async Task TryDeleteSecretAsync(IPluginHostServices host, string name)
    {
        try { await host.DeleteSecretAsync(name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { host.Log(PluginLogLevel.Warning, "An inactive encrypted Claude key could not be removed."); }
    }

    /// <inheritdoc />
    public async Task<string?> ExecuteSettingsActionAsync(string id, CancellationToken cancellationToken) =>
        (await ExecuteProfileActionAsync(ProfileId, id, new Dictionary<string, string>(), null, cancellationToken)).Message;

    /// <inheritdoc />
    public async Task<PluginProfileActionResult> ExecuteProfileActionAsync(string profileId, string actionId,
        IReadOnlyDictionary<string, string> values, string? apiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (profileId != ProfileId) throw new ArgumentException("Unknown Claude configuration.");
        if (actionId is not ("checkConnection" or "refreshModels")) throw new ArgumentException("Unknown Claude action.");
        // The button loads the list itself. A background refresh still running would otherwise land after a Save of
        // this draft and replace it with its older answer.
        if (actionId == "refreshModels") _modelRefresh.Cancel();
        var generation = Interlocked.Increment(ref _generation);
        var key = NormalizeKey(apiKey) ?? _apiKey;
        string[] models;
        try { models = await FetchModelsAsync(key, cancellationToken); }
        // Settings show only an ArgumentException's text, and this one says which key to create instead. Only a key
        // without a workspace fails as Configuration with an HTTP status.
        catch (PluginRequestException ex) when (ex.FailureKind == PluginRequestFailureKind.Configuration && ex.HttpStatusCode == 400)
        {
            throw new ArgumentException(ex.Message, ex);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (_host is null || generation != Interlocked.Read(ref _generation))
            throw new OperationCanceledException("The Claude configuration changed during model discovery.");
        if (actionId == "checkConnection") return new(L("Connection verified. No changes saved.", "Verbindung geprüft. Keine Änderungen gespeichert."));
        _draftModels = models;
        _draftModelsKey = key;
        // Saved with the list, so the button also resets the 24 hours until the next automatic refresh.
        _draftModelsFetchedAt = _modelRefresh.UtcNow;
        return new(L($"{models.Length} text models loaded. Save settings to keep them.",
            $"{models.Length} Textmodelle geladen. Zum Übernehmen die Einstellungen speichern."), true);
    }
}
