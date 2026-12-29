using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.WinUI;

internal sealed class LiveModelsView : UserControl
{
    private readonly LocalDictationSession _session;
    private readonly StackPanel _panel = new() { Spacing = 12, Margin = new Thickness(0, 0, 14, 12) };
    private readonly PluginModelLists _lists = new();
    private readonly TextBlock _vocabulary = Copy("", 12, true);
    private readonly HandCursorButton _setupAction = Button(Loc.T("Retry setup"), Loc.T("Retry dictionary boosting setup"));
    private readonly TextBlock _feedback = Copy("", 12, true);
    private readonly SettingsCard _device = new();
    private readonly SettingsRow _deviceRow = new();
    private readonly ChoicePicker _devicePicker = new();
    private TranscriptionAccelerationPreference? _deviceGpu;
    private readonly List<ModelRow> _rows = [];
    private string? _message;
    private bool _confirmingRemoval;
    private sealed record ModelRow(PluginModelInfo Model, PluginModelRow View);

    internal LiveModelsView(LocalDictationSession session)
    {
        _session = session;
        Tag = "SelectedModelId";
        _panel.Children.Add(_lists);
        _devicePicker.Configure(Loc.T("Processing device"), "chip", Loc.T("Processing device"));
        _devicePicker.SelectionChanged += async id =>
        {
            _message = null;
            _message = await _session.SetLocalAccelerationAsync(Enum.Parse<TranscriptionAccelerationPreference>(id));
            if (IsLoaded) Update();
        };
        _deviceRow.Set(Loc.T("Processing device"), "", "", _devicePicker);
        _device.Children.Add(_deviceRow);
        _panel.Children.Add(_device);
        _panel.Children.Add(_vocabulary);
        _setupAction.HorizontalAlignment = HorizontalAlignment.Left;
        _setupAction.Click += async (_, _) =>
        {
            if (_session.CtcVocabulary.Busy) _session.CtcVocabulary.RequestCancelActivation();
            else _message = await _session.SetLocalPluginEnabledAsync(true);
            if (IsLoaded) Update();
        };
        _panel.Children.Add(_setupAction);
        AutomationProperties.SetLiveSetting(_feedback, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        _panel.Children.Add(_feedback);
        Content = _panel;
        ViewSubscriptions.Attach(this, () => { _session.Models.Changed += Refresh; _session.CtcVocabulary.Changed += Refresh; _session.Changed += Refresh; _session.ActionsAvailable += Refresh; Update(); },
            () => { _session.Models.Changed -= Refresh; _session.CtcVocabulary.Changed -= Refresh; _session.Changed -= Refresh; _session.ActionsAvailable -= Refresh; });
        Update();
    }

    private void Refresh() => DispatcherQueue.Enqueue(() => { if (IsLoaded) Update(); });
    private void Update()
    {
        var models = _session.Models;
        var states = models.Models;
        if (!_rows.Select(r => r.Model.Id).SequenceEqual(states.Select(s => s.Model.Id)))
        {
            _rows.Clear();
            foreach (var item in states) _rows.Add(CreateRow(item.Model));
        }
        _vocabulary.Text = _session.CtcVocabulary.Error ?? (_session.CtcVocabulary.Busy
            ? _session.CtcVocabulary.Status ?? Loc.T("Preparing dictionary boosting…") : _session.CtcVocabulary.Enabled
                ? Loc.T("Parakeet also listens for the words in your dictionary.")
                : Loc.T("Dictionary boosting follows this plugin’s enablement."));
        // Where the organization refuses downloads, trying again could not fetch the files either; the text above says so.
        _setupAction.Visibility = models.Enabled && (_session.CtcVocabulary.Busy
            || !_session.CtcVocabulary.Enabled && LocalDictationSession.ModelDownloadRefusal() is null)
            ? Visibility.Visible : Visibility.Collapsed;
        _setupAction.Content = _session.CtcVocabulary.Busy ? Loc.T("Cancel setup") : Loc.T("Retry setup");
        AutomationProperties.SetName(_setupAction, _session.CtcVocabulary.Busy ? Loc.T("Cancel dictionary boosting setup") : Loc.T("Retry dictionary boosting setup"));
        _setupAction.IsEnabled = _session.CtcVocabulary.Busy || (_session.CanChangeProvider && !models.Busy);
        // The row says that its model is ready, and only when it is the one in use.
        _feedback.Text = _message ?? models.Error ?? (models.Feedback == Loc.T("Model ready for dictation.") ? "" : models.Feedback ?? "");
        _feedback.Visibility = _feedback.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdateDevice(models);
        foreach (var (model, view) in _rows)
        {
            var downloaded = states.Single(s => s.Model.Id == model.Id).Downloaded;
            var downloading = models.DownloadingModelId == model.Id;
            var removing = models.RemovingModelId == model.Id;
            var active = !_session.UsesRegistryProvider && models.ActiveModelId == model.Id;
            // A download the policy refuses is named on the row instead of failing after the click.
            var refusal = !downloaded && !downloading ? LocalDictationSession.ModelDownloadRefusal() : null;
            view.Show(new()
            {
                Note = removing ? Loc.T("Removing downloaded files…") : downloading ? Loc.T("Downloading…") : refusal,
                Action = removing || downloading || active ? null : downloaded ? Loc.T("Use") : Loc.T("Download"),
                ActionName = downloaded ? Loc.T("Use {0}", model.DisplayName) : Loc.T("Download {0}", model.DisplayName),
                Tip = refusal,
                Enabled = !_confirmingRemoval && !models.Busy && !active && refusal is null && (!downloaded || _session.CanSelectModel),
                Used = active && !removing ? Loc.T("In use") : null,
                Cancel = removing ? Loc.T("Cancel removal") : downloading ? Loc.T("Cancel download") : null, CancelEnabled = true,
                Busy = removing || downloading, Progress = downloading ? models.Progress : null,
                Recommended = model.IsRecommended && !downloaded,
                HasMenu = models.SupportsModelRemoval && downloaded && !removing
            });
        }
        _lists.Show(_rows.Select(row => (row.View, states.Single(s => s.Model.Id == row.Model.Id).Downloaded)));
    }

    // Plugin 1.3 offers the graphics card through Vulkan, earlier versions through NVIDIA CUDA.
    private void UpdateDevice(LocalTranscriptionPlugin models)
    {
        var gpu = models.GpuChoice;
        _device.Visibility = models.Enabled && gpu is not null ? Visibility.Visible : Visibility.Collapsed;
        if (gpu is null) return;
        var vulkan = gpu == TranscriptionAccelerationPreference.AmdVulkan;
        var selected = models.Acceleration.ToString();
        if (_devicePicker.SelectedId != selected || _deviceGpu != gpu)
        {
            _deviceGpu = gpu;
            _deviceRow.Set(Loc.T("Processing device"), "", vulkan
                ? Loc.T("Automatic uses the graphics card once its files are downloaded and the CPU otherwise. The first switch to the graphics card downloads about 760 MB and needs a graphics card with Vulkan from NVIDIA, AMD or Intel. Canary always runs on the CPU. If the graphics card fails, TypeWhisper keeps the previous device.")
                : Loc.T("Automatic uses NVIDIA CUDA once it is installed and the CPU otherwise. The first switch to NVIDIA CUDA downloads about 2 GB of NVIDIA libraries and needs an NVIDIA graphics card. If the graphics card fails, TypeWhisper keeps the previous device."), _devicePicker);
            _devicePicker.SetOptions([
                new(nameof(TranscriptionAccelerationPreference.Auto), Loc.T("Automatic"), vulkan
                    ? Loc.T("The graphics card once its files are downloaded, otherwise the CPU")
                    : Loc.T("NVIDIA CUDA once it is installed, otherwise the CPU")),
                new(nameof(TranscriptionAccelerationPreference.Cpu), "CPU", Loc.T("Works on every PC")),
                vulkan
                    ? new(nameof(TranscriptionAccelerationPreference.AmdVulkan), Loc.T("Graphics card"), Loc.T("NVIDIA, AMD or Intel through Vulkan. Downloads about 760 MB the first time."))
                    : new(nameof(TranscriptionAccelerationPreference.NvidiaCuda), "NVIDIA CUDA", Loc.T("Needs an NVIDIA graphics card. Downloads about 2 GB the first time."))], selected);
        }
        _devicePicker.IsEnabled = !_confirmingRemoval && !models.Busy && _session.CanSelectModel;
        _deviceRow.Description = models.DeviceInUse ?? "";
    }

    private ModelRow CreateRow(PluginModelInfo model)
    {
        var languages = Button(Loc.T("{0} languages", model.LanguageCount), Loc.T("Languages supported by {0}", model.DisplayName));
        languages.Padding = new Thickness(0); languages.BorderThickness = new Thickness(0); languages.MinHeight = 0;
        languages.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        languages.VerticalAlignment = VerticalAlignment.Center; languages.FontSize = 13;
        languages.FontWeight = Microsoft.UI.Text.FontWeights.Normal; languages.Foreground = Brush("MutedBrush");
        var facts = string.Join(" · ", new[] { model.SizeDescription, model.Publisher }.Where(fact => !string.IsNullOrWhiteSpace(fact)));
        var meta = new StackPanel { Orientation = Orientation.Horizontal };
        // A TextBlock drops trailing spaces, so the gap after the separator is a margin.
        if (facts.Length > 0) { meta.Children.Add(Copy(facts + " ·", 13, true)); languages.Margin = new Thickness(4, 0, 0, 0); }
        meta.Children.Add(languages);
        var languageNames = model.LanguageCodes.Select(code =>
        {
            try { return System.Globalization.CultureInfo.GetCultureInfo(code).DisplayName; }
            catch (System.Globalization.CultureNotFoundException) { return code; }
        }).Order(StringComparer.CurrentCulture).ToArray();
        var description = languageNames.Length == 0 ? Loc.T("The plugin has not supplied a language list.") : string.Join(", ", languageNames);
        AutomationProperties.SetHelpText(languages, description);
        var tooltip = new ToolTip { Content = new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 } };
        ToolTipService.SetToolTip(languages, tooltip);
        // Focus also lands here when a download disables the Download button; only keyboard focus opens the list.
        languages.GotFocus += (_, _) => tooltip.IsOpen = languages.FocusState == FocusState.Keyboard;
        languages.LostFocus += (_, _) => tooltip.IsOpen = false;
        languages.Click += (_, _) => tooltip.IsOpen = true;
        languages.PointerExited += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse && languages.FocusState != FocusState.Keyboard)
                tooltip.IsOpen = false;
        };
        languages.KeyDown += (_, e) =>
        {
            if (e.Key == global::Windows.System.VirtualKey.Escape && tooltip.IsOpen)
            { tooltip.IsOpen = false; e.Handled = true; }
        };
        languages.Unloaded += (_, _) => tooltip.IsOpen = false;
        var row = new PluginModelRow(model.DisplayName, meta);
        row.Pressed += async () =>
        {
            _message = null;
            try
            {
                if (_session.Models.Models.Single(m => m.Model.Id == model.Id).Downloaded)
                {
                    await SetupInstallation.GiveWayAsync();
                    _message = await _session.SelectModelAsync(model.Id);
                }
                else await _session.Models.DownloadAsync(model.Id);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _message = ex.Message; }
            if (IsLoaded) Update();
        };
        row.Cancelled += async () =>
        {
            if (_session.Models.RemovingModelId == model.Id)
            {
                try { await _session.CancelRegistryModelDownloadAsync(); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { _message = Loc.T("The model operation could not finish stopping. Wait before retrying."); }
                if (IsLoaded) Update();
            }
            else _session.Models.CancelDownload();
        };
        // The active model is unloaded before its files are removed.
        bool CanRemove() => !_confirmingRemoval && !_session.Models.Busy && _session.CanChangeProvider && _session.Models.CanRemoveModel(model.Id);
        row.Menu = () => [new(Loc.T("Remove from this PC…"), async () =>
        {
            if (!CanRemove()) return;
            var expectedGeneration = _session.Models.Generation;
            _confirmingRemoval = true; Update();
            try
            {
                var message = _session.Models.IsModelInUse(model.Id)
                    ? Loc.T("This model is selected. It will be unloaded and its downloaded files removed. Download or choose another model before dictating with this plugin. The plugin and its settings will be kept.")
                    : Loc.T("Downloaded files for this model will be removed. You will need to download it again before using it. The plugin and its settings will be kept.");
                if (!await Dialogs.ConfirmAsync(this, Loc.T("Remove {0}?", model.DisplayName), message, Loc.T("Remove model"), destructive: true)
                    || !IsLoaded) return;
                _message = await _session.RemoveLocalModelAsync(model.Id, expectedGeneration);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { _message = ex.Message; }
            finally { _confirmingRemoval = false; if (IsLoaded) Update(); }
        }, CanRemove())];
        return new(model, row);
    }
    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
    private static TextBlock Copy(string text, double size, bool muted = false) => new() { Text = text, FontSize = size,
        TextWrapping = TextWrapping.Wrap, Foreground = Brush(muted ? "MutedBrush" : "TextBrush") };
    private static HandCursorButton Button(string text, string name)
    {
        var button = new HandCursorButton { Content = text, Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
        AutomationProperties.SetName(button, name); return button;
    }
}
