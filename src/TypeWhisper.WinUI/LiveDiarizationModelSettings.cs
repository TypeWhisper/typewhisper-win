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
    private readonly PluginModelLists _lists = new();
    private PluginModelRow? _row;
    private readonly TextBlock _message = Note("");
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
        _hold = new(session, Update);
        Content = new StackPanel { Spacing = 12, Children = { _lists, _hold, _message } };
        AutomationProperties.SetLiveSetting(_message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _message.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => _message.Visibility = _message.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
        _message.Visibility = Visibility.Collapsed;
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
        // A service that works in the cloud has no model here.
        if (_provider is not { } provider || provider is { IsLocal: false, Model: null }) { Visibility = Visibility.Collapsed; return; }
        Visibility = Visibility.Visible;
        var name = provider.Model?.DisplayName ?? provider.Name;
        if (_row is null)
        {
            _row = new(name);
            _row.Pressed += async () => await DownloadAsync();
            _row.Cancelled += () => { if (_busy) _operation?.Cancel(); else _ = _session.SpeakerModelDownload.CancelAndDrainAsync(); Update(); };
            _row.Menu = () => [new(Loc.T("Remove from this PC…"), async () => await RemoveAsync(), Available)];
        }
        _row.Name(name);
        var installed = provider.ModelsInstalled;
        var downloads = Downloads;
        var refusal = installed ? null : LocalDictationSession.ModelDownloadRefusal();
        var percent = Math.Clamp((_session.SpeakerModelDownload.State.Progress ?? 0) * 100, 0, 100);
        _row.Show(new()
        {
            Detail = string.Join(" · ", new[] { provider.Model?.SizeDescription, installed ? Loc.T("Ready") : null }.Where(text => !string.IsNullOrWhiteSpace(text))),
            Note = _busy ? Loc.T("Removing downloaded files…") : downloads ? _session.SpeakerModelRests ? Loc.T("Paused at {0:0}% · goes on by itself", percent) : Loc.T("Downloading…") : refusal,
            Action = installed || downloads || _busy ? null : Loc.T("Download"), ActionName = Loc.T("Download {0}", name),
            Enabled = Available && refusal is null, Tip = refusal,
            Cancel = _busy ? Loc.T("Cancel removal") : downloads ? Loc.T("Cancel download") : null, CancelEnabled = !_busy || _operation?.IsCancellationRequested == false,
            Busy = _busy || downloads, Progress = downloads ? percent / 100 : null, HasMenu = installed && !_busy
        });
        _lists.Show([(_row, installed)]);
        // Also while the download rests, to say what for.
        _hold.Applies = _busy ? false : !downloads ? refusal is null : _session.SpeakerModelRests;
    }

    private bool Available => !_busy && !Downloads && _session.CanStartPluginSettingsAction && _provider is not null;

    // Also a download that the recordings started.
    private bool Downloads => _session.SpeakerModelDownload.State.IsBusy && _session.SpeakerModel?.ProviderId == _provider?.ProviderId;

    private async Task DownloadAsync()
    {
        if (_busy || Downloads || _provider is not { } provider || _lifetime is not { } lifetime || !_session.CanStartPluginSettingsAction) { Update(); return; }
        if (LocalDictationSession.ModelDownloadRefusal() is { } refused) { _message.Text = refused; return; }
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
        if (_busy || Downloads || _provider is not { } provider || _lifetime is not { } lifetime || !_session.CanStartPluginSettingsAction) { Update(); return; }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _operation = operation; _busy = true; _message.Text = "";
        void Cancel() => operation.Cancel();
        // A recording start stops the operation, so dictation never waits for the runtime it holds.
        _session.RecordingStarting += Cancel;
        Update();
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

    private static TextBlock Note(string text) => new() { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap };
}
