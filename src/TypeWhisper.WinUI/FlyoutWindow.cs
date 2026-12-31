using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.Core.Models;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;
using global::Windows.Graphics;
using global::Windows.System;

namespace TypeWhisper.WinUI;

/// <summary>What the small window needs from the app.</summary>
internal sealed class FlyoutServices
{
    internal required Func<IReadOnlyList<TranscriptionRecord>> Records { get; init; }
    internal required Func<IReadOnlyList<FlyoutCommand>> Commands { get; init; }
    internal required Func<string, IReadOnlyList<SettingSearchEntry>> FindSettings { get; init; }
    internal required Action<TranscriptionRecord> Insert { get; init; }
    internal required Func<TranscriptionRecord, Task<bool>> Copy { get; init; }
    internal required Action<TranscriptionRecord> OpenLarge { get; init; }
    internal required Action<SettingSearchEntry> OpenSetting { get; init; }
    /// <summary>How the window changes a setting itself, or null for one that opens in the large window.</summary>
    internal required Func<SettingSearchEntry, FlyoutSetting?> Setting { get; init; }
    /// <summary>Tells the user about a change that failed after the window closed.</summary>
    internal required Action<string> Failed { get; init; }
    /// <summary>The button on the blue stage: starts or stops a dictation, or takes the step that is missing.</summary>
    internal required Action<DictationReadiness> Stage { get; init; }
    /// <summary>Opens the start page of the large window.</summary>
    internal required Action OpenWindow { get; init; }
    internal required Func<float> Level { get; init; }
    /// <summary>The user left the window with Esc, so the app in use before gets the focus back.</summary>
    internal required Action Returned { get; init; }
    /// <summary>The window closed because something else got the focus.</summary>
    internal required Action LostFocus { get; init; }
}

/// <summary>
/// The small window of the tray icon: search, the blue stage, three switches and the last dictations. It is built once
/// and then only hidden. Hidden it holds no dictations and does nothing.
/// </summary>
internal sealed partial class FlyoutWindow : Window
{
    internal const double LogicalWidth = 456, LogicalHeight = 668;
    private const int ShownDictations = 20, FoundDictations = 12;
    private readonly FlyoutServices _services;
    private readonly Grid _root = new();
    private readonly TextBox _search = new() { IsSpellCheckEnabled = false };
    private readonly TextBlock _placeholder = Look.Text(Loc.T("Search or type a command"), "MutedBrush");
    private readonly StackPanel _top = new() { Spacing = 10, Margin = new Thickness(14, 12, 14, 0) };
    private readonly FlyoutStage _stage;
    private readonly Border _notice = new() { Visibility = Visibility.Collapsed, CornerRadius = new CornerRadius(7), Padding = new Thickness(12, 8, 12, 9), Background = Look.Brush("SurfaceBrush") };
    private readonly TextBox _resultText = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MaxHeight = 120, Visibility = Visibility.Collapsed };
    private readonly TextBlock _noticeText = Look.Text("", 13);
    private readonly StackPanel _rows = new() { Margin = new Thickness(8, 6, 8, 10), Spacing = 1 };
    private readonly ScrollViewer _scroll;
    // The room for the list. The list itself ends behind the last entry that fits as a whole.
    private readonly Grid _room = new();
    private double _rest;
    private bool _settling;
    private IReadOnlyList<TranscriptionRecord> _records = [];
    private readonly List<FlyoutRow> _items = [];
    private int _selected = -1;
    private bool _keepOpen;
    private Stopwatch? _opening;
    private Action? _reveal;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _latest;

    private readonly ChoicePicker _language;
    internal ChoicePicker Workflow { get; } = new();
    internal ChoicePicker Microphone { get; } = new();
    internal bool IsOpen { get; private set; }
    /// <summary>How long the last opening took until its first image, in milliseconds.</summary>
    internal double LastOpening { get; private set; }

    internal FlyoutWindow(FlyoutServices services, ChoicePicker language)
    {
        this.Track();
        _services = services; _language = language;
        Title = WinUIProfile.DisplayName;
        _stage = new FlyoutStage(services.Level);
        _stage.Requested += services.Stage;
        Microphone.Configure(Loc.T("Microphone"), "headset", Loc.T("Microphone"));
        Workflow.UseTile(Loc.T("Workflow")); language.UseTile(Loc.T("Language")); Microphone.UseTile(Loc.T("Microphone"));
        var tiles = new Grid { ColumnSpacing = 8 };
        foreach (var (tile, index) in new[] { Workflow, language, Microphone }.Select((tile, index) => (tile, index)))
        {
            tiles.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(tile, index); tiles.Children.Add(tile);
        }
        _notice.Child = new StackPanel { Spacing = 8, Children = { _noticeText, _resultText } };
        AutomationProperties.SetLiveSetting(_noticeText, AutomationLiveSetting.Assertive);
        AutomationProperties.SetLabeledBy(_resultText, _noticeText);
        _top.Children.Add(_stage); _top.Children.Add(tiles); _top.Children.Add(_notice);
        var body = new StackPanel();
        body.Children.Add(_top); body.Children.Add(_rows);
        _scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, IsTabStop = false, VerticalAlignment = VerticalAlignment.Top };
        _room.Children.Add(_scroll);
        _room.SizeChanged += (_, _) => SettleSoon();
        body.SizeChanged += (_, _) => SettleSoon();
        _scroll.ViewChanged += (_, args) => { if (!args.IsIntermediate) SettleSoon(); };
        AutomationProperties.SetName(_rows, Loc.T("Recent dictations"));

        // The colors here are those of the contrast theme, so Windows need not put boxes behind the text.
        _root.HighContrastAdjustment = ElementHighContrastAdjustment.None;
        _root.Background = Look.Brush("InkBrush");
        _root.BorderBrush = Look.Brush("HairlineBrush"); _root.BorderThickness = new Thickness(1); _root.CornerRadius = new CornerRadius(8);
        _root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new());
        _root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        _root.Children.Add(BuildSearch());
        Grid.SetRow(_room, 1); _root.Children.Add(_room);
        var footer = BuildFooter(); Grid.SetRow(footer, 2); _root.Children.Add(footer);
        AutomationProperties.SetName(_root, WinUIProfile.DisplayName);
        Content = _root;
        _root.PreviewKeyDown += Keys;
        _root.KeyUp += (_, args) => { if (_recorder is { IsCapturing: true } recorder) recorder.CaptureKeyUp(args); };
        this.WhenActivated((_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated || !IsOpen || _keepOpen || _resultText.Visibility == Visibility.Visible) return;
            Hide();
            _services.LostFocus();
        });
        NativeWindowAppearance.MakeFloatingPanel(this);
        _latest = DispatcherQueue.CreateTimer();
        _latest.Interval = TimeSpan.FromMilliseconds(500); _latest.IsRepeating = false;
        _latest.OnTick(() => _reveal?.Invoke());
    }

    private Border BuildSearch()
    {
        _search.Style = Look.Style("SearchTextBoxStyle");
        _search.Padding = new Thickness(0);
        AutomationProperties.SetName(_search, Loc.T("Search dictations, commands and settings"));
        AutomationProperties.SetAutomationId(_search, "FlyoutSearch");
        _search.TextChanged += (_, _) =>
        {
            _placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            // Windows reports a change later, also one the window made itself. That one is drawn already.
            if (!_steps.Typed(_search.Text)) return;
            // What went wrong with a setting belongs to it. Any other notice stays.
            if (_open is not null) ShowNotice("");
            Render();
        };
        _placeholder.VerticalAlignment = VerticalAlignment.Center; _placeholder.IsHitTestVisible = false; _placeholder.TextWrapping = TextWrapping.NoWrap;
        AutomationProperties.SetAccessibilityView(_placeholder, AccessibilityView.Raw);
        var line = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 0, 10, 0), Height = 38 };
        line.ColumnDefinitions.Add(new() { Width = new GridLength(18) }); line.ColumnDefinitions.Add(new());
        line.Children.Add(new TypeWhisperGlyph { Kind = "search", Width = 17, Height = 17, Foreground = Look.Brush("MutedBrush") });
        Grid.SetColumn(_placeholder, 1); line.Children.Add(_placeholder);
        Grid.SetColumn(_search, 1); line.Children.Add(_search);
        return new Border { Child = line, Margin = new Thickness(14, 14, 14, 0), Background = Look.Brush("SurfaceBrush"), CornerRadius = new CornerRadius(5),
            BorderBrush = Look.Brush("AccentBrush"), BorderThickness = new Thickness(0, 0, 0, 2) };
    }

    private Border BuildFooter()
    {
        var words = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        words.Children.Add(new TypeWhisperGlyph { Kind = "expand", Width = 15, Height = 15, Foreground = Look.Brush("TextBrush") });
        words.Children.Add(Look.Text(Loc.T("Open TypeWhisper")));
        var large = Look.Button("", "MenuButtonStyle", _services.OpenWindow);
        large.Content = words;
        AutomationProperties.SetName(large, Loc.T("Open TypeWhisper"));
        large.VerticalAlignment = VerticalAlignment.Center; large.HorizontalAlignment = HorizontalAlignment.Left;
        var line = new Grid { Padding = new Thickness(8, 0, 10, 0), Height = 51 };
        line.Children.Add(large);
        return new Border { Child = line, Background = Look.Brush("SidebarBrush"), BorderBrush = Look.Brush("HairlineBrush"), BorderThickness = new Thickness(0, 1, 0, 0), CornerRadius = new CornerRadius(0, 0, 7, 7) };
    }

    internal void Open(Func<double, ScreenRect> place, string? message = null, string? resultText = null)
    {
        _opening = Stopwatch.StartNew();
        _keepOpen = false;
        _records = _services.Records();
        _steps.Reset(); _search.Text = "";
        ShowNotice(message ?? "", resultText);
        Render();
        _scroll.ChangeView(null, 0, null, true);
        // The window keeps the image it had when it was hidden. It stays out of sight until the new one is drawn.
        var handle = Handle;
        Cloak(handle, true);
        IsOpen = true;
        // First on the display, because the size in pixels depends on its scaling.
        var bounds = place(NativeWindowAppearance.Scale(this));
        AppWindow.Move(new PointInt32(bounds.X, bounds.Y));
        bounds = place(NativeWindowAppearance.Scale(this));
        AppWindow.MoveAndResize(new RectInt32(bounds.X, bounds.Y, bounds.Width, bounds.Height));
        AppWindow.Show();
        Activate();
        WindowActivation.GrantForeground();
        NativeMethods.SetForegroundWindow(handle);
        var frames = 0;
        // Windows may draw nothing for a while, for example under heavy load. The window then shows without waiting.
        _reveal = Reveal;
        _latest.Start();
        CompositionTarget.Rendered += Drawn;

        void Drawn(object? sender, RenderedEventArgs args)
        {
            // The first frame can still be the one from before the content changed.
            if (_reveal == Reveal && (!_root.IsLoaded || ++frames < 2)) return;
            CompositionTarget.Rendered -= Drawn;
            if (_reveal == Reveal) Reveal();
        }

        void Reveal()
        {
            _reveal = null; _latest.Stop();
            Cloak(handle, false);
            if (_opening is null) return;
            LastOpening = _opening.Elapsed.TotalMilliseconds;
            _opening = null;
            AppDiagnostics.Write($"flyout.opened delayMs={LastOpening:0}");
            (resultText is null ? _search : _resultText).Focus(FocusState.Programmatic);
        }
    }

    /// <summary>Hides the window without giving the focus to anything.</summary>
    internal void Hide()
    {
        if (!IsOpen) return;
        IsOpen = false; _keepOpen = false; _opening = null;
        AppWindow.Hide();
        _records = [];
        Clear(); _steps.Reset();
        _stage.Rest();
    }

    /// <summary>The window stays while a text is on its way to another app, although that app gets the focus.</summary>
    internal void KeepOpen() => _keepOpen = true;

    internal void Show(ReadinessView view) => _stage.Show(view);

    /// <summary>Says something above the dictations, or nothing for an empty text.</summary>
    internal void ShowNotice(string text, string? resultText = null)
    {
        _noticeText.Text = text;
        _resultText.Text = resultText ?? "";
        _resultText.Visibility = resultText is null ? Visibility.Collapsed : Visibility.Visible;
        _notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowTop();
        if (text.Length > 0 && _root.IsLoaded) Look.Announce(_noticeText);
    }

    /// <summary>New dictations arrived or old ones changed while the window is open.</summary>
    internal void RefreshRecords()
    {
        if (!IsOpen) return;
        var selected = _selected >= 0 ? _items[_selected].Record?.Id : null;
        _records = _services.Records();
        // The list is drawn with them when the user comes back to it.
        if (_steps.Setting is not null) return;
        // Nobody asked for the list again, so only what the user does is read out.
        Render(announce: false);
        if (selected is not null && _items.FindIndex(item => item.Record?.Id == selected) is >= 0 and var index) Select(index, announce: false);
    }

    private IntPtr Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private static void Cloak(IntPtr window, bool cloaked)
    {
        var value = cloaked ? 1 : 0;
        _ = NativeMethods.DwmSetWindowAttribute(window, 13, ref value, sizeof(int)); // DWMWA_CLOAK
    }

    private void Clear()
    {
        _rows.Children.Clear(); _items.Clear(); _selected = -1;
        _values.Clear(); _open = null; _recorder = null;
    }

    // The stage and the switches make room while the user searches. A notice stays.
    private void ShowTop()
    {
        var idle = _steps.Text.Trim().Length == 0;
        _top.Visibility = idle || _notice.Visibility == Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var part in _top.Children) if (part != _notice) part.Visibility = idle ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Render(bool announce = true)
    {
        var query = _steps.Text.Trim();
        Clear(); ShowTop();
        var now = DateTimeOffset.Now;
        var records = FlyoutContents.Dictations(_records, query, query.Length == 0 ? ShownDictations : FoundDictations);
        if (query.Length == 0)
        {
            foreach (var section in FlyoutContents.Sections(records, now))
            {
                var words = section.Group == HistoryDateGroup.Today ? FlyoutContents.WordsToday(_records, now) : 0;
                Heading(GroupTitle(section.Group), words == 0 ? "" : words == 1 ? Loc.T("1 word") : Loc.T("{0} words", words.ToString("N0", CultureInfo.CurrentCulture)));
                foreach (var record in section.Records) Add(DictationRow(record, now));
            }
        }
        else
        {
            var settings = _services.FindSettings(query);
            var (above, below) = FlyoutContents.Places(FlyoutContents.Commands(_services.Commands(), query), query, settings);
            AddCommands(above);
            if (records.Count > 0) Heading(Loc.T("Dictations"));
            foreach (var record in records) Add(DictationRow(record, now));
            if (settings.Count > 0) Heading(Loc.T("Settings"));
            foreach (var entry in settings) Add(SettingRow(entry));
            AddCommands(below);
        }
        if (_items.Count == 0)
        {
            var empty = Look.Text(query.Length > 0 ? Loc.T("No matches.") : Loc.T("Your dictations appear here."), 13, "MutedBrush");
            empty.Margin = new Thickness(12, 14, 12, 0);
            AutomationProperties.SetLiveSetting(empty, AutomationLiveSetting.Polite);
            _rows.Children.Add(empty);
            if (announce && query.Length > 0) Look.Announce(empty);
            return;
        }
        Number();
        Select(0, announce: announce && query.Length > 0);
    }

    private void AddCommands(IReadOnlyList<FlyoutCommand> commands)
    {
        if (commands.Count > 0) Heading(Loc.T("Commands"));
        foreach (var command in commands) Add(new FlyoutRow(command.Icon, command.Title, "", () => { Hide(); command.Run(); }));
    }

    private void Number()
    {
        for (var index = 0; index < _items.Count; index++)
        {
            AutomationProperties.SetPositionInSet(_items[index].Head, index + 1);
            AutomationProperties.SetSizeOfSet(_items[index].Head, _items.Count);
        }
    }

    private void Heading(string title, string detail = "")
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(12, _rows.Children.Count == 0 ? 8 : 14, 12, 6) };
        var heading = Look.Text(title, 16);
        heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        line.Children.Add(heading);
        if (detail.Length > 0) { var words = Look.Text(detail, 13, "MutedBrush"); words.VerticalAlignment = VerticalAlignment.Bottom; words.Margin = new Thickness(0, 0, 0, 1); line.Children.Add(words); }
        _rows.Children.Add(line);
    }

    private FlyoutRow DictationRow(TranscriptionRecord record, DateTimeOffset now)
    {
        var number = _items.Count(item => item.Record is not null);
        return new FlyoutRow(record, FlyoutContents.When(record.Timestamp, now, CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture),
            number < FlyoutKeys.Insertions ? number : null, () => Insert(record), () => Copy(record), () => { Hide(); _services.OpenLarge(record); });
    }

    private void Add(FlyoutRow row)
    {
        var index = _items.Count;
        row.Head.Click += (_, _) =>
        {
            // A command or a setting has nothing to unfold.
            if (row.Record is null) { row.Run(); return; }
            Select(index);
            _search.Focus(FocusState.Programmatic);
        };
        row.Head.DoubleTapped += (_, _) => { if (row.Record is not null) row.Run(); };
        _items.Add(row); _rows.Children.Add(row);
    }

    private void Select(int index, bool announce = true)
    {
        if (index < 0 || index >= _items.Count) return;
        if (_selected >= 0 && _selected < _items.Count) _items[_selected].Selected = false;
        _selected = index;
        var row = _items[index];
        row.Selected = true;
        if (_room.ActualHeight > 0)
        {
            // The entry unfolds first, so its new height counts.
            _scroll.UpdateLayout();
            var parts = Parts();
            // The first entry stays below its heading and the stage.
            Settle(index == 0 ? 0 : FlyoutRest.Showing(parts, _room.ActualHeight, _scroll.VerticalOffset, parts.Count - _rows.Children.Count + _rows.Children.IndexOf(row)), forward: false, animate: false);
        }
        if (announce) Say(Loc.T("{0}, {1} of {2}", row.Spoken, index + 1, _items.Count));
    }

    private List<FlyoutPart> Parts()
    {
        var parts = new List<FlyoutPart>();
        foreach (var part in _top.Children.Concat(_rows.Children).OfType<FrameworkElement>())
        {
            var above = part.Parent == _top ? _top.ActualOffset.Y : _rows.ActualOffset.Y;
            var top = above + part.ActualOffset.Y;
            // A little air above a heading, none above an entry, whose neighbour is close.
            parts.Add(new(parts.Count == 0 ? 0 : top - (part is FlyoutRow ? 1 : 8), top + part.ActualHeight, part is FlyoutRow));
        }
        return parts;
    }

    // Windows reports sizes and scrolling during its layout. The list changing its own height and place in there could
    // start the next round of the same layout without end, which ends the app. So it settles once after that.
    private void SettleSoon()
    {
        if (_settling) return;
        _settling = DispatcherQueue.Enqueue(() =>
        {
            _settling = false;
            // Only the user scrolls past the place where the list rests.
            if (IsOpen) Settle(_scroll.VerticalOffset, _scroll.VerticalOffset > _rest + 0.5);
        });
    }

    // Lets the list rest where no entry is cut off.
    private void Settle(double wanted, bool forward, bool animate = true)
    {
        if (_room.ActualHeight <= 0) return;
        var (offset, height) = FlyoutRest.At(Parts(), ((FrameworkElement)_scroll.Content).ActualHeight, _room.ActualHeight, _rest, wanted, forward);
        _rest = offset;
        if (Math.Abs(_scroll.Height - height) > 0.5 || double.IsNaN(_scroll.Height))
        {
            _scroll.Height = height;
            // How far the list can scroll depends on its height.
            _scroll.UpdateLayout();
        }
        if (Math.Abs(_scroll.VerticalOffset - offset) > 0.5) _scroll.ChangeView(null, offset, null, !animate || !Look.Motion);
    }

    // The focus stays in the search field while the arrow keys choose, so the choice is read out from there.
    private void Say(string text)
    {
        if (!_search.IsLoaded) return;
        (FrameworkElementAutomationPeer.FromElement(_search) ?? FrameworkElementAutomationPeer.CreatePeerForElement(_search))
            ?.RaiseNotificationEvent(AutomationNotificationKind.ItemAdded, AutomationNotificationProcessing.MostRecent, text, "flyout-selection");
    }

    // One text at a time: another choice while the first one waits for a held key would only replace the clipboard.
    private void Insert(TranscriptionRecord record) { if (!_keepOpen) _services.Insert(record); }

    private async void Copy(TranscriptionRecord record)
    {
        var copied = await _services.Copy(record);
        if (copied) _items.FirstOrDefault(item => item.Record == record)?.ShowCopied();
        Say(copied ? Loc.T("Copied to the clipboard.") : Loc.T("Could not copy. Try again."));
    }

    private void Keys(object sender, KeyRoutedEventArgs e)
    {
        static bool Down(VirtualKey key) => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & global::Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
        var (control, alt, shift) = (Down(VirtualKey.Control), Down(VirtualKey.Menu), Down(VirtualKey.Shift));
        // An open list of choices handles its own keys.
        if (_keepOpen || Workflow.IsPopupOpen || Microphone.IsPopupOpen || _language.IsPopupOpen) return;
        if (_recorder is { } recorder) { RecorderKeys(recorder, e); return; }
        if (Look.HasFocus(_resultText) && e.Key != VirtualKey.Escape) return;
        if (FlyoutKeys.InsertedRow((int)e.Key, control, alt, shift) is { } number)
        {
            e.Handled = true;
            if (_items.Where(item => item.Record is not null).ElementAtOrDefault(number) is { } chosen && !e.KeyStatus.WasKeyDown) chosen.Run();
            return;
        }
        var inList = Look.HasFocus(_search) || _items.Any(item => ReferenceEquals(FocusManager.GetFocusedElement(_root.XamlRoot), item.Head));
        switch (e.Key)
        {
            case VirtualKey.Escape:
                e.Handled = true;
                // One press is one step, however long it is held.
                if (e.KeyStatus.WasKeyDown || StepBack()) break;
                Hide(); _services.Returned();
                break;
            case VirtualKey.Down or VirtualKey.Up when !alt:
                e.Handled = true;
                if (_items.Count > 0) Select(WorkflowPalette.Move(_selected, e.Key == VirtualKey.Down ? 1 : -1, _items.Count));
                _search.Focus(FocusState.Programmatic);
                break;
            case VirtualKey.Enter when inList && !e.KeyStatus.WasKeyDown && _selected >= 0:
                e.Handled = true;
                if (control) _items[_selected].Open?.Invoke(); else _items[_selected].Run();
                break;
            case VirtualKey.C when control && !alt && !shift && _search.SelectionLength == 0 && _selected >= 0 && _items[_selected].Record is { } record:
                e.Handled = true;
                Copy(record);
                break;
        }
    }

    private static string GroupTitle(HistoryDateGroup group) => group switch
    {
        HistoryDateGroup.Today => Loc.T("Today"), HistoryDateGroup.Yesterday => Loc.T("Yesterday"), HistoryDateGroup.ThisWeek => Loc.T("This Week"),
        HistoryDateGroup.ThisMonth => Loc.T("This Month"), _ => Loc.T("Older")
    };
}
