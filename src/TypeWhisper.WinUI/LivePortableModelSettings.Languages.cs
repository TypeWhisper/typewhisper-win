using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.PluginHost;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The page of an engine whose models are language packs asks which languages the user speaks. It downloads and removes
// the packs itself. The list is the spoken language of the start page, not a second setting.
internal sealed partial class LivePortableModelSettings
{
    private readonly StackPanel _languages = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    private readonly TextBlock _languageHint = Look.Text("", 13, "MutedBrush"), _languageNote = Look.Text("", 13), _languageSize = Look.Text("", 13, "MutedBrush"), _languageOther = Look.Text("", 13);
    private readonly SettingsCard _languageCard = new();
    private readonly ChoicePicker _addLanguage = new();
    private readonly SettingsRow _addRow = new();
    private readonly HandCursorButton _languagesUse = Button(Loc.T("Use for dictation"));
    private readonly StackPanel _languagesUsePanel = new() { Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
    private readonly Dictionary<string, LanguageRow> _languageRows = new(StringComparer.OrdinalIgnoreCase);
    // The languages removed while a pack downloads. They go once the download ended, because nothing can be saved before.
    private readonly HashSet<string> _dropped = new(StringComparer.OrdinalIgnoreCase);
    private string? _failedLanguage;

    private PortableTranscriptionProvider? LanguagePackProvider => _session.PluginRuntime.TranscriptionProviders.FirstOrDefault(provider => provider.PluginId == _pluginId && provider.ModelsAreLanguagePacks);

    internal static LanguagePack[] Packs(PortableTranscriptionProvider provider) => [.. provider.ModelStates.Select(model =>
        new LanguagePack(model.ModelId, provider.Models.FirstOrDefault(info => info.Id == model.ModelId)?.LanguageCodes ?? [], model.Downloaded))];

    /// <summary>The languages the user speaks with a provider whose models are language packs.</summary>
    internal static IReadOnlyList<string> SpokenLanguages(LocalDictationSession session, PortableTranscriptionProvider provider) =>
        LanguagePacks.Spoken(session.LanguagesOf(provider), Packs(provider));

    private StackPanel CreateLanguages()
    {
        var title = Look.Text(Loc.T("Which languages do you speak?"), 15);
        title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        AutomationProperties.SetLiveSetting(_languageNote, AutomationLiveSetting.Polite);
        var head = new StackPanel { Spacing = 2, Margin = new Thickness(2, 0, 0, 0), Children = { title, _languageHint } };
        _addLanguage.Configure(Loc.T("Add a language"), "add", Loc.T("Add a language"));
        _addRow.Set(Loc.T("Add a language"), control: _addLanguage).Lead(new TypeWhisperGlyph { Kind = "add", Width = 16, Height = 16, Foreground = Look.Brush("AccentBrush") });
        _languageCard.Children.Add(_addRow);
        _addLanguage.SelectionChanged += async code => await AddLanguageAsync(code);
        _languagesUse.HorizontalAlignment = HorizontalAlignment.Left;
        _languagesUse.Click += async (_, _) => { if (UsablePack() is { } row) await UseAsync(row); };
        _languagesUsePanel.Children.Add(_languageOther); _languagesUsePanel.Children.Add(_languagesUse);
        foreach (var part in new UIElement[] { head, _languageCard, _languageNote, _languagesUsePanel, _languageSize }) _languages.Children.Add(part);
        return _languages;
    }

    private Row? UsablePack()
    {
        if (LanguagePackProvider is not { } provider) return null;
        var pack = provider.ModelStates.FirstOrDefault(model => model.Downloaded && model.ModelId == provider.SelectedModelId) ?? provider.ModelStates.FirstOrDefault(model => model.Downloaded);
        return pack is null ? null : _items.GetValueOrDefault((pack.SelectionId, pack.ModelId));
    }

    private void ShowLanguages()
    {
        if (LanguagePackProvider is not { } provider) { _languages.Visibility = Visibility.Collapsed; return; }
        _languages.Visibility = Visibility.Visible;
        var packs = Packs(provider);
        var spoken = LanguagePacks.Spoken(_session.LanguagesOf(provider), packs).Where(code => !_dropped.Contains(code)).ToArray();
        var state = _session.RegistryModelDownload.State;
        var available = !_working && !_reading && !state.IsBusy && !state.IsClosing && _session.CanStartPluginSettingsAction;
        var refusal = LocalDictationSession.ModelDownloadRefusal();
        _languageHint.Text = spoken.Length > 1 ? Loc.T("{0} recognizes which one you speak, once for each dictation.", provider.Name)
            : spoken.Length == 1 ? Loc.T("Add another one if you switch between languages.") : Loc.T("Add your language to download it.");

        foreach (var gone in _languageRows.Keys.Except(spoken, StringComparer.OrdinalIgnoreCase).ToArray()) _languageRows.Remove(gone);
        foreach (var code in spoken)
        {
            if (!_languageRows.TryGetValue(code, out var row))
            {
                _languageRows.Add(code, row = new LanguageRow(SpokenLanguageEditor.LanguageName(code)));
                row.Download.Click += async (_, _) => await DownloadLanguageAsync(code);
                row.Remove.Click += async (_, _) => await RemoveLanguageAsync(code);
            }
            var pack = LanguagePacks.For(code, packs);
            var running = state.IsBusy && _session.ActiveRegistryModelDownload is { } active && active.PluginId == _pluginId && active.ModelId == pack?.ModelId;
            row.Show(pack is null ? Loc.T("Not supported by this provider.") : running ? state.IsRemoval ? Loc.T("Removing…") : Loc.T("Downloading…") : pack.Downloaded ? Loc.T("Ready") : Loc.T("Not downloaded"),
                busy: running, running && !state.IsRemoval ? state.Progress : null,
                offers: pack is { Downloaded: false } && !running, canDownload: available && refusal is null,
                canRemove: available || running && !state.IsRemoval && !_canceling && !state.IsClosing);
        }
        UIElement[] rows = [.. spoken.Select(code => _languageRows[code]), _addRow];
        if (!_languageCard.Children.SequenceEqual(rows))
        {
            var lost = _languageCard.Children.OfType<LanguageRow>().Any(Look.HasFocus);
            _languageCard.Children.Clear();
            foreach (var row in rows) _languageCard.Children.Add(row);
            for (var index = 0; index < spoken.Length; index++) _languageRows[spoken[index]].Divided = index > 0;
            _addRow.Divider = spoken.Length > 0;
            if (lost) { UpdateLayout(); (FocusManager.FindFirstFocusableElement(_addLanguage) as Control)?.Focus(FocusState.Programmatic); }
        }

        var offered = LanguagePacks.Offered(spoken, packs, download: refusal is null);
        _addLanguage.SetOptions([.. offered.Select(code => new Choice(code, SpokenLanguageEditor.LanguageName(code), "")).OrderBy(choice => choice.Label, StringComparer.CurrentCulture)], "", " ");
        _addLanguage.IsEnabled = available && offered.Count > 0;
        // Why a language cannot be added, or what became of the last download.
        SetLanguageText(_languageNote, refusal is not null && packs.Any(pack => !pack.Downloaded) ? refusal
            : state is { IsBusy: false, Succeeded: false, Message: { } message } && _failedLanguage is not null ? message : "");
        var size = packs.Where(pack => pack.Downloaded).Sum(pack => provider.Models.FirstOrDefault(model => model.Id == pack.ModelId)?.EstimatedSizeMB ?? 0);
        SetLanguageText(_languageSize, size > 0 && provider.Locality == TypeWhisper.Core.Models.ContentLocality.Local ? Loc.T("{0} MB on this PC. Your voice stays here.", size) : "");

        var usable = !Dictates && UsablePack() is not null;
        _languagesUsePanel.Visibility = usable ? Visibility.Visible : Visibility.Collapsed;
        _languagesUse.IsEnabled = available;
        SetLanguageText(_languageOther, usable && _session.IsReady && _session.DictationProviders.FirstOrDefault(option => option.Id == _session.ActiveProviderId) is { } other
            ? Loc.T("Dictation uses {0} now.", PluginTexts.Name(other.PluginId, other.Name)) : "");
    }

    private static void SetLanguageText(TextBlock block, string text)
    {
        if (block.Text != text) block.Text = text;
        block.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task AddLanguageAsync(string code)
    {
        if (_working || _reading || LanguagePackProvider is not { } provider) return;
        // The language is in the list from now on, so an interrupted download can be continued there.
        if (_session.SelectPackLanguages(provider, [.. SpokenLanguages(_session, provider), code]) is { } error) { _status.Text = error; return; }
        _status.Text = "";
        if (LanguagePacks.For(code, Packs(provider)) is { Downloaded: false }) await DownloadLanguageAsync(code);
        else { RequestRefresh(); ConfigurationChanged?.Invoke(); }
    }

    private async Task DownloadLanguageAsync(string code)
    {
        if (_working || _reading || _lifetime is not { } lifetime || LanguagePackProvider is not { } provider
            || LanguagePacks.For(code, Packs(provider)) is not { Downloaded: false } pack || provider.ModelStates.FirstOrDefault(model => model.ModelId == pack.ModelId) is not { } model) return;
        // The download would fail without saying what for. The field is right below the languages.
        if (PluginTexts.MissingFor(model) is { Length: > 0 } missing)
        { _failedLanguage = null; _status.Text = missing; RequestRefresh(); ConfigurationChanged?.Invoke(); return; }
        _working = true; _dropped.Clear(); _failedLanguage = null;
        UpdateButtons();
        try
        {
            var error = await _session.DownloadRegistryModelAsync(model);
            if (error is not null && !_dropped.Contains(code))
            {
                _failedLanguage = code;
                if (Current(lifetime) && _session.RegistryModelDownload.State.Message != error) _status.Text = error;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("The download could not finish. Refresh the model status before retrying."); }
        finally
        {
            if (_dropped.Count > 0) await SaveLanguagesAsync(current => [.. SpokenLanguages(_session, current).Where(language => !_dropped.Contains(language))]);
            _dropped.Clear(); _working = false;
            if (IsLoaded) { RequestRefresh(); ConfigurationChanged?.Invoke(); }
        }
    }

    // Right after a pack was downloaded or removed, the session is busy with it for a moment longer and saves nothing.
    private async Task SaveLanguagesAsync(Func<PortableTranscriptionProvider, IReadOnlyList<string>> languages)
    {
        for (var waited = 0; LanguagePackProvider is { } provider; waited++)
        {
            var wanted = languages(provider);
            if (wanted.SequenceEqual(_session.LanguagesOf(provider)) || _session.SelectPackLanguages(provider, wanted) is not { } refused) return;
            if (waited == 100) { _status.Text = refused; return; }
            await Task.Delay(50);
        }
    }

    private async Task RemoveLanguageAsync(string code)
    {
        if (LanguagePackProvider is not { } provider || _lifetime is not { } lifetime) return;
        if (_session.RegistryModelDownload.State.IsBusy)
        {
            // Without the pack the language would stay in the list for nothing. Another language can still need the pack.
            if (_working) _dropped.Add(code);
            var needed = SpokenLanguages(_session, provider).Where(language => !_dropped.Contains(language)).ToArray();
            if (_working && _session.ActiveRegistryModelDownload is { } running && LanguagePacks.Need(needed, running.ModelId, Packs(provider))) { ShowLanguages(); return; }
            if (_session.ActiveRegistryModelDownload is { } active && _items.GetValueOrDefault((active.SelectionId, active.ModelId)) is { } row) await CancelAsync(row);
            return;
        }
        if (_working || _reading) return;
        _working = true; _failedLanguage = null; UpdateButtons();
        IReadOnlyList<string> before = SpokenLanguages(_session, provider), remaining = [];
        var saved = false;
        try
        {
            remaining = SpokenLanguages(_session, provider).Where(language => !language.Equals(code, StringComparison.OrdinalIgnoreCase)).ToArray();
            var name = SpokenLanguageEditor.LanguageName(code);
            if (remaining.Count == 0 && Packs(provider).Any(pack => pack.Downloaded) && (!await Dialogs.ConfirmAsync(this, Loc.T("Remove {0}?", name),
                    Loc.T("It is your last language. {0} cannot write until you add one again.", provider.Name), Loc.T("Remove"), destructive: true) || !Current(lifetime))) return;
            var unneeded = LanguagePacks.Unneeded(code, remaining, Packs(provider));
            if (_session.SelectPackLanguages(provider, remaining) is { } refused) { _status.Text = refused; return; }
            saved = true;
            _status.Text = "";
            // Read again for each pack, because every removal changes the state of the others.
            if (await LanguagePacks.RemoveAsync(unneeded, () => _session.CanStartPluginSettingsAction, async id =>
                    LanguagePackProvider?.ModelStates.FirstOrDefault(model => model.ModelId == id) is not { Downloaded: true } model ? null
                        : model.RemovalBlockedReason ?? await _session.RemoveRegistryModelAsync(model), TimeSpan.FromMilliseconds(50)) is { } error
                && Current(lifetime)) _status.Text = error;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("The model could not be removed. Refresh its status before trying again."); }
        finally
        {
            if (saved && remaining.Count == 0) await SaveLanguagesAsync(current => LanguagePacks.AfterRemoval(before, remaining, Packs(current)));
            _working = false;
            if (IsLoaded) { RequestRefresh(); ConfigurationChanged?.Invoke(); }
        }
    }

    // A spoken language: its name, how it stands, and a cross that removes it.
    private sealed partial class LanguageRow : UserControl
    {
        private readonly TextBlock _state = Look.Text("", 13, "MutedBrush");
        private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1, Width = 160, HorizontalAlignment = HorizontalAlignment.Right };
        private readonly Border _frame;
        internal HandCursorButton Download { get; } = Look.Button(Loc.T("Download"), "SecondaryButtonStyle");
        internal HandCursorButton Remove { get; } = Look.Button("", "SecondaryButtonStyle");

        internal LanguageRow(string name)
        {
            IsTabStop = false;
            HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var title = Look.Text(name, 15);
            title.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold; title.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(Download, Loc.T("Download {0}", name));
            AutomationProperties.SetName(_progress, Loc.T("{0} model operation progress", name));
            Remove.Content = new TypeWhisperGlyph { Kind = "cancel", Width = 12, Height = 12, Foreground = Look.Brush("MutedBrush") };
            Remove.Width = Remove.MinWidth = 32; Remove.Height = Remove.MinHeight = 32; Remove.Padding = new Thickness(0);
            Remove.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent); Remove.BorderThickness = new Thickness(Look.HighContrast ? 1 : 0);
            AutomationProperties.SetName(Remove, Loc.T("Remove {0}", name)); ToolTipService.SetToolTip(Remove, Loc.T("Remove {0}", name));
            _state.HorizontalAlignment = HorizontalAlignment.Right;
            var standing = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { _state, _progress } };
            var layout = new Grid { ColumnSpacing = 12, ColumnDefinitions = { new(), new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } }, Children = { title, standing, Download, Remove } };
            Grid.SetColumn(standing, 1); Grid.SetColumn(Download, 2); Grid.SetColumn(Remove, 3);
            _frame = new Border { Child = layout, MinHeight = 50, Padding = new Thickness(0, 6, 0, 6), BorderBrush = Look.Brush("HairlineBrush") };
            Content = _frame;
        }

        internal bool Divided { set => _frame.BorderThickness = new Thickness(0, value ? 1 : 0, 0, 0); }

        internal void Show(string state, bool busy, double? progress, bool offers, bool canDownload, bool canRemove)
        {
            _state.Text = busy && progress is { } done ? $"{state} {done:P0}" : state;
            _progress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            _progress.IsIndeterminate = busy && progress is null;
            _progress.Value = progress ?? 0;
            // A button that goes would hand the focus to another part of the page.
            var focused = Download.FocusState != FocusState.Unfocused;
            Download.Visibility = offers ? Visibility.Visible : Visibility.Collapsed;
            Download.IsEnabled = canDownload; Remove.IsEnabled = canRemove;
            AutomationProperties.SetHelpText(Remove, state);
            if (focused && !offers) Remove.Focus(FocusState.Programmatic);
        }
    }
}
