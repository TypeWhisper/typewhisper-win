using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using TypeWhisper.Presentation;
using global::Windows.System;

namespace TypeWhisper.WinUI;

// Settings derive only from portable capabilities; no provider IDs or custom settings schemas.
internal sealed class LivePortablePluginSettings : UserControl
{
    internal event Action<bool>? ProfileLayoutChanged;
    internal Task<bool> CanLeaveAsync() => _textSettings.Content is LivePluginTextSettings editor
        ? editor.CanLeaveAsync() : Task.FromResult(true);
    private readonly LocalDictationSession _session;
    private readonly string _id;
    private readonly bool _showEnableAction;
    // A module's engine that brings its settings offers its models there; the host adds no second list or editor.
    private readonly bool _engineSettingsOnly;
    private readonly TextBlock _status = Label("");
    private readonly PasswordBox _key = new() { PlaceholderText = Loc.T("Enter an API key") };
    private readonly StackPanel _credentials = new() { Spacing = 8 };
    private readonly StackPanel _connectionActions = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly LivePortableModelSettings _models;
    private readonly ContentControl _textSettings = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
    private readonly HandCursorButton _enable;
    private readonly HandCursorButton _save;
    private readonly HandCursorButton _remove;
    private readonly HandCursorButton _check;
    private bool _working;
    private string? _message;
    private string? _connectionIdentity;
    private string? _connectionTitle;
    private readonly ContentControl _keyLabel = new();

    private void OnConnectionChanged(string? identity, string? title)
    {
        _connectionTitle = title;
        _keyLabel.Content = SettingsHelp.Label(Loc.T("API key"),
            Loc.T("Saved together with these settings in encrypted Windows user storage. Leave empty to keep the saved key."));
        _save.Visibility = Visibility.Collapsed;
        _check.Visibility = title is null ? Visibility.Visible : Visibility.Collapsed;
        if (_connectionIdentity == identity) return;
        _connectionIdentity = identity;
        _key.Password = "";
        _message = null;
        _status.Text = ""; _status.Visibility = Visibility.Collapsed;
    }

    private async Task<bool> CanLeaveConnectionAsync()
    {
        if (string.IsNullOrEmpty(_key.Password)) return true;
        if (!await Dialogs.ConfirmAsync(this, Loc.T("Unsaved API key"),
            Loc.T("The key entered for “{0}” has not been saved. Use Save profile before switching, or discard the entered key.", _connectionTitle),
            Loc.T("Discard entered key"), destructive: true, closeText: Loc.T("Keep editing"))) return false;
        _key.Password = "";
        return true;
    }

    /// <param name="engineSettings">
    /// The settings of a module's engine, which then make up the page with its status: they offer the engine's models,
    /// so the host's model list and settings editor stay away. Null shows the plugin's settings.
    /// </param>
    internal LivePortablePluginSettings(LocalDictationSession session, string id, bool showEnableAction = true, UIElement? engineSettings = null)
    {
        _session = session; _id = id;
        _showEnableAction = showEnableAction;
        _engineSettingsOnly = engineSettings is not null;
        _models = new(session, id);
        var content = new Grid { RowSpacing = 6 };
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = GridLength.Auto });
        content.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        content.Children.Add(_status);
        AutomationProperties.SetLiveSetting(_status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _enable = Button(Loc.T("Enable plugin"), () => session.SetRegistryPluginEnabledAsync(id, true));
        Grid.SetRow(_enable, 1); Grid.SetRow(_textSettings, 3);
        content.Children.Add(_enable);
        if (engineSettings is not null)
        {
            var engine = new ContentControl { Content = engineSettings, HorizontalContentAlignment = HorizontalAlignment.Stretch };
            Grid.SetRow(engine, 2);
            content.Children.Add(engine);
        }
        _keyLabel.Content = SettingsHelp.Label(Loc.T("API key"), Loc.T("The plugin stores the key through encrypted Windows user storage. An empty field keeps the saved key."), 14);
        _credentials.Children.Add(_keyLabel);
        AutomationProperties.SetName(_key, Loc.T("Plugin API key"));
        var getKey = ApiKeyPages.For(id) is { } page ? GetKeyButton(page) : null;
        _credentials.Children.Add(getKey is null ? _key : KeyRow(getKey));
        _save = Button(Loc.T("Save key"), async () =>
        {
            var error = await session.SaveRegistryKeyAsync(id, _key.Password);
            if (error is null && IsLoaded) _key.Password = "";
            return error;
        }, Loc.T("API key saved. Check connection to verify it."));
        _remove = Button(Loc.T("Remove saved key"), () => session.SaveRegistryKeyAsync(id, ""), Loc.T("API key removed."));
        _check = Button(Loc.T("Check connection"), () => session.ValidateRegistryKeyAsync(id), Loc.T("Connection verified. No audio was uploaded."));
        _connectionActions.Children.Add(_save); _connectionActions.Children.Add(_remove); _connectionActions.Children.Add(_check);
        _credentials.SizeChanged += (_, e) => _connectionActions.Orientation = e.NewSize.Width < 460 ? Orientation.Vertical : Orientation.Horizontal;
        _credentials.Children.Add(_connectionActions); content.Children.Add(_textSettings);
        Content = content;
        _key.PasswordChanged += (_, _) =>
        {
            UpdateButtons();
            if (_textSettings.Content is LivePluginTextSettings settings) settings.NotifyProfileKeyChanged();
        };
        _models.ConfigurationChanged += () =>
        {
            if (_textSettings.Content is LivePluginTextSettings settings) settings.RequestRefresh();
        };
        ViewSubscriptions.Attach(this, () => { session.Changed += OnChanged; Refresh(); },
            () => { session.Changed -= OnChanged; _key.Password = ""; });
        Refresh();
    }
    private void OnChanged() => DispatcherQueue.TryEnqueue(() => { if (IsLoaded) Refresh(); });
    private void Refresh()
    {
        var state = _session.PluginRuntime.Snapshot().FirstOrDefault(item => item.PluginId == _id);
        // A module's engine that cannot transcribe now names its reason while it is on.
        _status.Text = _message ?? state?.Error ?? (state?.Enabled == true ? _session.ModuleEngine(_id)?.UnavailableReason ?? ""
            : Loc.T("Enable this plugin to configure its providers."));
        _status.Visibility = string.IsNullOrEmpty(_status.Text) ? Visibility.Collapsed : Visibility.Visible;
        _enable.Visibility = _showEnableAction && state?.Enabled != true ? Visibility.Visible : Visibility.Collapsed;
        _key.PlaceholderText = state?.ApiKeyConfigured == true ? Loc.T("Key saved - enter a replacement") : Loc.T("Enter an API key");
        _remove.Visibility = state?.ApiKeyConfigured == true ? Visibility.Visible : Visibility.Collapsed;
        _credentials.Visibility = state?.HasApiKeySettings == true ? Visibility.Visible : Visibility.Collapsed;
        if (state?.Enabled == true && !_engineSettingsOnly)
        {
            if (_textSettings.Content is not LivePluginTextSettings)
            {
                if (_textSettings.Content is StackPanel old) old.Children.Clear();
                var editor = new LivePluginTextSettings(_session, _id, _credentials, _models, OnConnectionChanged, CanLeaveConnectionAsync,
                    () => string.IsNullOrWhiteSpace(_key.Password) ? null : _key.Password, () => _key.Password = "", _connectionActions);
                editor.ProfileLayoutChanged += profile => ProfileLayoutChanged?.Invoke(profile);
                _textSettings.Content = editor;
            }
        }
        else if (_textSettings.Content is not StackPanel)
        {
            if (_textSettings.Content is LivePluginTextSettings old) old.DetachHostControls();
            var fallback = new StackPanel { Spacing = 14 };
            // The models section is hidden until the plugin runs; loaded here, it would read the models and keep the error.
            fallback.Children.Add(_credentials);
            _textSettings.Content = fallback;
            ProfileLayoutChanged?.Invoke(false);
        }
        _models.Visibility = state?.Enabled == true && (_models.HasLocalTtsModels || _session.PluginRuntime.TranscriptionProviders.Any(provider => provider.PluginId == _id) ||
            _session.PluginRuntime.DiarizationProviders.Any(provider => provider.PluginId == _id) ||
            _session.LlmProviders.Any(provider => provider.PluginId == _id) ||
            _session.ActiveRegistryModelDownload?.PluginId == _id) ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }
    private void UpdateButtons()
    {
        var available = !_working && _session.CanChangeProvider;
        _enable.IsEnabled = _key.IsEnabled = _remove.IsEnabled = available;
        _check.IsEnabled = available && string.IsNullOrWhiteSpace(_key.Password);
        _save.IsEnabled = available && !string.IsNullOrWhiteSpace(_key.Password);
        _textSettings.IsEnabled = !_working;
    }
    private HandCursorButton Button(string text, Func<Task<string?>> action, string? success = null)
    {
        var button = new HandCursorButton { Content = text, HorizontalAlignment = HorizontalAlignment.Left,
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        button.Click += async (_, _) =>
        {
            if (_working || !IsLoaded) return;
            _working = true; UpdateButtons();
            var context = _connectionTitle;
            try { var error = await action(); if (IsLoaded) _message = (context is null ? "" : "“" + context + "”: ") + (error ?? success ?? Loc.T("Saved.")); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { if (IsLoaded) _message = Loc.T("The plugin operation could not finish. Check its configuration and try again."); }
            finally
            {
                _working = false;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!IsLoaded) return;
                    Refresh(); _models.RequestRefresh();
                    if (_textSettings.Content is LivePluginTextSettings textSettings) textSettings.RequestRefresh();
                });
            }
        };
        return button;
    }
    // Stays available with a stored key, so the key is easy to replace.
    private HandCursorButton GetKeyButton(Uri page)
    {
        var button = new HandCursorButton { Content = Loc.T("Get API key"), VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        var help = Loc.T("Opens the API key page of this provider in your browser.");
        AutomationProperties.SetName(button, Loc.T("Get API key"));
        AutomationProperties.SetHelpText(button, help);
        ToolTipService.SetToolTip(button, help);
        button.Click += async (_, _) =>
        {
            bool opened;
            try { opened = await Launcher.LaunchUriAsync(page); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { opened = false; }
            if (!IsLoaded) return;
            _message = opened ? null : Loc.T("The browser could not be opened.");
            Refresh();
        };
        return button;
    }
    private Grid KeyRow(HandCursorButton getKey)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.RowDefinitions.Add(new() { Height = GridLength.Auto });
        row.Children.Add(_key);
        row.Children.Add(getKey);
        Grid.SetColumn(getKey, 1);
        // A narrow page keeps the full width for the key and puts the button below it.
        row.SizeChanged += (_, e) =>
        {
            var narrow = e.NewSize.Width < 460;
            Grid.SetColumnSpan(_key, narrow ? 2 : 1);
            Grid.SetRow(getKey, narrow ? 1 : 0);
            Grid.SetColumn(getKey, narrow ? 0 : 1);
            getKey.Margin = new Thickness(0, narrow ? 8 : 0, 0, 0);
        };
        return row;
    }
    private static TextBlock Label(string text, double size = 12) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
}
