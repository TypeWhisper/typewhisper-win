using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.WinUI;

// Local text models deliberately do not enter the dictation-provider registry.
internal sealed class LiveLocalLlmModelSettings : UserControl
{
    private readonly LocalDictationSession _session;
    private readonly string _pluginId;
    private readonly StackPanel _content = new() { Spacing = 12 };
    private readonly TextBlock _status = Label("", true);
    private readonly List<Row> _rows = [];
    private readonly PluginModelLists _lists = new() { Help = Loc.T("A model loads right after its download, so you can choose it in a workflow or as the default text model. Your text stays on this PC. A model that is not in use leaves the memory as set under Memory and reading aloud, and loads again when needed.") };
    private readonly ProgressBar _downloadProgress = new() { Minimum = 0, Maximum = 100, Height = 6 };
    private readonly HandCursorButton _cancelDownload = Button(Loc.T("Cancel download"));
    private readonly HandCursorButton _cancelLoad = Button(Loc.T("Cancel"));
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _operation;
    private bool _busy;
    private bool _refreshPending;
    // The page shows a load without its model rows; the next model list replaces that view.
    private bool _showingLoad;
    private readonly HoldNote _hold;

    internal LiveLocalLlmModelSettings(LocalDictationSession session, string pluginId)
    {
        _session = session; _pluginId = pluginId;
        _hold = new(session, HoldButtons);
        Content = new StackPanel { Children = { _content, _hold } };
        _content.Children.Add(_status);
        AutomationProperties.SetLiveSetting(_status, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _cancelDownload.Click += async (_, _) =>
        {
            if (_session.LocalLlmDownloadPluginId == _pluginId)
                await _session.LocalLlmDownload.CancelAndDrainAsync();
        };
        _cancelLoad.Click += (_, _) => { _cancelLoad.IsEnabled = false; _status.Text = Loc.T("Stopping…"); _session.CancelLocalLlmLoad(); };
        ViewSubscriptions.Attach(this, () =>
        {
            _lifetime = new();
            _session.LocalLlmDownload.Changed += DownloadChanged;
            _session.LocalLlmLoadChanged += LoadChanged;
            _session.PluginRuntime.Changed += ModelStateChanged;
            _session.Changed += SessionChanged;
        }, () =>
        {
            _session.LocalLlmDownload.Changed -= DownloadChanged;
            _session.LocalLlmLoadChanged -= LoadChanged;
            _session.PluginRuntime.Changed -= ModelStateChanged;
            _session.Changed -= SessionChanged;
            _lifetime?.Cancel(); _lifetime?.Dispose(); _lifetime = null;
        });
        Loaded += async (_, _) =>
        {
            if (AutomaticLoadStatus() is { } status) _status.Text = status;
            await RefreshAsync();
        };
    }

    private async Task RefreshAsync()
    {
        if (_lifetime is not { } lifetime || _busy) return;
        if (ShowActiveDownload()) return;
        // A running load holds the model list until it ends, so it shows before the wait.
        ShowRunningLoad();
        _busy = true;
        try
        {
            var models = await _session.PluginRuntime.UseConfigurationAsync(_pluginId, (plugin, _) =>
                Task.FromResult((plugin as ILocalLlmModelManagement)?.LocalModels.ToArray() ?? []), lifetime.Token,
                refreshCapabilities: false);
            if (!Current(lifetime)) return;
            if (_showingLoad)
            {
                _showingLoad = false;
                _status.Text = AutomaticLoadStatus() ?? _session.LocalLlmLoad?.Message ?? "";
            }
            var restorable = _session.PluginRuntime.RestorableLocalLlmModel(_pluginId);
            _rows.Clear(); _content.Children.Clear();
            if (models.Length == 0)
            {
                _status.Text = Loc.T("No local text models are currently available. Re-enable the plugin or reopen this page to retry.");
                _content.Children.Add(_status);
                return;
            }
            _content.Children.Add(_lists);
            _content.Children.Add(_status);
            foreach (var model in models)
            {
                var row = new Row(model, !model.Loaded && restorable == model.Model.Id);
                _rows.Add(row);
                row.View.Pressed += async () => await RunAsync(row, model.Downloaded ? "load" : "download");
                row.View.Menu = () =>
                [
                    .. model.Loaded || row.Remembered ? new EntryActionMenu.Action[] { new(Loc.T("Unload model"), async () => await RunAsync(row, "unload"), row.Free) } : [],
                    new(Loc.T("Remove from this PC…"), async () => await RunAsync(row, "remove"), row.Free)
                ];
                row.View.Cancelled += () =>
                {
                    row.Stopping = true; row.Show();
                    if (_operation is { } own) own.Cancel(); else _session.CancelLocalLlmLoad();
                };
            }
            _lists.Show(_rows.Select(row => (row.View, row.Model.Downloaded)));
            HoldButtons();
            ShowRunningLoad();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("Model status could not be read. Reopen these settings to retry."); }
        finally
        {
            _busy = false;
            HoldButtons();
            if (_refreshPending) { _refreshPending = false; ModelStateChanged(); }
        }
    }

    private void SessionChanged()
    {
        if (DispatcherQueue.HasThreadAccess) HoldButtons(); else DispatcherQueue.Enqueue(HoldButtons);
    }

    // Off while the session or the plugins are taken. An operation of this page and a running load turn them off themselves.
    private void HoldButtons()
    {
        var own = _operation is not null || _session.LocalLlmLoad is { Loading: true } || _session.LocalLlmDownload.State.IsBusy && _session.LocalLlmDownloadPluginId == _pluginId;
        _hold.Applies = !own && _rows.Count > 0;
        if (own || _busy) return;
        var free = _session.CanStartPluginSettingsAction;
        foreach (var row in _rows) { row.Free = free; row.Show(); }
    }

    private void ModelStateChanged() => DispatcherQueue.Enqueue(async () =>
    {
        if (!IsLoaded) return;
        if (_busy) { _refreshPending = true; return; }
        await RefreshAsync();
    });

    private void DownloadChanged() => DispatcherQueue.Enqueue(async () =>
    {
        if (!IsLoaded) return;
        if (!ShowActiveDownload())
        {
            if (_session.LocalLlmDownloadPluginId == _pluginId)
                _status.Text = AutomaticLoadStatus() ?? _session.LocalLlmDownload.State.Message ?? "";
            await RefreshAsync();
        }
    });

    private void LoadChanged() => DispatcherQueue.Enqueue(() =>
    {
        if (!IsLoaded) return;
        if (AutomaticLoadStatus() is { } status) _status.Text = status;
        ShowRunningLoad();
        ModelStateChanged();
    });

    // The load that follows a download on this page reports here; the page's own loads report from RunAsync.
    private string? AutomaticLoadStatus() => _session.LocalLlmLoad is { Automatic: true } load && load.PluginId == _pluginId
        ? load.Loading ? Loc.T("Loading {0} into memory…", load.ModelName) : load.Message
        : null;

    // A load that runs elsewhere, after a download or from an LLM picker, shows on its row and holds the other actions.
    // Without that row, for example right after a download, the page shows the load on its own until the model list returns.
    private void ShowRunningLoad()
    {
        if (_operation is not null || _session.LocalLlmLoad is not { Loading: true } load || load.PluginId != _pluginId) return;
        foreach (var item in _rows) { item.Free = false; item.Show(); }
        if (_rows.FirstOrDefault(item => item.Model.Model.Id == load.ModelId) is { } row)
        {
            row.Work = Loc.T("Loading model into memory…"); row.Show();
            return;
        }
        if (_showingLoad) return;
        _showingLoad = true;
        _content.Children.Clear(); _rows.Clear();
        _status.Text = Loc.T("Loading {0} into memory…", load.ModelName);
        _downloadProgress.IsIndeterminate = true;
        _cancelLoad.IsEnabled = true;
        _content.Children.Add(_status); _content.Children.Add(_downloadProgress); _content.Children.Add(_cancelLoad);
    }

    private bool ShowActiveDownload()
    {
        var state = _session.LocalLlmDownload.State;
        if (!state.IsBusy || _session.LocalLlmDownloadPluginId != _pluginId) return false;
        _content.Children.Clear(); _rows.Clear(); _showingLoad = false;
        _status.Text = state.Progress is { } fraction
            ? Loc.T("Downloading {0} · {1:P0}", _session.LocalLlmDownloadModelName, fraction)
            : Loc.T("Downloading {0}…", _session.LocalLlmDownloadModelName);
        _downloadProgress.IsIndeterminate = state.Progress is null;
        _downloadProgress.Value = (state.Progress ?? 0) * 100;
        _content.Children.Add(_status); _content.Children.Add(_downloadProgress); _content.Children.Add(_cancelDownload);
        return true;
    }

    private bool Current(CancellationTokenSource lifetime) => IsLoaded && ReferenceEquals(_lifetime, lifetime) && !lifetime.IsCancellationRequested;

    private async Task RunAsync(Row row, string action)
    {
        if (_busy || _lifetime is not { } lifetime || !_session.CanStartPluginSettingsAction || _session.LocalLlmLoad is { Loading: true }) return;
        if (action == "download")
        {
            try { await _session.DownloadLocalLlmModelAsync(_pluginId, row.Model.Model.Id, row.Model.Model.DisplayName); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { if (Current(lifetime)) _status.Text = Loc.T("Model download could not start: {0}", ex.Message); }
            if (IsLoaded) await RefreshAsync();
            return;
        }
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _operation = operation;
        void CancelForRecording() => operation.Cancel();
        // The session cancels a load itself when a recording starts.
        if (action == "remove") _session.RecordingStarting += CancelForRecording;
        _busy = true;
        foreach (var item in _rows) { item.Free = false; item.Show(); }
        try
        {
            if (action == "remove")
            {
                if (!await Dialogs.ConfirmAsync(this, Loc.T("Remove {0}?", row.Model.Model.DisplayName),
                    Loc.T("The model will be unloaded and its downloaded file removed. You can download it again later."), Loc.T("Remove model"), destructive: true) || !Current(lifetime)) return;
            }
            operation.Token.ThrowIfCancellationRequested();
            row.Work = action switch { "load" => Loc.T("Loading model into memory…"), "unload" => Loc.T("Releasing model memory…"), _ => Loc.T("Removing downloaded file…") };
            row.Show();
            try
            {
                // The runtime remembers a loaded model so it can load again after an idle release or a restart.
                var runtime = _session.PluginRuntime;
                await (action switch
                {
                    "load" => _session.LoadLocalLlmModelAsync(_pluginId, row.Model.Model.Id, row.Model.Model.DisplayName, operation.Token),
                    "unload" => runtime.UnloadLocalLlmModelAsync(_pluginId, row.Model.Model.Id, operation.Token),
                    _ => runtime.RemoveLocalLlmModelAsync(_pluginId, row.Model.Model.Id, operation.Token)
                });
                if (Current(lifetime)) _status.Text = action == "load"
                    ? Loc.T("{0} is loaded. Choose it in a workflow or as the default LLM.", row.Model.Model.DisplayName) : Loc.T("Completed.");
            }
            finally { row.Stopping = true; row.Show(); }
        }
        catch (OperationCanceledException) { if (Current(lifetime)) _status.Text = Loc.T("Model operation cancelled."); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { if (Current(lifetime)) _status.Text = Loc.T("Model operation failed: {0}", ex.Message); }
        finally
        {
            if (action == "remove") _session.RecordingStarting -= CancelForRecording;
            _operation = null;
            _busy = false;
            if (IsLoaded) await RefreshAsync();
        }
    }

    // A remembered model is released from memory but loads again on its next use.
    private sealed class Row(LocalLlmModelState model, bool remembered)
    {
        internal readonly LocalLlmModelState Model = model;
        internal readonly bool Remembered = remembered;
        internal readonly PluginModelRow View = new(model.Model.DisplayName);
        // Whether the session is free for an operation, what runs on the model now, and whether that is being stopped.
        internal bool Free, Stopping;
        internal string? Work;

        internal void Show()
        {
            var loaded = Model.Loaded || Remembered;
            View.Show(new()
            {
                Detail = string.Join(" · ", new[] { Model.Model.SizeDescription, Model.Loaded ? Loc.T("Loaded") : null }.Where(fact => !string.IsNullOrWhiteSpace(fact))),
                Note = Work is not null && Stopping ? Loc.T("Stopping…") : Work ?? (Remembered ? Loc.T("Released while idle. It loads again on its next use.") : null),
                Action = Work is not null || loaded ? null : Model.Downloaded ? Loc.T("Load") : Loc.T("Download"),
                ActionName = Model.Downloaded ? Loc.T("Load {0}", Model.Model.DisplayName) : Loc.T("Download and load {0}", Model.Model.DisplayName),
                Enabled = Free, Tip = Model.Downloaded ? null : Loc.T("Download missing files or verify an existing copy."),
                Cancel = Work is null ? null : Loc.T("Cancel"), CancelEnabled = !Stopping,
                Busy = Work is not null, Recommended = Model.Model.IsRecommended && !Model.Downloaded, HasMenu = Model.Downloaded && Work is null
            });
        }
    }
    private static TextBlock Label(string text, bool muted = false) => new() { Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)Application.Current.Resources[muted ? "MutedBrush" : "TextBrush"] };
    private static HandCursorButton Button(string text) => new() { Content = text, HorizontalAlignment = HorizontalAlignment.Left,
        Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
}
