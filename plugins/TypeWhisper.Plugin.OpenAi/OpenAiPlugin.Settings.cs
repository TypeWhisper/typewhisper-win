using System.Globalization;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.OpenAi;

public sealed partial class OpenAiPlugin
{
    private string _transcriptionContext = "";
    private string _liveDelay = "low";
    private static readonly string[] LiveDelays = ["minimal", "low", "medium", "high", "xhigh"];

    /// <inheritdoc />
    public bool SupportsLanguageHints => SelectedModelEntry?.LanguageFormat == TranscriptionLanguageFormat.Plural;
    /// <inheritdoc />
    public bool SupportsStreamingCompletion => true;
    /// <inheritdoc />
    public bool SupportsStreamingForPrompt(string? prompt) => SupportsStreaming &&
        (string.IsNullOrWhiteSpace(prompt) || SupportsDictionaryTerms);

    /// <inheritdoc />
    public bool ShowApiKeySettings => _authMode == OpenAiAuthMode.ApiKey;

    /// <inheritdoc />
    public IReadOnlyList<PluginTextSetting> TextSettings => BuildTextSettings().Where(f => f.Id != ReasoningEffortSettingName || SupportsReasoningEffort(_selectedLlmModelId ?? "")).OrderBy(f => SectionFor(f.Id)).Select(f => f with { Section = SectionFor(f.Id), SaveChoiceOnChange = f.Id == AuthModeSettingName, Title = L(f.Title), Description = L(f.Description), Choices = f.Choices.Select(c => c with { Title = L(c.Title) }).ToArray() }).ToArray();

    private IReadOnlyList<PluginTextSetting> BuildTextSettings() =>
    [
        Choice(AuthModeSettingName, "Connection method", ConnectionHelp, _authMode.ToStorageValue(),
            new("api-key", "OpenAI API key"), new("chatgpt", ChatGptChoiceTitle)),
        Choice(SelectedLlmModelSettingName, "Text model", "Default model for text processing. Refresh the model list after changing accounts.", _selectedLlmModelId ?? "", SupportedModels.Select(m => new PluginSettingChoice(m.Id, m.DisplayName)).ToArray()),
        Choice(ReasoningEffortSettingName, "Reasoning effort", "Applied only to models that support reasoning.", EffectiveReasoningEffort(_selectedLlmModelId ?? "") ?? "medium", SupportedReasoningEfforts(_selectedLlmModelId ?? "").Select(v => new PluginSettingChoice(v, v)).ToArray()),
        Choice(TemperatureModeSettingName, "Temperature", "Custom temperature applies only to compatible chat models.", _temperatureMode, new(TemperatureModeProviderDefault, "Provider default"), new(TemperatureModeCustom, "Custom")),
        new(TemperatureValueSettingName, "Custom temperature", "Number between 0 and 2.", _temperatureValue.ToString(CultureInfo.InvariantCulture), 8),
        new("transcriptionContext", "Transcription context", "Optional background for GPT Transcribe and GPT Live Transcribe. Dictionary words are sent separately. This context is sent to OpenAI with your audio.", _transcriptionContext, 8000) { IsMultiline = true },
        Choice("liveDelay", "Live transcription delay", "Lower delay shows results sooner; higher delay gives the model more context.", _liveDelay, LiveDelays.Select(v => new PluginSettingChoice(v, v)).ToArray()),
        Choice(SelectedVoiceSettingName, "Default speech voice", "Default for speech requests without a voice selection. Choose the dictation readback voice in Audio settings.", SelectedVoiceId!, VoiceChoices()),
        new(TtsInstructionsSettingName, "Speech instructions", "Optional tone, pace or accent instructions sent to OpenAI.", _ttsInstructions, 4000) { IsMultiline = true }
    ];

    private string ConnectionHelp
    {
        get
        {
            var help = L("Workflows and prompts use an OpenAI API key or the usage included in your ChatGPT plan. Dictation and speech always require an API key.");
            return _authMode != OpenAiAuthMode.ChatGpt ? help : _chatGpt.Status switch
            {
                OpenAiChatGptStatus.Connected when _chatGpt.IsUsageLimitReached =>
                    help + " " + L("Usage limit reached. Choose Manage usage to check the limits of your plan and of TypeWhisper."),
                OpenAiChatGptStatus.PlanUsageNotAllowed => help + " " + L("TypeWhisper is not allowed to use your ChatGPT plan. Allow it, or choose OpenAI API key."),
                OpenAiChatGptStatus.SignInChanged => help + " " + L("OpenAI has a new sign-in for apps. Sign in once more to keep using ChatGPT."),
                OpenAiChatGptStatus.SignInEnded => help + " " + L("Your ChatGPT sign-in is no longer valid. Sign in again."),
                _ => help
            };
        }
    }

    // The settings page has no other place that always shows the state of the sign-in.
    private string ChatGptChoiceTitle => _chatGpt.Status switch
    {
        OpenAiChatGptStatus.Connected when _chatGpt.IsUsageLimitReached => L("ChatGPT plan (usage limit reached)"),
        OpenAiChatGptStatus.Connected => _chatGpt.ActiveRegistration?.Email is { } email
            ? Format("Using ChatGPT plan ({0})", email) : L("Using ChatGPT plan"),
        OpenAiChatGptStatus.PlanUsageNotAllowed => L("ChatGPT plan (not allowed yet)"),
        OpenAiChatGptStatus.SignInChanged or OpenAiChatGptStatus.SignInEnded => L("ChatGPT plan (sign in again below)"),
        _ => L("ChatGPT plan (sign in below)")
    };

    private string Format(string text, string value) => string.Format(CultureInfo.CurrentCulture, L(text), value);

    // A saved retired voice stays visible as unavailable until another voice is chosen.
    private PluginSettingChoice[] VoiceChoices()
    {
        var choices = AvailableVoices.Select(v => new PluginSettingChoice(v.Id, v.DisplayName)).ToList();
        if (SelectedVoiceId is { } id && OpenAiTtsConfiguration.RetiredVoices.TryGetValue(id, out var retired))
            choices.Add(new(id, string.Format(CultureInfo.CurrentCulture, L("{0} (no longer available)"), retired)));
        return [.. choices];
    }

    private static PluginTextSetting Choice(string id, string title, string description, string value, params PluginSettingChoice[] choices) =>
        new(id, title, description, value) { Choices = choices };

    /// <inheritdoc />
    public Task SaveTextSettingAsync(string id, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var field = TextSettings.SingleOrDefault(f => f.Id == id) ?? throw new ArgumentException("Unknown setting.");
        if (value.Length > field.MaxLength || field.Choices.Count > 0 && !field.Choices.Any(c => c.Value == value))
            throw new ArgumentException("Invalid setting value.");
        switch (id)
        {
            case AuthModeSettingName: SetAuthMode(OpenAiAuthModeExtensions.Parse(value)); break;
            case SelectedLlmModelSettingName: SelectLlmModel(value); break;
            case ReasoningEffortSettingName: SetReasoningEffort(value); break;
            case TemperatureModeSettingName: SetTemperatureMode(value); break;
            case TemperatureValueSettingName:
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature) || !double.IsFinite(temperature) || temperature is < 0 or > 2)
                    throw new ArgumentException("Temperature must be between 0 and 2.");
                SetTemperatureValue(temperature); break;
            case SelectedVoiceSettingName: SelectVoice(value); break;
            case TtsInstructionsSettingName: SetTtsInstructions(value); break;
            case "transcriptionContext": _host?.SetSetting(id, value.Trim()); _transcriptionContext = value.Trim(); break;
            case "liveDelay": _host?.SetSetting(id, value); _liveDelay = value; break;
        }
        _host?.NotifyCapabilitiesChanged();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IReadOnlyList<PluginSettingsAction> SettingsActions =>
    [
        .. _authMode == OpenAiAuthMode.ChatGpt ? ChatGptActions().Select(a => a with { Section = PluginSettingsSection.Connection }) : [],
        new("refresh", L("Refresh models"), L("Fetches text models for the selected account and transcription models for the saved API key."))
            { Section = PluginSettingsSection.TextProcessing }
    ];

    private const string OtherAccountPrefix = "login:";

    private IEnumerable<PluginSettingsAction> ChatGptActions()
    {
        var status = _chatGpt.Status;
        if (status is OpenAiChatGptStatus.Connected or OpenAiChatGptStatus.PlanUsageNotAllowed)
        {
            yield return status == OpenAiChatGptStatus.Connected
                ? new("usage", L("Manage usage"), L("Opens the usage settings of your ChatGPT plan in your browser."))
                : new("allow", L("Allow in ChatGPT"), L("Opens your browser. Allow TypeWhisper there to use your ChatGPT plan."));
            yield return new("logout", L("Sign out of ChatGPT"), L("Removes this plugin's ChatGPT credentials; your API key is retained."));
            yield break;
        }

        var help = L("Opens your browser. Sign in there to use your ChatGPT plan for text processing.");
        var registrations = _chatGpt.Registrations;
        yield return new("login", registrations.FirstOrDefault()?.Email is { } email
            ? Format("Continue with ChatGPT ({0})", email) : L("Continue with ChatGPT"), help);
        foreach (var registration in registrations.Skip(1))
            yield return new(OtherAccountPrefix + registration.ClientId, Format("Continue as {0}", registration.Email ?? registration.ClientId), help);
        if (registrations.Count > 0) yield return new("login-new", L("Add account"), help);
    }

    private static PluginSettingsSection SectionFor(string id) => id switch
    {
        AuthModeSettingName => PluginSettingsSection.Connection,
        "transcriptionContext" or "liveDelay" => PluginSettingsSection.Transcription,
        SelectedVoiceSettingName or TtsInstructionsSettingName => PluginSettingsSection.Speech,
        _ => PluginSettingsSection.TextProcessing
    };

    /// <inheritdoc />
    public async Task<string?> ExecuteSettingsActionAsync(string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // The host shows a returned text, but only a general one for an exception.
        try { return L(await RunSettingsActionAsync(id, cancellationToken)); }
        catch (PluginRequestException ex) { return L(ex.Message); }
    }

    private async Task<string> RunSettingsActionAsync(string id, CancellationToken ct)
    {
        switch (id)
        {
            case "login": return await SignInAsync(_chatGpt.Registrations.FirstOrDefault());
            case "login-new": return await SignInAsync(null);
            case "allow": return await SignInAsync(_chatGpt.ActiveRegistration, asksForConsent: true);
            case "usage":
                _openBrowser(new(OpenAiChatGptService.UsageSettingsUrl));
                return "The usage settings are open in your browser.";
            case "logout":
                return await _chatGpt.SignOutAsync(ct) ? "Signed out of ChatGPT."
                    : "Signed out on this PC, but OpenAI did not confirm it. Also disconnect TypeWhisper in ChatGPT's settings.";
            case "refresh":
                await RefreshAvailableLlmModelsAsync(ct);
                return _lastModelRefreshSucceeded
                    ? "Model list refreshed." : "Some models could not be refreshed. Saved models are kept for unavailable lists. Check your account and connection.";
            default:
                return _chatGpt.Registrations.FirstOrDefault(known => OtherAccountPrefix + known.ClientId == id) is { } registration
                    ? await SignInAsync(registration) : throw new ArgumentException("Unknown settings action.");
        }

        async Task<string> SignInAsync(OpenAiChatGptAccount.Registration? registration, bool asksForConsent = false)
        {
            await SignInWithChatGptAsync(registration, asksForConsent, ct);
            return _chatGpt.Status == OpenAiChatGptStatus.Connected
                ? "You're using your ChatGPT plan. Workflows and prompts in TypeWhisper now count toward its usage. You can manage it in ChatGPT's settings."
                : new OpenAiChatGptException(OpenAiChatGptError.PlanUsageNotAllowed).Message;
        }
    }

    private string SignInPage(OpenAiChatGptException? failure)
    {
        string? language = null;
        try { language = _host?.Localization?.CurrentLanguage; }
        catch (NotSupportedException) { /* As in PluginLocalization: headless hosts have no languages. */ }
        language ??= CultureInfo.CurrentUICulture.Name;
        return OpenAiSignInPage.Html(
            new[] { "de", "ru" }.FirstOrDefault(known => language.StartsWith(known, StringComparison.OrdinalIgnoreCase)) ?? "en",
            failure is null ? L("Back to TypeWhisper") : L("Sign-in failed"),
            L(failure?.Message ?? "You can close this window. TypeWhisper finishes the sign-in."),
            failed: failure is not null);
    }

    /// <inheritdoc />
    public async Task ValidateConfigurationAsync(CancellationToken ct)
    {
        if (!IsConfigured) throw new InvalidOperationException("Store an OpenAI API key first.");
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{BaseUrl}/v1/models");
        request.Headers.Authorization = new("Bearer", _apiKey);
        using var response = await _httpClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"OpenAI API key verification failed (HTTP {(int)response.StatusCode}).");
    }

    private static readonly Lazy<IReadOnlyDictionary<string, string>> GermanStrings = new(() =>
    {
        var path = Path.Combine(Path.GetDirectoryName(typeof(OpenAiPlugin).Assembly.Location)!, "Localization", "de.json");
        try { return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path, System.Text.Encoding.UTF8)) ?? []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return new Dictionary<string, string>(); }
    });
    private string L(string text) => PluginLocalization.Get(_host, text, GermanStrings.Value.GetValueOrDefault(text, text));

    internal static string[] DictionaryKeywords(string? prompt) => string.IsNullOrWhiteSpace(prompt) ? [] :
        PluginDictionaryTerms.ParsePrompt(prompt).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToArray();
}
