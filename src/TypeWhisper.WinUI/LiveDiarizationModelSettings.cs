using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.PluginHost;

namespace TypeWhisper.WinUI;

// The models of a plugin's diarization provider: download with progress and cancellation, and removal. The session runs
// the download, so it goes on when the page is left and rests during a dictation.
internal sealed class LiveDiarizationModelSettings : UserControl
{
    private readonly LocalDictationSession _session;
    private readonly string _pluginId;
    private readonly TextBlock _title = new() { FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _description = Note("");
    private readonly TextBlock _state = Note("");
    private readonly TextBlock _message = Note("");
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };
    private readonly HandCursorButton _download = Button(Loc.T("Download model"));
    private readonly HandCursorButton _remove = Button(Loc.T("Remove model"));
    private readonly HandCursorButton _cancel = Button(Loc.T("Cancel download"));
    private PortableDiarizationProvider? _provider;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _operation;
    // Whether this page removes the model.
    private bool _busy;
    private readonly HoldNote _hold;

    internal LiveDiarizationModelSettings(LocalDictationSession session, string pluginId)
    {
        _session = session; _pluginId = pluginId;
        Visibility = Visibility.Collapsed;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actions.Children.Add(_download); actions.Children.Add(_remove); actions.Children.Add(_cancel);
        var content = new StackPanel { Spacing = 12 };
        content.Children.Add(_title); content.Children.Add(_description); content.Children.Add(_state);
        _hold = new(session, Update);
        content.Children.Add(_progress); content.Children.Add(actions); content.Children.Add(_hold); content.Children.Add(_message);
        var card = new Border { Child = content, Padding = new(18), CornerRadius = new(12), BorderThickness = new(1) };
        void Theme()
        {
            card.Background = (Brush)Application.Current.Resources["SurfaceBrush"];
            card.BorderBrush = (Brush)Application.Current.Resources["HairlineBrush"];
        }
        card.ActualThemeChanged += (_, _) => Theme(); Theme();
        Content = card;
        SizeChanged += (_, e) => actions.Orientation = e.NewSize.Width < 440 ? Orientation.Vertical : Orientation.Horizontal;
        AutomationProperties.SetLiveSetting(_state, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(_message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _download.Click += async (_, _) => await DownloadAsync();
        _remove.Click += async (_, _) => await RemoveAsync();
        _cancel.Click += (_, _) => { if (_busy) _operation?.Cancel(); else _ = _session.SpeakerModelDownload.CancelAndDrainAsync(); _cancel.IsEnabled = false; };
        ViewSubscriptions.Attach(this, () =>
        {
            _lifetime = new();
            session.Changed += Update; session.SpeakerModelDownload.Changed += Update;
        }, () =>
        {
            session.Changed -= Update; session.SpeakerModelDownload.Changed -= Update;
            _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime = null;
        });
        Loaded += (_, _) => Update();
    }

    // Reads the published snapshot only; it never runs the plugin.
    private void Update()
    {
        if (!DispatcherQueue.HasThreadAccess) { DispatcherQueue.Enqueue(Update); return; }
        if (!IsLoaded) return;
        _provider = _session.PluginRuntime.DiarizationProviders.FirstOrDefault(provider => provider.PluginId == _pluginId);
        if (_provider is not { } provider) { Visibility = Visibility.Collapsed; return; }
        Visibility = Visibility.Visible;
        var model = provider.Model?.DisplayName ?? provider.Name;
        _title.Text = provider.Model?.SizeDescription is { Length: > 0 } size ? model + " · " + size : model;
        _description.Text = provider.IsLocal
            ? Loc.T("Tells who spoke when in a recording. Audio stays on this device.")
            : Loc.T("Tells who spoke when in a recording. Audio is sent to this provider.");
        AutomationProperties.SetName(_progress, Loc.T("{0} download progress", model));
        var downloads = Downloads;
        var percent = Math.Clamp((_session.SpeakerModelDownload.State.Progress ?? 0) * 100, 0, 100);
        _progress.Visibility = downloads ? Visibility.Visible : Visibility.Collapsed;
        _progress.Value = percent;
        if (!_busy)
            _state.Text = !downloads ? provider.ModelsInstalled ? Loc.T("Ready") : Loc.T("Download required")
                : _session.SpeakerModelRests ? Loc.T("Paused at {0:0}% · goes on by itself", percent) : Loc.T("Downloading · {0:0}%", percent);
        UpdateButtons();
    }

    // Also a download that the recordings started.
    private bool Downloads => _session.SpeakerModelDownload.State.IsBusy && _session.SpeakerModel?.ProviderId == _provider?.ProviderId;

    private async Task DownloadAsync()
    {
        if (_busy || Downloads || _provider is not { } provider || _lifetime is not { } lifetime || !_session.CanStartPluginSettingsAction) { UpdateButtons(); return; }
        if (LocalDictationSession.ModelDownloadRefusal() is { } refused) { _message.Text = refused; UpdateButtons(); return; }
        _message.Text = "";
        string? message = null;
        try { await _session.PrepareSpeakerModelAsync(provider.ProviderId, null, CancellationToken.None); }
        // These messages can be shown.
        catch (Exception ex) when (ex is TypeWhisper.Core.Models.ManagedPolicyDeniedException or InvalidOperationException) { message = ex.Message; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure(AppDiagnostics.PluginStage("plugin.diarization.models-failed", _pluginId), ex);
            message = Loc.T("The model operation failed. Check the connection and available disk space, then retry.");
        }
        if (!IsLoaded || !ReferenceEquals(_lifetime, lifetime)) return;
        _message.Text = message ?? "";
        Update();
    }

    private async Task RemoveAsync()
    {
        if (_busy || Downloads || _provider is not { } provider || _lifetime is not { } lifetime || !_session.CanStartPluginSettingsAction) { UpdateButtons(); return; }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _operation = operation; _busy = true; _message.Text = "";
        _state.Text = Loc.T("Removing downloaded files…");
        void Cancel() => operation.Cancel();
        // A recording start stops the operation, so dictation never waits for the runtime it holds.
        _session.RecordingStarting += Cancel;
        UpdateButtons();
        try { await _session.PluginRuntime.DeleteDiarizationModelsAsync(provider.ProviderId, operation.Token); }
        catch (OperationCanceledException)
        { if (IsLoaded && ReferenceEquals(_lifetime, lifetime)) _message.Text = Loc.T("Model operation cancelled."); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppDiagnostics.WriteFailure(AppDiagnostics.PluginStage("plugin.diarization.models-failed", _pluginId), ex);
            if (IsLoaded && ReferenceEquals(_lifetime, lifetime)) _message.Text = Loc.T("The model operation failed. Check the connection and available disk space, then retry.");
        }
        finally
        {
            _session.RecordingStarting -= Cancel;
            _operation = null; _busy = false;
            // The runtime publishes the new model state with its next refresh, which raises Changed.
            Update();
        }
    }

    private void UpdateButtons()
    {
        var installed = _provider?.ModelsInstalled == true;
        var working = _busy || Downloads;
        var available = !working && _session.CanStartPluginSettingsAction && _provider is not null;
        var downloadRefusal = installed ? null : LocalDictationSession.ModelDownloadRefusal();
        _download.Visibility = installed || Downloads ? Visibility.Collapsed : Visibility.Visible;
        _download.IsEnabled = available && downloadRefusal is null;
        ToolTipService.SetToolTip(_download, downloadRefusal);
        _remove.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
        _remove.IsEnabled = available;
        _cancel.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        _cancel.Content = _busy ? Loc.T("Cancel removal") : Loc.T("Cancel download");
        _cancel.IsEnabled = _busy ? _operation?.IsCancellationRequested == false : working;
        // Also while the download rests, to say what for.
        _hold.Applies = _busy ? false : !Downloads ? downloadRefusal is null : _session.SpeakerModelRests;
    }

    private static TextBlock Note(string text) => new() { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private static HandCursorButton Button(string text) => new() { Content = text, HorizontalAlignment = HorizontalAlignment.Left,
        Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
}
