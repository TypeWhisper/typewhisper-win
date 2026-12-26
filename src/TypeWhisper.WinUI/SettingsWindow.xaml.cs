using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.WinUI.Platform;
using global::Windows.Graphics;
using global::Windows.UI;

namespace TypeWhisper.WinUI;

public sealed partial class SettingsWindow : Window
{
    private OverlayPreferences _preferences;
    internal Func<Action<string>, int?, SetupWizard>? CreateSetupWizard { get; set; }
    internal Func<string, string, string?>? CommitShortcut { get; set; }
    internal Action<string, StackPanel, List<ChoicePicker>>? ConfigureLiveSettings { get; set; }
    // Pages that host an app view instead of catalog settings. The same view instance
    // moves into whichever settings window is open.
    internal static readonly string[] WorkspaceCategories = ["Home", "File transcription", "Recorder", "Statistics", "Dictionary", "Snippets", "Workflows", "Models", "Sync & backup"];
    internal Func<string, FrameworkElement?>? WorkspacePage
    {
        get => _workspacePage;
        set
        {
            _workspacePage = value;
            // The window opens on the history before its owner connects the pages.
            if (WorkspaceCategories.Contains(_currentCategory) && SetupHost.Child is null) ShowCategoryCore(_currentCategory);
        }
    }
    private Func<string, FrameworkElement?>? _workspacePage;
    internal Func<string, bool>? WorkspaceBack { get; set; }
    internal Action<string, KeyRoutedEventArgs>? WorkspaceKey { get; set; }
    // The workspace category now shown, or null when none is.
    internal event Action<string?>? WorkspaceChanged;
    // The categories keep the names that --page, saved links and search use; the user reads these.
    internal static string DisplayName(string category) => category switch
    {
        "Dictation" => Loc.T("Speech recognition"),
        "Audio" => Loc.T("Microphone & sound"),
        "Appearance" => Loc.T("Display"),
        "Home" => Loc.T("History"),
        "Files & recovery" => Loc.T("Recovery"),
        "Integrations" or DiscoverCategory => Loc.T("Plugins"),
        _ => Loc.T(category)
    };
    /// <summary>Whether this window shows the page, with nothing over it and no text field that would take the text.</summary>
    internal bool ShowsPage(string category, IntPtr window) => WinRT.Interop.WindowNative.GetWindowHandle(this) == window
        && _currentCategory == category && !_searchActive && SetupHost.Child is null
        && FocusManager.GetFocusedElement(SettingsRoot.XamlRoot) is not (TextBox or PasswordBox or RichEditBox);
    // Fetched and drawn as soon as it is in the window, so that waits until the user goes there.
    private UIElement? _integrationsContent;
    internal void SetIntegrationsContent(UIElement content) => _integrationsContent = content;
    internal void DetachIntegrationsContent() => IntegrationsHost.Child = _integrationsContent = null;
    internal Func<bool>? NavigateIntegrationBack { get; set; }
    internal Func<Task<bool>>? CanLeaveIntegrationAsync { get; set; }
    private bool _checkingNavigation;
    private bool _allowClose;
    // The category to show: the plugins, the catalog, or "plugin:" and the ID of one.
    internal event Action<string>? IntegrationRequested;
    internal event Action? IntegrationDismissed;
    private bool _updating = true;
    private bool _liveTranscriptionAvailable = true;
    internal void SetLiveTranscriptionAvailability(bool available)
    {
        if (_liveTranscriptionAvailable == available) return;
        _liveTranscriptionAvailable = available;
        SetPreferences(_preferences);
    }
    private bool _changingSearch;
    private bool _searchActive;
    private string _currentCategory = "Home";
    private readonly List<LinkRow> _searchButtons = [];
    internal event Action<OverlayPreferences>? PreferencesChanged;
    internal event EventHandler? PreviewRequested;
    internal event EventHandler? PausePreviewRequested;
    internal event Action? PreviewDismissed;
    internal event Action<double, double>? PreviewSizeRequested;
    private bool _previewVisible;
    private bool _updatingPreviewSize;
    private LiveTextPreviewFrame? _floatingPreviewFrame;

    private readonly Dictionary<string, string> _values;
    private readonly List<ChoicePicker> _catalogPickers = [];
    private readonly List<ChoicePicker> _appearancePickers = [];
    /// <param name="level">How loud the microphone is while a dictation records.</param>
    internal SettingsWindow(OverlayPreferences preferences, Dictionary<string, string> values, Func<float> level)
    {
        this.Track();
        _values = values;
        _preferences = preferences;
        InitializeComponent();
        LocalizeXamlText();
        // Chooses the matching font for Japanese and Chinese, which share most characters.
        SettingsRoot.Language = Loc.Language;
        PageKeyboardNavigation.Attach(SettingsRoot);
        BuildSidebar(level);
        AppToggleSwitch.Configure(LiveTextToggle);
        AppToggleSwitch.Configure(DetailsToggle);
        OverlayEditor.Changed += Publish;
        SettingsCatalog.RenderLiveTextOptions(LiveTextOptions, _values, _appearancePickers);
        foreach (var picker in _appearancePickers)
        {
            if (picker.Tag is "LiveTranscriptionFontSize") picker.SelectionChanged += value =>
            {
                if (!_updating && double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var size))
                    Publish(_preferences with { LiveTranscriptionFontSize = size });
            };
            else if (picker.Tag is "LiveTextPlacement") picker.SelectionChanged += value =>
            {
                if (!_updating) Publish(_preferences with { FloatingLiveText = value == "Floating window" });
            };
            else if (picker.Tag is "PreviewBubbleAutoHideMilliseconds") picker.SelectionChanged += value =>
            {
                if (!_updating) Publish(_preferences with { PreviewBubbleAutoHideMilliseconds = DurationChoices.First(c => c.Label == value).Milliseconds });
            };
        }
        SessionHint.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateFooter());
        EditorPreviewButton.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => UpdateFooter());
        ShowCategory("Home");
        BuildFrame();
        this.WhenActivated((_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated || !ShortcutRecorder.AnyEditing) return;
            foreach (var recorder in Descendants(SettingsRoot).OfType<ShortcutRecorder>()) recorder.Cancel(false);
        });
        // A refresh after startup that waited for the user runs once focus has moved off the page or a change that
        // held it back was applied.
        CatalogContent.LostFocus += (_, _) => RetryRefreshAfterStartup();
        UnappliedEdits.Settled += RetryRefreshAfterStartup;
        SetPreferences(preferences);
        this.WhenClosed(() =>
        {
            UnappliedEdits.Settled -= RetryRefreshAfterStartup;
            SavePlacement();
            _ = ShutdownSetupImportAsync();
            // Release the hosted view so the next settings window can show it.
            WorkspaceHost.Child = null;
            WorkspaceChanged?.Invoke(null);
        });
        AppWindow.Closing += async (_, args) =>
        {
            if (_allowClose) return;
            args.Cancel = true;
            await RequestCloseAsync();
        };
    }

    // The XAML keeps the English text as a fallback.
    private void LocalizeXamlText()
    {
        Title = WinUIProfile.StoreBetaBuild ? "TypeWhisper Beta · " + Loc.T("Settings") : Loc.T("TypeWhisper Settings");
        AutomationProperties.SetName(SettingsSearch, Loc.T("Search settings"));
        SearchPlaceholder.Text = Loc.T("Search settings…");
        SearchField.ShowFocus(SettingsSearch, SearchFrame);
        AutomationProperties.SetName(ClearSettingsSearch, Loc.T("Clear search"));
        AppearanceTitle.Text = DisplayName("Appearance");
        AppearanceSubtitle.Text = Loc.T("Choose how much you want to see while you speak.");
        RecordingOverlayHeading.Text = Loc.T("RECORDING OVERLAY");
        AutomationProperties.SetName(StandardChoice, Loc.T("Settings standard overlay"));
        StandardChoiceTitle.Text = Loc.T("Standard");
        StandardChoiceDescription.Text = Loc.T("Waveform, status and time");
        AutomationProperties.SetName(StageChoice, Loc.T("Settings dictation view"));
        StageChoiceTitle.Text = Loc.T("Dictation view");
        StageChoiceDescription.Text = Loc.T("Blue, beside the tray icon, with your words and a stop button");
        AutomationProperties.SetName(CompactChoice, Loc.T("Settings compact overlay"));
        CompactChoiceTitle.Text = Loc.T("Compact");
        CompactChoiceDescription.Text = Loc.T("A slim waveform with time");
        AutomationProperties.SetName(MinimalChoice, Loc.T("Settings minimal overlay"));
        MinimalChoiceTitle.Text = Loc.T("Minimal");
        MinimalChoiceDescription.Text = Loc.T("Just an indicator at the edge");
        LiveTextTitle.Text = Loc.T("Live transcription");
        AutomationProperties.SetName(LiveTextToggle, Loc.T("Settings live transcription"));
        DetailsTitle.Text = Loc.T("Technical details");
        AutomationProperties.SetName(DetailsToggle, Loc.T("Settings technical details"));
        LayoutTitle.Text = Loc.T("Layout");
        LayoutDescription.Text = Loc.T("Choose screen position and arrange the left and right widgets.");
        CustomizeLayoutButton.Content = Loc.T("Customize layout");
        AutomationProperties.SetName(CustomizeLayoutButton, Loc.T("Customize overlay layout"));
        PreviewButton.Content = Loc.T("Preview overlay");
        AutomationProperties.SetName(PreviewButton, Loc.T("Preview overlay"));
        PausePreviewButton.Content = Loc.T("Pause preview");
        AutomationProperties.SetName(PausePreviewButton, Loc.T("Pause or resume preview"));
        PreviewExplanation.Text = Loc.T("Preview uses your microphone level when available, otherwise a simulated signal. Transcript text is a sample; no audio is saved.");
        BackToAppearanceButton.Content = "← " + DisplayName("Appearance");
        AutomationProperties.SetName(BackToAppearanceButton, Loc.T("Back to {0}", DisplayName("Appearance")));
        FloatingLiveTextHeading.Text = Loc.T("FLOATING LIVE TEXT");
        PreviewWidth.Header = Loc.T("Width");
        AutomationProperties.SetName(PreviewWidth, Loc.T("Floating live-text width"));
        PreviewHeight.Header = Loc.T("Height");
        AutomationProperties.SetName(PreviewHeight, Loc.T("Floating live-text height"));
        EditorPreviewButton.Content = Loc.T("Preview overlay");
        AutomationProperties.SetName(EditorPreviewButton, Loc.T("Layout editor overlay preview"));
    }

    internal void SetPreferences(OverlayPreferences preferences)
    {
        _updating = true;
        _preferences = preferences;
        var size = preferences.LiveTranscriptionFontSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
        _values["LiveTranscriptionFontSize"] = size;
        var placement = preferences.FloatingLiveText ? "Floating window" : "Attached to recording";
        _values["LiveTextPlacement"] = placement;
        _appearancePickers.FirstOrDefault(p => p.Tag is "LiveTextPlacement")?.SetOptions(
            new[] { "Attached to recording", "Floating window" }.Select(label => new Choice(label, Loc.T(label), "")).ToArray(), placement, Loc.T(placement));
        var duration = DurationChoices.FirstOrDefault(c => c.Milliseconds == preferences.PreviewBubbleAutoHideMilliseconds).Label
            ?? $"{preferences.PreviewBubbleAutoHideMilliseconds} milliseconds";
        _values["PreviewBubbleAutoHideMilliseconds"] = duration;
        _appearancePickers.FirstOrDefault(p => p.Tag is "LiveTranscriptionFontSize")?.SetOptions(
            Enumerable.Range(10, 9).Select(n => new Choice(n.ToString(), n.ToString(), "")).ToArray(), size, size);
        _appearancePickers.FirstOrDefault(p => p.Tag is "PreviewBubbleAutoHideMilliseconds")?.SetOptions(
            DurationChoices.Select(c => new Choice(c.Label, Loc.T(c.Label), Loc.T("After successful paste; errors remain visible for five seconds"))).ToArray(), duration, Loc.T("{0} milliseconds", preferences.PreviewBubbleAutoHideMilliseconds));
        OverlayEditor.SetPreferences(preferences);
        foreach (var button in new[] { StageChoice, StandardChoice, CompactChoice, MinimalChoice })
        {
            var selected = (string)button.Tag == preferences.Mode.ToString();
            button.Style = (Style)Application.Current.Resources[selected ? "PrimaryButtonStyle" : "SecondaryButtonStyle"];
            AutomationProperties.SetItemStatus(button, selected ? Loc.T("Selected") : Loc.T("Not selected"));
            if (button.Content is not Panel choice) continue;
            foreach (var child in choice.Children)
            {
                if (child is TypeWhisperGlyph glyph) glyph.Inverse = selected;
                // The description is the muted text; on the accent fill both are white.
                else if (child is TextBlock text)
                    text.Foreground = selected ? Look.Brush("OnSelectionBrush")
                        : (Brush)Application.Current.Resources[text.FontWeight.Weight >= 600 ? "TextBrush" : "MutedBrush"];
            }
        }
        LiveTextToggle.IsOn = _liveTranscriptionAvailable && preferences.LiveText;
        DetailsToggle.IsOn = preferences.TechnicalDetails;
        var minimal = preferences.Mode == OverlayMode.Minimal;
        var standard = preferences.Mode == OverlayMode.Standard;
        var stage = preferences.Mode == OverlayMode.Stage;
        LiveTextToggle.IsEnabled = !minimal && _liveTranscriptionAvailable;
        DetailsToggle.IsEnabled = standard;
        LiveTextDescription.Text = !_liveTranscriptionAvailable
            ? Loc.T("Unavailable for the selected provider or task. Text arrives after recording stops. Your live-text preference is kept for supported models.")
            : minimal
            ? Loc.T("Hidden in Minimal. Your preference is kept for Standard and Compact.")
            : stage ? Loc.T("Show your words in the dictation view while you speak.")
            : preferences.FloatingLiveText
            ? Loc.T("Show live text in a floating window. Drag its header to move it or its edges to resize it. Longer text scrolls.")
            : Loc.T("Show streaming text beside the recording block. Longer text scrolls.");
        DetailsDescription.Text = standard
            ? Loc.T("Show the audio level in dBFS and measured render frequency. Off by default.")
            : Loc.T("Available in Standard only. Your preference is kept when switching layouts.");
        LayoutDescription.Text = stage ? Loc.T("The dictation view opens beside the tray icon. You can still choose the display.")
            : Loc.T("Choose screen position and arrange the left and right widgets.");
        if (_appearancePickers.FirstOrDefault(p => p.Tag is "LiveTextPlacement") is { } textPlacement) textPlacement.IsEnabled = !stage;
        UpdatePreviewSizeControls();
        _updating = false;
    }

    internal void SetPreviewVisible(bool visible, bool paused = false)
    {
        if (visible && !_previewVisible) RefreshPreviewSize();
        _previewVisible = visible;
        UpdatePreviewSizeControls();
        PreviewButton.Content = visible ? Loc.T("Stop preview") : Loc.T("Preview overlay");
        EditorPreviewButton.Content = visible ? Loc.T("Stop preview") : Loc.T("Preview overlay");
        PausePreviewButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        PausePreviewButton.Content = paused ? Loc.T("Resume preview") : Loc.T("Pause preview");
    }

    private void UpdatePreviewSizeControls()
    {
        PreviewSizeSection.Visibility = _preferences.FloatingLiveText && _preferences.Mode != OverlayMode.Stage ? Visibility.Visible : Visibility.Collapsed;
        PreviewWidth.IsEnabled = PreviewHeight.IsEnabled = _previewVisible && _preferences.LiveText && _preferences.Mode != OverlayMode.Minimal;
        FloatingPositionLabel.Text = _previewVisible ? Loc.T("POSITION ON SCREEN") : Loc.T("LAST PREVIEW POSITION");
        PreviewSizeHint.Text = PreviewWidth.IsEnabled
            ? Loc.T("Changes are saved automatically. Size uses display-independent pixels and is limited to your screen's work area.")
            : Loc.T("Start the preview with live text enabled in Standard or Compact to adjust its width and height.");
    }

    internal void SetFloatingPlacement(LiveTextPreviewFrame? frame)
    {
        _floatingPreviewFrame = frame;
        if (frame is not null) SetPreviewSizeValues(frame.Width, frame.Height);
        FloatingPositionPreview.Visibility = frame is null ? Visibility.Collapsed : Visibility.Visible;
        RenderFloatingPosition();
    }

    private void FloatingScreen_SizeChanged(object sender, SizeChangedEventArgs e) => RenderFloatingPosition();

    private void RenderFloatingPosition()
    {
        if (_floatingPreviewFrame is not { } frame) return;
        var map = LiveTextPlacement.Project(frame, FloatingScreenCanvas.ActualWidth, FloatingScreenCanvas.Height);
        Place(FloatingScreenBounds, map.Screen);
        Place(FloatingWindowThumb, map.Window);
        var horizontal = 100d * (frame.Window.X - frame.WorkArea.X) / Math.Max(1, frame.WorkArea.Width);
        var vertical = 100d * (frame.Window.Y - frame.WorkArea.Y) / Math.Max(1, frame.WorkArea.Height);
        FloatingPositionSummary.Text = Loc.T("Live text · {0:0}% from left · {1:0}% from top", horizontal, vertical);
        AutomationProperties.SetName(FloatingPositionPreview, FloatingPositionSummary.Text);

        static void Place(FrameworkElement element, LiveTextMapRect rect)
        {
            Canvas.SetLeft(element, rect.X);
            Canvas.SetTop(element, rect.Y);
            element.Width = rect.Width;
            element.Height = rect.Height;
        }
    }

    private void RefreshPreviewSize()
    {
        var saved = LiveTextPlacement.Read(WinUIProfile.DataPath("live-text-position.json"));
        SetPreviewSizeValues(_floatingPreviewFrame?.Width ?? saved?.Width ?? 420,
            _floatingPreviewFrame?.Height ?? saved?.Height ?? 220);
    }

    private void SetPreviewSizeValues(double width, double height)
    {
        var wasUpdating = _updatingPreviewSize;
        _updatingPreviewSize = true;
        try
        {
            PreviewWidth.Value = Math.Round(width);
            PreviewHeight.Value = Math.Round(height);
        }
        finally { _updatingPreviewSize = wasUpdating; }
    }

    private void PreviewSize_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_updating || _updatingPreviewSize || !PreviewWidth.IsEnabled || !double.IsFinite(args.NewValue)) return;
        // Preserve the other dimension if the window was resized with the pointer since this page opened.
        var saved = LiveTextPlacement.Read(WinUIProfile.DataPath("live-text-position.json"));
        var width = ReferenceEquals(sender, PreviewWidth) ? args.NewValue : _floatingPreviewFrame?.Width ?? saved?.Width ?? PreviewWidth.Value;
        var height = ReferenceEquals(sender, PreviewHeight) ? args.NewValue : _floatingPreviewFrame?.Height ?? saved?.Height ?? PreviewHeight.Value;
        if (!double.IsFinite(width) || !double.IsFinite(height)) return;
        PreviewSizeRequested?.Invoke(width, height);
        RefreshPreviewSize();
    }

    private void PausePreview_Click(object sender, RoutedEventArgs e) => PausePreviewRequested?.Invoke(this, EventArgs.Empty);

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string mode } || !Enum.TryParse<OverlayMode>(mode, out var selected)) return;
        Publish(_preferences with { Mode = selected });
    }

    private void Preference_Changed(object sender, RoutedEventArgs e)
    {
        if (_updating) return;
        Publish(_preferences with { LiveText = _liveTranscriptionAvailable ? LiveTextToggle.IsOn : _preferences.LiveText, TechnicalDetails = DetailsToggle.IsOn });
    }

    private void Publish(OverlayPreferences preferences)
    {
        SetPreferences(preferences);
        PreferencesChanged?.Invoke(preferences);
    }

    private static readonly (string Label, int Milliseconds)[] DurationChoices =
    [(Loc.Mark("Immediately"), 0), (Loc.Mark("0.5 seconds"), 500), (Loc.Mark("1 second"), 1000), (Loc.Mark("1.5 seconds"), 1500), (Loc.Mark("2 seconds"), 2000), (Loc.Mark("3 seconds"), 3000), (Loc.Mark("5 seconds"), 5000)];

    internal void ShowOverlaySaveError(string error) => SessionHint.Text = error;

    private void Preview_Click(object sender, RoutedEventArgs e) => PreviewRequested?.Invoke(this, EventArgs.Empty);
    private async Task RequestCloseAsync()
    {
        if (!await ConfirmLeaveIntegrationAsync()) return;
        await ShutdownSetupImportAsync();
        IntegrationDismissed?.Invoke();
        _allowClose = true;
        Close();
    }
    private void CustomizeLayout_Click(object sender, RoutedEventArgs e) => ShowCategory("Overlay editor");
    private void BackToAppearance_Click(object sender, RoutedEventArgs e) => ShowCategory("Appearance");
    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        // Only one recorder edits at a time. Without one, skip walking the page on every key press.
        if (!ShortcutRecorder.AnyEditing) return;
        var recorder = Descendants(SettingsRoot).OfType<ShortcutRecorder>().FirstOrDefault(control => control.IsEditing);
        if (recorder is not null && (recorder.IsCapturing || e.Key == global::Windows.System.VirtualKey.Escape)) recorder.CaptureKeyDown(e);
    }

    private void Root_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (!ShortcutRecorder.AnyEditing) return;
        Descendants(SettingsRoot).OfType<ShortcutRecorder>().FirstOrDefault(control => control.IsCapturing)?.CaptureKeyUp(e);
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (SetupHost.Child is SetupWizard wizard)
        {
            if (e.Key == global::Windows.System.VirtualKey.Escape)
            {
                if (!wizard.CloseOpenPicker()) ExitSetup("Home");
                e.Handled = true;
            }
            return;
        }
        if (e.Key == global::Windows.System.VirtualKey.F &&
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Control).HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            SettingsSearch.Focus(FocusState.Keyboard);
            SettingsSearch.SelectAll();
            e.Handled = true;
            return;
        }
        if (WorkspaceHost.Visibility == Visibility.Visible)
        {
            WorkspaceKey?.Invoke(_currentCategory, e);
            if (e.Handled) return;
            if (e.Key == global::Windows.System.VirtualKey.Escape && WorkspaceBack?.Invoke(_currentCategory) == true)
            {
                e.Handled = true;
                return;
            }
        }
        if (e.Key == global::Windows.System.VirtualKey.Escape)
        {
            if (NavigationPage(_currentCategory) == "Integrations" && !_searchActive && NavigateIntegrationBack?.Invoke() == true)
            {
                e.Handled = true;
                return;
            }
            var picker = _catalogPickers.Concat(_appearancePickers).FirstOrDefault(p => p.IsPopupOpen);
            if (picker is not null) picker.ClosePopup();
            else if (Descendants(CatalogContent).OfType<SyncBackupView>().FirstOrDefault()?.ClosePreview() == true) { }
            else if (OverlayEditor.CloseOpenPicker()) { }
            else if (SettingsSearch.Text.Length > 0) ClearSearch_Click(this, new RoutedEventArgs());
            else _ = RequestCloseAsync();
            e.Handled = true;
        }
    }

    // With a row key the shown page scrolls to that row, as --page <page>/<row key> asks.
    internal async void ShowCategory(string category, string? rowKey = null)
    {
        if (await TryShowCategoryAsync(category) && rowKey is { Length: > 0 }) RevealRow(rowKey, category, deepLink: true);
    }

    private async Task<bool> ConfirmLeaveIntegrationAsync()
    {
        if (_checkingNavigation) return false;
        _checkingNavigation = true;
        try { return CanLeaveIntegrationAsync is null || await CanLeaveIntegrationAsync(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { SessionHint.Text = Loc.T("Could not leave this page. Save your profile changes and try again."); return false; }
        finally { _checkingNavigation = false; }
    }

    internal async Task<bool> TryShowCategoryAsync(string category)
    {
        if (_checkingNavigation || category != _currentCategory && !await ConfirmLeaveIntegrationAsync()) return false;
        ShowCategoryCore(category);
        return true;
    }

    private void ShowCategoryCore(string category)
    {
        if (category is not ("Appearance" or "Overlay editor")) PreviewDismissed?.Invoke();
        // Rendering a page also covers a refresh after startup that was still waiting.
        _startupRefreshPending = false;
        // TextChanged can arrive after the programmatic clear. It must not rebuild
        // this page again and remove the control focused by OpenSearchResult.
        _searchActive = false;
        // A link on a page takes the focus away with it. Then the entry of the new page gets it, not the first control.
        var followFocus = NavigationPage(category) != NavigationPage(_currentCategory) && (Look.HasFocus(SettingsBody) || Look.HasFocus(RailHost));
        _currentCategory = category;
        _searchButtons.Clear();
        // Status notes belong to the page that set them.
        SessionHint.Text = "";
        ShowPlace(category);
        SettingsScroll.Visibility = category == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        EditorScroll.Visibility = category == "Overlay editor" ? Visibility.Visible : Visibility.Collapsed;
        if (category == "Overlay editor") RefreshPreviewSize();
        var integration = NavigationPage(category) == "Integrations";
        if (integration) IntegrationsHost.Child ??= _integrationsContent;
        else IntegrationDismissed?.Invoke();
        IntegrationsHost.Visibility = integration ? Visibility.Visible : Visibility.Collapsed;
        var workspace = WorkspaceCategories.Contains(category);
        ShowWide(category == "Home");
        WorkspaceHost.Child = workspace ? WorkspacePage?.Invoke(category) : null;
        WorkspaceHost.Visibility = workspace ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceChanged?.Invoke(workspace ? category : null);
        ShowSearch();
        if (WorkspaceHost.Child is RecorderView recorder) RenderRecorderDefaults(recorder.DefaultsPanel);
        var catalog = category != "Appearance" && category != "Overlay editor" && !integration && !workspace;
        CatalogScroll.Visibility = catalog ? Visibility.Visible : Visibility.Collapsed;
        EditorPreviewButton.Visibility = category == "Overlay editor" ? Visibility.Visible : Visibility.Collapsed;
        if (integration) IntegrationRequested?.Invoke(category);
        if (catalog)
        {
            _catalogPickers.Clear();
            // A page behind tabs starts where the tabs start.
            CatalogContent.MaxWidth = RailGroup.Of(category).Id == "settings" ? 880 : 1200;
            SettingsCatalog.Render(category, CatalogContent, _values, _catalogPickers, () => ShowCategory(category), CommitShortcut);
            ConfigureLiveSettings?.Invoke(category, CatalogContent, _catalogPickers);
            if (category == "General" && CatalogContent.Children.OfType<SettingsCard>().FirstOrDefault() is { } general)
            {
                var setup = new HandCursorButton { Content = Loc.T("Open setup wizard"),
                    Style = (Style)Application.Current.Resources["SecondaryButtonStyle"] };
                setup.Click += (_, _) => ShowSetup();
                general.Children.Add(new SettingsRow().Set(Loc.T("TypeWhisper Setup"), Loc.T("Set up voice typing in a few simple steps."), setup));
            }
            CatalogScroll.ChangeView(null, 0, null, true);
        }
        if (followFocus) FocusNavigation(category, FocusState.Programmatic);
    }

    // The footer only appears for a status message or a page action.
    private void UpdateFooter() => SettingsFooter.Visibility =
        SetupHost.Child is null && (SessionHint.Text.Length > 0 || EditorPreviewButton.Visibility == Visibility.Visible) ? Visibility.Visible : Visibility.Collapsed;

    private void RenderRecorderDefaults(StackPanel panel)
    {
        _catalogPickers.Clear();
        SettingsCatalog.Render("Recorder", panel, _values, _catalogPickers, () => ShowCategory("Recorder"));
        ConfigureLiveSettings?.Invoke("Recorder", panel, _catalogPickers);
        // Replace the page title with a section heading below the session controls.
        // Live settings wrap their controls, including the title, in one child panel.
        var titled = panel.Children is [StackPanel live] ? live : panel;
        if (titled.Children.Count > 0) titled.Children.RemoveAt(0);
        panel.Children.Insert(0, new TextBlock { Text = Loc.T("Defaults"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
    }

    internal void ShowRecoveryFromTray(bool allowNavigation)
    {
        if (_currentCategory == "Files & recovery") return;
        if (allowNavigation) ShowCategory("Files & recovery");
        else SessionHint.Text = Loc.T("Your saved audio is under Recordings, Recovery. This page stays open so that nothing you changed is lost.");
    }
    internal void ShowAccount() => ShowCategory("Account & about");
    // The setup wizard covers the settings; it stays in front until the user finishes or leaves it.
    internal void ShowSetting(string category, string key)
    {
        if (SetupHost.Child is null) OpenSearchResult(new(category, key, "", "", ""));
    }

    // A page shown while the app started was rendered before startup registered shortcuts and loaded plugins and
    // policy problems. Render it again, unless the user is working on it: then when focus leaves the page, a change on
    // it was applied or a menu or other popup closed, or when the page is shown again anyway.
    private bool _startupRefreshPending;

    internal void RefreshAfterStartup()
    {
        _startupRefreshPending = true;
        TryRefreshAfterStartup();
    }

    private void RetryRefreshAfterStartup()
    {
        if (_startupRefreshPending) DispatcherQueue.TryEnqueue(TryRefreshAfterStartup);
    }

    private void RetryRefreshAfterPopup(object? sender, object e)
    {
        if (sender is Microsoft.UI.Xaml.Controls.Primitives.Popup popup) popup.Closed -= RetryRefreshAfterPopup;
        RetryRefreshAfterStartup();
    }

    private void TryRefreshAfterStartup()
    {
        if (!_startupRefreshPending || SetupHost.Child is not null || _searchActive || _checkingNavigation || CatalogScroll.Visibility != Visibility.Visible
            || ShortcutRecorder.AnyEditing || CatalogContent.XamlRoot is not { } root
            // A change waiting for Apply (HTTP API port or token, history retention, a license key before Activate)
            // would be lost with the page, and one still running would show the values from before it.
            || UnappliedEdits.Any(Descendants(CatalogContent))) return;
        // A tooltip is not the user's work; any other open popup is. Closing it can leave focus outside the page, as the
        // search box's menu does, so the refresh is tried again then.
        var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Where(popup => popup.Child is not ToolTip).ToList();
        foreach (var popup in popups)
        {
            popup.Closed -= RetryRefreshAfterPopup;
            popup.Closed += RetryRefreshAfterPopup;
        }
        if (popups.Count > 0) return;
        for (var focused = FocusManager.GetFocusedElement(root) as DependencyObject; focused is not null; focused = VisualTreeHelper.GetParent(focused))
            if (ReferenceEquals(focused, CatalogContent)) return;
        var offset = CatalogScroll.VerticalOffset;
        ShowCategoryCore(_currentCategory);
        CatalogScroll.UpdateLayout();
        CatalogScroll.ChangeView(null, offset, null, true);
    }


    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        if (Searched is not null) SettingsSearch.Text = "";
        else ShowCategory(_currentCategory);
        SettingsSearch.Focus(FocusState.Keyboard);
    }

    private bool _returnToTrayAfterSetup;
    internal Task ShutdownSetupImportAsync() => SetupHost.Child is SetupWizard wizard ? wizard.ShutdownImportAsync() : Task.CompletedTask;

    /// <param name="step">The step to open, or null for the one the user got to.</param>
    internal void ShowSetup(bool returnToTray = false, int? step = null)
    {
        if (CreateSetupWizard is null) return;
        PreviewDismissed?.Invoke();
        _returnToTrayAfterSetup = returnToTray;
        foreach (var picker in _catalogPickers.Concat(_appearancePickers)) if (picker.IsPopupOpen) picker.ClosePopup();
        CatalogContent.Children.Clear(); _catalogPickers.Clear();
        SettingsFooter.Visibility = Visibility.Collapsed;
        SetupHost.Child = CreateSetupWizard(ExitSetup, step);
        SetupHost.Visibility = Visibility.Visible;
        // Last, because the title bar goes by what the window shows.
        ShowFrame(settings: false);
    }

    // The page is the one setup leads to, such as the plugins for a speech recognition of another kind.
    private void ExitSetup(string page)
    {
        SetupHost.Child = null; SetupHost.Visibility = Visibility.Collapsed;
        if (_returnToTrayAfterSetup && page == "Home") { _returnToTrayAfterSetup = false; Close(); return; }
        _returnToTrayAfterSetup = false;
        ShowFrame(settings: true);
        UpdateFooter();
        ShowCategory(page);
        FocusNavigation(page, FocusState.Programmatic);
    }

    private void SettingsSearch_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (Searched is { } page)
        {
            if (page.Enter is null || e.Key is not (global::Windows.System.VirtualKey.Down or global::Windows.System.VirtualKey.Up or global::Windows.System.VirtualKey.Enter)) return;
            page.Enter(e.Key == global::Windows.System.VirtualKey.Up ? -1 : e.Key == global::Windows.System.VirtualKey.Down ? 1 : 0);
            e.Handled = true;
            return;
        }
        if (e.Key == global::Windows.System.VirtualKey.Down && _searchButtons.Count > 0)
        {
            _searchButtons[0].Focus(FocusState.Keyboard);
            e.Handled = true;
        }
        else if (e.Key == global::Windows.System.VirtualKey.Enter && _searchButtons.FirstOrDefault()?.Tag is SettingSearchEntry entry)
        {
            OpenSearchResult(entry);
            e.Handled = true;
        }
    }

    /// <summary>Everything the search finds, here and in the small window.</summary>
    internal static IEnumerable<SettingSearchEntry> SearchEntries => SettingsCatalog.SearchEntries.Concat(AppearanceSearchEntries);

    private static readonly SettingSearchEntry[] AppearanceSearchEntries =
    [
        new("Appearance", "StandardChoice", Loc.T("Recording overlay"), Loc.T("Choose Dictation view, Standard, Compact or Minimal."), "desktop", "waveform indicator"),
        new("Appearance", "LiveTextToggle", Loc.T("Live transcription"), Loc.T("Show streaming text beside the recording block."), "text"),
        new("Appearance", "DetailsToggle", Loc.T("Technical details"), Loc.T("Show audio level and render frequency."), "signal", "dB FPS"),
        new(Loc.Mark("Overlay editor"), "", Loc.T("Customize layout"), Loc.T("Choose screen position and arrange the left and right widgets."), "layout", "appearance monitor top bottom drag"),
        new("Integrations", "", Loc.T("Plugins"), Loc.T("Manage installed plugins, accounts, models and updates."), "plugin", "integrations OpenAI ChatGPT Groq ElevenLabs API key login"),
        new(DiscoverCategory, "", Loc.T("Discover plugins"), Loc.T("More speech recognition, writing services and connections to other apps."), "market", "integrations marketplace install"),
        new("Advanced", "", Loc.T("HTTP API"), Loc.T("Connect local scripts and apps, configure the port, and copy the API token."), "settings", "advanced server localhost auto-discovery automation"),
        new("Advanced", DiagnosticsSettingsView.SettingKey, Loc.T("Diagnostics"), Loc.T("Export a support report or manage the local diagnostic log."), "settings", "error log crash troubleshooting support export retention json system microphone plugins"),
        new("Premium", "", Loc.T("Premium"), Loc.T("Premium access, commercial license and development activation."), "lock", "supporter calendar correction learning cloud sync"),
        new("Account & about", "", Loc.T("Account & about"), Loc.T("License, Premium, updates and app information."), "info"),
        new("Account & about", AccountView.WhatsNewSettingKey, Loc.T("What's new in TypeWhisper"), Loc.T("Review the latest feature highlights."), "info", "news release features updates"),
        new("Home", "", Loc.T("History"), Loc.T("Everything you said, with its text and audio."), "history", "home dashboard overview start inbox transcriptions"),
        new("Models", "", Loc.T("Models"), Loc.T("What understands you and what writes for you."), "packs", "speech recognition engine download provider LLM"),
        new("Models", "DefaultTextModel", Loc.T("Rewrite text"), Loc.T("Choose the model that writes for your workflows."), "text", "default LLM provider language model AI"),
        new("Workflows", "", Loc.T("Workflows"), Loc.T("Create and edit workflows, triggers and their LLM."), "workflow", "prompt template automation selected text"),
        new("Dictionary", "", Loc.T("Dictionary"), Loc.T("Your words, corrections and term packs."), "dictionary", "vocabulary words corrections spelling"),
        new("Snippets", "", Loc.T("Snippets"), Loc.T("Reusable text with spoken triggers."), "text", "text expansion shortcut"),
        new("Recorder", "", Loc.T("Recorder"), Loc.T("Record microphone and system audio."), "recorder", "meeting session recordings"),
        new("File transcription", "", Loc.T("File transcription"), Loc.T("Transcribe audio and video files or watch a folder."), "file", "import audio video watch folder queue"),
        new("Statistics", "", Loc.T("Statistics"), Loc.T("Words, apps and models over time."), "stats", "activity usage streaks"),
        new("Sync & backup", "", Loc.T("Sync & backup"), Loc.T("Back up, restore, export or delete your data."), "devices", "backup restore export delete data")
    ];

    private void SettingsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_changingSearch || SearchPlaceholder is null || CatalogContent is null) return;
        var query = SettingsSearch.Text;
        SearchPlaceholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSettingsSearch.Visibility = query.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (Searched is { } page) { page.Search(query); return; }
        if (string.IsNullOrWhiteSpace(query))
        {
            if (_searchActive) ShowCategory(_currentCategory);
            return;
        }
        PreviewDismissed?.Invoke();
        _searchActive = true;
        IntegrationsHost.Visibility = Visibility.Collapsed;
        WorkspaceHost.Child = null;
        WorkspaceHost.Visibility = Visibility.Collapsed;
        ShowWide(false);
        GroupTabs.Visibility = Visibility.Collapsed;
        WorkspaceChanged?.Invoke(null);
        SettingsScroll.Visibility = EditorScroll.Visibility = EditorPreviewButton.Visibility = Visibility.Collapsed;
        CatalogScroll.Visibility = Visibility.Visible;
        _catalogPickers.Clear();
        _searchButtons.Clear();
        CatalogContent.Children.Clear();
        _navigation.Select(null);
        var results = SettingsSearchIndex.Find(SearchEntries, query);
        CatalogContent.Children.Add(Look.Title(Loc.T("Search settings")));
        CatalogContent.Children.Add(SearchText(results.Count == 0 ? Loc.T("No matching settings. Try a shorter term, such as microphone, language or overlay.")
            : results.Count == 1 ? Loc.T("{0} matching setting · select one to open its page", results.Count)
            : Loc.T("{0} matching settings · select one to open its page", results.Count), 13, true));
        var list = new SettingsCard();
        foreach (var result in results)
        {
            var button = new LinkRow(new IconTile(result.Icon), result.Label) { Tag = result };
            // The page first, because the user learns there where to find it next time.
            button.State(string.Join(" · ", new[] { result.Category == "Overlay editor" ? DisplayName("Appearance") + " · " + Loc.T("Layout") : DisplayName(result.Category), result.Description }
                .Where(part => part.Length > 0 && part != result.Label)));
            AutomationProperties.SetName(button, Loc.T("Open {0} in {1}", result.Label, DisplayName(result.Category)));
            button.Click += (_, _) => OpenSearchResult(result);
            button.KeyDown += (_, key) =>
            {
                if (key.Key is not (global::Windows.System.VirtualKey.Down or global::Windows.System.VirtualKey.Up)) return;
                var index = _searchButtons.IndexOf(button) + (key.Key == global::Windows.System.VirtualKey.Down ? 1 : -1);
                if (index < 0) SettingsSearch.Focus(FocusState.Keyboard);
                else _searchButtons[Math.Min(index, _searchButtons.Count - 1)].Focus(FocusState.Keyboard);
                key.Handled = true;
            };
            _searchButtons.Add(button); list.Add(button);
        }
        if (results.Count > 0) CatalogContent.Children.Add(list);
        CatalogScroll.ChangeView(null, 0, null, true);
    }

    private static TextBlock SearchText(string text, double size, bool muted = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap,
        FontWeight = muted ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = (Brush)Application.Current.Resources[muted ? "MutedBrush" : "TextBrush"]
    };

    internal async void OpenSearchResult(SettingSearchEntry entry)
    {
        if (!await TryShowCategoryAsync(entry.Category)) return;
        RevealRow(entry.Key, entry.Category);
    }

    // Scrolls the shown page to the row with the settings search key; a --page activation and a search result
    // use the same lookup. A search result lands a quarter down the page and takes focus. A deep link puts the
    // row's card at the top and leaves focus alone. A window that is still opening has no visual tree yet, so
    // the lookup is retried at idle priority for a few frames before it falls back to the navigation button.
    internal void RevealRow(string key, string category, int attempt = 0, bool deepLink = false)
    {
        DispatcherQueue.TryEnqueue(attempt == 0 ? Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal : Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            SettingsRoot.UpdateLayout();
            // Only the shown page counts; the other page hosts stay in the tree while collapsed.
            var elements = Descendants(SettingsRoot).Where(OnShownPage).ToArray();
            var target = elements.FirstOrDefault(element => Matches(element, key));
            if (target is null && key.Length > 0 && attempt < 20) { RevealRow(key, category, attempt + 1, deepLink); return; }
            for (DependencyObject? ancestor = target; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
                if (ancestor is FrameworkElement { Tag: Action reveal }) reveal();
            SettingsRoot.UpdateLayout();
            var visible = target is not null && IsVisible(target);
            if (!visible)
            {
                // Hidden dependent fields lead to their enabling option without changing it.
                var parentKey = DependentRowParents.GetValueOrDefault(key, "");
                target = elements.FirstOrDefault(element => Matches(element, parentKey));
            }
            if (target is not null && deepLink)
            {
                // A deep link shows the row's whole card from the top and leaves focus where it is.
                FrameworkElement anchor = target;
                for (DependencyObject? ancestor = target; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
                    if (ancestor is SettingsCard card) { anchor = card; break; }
                anchor.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0, VerticalOffset = -16 });
                return;
            }
            if (target is not null)
            {
                target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0.25 });
                if (target is Control control) control.Focus(FocusState.Keyboard);
                else Descendants(target).OfType<Control>().FirstOrDefault(control => control is Button or TextBox or ToggleSwitch && control.IsTabStop && control.IsEnabled && !SettingsHelp.IsHelp(control))?.Focus(FocusState.Keyboard);
            }
            else FocusNavigation(category, FocusState.Keyboard);
        });
    }

    // Row keys come from the command line too, so names and tags match without regard to case.
    private static bool Matches(FrameworkElement element, string key) => key.Length > 0
        && (string.Equals(element.Name, key, StringComparison.OrdinalIgnoreCase) || string.Equals(element.Tag as string, key, StringComparison.OrdinalIgnoreCase));

    private static readonly Dictionary<string, string> DependentRowParents = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AudioDuckingLevel"] = "AudioDuckingEnabled",
        ["SpokenFeedbackVoiceId"] = "SpokenFeedbackEnabled",
        ["SpokenFeedbackProviderId"] = "SpokenFeedbackEnabled",
        ["SilenceAutoStopSeconds"] = "SilenceAutoStopEnabled",
        ["TranslationTargetLanguage"] = "TranscriptionTask",
        ["LockPasteToFocusedField"] = "AutoPaste",
        ["VocabularyBoostingEnabledPackIds"] = "VocabularyBoostingEnabled",
        ["VocabularyBoostingSelectedIndustryPresetId"] = "VocabularyBoostingEnabled"
    };

    // False below a page host that is collapsed, true for the sidebar and the shown page.
    private bool OnShownPage(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current == SettingsScroll || current == EditorScroll || current == IntegrationsHost || current == WorkspaceHost || current == CatalogScroll)
                return ((UIElement)current).Visibility == Visibility.Visible;
        return true;
    }

    private static bool IsVisible(DependencyObject element)
    {
        for (DependencyObject? current = element; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static IEnumerable<FrameworkElement> Descendants(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement element) yield return element;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
