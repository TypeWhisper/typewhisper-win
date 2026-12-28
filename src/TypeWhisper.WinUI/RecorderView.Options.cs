using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TypeWhisper.ModuleKit;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// What a text is made with: the model, and a switch for everything else, all of it on the card.
public sealed partial class RecorderView
{
    private const string AllModels = "all";
    private StackPanel _options = null!;
    private Grid _optionTiles = null!;
    private OptionTile _speakerTile = null!, _liveTile = null!;
    private StackPanel _moduleOptions = null!;
    private HandCursorButton _textsModel = null!;
    private TextBlock _textsModelName = null!;
    private bool _choosingModel;

    private StackPanel BuildOptions()
    {
        _speakerTile = new OptionTile("people", Loc.T("Tell speakers apart"), Loc.T("Premium"));
        _speakerTile.Switched += on => { if (!_showing) { ChangeSpeakers(on); ShowOptions(); } };
        _speakerTile.CancelRequested += CancelSpeakerSetup;
        _speakerTile.RetryRequested += () => { _speakersWanted = !SpeakerOption.IsActive; SetUpSpeakers(); };
        AutomationProperties.SetName(_speakerTile.Cancel, Loc.T("Cancel the download for telling speakers apart"));
        // What went wrong the last time is no news when the page opens again.
        _speakerTile.Loaded += (_, _) => { _session?.SpeakerSetup.Dismiss(); ShowOptions(); };
        _liveTile = new OptionTile("captions", Loc.T("Show text while recording"));
        _liveTile.Switched += on =>
        {
            if (_showing) return;
            if (_recorderPreferences is { } preferences && preferences.Save(preferences.Current with { ShowTextWhileRecording = on }) is { } error) Notify(error);
            ShowOptions();
        };
        // An option whose content cannot be created is left out; ModuleCalls has reported it.
        _moduleOptions = new StackPanel { Spacing = 14, Margin = new Thickness(0, 12, 0, 0) };
        foreach (var option in HostModules.ActiveCatalog.FileTranscriptionOptions)
            if (ModuleCalls.Get("file-transcription-option", option.Id, option.CreateContent, AppDiagnostics.WriteFailure) is { } content) _moduleOptions.Children.Add(content);
        _moduleOptions.Visibility = Visible(_moduleOptions.Children.Count > 0);
        _optionTiles = new Grid { ColumnSpacing = 12, Children = { _speakerTile, _liveTile } };
        _optionTiles.ColumnDefinitions.Add(new()); _optionTiles.ColumnDefinitions.Add(new());
        _optionTiles.RowDefinitions.Add(new() { Height = GridLength.Auto }); _optionTiles.RowDefinitions.Add(new() { Height = GridLength.Auto });
        // In line with the words above, not with the icon.
        return _options = new StackPanel { Margin = new Thickness(28, 2, 0, 14), Children = { _optionTiles, _moduleOptions } };
    }

    private void ShowOptions()
    {
        if (!_built || _session is not { } session || _recorderPreferences is not { } preferences) return;
        _options.Visibility = Visible(!_running);
        if (_running) return;
        var speakers = Speakers is not null;
        _speakerTile.Visibility = Visible(speakers);
        // One below the other when there is no room beside each other.
        var beside = speakers && !_stacked;
        _optionTiles.RowSpacing = speakers && _stacked ? 8 : 0;
        Grid.SetColumnSpan(_speakerTile, beside ? 1 : 2); Grid.SetColumnSpan(_liveTile, beside ? 1 : 2);
        Grid.SetColumn(_liveTile, beside ? 1 : 0); Grid.SetRow(_liveTile, beside || !speakers ? 0 : 1);
        _showing = true;
        if (speakers) ShowSpeakerOption(session);
        var texts = _textsSwitch.IsOn;
        _liveTile.Show(texts && preferences.Current.ShowTextWhileRecording, texts, !texts ? Loc.T("Only with “Transcribe after stopping”")
            : session.TranscriptionService is { } twice ? Loc.T("{0} then receives the sound twice, because the complete text comes after stopping.", twice.Name) : Loc.T("The complete text comes after stopping"));
        _showing = false;
    }

    private void ShowSpeakerOption(LocalDictationSession session)
    {
        var (option, setup, state) = (SpeakerOption, session.SpeakerSetup, session.SpeakerSetup.State);
        var on = option.IsActive || state.IsRunning && _speakersWanted;
        // The organization says no before anything is loaded, and what is on can always be turned off.
        var refused = !option.NeedsAccess && !on ? session.SpeakerSetupRefusal : null;
        var about = refused ?? (option.NeedsAccess || on && setup.Need == FeaturePluginNeed.Nothing ? Loc.T("Shows who said what") : setup.Need switch
        {
            FeaturePluginNeed.Plugin => Loc.T("Shows who said what. Downloads {0} the first time", LocalDictationSession.SpeakerPluginSize),
            // Whether the model is there is only known once the plugin runs.
            FeaturePluginNeed.TurnedOn => Loc.T("Shows who said what. Downloads up to {0} the first time", LocalDictationSession.SpeakerModelSize),
            FeaturePluginNeed.Model => Loc.T("Shows who said what. Downloads {0} the first time", option.DownloadSize ?? LocalDictationSession.SpeakerModelSize),
            _ => Loc.T("Shows who said what")
        });
        ToolTipService.SetToolTip(_speakerTile, Loc.T("Shows who said what, once the text is there. On this PC."));
        _speakerTile.Tagged = option.NeedsAccess;
        if (!option.NeedsAccess && state.IsRunning) { _speakerTile.Working(SetupWords(session, withSize: true), state.Progress, session.SpeakerModelRests && state.Stage == FeaturePluginStage.Downloading); return; }
        if (!option.NeedsAccess && state is { Stage: FeaturePluginStage.Failed, Error: { } error }) { _speakerTile.Failed(on, error); return; }
        _speakerTile.Show(on, refused is null, about);
    }

    private void ChangeSpeakers(bool on)
    {
        if (Speakers is not { } speakers || _session is not { } session) return;
        if (SpeakerOption.NeedsAccess) { if (on) Call("access", speakers.ShowAccess); return; }
        var setup = session.SpeakerSetup;
        if (!on)
        {
            _speakersWanted = false;
            if (setup.State.IsRunning && _speakerWishes.Count == 0) setup.Cancel();
            TurnSpeakersOn(false);
            return;
        }
        if (session.SpeakerSetupRefusal is { } refusal) { Notify(refusal); return; }
        var need = setup.Need;
        _speakersWanted = need is FeaturePluginNeed.Plugin or FeaturePluginNeed.TurnedOn;
        if (!_speakersWanted) TurnSpeakersOn(true);
        if (need != FeaturePluginNeed.Nothing) SetUpSpeakers();
    }

    // Left on, the next recording would start the download again.
    private void CancelSpeakerSetup()
    {
        _speakersWanted = false;
        _session?.SpeakerSetup.Cancel();
        TurnSpeakersOn(false);
        ShowOptions();
    }

    // The model ---------------------------------------------------------------------------

    // The name of the model in the sentence about it opens the list to choose another one.
    private HandCursorButton BuildModelChoice()
    {
        _textsModelName = Look.Text("", 13, "AccentBrush"); _textsModelName.TextWrapping = TextWrapping.NoWrap; _textsModelName.TextTrimming = TextTrimming.CharacterEllipsis;
        _textsModelName.FontWeight = FontWeights.SemiBold;
        var chevron = new TypeWhisperGlyph { Kind = "chevron-down", Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush("AccentBrush") };
        var line = new Grid { ColumnSpacing = 6 };
        line.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) }); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(chevron, 1); line.Children.Add(_textsModelName); line.Children.Add(chevron);
        _textsModel = Look.Button("", "QuietButtonStyle");
        _textsModel.Content = line; _textsModel.MinHeight = 24; _textsModel.MinWidth = 0; _textsModel.CornerRadius = new CornerRadius(6);
        // The name begins where a word would begin; only its ground reaches further.
        _textsModel.Padding = new Thickness(6, 2, 6, 3); _textsModel.Margin = new Thickness(-6, -4, 0, -4);
        _textsModel.HorizontalAlignment = HorizontalAlignment.Left; _textsModel.VerticalAlignment = VerticalAlignment.Center;
        _textsModel.Click += (_, _) => OfferModels(_textsModel.FocusState == FocusState.Keyboard);
        AutomationProperties.SetAutomationId(_textsModel, "RecorderModel");
        return _textsModel;
    }

    // Says a sentence with the name of the model, which is a button from there on.
    private void SayModel(string sentence, string? name)
    {
        var at = name is null ? -1 : sentence.IndexOf(name, StringComparison.Ordinal);
        _textsHow.Text = at > 0 ? sentence[..at].TrimEnd() : at < 0 ? sentence : "";
        _textsHow.Visibility = Visible(_textsHow.Text.Length > 0);
        _textsModelName.Text = at < 0 ? "" : sentence[at..];
        _textsModel.Visibility = Visible(at >= 0);
        AutomationProperties.SetName(_textsModel, Loc.T("Model: {0}", _textsModelName.Text));
        ToolTipService.SetToolTip(_textsModel, _textsModelName.Text);
    }

    // As the lists call it, without the name of the plugin.
    private static string ModelName(LocalDictationSession session) =>
        SpeechModels.Used(session) is { } used && SpeechModels.Choices(session).FirstOrDefault(choice => choice.Id == used) is { } choice ? choice.Label : session.ActiveModelName;

    private void OfferModels(bool keyboard)
    {
        if (_session is not { } session || _libraryClosing || !_textsModel.IsLoaded) return;
        if (LocalDictationSession.TranscriptionSelectionLocked) { Notify(session.SelectionLockReason() ?? Loc.T("Managed by your organization")); return; }
        var picker = new ChoicePicker { ListWidth = 340 };
        picker.Configure(Loc.T("Model for recordings and dictation"), "packs", Loc.T("Model for recordings and dictation"));
        picker.SetOptions([.. SpeechModels.Choices(session), new Choice(AllModels, Loc.T("All models…"), Loc.T("Download, cloud keys, rewriting")) { Icon = "packs" }], SpeechModels.Used(session) ?? "");
        picker.SelectionChanged += id => _ = UseModelAsync(session, id);
        picker.OpenAt(_textsModel, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft }, keyboard);
    }

    private async Task UseModelAsync(LocalDictationSession session, string id)
    {
        if (id == AllModels) { ModelsRequested?.Invoke(); return; }
        if (_choosingModel || id.Split('\n', 3) is not [_, var provider, var model]) return;
        _choosingModel = true;
        ShowTexts();
        try { if (ModelTexts.Note(await SpeechModels.UseAsync(session, provider, model), false, ModelState.Loading) is { } error) Notify(error); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.model.failed", ex); Notify(ModelTexts.Failure(ModelTexts.Reason(ex))); }
        finally { _choosingModel = false; ShowTexts(); }
    }

    /// <summary>One option of the texts: what it does, and its switch or how far it is with getting ready.</summary>
    private sealed partial class OptionTile : UserControl
    {
        private readonly TextBlock _about = Look.Caption("");
        private readonly ToggleSwitch _switch = AppToggleSwitch.Create(false);
        private readonly ProgressBar _bar = new() { Maximum = 1, Margin = new Thickness(0, 5, 0, 2), Visibility = Visibility.Collapsed };
        private readonly HandCursorButton _again;
        private readonly Border? _tag;
        private readonly string _title;

        internal HandCursorButton Cancel { get; }
        internal event Action<bool>? Switched;
        internal event Action? CancelRequested, RetryRequested;

        internal OptionTile(string icon, string title, string? tag = null)
        {
            _title = title;
            IsTabStop = false;
            HorizontalContentAlignment = HorizontalAlignment.Stretch; VerticalContentAlignment = VerticalAlignment.Stretch;
            var name = Look.Text(title); name.FontWeight = FontWeights.SemiBold;
            _about.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetLiveSetting(_about, AutomationLiveSetting.Polite);
            _again = Look.Button(Loc.T("Try again"), "QuietButtonStyle", () => RetryRequested?.Invoke());
            _again.HorizontalAlignment = HorizontalAlignment.Left; _again.Margin = new Thickness(-10, 2, 0, -2); _again.Padding = new Thickness(10, 3, 10, 4); _again.MinHeight = 28; _again.Visibility = Visibility.Collapsed;
            Cancel = Look.Button(Loc.T("Cancel"), "QuietButtonStyle", () => CancelRequested?.Invoke());
            Cancel.MinHeight = 28; Cancel.Padding = new Thickness(10, 3, 10, 4); Cancel.Margin = new Thickness(0, 0, -4, 0); Cancel.VerticalAlignment = VerticalAlignment.Center; Cancel.Visibility = Visibility.Collapsed;
            _switch.Margin = new Thickness(0, 0, -6, 0);
            _switch.Toggled += (_, _) => Switched?.Invoke(_switch.IsOn);
            AutomationProperties.SetName(_switch, title);
            AutomationProperties.SetAutomationId(_switch, "Recorder" + (icon == "people" ? "Speakers" : "LiveText"));
            var words = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { name, _about, _bar, _again } };
            var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            if (tag is not null)
            {
                var label = Look.Text(tag, 12, "AccentBrush"); label.FontWeight = FontWeights.SemiBold; label.TextWrapping = TextWrapping.NoWrap;
                _tag = new Border { Child = label, Padding = new Thickness(8, 2, 8, 3), CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center, Background = Look.Brush("SelectionSurfaceBrush"), Visibility = Visibility.Collapsed };
                end.Children.Add(_tag);
            }
            end.Children.Add(Cancel); end.Children.Add(_switch);
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumn(words, 1); Grid.SetColumn(end, 2);
            row.Children.Add(new TypeWhisperGlyph { Kind = icon, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush("AccentBrush") });
            row.Children.Add(words); row.Children.Add(end);
            Content = new Border { Child = row, Padding = new Thickness(14, 8, 14, 9), CornerRadius = Look.ControlRadius, Background = Look.Brush("InkBrush"), BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0) };
        }

        /// <summary>Whether the option says beside its switch what it belongs to.</summary>
        internal bool Tagged
        {
            set
            {
                if (_tag is null) return;
                _tag.Visibility = Visible(value);
                AutomationProperties.SetName(_switch, value ? _title + ", " + ((TextBlock)_tag.Child).Text : _title);
            }
        }

        internal void Show(bool on, bool enabled, string about)
        {
            _switch.IsOn = on; _switch.IsEnabled = enabled;
            Say(about, "MutedBrush");
            Arrange(working: false, failed: false);
        }

        internal void Working(string words, double? progress, bool rests)
        {
            Say(words, "MutedBrush");
            _bar.IsIndeterminate = progress is not > 0 && !rests; _bar.Value = progress ?? 0; _bar.ShowPaused = rests;
            AutomationProperties.SetName(_bar, words);
            Arrange(working: true, failed: false);
        }

        internal void Failed(bool on, string error)
        {
            _switch.IsOn = on; _switch.IsEnabled = true;
            Say(error, "DangerBrush");
            Arrange(working: false, failed: true);
        }

        private void Say(string about, string brush)
        {
            if (_about.Text != about) { _about.Text = about; AutomationProperties.SetHelpText(_switch, about); }
            _about.Foreground = Look.Brush(brush);
        }

        // The focus goes on to what takes the place of the control that had it.
        private void Arrange(bool working, bool failed)
        {
            var (atSwitch, atCancel) = (_switch.FocusState, Cancel.FocusState != FocusState.Unfocused ? Cancel.FocusState : _again.FocusState);
            _bar.Visibility = Cancel.Visibility = Visible(working);
            _switch.Visibility = Visible(!working);
            _again.Visibility = Visible(failed);
            if (working && atSwitch != FocusState.Unfocused) Cancel.Focus(atSwitch);
            else if (!working && atCancel != FocusState.Unfocused && !(failed && _again.FocusState != FocusState.Unfocused)) _switch.Focus(atCancel);
        }
    }
}
