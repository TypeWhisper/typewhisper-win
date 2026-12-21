using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Speechify;

public sealed partial class SpeechifyPlugin
{
    internal const string StyleSetting = "textStyle";
    internal const string FieldContextSetting = "fieldContext";
    private const string On = "on";
    private const string Off = "off";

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
        new(ProfileSelectorId, "Speechify", "", ProviderId)
        { Choices = [new(ProviderId, "Speechify")], Section = PluginSettingsSection.Connection },
        new(StyleSetting, L("Text style", "Textstil"), StyleDescription, Style)
        {
            Choices =
            [
                new(SpeechifyStyles.Formal, L("Formal", "Formell")), new(SpeechifyStyles.Casual, L("Casual", "Locker")),
                new(SpeechifyStyles.VeryCasual, L("Very casual", "Sehr locker")), new(SpeechifyStyles.Verbatim, L("Word for word", "Wortwörtlich"))
            ],
            Section = PluginSettingsSection.Transcription
        },
        new(FieldContextSetting, L("Text around the cursor", "Text um den Cursor"),
            L("With Send, each dictation also gives Speechify the app's name, the kind of field and up to 2,000 characters before and " +
              "after the cursor, so Homer can fit the text to the field. Password fields are never read, and neither are recordings, " +
              "files or workflows that send the text to another app or an action. Needs TypeWhisper 1.4 or later.",
              "Mit Senden bekommt Speechify bei jedem Diktat auch den Namen der App, die Art des Felds und bis zu 2.000 Zeichen vor " +
              "und nach dem Cursor, damit Homer den Text an das Feld anpasst. Passwortfelder werden nie gelesen, ebenso wenig Aufnahmen, " +
              "Dateien oder Workflows, die den Text an eine andere App oder eine Aktion schicken. Erfordert TypeWhisper 1.4 oder neuer."),
            SendsFieldContext ? On : Off)
        {
            Choices = [new(Off, L("Don't send", "Nicht senden")), new(On, L("Send", "Senden"))],
            Section = PluginSettingsSection.Transcription
        }
    ];

    private string StyleDescription => L(
        "Homer 1 transcribes English only. Formal: full punctuation and capitalization, filler words and false starts removed, " +
        "numbers and lists formatted. Casual: lighter punctuation and capitalization, as in chat messages. Very casual: the " +
        "lightest, as in quick texts. Word for word: the words as you said them, with punctuation and filler words. Recordings " +
        "and files always get the words as spoken. Speechify sends live text only about every nine seconds, so a short " +
        "dictation shows its text when you stop, a fraction of a second later.",
        "Homer 1 transkribiert nur Englisch. Formell: volle Zeichensetzung und Großschreibung, Füllwörter und Fehlstarts " +
        "entfernt, Zahlen und Listen formatiert. Locker: leichtere Zeichensetzung und Großschreibung wie in Chatnachrichten. " +
        "Sehr locker: am leichtesten, wie in kurzen Nachrichten. Wortwörtlich: die Wörter so, wie du sie gesagt hast, mit " +
        "Zeichensetzung und Füllwörtern. Aufnahmen und Dateien bekommen immer die gesprochenen Wörter. Speechify schickt " +
        "Live-Text nur etwa alle neun Sekunden. Ein kurzes Diktat erscheint deshalb erst beim Stoppen, einen Sekundenbruchteil später.");

    /// <inheritdoc />
    public IReadOnlyList<PluginSettingsAction> SettingsActions =>
    [
        new("checkConnection", L("Check connection", "Verbindung prüfen"),
            L("Verify the entered key without sending audio or saving changes. Create a key at platform.speechify.ai under API Keys, " +
              "with the audio:dictation or audio:all scope. Speechify bills each second of audio it receives.",
              "Den eingegebenen Schlüssel ohne Audio und ohne Speichern prüfen. Einen Schlüssel erstellst du auf platform.speechify.ai " +
              "unter API Keys, mit dem Scope audio:dictation oder audio:all. Speechify rechnet jede Sekunde Audio ab, die es erhält."))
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

    private async Task CommitWithKeyAsync(Configuration value, string? replacementKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var host = _host ?? throw new InvalidOperationException("Activate the plugin first.");
        if (replacementKey is null) { Commit(value); return; }
        var key = NormalizeKey(replacementKey);
        var oldSecret = _configuration.SecretName;
        var stagedSecret = key is null ? null : "api-key-" + Guid.NewGuid().ToString("N");
        try
        {
            if (stagedSecret is not null) await host.StoreSecretAsync(stagedSecret, key!);
            ct.ThrowIfCancellationRequested();
            // All fields and the encrypted-key reference change at one settings commit point.
            Commit(value with { SecretName = stagedSecret }, notify: false);
        }
        catch
        {
            if (stagedSecret is not null) await DeleteInactiveSecretAsync(host, stagedSecret);
            throw;
        }
        _apiKey = key;
        host.NotifyCapabilitiesChanged();
        if (oldSecret is not null) await DeleteInactiveSecretAsync(host, oldSecret);
    }

    private static async Task DeleteInactiveSecretAsync(IPluginHostServices host, string name)
    {
        try { await host.DeleteSecretAsync(name); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { host.Log(PluginLogLevel.Warning, "An inactive encrypted Speechify key could not be removed."); }
    }

    /// <inheritdoc />
    public Task SetApiKeyAsync(string apiKey) => CommitWithKeyAsync(_configuration, apiKey, default);
    /// <inheritdoc />
    public Task SaveTextSettingAsync(string id, string value, CancellationToken cancellationToken) =>
        id == ProfileSelectorId && value == ProviderId ? Task.CompletedTask :
        SaveProfileSettingsAsync(ProviderId, new Dictionary<string, string> { [id] = value }, null, cancellationToken);

    /// <inheritdoc />
    public Task SaveProfileSettingsAsync(string profileId, IReadOnlyDictionary<string, string> values, string? apiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (profileId != ProviderId) throw new ArgumentException("Unknown Speechify configuration.");
        var next = _configuration;
        foreach (var (id, value) in values)
        {
            next = id switch
            {
                StyleSetting when SpeechifyStyles.All.Contains(value) => next with { Style = value },
                FieldContextSetting when value is On or Off => next with { SendsFieldContext = value == On },
                _ => throw new ArgumentException("Invalid Speechify setting.")
            };
        }
        // The host's empty replacement field means keep the key; Remove uses SetApiKeyAsync.
        return CommitWithKeyAsync(next, string.IsNullOrWhiteSpace(apiKey) ? null : apiKey, cancellationToken);
    }

    /// <inheritdoc />
    public Task ValidateConfigurationAsync(CancellationToken ct) => ValidateKeyAsync(RequireKey(), ct);

    /// <summary>Opens a dictation with <paramref name="key"/> and closes it without audio, which Speechify does not bill.</summary>
    private async Task ValidateKeyAsync(string key, CancellationToken ct)
    {
        await using var dictation = await SpeechifyDictation.OpenAsync(token => _connect(key, SpeechifyStyles.Formal, token),
            _ => Task.FromResult<string?>(null), ct: ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> ExecuteSettingsActionAsync(string id, CancellationToken cancellationToken) =>
        (await ExecuteProfileActionAsync(ProviderId, id, new Dictionary<string, string>(), null, cancellationToken)).Message;

    /// <inheritdoc />
    public async Task<PluginProfileActionResult> ExecuteProfileActionAsync(string profileId, string actionId,
        IReadOnlyDictionary<string, string> values, string? apiKey, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_host is null) throw new InvalidOperationException("Activate the plugin first.");
        if (profileId != ProviderId || actionId != "checkConnection") throw new ArgumentException("Unknown Speechify action.");
        await ValidateKeyAsync(NormalizeKey(apiKey) ?? RequireKey(), cancellationToken);
        return new(L("Connection verified. No changes saved.", "Verbindung geprüft. Keine Änderungen gespeichert."));
    }
}
