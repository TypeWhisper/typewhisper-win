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
    private Action? _drawSpeakerOption;

    /// <summary>Whether the plugin is missing or turned off, and nothing but the app has to do something about it.</summary>
    private bool SpeakersCanBeSetUp => _session is { } session && SpeakerOption is { NeedsPlugin: true, NeedsAccess: false } && session.SpeakerSetupRefusal is null;

    private void ConnectSpeakerSetup(LocalDictationSession session) =>
        session.SpeakerSetup.Changed += () => DispatcherQueue.Enqueue(() =>
        {
            if (_libraryClosing) return;
            if (session.SpeakerSetup.State.Stage == FeaturePluginStage.Canceled) { _speakerWishes.Clear(); _speakersWanted = false; }
            _drawSpeakerOption?.Invoke();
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

    // The option --------------------------------------------------------------------------

    private FrameworkElement? SpeakerSwitch(Flyout flyout)
    {
        if (Speakers is not { } speakers || _session is not { } session) return null;
        var setup = session.SpeakerSetup;
        var host = new StackPanel();
        (ModuleSpeakerOption, FeaturePluginNeed, string?, FeaturePluginStage, string?)? drawn = null;
        SetupProgress? progress = null;
        // What went wrong the last time is no news when the options open again.
        setup.Dismiss();
        Draw();
        host.Loaded += (_, _) => { _drawSpeakerOption = Draw; Draw(); };
        host.Unloaded += (_, _) => { if (_drawSpeakerOption == Draw) _drawSpeakerOption = null; };
        return host;

        void Draw()
        {
            var (option, need, refusal, state) = (SpeakerOption, setup.Need, session.SpeakerSetupRefusal, setup.State);
            var look = (option, need, refusal, state.Stage, state.Error);
            progress?.Show(session);
            if (drawn == look) return;
            drawn = look;
            var focused = host.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject element && Within(element) ? (element as Control)?.FocusState ?? FocusState.Unfocused : FocusState.Unfocused;
            host.Children.Clear();
            progress = null;
            var running = state.IsRunning;
            var on = option.IsActive || running && _speakersWanted;
            // The organization says no before anything is loaded, and what is on can always be turned off.
            var refused = !option.NeedsAccess && !on ? refusal : null;
            var about = option.NeedsAccess ? Loc.T("Shows who said what.")
                : refused is not null ? Loc.T("Shows who said what.") + " " + refused
                : running || on && need == FeaturePluginNeed.Nothing ? Loc.T("Shows who said what, once the text is there. On this PC.")
                : need switch
                {
                    FeaturePluginNeed.Plugin => Loc.T("Shows who said what, once the text is there. On this PC. Downloads {0} the first time.", LocalDictationSession.SpeakerPluginSize),
                    FeaturePluginNeed.TurnedOn => Loc.T("Shows who said what, once the text is there. On this PC. Also turns on the plugin for it and gets its model ({0}) if it is missing.", LocalDictationSession.SpeakerModelSize),
                    FeaturePluginNeed.Model => Loc.T("Shows who said what, once the text is there. On this PC. Downloads {0} the first time.", option.DownloadSize ?? LocalDictationSession.SpeakerPluginSize),
                    _ => Loc.T("Shows who said what, once the text is there. On this PC.")
                };
            var row = Switch("people", Loc.T("Tell speakers apart"), about, on, refused is null, Change, option.NeedsAccess ? Loc.T("Premium") : null);
            host.Children.Add(row);
            if (option.NeedsAccess) return;
            if (running)
            {
                // Left on, the next recording would start the download again.
                progress = new SetupProgress(() => { _speakersWanted = false; setup.Cancel(); TurnSpeakersOn(false); }) { Margin = new Thickness(28, 0, 0, 6) };
                progress.Show(session);
                host.Children.Add(progress);
            }
            else if (state is { Stage: FeaturePluginStage.Failed, Error: { } error })
            {
                var words = Look.Caption(error, "DangerBrush"); words.TextWrapping = TextWrapping.Wrap;
                AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
                var again = Look.Button(Loc.T("Try again"), "QuietButtonStyle", () => { _speakersWanted = !SpeakerOption.IsActive; SetUpSpeakers(); });
                again.HorizontalAlignment = HorizontalAlignment.Left; again.Margin = new Thickness(-10, 0, 0, 0); again.Padding = new Thickness(10, 4, 10, 4);
                host.Children.Add(new StackPanel { Margin = new Thickness(28, 0, 0, 4), Spacing = 2, Children = { words, again } });
            }
            if (focused != FocusState.Unfocused) (FocusManager.FindFirstFocusableElement(host) as Control)?.Focus(focused);
        }

        bool Change(bool on)
        {
            if (SpeakerOption.NeedsAccess) { flyout.Hide(); Call("access", speakers.ShowAccess); return false; }
            var need = setup.Need;
            if (!on)
            {
                _speakersWanted = false;
                if (setup.State.IsRunning && _speakerWishes.Count == 0) setup.Cancel();
                TurnSpeakersOn(false);
                return SpeakerOption.IsActive;
            }
            if (session.SpeakerSetupRefusal is { } refusal) { Notify(refusal); return false; }
            _speakersWanted = need is FeaturePluginNeed.Plugin or FeaturePluginNeed.TurnedOn;
            if (!_speakersWanted) TurnSpeakersOn(true);
            if (need != FeaturePluginNeed.Nothing) SetUpSpeakers();
            return _speakersWanted || SpeakerOption.IsActive;
        }

        bool Within(DependencyObject? element)
        {
            for (; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element)) if (ReferenceEquals(element, host)) return true;
            return false;
        }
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
            var words = state.Stage switch
            {
                FeaturePluginStage.Installing => percent == 0 ? Loc.T("Getting the plugin…") : Loc.T("Getting the plugin, {0}%", percent),
                FeaturePluginStage.TurningOn => Loc.T("Turning on the plugin…"),
                _ => rests ? Loc.T("Paused at {0:0}% · goes on by itself", percent) : percent == 0 ? Loc.T("Downloading the speaker model…") : Loc.T("Downloading the speaker model, {0}%", percent)
            };
            if (_words.Text == words) return;
            _words.Text = words;
            AutomationProperties.SetName(_bar, words);
        }
    }
}
