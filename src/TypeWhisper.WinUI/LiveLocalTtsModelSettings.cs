using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal sealed class LiveLocalTtsModelSettings : UserControl
{
    private readonly LocalDictationSession _session;
    private readonly string _pluginId;
    private readonly StackPanel _licenses = new() { Spacing = 8 };
    private readonly List<PasswordBox> _credentials = [];
    private readonly TextBlock _title = new() { FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
    private readonly TextBlock _description = Note("");
    private readonly TextBlock _state = Note("");
    private readonly TextBlock _message = Note("");
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
    private readonly StackPanel _actions = new() { Spacing = 8 };
    private readonly HandCursorButton _download = Button(Loc.T("Download & Load"));
    private readonly HandCursorButton _unload = Button(Loc.T("Unload model"));
    private readonly HandCursorButton _cancel = Button(Loc.T("Cancel download"));
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _operation;
    private bool _busy;
    private bool _downloaded;
    private bool _loaded;
    private bool _accepted;
    private readonly HoldNote _hold;

    internal LiveLocalTtsModelSettings(LocalDictationSession session, string pluginId)
    {
        _session = session; _pluginId = pluginId;
        Visibility = Visibility.Collapsed;
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(_title); content.Children.Add(_description); content.Children.Add(_licenses);
        content.Children.Add(_state); content.Children.Add(_progress);
        _actions.Children.Add(_download); _actions.Children.Add(_unload);
        _hold = new(session, UpdateButtons);
        content.Children.Add(_actions); content.Children.Add(_hold); content.Children.Add(_cancel); content.Children.Add(_message);
        Content = new Border { Child = content, Padding = new(18), CornerRadius = new(12), BorderThickness = new(1),
            BorderBrush = (Brush)Application.Current.Resources["HairlineBrush"],
            Background = (Brush)Application.Current.Resources["SurfaceBrush"] };
        SizeChanged += (_, e) => _actions.Orientation = e.NewSize.Width < 440 ? Orientation.Vertical : Orientation.Horizontal;
        AutomationProperties.SetLiveSetting(_state, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_progress, Loc.T("Speech model download progress"));
        _download.Click += async (_, _) => await RunAsync(async (model, ct) =>
        {
            var operation = _operation;
            var progress = new CallbackProgress(value => DispatcherQueue.Enqueue(() =>
            {
                if (!IsLoaded || !ReferenceEquals(_operation, operation) || operation?.IsCancellationRequested != false) return;
                var percent = Math.Clamp(double.IsFinite(value) ? value * 100 : 0, 0, 100);
                _progress.Value = percent;
                _state.Text = percent >= 100 ? Loc.T("Download complete · Loading model…") : Loc.T("Downloading · {0:0}%", percent);
            }));
            // Rechecked under the lease: a download the policy refuses since the click never starts; a model on
            // disk still loads.
            if (!_downloaded && LocalDictationSession.ModelDownloadRefusal() is { } refusedNow) throw new TypeWhisper.Core.Models.ManagedPolicyDeniedException("model-download", refusedNow);
            await model.DownloadAndLoadModelAsync(progress, ct);
        }, download: true);
        _unload.Click += async (_, _) => await RunAsync((model, ct) => model.UnloadModelAsync(ct));
        _cancel.Click += (_, _) => { _operation?.Cancel(); _cancel.IsEnabled = false; _state.Text = Loc.T("Cancelling…"); };
        ViewSubscriptions.Attach(this, () =>
        {
            _lifetime = new();
            session.Changed += UpdateButtons;
        }, () =>
        {
            session.Changed -= UpdateButtons;
            _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime = null;
            foreach (var credential in _credentials) credential.Password = "";
        });
        Loaded += async (_, _) => await ReadAsync();
        UpdateButtons();
    }

    private async Task ReadAsync()
    {
        if (_lifetime is not { } lifetime || _busy) return;
        try
        {
            var state = await _session.PluginRuntime.UseConfigurationAsync(_pluginId, (plugin, _) =>
                Task.FromResult(plugin is ILocalTtsModelManagement model
                    ? (model.LocalModel, model.IsModelDownloaded, model.IsModelLoaded, model.ModelDownloadRequirements.ToArray())
                    : ((PluginModelInfo?)null, false, false, Array.Empty<PluginModelDownloadRequirement>())), lifetime.Token);
            if (!IsLoaded || !ReferenceEquals(_lifetime, lifetime)) return;
            if (state.Item1 is not { } info) { Visibility = Visibility.Collapsed; return; }
            Visibility = Visibility.Visible;
            _downloaded = state.Item2; _loaded = state.Item3;
            _accepted = state.Item4.Where(r => r.IsRequired).All(r => r.IsSatisfied);
            _title.Text = info.DisplayName;
            _description.Text = Loc.T("Local speech output · {0}\n{1} languages · Audio is generated on this device.", info.SizeDescription, info.LanguageCount);
            _licenses.Children.Clear(); _credentials.Clear();
            foreach (var requirement in state.Item4.Where(r => r.Kind == PluginModelDownloadRequirementKind.License))
            {
                _licenses.Children.Add(Note(requirement.Description));
                if (requirement.MoreInfoUri is { Scheme: "https" } uri)
                    _licenses.Children.Add(new HyperlinkButton { Content = Loc.T("Read model license"), NavigateUri = uri,
                        HorizontalAlignment = HorizontalAlignment.Left, Padding = new(0) });
                var check = new CheckBox { Content = new TextBlock { Text = Loc.T("I have read and accept the model license terms"), TextWrapping = TextWrapping.Wrap },
                    IsChecked = requirement.IsSatisfied, HorizontalAlignment = HorizontalAlignment.Stretch };
                AutomationProperties.SetName(check, Loc.T("Accept {0} model license", info.DisplayName));
                check.Click += async (_, _) =>
                {
                    var accepted = check.IsChecked == true;
                    await RunAsync((model, ct) => model.SetModelDownloadLicenseAcceptanceAsync(info.Id, requirement.Id, accepted, ct));
                };
                _licenses.Children.Add(check);
            }
            foreach (var requirement in state.Item4.Where(r => r.Kind == PluginModelDownloadRequirementKind.Credential))
            {
                _licenses.Children.Add(Note(ModelDownloadRequirementTitle.For(requirement.Title, requirement.IsRequired)));
                _licenses.Children.Add(Note(requirement.Description));
                var credential = new PasswordBox { PlaceholderText = requirement.IsSatisfied ? Loc.T("Token saved securely") : Loc.T("Hugging Face token") };
                AutomationProperties.SetName(credential, requirement.Title);
                var save = Button(Loc.T("Save token"));
                var clear = Button(Loc.T("Remove saved token"));
                clear.Visibility = requirement.IsSatisfied ? Visibility.Visible : Visibility.Collapsed;
                save.Click += async (_, _) =>
                {
                    var value = credential.Password;
                    var saved = false;
                    await RunAsync(async (model, ct) =>
                    {
                        var result = await model.SaveModelDownloadCredentialAsync(info.Id, requirement.Id, value, ct);
                        if (!result.Succeeded) throw new CredentialValidationException(result.Message ?? Loc.T("The token could not be saved."));
                        saved = true;
                    });
                    if (saved) credential.Password = "";
                };
                clear.Click += async (_, _) => await RunAsync((model, ct) => model.ClearModelDownloadCredentialAsync(info.Id, requirement.Id, ct));
                _credentials.Add(credential);
                _licenses.Children.Add(ApiKeyPages.ForToken(_pluginId, requirement.Id) is not { } page ? credential
                    : KeyPageRow.ForToken(credential, page, opened => _message.Text = opened ? "" : Loc.T("The browser could not be opened.")));
                _licenses.Children.Add(save); _licenses.Children.Add(clear);
            }
            _progress.Visibility = _downloaded ? Visibility.Visible : Visibility.Collapsed;
            _progress.Value = _downloaded ? 100 : 0;
            _state.Text = _loaded ? Loc.T("Ready · Model loaded") : _downloaded ? Loc.T("Downloaded · 100%") : Loc.T("Download required");
            UpdateButtons();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (IsLoaded) { Visibility = Visibility.Visible; _message.Text = Loc.T("Model status could not be read. Reopen this page to retry."); UpdateButtons(); } }
    }

    private async Task RunAsync(Func<ILocalTtsModelManagement, CancellationToken, Task> action, bool download = false)
    {
        if (_busy || !_session.CanStartPluginSettingsAction || _lifetime is not { } lifetime) { UpdateButtons(); return; }
        // A download the policy refuses never starts; a model that is already on disk still loads.
        if (download && !_downloaded && LocalDictationSession.ModelDownloadRefusal() is { } refused) { _message.Text = refused; UpdateButtons(); return; }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _operation = operation; _busy = true; _message.Text = "";
        var refresh = true;
        if (download)
        {
            _progress.Visibility = Visibility.Visible;
            _progress.Value = _downloaded ? 100 : 0;
            _state.Text = _downloaded ? Loc.T("Loading model…") : Loc.T("Downloading · 0%");
        }
        _cancel.Content = download ? Loc.T("Cancel download / loading") : Loc.T("Cancel");
        void CancelForRecording() => operation.Cancel();
        _session.RecordingStarting += CancelForRecording;
        // A download also stops when the policy turns downloads off; a model on disk loads regardless.
        if (download && !_downloaded) _session.ModelDownloadsRefused += CancelForRecording;
        UpdateButtons();
        try
        {
            await _session.PluginRuntime.UseConfigurationAsync(_pluginId, async (plugin, ct) =>
            {
                if (plugin is not ILocalTtsModelManagement model) throw new NotSupportedException();
                await action(model, ct); return true;
            }, operation.Token, preserveCompletedResult: true);
        }
        catch (CredentialValidationException error)
        { refresh = false; if (IsLoaded && ReferenceEquals(_lifetime, lifetime)) _message.Text = error.Message; }
        catch (TypeWhisper.Core.Models.ManagedPolicyDeniedException error)
        { if (IsLoaded && ReferenceEquals(_lifetime, lifetime)) _message.Text = error.Message; }
        catch (OperationCanceledException)
        { if (IsLoaded && ReferenceEquals(_lifetime, lifetime)) _message.Text = Loc.T("Operation cancelled. Downloaded files are kept for the next attempt."); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (IsLoaded && ReferenceEquals(_lifetime, lifetime)) _message.Text = (download ? ModelDownloadFailure.Describe(ex) : null)
                ?? Loc.T("The model operation failed. Check the connection and available disk space, then retry."); }
        finally
        {
            _session.RecordingStarting -= CancelForRecording;
            _session.ModelDownloadsRefused -= CancelForRecording;
            _operation = null; _busy = false;
            if (IsLoaded)
            { if (refresh || !ReferenceEquals(_lifetime, lifetime)) await ReadAsync(); else UpdateButtons(); }
        }
    }

    private void UpdateButtons()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.Enqueue(UpdateButtons); return; }
        var available = !_busy && _session.CanStartPluginSettingsAction;
        foreach (var control in _licenses.Children.OfType<Control>().Concat(_credentials)) control.IsEnabled = available;
        _download.Content = _downloaded ? Loc.T("Load model") : Loc.T("Download & Load");
        var downloadRefusal = _downloaded ? null : LocalDictationSession.ModelDownloadRefusal();
        _download.IsEnabled = available && _accepted && !_loaded && downloadRefusal is null;
        ToolTipService.SetToolTip(_download, downloadRefusal);
        _download.Visibility = _loaded ? Visibility.Collapsed : Visibility.Visible;
        _unload.IsEnabled = available && _loaded;
        _unload.Visibility = _loaded ? Visibility.Visible : Visibility.Collapsed;
        _cancel.Visibility = _busy ? Visibility.Visible : Visibility.Collapsed;
        _cancel.IsEnabled = _busy && _operation?.IsCancellationRequested == false;
        _hold.Applies = !_busy;
    }

    private sealed class CredentialValidationException(string message) : Exception(message);

    private sealed class CallbackProgress(Action<double> report) : IProgress<double>
    { public void Report(double value) => report(value); }

    private static TextBlock Note(string text) => new() { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private static HandCursorButton Button(string text) => new() { Content = text, HorizontalAlignment = HorizontalAlignment.Left,
        Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
}
