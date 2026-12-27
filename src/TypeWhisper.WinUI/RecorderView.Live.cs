using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using global::Windows.Foundation;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

// The text of the running recording, for reading along. The recording knows nothing about it, and the text it keeps is
// made from the saved sound afterwards.
public sealed partial class RecorderView
{
    private RecorderSpool? _spool;
    private RecordingLiveText? _live;
    private CancellationTokenSource? _liveEnd;
    private bool _liveLocal;
    // Only the last words show then. It stays that way until the app ends.
    private bool _liveFolded;
    private Border _beforeLive = null!;
    private StackPanel _liveSection = null!;
    private TextBlock _liveAbout = null!, _liveEnded = null!;
    private Grid _liveStrip = null!;
    private HandCursorButton _liveFold = null!;
    private TailPanel _liveTail = null!;
    private readonly Run _liveEarlier = new(), _liveLatest = new();

    private StackPanel BuildLive()
    {
        var title = Look.Text(Loc.T("Text so far")); title.FontWeight = FontWeights.SemiBold; title.TextWrapping = TextWrapping.NoWrap;
        _liveAbout = Look.Text("", 13, "MutedBrush"); _liveAbout.TextWrapping = TextWrapping.NoWrap; _liveAbout.TextTrimming = TextTrimming.CharacterEllipsis;
        _liveFold = Look.Button("", "QuietButtonStyle", () => { _liveFolded = !_liveFolded; ShowLiveText(); });
        _liveFold.MinHeight = 28; _liveFold.Padding = new Thickness(10, 2, 10, 3); _liveFold.Margin = new Thickness(0, 0, -10, 0);
        AutomationProperties.SetAutomationId(_liveFold, "RecorderLiveFold");
        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); head.ColumnDefinitions.Add(new()); head.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        title.VerticalAlignment = _liveAbout.VerticalAlignment = _liveFold.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_liveAbout, 1); Grid.SetColumn(_liveFold, 2);
        head.Children.Add(title); head.Children.Add(_liveAbout); head.Children.Add(_liveFold);

        var text = Look.Text("", 15); text.TextWrapping = TextWrapping.Wrap; text.LineHeight = 24; text.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        _liveEarlier.Foreground = Look.Brush("MutedBrush");
        text.Inlines.Add(_liveEarlier); text.Inlines.Add(_liveLatest);
        _liveTail = new TailPanel { Height = 3 * 24, Children = { text } };

        _liveEnded = Look.Text("", 13);
        _liveStrip = Strip("info", _liveEnded, problem: false);
        AutomationProperties.SetLiveSetting(_liveStrip, AutomationLiveSetting.Polite);
        return _liveSection = new StackPanel { Spacing = 4, Padding = new Thickness(0, 8, 0, 12), Visibility = Visibility.Collapsed, Children = { head, _liveTail, _liveStrip } };
    }

    // Starts and ends the text with what the user chose. A service the user has not answered about gets nothing.
    private void FollowLiveText()
    {
        if (_session is not { } session || _recorderPreferences is not { } preferences) return;
        var service = session.TranscriptionService?.Id;
        var wanted = _recorder?.State is RecorderState.Recording or RecorderState.Paused && preferences.Current.ShowTextWhileRecording && Allowed(service);
        if (_live is not null && (!wanted || _liveLocal != service is null)) EndLiveText();
        if (wanted && _live is null && _spool is { } spool && session.IsReady)
        {
            _liveLocal = service is null;
            var live = _live = new RecordingLiveText(() => spool.ReadableSamples, spool.Read,
                (samples, ct) => session.TranscribeWhileRecordingAsync(samples, Allowed, ct), _liveLocal);
            live.Changed += ShowLiveText;
            live.Failed += error => AppDiagnostics.WriteFailure("recorder.live-text.failed", error);
            _ = RunLiveTextAsync(live, (_liveEnd = new()).Token);
        }
        ShowLiveText();

        bool Allowed(string? id) => preferences.Current.PlanFor(id) == RecordingTextPlan.Transcribe;
    }

    private async Task RunLiveTextAsync(RecordingLiveText live, CancellationToken ct)
    {
        try
        {
            await live.RunAsync(() => Seen, ct);
            if (live.Ended) AppDiagnostics.Write(live.TooSlow ? "recorder.live-text.too-slow" : "recorder.live-text.ended");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { AppDiagnostics.WriteFailure("recorder.live-text.failed", ex); }
    }

    private void EndLiveText()
    {
        _live?.Changed -= ShowLiveText;
        _live = null;
        _liveEnd?.Cancel();
        _liveEnd = null;
    }

    private void ShowLiveText()
    {
        if (!_built) return;
        _liveSection.Visibility = _beforeLive.Visibility = Visible(_live is not null);
        if (_live is not { } live) { _liveEarlier.Text = _liveLatest.Text = ""; return; }
        var ended = !live.Ended ? "" : live.TooSlow ? Loc.T("The text could not keep up and has paused. The recording goes on, and the complete text comes after stopping.")
            : Loc.T("The model does not answer right now, so the text has paused. The recording goes on, and the complete text comes after stopping.");
        if (_liveEnded.Text != ended) { _liveEnded.Text = ended; _liveStrip.Visibility = Visible(live.Ended); if (live.Ended) Look.Announce(_liveStrip); }
        _liveStrip.Visibility = Visible(live.Ended);
        _liveFold.Visibility = Visible(!live.Ended);
        _liveTail.Visibility = Visible(!live.Ended && !_liveFolded);
        var fold = _liveFolded ? Loc.T("Show") : Loc.T("Hide");
        if (_liveFold.Content as string != fold) { _liveFold.Content = fold; AutomationProperties.SetName(_liveFold, _liveFolded ? Loc.T("Show the text so far") : Loc.T("Hide the text so far")); }
        var nothing = live.Earlier.Length + live.Latest.Length == 0;
        var earlier = nothing ? Loc.T("It appears here once somebody speaks.") : live.Earlier.Length == 0 || live.Latest.Length == 0 ? live.Earlier : live.Earlier + " ";
        if (_liveEarlier.Text != earlier) _liveEarlier.Text = earlier;
        if (_liveLatest.Text != live.Latest) _liveLatest.Text = live.Latest;
        _liveAbout.Text = live.Ended ? "" : !_liveFolded || nothing ? Loc.T("The complete text comes after stopping") : LastWords(earlier + live.Latest);
    }

    // The end of the text on one line. The page trims lines at their end, and here the end is what matters.
    private string LastWords(string text)
    {
        var most = Math.Max(20, (int)((ActualWidth - 260) / 8));
        if (text.Length <= most) return text;
        var start = text.IndexOf(' ', text.Length - most);
        return "…" + (start < 0 ? text[^most..] : text[(start + 1)..]);
    }

    // What a text is made with, behind one button.
    private HandCursorButton TextOptions()
    {
        // An option whose content cannot be created is left out; ModuleCalls has reported it.
        var options = new StackPanel { Spacing = 14, Margin = new Thickness(0, 8, 0, 8) };
        foreach (var option in HostModules.ActiveCatalog.FileTranscriptionOptions)
            if (ModuleCalls.Get("file-transcription-option", option.Id, option.CreateContent, AppDiagnostics.WriteFailure) is { } content) options.Children.Add(content);
        var text = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children =
        {
            new TextBlock { Text = Loc.T("Text options"), Foreground = Look.Brush("AccentBrush") },
            new TypeWhisperGlyph { Kind = "chevron-down", Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center, Foreground = Look.Brush("AccentBrush") }
        } };
        var button = Look.Button("", "QuietButtonStyle");
        button.Content = text;
        AutomationProperties.SetName(button, Loc.T("Text options"));
        AutomationProperties.SetAutomationId(button, "RecorderTextOptions");
        var flyout = new Flyout { FlyoutPresenterStyle = Look.Style("ChoiceFlyoutStyle"), Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        flyout.Opening += (_, _) =>
        {
            // The modules made their options once, so they move into the new content.
            (options.Parent as Panel)?.Children.Remove(options);
            var rows = new StackPanel { Width = 380, Padding = new Thickness(10, 0, 10, 0) };
            var service = _session?.TranscriptionService;
            var model = new LinkRow(new TypeWhisperGlyph { Kind = "text", Width = 16, Height = 16, Foreground = Look.Brush("AccentBrush") }, Loc.T("Model")) { Leads = true };
            model.State(service is { } receiver ? Loc.T("The sound is sent to {0}", receiver.Name) : _session?.IsReady == true ? Loc.T("{0}, on this PC", _session.ActiveModelName) : Loc.T("No model is ready"));
            model.Click += (_, _) => { flyout.Hide(); ModelsRequested?.Invoke(); };
            rows.Children.Add(model);
            var line = Line(); line.Margin = new Thickness(0, 4, 0, 4);
            rows.Children.Add(line);
            if (SpeakerSwitch(flyout) is { } speakers) rows.Children.Add(speakers);
            if (options.Children.Count > 0) rows.Children.Add(options);
            rows.Children.Add(Switch("captions", Loc.T("Show text while recording"),
                service is { } twice ? Loc.T("{0} then receives the sound twice, because the complete text comes after stopping.", twice.Name) : Loc.T("The complete text comes after stopping."),
                _recorderPreferences?.Current.ShowTextWhileRecording == true, true, on =>
                {
                    if (_recorderPreferences is { } preferences && preferences.Save(preferences.Current with { ShowTextWhileRecording = on }) is { } error) Notify(error);
                    return _recorderPreferences?.Current.ShowTextWhileRecording == true;
                }));
            flyout.Content = rows;
        };
        button.Flyout = flyout;
        return button;
    }
}

/// <summary>Shows the end of a text that is longer than its place.</summary>
internal sealed partial class TailPanel : Panel
{
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(new Size(availableSize.Width, double.PositiveInfinity));
        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, 0);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        // A text with room left begins at the top.
        foreach (var child in Children) child.Arrange(new Rect(0, Math.Min(0, finalSize.Height - child.DesiredSize.Height), finalSize.Width, child.DesiredSize.Height));
        Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry { Rect = new Rect(0, 0, finalSize.Width, finalSize.Height) };
        return finalSize;
    }
}
