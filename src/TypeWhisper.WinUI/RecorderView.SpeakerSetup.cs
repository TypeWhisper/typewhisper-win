using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using TypeWhisper.ModuleKit;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The option to tell speakers apart. It gets the plugin and the model for it by itself and shows here how far that is.
public sealed partial class RecorderView
{
    // The texts whose speakers somebody asked for while the plugin was missing, with their sound.
    private readonly Dictionary<string, string> _speakerWishes = [];
    // Whether the option turns on as soon as the plugin runs.
    private bool _speakersWanted;

    /// <summary>Whether the plugin is missing or turned off, and nothing but the app has to do something about it.</summary>
    private bool SpeakersCanBeSetUp => _session is { } session && SpeakerOption is { NeedsPlugin: true, NeedsAccess: false } && session.SpeakerSetupRefusal is null;

    private void ConnectSpeakerSetup(LocalDictationSession session) =>
        session.SpeakerSetup.Changed += () => DispatcherQueue.Enqueue(() =>
        {
            if (_libraryClosing) return;
            if (session.SpeakerSetup.State.Stage == FeaturePluginStage.Canceled) { _speakerWishes.Clear(); _speakersWanted = false; }
            ShowOptions();
            if (_speakerWishes.Count > 0 || _speakerSetupShown) QueueList();
        });

    // Whether the open entry shows the setup now, so that it also goes away.
    private bool _speakerSetupShown;

    private async void SetUpSpeakers()
    {
        if (_session is not { } session) return;
        await session.SpeakerSetup.RunAsync(() => DispatcherQueue.Enqueue(SpeakerPluginRuns));
    }

    private void SpeakerPluginRuns()
    {
        if (_libraryClosing || Speakers is null) return;
        if (_speakersWanted) { _speakersWanted = false; TurnSpeakersOn(true); }
        // The module waits for the model itself and says so in the entry.
        var wishes = _speakerWishes.ToArray();
        _speakerWishes.Clear();
        foreach (var (id, path) in wishes) TellApart(id, path);
        if (wishes.Length > 0) QueueList();
    }

    private void TurnSpeakersOn(bool on)
    {
        if (Ask("switch", item => item.SetOn(on) ?? "", "") is { Length: > 0 } error) Notify(error);
    }

    // How far the setup is, in words. The option knows its size and says it, the entry has room for less.
    private static string SetupWords(LocalDictationSession session, bool withSize)
    {
        var state = session.SpeakerSetup.State;
        var percent = (int)((state.Progress ?? 0) * 100);
        return state.Stage switch
        {
            FeaturePluginStage.Installing => percent == 0 ? Loc.T("Getting the plugin…") : Loc.T("Getting the plugin, {0}%", percent),
            FeaturePluginStage.TurningOn => Loc.T("Turning on the plugin…"),
            _ when session.SpeakerModelRests => Loc.T("Paused at {0:0}% · goes on by itself", percent),
            _ when percent == 0 => Loc.T("Downloading the speaker model…"),
            _ => withSize ? Loc.T("Downloading {0}% of {1}, only once", percent, LocalDictationSession.SpeakerModelSize.TrimStart('~')) : Loc.T("Downloading the speaker model, {0}%", percent)
        };
    }

    // The entry ---------------------------------------------------------------------------

    // The setup in the entry whose speakers wait for it, or null.
    private FrameworkElement? SpeakerSetupNotice(string recordId)
    {
        _speakerSetupShown = false;
        if (_session is not { } session || !_speakerWishes.ContainsKey(recordId)) return null;
        _speakerSetupShown = true;
        if (session.SpeakerSetup.State is { Stage: FeaturePluginStage.Failed, Error: { } error })
            return Strip("info", Look.Text(Loc.T("The speakers were not recognized. The text is complete.") + "\n" + error, 13), problem: true, Look.Button(Loc.T("Try again"), "SecondaryButtonStyle", SetUpSpeakers));
        var row = new SetupProgress(() =>
        {
            _speakerWishes.Remove(recordId);
            if (_speakerWishes.Count == 0 && !_speakersWanted) session.SpeakerSetup.Cancel();
            QueueList();
        });
        row.Show(session);
        Action show = () => DispatcherQueue.Enqueue(() => row.Show(session));
        ViewSubscriptions.Attach(row, () => { session.SpeakerSetup.Changed += show; row.Show(session); }, () => session.SpeakerSetup.Changed -= show);
        return row;
    }

    // What the row of an entry depends on besides the entry. Progress moves only the bar.
    private object? SpeakerSetupLook(string recordId) => _speakerWishes.ContainsKey(recordId) && _session?.SpeakerSetup.State is { } state ? (state.IsRunning, state.Error) : null;

    private sealed partial class SetupProgress : Grid
    {
        private readonly TextBlock _words = Look.Text("", 13, "MutedBrush");
        private readonly ProgressBar _bar = new() { Maximum = 1, Margin = new Thickness(0, 4, 0, 4) };

        internal SetupProgress(Action stop)
        {
            ColumnSpacing = 12;
            // The words can fill the narrow options in some languages, so the bar has a row of its own.
            ColumnDefinitions.Add(new()); ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            RowDefinitions.Add(new() { Height = GridLength.Auto }); RowDefinitions.Add(new() { Height = GridLength.Auto });
            _words.TextWrapping = TextWrapping.Wrap; _words.VerticalAlignment = VerticalAlignment.Center;
            var cancel = Look.Button(Loc.T("Cancel"), "QuietButtonStyle", stop);
            cancel.MinHeight = 28; cancel.Padding = new Thickness(10, 2, 10, 3);
            AutomationProperties.SetName(cancel, Loc.T("Cancel the download for telling speakers apart"));
            SetRow(_bar, 1); SetColumnSpan(_bar, 2); SetColumn(cancel, 1);
            Children.Add(_words); Children.Add(_bar); Children.Add(cancel);
        }

        internal void Show(LocalDictationSession session)
        {
            var state = session.SpeakerSetup.State;
            if (!state.IsRunning) return;
            var percent = (int)((state.Progress ?? 0) * 100);
            var rests = state.Stage == FeaturePluginStage.Downloading && session.SpeakerModelRests;
            _bar.IsIndeterminate = percent == 0 && !rests;
            _bar.Value = state.Progress ?? 0;
            _bar.ShowPaused = rests;
            var words = SetupWords(session, withSize: false);
            if (_words.Text == words) return;
            _words.Text = words;
            AutomationProperties.SetName(_bar, words);
        }
    }
}
