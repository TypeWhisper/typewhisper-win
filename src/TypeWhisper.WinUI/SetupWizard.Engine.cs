using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

public sealed partial class SetupWizard
{
    private const string EnginePrefix = "engine:", ProviderPrefix = "provider:", MorePlugins = "plugins";
    // The option picked under "Use other speech recognition"; without a pick the language decides.
    private string? _picked;
    private bool _pickedForLanguage;
    private string _language;
    private SettingsRow? _engineRow, _languageRow;
    private ChoicePicker? _enginePicker, _languagePicker;
    private ProgressBar? _engineProgress;
    private HandCursorButton? _cancelInstallation;
    private TypeWhisperGlyph? _engineReady;
    private ContentControl? _providerSettings;
    private string? _renderedProvider;
    private bool _switching;
    // The option whose state the page shows; a download of another one goes on meanwhile.
    private string? _shownOption;
    private SetupInstallation? _watched;

    // Either one of the recommended engines, or a provider that is already installed.
    private sealed record EngineOption(string Id, string PluginId, SetupEngine? Engine, DictationProviderOption? Provider)
    {
        internal string Name => Engine?.Name ?? Provider!.Name;
        internal bool Cloud => Provider?.Cloud == true;
    }

    private void Watch(SetupInstallation? installation)
    {
        if (_watched is not null) _watched.Changed -= Changed;
        _watched = installation;
        if (_watched is not null) _watched.Changed += Changed;
    }

    private string StartLanguage() => !Ready ? SetupEngine.StartLanguage(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
        : _session.SelectedLanguages is [var single] ? single : "auto";

    private DictationProviderOption? ActiveProvider(IReadOnlyList<DictationProviderOption> providers) =>
        providers.FirstOrDefault(item => item.Id == _session.ActiveProviderId);

    private static EngineOption OptionFor(SetupEngine engine, IReadOnlyList<DictationProviderOption> providers) =>
        new(EnginePrefix + engine.PluginId, engine.PluginId, engine, providers.FirstOrDefault(item => item.PluginId == engine.PluginId));

    // A plugin can offer several providers, such as one for each connection, so the provider's own id counts.
    private static EngineOption OptionFor(DictationProviderOption provider, IReadOnlyList<DictationProviderOption> providers) =>
        SetupEngine.All.FirstOrDefault(item => item.PluginId == provider.PluginId) is { } engine ? OptionFor(engine, providers)
            : new(ProviderPrefix + provider.Id, provider.PluginId, null, provider);

    // Null once the picked provider is gone.
    private EngineOption? Picked(IReadOnlyList<DictationProviderOption> providers) =>
        SetupEngine.All.FirstOrDefault(item => EnginePrefix + item.PluginId == _picked) is { } engine ? OptionFor(engine, providers)
            : providers.FirstOrDefault(item => ProviderPrefix + item.Id == _picked) is { } provider ? OptionFor(provider, providers) : null;

    private EngineOption CurrentEngine(IReadOnlyList<DictationProviderOption> providers)
    {
        var active = ActiveProvider(providers);
        if (LocalDictationSession.TranscriptionSelectionLocked)
        {
            if (active is not null) return OptionFor(active, providers);
            // The required plugin is not installed yet, so no provider stands for it.
            if (SetupEngine.ForProvider(_session.ActiveProviderId) is { } enforced) return OptionFor(enforced, providers);
        }
        if (Picked(providers) is { } picked) return picked;
        if (SetupInstallation.Latest is { Running: true } running) return OptionFor(running.Engine, providers);
        return Ready && active is not null ? OptionFor(active, providers) : OptionFor(SetupEngine.For(_language), providers);
    }

    private void RenderEngine()
    {
        var language = new SettingsCard();
        _languagePicker = new ChoicePicker();
        _languagePicker.Configure(Loc.T("Spoken language"), "language", Loc.T("Spoken language"));
        _languagePicker.SelectionChanged += SelectLanguage;
        _languageRow = new SettingsRow().Set(Loc.T("Which language do you speak?"), "", _languagePicker).Icon("language");
        language.Add(_languageRow);
        _pickers.Add(_languagePicker);
        _body.Children.Add(language);

        var card = new SettingsCard();
        var state = new Grid { VerticalAlignment = VerticalAlignment.Center };
        _cancelInstallation = Look.Button(Loc.T("Cancel"), "QuietButtonStyle", () => SetupInstallation.Latest?.Cancel());
        _engineReady = new TypeWhisperGlyph { Kind = "check", Width = 20, Height = 20, Foreground = Look.Brush("SuccessBrush"), VerticalAlignment = VerticalAlignment.Center };
        _cancelInstallation.Padding = new Thickness(8, 5, 8, 5); _cancelInstallation.Margin = new Thickness(0, 0, -8, 0);
        state.Children.Add(_cancelInstallation); state.Children.Add(_engineReady);
        _engineProgress = new ProgressBar { Minimum = 0, Maximum = 1, Height = 4, Visibility = Visibility.Collapsed, Foreground = Look.Brush("AccentBrush") };
        AutomationProperties.SetName(_engineProgress, Loc.T("Download"));
        _engineRow = new SettingsRow().Set("", "", state).Icon("signal").Below(_engineProgress);
        card.Add(_engineRow);
        _enginePicker = new ChoicePicker { HideValue = true };
        _enginePicker.Configure(Loc.T("Use other speech recognition"), "chip", Loc.T("Use other speech recognition"));
        _enginePicker.SelectionChanged += PickEngine;
        card.Add(new SettingsRow().Set(Loc.T("Use other speech recognition"), "", _enginePicker));
        _pickers.Add(_enginePicker);
        _body.Children.Add(card);
        _providerSettings = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, IsTabStop = false };
        _body.Children.Add(_providerSettings);
    }

    private void RefreshEngine()
    {
        if (_engineRow is null || _enginePicker is null || _languagePicker is null) return;
        var providers = _session.DictationProviders;
        var option = CurrentEngine(providers);
        var locked = LocalDictationSession.TranscriptionSelectionLocked;
        // Policy may require a model that is not on this PC yet. Setup downloads that one.
        var isRequired = option.Provider?.Id == _session.ActiveProviderId || option.PluginId.Equals(_session.ActiveProviderId, StringComparison.OrdinalIgnoreCase);
        var required = locked && isRequired ? _session.EnforcedModelId : null;
        if (required is not null && option.Engine is { } known) option = option with { Engine = Required(known, required, option.Provider) };
        _shownOption = option.Id;
        var latest = SetupInstallation.Latest is { } ended && EnginePrefix + ended.Engine.PluginId == option.Id ? ended : null;
        var replaces = SetupInstallation.Latest is { Running: true } && latest is null;
        var running = latest is { Running: true };
        var selected = option.Provider is { } provided && provided.Id == _session.ActiveProviderId;
        var active = Ready && selected;
        var loading = !running && !active && selected && _session.OverlayState.Phase == DictationPhase.LoadingModel;
        var downloaded = Downloaded(option);
        // Policy may refuse the download or the provider; the reason stands where the size would.
        var refusal = locked && !active && (required is null || option.Engine is null) ? _session.SelectionLockReason() ?? Loc.T("Managed by your organization")
            : option.Provider?.Refusal ?? (!active && !downloaded && option.Engine is not null ? LocalDictationSession.ModelDownloadRefusal() : null);

        Stage(Loc.T("Speech recognition"), option.Cloud ? Loc.T("{0} turns your recordings into text on its servers.", option.Name)
            : Loc.T("It runs on this PC. Your voice stays here."));

        _engineRow.Title = active ? _session.ActiveModelName : option.Name;
        _engineRow.Description = running ? InstallationText(latest!) : active ? Loc.T("Ready") : loading ? Loc.T("Getting ready…")
            : refusal ?? (option.Engine is not { } engine ? option.Provider!.Status
                : downloaded ? Loc.T("Already on this PC")
                : replaces ? Loc.T("{0} · replaces the running download", Size(engine))
                : locked ? Loc.T("Managed by your organization")
                : _picked is null || _pickedForLanguage ? Loc.T("Recommended · {0}", Size(engine)) : Size(engine));
        _failure = latest?.State == SetupInstallation.Stage.Failed && !active ? latest.Error : null;
        _cancelInstallation!.Visibility = running && latest!.State != SetupInstallation.Stage.Loading ? Visibility.Visible : Visibility.Collapsed;
        _engineReady!.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        _engineProgress!.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        _engineProgress.IsIndeterminate = running && latest!.Progress is null;
        if (latest?.Progress is { } progress) _engineProgress.Value = progress;

        if (active && !running)
        {
            // From here on the page shows the language dictation really uses.
            _language = StartLanguage();
            _error = latest?.TakeLanguageError() ?? _error;
        }
        ShowLanguages(active);
        ShowEngines(providers, option, locked || _switching);
        ShowProviderSettings(option, active);

        if (active || running || loading) Main(Loc.T("Continue"), () => Move(SetupState.Shortcut));
        else if (_switching) Main(Loc.T("Getting ready…"), null);
        else if (refusal is not null) Main(Loc.T("Continue"), null, refusal);
        else if (option.Engine is { } chosen)
            Main(latest?.State == SetupInstallation.Stage.Failed ? Loc.T("Try again") : downloaded ? Loc.T("Use {0}", option.Name) : Loc.T("Download and set up"), () => Install(chosen));
        else if (option.Provider is { Ready: true } provider) Main(Loc.T("Use {0}", PluginTexts.Name(provider.PluginId, provider.Name)), () => _ = UseProviderAsync(provider));
        else Main(Loc.T("Continue"), null, option.Provider?.Status);
    }

    private bool Downloaded(EngineOption option) => option.Engine is { } engine
        && option.Provider?.Models.Any(model => model.Id == engine.ModelId && model.Ready) == true;

    private static SetupEngine Required(SetupEngine known, string modelId, DictationProviderOption? provider)
    {
        var model = provider?.Models.FirstOrDefault(item => item.Id.Equals(modelId, StringComparison.OrdinalIgnoreCase));
        // The size is only known for the model setup recommends.
        return known.ModelId.Equals(modelId, StringComparison.OrdinalIgnoreCase) ? known
            : known with { ModelId = model?.Id ?? modelId, Name = model?.Name ?? modelId, SizeMegabytes = 0 };
    }

    private static string Size(SetupEngine engine) => Loc.T("about {0} MB", engine.SizeMegabytes);

    internal static string InstallationText(SetupInstallation installation)
    {
        var part = installation.Progress;
        var size = installation.Engine.SizeMegabytes;
        return installation.State switch
        {
            SetupInstallation.Stage.Installing => part is null ? Loc.T("Installing…") : Loc.T("Installing · {0:0}%", part * 100),
            SetupInstallation.Stage.Downloading when part is null => Loc.T("Almost done…"),
            SetupInstallation.Stage.Downloading => size == 0 ? Loc.T("Downloading · {0:0}%", part * 100)
                : Loc.T("Downloading · {0} of {1} MB", Math.Round(part.Value * size), size),
            SetupInstallation.Stage.Loading => Loc.T("Getting ready…"),
            _ => ""
        };
    }

    private void Install(SetupEngine engine)
    {
        _error = null;
        Watch(SetupInstallation.Start(_session, engine, _language));
        Refresh();
        _next.Focus(FocusState.Programmatic);
    }

    private async Task UseProviderAsync(DictationProviderOption provider)
    {
        var model = provider.Models.FirstOrDefault(item => item.Id == provider.SelectedModelId && item.Ready) ?? provider.Models.First(item => item.Ready);
        // Each provider remembers its own language, so the one on the page has to go along.
        var language = _language;
        _switching = true; _error = null; Refresh();
        try
        {
            await SetupInstallation.GiveWayAsync();
            _error = await _session.SelectProviderModelAsync(provider.Id, model.Id) ?? SetupInstallation.ApplyLanguage(_session, language);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { _error = Loc.T("Model selection failed: {0}", ex.Message); }
        finally
        {
            _switching = false;
            // The button was disabled meanwhile, which moved the focus away from it.
            if (!_closing) { Refresh(); _next.Focus(FocusState.Programmatic); }
        }
    }

    private void ShowLanguages(bool active)
    {
        var several = active && _session.SelectedLanguages is { Count: > 1 } selected ? string.Join(", ", selected.Select(SpokenLanguageEditor.LanguageName)) : null;
        var likely = global::Windows.System.UserProfile.GlobalizationPreferences.Languages.Select(tag => tag.Split('-')[0])
            .Append(CultureInfo.CurrentUICulture.TwoLetterISOLanguageName).Concat(["en", "es", "fr", "de", "pt"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var choices = SetupEngine.AllLanguages.Select(code => (Code: code, Name: SpokenLanguageEditor.LanguageName(code)))
            // Windows gives a language it does not know the code as its name.
            .Where(item => !item.Name.Equals(item.Code, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Name, StringComparer.CurrentCulture)
            .Select(item => new Choice(item.Code, item.Name, "") { Likely = likely.Contains(item.Code) })
            .Prepend(new("auto", Loc.T("Automatic"), Loc.T("Recognizes the language while you speak")) { Likely = true }).ToArray();
        _languagePicker!.SetOptions(choices, several is null ? _language : "", several);
        _languagePicker.IsEnabled = !_switching;
        // Such a provider takes no language, so the one chosen before does not count for it.
        _languageRow!.Description = active && _session.SelectableLanguages.Count == 0 ? Loc.T("This provider chooses the language itself.") : "";
    }

    private void SelectLanguage(string language)
    {
        if (_closing) return;
        _language = language; _error = null;
        // A model that is on its way takes the language once it is ready.
        var coming = SetupInstallation.Latest is { Running: true } running ? running : null;
        var takes = coming is not null ? coming.Engine.Recognizes(language) : !Ready || Recognizes(language);
        if (takes && coming is not null) coming.Language = language;
        else if (takes && Ready) _error = _session.SelectLanguages(language == "auto" ? [] : [language]);
        // The model does not know the language, so setup recommends one that does.
        if (!takes) { _picked = EnginePrefix + SetupEngine.For(language).PluginId; _pickedForLanguage = true; }
        else if (_pickedForLanguage || !Ready || coming is not null) { _picked = null; _pickedForLanguage = false; }
        Refresh();
    }

    // Whether the active engine recognizes the language. The session also lists languages an engine only formats, so
    // for its own engines setup goes by what it knows about them.
    private bool Recognizes(string language) => language == "auto" ? _session.DetectsLanguage
        : SetupEngine.All.FirstOrDefault(engine => engine.PluginId == ActiveProvider(_session.DictationProviders)?.PluginId)?.Recognizes(language) ?? _session.SelectableLanguages.Contains(language);

    private void ShowEngines(IReadOnlyList<DictationProviderOption> providers, EngineOption current, bool busy)
    {
        var choices = SetupEngine.All.Select(engine => new Choice(EnginePrefix + engine.PluginId, engine.Name,
                Loc.T("{0} languages", engine.Languages.Count) + " · " + Size(engine)) { PluginId = engine.PluginId })
            .Concat(providers.Where(provider => SetupEngine.All.All(engine => engine.PluginId != provider.PluginId))
                .Select(provider => new Choice(ProviderPrefix + provider.Id, PluginTexts.Name(provider.PluginId, provider.Name),
                    provider.Refusal ?? (provider.Cloud ? Loc.T("{0} - cloud", provider.Status) : Loc.T("{0} - on device", provider.Status)),
                    provider.Refusal is null) { PluginId = provider.PluginId }))
            .Append(new(MorePlugins, Loc.T("More in Plugins…"), Loc.T("Such as Groq, OpenAI or Deepgram")) { Icon = "market" }).ToArray();
        _enginePicker!.SetOptions(choices, current.Id, "");
        _enginePicker.IsEnabled = !busy;
    }

    private void PickEngine(string id)
    {
        if (_closing) return;
        if (id == MorePlugins) { _exit(SettingsWindow.DiscoverCategory); return; }
        _error = null; _pickedForLanguage = false;
        _picked = id;
        Refresh();
    }

    // A provider that needs an account or a key is set up right here.
    private void ShowProviderSettings(EngineOption option, bool active)
    {
        var wanted = option.Engine is null && !active ? option.PluginId : null;
        if (_renderedProvider == wanted) return;
        _renderedProvider = wanted;
        _providerSettings!.Content = wanted is null ? null : new LivePortablePluginSettings(_session, wanted);
    }
}
