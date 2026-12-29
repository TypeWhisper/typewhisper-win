using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal sealed partial class LivePortableModelSettings : UserControl
{
    private readonly LiveLocalTtsModelSettings _localTts;
    private readonly LiveDiarizationModelSettings _diarization;
    internal event Action? ConfigurationChanged;
    private readonly LocalDictationSession _session;
    private readonly string _pluginId;
    private readonly PluginModelLists _lists = new();
    // The order of the plugin, which the lists keep.
    private (string Provider, string Model)[] _order = [];
    private readonly TextBlock _status = Label("");
    private readonly TextBlock _llm = Label("");
    private readonly HandCursorButton _refresh;
    private readonly StackPanel _cloudPanel = new() { Spacing = 8 };
    private readonly TextBlock _cloudTitle = Label(Loc.T("Transcription model"), 14);
    private readonly ComboBox _cloudModel = new() { DisplayMemberPath = nameof(PortableDownloadableModel.DisplayName), HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 40 };
    private readonly TextBlock _cloudStatus = Label("");
    private readonly HandCursorButton _cloudUse = Button(Loc.T("Use for dictation"));
    private readonly LiveLocalLlmModelSettings _localLlm;
    internal bool HasLocalLlmModels { get; set; }
    private bool _cloudMode;
    // Whether the plugin brings a setting of its own for the model, which then takes the place of the list here.
    private bool _hasModelSetting;
    private bool _settingCloudModel;
    internal bool HasLocalTtsModels { get; set; }
    internal bool ShowLlmSummary { get; set; } = true;
    internal IReadOnlyList<HashSet<string>> TranscriptionModelSettingChoices { get; set; } = [];
    private readonly Dictionary<(string Provider, string Model), Row> _items = [];
    private CancellationTokenSource? _lifetime;
    private bool _reading;
    private readonly HoldNote _hold;
    private bool _working;
    private Row? _loadingRow;
    private bool _canceling;
    private int _queued;
    private bool _reloadRequested;

    internal LivePortableModelSettings(LocalDictationSession session, string pluginId)
    {
        _session = session; _pluginId = pluginId;
        _refresh = Button(Loc.T("Refresh models"));
        _status.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => _status.Visibility = string.IsNullOrWhiteSpace(_status.Text) ? Visibility.Collapsed : Visibility.Visible);
        _status.Visibility = Visibility.Collapsed;
        var content = new StackPanel { Spacing = 10 };
        _cloudPanel.Children.Add(_cloudTitle);
        _cloudPanel.Children.Add(_cloudModel); _cloudPanel.Children.Add(_cloudStatus); _cloudPanel.Children.Add(_cloudUse);
        _cloudPanel.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(_cloudStatus, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_cloudModel, Loc.T("Transcription model"));
        _cloudUse.Click += async (_, _) =>
        { if (_cloudModel.SelectedItem is PortableDownloadableModel model && _items.TryGetValue((model.SelectionId, model.ModelId), out var row)) await UseAsync(row); };
        _cloudModel.SelectionChanged += async (_, _) =>
        {
            if (_settingCloudModel || !_cloudModel.IsLoaded || _cloudModel.SelectedItem is not PortableDownloadableModel model) return;
            // Another model of the service that dictates is used at once. On any other page the choice only counts for this plugin.
            if (_items.TryGetValue((model.SelectionId, model.ModelId), out var row)) await UseAsync(row, dictate: Dictates);
        };
        _localTts = new(session, pluginId);
        content.Children.Add(_localTts);
        _diarization = new(session, pluginId);
        content.Children.Add(_diarization);
        _localLlm = new(session, pluginId) { Visibility = Visibility.Collapsed };
        content.Children.Add(_localLlm);
        _refresh.HorizontalAlignment = HorizontalAlignment.Left;
        _lists.Below(_refresh);
        _hold = new(session, QueueUpdate);
        content.Children.Add(_status); content.Children.Add(_hold); content.Children.Add(_cloudPanel); content.Children.Add(CreateLanguages()); content.Children.Add(_lists); content.Children.Add(_llm);
        Content = content;
        AutomationProperties.SetLiveSetting(_status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _refresh.Click += (_, _) => RequestRefresh();
        // The plugin page moves this view whenever it renders again, for example after a download.
        ViewSubscriptions.Attach(this, () =>
        {
            _lifetime = new();
            session.Changed += Changed;
            session.RegistryModelDownload.Changed += Changed;
        }, () =>
        {
            foreach (var row in _items.Values) foreach (var credential in row.Credentials.Values) credential.Input.Password = "";
            session.Changed -= Changed;
            session.RegistryModelDownload.Changed -= Changed;
            try { _lifetime?.Cancel(); }
            catch (AggregateException) { /* The canceled view cannot admit another read or command. */ }
            _lifetime?.Dispose();
            _lifetime = null;
        });
        Loaded += (_, _) => RequestRefresh();
    }

    // Provider state reads acquire a lease and notify Session. Never call them from Changed.
    internal void RequestRefresh()
    {
        _reloadRequested = true;
        QueueUpdate();
    }

    private void Changed() => QueueUpdate();
    private void QueueUpdate()
    {
        if (Interlocked.Exchange(ref _queued, 1) != 0) return;
        if (!DispatcherQueue.Enqueue(async () =>
        {
            Interlocked.Exchange(ref _queued, 0);
            if (!IsLoaded) return;
            UpdateButtons();
            if (_reloadRequested && !_reading && !_working && !_session.RegistryModelDownload.State.IsBusy)
            {
                _reloadRequested = false;
                await ReadModelsAsync();
            }
        })) Interlocked.Exchange(ref _queued, 0);
    }

    private async Task ReadModelsAsync()
    {
        if (_lifetime is not { } lifetime) return;
        var token = lifetime.Token;
        _reading = true; UpdateButtons();
        try
        {
            var localTts = await _session.PluginRuntime.UseConfigurationAsync(_pluginId,
                (plugin, _) => Task.FromResult(plugin is ILocalTtsModelManagement), token);
            if (!Current(lifetime)) return;
            _localTts.Visibility = localTts ? Visibility.Visible : Visibility.Collapsed;
            var models = new List<PortableDownloadableModel>();
            foreach (var provider in _session.PluginRuntime.TranscriptionProviders.Where(p => p.PluginId == _pluginId).ToArray())
                models.AddRange(await _session.PluginRuntime.GetModelStatesAsync(provider.SelectionId, token));
            if (!Current(lifetime)) return;
            var keys = models.Select(m => (m.SelectionId, m.ModelId)).ToHashSet();
            if (_session.RegistryModelDownload.State.IsBusy && _session.ActiveRegistryModelDownload is { } active && active.PluginId == _pluginId)
                keys.Add((active.SelectionId, active.ModelId));
            foreach (var key in _items.Keys.Where(key => !keys.Contains(key)).ToArray()) _items.Remove(key);
            foreach (var model in models) SetRow(model);
            _order = [.. models.Select(model => (model.SelectionId, model.ModelId))];
            _cloudMode = models.Count > 0 && models.All(m => !m.SupportsDownload && !m.SupportsRemoval)
                && models.Select(m => m.SelectionId).Distinct().Count() == 1;
            _hasModelSetting = _cloudMode && TranscriptionModelSettingChoices.Any(choices =>
                choices.SetEquals(models.Select(model => model.ModelId)));
            _cloudTitle.Visibility = _cloudModel.Visibility = _hasModelSetting ? Visibility.Collapsed : Visibility.Visible;
            // Local plugins ship a fixed model list and report download changes themselves; only provider catalogs
            // that are fetched from an account can change on request.
            var localCatalog = models.Count > 0 && models.All(m => m.SupportsDownload);
            _refresh.Visibility = _cloudMode || localCatalog || !_session.PluginRuntime.TranscriptionProviders.Any(p => p.PluginId == _pluginId)
                ? Visibility.Collapsed : Visibility.Visible;
            _localLlm.Visibility = HasLocalLlmModels ? Visibility.Visible : Visibility.Collapsed;
            _settingCloudModel = true;
            try
            {
                _cloudModel.ItemsSource = _cloudMode ? models : [];
                var selectedId = _session.PluginRuntime.TranscriptionProviders.FirstOrDefault(p => p.PluginId == _pluginId)?.SelectedModelId;
                _cloudModel.SelectedItem = models.FirstOrDefault(m => m.ModelId == selectedId);
            }
            finally { _settingCloudModel = false; }
            _llm.Visibility = ShowLlmSummary && !HasLocalLlmModels ? Visibility.Visible : Visibility.Collapsed;
            var llms = _session.LlmProviders.Where(p => p.PluginId == _pluginId).ToArray();
            var diarization = _session.PluginRuntime.DiarizationProviders.Any(p => p.PluginId == _pluginId);
            _llm.Text = models.Count == 0 && llms.Length == 0 && !localTts && !HasLocalLlmModels && !diarization ? Loc.T("No model providers are currently enabled.") :
                string.Join("\n", llms.Select(p => Loc.T("For rewriting text: {0}", string.Join(", ", p.Models.Select(m => m.DisplayName)))));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("Model status could not be read. Refresh after the current plugin operation finishes."); }
        finally
        {
            _reading = false;
            if (Current(lifetime)) UpdateButtons();
            if (IsLoaded && _reloadRequested) QueueUpdate();
        }
    }

    /// <summary>Whether a token was typed that is not saved.</summary>
    internal bool HasUnsavedInput => _items.Values.Any(row => row.Credentials.Values.Any(credential => credential.Input.Password.Length > 0));

    // The plugin dictates now, with whichever of its models.
    private bool Dictates => _items.Values.Any(row => _session.UsesRegistryProvider && _session.ActiveProviderId == LocalDictationSession.SessionProviderId(row.Model.SelectionId));

    // The button to read the list again stays while a provider has no models yet or a read failed.
    private void ShowLists()
    {
        ShowLanguages();
        var rows = _cloudMode ? [] : _items.Where(item => !ShownAsLanguage(item.Value.Model)).OrderBy(item => Array.IndexOf(_order, item.Key) is >= 0 and var place ? place : int.MaxValue).Select(item => item.Value);
        _lists.Show(rows.Select(row => (row.View, !row.Model.SupportsDownload || row.Model.Downloaded)),
            always: !_cloudMode && _refresh.Visibility == Visibility.Visible && _session.PluginRuntime.TranscriptionProviders.Any(provider => provider.PluginId == _pluginId && !provider.ModelsAreLanguagePacks));
    }

    // The list of languages stands for the packs of its provider. A pack that needs a token keeps its row, where the token is entered.
    private bool ShownAsLanguage(PortableDownloadableModel model) => LanguagePackProvider is { } provider && provider.SelectionId == model.SelectionId
        && !model.Requirements.Any(requirement => requirement.Kind == PluginModelDownloadRequirementKind.Credential);

    private void SetRow(PortableDownloadableModel model)
    {
        var key = (model.SelectionId, model.ModelId);
        if (!_items.TryGetValue(key, out var row))
        {
            row = new Row(model);
            _items.Add(key, row);
            var captured = row;
            row.View.Pressed += async () => { if (captured.CanDownload) await DownloadAsync(captured); else await UseAsync(captured); };
            row.View.Cancelled += async () => await CancelAsync(captured);
            row.View.Menu = () => [new(Loc.T("Remove from this PC…"), async () => await RemoveAsync(captured), captured.CanRemove)];
        }
        if (!SameOwner(row.Model, model)) foreach (var credential in row.Credentials.Values) credential.Input.Password = "";
        row.Model = model;
        var requirements = model.Requirements.Where(r => r.Kind == PluginModelDownloadRequirementKind.Credential).ToArray();
        foreach (var old in row.Credentials.Keys.Where(id => !requirements.Any(r => r.Id == id)).ToArray())
        { row.View.Extra.Children.Remove(row.Credentials[old].Panel); row.Credentials.Remove(old); }
        foreach (var requirement in requirements)
        {
            if (!row.Credentials.TryGetValue(requirement.Id, out var credential))
            {
                credential = new CredentialRow(ModelDownloadRequirementTitle.For(requirement.Title, requirement.IsRequired));
                row.Credentials.Add(requirement.Id, credential); row.View.Extra.Children.Add(credential.Panel);
                var capturedRow = row; var capturedCredential = credential; var id = requirement.Id;
                credential.Save.Click += async (_, _) => await SaveCredentialAsync(capturedRow, id, capturedCredential, clear: false);
                credential.Clear.Click += async (_, _) => await SaveCredentialAsync(capturedRow, id, capturedCredential, clear: true);
            }
            credential.Input.PlaceholderText = requirement.IsSatisfied ? Loc.T("Saved. Enter a new one to replace it.") : Loc.T("Enter download token");
            credential.Clear.Visibility = requirement.IsSatisfied ? Visibility.Visible : Visibility.Collapsed;
        }
        row.View.Name(model.DisplayName);
    }

    private bool Current(CancellationTokenSource lifetime) => IsLoaded && ReferenceEquals(_lifetime, lifetime) && !lifetime.IsCancellationRequested;
    private static bool SameOwner(PortableDownloadableModel left, PortableDownloadableModel right) =>
        left.PluginId == right.PluginId && left.SelectionId == right.SelectionId && left.ModelId == right.ModelId &&
        left.Generation == right.Generation && left.Version == right.Version && left.EngineIdentity == right.EngineIdentity;

    private async Task SaveCredentialAsync(Row row, string id, CredentialRow credential, bool clear)
    {
        if (_working || _reading || _lifetime is not { } lifetime || !_session.CanStartPluginSettingsAction
            || _session.RegistryModelDownload.State.IsBusy) return;
        var expected = row.Model;
        var value = clear ? null : credential.Input.Password;
        _working = true; UpdateButtons();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        void CancelForRecording() => cancellation.Cancel();
        _session.RecordingStarting += CancelForRecording;
        try
        {
            var result = await _session.PluginRuntime.UpdateModelDownloadCredentialAsync(expected, id, value, cancellation.Token);
            if (Current(lifetime))
            {
                if (result.Succeeded) credential.Input.Password = "";
                _status.Text = result.Message ?? (result.Succeeded ? Loc.T("Download credential saved.") : Loc.T("The credential could not be saved."));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("The download credential could not be updated. Refresh and try again."); }
        finally { _session.RecordingStarting -= CancelForRecording; _working = false; if (IsLoaded) RequestRefresh(); }
    }

    private async Task UseAsync(Row row, bool dictate = true)
    {
        if (_working || _reading || _lifetime is not { } lifetime || !row.CanUse) return;
        var expected = row.Model;
        _loadingRow = row;
        _working = true; UpdateButtons();
        try
        {
            if (!Current(lifetime)) return;
            await SetupInstallation.GiveWayAsync();
            var error = await _session.UseRegistryModelAsync(expected, dictate);
            // The row or the head of the page says that the model is in use.
            if (Current(lifetime)) _status.Text = error ?? "";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("The model could not be selected. Refresh its status and try again."); }
        finally { _loadingRow = null; _working = false; if (IsLoaded) { RequestRefresh(); ConfigurationChanged?.Invoke(); } }
    }

    private async Task DownloadAsync(Row row)
    {
        if (_working || _reading || _lifetime is not { } lifetime || !row.CanDownload) return;
        _working = true; UpdateButtons();
        try
        {
            var error = await _session.DownloadRegistryModelAsync(row.Model);
            if (Current(lifetime)) _status.Text = error ?? Loc.T("{0} is on this PC now. Press Use to dictate with it.", row.Model.DisplayName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("The download could not finish. Refresh the model status before retrying."); }
        finally { _working = false; if (IsLoaded) { RequestRefresh(); ConfigurationChanged?.Invoke(); } }
    }

    private async Task CancelAsync(Row row)
    {
        if (_canceling || _lifetime is not { } lifetime || !IsActive(row.Model)) return;
        _canceling = true;
        UpdateButtons();
        try
        {
            await _session.CancelRegistryModelDownloadAsync();
            if (Current(lifetime)) _status.Text = _session.RegistryModelDownload.State.Message ?? Loc.T("Model operation stopped.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("The model operation could not finish stopping. Wait before retrying."); }
        finally { _canceling = false; if (IsLoaded) { RequestRefresh(); ConfigurationChanged?.Invoke(); } }
    }

    private async Task RemoveAsync(Row row)
    {
        if (_working || _reading || _lifetime is not { } lifetime || !row.CanRemove) return;
        var expected = row.Model;
        _working = true; UpdateButtons();
        try
        {
            // The plugin's selected model is unloaded first and leaves the plugin without a usable model.
            var selected = _session.PluginRuntime.TranscriptionProviders.FirstOrDefault(p => p.PluginId == _pluginId
                && p.SelectionId == expected.SelectionId)?.SelectedModelId == expected.ModelId;
            var message = selected
                ? Loc.T("This model is selected. It will be unloaded and its downloaded files removed. Download or choose another model before dictating with this plugin. The plugin and its settings will be kept.")
                : Loc.T("Downloaded files for this model will be removed. You will need to download it again before using it. The plugin and its settings will be kept.");
            if (!await Dialogs.ConfirmAsync(this, Loc.T("Remove {0}?", expected.DisplayName), message, Loc.T("Remove model"), destructive: true)
                || !Current(lifetime)) return;
            var error = await _session.RemoveRegistryModelAsync(expected);
            if (Current(lifetime)) _status.Text = error ?? Loc.T("Model removed. Download it again to use it.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("The model could not be removed. Refresh its status before trying again."); }
        finally { _working = false; if (IsLoaded) { RequestRefresh(); ConfigurationChanged?.Invoke(); } }
    }

    private bool IsActive(PortableDownloadableModel model) => _session.ActiveRegistryModelDownload is { } active && SameOwner(active, model);
    private void UpdateButtons()
    {
        var state = _session.RegistryModelDownload.State;
        // The download owns the provider lease. Its detached snapshot must provide
        // progress and Cancel even before a fresh view can read the model registry.
        if (state.IsBusy && _session.ActiveRegistryModelDownload is { } activeModel && activeModel.PluginId == _pluginId)
            SetRow(activeModel);
        var available = !_working && !_reading && !state.IsBusy && !state.IsClosing && _session.CanStartPluginSettingsAction;
        _refresh.IsEnabled = available;
        // The models of the other cards say it themselves.
        _hold.Applies = !_working && !_reading && !(state.IsBusy && _session.ActiveRegistryModelDownload?.PluginId == _pluginId) && _items.Count > 0;
        // The head of the page says how many languages all of the models know.
        var sameLanguages = _session.PluginRuntime.TranscriptionProviders.Where(p => p.PluginId == _pluginId).SelectMany(p => p.Models).Select(m => m.LanguageCount).Distinct().Count() == 1;
        foreach (var row in _items.Values)
        {
            row.View.Extra.IsHitTestVisible = available;
            foreach (var credential in row.Credentials.Values) foreach (var control in credential.Panel.Children.OfType<Control>()) control.IsEnabled = available;
            var model = row.Model;
            var provider = _session.PluginRuntime.TranscriptionProviders.FirstOrDefault(p => p.PluginId == _pluginId && p.SelectionId == model.SelectionId);
            var info = provider?.Models.FirstOrDefault(m => m.Id == model.ModelId);
            var active = IsActive(model);
            var running = active && state.IsBusy;
            var loading = ReferenceEquals(_loadingRow, row);
            var selected = _session.IsRegistryModelSelected(model) && provider?.Ready == true;
            var missing = model.SupportsDownload && !model.Downloaded;
            var required = string.Join("\n", model.Requirements.Where(r => r.IsRequired && !r.IsSatisfied).Select(r => Loc.T("{0} required · {1}", r.Title, r.Description)));
            var refusal = missing ? LocalDictationSession.ModelDownloadRefusal() : null;
            row.CanDownload = available && missing && !running && provider is not null && required.Length == 0 && refusal is null;
            row.CanUse = available && !missing && provider is not null && !selected && (model.SupportsDownload || provider.Ready);
            // A selected or loaded model is unloaded before its files are removed.
            row.CanRemove = available && model.SupportsRemoval && model.Downloaded && provider is not null && model.RemovalBlockedReason is null;
            var note = loading ? Loc.T("Loading model into memory…") : active && state.Message is not null ? state.Message
                : provider is null ? Loc.T("Provider unavailable. Refresh after enabling the plugin.")
                : refusal ?? (!model.SupportsDownload && !provider.Ready ? Loc.T("Complete provider configuration before selecting a model.") : null);
            row.View.Show(new()
            {
                Detail = string.Join(" · ", new[] { model.SizeDescription, info is null || sameLanguages && info.LanguageCount > 1 ? null : ModelTexts.LanguageCount(info.LanguageCount, info.LanguageCodes) }.Where(text => !string.IsNullOrWhiteSpace(text))),
                Note = string.Join("\n", new[] { note, required, model.SupportsRemoval && model.Downloaded ? model.RemovalBlockedReason : null }.Where(text => !string.IsNullOrEmpty(text))),
                Action = running || loading || selected ? null : missing ? Loc.T("Download") : Loc.T("Use"),
                ActionName = missing ? Loc.T("Download {0}", model.DisplayName) : Loc.T("Use {0}", model.DisplayName),
                Enabled = row.CanDownload || row.CanUse, Tip = refusal,
                Used = selected && !loading ? Loc.T("In use") : null,
                Cancel = !running ? null : state.IsRemoval ? Loc.T("Cancel removal") : Loc.T("Cancel download"), CancelEnabled = !_canceling && !state.IsClosing,
                Busy = running || loading, Progress = loading ? null : state.Progress,
                Recommended = info?.IsRecommended == true && missing,
                HasMenu = model.SupportsRemoval && model.Downloaded
            });
        }
        ShowLists();
        ShowCloud(available);
    }

    // Which model of a service is chosen, and whether it is the one that dictates.
    private void ShowCloud(bool available)
    {
        _cloudPanel.Visibility = _cloudMode ? Visibility.Visible : Visibility.Collapsed;
        if (!_cloudMode) return;
        var row = _cloudModel.SelectedItem is PortableDownloadableModel chosen ? _items.GetValueOrDefault((chosen.SelectionId, chosen.ModelId)) : null;
        var selectionId = row?.Model.SelectionId ?? _items.Values.FirstOrDefault()?.Model.SelectionId;
        var ready = _session.PluginRuntime.TranscriptionProviders.FirstOrDefault(p => p.SelectionId == selectionId)?.Ready == true;
        _cloudModel.IsEnabled = available && ready;
        var used = row is not null && _session.IsRegistryModelSelected(row.Model);
        _cloudUse.IsEnabled = row?.CanUse == true;
        _cloudUse.Visibility = ready && row is not null && !used ? Visibility.Visible : Visibility.Collapsed;
        _cloudStatus.Text = !ready ? Loc.T("An API key is required for transcription.") : used ? "" : row is null ? Loc.T("Choose a transcription model.")
            : _session.IsReady && _session.DictationProviders.FirstOrDefault(provider => provider.Id == _session.ActiveProviderId) is { } other && other.PluginId != _pluginId
                ? Loc.T("Dictation uses {0} now.", PluginTexts.Name(other.PluginId, other.Name)) : "";
        _cloudStatus.Visibility = _cloudStatus.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_hasModelSetting && _cloudStatus.Visibility == Visibility.Collapsed && _cloudUse.Visibility == Visibility.Collapsed) _cloudPanel.Visibility = Visibility.Collapsed;
    }

    private sealed class CredentialRow
    {
        internal readonly StackPanel Panel = new() { Spacing = 6 };
        internal readonly PasswordBox Input = new();
        internal readonly HandCursorButton Save = Button(Loc.T("Save token"));
        internal readonly HandCursorButton Clear = Button(Loc.T("Remove saved token"));
        internal CredentialRow(string title)
        {
            AutomationProperties.SetName(Input, title);
            Panel.Children.Add(Label(title)); Panel.Children.Add(Input); Panel.Children.Add(Save); Panel.Children.Add(Clear);
        }
    }

    private sealed class Row(PortableDownloadableModel model)
    {
        internal PortableDownloadableModel Model = model;
        internal readonly PluginModelRow View = new(model.DisplayName);
        internal readonly Dictionary<string, CredentialRow> Credentials = [];
        internal bool CanDownload, CanUse, CanRemove;
    }
    private static TextBlock Label(string text, double size = 13) => new() { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = size };
    private static HandCursorButton Button(string text) => new() { Content = text,
        Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
}
