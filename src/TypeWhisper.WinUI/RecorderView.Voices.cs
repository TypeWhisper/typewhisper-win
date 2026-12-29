using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using TypeWhisper.ModuleKit;
using TypeWhisper.Presentation;
using global::Windows.System;

namespace TypeWhisper.WinUI;

// Voices that are recognized again. A name that comes from a voice is only a suggestion until somebody agrees; until then
// it is in no copied and no saved text.
public sealed partial class RecorderView
{
    private static bool CanKnowVoices => Speakers is { } speakers && ModuleCalls.Get("speaker-texts.voices", speakers.Id, () => (object)speakers.CanKnowVoices, AppDiagnostics.WriteFailure) is true;

    private static IReadOnlyList<ModuleKnownVoice> KnownVoices => Ask<IReadOnlyList<ModuleKnownVoice>>("voices", speakers => speakers.Voices, []);

    // The name on the page. A suggested one has a question mark.
    private static TextBlock SpeakerLabel(ModuleSpeaker speaker)
    {
        if (speaker is not { Name: null, SuggestedName: { Length: > 0 } suggested }) return Look.Text(SpeakerName(speaker));
        var label = Look.Text("");
        label.Inlines.Add(new Run { Text = suggested });
        label.Inlines.Add(new Run { Text = "?", Foreground = Look.Brush("MutedBrush") });
        return label;
    }

    private static string ShownName(ModuleSpeaker speaker) => speaker is { Name: null, SuggestedName: { Length: > 0 } suggested } ? suggested + "?" : SpeakerName(speaker);

    // One question for each voice that seems to be known.
    private StackPanel? VoiceQuestions(RecordingItem item)
    {
        if (item.RecordId is not { } id || Speakers is not { } speakers || SpokenBy(item) is not { Parts.Count: > 0 } spoken) return null;
        var questions = new StackPanel { Spacing = 8 };
        foreach (var speaker in spoken.Speakers.Where(speaker => speaker is { Name: null, SuggestedName.Length: > 0 }))
        {
            var name = speaker.SuggestedName!;
            var words = Look.Text("");
            words.Inlines.Add(new Run { Text = Loc.T("Is this {0}?", name), FontWeight = FontWeights.SemiBold });
            words.Inlines.Add(new Run { Text = "   " + Loc.T("Recognized by voice"), FontSize = 13, Foreground = Look.Brush("MutedBrush") });
            var listen = Look.Button("", "SecondaryButtonStyle");
            ShowListening(false);
            var (start, end) = (TimeSpan.FromSeconds(speaker.SampleStart), TimeSpan.FromSeconds(Math.Max(speaker.SampleStart + 1, speaker.SampleEnd)));
            listen.Click += (_, _) => { if (_sampleMoved == Moved) StopAudioPlayback(); else _ = PlayAsync(item.Path, start, end, Moved); };
            var yes = Look.Button(Loc.T("Yes"), "PrimaryButtonStyle");
            var no = Look.Button(Loc.T("No"), "SecondaryButtonStyle");
            AutomationProperties.SetName(yes, Loc.T("Yes, this is {0}", name));
            AutomationProperties.SetName(no, Loc.T("No, this is not {0}", name));
            yes.Click += (_, _) => _ = AnswerAsync(true);
            no.Click += (_, _) => _ = AnswerAsync(false);
            foreach (var button in new[] { listen, yes, no }) { button.MinHeight = 30; button.MinWidth = 0; button.Padding = new Thickness(12, 3, 12, 4); }
            questions.Children.Add(Strip("signal", words, problem: false, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { listen, yes, no } }));

            void Moved(double share, bool playing) => ShowListening(playing);

            void ShowListening(bool playing)
            {
                if (listen.Content is FrameworkElement { Tag: bool shown } && shown == playing) return;
                listen.Content = new StackPanel { Tag = playing, Orientation = Orientation.Horizontal, Spacing = 8, Children =
                    { new TypeWhisperGlyph { Kind = playing ? "stop" : "run", Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center }, Look.Text(playing ? Loc.T("Stop") : Loc.T("Listen")) } };
                AutomationProperties.SetName(listen, playing ? Loc.T("Stop") : Loc.T("Listen to this voice"));
            }

            async Task AnswerAsync(bool right)
            {
                if (!yes.IsEnabled) return;
                yes.IsEnabled = no.IsEnabled = false;
                if (_sampleMoved == Moved) StopAudioPlayback();
                var saved = false;
                try { saved = await speakers.AnswerSuggestionAsync(id, speaker.Id, right, item.Path); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.voices.answer-failed", ex); }
                if (saved) return;
                yes.IsEnabled = no.IsEnabled = true;
                Notify(Loc.T("The answer could not be saved."));
            }
        }
        return questions.Children.Count > 0 ? questions : null;
    }

    // Asks for the voice below a name. What is stored is said when somebody turns it on, before anything is stored.
    private static (FrameworkElement? Row, Func<bool> Remembers) VoiceChoice(ModuleSpeaker speaker, FrameworkElement onlyHere)
    {
        if (!speaker.SpeaksEnough || speaker.IsKnownVoice || !CanKnowVoices) return (null, () => false);
        var toggle = AppToggleSwitch.Create(false);
        AutomationProperties.SetName(toggle, Loc.T("Recognize this voice"));
        AutomationProperties.SetAutomationId(toggle, "RecorderKnowVoice");
        var row = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 0, -6, 0) };
        row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var title = Look.Text(Loc.T("Recognize this voice")); title.FontWeight = FontWeights.SemiBold;
        Grid.SetColumn(toggle, 1);
        row.Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, Look.Caption(Loc.T("Suggests the name in later recordings")) } });
        row.Children.Add(toggle);
        var stored = Look.Text("", 13);
        stored.Inlines.Add(new Run { Text = Loc.T("What is stored:") + " ", FontWeight = FontWeights.SemiBold });
        stored.Inlines.Add(new Run { Text = Loc.T("the name and a voice print, only on this PC. No sound. It is not synced, backed up or sent to a service, and you can delete it at any time. Please ask the person first.") });
        var note = Note(stored); note.Visibility = Visibility.Collapsed;
        toggle.Toggled += (_, _) => { note.Visibility = Visible(toggle.IsOn); onlyHere.Visibility = Visible(!toggle.IsOn); };
        return (new StackPanel { Spacing = 10, Children = { row, note } }, () => toggle.IsOn);
    }

    private static Border Note(TextBlock words) => new()
    {
        Child = words, Padding = new Thickness(12, 9, 12, 10), CornerRadius = Look.ControlRadius, Background = Look.HighContrast ? null : Look.Brush("SelectionSurfaceBrush"),
        BorderBrush = Look.Brush("AccentBrush"), BorderThickness = new Thickness(Look.HighContrast ? 1 : 0)
    };

    // Learning can take a moment, so nobody waits for it in front of an open field.
    private async Task RememberVoiceAsync(IModuleSpeakerTexts speakers, string recordId, string speakerId, string name, string path)
    {
        string? problem;
        try { problem = await speakers.RememberVoiceAsync(recordId, speakerId, name, path); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.voices.remember-failed", ex); problem = Loc.T("The voice could not be remembered."); }
        if (!_libraryClosing) Notify(problem ?? Loc.T("This voice is recognized in later recordings."));
    }

    // The known voices --------------------------------------------------------------------

    private static string VoiceCount() => KnownVoices.Count switch { 0 => Loc.T("None yet"), 1 => Loc.T("1 voice"), var many => Loc.T("{0} voices", many) };

    private static string LearnedFrom(ModuleKnownVoice voice)
    {
        if (voice.IsOutdated) return Loc.T("Not recognized right now. Name this voice once more in a recording.");
        var minutes = (int)Math.Round(voice.LearnedSeconds / 60);
        var speech = voice.LearnedSeconds < 60 ? Loc.T("{0} seconds", (int)Math.Round(voice.LearnedSeconds)) : minutes == 1 ? Loc.T("1 minute") : Loc.T("{0} minutes", minutes);
        return voice.Recordings switch
        {
            0 => Loc.T("Learned from {0} of speech", speech), 1 => Loc.T("Learned from {0} of speech in 1 recording", speech),
            var many => Loc.T("Learned from {0} of speech in {1} recordings", speech, many)
        };
    }

    private async Task ShowVoicesAsync()
    {
        if (Speakers is not { } speakers || _libraryClosing) return;
        var rows = new StackPanel();
        var foot = new Grid { ColumnSpacing = 12, MinHeight = 36 };
        var dialog = new ContentDialog { Title = Loc.T("Known voices"), DefaultButton = ContentDialogButton.None };
        dialog.Content = new StackPanel
        {
            Spacing = 14, Width = 460, Children =
            {
                Look.Caption(Loc.T("Their names are suggested in new recordings.")),
                new ScrollViewer { Content = rows, MaxHeight = 320, Padding = new Thickness(0, 0, 14, 0), Margin = new Thickness(0, 0, -14, 0), HorizontalScrollMode = ScrollMode.Disabled },
                Note(Look.Text(Loc.T("Voice prints stay on this PC. They contain no sound and are not synced, backed up or sent to a service. Names in your recordings stay when you delete a voice."), 13)),
                foot
            }
        };
        Fill();
        ShowFoot();
        _confirmation = dialog;
        try { await Dialogs.ShowAsync(this, dialog); }
        finally { _confirmation = null; }

        void Fill()
        {
            rows.Children.Clear();
            var voices = KnownVoices;
            if (voices.Count == 0) rows.Children.Add(Look.Text(Loc.T("No voices yet. Give a speaker in a recording a name and turn on “Recognize this voice”.")));
            foreach (var voice in voices)
            {
                if (rows.Children.Count > 0) rows.Children.Add(new Border { Height = 1, Background = Look.Brush("HairlineBrush") });
                rows.Children.Add(VoiceRow(voice));
            }
        }

        Grid VoiceRow(ModuleKnownVoice voice)
        {
            var row = new Grid { ColumnSpacing = 14, MinHeight = 60 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new Border
            {
                Width = 34, Height = 34, CornerRadius = Look.TileRadius, Background = Look.Brush("SurfaceBrush"), VerticalAlignment = VerticalAlignment.Center,
                Child = new TypeWhisperGlyph { Kind = "signal", Width = 16, Height = 16, Foreground = Look.Brush("AccentBrush") }
            });
            // The field or the question that is open in the row.
            UIElement? open = null;
            Rest();
            return row;

            void Put(FrameworkElement middle, params UIElement[] end)
            {
                while (row.Children.Count > 1) row.Children.RemoveAt(1);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                foreach (var part in end) actions.Children.Add(part);
                middle.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(middle, 1); Grid.SetColumn(actions, 2);
                row.Children.Add(middle); row.Children.Add(actions);
            }

            void Rest(bool focus = false)
            {
                var name = Look.Text(voice.Name); name.FontWeight = FontWeights.SemiBold; name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis;
                var rename = Look.Button(Loc.T("Rename"), "QuietButtonStyle", Rename);
                AutomationProperties.SetName(rename, Loc.T("Rename {0}", voice.Name));
                var delete = Look.Button("", "IconButtonStyle", Ask);
                delete.Content = new TypeWhisperGlyph { Kind = "delete", Width = 16, Height = 16 };
                AutomationProperties.SetName(delete, Loc.T("Delete the voice of {0}", voice.Name)); ToolTipService.SetToolTip(delete, Loc.T("Delete"));
                Put(new StackPanel { Spacing = 2, Children = { name, Look.Caption(LearnedFrom(voice)) } }, rename, delete);
                open = null;
                if (focus) FocusOnce(rename);
            }

            void Rename()
            {
                var name = new TextBox { Text = voice.Name, MaxLength = 100, IsSpellCheckEnabled = false };
                AutomationProperties.SetName(name, Loc.T("Name of the speaker"));
                var save = Look.Button(Loc.T("Save"), "PrimaryButtonStyle");
                save.Click += (_, _) => _ = SaveAsync();
                name.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; _ = SaveAsync(); } else if (e.Key == VirtualKey.Escape) { e.Handled = true; Rest(focus: true); } };
                Put(name, save, Look.Button(Loc.T("Cancel"), "SecondaryButtonStyle", () => Rest(focus: true)));
                open = name;
                name.Loaded += (_, _) => { name.Focus(FocusState.Programmatic); name.SelectAll(); };

                async Task SaveAsync()
                {
                    var wanted = name.Text.Trim();
                    if (wanted.Length == 0 || !save.IsEnabled) return;
                    if (wanted == voice.Name) { Rest(focus: true); return; }
                    save.IsEnabled = false;
                    if (await DoAsync(() => speakers.RenameVoiceAsync(voice.Id, wanted))) 
                    {
                        voice = voice with { Name = wanted };
                        // The row can have been left meanwhile, and show something newer.
                        if (open is null || open == name) Rest(focus: open == name);
                    }
                    else save.IsEnabled = true;
                }
            }

            void Ask()
            {
                var keep = Look.Button(Loc.T("Cancel"), "SecondaryButtonStyle", () => Rest(focus: true));
                Put(Look.Text(Loc.T("Delete the voice of {0}?", voice.Name)), Look.Button(Loc.T("Delete"), "DestructiveConfirmButtonStyle", () => _ = ForgetAsync(voice.Id)), keep);
                open = keep;
                FocusOnce(keep);
            }
        }

        void ShowFoot(bool asks = false)
        {
            foot.Children.Clear();
            var end = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
            if (asks)
            {
                var question = Look.Text(Loc.T("Delete all voices?")); question.VerticalAlignment = VerticalAlignment.Center;
                var keep = Look.Button(Loc.T("Cancel"), "SecondaryButtonStyle", () => ShowFoot());
                end.Children.Add(Look.Button(Loc.T("Delete all"), "DestructiveConfirmButtonStyle", () => _ = ForgetAsync(null))); end.Children.Add(keep);
                foot.Children.Add(question); foot.Children.Add(end);
                FocusOnce(keep);
                return;
            }
            if (KnownVoices.Count > 0)
            {
                var all = Look.Button("", "SecondaryButtonStyle", () => ShowFoot(asks: true));
                var words = Look.Text(Loc.T("Delete all voices…"), "DangerBrush"); words.FontWeight = FontWeights.SemiBold;
                all.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { new TypeWhisperGlyph { Kind = "delete", Width = 14, Height = 14, Foreground = Look.Brush("DangerBrush") }, words } };
                all.HorizontalAlignment = HorizontalAlignment.Left;
                AutomationProperties.SetName(all, words.Text);
                foot.Children.Add(all);
            }
            var done = Look.Button(Loc.T("Done"), "PrimaryButtonStyle", dialog.Hide);
            end.Children.Add(done); foot.Children.Add(end);
            FocusOnce(done);
        }

        async Task ForgetAsync(string? voiceId)
        {
            await DoAsync(() => speakers.ForgetVoicesAsync(voiceId));
            Fill();
            ShowFoot();
        }

        async Task<bool> DoAsync(Func<Task<bool>> change)
        {
            var done = false;
            try { done = await change(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.voices.change-failed", ex); }
            if (!done) Notify(Loc.T("The voices could not be changed."));
            return done;
        }

        static void FocusOnce(Control part)
        {
            part.Loaded += Now;
            void Now(object sender, RoutedEventArgs e) { part.Loaded -= Now; part.Focus(FocusState.Programmatic); }
        }
    }
}
