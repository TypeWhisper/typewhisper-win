using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The model that writes the finished text of a recording: the one for dictation, or one of its own. The text while a
// recording runs, files and the watched folder always use the one for dictation.
public sealed partial class RecorderView
{
    private const string AllModels = "all", DictationModel = "dictation";
    private readonly TaskCompletionSource _modelsKnown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private HandCursorButton _textsModel = null!;
    private TextBlock _textsModelName = null!;
    private bool _choosingModel;

    /// <summary>The start is over, so a model that is not there now is not there.</summary>
    internal void KnowModels() { if (_modelsKnown.TrySetResult() && _presented) RefreshCard(); }

    // The own model of recordings, if it can be used right now.
    private RecordingModel? OwnModel => _session is { } session && _recorderPreferences?.Current.TextModel is { } own && session.WhyNotReady(own) is null ? own : null;

    // The service that receives a recording for its finished text.
    private (string Id, string Name)? TextService => OwnModel is { } own ? _session!.ServiceOf(own) : _session?.TranscriptionService;

    // Why recordings use the model for dictation although another one is chosen, or null.
    private string? OwnModelNotice()
    {
        if (!_modelsKnown.Task.IsCompleted || _session is not { } session || _recorderPreferences?.Current is not { TextModel: { } own, TranscribeAfterStopping: true } chosen || session.WhyNotReady(own) is null) return null;
        var notice = Loc.T("“{0}” cannot be used right now. Recordings are transcribed with the model for dictation until it is back or you choose another one.", chosen.TextModelName ?? own.Model);
        return session.PolicyRefusal(own) is { } refusal ? notice + " " + refusal : notice;
    }

    // Transcribes a recording when its turn comes. Without a model for this one time it is the one chosen for recordings,
    // and when that is gone the one for dictation, which must not send anything the user was not asked about.
    private async Task<FileTranscriptionOutput> TranscribeTextAsync(string path, RecordingText text, IProgress<double> progress, CancellationToken ct)
    {
        var session = _session!;
        if (text.With is { } with) return await session.TranscribeRecordingAsync(path, text.AllowedService, progress, ct, with: with);
        await _modelsKnown.Task.WaitAsync(ct);
        var chosen = _recorderPreferences!.Current;
        if (OwnModel is { } own)
            try { return await session.TranscribeRecordingAsync(path, text.AllowedService, progress, ct, with: own); }
            // It went away before or while it was used.
            catch (InvalidOperationException ex) when (ex is not RecordingServiceNotAllowedException && !ct.IsCancellationRequested && session.WhyNotReady(own) is not null) { }
        else if (chosen.TextModel is null) return await session.TranscribeRecordingAsync(path, text.AllowedService, progress, ct);
        AppDiagnostics.Write("recording-text.own-model-missing");
        var result = await session.TranscribeRecordingAsync(path, text.AllowedService, progress, ct);
        var instead = Loc.T("“{0}” could not be used, so {1} wrote this text.", chosen.TextModelName ?? chosen.TextModel!.Model, result.DisplayName ?? result.Model);
        return result with { Warning = result.Warning is { Length: > 0 } warning ? instead + " · " + warning : instead };
    }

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
    private string TextModelName(LocalDictationSession session) =>
        OwnModel is { } own ? SpeechModels.Choice(session, own)?.Label ?? _recorderPreferences?.Current.TextModelName ?? own.Model : DictationModelName(session);

    private static string DictationModelName(LocalDictationSession session) =>
        SpeechModels.Used(session) is { } used && SpeechModels.Choices(session).FirstOrDefault(choice => choice.Id == used) is { } choice ? choice.Label : session.ActiveModelName;

    private void OfferModels(bool keyboard)
    {
        if (_session is not { } session || _libraryClosing || !_textsModel.IsLoaded || _recorderPreferences is not { } preferences) return;
        if (LocalDictationSession.TranscriptionSelectionLocked) { Notify(session.SelectionLockReason() ?? Loc.T("Managed by your organization")); return; }
        List<Choice> choices = [new(DictationModel, Loc.T("As for dictation"), session.IsReady ? DictationModelName(session) : "") { Icon = "microphone" }, .. SpeechModels.Choices(session)];
        var selected = DictationModel;
        if (preferences.Current is { TextModel: { } own } chosen)
        {
            if (SpeechModels.Choice(session, own) is { } there) selected = there.Id;
            else choices.Add(new(selected = SpeechModels.Id(own.Provider, own.Model), chosen.TextModelName ?? own.Model, Loc.T("Not available")));
        }
        choices.Add(new(AllModels, Loc.T("All models…"), Loc.T("Download, cloud keys, rewriting")) { Icon = "packs" });
        var picker = new ChoicePicker { ListWidth = 340 };
        picker.Configure(Loc.T("Model for recordings"), "packs", Loc.T("Model for recordings"));
        picker.SetOptions(choices, selected);
        picker.SelectionChanged += id => _ = UseModelAsync(session, choices.First(choice => choice.Id == id));
        picker.OpenAt(_textsModel, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft }, keyboard);
    }

    private async Task UseModelAsync(LocalDictationSession session, Choice choice)
    {
        if (choice.Id == AllModels) { ModelsRequested?.Invoke(); return; }
        if (_choosingModel || _recorderPreferences is not { } preferences) return;
        var own = choice.Id.Split('\n', 3) is [_, var provider, var model] ? new RecordingModel(provider, model) : null;
        if (own is null && choice.Id != DictationModel || own is not null && session.WhyNotReady(own) is not null) return;
        _choosingModel = true;
        try
        {
            var service = own is null ? session.TranscriptionService : session.ServiceOf(own);
            var allowed = service is { } known && preferences.Current is { ServiceAllowed: true } before && before.AskedService == known.Id;
            // What sends every recording somewhere is asked about before it is chosen.
            if (own is not null && service is { } asked && !allowed && !await ConfirmAsync(Loc.T("Send your recordings to {0}?", asked.Name),
                Loc.T("To write the text, {0} receives the sound of the whole recording, with the voices of everyone in it. Nothing is sent before you answer.", asked.Name))) return;
            var next = preferences.Current.WithTextModel(own, choice.Label, service?.Id);
            if (own is not null && service is { } yes) next = next.WithAnswer(yes.Id, true);
            if (preferences.Save(next) is { } error) Notify(error);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.model.failed", ex); Notify(ModelTexts.Failure(ModelTexts.Reason(ex))); }
        finally { _choosingModel = false; if (_presented) { RefreshCard(); _ = AskAboutServiceAsync(); } }
    }

    private async Task SwitchLiveTextAsync(bool on)
    {
        if (_recorderPreferences is not { } preferences || _session is not { } session) return;
        // Recordings with a model of their own say nothing about the service of the one for dictation.
        if (!on || preferences.Current.TextModel is null || await AllowDictationServiceAsync(session))
            if (preferences.Save(preferences.Current with { ShowTextWhileRecording = on }) is { } error) Notify(error);
        if (_presented) ShowOptions();
    }

    // Asks once whether the service of the model for dictation may receive what does not become the finished text of a recording.
    private async Task<bool> AllowDictationServiceAsync(LocalDictationSession session)
    {
        if (_recorderPreferences is not { } preferences || session.TranscriptionService is not { } service || preferences.Current.AllowsDictationService(service.Id)) return true;
        if (!await ConfirmAsync(Loc.T("Send sound to {0}?", service.Name),
            Loc.T("Your model for dictation belongs to {0}. It receives the files you add and, if the text is shown while recording, the sound of that recording. This applies to future recordings and files too.", service.Name))) return false;
        if (preferences.Save(preferences.Current with { DictationService = service.Id }) is { } error) Notify(error);
        return true;
    }

    // Files that are tried again with different models ask one after the other.
    private async Task<bool> ConfirmAsync(string title, string text)
    {
        while (_asking && !_libraryClosing) await Task.Delay(100);
        if (_libraryClosing) return false;
        _asking = true;
        try { return await Dialogs.ShowAsync(this, _confirmation = Dialogs.Confirmation(title, text, Loc.T("Send"))) == ContentDialogResult.Primary; }
        finally { _asking = false; _confirmation = null; }
    }
}
