using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TypeWhisper.WinUI.Platform;
using global::Windows.System;
using global::Windows.UI.Core;

namespace TypeWhisper.WinUI;

// Local UI capture only: installs no keyboard hook, RegisterHotKey or production settings.
public sealed class ShortcutRecorder : UserControl
{
    private static WeakReference<ShortcutRecorder>? _active;
    internal static bool AnyEditing => _active?.TryGetTarget(out var recorder) == true && recorder.IsEditing;
    /// <summary>Raised on the UI thread when <see cref="AnyEditing"/> may have changed.</summary>
    internal static event Action? EditingChanged;
    // RegisterHotKey consumes the main key before XAML can capture it. Keep the
    // reservation and route its actual chord to the open editor instead of running it.
    internal static bool CaptureRegisteredShortcut(string chord)
    {
        if (_active is null || !_active.TryGetTarget(out var recorder) || !recorder.IsEditing || !recorder.IsLoaded) return false;
        if (recorder.IsCapturing)
        {
            recorder._hasMainKey = true;
            recorder.Candidate(chord);
        }
        return true;
    }
    // WinUI raises no key events for F16 and F17, and a key that another program reserved with RegisterHotKey
    // reaches no window at all. The dictation hook sees both. Keys that do arrive as routed events record the
    // same shortcut again.
    internal static void CaptureHookKey(int key)
    {
        if (_active is null || !_active.TryGetTarget(out var recorder) || !recorder.IsCapturing || !recorder.InFront) return;
        // Read now: a short press can be over before the queue runs.
        var modifiers = HeldModifiers();
        if (!ShortcutKeys.RecordsFromHook(key, modifiers.Length > 0)) return;
        recorder.DispatcherQueue.Enqueue(() => { if (recorder.IsCapturing && recorder.IsLoaded) recorder.MainKey(modifiers, key); });
    }
    // Keys typed into another app while the editor is open are not meant for it.
    private bool InFront => IsLoaded && XamlRoot?.ContentIslandEnvironment is { } island
        && Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId) == NativeMethods.GetForegroundWindow();
    private readonly string _key;
    private readonly Func<string, string?>? _commit;
    private readonly string _defaultValue;
    private readonly Dictionary<string, string> _values;
    private readonly Func<IEnumerable<(string Key, string Label, string Value)>> _bindings;
    private readonly TextBlock _value;
    private readonly TextBlock _hint;
    private readonly HandCursorButton _record;
    private readonly HandCursorButton _apply;
    private readonly StackPanel _editActions;
    private readonly StackPanel _normalActions;
    private readonly ShortcutWrapPanel _shortcuts = new() { Spacing = 8 };
    private readonly HandCursorButton _add;
    private readonly Border _shell;
    private readonly bool _compact;
    private readonly Func<string, ShortcutProblem?>? _problem;
    private readonly string _label;
    private int _editingIndex = -1;
    private string _candidate = "";
    private string _heldModifiers = "";
    private readonly HashSet<string> _downModifiers = [];
    private bool _hasMainKey;
    private bool _altGr;
    private bool _startingCapture;
    private bool _commitRefreshQueued;
    internal bool IsCapturing { get; private set; }
    internal bool IsEditing { get; private set; }

    /// <param name="compact">Shows the keys and buttons only, for a place that already names the shortcut.</param>
    /// <param name="problem">Why the saved shortcut does not work, shown below the keys.</param>
    internal ShortcutRecorder(string key, string label, string defaultValue, Dictionary<string, string> values,
        Func<IEnumerable<(string Key, string Label, string Value)>> bindings, Func<string, string?>? commit = null, string? moduleSubtitle = null, bool compact = false, Func<string, ShortcutProblem?>? problem = null)
    {
        _key = key; _label = label; _defaultValue = defaultValue; _values = values; _bindings = bindings;
        _commit = commit; _compact = compact; _problem = problem;
        var panel = new StackPanel { Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var bindingsRow = new Grid { ColumnSpacing = 8 };
        bindingsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bindingsRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bindingsRow.Children.Add(_shortcuts);
        panel.Children.Add(bindingsRow);
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TypeWhisperGlyph { Kind = "keyboard", Width = 18, Height = 18 });
        _value = Text("", 14); Grid.SetColumn(_value, 1); row.Children.Add(_value);
        var action = Text(Loc.T("Record"), 12); Grid.SetColumn(action, 2); row.Children.Add(action);
        _record = Button(row, "SecondaryButtonStyle", Loc.T("Record {0} shortcut", label));
        _record.MinHeight = 44; _record.HorizontalAlignment = HorizontalAlignment.Stretch;
        _record.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        if (compact) { _record.BorderThickness = new Thickness(2); _record.Padding = new Thickness(11, 6, 11, 6); }
        _record.Click += (_, _) => Begin(_editingIndex); panel.Children.Add(_record);
        _hint = Text("", 12, true);
        AutomationProperties.SetLiveSetting(_hint, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        panel.Children.Add(_hint);
        _normalActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var reset = Button(new TypeWhisperGlyph
        {
            Kind = "restore", Width = 16, Height = 16,
            Foreground = (Brush)Application.Current.Resources["MutedBrush"]
        }, "IconButtonStyle", Loc.T("Reset {0} shortcuts", label));
        ToolTipService.SetToolTip(reset, Loc.T("Restore defaults"));
        reset.MinWidth = 32; reset.Padding = new Thickness(6);
        reset.Click += (_, _) => SetValue(_defaultValue);
        _add = Button(new FontIcon { Glyph = "\uE710", FontSize = 14 }, "SecondaryButtonStyle", Loc.T("Add {0} shortcut", label));
        _add.MinWidth = 34; _add.MinHeight = 34; _add.Padding = new Thickness(6);
        ToolTipService.SetToolTip(_add, Loc.T("Add another shortcut"));
        _add.Click += (_, _) => Begin();
        _normalActions.Children.Add(_add); _normalActions.Children.Add(reset);
        Grid.SetColumn(_normalActions, 1); bindingsRow.Children.Add(_normalActions);
        _editActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Visibility = Visibility.Collapsed };
        _apply = Button(Loc.T("Use shortcut"), "PrimaryButtonStyle", Loc.T("Use {0} shortcut", label));
        _apply.Click += (_, _) => Apply();
        var cancel = Button(Loc.T("Cancel"), "SecondaryButtonStyle", Loc.T("Cancel {0} shortcut capture", label));
        cancel.Click += (_, _) => Cancel();
        _editActions.Children.Add(_apply); _editActions.Children.Add(cancel); panel.Children.Add(_editActions);
        var (icon, description) = key switch
        {
            "MainDictationHotkeys" => ("microphone", Loc.T("Your everyday dictation")),
            "CancelProcessingHotkeys" => ("keyboard", Loc.T("Cancel final dictation processing or an active selected-text workflow")),
            "PushToTalkHotkey" => ("run", Loc.T("Speak while holding")),
            "ToggleOnlyHotkeys" => ("pause", Loc.T("Press to start or stop")),
            "HoldOnlyHotkeys" => ("keyboard", Loc.T("Record while held down")),
            "RecentTranscriptionsHotkeys" => ("history", Loc.T("Open recent transcripts")),
            "CopyLastTranscriptionHotkeys" => ("file", Loc.T("Copy the last dictation from this session")),
            "PasteLastTranscriptionHotkeys" => ("text", Loc.T("Insert the last dictation from this session into the focused app")),
            "ReadLastTranscriptionHotkeys" => ("audio", Loc.T("Read last dictation aloud; press again to stop")),
            "WorkflowPaletteHotkeys" => ("workflow", Loc.T("Run a text workflow")),
            "WorkflowSelectedTextHotkeys" => ("workflow", Loc.T("Activate this workflow · saved when you save the workflow")),
            // A module action describes itself.
            _ when ModuleHotkeys.TryActionId(key, out _) => ("keyboard", moduleSubtitle ?? ""),
            _ => ("recordings", Loc.T("Open the audio recorder"))
        };
        var layout = new Grid { ColumnSpacing = 14 };
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.5, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(10), VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)Application.Current.Resources["ElevatedBrush"],
            Child = new TypeWhisperGlyph { Kind = icon, Width = 19, Height = 19 }
        });
        var copy = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        var heading = Text(label, 14); heading.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        copy.Children.Add(heading);
        if (description.Length > 0) copy.Children.Add(Text(description, 12, true));
        if (key == "CancelProcessingHotkeys") ToolTipService.SetToolTip(copy,
            Loc.T("Saved global shortcut. Requests cancellation of final dictation processing or an active selected-text workflow without starting a recording. It does not cancel Recorder or file-transcription work. Use a main key; modifier-only shortcuts are unsupported."));
        Grid.SetColumn(copy, 1); layout.Children.Add(copy);
        Grid.SetColumn(panel, 2); layout.Children.Add(panel);
        _shell = new Border
        {
            Child = layout, Padding = new Thickness(12, 14, 12, 14), CornerRadius = new CornerRadius(8),
            BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent), BorderThickness = new Thickness(1)
        };
        Content = _shell;
        if (compact)
        {
            layout.Children.Clear(); layout.ColumnDefinitions.Clear();
            layout.Children.Add(panel); Grid.SetColumn(panel, 0);
            _shell.Padding = new Thickness(0);
            _shell.BorderThickness = new Thickness(0);
        }
        else SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < 640;
            Grid.SetRow(panel, narrow ? 1 : 0); Grid.SetColumn(panel, narrow ? 1 : 2);
            Grid.SetColumnSpan(panel, narrow ? 2 : 1); Grid.SetColumnSpan(copy, narrow ? 2 : 1);
            panel.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(0);
        };
        // Buttons mark pointer presses handled, so listen to handled ones as well.
        AddHandler(PointerPressedEvent, new PointerEventHandler(CapturePointer), true);
        Unloaded += (_, _) => Cancel(false);
        LostFocus += (_, _) => DispatcherQueue.Enqueue(() =>
        {
            if (!IsEditing || _startingCapture || XamlRoot is null) return;
            for (var focused = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject; focused is not null; focused = VisualTreeHelper.GetParent(focused))
                if (ReferenceEquals(focused, this)) return;
            Cancel(false);
        });
        Refresh();
    }

    private static TextBlock Text(string text, double size, bool muted = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
        Foreground = (Brush)Application.Current.Resources[muted ? "MutedBrush" : "TextBrush"]
    };
    private static HandCursorButton Button(object content, string style, string name)
    {
        var button = new HandCursorButton { Content = content, Style = (Style)Application.Current.Resources[style] };
        AutomationProperties.SetName(button, name); return button;
    }
    private string[] Current => ShortcutRules.Split(_values.GetValueOrDefault(_key, _defaultValue));
    private void Refresh()
    {
        _shortcuts.Children.Clear();
        var current = Current;
        if (current.Length == 0)
        {
            var empty = Button(Text(Loc.T("Set shortcut"), 12, true), "IconButtonStyle", Loc.T("Set {0} shortcut", _label));
            empty.HorizontalAlignment = HorizontalAlignment.Stretch;
            empty.HorizontalContentAlignment = HorizontalAlignment.Right;
            empty.Click += (_, _) => Begin();
            _shortcuts.Children.Add(empty);
        }
        for (var i = 0; i < current.Length; i++)
        {
            var index = i;
            var chord = current[i];
            var spoken = ShortcutKeys.Display(chord, ShortcutKeys.LayoutCharacter);
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.HorizontalAlignment = HorizontalAlignment.Right;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (var keycap in chord.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                content.Children.Add(new Border
                {
                    Background = (Brush)Application.Current.Resources["ElevatedBrush"],
                    BorderBrush = (Brush)Application.Current.Resources["HairlineBrush"], BorderThickness = new Thickness(1, 1, 1, 2),
                    CornerRadius = new CornerRadius(5), Padding = new Thickness(7, 4, 7, 4), MinWidth = 28,
                    Child = Text(ShortcutKeys.Label(keycap, ShortcutKeys.LayoutCharacter), 12)
                });
            var edit = Button(content, "IconButtonStyle", Loc.T("Edit {0} shortcut {1}", _label, spoken));
            edit.MinHeight = 34; edit.Padding = new Thickness(2);
            edit.HorizontalAlignment = HorizontalAlignment.Right;
            edit.HorizontalContentAlignment = HorizontalAlignment.Left;
            edit.Click += (_, _) => Begin(index);
            ToolTipService.SetToolTip(edit, Loc.T("Change this shortcut"));
            row.Children.Add(edit);
            var remove = Button(new FontIcon { Glyph = "\uE711", FontSize = 12, Foreground = (Brush)Application.Current.Resources["MutedBrush"] }, "IconButtonStyle", Loc.T("Remove {0} shortcut {1}", _label, spoken));
            remove.MinWidth = 28; remove.MinHeight = 28; remove.Padding = new Thickness(6);
            ToolTipService.SetToolTip(remove, Loc.T("Remove this shortcut"));
            remove.Click += (_, _) =>
            {
                SetValue(ShortcutRules.RemoveAt(Current, index));
                _add.Focus(FocusState.Keyboard);
            };
            Grid.SetColumn(remove, 1); row.Children.Add(remove);
            _shortcuts.Children.Add(row);
        }
        _record.Visibility = Visibility.Collapsed;
        Hint(Problem?.Reason ?? "", problem: true);
        _shell.BorderBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }
    private ShortcutProblem? Problem => _problem?.Invoke(_key);
    private void Hint(string text, bool problem = false)
    {
        _hint.Text = text; _hint.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        _hint.Foreground = (Brush)Application.Current.Resources[problem ? "DangerBrush" : "MutedBrush"];
    }
    // Of several shortcuts, the one that does not work is the one to change.
    internal void StartEditing() => Begin(Current.Length > 0 ? Math.Max(0, Array.FindIndex(Current, chord => ShortcutRules.Normalize(chord) == Problem?.Chord)) : -1);

    private void Begin(int index = -1)
    {
        if (_commitRefreshQueued) return;
        if (_active?.TryGetTarget(out var previous) == true && !ReferenceEquals(previous, this)) previous.Cancel(false);
        _active = new(this);
        _editingIndex = index;
        _startingCapture = true;
        IsEditing = IsCapturing = true; _candidate = _heldModifiers = ""; _hasMainKey = _altGr = false;
        EditingChanged?.Invoke();
        _downModifiers.Clear();
        _value.Text = Loc.T("Press shortcut…");
        _record.Visibility = Visibility.Visible;
        // The field keeps its colors, and a blue frame shows that it records. Without a card around it, the field has the frame.
        var accent = (Brush)Application.Current.Resources["AccentBrush"];
        if (_compact) _record.BorderBrush = accent; else _shell.BorderBrush = accent;
        _shortcuts.IsHitTestVisible = false;
        foreach (var control in _shortcuts.Children.OfType<Grid>().SelectMany(row => row.Children).OfType<Control>().Concat(_shortcuts.Children.OfType<Control>())) control.IsEnabled = false;
        Hint(Loc.T("Press keys or click here with the middle or a side mouse button, then choose Use shortcut. Esc cancels; Tab moves to the buttons."));
        _apply.IsEnabled = false;
        _normalActions.Visibility = Visibility.Collapsed; _editActions.Visibility = Visibility.Visible;
        DispatcherQueue.Enqueue(() =>
        {
            if (IsEditing)
            {
                _record.UpdateLayout();
                _record.Focus(FocusState.Programmatic);
            }
            _startingCapture = false;
        });
    }
    internal void Cancel(bool focus = true)
    {
        if (!IsEditing) return;
        IsEditing = IsCapturing = false;
        EditingChanged?.Invoke();
        _shortcuts.IsHitTestVisible = true;
        foreach (var control in _shortcuts.Children.OfType<Grid>().SelectMany(row => row.Children).OfType<Control>().Concat(_shortcuts.Children.OfType<Control>())) control.IsEnabled = true;
        _normalActions.Visibility = Visibility.Visible; _editActions.Visibility = Visibility.Collapsed;
        Refresh(); if (focus) _add.Focus(FocusState.Keyboard);
    }
    private void SetValue(string value)
    {
        if (_commitRefreshQueued) return;
        var conflict = ShortcutRules.Split(value).Select(chord => ShortcutRules.Conflict(chord, _key, _bindings())).FirstOrDefault(error => error is not null);
        if (conflict is not null) { Hint(conflict); return; }
        var commitError = _commit?.Invoke(value);
        // Main may update _values to the actual native binding even on rollback failure.
        // Rebuild chips only after the current input callback has returned.
        if (commitError is null) _values[_key] = value;
        _commitRefreshQueued = true;
        _apply.IsEnabled = false;
        DispatcherQueue.Enqueue(() =>
        {
            _commitRefreshQueued = false;
            if (!IsLoaded) return;
            if (IsEditing) Cancel(false); else Refresh();
            if (commitError is not null) Hint(commitError);
        });
    }
    private void Apply()
    {
        if (_candidate.Length == 0 || Validate(_candidate) is not null) return;
        SetValue(ShortcutRules.Upsert(Current, _editingIndex, _candidate)); _add.Focus(FocusState.Keyboard);
    }
    // Cancellation uses RegisterHotKey rather than the dictation modifier-only hook.
    private string? Validate(string candidate) => ShortcutRules.Validate(candidate, allowModifiersOnly: _key is not ("CancelProcessingHotkeys" or "WorkflowSelectedTextHotkeys" or "RecentTranscriptionsHotkeys" or "CopyLastTranscriptionHotkeys" or "PasteLastTranscriptionHotkeys" or "ReadLastTranscriptionHotkeys" or "WorkflowPaletteHotkeys" or "RecorderToggleHotkeys")
        && !ModuleHotkeys.TryActionId(_key, out _))
        ?? ShortcutRules.Duplicate(candidate, Current, _editingIndex)
        ?? ShortcutRules.WindowsConflict(candidate)
        ?? ShortcutRules.AltGrConflict(candidate, ShortcutKeys.AltGrCharacter)
        ?? ShortcutRules.Conflict(candidate, _key, _bindings());
    private void Candidate(string candidate)
    {
        _candidate = candidate;
        var error = Validate(candidate);
        _value.Text = ShortcutKeys.Display(candidate, ShortcutKeys.LayoutCharacter);
        _hint.Text = error ?? ShortcutRules.LoneKeyWarning(candidate) ?? Loc.T("Ready to use. Choose Use shortcut or press Enter to confirm.");
        _apply.IsEnabled = error is null;
    }
    private static bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
    // AltGr sets left Ctrl and right Alt. Like the dictation hook, count it only with a main key.
    private static string Modifiers(bool mainKey = true)
    {
        var altGr = !mainKey && DictationHotkeyRegistration.AltGrControlDown;
        return Modifiers(Down(VirtualKey.RightControl) || Down(VirtualKey.Control) && !altGr,
            Down(VirtualKey.LeftMenu) || Down(VirtualKey.Menu) && !altGr, Down(VirtualKey.Shift),
            Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows));
    }
    private static string Modifiers(bool ctrl, bool alt, bool shift, bool win) => string.Join("+",
        new[] { ctrl ? "Ctrl" : "", alt ? "Alt" : "", shift ? "Shift" : "", win ? "Win" : "" }.Where(value => value.Length > 0));
    // The thread's key state lags behind a keyboard hook, so the hook asks for the state right now.
    private static string HeldModifiers()
    {
        static bool Held(int key) => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0;
        return Modifiers(Held(0x11), Held(0x12), Held(0x10), Held(0x5B) || Held(0x5C));
    }
    private static bool AltGrKey(KeyRoutedEventArgs e) => e.Key is VirtualKey.Control or VirtualKey.LeftControl && !e.KeyStatus.IsExtendedKey
        || e.Key is VirtualKey.Menu or VirtualKey.RightMenu && e.KeyStatus.IsExtendedKey;
    private static bool Modifier(VirtualKey key) => key is VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl
        or VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift
        or VirtualKey.LeftWindows or VirtualKey.RightWindows;
    private static string ModifierName(VirtualKey key) => key switch
    {
        VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl => "Ctrl",
        VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu => "Alt",
        VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift => "Shift",
        _ => "Win"
    };
    internal void CaptureKeyDown(KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape) { Cancel(); e.Handled = true; return; }
        if (e.Key == VirtualKey.Tab) { IsCapturing = false; return; }
        e.Handled = true;
        // The keyboard hook has already passed on the key behind an input method.
        if (ShortcutKeys.IsTextInput((int)e.Key)) return;
        var modifiers = Modifiers();
        if (e.Key == VirtualKey.Enter && modifiers.Length == 0 && _apply.IsEnabled) { Apply(); return; }
        if (AltGrKey(e))
        {
            _altGr = DictationHotkeyRegistration.AltGrControlDown;
            if (_altGr) return;
        }
        if (Modifier(e.Key))
        {
            if (!_hasMainKey)
            {
                // The routed event can precede the thread's modifier-state update.
                // Include its key explicitly and retain the full chord through release.
                var pressed = ModifierName(e.Key);
                if (_downModifiers.Count == 0) { _heldModifiers = ""; _candidate = ""; _apply.IsEnabled = false; }
                _downModifiers.Add(pressed);
                _heldModifiers = string.Join("+", (_heldModifiers + "+" + Modifiers(mainKey: false) + "+" + pressed)
                    .Split('+', StringSplitOptions.RemoveEmptyEntries).Distinct());
                _value.Text = _heldModifiers.Replace("+", " + ") + " + …";
            }
            return;
        }
        MainKey(modifiers, (int)e.Key);
    }
    private void MainKey(string modifiers, int key)
    {
        _hasMainKey = true;
        var name = ShortcutKeys.Token(key);
        Candidate(modifiers.Length == 0 ? name : $"{modifiers}+{name}");
    }
    // The middle and side mouse buttons, pressed over the editor. A shortcut that already uses the
    // button never arrives here; its mouse hook passes it on through CaptureRegisteredShortcut.
    private void CapturePointer(object sender, PointerRoutedEventArgs e)
    {
        if (!IsCapturing || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var key = e.GetCurrentPoint(this).Properties.PointerUpdateKind switch
        {
            PointerUpdateKind.MiddleButtonPressed => 0x04,
            PointerUpdateKind.XButton1Pressed => 0x05,
            PointerUpdateKind.XButton2Pressed => 0x06,
            _ => 0
        };
        if (key == 0) return;
        e.Handled = true;
        MainKey(Modifiers(), key);
    }
    internal void CaptureKeyUp(KeyRoutedEventArgs e)
    {
        if (!IsCapturing) return;
        // The hook has already seen AltGr's release here, so use the state from its key-down.
        // Windows releases AltGr's Ctrl before its right Alt.
        if (_altGr && AltGrKey(e))
        {
            _altGr = e.Key is VirtualKey.Control or VirtualKey.LeftControl;
            e.Handled = true; return;
        }
        if (Modifier(e.Key))
        {
            _downModifiers.Remove(ModifierName(e.Key));
            if (!_hasMainKey && _heldModifiers.Length > 0)
            {
                // Some native modifier combinations omit a routed key-down but
                // still deliver key-up. Preserve that released key in the chord.
                _heldModifiers = string.Join("+", (_heldModifiers + "+" + ModifierName(e.Key))
                    .Split('+', StringSplitOptions.RemoveEmptyEntries).Distinct());
                Candidate(_heldModifiers);
            }
        }
        e.Handled = true;
    }
}
