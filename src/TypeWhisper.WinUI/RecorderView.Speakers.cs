using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Core.Models;
using TypeWhisper.ModuleKit;
using TypeWhisper.Presentation;
using global::Windows.System;
using global::Windows.UI;

namespace TypeWhisper.WinUI;

// Who said what. A module tells the speakers apart and keeps them; without one, nothing of this is there. The text is
// complete before, and stays as it is when this does not work.
public sealed partial class RecorderView
{
    private static IModuleSpeakerTexts? Speakers => HostModules.ActiveCatalog.SpeakerTexts;
    // The speakers of the open entry. The text is null when there are none to read.
    private (string RecordId, ModuleSpeakerText? Text)? _spoken;
    private int _speakerReading;
    private TextBlock? _speakerShare;
    private ProgressBar? _speakerBar;

    private void ConnectSpeakers()
    {
        if (Speakers is { } speakers) Call("observe", () => speakers.ObserveChanges(id => DispatcherQueue.Enqueue(() => SpeakersChanged(id))));
    }

    private static void Call(string what, Action call) => ModuleCalls.Run("speaker-texts." + what, Speakers?.Id ?? "", call, AppDiagnostics.WriteFailure);

    private static T Ask<T>(string what, Func<IModuleSpeakerTexts, T> call, T otherwise) where T : class =>
        Speakers is not { } speakers ? otherwise : ModuleCalls.Get("speaker-texts." + what, speakers.Id, () => call(speakers), AppDiagnostics.WriteFailure) ?? otherwise;

    private static ModuleSpeakerOption SpeakerOption => Ask("option", speakers => speakers.Option, new ModuleSpeakerOption(false));

    private static ModuleSpeakerState SpeakersOf(string? recordId) => recordId is null ? new() : Ask("state", speakers => speakers.StateOf(recordId), new ModuleSpeakerState());

    private string? OpenedRecord => _openedPath is { } path && Find(path) is { State: RecordingState.Ready, RecordId: { } id } ? id : null;

    private void SpeakersChanged(string? recordId)
    {
        if (_libraryClosing) return;
        if (recordId is null)
        {
            ShowOptions();
            if (_presented) ShowTexts();
            // What is shown stays until it is known whether it is still right. Most of these changes are about something else.
            if (Speakers is not null && OpenedRecord is { } opened) _ = ReadSpeakersAsync(opened); else { _speakerReading++; _spoken = null; }
            QueueList();
            return;
        }
        if (recordId != OpenedRecord)
        {
            // It is read again when somebody opens it.
            if (_spoken?.RecordId == recordId) { _speakerReading++; _spoken = null; }
            return;
        }
        // Progress comes often and only moves the bar.
        if (SpeakersOf(recordId) is { IsRunning: true } state && _speakerBar is { IsLoaded: true }) { ShowSpeakerProgress(state); return; }
        _ = ReadSpeakersAsync(recordId);
    }

    // Draws the entry once its speakers are read, so that the text does not jump.
    private async Task ReadSpeakersAsync(string recordId)
    {
        var reading = ++_speakerReading;
        var text = await ReadAsync(recordId);
        if (reading != _speakerReading || _libraryClosing) return;
        // The same speakers with the same words need no new drawing. Whether they are being told apart can have changed all the same.
        if (text is null || _spoken is not { Text: { } shown } known || known.RecordId != recordId || !Same(shown, text)) _spoken = (recordId, text);
        QueueList();

        static bool Same(ModuleSpeakerText one, ModuleSpeakerText other) => one.Speakers.SequenceEqual(other.Speakers) && one.Parts.SequenceEqual(other.Parts) && one.Heard.SequenceEqual(other.Heard);
    }

    private static async Task<ModuleSpeakerText?> ReadAsync(string recordId)
    {
        if (Speakers is not { } speakers || !SpeakersOf(recordId).IsKnown) return null;
        try { return await speakers.ReadAsync(recordId); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.speakers.read-failed", ex); return null; }
    }

    // The speakers to show with this entry, or null when there are none.
    private ModuleSpeakerText? SpokenBy(RecordingItem item)
    {
        if (item is not { State: RecordingState.Ready, RecordId: { } id } || Speakers is null) return null;
        if (_spoken is { } known && known.RecordId == id) return known.Text;
        _spoken = (id, null);
        if (SpeakersOf(id).IsKnown) _ = ReadSpeakersAsync(id);
        return null;
    }

    // What the row of the open entry depends on besides the entry. Progress moves only the bar.
    private object? SpeakerLook(RecordingItem item) => item.RecordId is not { } id || Speakers is null ? null : (SpokenBy(item), SpeakersOf(id) with { Progress = null }, SpeakerSetupLook(id));

    private static string SpeakerName(ModuleSpeaker speaker) => speaker.Name ?? Loc.T("Speaker {0}", speaker.Number);

    private static string SpokenText(ModuleSpeakerText text)
    {
        var names = text.Speakers.ToDictionary(speaker => speaker.Id, SpeakerName);
        return string.Join("\n\n", text.Parts.Select(part => names.GetValueOrDefault(part.SpeakerId, "") + ": " + part.Text));
    }

    // The text as it is copied and saved: with the speakers, when they are known.
    private async Task<string> WordsOfAsync(RecordingItem item)
    {
        var text = _spoken is { Text: { } shown } known && known.RecordId == item.RecordId ? shown : item.RecordId is { } id ? await ReadAsync(id) : null;
        return text is { Parts.Count: > 0 } ? SpokenText(text) : item.Text;
    }

    // The open entry ----------------------------------------------------------------------

    // How far it is, or why there are no speakers. Null when there is nothing to say.
    private FrameworkElement? SpeakerNotice(RecordingItem item)
    {
        (_speakerBar, _speakerShare) = (null, null);
        if (item.RecordId is not { } id || Speakers is not { } speakers) return null;
        if (SpeakerSetupNotice(id) is { } setup) return setup;
        var state = SpeakersOf(id);
        if (state.IsRunning)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new() { MaxWidth = 220 }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            _speakerShare = Look.Text("", 13, "MutedBrush"); _speakerShare.TextWrapping = TextWrapping.NoWrap; _speakerShare.VerticalAlignment = VerticalAlignment.Center;
            _speakerBar = new ProgressBar { Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
            var stop = Look.Button(Loc.T("Stop"), "QuietButtonStyle", () => Call("cancel", () => speakers.Cancel(id)));
            stop.MinHeight = 28; stop.Padding = new Thickness(10, 2, 10, 3); stop.Margin = new Thickness(0, 0, -10, 0);
            AutomationProperties.SetName(stop, Loc.T("Stop telling speakers apart"));
            Grid.SetColumn(_speakerBar, 1); Grid.SetColumn(stop, 3);
            row.Children.Add(_speakerShare); row.Children.Add(_speakerBar); row.Children.Add(stop);
            ShowSpeakerProgress(state);
            return row;
        }
        if (state.Problem is { Length: > 0 } problem && !state.IsKnown)
        {
            var words = Look.Text(Loc.T("The speakers were not recognized. The text is complete.") + "\n" + problem, 13);
            return Strip("info", words, problem: state.CanDetect, state.CanDetect ? Look.Button(Loc.T("Try again"), "SecondaryButtonStyle", () => TellApart(id, item.Path)) : null);
        }
        if (SpokenBy(item) is not { Speakers.Count: > 0, Parts.Count: 0 } untimed) return null;
        return state.CanDetect
            ? Strip("info", Look.Text(Loc.T("{0} speakers were recognized. The times of the words are still missing.", untimed.Speakers.Count), 13), problem: false,
                Look.Button(Loc.T("Find out who said what"), "SecondaryButtonStyle", () => TellApart(id, item.Path)))
            : Strip("info", Look.Text(Loc.T("{0} speakers were recognized, but this model gives no times. Nobody knows which words are whose.", untimed.Speakers.Count), 13), problem: false,
                Look.Button(Loc.T("Show speakers…"), "SecondaryButtonStyle", () => CorrectSpeakers(id)));
    }

    private bool CanTellApart(ModuleSpeakerState state, string path) =>
        !state.IsKnown && (state.CanDetect || !state.IsRunning && state.Problem is null && SpeakersCanBeSetUp && System.IO.File.Exists(path));

    // What can be done about the speakers, right above the text. Null when there is nothing.
    private HandCursorButton? SpeakerAction(RecordingItem item)
    {
        if (item.RecordId is not { } id || Speakers is null) return null;
        var button = SpokenBy(item) is { Parts.Count: > 0 } ? Marked("people", Loc.T("Correct speakers…"), "SecondaryButtonStyle", () => CorrectSpeakers(id))
            : CanTellApart(SpeakersOf(id), item.Path) ? Marked("people", Loc.T("Tell speakers apart"), "SecondaryButtonStyle", () => TellApart(id, item.Path)) : null;
        button?.HorizontalAlignment = HorizontalAlignment.Left;
        return button;
    }

    private void ShowSpeakerProgress(ModuleSpeakerState state)
    {
        if (_speakerBar is null || _speakerShare is null) return;
        var percent = (int)((state.Progress ?? 0) * 100);
        _speakerBar.IsIndeterminate = percent == 0;
        _speakerBar.Value = state.Progress ?? 0;
        _speakerShare.Text = (state.IsDownloading, percent) switch
        {
            (true, 0) => Loc.T("Downloading the speaker model…"), (true, _) => Loc.T("Downloading the speaker model, {0}%", percent),
            (_, 0) => Loc.T("Telling speakers apart…"), _ => Loc.T("Telling speakers apart, {0}%", percent)
        };
        AutomationProperties.SetName(_speakerBar, _speakerShare.Text);
    }

    private static void CorrectSpeakers(string recordId) { if (Speakers is { } speakers) Call("open", () => speakers.Open(recordId)); }

    private void TellApart(string recordId, string path)
    {
        if (Speakers is not { } speakers) return;
        if (SpeakersCanBeSetUp) { _speakerWishes[recordId] = path; SetUpSpeakers(); QueueList(); return; }
        _ = RunAsync();

        async Task RunAsync()
        {
            try { await speakers.DetectAsync(recordId, path); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.speakers.detect-failed", ex); Notify(Loc.T("The speakers were not recognized. The text is complete.")); }
        }
    }

    // The text by speaker, as much of it as the page shows of any long text.
    private Grid SpokenParts(RecordingItem item, ModuleSpeakerText text, out bool cut)
    {
        var grid = new Grid { ColumnSpacing = 18, RowSpacing = 10 };
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(SpeakerWidth) }); grid.ColumnDefinitions.Add(new());
        var speakers = text.Speakers.Select((speaker, index) => (speaker, index)).ToDictionary(entry => entry.speaker.Id);
        var shown = 0;
        cut = false;
        var marked = new Border { CornerRadius = Look.ControlRadius, Margin = new Thickness(-10, -5, 0, -5), Background = SpokenBrush(), Visibility = Visibility.Collapsed };
        if (Look.HighContrast) (marked.Background, marked.BorderBrush, marked.BorderThickness) = (null, Look.Brush("TextBrush"), new Thickness(1));
        Grid.SetColumnSpan(marked, 2);
        grid.Children.Add(marked);
        var starts = new List<double>();
        // The parts one after the other are the text the times belong to.
        var times = new Lazy<SpokenTimes>(() => SpokenTimes.Of(string.Join('\n', text.Parts.Select(part => part.Text)), [.. text.Heard.Select(word => new TranscriptionSegment(word.Text, word.StartSeconds, word.EndSeconds))]));
        var before = 0;
        var blocks = new List<(int From, SpokenBlock Words)>();
        SpokenBlock? speaks = null;
        var named = new HashSet<string>();
        foreach (var part in text.Parts)
        {
            if (!_wholeText && shown > LongText) { cut = true; break; }
            // One person can speak for an hour.
            var room = LongText + 2_000 - shown;
            cut = !_wholeText && part.Text.Length > room;
            var said = !cut ? part.Text : part.Text[..(part.Text.LastIndexOf(' ', room) is > 0 and var end ? end : room)] + " …";
            shown += part.Text.Length;
            starts.Add(part.StartSeconds);
            var row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            if (speakers.TryGetValue(part.SpeakerId, out var entry))
            {
                var who = SpeakerHead(item, entry.speaker, entry.index, part.StartSeconds, first: named.Add(part.SpeakerId));
                Grid.SetRow(who, row);
                grid.Children.Add(who);
            }
            var from = before;
            before += part.Text.Length + 1;
            var words = new SpokenBlock(this, item.Path, said, times, from, TimeSpan.FromSeconds(part.StartSeconds));
            blocks.Add((from, words));
            Grid.SetRow(words.Text, row); Grid.SetColumn(words.Text, 1);
            grid.Children.Add(words.Text);
            if (cut) break;
        }
        _showSpoken = time =>
        {
            // The word says best whose turn it is.
            var said = time is { } heard ? times.Value.WordAt(heard) : null;
            var place = said?.Last;
            var word = place is { } at ? blocks.FindLastIndex(block => block.From <= at) : -1;
            if (word >= 0 && (word < blocks.Count - 1 || place < blocks[word].From + text.Parts[word].Text.Length))
            {
                if (speaks != blocks[word].Words) { speaks?.Mark(null, null); speaks = blocks[word].Words; }
                speaks.Mark(null, (Math.Max(0, said!.Value.First - blocks[word].From), said.Value.Last - blocks[word].From));
                Grid.SetRow(marked, word);
                marked.Visibility = Visibility.Visible;
                return;
            }
            speaks?.Mark(null, null); speaks = null;
            // Somebody can begin before the one who spoke before has ended.
            var now = -1;
            for (var index = 0; index < starts.Count; index++) if (starts[index] <= time?.TotalSeconds && (now < 0 || starts[index] >= starts[now])) now = index;
            // The rest of a text that is not shown whole is somewhere behind.
            if (now < 0 || now == starts.Count - 1 && starts.Count < text.Parts.Count && text.Parts[starts.Count].StartSeconds <= time?.TotalSeconds) { marked.Visibility = Visibility.Collapsed; return; }
            Grid.SetRow(marked, now);
            marked.Visibility = Visibility.Visible;
        };
        return grid;
    }

    private double SpeakerWidth => ActualWidth is > 0 and < 720 ? 104 : 136;

    // Who speaks, and where: a click goes there. The pencil gives a name; it stands beside the first part of a speaker, and
    // beside the others while somebody is there.
    private Grid SpeakerHead(RecordingItem item, ModuleSpeaker speaker, int index, double start, bool first)
    {
        var head = new Grid { VerticalAlignment = VerticalAlignment.Top, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new());
        var jump = SpeakerButton(item, speaker, index, start);
        jump.MaxWidth = SpeakerWidth - 18;
        var name = Look.Button("", "IconButtonStyle");
        name.Content = new TypeWhisperGlyph { Kind = "edit", Width = 13, Height = 13, Foreground = Look.Brush("MutedBrush") };
        name.Padding = new Thickness(0); name.Width = name.Height = 26; name.MinWidth = name.MinHeight = 0; name.VerticalAlignment = VerticalAlignment.Top; name.HorizontalAlignment = HorizontalAlignment.Left;
        AutomationProperties.SetName(name, Loc.T("Rename {0}", SpeakerName(speaker)));
        ToolTipService.SetToolTip(name, Loc.T("Who is this?"));
        name.Click += (_, _) => AskWho(name, item, speaker);
        Grid.SetColumn(name, 1);
        head.Children.Add(jump); head.Children.Add(name);
        if (first) return head;
        var (over, focused) = (false, false);
        Show();
        head.PointerEntered += (_, _) => { over = true; Show(); };
        head.PointerExited += (_, _) => { over = false; Show(); };
        head.GotFocus += (_, _) => { focused = true; Show(); };
        head.LostFocus += (_, _) => { focused = false; Show(); };
        return head;

        void Show() => name.Opacity = over || focused ? 1 : 0;
    }

    private HandCursorButton SpeakerButton(RecordingItem item, ModuleSpeaker speaker, int index, double start)
    {
        var name = SpeakerLabel(speaker); name.FontWeight = FontWeights.SemiBold; name.TextWrapping = TextWrapping.NoWrap; name.TextTrimming = TextTrimming.CharacterEllipsis;
        var time = Look.Text(RecordingList.Clock(TimeSpan.FromSeconds(Math.Floor(start))), 12, "MutedBrush"); time.FontWeight = FontWeights.Normal;
        var face = new Grid { ColumnSpacing = 8 };
        face.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); face.ColumnDefinitions.Add(new());
        face.RowDefinitions.Add(new() { Height = GridLength.Auto }); face.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Fill = SpeakerColor(index) };
        Grid.SetColumn(name, 1); Grid.SetColumn(time, 1); Grid.SetRow(time, 1);
        face.Children.Add(dot); face.Children.Add(name); face.Children.Add(time);
        var button = new HandCursorButton
        {
            Content = face, Style = Look.Style("MenuButtonStyle"), Padding = new Thickness(8, 3, 6, 4), Margin = new Thickness(-8, -1, 0, 0), CornerRadius = Look.ControlRadius,
            VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(button, Loc.T("{0}, {1}. Play from here", ShownName(speaker), time.Text));
        ToolTipService.SetToolTip(button, Loc.T("Play from here"));
        button.Click += (_, _) => JumpTo(item.Path, TimeSpan.FromSeconds(start));
        return button;
    }

    // Told apart in both themes. With more speakers the colors begin again; the name says who it is.
    private static readonly (Color Dark, Color Light)[] SpeakerColors =
    [
        (Color.FromArgb(255, 0x54, 0xAE, 0xFF), Color.FromArgb(255, 0x00, 0x6F, 0xC8)), (Color.FromArgb(255, 0xFF, 0xB3, 0x5C), Color.FromArgb(255, 0xA8, 0x5A, 0x00)),
        (Color.FromArgb(255, 0x7F, 0xD9, 0xA0), Color.FromArgb(255, 0x0B, 0x7A, 0x3B)), (Color.FromArgb(255, 0xC9, 0xA6, 0xFF), Color.FromArgb(255, 0x7A, 0x3F, 0xC4)),
        (Color.FromArgb(255, 0xFF, 0x9E, 0xC4), Color.FromArgb(255, 0xB3, 0x28, 0x6B)), (Color.FromArgb(255, 0x5F, 0xD6, 0xD6), Color.FromArgb(255, 0x0A, 0x74, 0x74))
    ];

    private Brush SpeakerColor(int index)
    {
        var (dark, light) = SpeakerColors[index % SpeakerColors.Length];
        return Look.HighContrast ? Look.Brush("TextBrush") : new SolidColorBrush(ActualTheme == ElementTheme.Light ? light : dark);
    }

    // Naming ------------------------------------------------------------------------------

    private void AskWho(FrameworkElement at, RecordingItem item, ModuleSpeaker speaker)
    {
        if (item.RecordId is not { } id || Speakers is not { } speakers) return;
        var title = Look.Text(Loc.T("Who is this?")); title.FontWeight = FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
        var (start, length) = (TimeSpan.FromSeconds(speaker.SampleStart), TimeSpan.FromSeconds(Math.Max(1, speaker.SampleEnd - speaker.SampleStart)));
        var play = Look.Button("", "PrimaryButtonStyle"); play.Width = play.Height = 34; play.MinHeight = 0; play.CornerRadius = new CornerRadius(17); play.Padding = new Thickness(0);
        var wave = new WaveTimeline(Loc.T("Audio position")) { IsHitTestVisible = false };
        var time = Look.Text(RecordingList.Clock(length), 13, "MutedBrush"); time.VerticalAlignment = VerticalAlignment.Center;
        var sample = new Grid { ColumnSpacing = 10 };
        sample.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); sample.ColumnDefinitions.Add(new()); sample.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(wave, 1); Grid.SetColumn(time, 2);
        sample.Children.Add(play); sample.Children.Add(wave); sample.Children.Add(time);
        ShowPlay(false);

        var name = new TextBox { Text = speaker.Name ?? speaker.SuggestedName ?? "", PlaceholderText = SpeakerName(speaker), MaxLength = 100, IsSpellCheckEnabled = false };
        AutomationProperties.SetName(name, Loc.T("Name of the speaker"));
        AutomationProperties.SetAutomationId(name, "RecorderSpeakerName");
        var flyout = new Flyout { FlyoutPresenterStyle = Look.Style("ChoiceFlyoutStyle"), Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var onlyHere = Look.Caption(speaker.IsKnownVoice ? Loc.T("This voice is recognized in later recordings.") : Loc.T("Only for this recording."));
        var (voice, remembers) = VoiceChoice(speaker, onlyHere);
        var save = Look.Button(Loc.T("Save"), "PrimaryButtonStyle");
        save.Click += (_, _) => _ = SaveAsync();
        var cancel = Look.Button(Loc.T("Cancel"), "SecondaryButtonStyle", flyout.Hide);
        name.KeyDown += (_, e) => { if (e.Key == VirtualKey.Enter) { e.Handled = true; _ = SaveAsync(); } };
        flyout.Content = new StackPanel
        {
            Width = 300, Padding = new Thickness(8, 6, 8, 6), Spacing = 10, Children =
            {
                title, sample, name, voice ?? new Grid { Visibility = Visibility.Collapsed }, onlyHere, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save, cancel } }
            }
        };
        var asked = false;
        play.Click += (_, _) => { asked = true; if (_sampleMoved is not null && Same(_playingPath, item.Path)) StopAudioPlayback(); else _ = PlayAsync(item.Path, start, start + length, Moved); };
        flyout.Opened += (_, _) => { name.Focus(FocusState.Programmatic); name.SelectAll(); _ = DrawAsync(); };
        // Also a voice that is only about to play.
        flyout.Closed += (_, _) => { if (asked) StopAudioPlayback(); };
        flyout.ShowAt(at);

        void Moved(double share, bool playing) { wave.Move(share, length); ShowPlay(playing); }

        void ShowPlay(bool playing)
        {
            play.Content = new TypeWhisperGlyph { Kind = playing ? "stop" : "play", Width = 14, Height = 14, Inverse = true };
            AutomationProperties.SetName(play, playing ? Loc.T("Stop") : Loc.T("Play this voice"));
        }

        async Task DrawAsync()
        {
            try
            {
                var peaks = await Task.Run(() =>
                {
                    using var audio = System.IO.Path.GetExtension(item.Path).Equals(".wav", StringComparison.OrdinalIgnoreCase) ? RecordingAudio.TryOpen(item.Path) : null;
                    return audio?.Peaks(start, length, 60);
                });
                if (peaks is not null) wave.Show(peaks);
            }
            // It is only drawn for the eye.
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.wave.failed", ex); }
        }

        async Task SaveAsync()
        {
            if (!save.IsEnabled) return;
            if (remembers())
            {
                // A voice needs a name.
                if (name.Text.Trim() is not { Length: > 0 } wanted) { name.Focus(FocusState.Programmatic); return; }
                flyout.Hide();
                await RememberVoiceAsync(speakers, id, speaker.Id, wanted, item.Path);
                return;
            }
            save.IsEnabled = false;
            var saved = name.Text.Trim() == (speaker.Name ?? "");
            try { saved = saved || await speakers.RenameAsync(id, speaker.Id, name.Text.Trim()); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.speakers.name-failed", ex); }
            save.IsEnabled = true;
            if (saved) flyout.Hide(); else Notify(Loc.T("The name could not be saved."));
        }
    }
}
