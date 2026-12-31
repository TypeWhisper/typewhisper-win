using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

namespace TypeWhisper.WinUI;

/// <summary>
/// Says next to buttons that are off what they wait for, and has them drawn again once that is over. Most operations
/// end at once, so the words only come when one takes longer.
/// </summary>
internal sealed partial class HoldNote : UserControl
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(600);
    private readonly LocalDictationSession _session;
    private readonly TextBlock _words = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private bool _applies = true;

    /// <param name="session">The session whose operations hold the buttons back.</param>
    /// <param name="redraw">Draws the buttons again, on the UI thread.</param>
    internal HoldNote(LocalDictationSession session, Action redraw)
    {
        _session = session;
        Content = _words;
        Visibility = Visibility.Collapsed;
        IsTabStop = false;
        AutomationProperties.SetLiveSetting(_words, AutomationLiveSetting.Polite);
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = Delay; _timer.IsRepeating = false;
        _timer.OnTick(Show);
        ViewSubscriptions.Attach(this, () => { session.Changed += Changed; session.ActionsAvailable += Free; Update(); },
            () => { session.Changed -= Changed; session.ActionsAvailable -= Free; _timer.Stop(); });

        void Free() { redraw(); Update(); }
        void Changed() { if (DispatcherQueue.HasThreadAccess) Update(); else DispatcherQueue.Enqueue(Update); }
    }

    /// <summary>Whether there is a button the user could want now. Without one there is nothing to explain.</summary>
    internal bool Applies { set { if (_applies == value) return; _applies = value; Update(); } }

    private string? Reason => _applies ? _session.PluginSettingsHold : null;

    private void Update()
    {
        if (!IsLoaded && _words.Text.Length == 0) return;
        if (Reason is null) { _timer.Stop(); Visibility = Visibility.Collapsed; _words.Text = ""; }
        else if (Visibility == Visibility.Visible) Show();
        else if (!_timer.IsRunning) _timer.Start();
    }

    private void Show()
    {
        if (Reason is not { } reason) return;
        if (_words.Text != reason) _words.Text = reason;
        Visibility = Visibility.Visible;
    }
}
