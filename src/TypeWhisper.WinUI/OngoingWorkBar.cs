using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>
/// The bar at the bottom of the large window for what goes on elsewhere. Several operations lie on each other like
/// notifications and unfold upwards. <see cref="OngoingWork"/> decides what is shown and when.
/// </summary>
internal sealed class OngoingWorkBar : UserControl
{
    private const double CardWidth = 372, CardHeight = 52, Gap = 8, Peek = 8, Fade = 96, Edge = 16;
    private const int MostCards = 4;

    // What pages have at their bottom, such as a row of buttons. Each page is made once and kept, on the window's thread.
    private static readonly List<FrameworkElement> Rows = [];

    private readonly LocalDictationSession _session;
    // The page in front, and whether setup covers the window.
    private readonly Func<string?> _page;
    private readonly Grid _root = new();
    private readonly Grid _shade = new() { VerticalAlignment = VerticalAlignment.Bottom, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly HandCursorButton _less;
    private readonly Border[] _behind = [Behind(1), Behind(2)];
    private readonly StackPanel _cards = new() { Spacing = Gap, Padding = new Thickness(Edge, 0, Edge, Edge) };
    private readonly ScrollViewer _scroll;
    private readonly StackPanel _place;
    private readonly Dictionary<long, Card> _known = [];
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private OngoingWorkView _view = new([], false, null);
    private int _queued;
    private double _lift;

    /// <summary>Lets the bar float above something at the bottom of a page, such as its buttons, while that is shown.</summary>
    internal static void KeepClear(params FrameworkElement[] rows) => Rows.AddRange(rows);

    /// <summary>Raised with the operation whose page the user wants to see.</summary>
    internal event Action<OngoingWorkItem>? OpenRequested;

    internal OngoingWorkBar(LocalDictationSession session, Func<string?> page)
    {
        _session = session; _page = page;
        _shade.RowDefinitions.Add(new() { Height = new GridLength(Fade) }); _shade.RowDefinitions.Add(new());
        _shade.Children.Add(new Border { Background = Look.Brush("PageFadeBrush") });
        var below = new Border { Background = Look.Brush("InkBrush") }; Grid.SetRow(below, 1); _shade.Children.Add(below);
        var less = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        less.Children.Add(new TextBlock { Text = Loc.T("Show less"), VerticalAlignment = VerticalAlignment.Center });
        less.Children.Add(new TypeWhisperGlyph { Kind = "chevron-down", Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center });
        _less = new HandCursorButton { Content = less, Style = Look.Style("SecondaryButtonStyle"), Background = Look.Brush("ElevatedBrush"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, Edge, Gap), Visibility = Visibility.Collapsed };
        AutomationProperties.SetName(_less, Loc.T("Show less"));
        _less.Click += (_, _) => Collapse();
        _scroll = new ScrollViewer { Content = _cards, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        _cards.ChildrenTransitions = [new EntranceThemeTransition { FromHorizontalOffset = 0, FromVerticalOffset = 28, IsStaggeringEnabled = false }];
        _place = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center, Visibility = Visibility.Collapsed };
        var stack = new Grid();
        stack.Children.Add(_behind[1]); stack.Children.Add(_behind[0]); stack.Children.Add(_scroll);
        _place.Children.Add(_less); _place.Children.Add(stack);
        _root.Children.Add(_shade); _root.Children.Add(_place);
        // Beside the cards a click folds them, as with any list that opened.
        _root.Tapped += (_, e) => { if (_view.Expanded && ReferenceEquals(e.OriginalSource, _root)) { e.Handled = true; Collapse(); } };
        _root.SizeChanged += (_, _) => Fit();
        // Raised for every change of the page below, too.
        _root.LayoutUpdated += (_, _) => Lift();
        Content = _root;
        IsTabStop = false;
        _timer = DispatcherQueue.CreateTimer(); _timer.IsRepeating = false; _timer.OnTick(Refresh);
        ViewSubscriptions.Attach(this, () => { _session.Ongoing.Changed += Changed; _session.Changed += Changed; Refresh(); }, () =>
        {
            _session.Ongoing.Changed -= Changed; _session.Changed -= Changed;
            _timer.Stop();
            _session.Ongoing.Collapse();
        });
    }

    /// <summary>Folds the operations. Says whether they were unfolded.</summary>
    internal bool Collapse()
    {
        var focused = Look.HasFocus(this);
        if (!_session.Ongoing.Collapse()) return false;
        Refresh();
        if (focused && _view.Items.Count > 0) _known[_view.Items[0].Id].Focus();
        return true;
    }

    /// <summary>Another page is in front.</summary>
    internal void PageChanged() { _session.Ongoing.Collapse(); Refresh(); }

    // Downloads report many times a second, from any thread, and the session tells about everything it does.
    private void Changed()
    {
        if (_session.Ongoing.IsEmpty && _view.Items.Count == 0 || Interlocked.Exchange(ref _queued, 1) == 1) return;
        if (!DispatcherQueue.Enqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _queued = 0; Refresh(); })) _queued = 0;
    }

    private void Refresh()
    {
        if (!IsLoaded) return;
        var page = _page();
        var before = _view;
        _view = _session.Ongoing.Read(page, _session.IsCapturing || page == SettingsPlaces.Setup);
        _timer.Stop();
        if (_view.Next is { } next) { _timer.Interval = next + TimeSpan.FromMilliseconds(20); _timer.Start(); }
        Show(before);
    }

    private void Show(OngoingWorkView before)
    {
        var items = _view.Items;
        var focused = Look.HasFocus(this);
        // The one in front lies at the bottom, the others above it.
        var shown = (_view.Expanded ? items : items.Take(1)).Reverse().ToArray();
        foreach (var gone in _known.Keys.Except(items.Select(item => item.Id)).ToArray()) { _cards.Children.Remove(_known[gone]); _known.Remove(gone); }
        foreach (var card in _known.Where(card => shown.All(item => item.Id != card.Key)).Select(card => card.Value)) _cards.Children.Remove(card);
        for (var i = 0; i < shown.Length; i++)
        {
            var item = shown[i];
            if (!_known.TryGetValue(item.Id, out var card)) _known.Add(item.Id, card = new Card(this));
            if (_cards.Children.IndexOf(card) != i) { _cards.Children.Remove(card); _cards.Children.Insert(i, card); }
            card.Show(item, _view.Expanded ? 1 : items.Count);
        }
        var behind = _view.Expanded ? 0 : Math.Min(items.Count - 1, _behind.Length);
        for (var i = 0; i < _behind.Length; i++)
        {
            _behind[i].Visibility = i < behind ? Visibility.Visible : Visibility.Collapsed;
            _behind[i].Margin = new Thickness(Edge + 14 * (i + 1), Peek * (behind - 1 - i), Edge + 14 * (i + 1), 0);
        }
        _scroll.Margin = new Thickness(0, Peek * Math.Max(behind, 0), 0, 0);
        _less.Visibility = _shade.Visibility = _view.Expanded ? Visibility.Visible : Visibility.Collapsed;
        _place.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        // Without a background, clicks go to the page.
        _root.Background = _view.Expanded ? new SolidColorBrush(Microsoft.UI.Colors.Transparent) : null;
        Fit();
        if (_view.Expanded && !before.Expanded) { UpdateLayout(); _scroll.ChangeView(null, _scroll.ScrollableHeight, null, true); }
        if (focused && !Look.HasFocus(this) && shown.Length > 0) _known[shown[^1].Id].Focus();
        // Narrator hears that something came to the front or ended, not every percent.
        if (items.Count > 0 && (before.Items.Count == 0 || before.Items[0].Id != items[0].Id || before.Items[0].State != items[0].State || before.Items[0].Kind != items[0].Kind)) _known[items[0].Id].Announce();
    }

    private void Lift()
    {
        if (_view.Items.Count == 0 || !IsLoaded || _root.ActualHeight <= 0) return;
        var lift = 0d;
        foreach (var row in Rows)
        {
            if (row.ActualHeight <= 0 || row is TextBlock { Text.Length: 0 } || !IsInWindow(row)) continue;
            lift = Math.Max(lift, _root.ActualHeight - row.TransformToVisual(_root).TransformPoint(default).Y);
        }
        lift = Math.Round(Math.Clamp(lift, 0, _root.ActualHeight / 2));
        if (lift == _lift) return;
        _lift = lift;
        _place.Margin = new Thickness(0, 0, 0, lift);
        Fit();
    }

    // A page that was just put in counts as loaded only after the layout that shows it, so this goes by the tree.
    private bool IsInWindow(UIElement row) => Top(row, shown: true) is { } top && ReferenceEquals(top, Top(this, shown: false));

    private static DependencyObject? Top(UIElement from, bool shown)
    {
        DependencyObject top = from;
        for (DependencyObject? element = from; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (shown && element is UIElement { Visibility: Visibility.Collapsed }) return null;
            top = element;
        }
        return top;
    }

    private void Fit()
    {
        var width = Math.Min(CardWidth + 2 * Edge, _root.ActualWidth);
        if (width <= 0) return;
        _place.Width = width;
        var count = _view.Expanded ? _view.Items.Count : 1;
        // Larger text makes the cards higher, so the limit goes by the real ones.
        var card = _cards.Children.OfType<Card>().Select(item => item.ActualHeight).DefaultIfEmpty(CardHeight).Max();
        _scroll.MaxHeight = Math.Max(CardHeight + Edge, Math.Min(MostCards * Math.Max(card, CardHeight) + (MostCards - 1) * Gap + Edge, _root.ActualHeight - _lift - 60));
        _shade.Height = Math.Min(_root.ActualHeight, Math.Min(_scroll.MaxHeight, count * (Math.Max(card, CardHeight) + Gap) + Edge) + _lift + 34 + Fade);
    }

    private void Press(OngoingWorkItem item, bool folded)
    {
        if (folded) _session.Ongoing.Expand(_view.Items);
        else Open(item);
    }

    private void Open(OngoingWorkItem item)
    {
        _session.Ongoing.Collapse();
        OpenRequested?.Invoke(item);
    }

    // What cannot begin now is explained on its page.
    private void Retry(OngoingWorkItem item) { if (!_session.Ongoing.Retry(item.Id)) Open(item); }

    // The edge of a card that lies behind the one in front.
    private static Border Behind(int depth) => new()
    {
        Height = CardHeight - 8, VerticalAlignment = VerticalAlignment.Top, Background = Look.Brush(depth == 1 ? "ElevatedBrush" : "SurfaceBrush"),
        BorderBrush = Look.Brush("ControlBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = Look.CardRadius, Visibility = Visibility.Collapsed
    };

    private sealed class Card : UserControl
    {
        private readonly OngoingWorkBar _bar;
        private readonly HandCursorButton _whole;
        private readonly TypeWhisperGlyph _icon = new() { Width = 18, Height = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _text = Look.Text("", 13);
        private readonly TextBlock _percent = Look.Text("", 13, "MutedBrush");
        private readonly ProgressRing _ring = new() { Width = 16, Height = 16, MinWidth = 16, MinHeight = 16, IsActive = false, Foreground = Look.Brush("MutedBrush"), VerticalAlignment = VerticalAlignment.Center };
        private readonly Border _fill = new() { HorizontalAlignment = HorizontalAlignment.Left, Width = 0, CornerRadius = new CornerRadius(2), Background = Look.Brush("AccentBrush") };
        private readonly Border _track;
        private readonly StackPanel _actions = new() { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 9, 0) };
        private OngoingWorkItem _item = null!;
        private int _count;
        private (OngoingWorkState State, bool CanStop, bool CanRetry, int Count)? _drawn;

        internal Card(OngoingWorkBar bar)
        {
            _bar = bar;
            IsTabStop = false;
            _text.TextTrimming = TextTrimming.CharacterEllipsis; _text.FontWeight = Microsoft.UI.Text.FontWeights.Medium;
            AutomationProperties.SetLiveSetting(_text, AutomationLiveSetting.Polite);
            _percent.Margin = new Thickness(10, 0, 0, 0); _ring.Margin = new Thickness(10, 0, 0, 0);
            _track = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Look.Brush("ControlBorderBrush"), Child = _fill, Margin = new Thickness(0, 6, 0, 0) };
            _track.SizeChanged += (_, _) => Fill();
            _whole = new HandCursorButton { Style = Look.Style("QuietButtonStyle"), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, CornerRadius = Look.CardRadius };
            _whole.Click += (_, _) => _bar.Press(_item, _count > 1);

            var line = new Grid { IsHitTestVisible = false };
            line.ColumnDefinitions.Add(new()); line.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            line.Children.Add(_text); Grid.SetColumn(_percent, 1); line.Children.Add(_percent); Grid.SetColumn(_ring, 1); line.Children.Add(_ring);
            var middle = new StackPanel { VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Margin = new Thickness(0, 8, 0, 8) };
            middle.Children.Add(line); middle.Children.Add(_track);
            var row = new Grid { MinHeight = CardHeight - 2 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(48) }); row.ColumnDefinitions.Add(new()); row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            Grid.SetColumnSpan(_whole, 3); row.Children.Add(_whole);
            row.Children.Add(_icon); Grid.SetColumn(middle, 1); row.Children.Add(middle); Grid.SetColumn(_actions, 2); row.Children.Add(_actions);
            Content = new Border
            {
                Child = row, Background = Look.Brush("ElevatedBrush"), BorderBrush = Look.Brush("ControlBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = Look.CardRadius,
                Shadow = new ThemeShadow(), Translation = new System.Numerics.Vector3(0, 0, 16)
            };
        }

        internal void Focus() => _whole.Focus(FocusState.Programmatic);
        internal void Announce() => Look.Announce(_text);

        /// <param name="count">How many operations this card stands for.</param>
        internal void Show(OngoingWorkItem item, int count)
        {
            _item = item; _count = count;
            var running = item.State == OngoingWorkState.Running;
            _icon.Kind = item.State switch { OngoingWorkState.Ready => "complete", OngoingWorkState.Failed => "warning", _ => item.Kind switch { OngoingWorkKind.Download => "download", OngoingWorkKind.Preparation => "packs", OngoingWorkKind.Speakers => "people", _ => "text-file" } };
            _icon.Foreground = Look.Brush(item.State switch { OngoingWorkState.Ready => "SuccessBrush", OngoingWorkState.Failed => "DangerBrush", _ => "AccentBrush" });
            _text.Text = item.Text;
            // Why something failed is read in full, even with a long name and next to two buttons.
            var failed = item.State == OngoingWorkState.Failed;
            _text.TextWrapping = failed ? TextWrapping.Wrap : TextWrapping.NoWrap; _text.MaxLines = failed ? 3 : 1;
            _percent.Text = item.Progress is { } progress ? progress.ToString("P0", System.Globalization.CultureInfo.CurrentCulture) : "";
            _percent.Visibility = _track.Visibility = item.Progress is null ? Visibility.Collapsed : Visibility.Visible;
            _ring.IsActive = running && item.Progress is null;
            _ring.Visibility = _ring.IsActive ? Visibility.Visible : Visibility.Collapsed;
            Fill();
            var said = string.Join(", ", new[] { item.Text, _percent.Text, item.Detail ?? "", count > 1 ? Loc.T("{0} operations", count) : "" }.Where(part => part.Length > 0));
            AutomationProperties.SetName(_whole, said);
            AutomationProperties.SetHelpText(_whole, count > 1 ? Loc.T("Show all") : "");
            ToolTipService.SetToolTip(_whole, item.Detail is { Length: > 0 } detail ? item.Text + "\n" + detail : _text.IsTextTrimmed ? item.Text : null);
            // The buttons stay the same while only the share changes, and keep the focus.
            if (_drawn != (item.State, item.CanStop, item.CanRetry, count))
            {
                _drawn = (item.State, item.CanStop, item.CanRetry, count);
                Actions();
            }
            if (running && count == 1 && _actions.Children.FirstOrDefault() is Control stop) stop.IsEnabled = !item.Stopping;
        }

        private void Actions()
        {
            _actions.Children.Clear();
            if (_item.State == OngoingWorkState.Failed && _item.CanRetry) Word(Loc.T("Retry"), () => _bar.Retry(_item));
            else if (_item.State != OngoingWorkState.Running) Word(Loc.T("Open"), () => _bar.Open(_item));
            if (_count > 1)
            {
                // Instead of the stop button, so that nobody stops the wrong one.
                var number = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
                number.Children.Add(new TextBlock { Text = _count.ToString(System.Globalization.CultureInfo.CurrentCulture), VerticalAlignment = VerticalAlignment.Center });
                number.Children.Add(new TypeWhisperGlyph { Kind = "chevron-up", Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center });
                Small(number, Loc.T("Show all"), () => _bar.Press(_item, true), 44);
            }
            else if (_item.CanStop) Small(new TypeWhisperGlyph { Kind = "stop", Width = 13, Height = 13, Foreground = Look.Brush("TextBrush") }, Loc.T("Stop"), () => _bar._session.Ongoing.Stop(_item.Id), 32);
            else if (_item.State == OngoingWorkState.Failed) Small(new TypeWhisperGlyph { Kind = "cancel", Width = 11, Height = 11, Foreground = Look.Brush("TextBrush") }, Loc.T("Close"), () => _bar._session.Ongoing.Dismiss(_item.Id), 32);

            void Word(string text, Action press)
            {
                var button = Look.Button(text, "QuietButtonStyle", press);
                button.Padding = new Thickness(9, 5, 9, 5); button.MinHeight = 32;
                AutomationProperties.SetName(button, text + ", " + _item.Text);
                _actions.Children.Add(button);
            }
            void Small(UIElement content, string name, Action press, double width)
            {
                var button = new HandCursorButton { Content = content, Style = Look.Style("SecondaryButtonStyle"), Padding = new Thickness(0), MinWidth = width, MinHeight = 32, BorderThickness = new Thickness(Look.HighContrast ? 1 : 0) };
                // The usual fill is as white as the card in the light design.
                if (!Look.HighContrast) button.Background = new SolidColorBrush(Look.Color("StateOverlayBrush")) { Opacity = 0.07 };
                button.Click += (_, _) => press();
                AutomationProperties.SetName(button, name);
                ToolTipService.SetToolTip(button, name);
                _actions.Children.Add(button);
            }
        }

        private void Fill() => _fill.Width = _track.ActualWidth * (_item?.Progress ?? 0);
    }
}
