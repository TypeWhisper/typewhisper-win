using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using TypeWhisper.Presentation;
using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.WinUI;

internal sealed class DictationHotkeyRegistration : IShortcutRegistrationBackend, IMouseShortcutHandler, IDisposable
{
    private readonly HotkeyRegistration _regular;
    private readonly NativeMethods.HookProc _callback;
    private IntPtr _hook;
    private bool _interrupted;
    private HashSet<string> _bindings = [];
    private HybridHotkeyState _state = new();
    private bool _disposed;
    // The mouse hook thread decides which clicks a shortcut owns; the gesture itself runs on the UI thread.
    private readonly object _mouseLock = new();
    private readonly MouseShortcutPresses _mousePresses = new();
    private readonly Func<bool>? _paused;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _queue;
    // Windows calls every low-level keyboard hook once per key event on the UI thread, and every key of every app waits
    // for it. A shortcut with an ordinary key starts through WM_HOTKEY, so the hook is installed only
    // - while a dictation runs, to see the release of the shortcut and keys that do not belong to it,
    // - while a shortcut is assigned that RegisterHotKey cannot report (_alwaysHooked), or
    // - while a shortcut is recorded in the editor (main dictation only): the hook keeps AltGrControlDown current and
    //   passes on the keys that no window receives.
    private bool _alwaysHooked;
    private bool _dictationRunning;
    private readonly bool _servesEditor;
    private readonly Func<bool> _isRecording;
    private readonly Func<RecordingMode> _mode;
    private readonly Action<HybridHotkeyAction?> _dispatch;
    private readonly Action<string>? _reportError;
    // A shortcut held while an app with higher rights is in front, see RepeatedShortcut.
    private RepeatedShortcut? _repeated;
    // Runs while a shortcut that started with WM_HOTKEY is held, in case the hook misses the release.
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _releaseTimer;
    // Owned clicks in input order. Windows passes input to the hooks one event at a time, so every click queued here
    // happened before the keyboard event the UI thread is about to handle. The keyboard hook handles them first,
    // and the gesture always sees the order Windows saw.
    private readonly ConcurrentQueue<(int Key, bool Down, uint Time, string? Chord, bool Editing)> _mouseEvents = new();
    private readonly Action _drainMouse;
    // Mouse presses that a shortcut owns never reach Windows' key state, so held buttons are tracked here (UI thread).
    private readonly HashSet<int> _mouseDown = [];
    private HashSet<int> _mouseButtons = [];
    private bool _mouseHooked;
    public string Value { get; private set; } = "";
    // Lets the shortcut recorder tell AltGr from a real Ctrl, which XAML key events cannot.
    internal static bool AltGrControlDown { get; private set; }
    internal DictationHotkeyRegistration(Microsoft.UI.Xaml.Window window, Action<HybridHotkeyAction> invoke, Func<bool> isRecording,
        Func<RecordingMode>? recordingMode = null, Func<bool>? paused = null, int idBase = 0x6500, bool servesEditor = true, Action<string>? reportError = null)
    {
        recordingMode ??= () => RecordingMode.Hybrid;
        _isRecording = isRecording; _mode = recordingMode;
        _paused = paused;
        _servesEditor = servesEditor;
        _reportError = reportError;
        _queue = window.DispatcherQueue;
        _releaseTimer = _queue.CreateTimer();
        _releaseTimer.Interval = TimeSpan.FromMilliseconds(50);
        _releaseTimer.OnTick(() => ObserveRelease());
        _regular = new(window, Registered, idBase);
        void Dispatch(HybridHotkeyAction? action)
        {
            // The hook runs on the installing UI thread. The receiver only captures
            // intent here and schedules audio work through its bounded coordinator.
            // This preserves event-time readiness before a long UI queue can drain.
            if (action is not null && !_disposed && !ShortcutRecorder.AnyEditing) invoke(action.Value);
        }
        _dispatch = Dispatch;
        void Feed(int key, bool down, uint time)
        {
            var mode = recordingMode();
            var now = InputEventTiming.Now;
            // Two SystemParametersInfo calls; read only for an event that compares a gap, at most once per event.
            _state.ReadLostReleaseFrom(LostReleaseFromRepeatTiming);
            var action = _state.Key(key, down, now - InputEventTiming.Age(time, now), _bindings, isRecording(), mode, paused?.Invoke() == true,
                Held, stale: InputEventTiming.IsStale(time, now));
            // Input sent inside the hook reaches the app before the event the hook is handling, so here before Alt is up.
            if (_state.ReleasesUsedAlt) AltMenuMask.Send();
            Dispatch(action);
            LogDroppedKeys(_state.DroppedKeys, time);
        }
        void Mouse(int key, bool down, uint time, string? chord, bool editing)
        {
            if (editing)
            {
                // Like a reserved keyboard chord, the press goes to the open shortcut editor instead of dictation.
                _state = new(); _mouseDown.Clear();
                if (chord is not null) ShortcutRecorder.CaptureRegisteredShortcut(chord);
                return;
            }
            // Mouse buttons don't repeat: a second press without a release in between follows a lost release.
            if (down && _mouseDown.Contains(key)) { Feed(key, false, time); _mouseDown.Remove(key); }
            // Like Windows' key state seen from a keyboard hook, a button counts as held until its release is handled.
            Feed(key, down, time);
            if (down) _mouseDown.Add(key); else _mouseDown.Remove(key);
        }
        _drainMouse = () =>
        {
            while (_mouseEvents.TryDequeue(out var click))
                if (!_disposed && !_interrupted) Mouse(click.Key, click.Down, click.Time, click.Chord, click.Editing);
        };
        _callback = (code, message, data) =>
        {
            if (code >= 0 && !_interrupted && !_disposed)
            {
                var key = Marshal.PtrToStructure<NativeMethods.KeyboardHookData>(data);
                var altGr = ShortcutKeys.IsAltGrControl(key.Key, key.Scan);
                var pressed = message.ToInt64() is 0x100 or 0x104;
                // A real left Ctrl or the right Alt release also ends AltGr, in case its Ctrl release was missed.
                if (key.Key == 0xA2 || key.Key == 0xA5 && !pressed) AltGrControlDown = altGr && pressed;
                // Earlier clicks first, so a modifier released after a click is not handled before it.
                _drainMouse();
                // Keys injected by other tools count like physical ones; only our own paste, copy and media keys are skipped.
                if (!OwnKeyboardInput.Sent(key.Flags, key.Extra))
                {
                    var down = message.ToInt64() is 0x100 or 0x104;
                    var up = message.ToInt64() is 0x101 or 0x105;
                    if (ShortcutRecorder.AnyEditing)
                    {
                        _state = new();
                        if (down && _servesEditor) ShortcutRecorder.CaptureHookKey((int)key.Key);
                    }
                    else if (down || up) Feed(altGr ? HybridHotkeyState.AltGrControl : (int)key.Key, down, key.Time);
                }
            }
            return NativeMethods.CallNextHookEx(IntPtr.Zero, code, message, data);
        };
        if (servesEditor) ShortcutRecorder.EditingChanged += ObserveEditing;
    }

    private bool Held(int key) => ShortcutKeys.IsMouseButton(key) ? _mouseDown.Contains(key)
        : (NativeMethods.GetAsyncKeyState(key == HybridHotkeyState.AltGrControl ? 0xA2 : key) & 0x8000) != 0;

    // Counts installed shortcut hooks, so the Esc/Enter hook knows when one was installed in front of it (UI thread).
    internal static int HookInstallations { get; private set; }
    private bool NeedsHook => _alwaysHooked || _dictationRunning || _servesEditor && ShortcutRecorder.AnyEditing;

    /// <summary>Installs the hook for the dictation that starts, or removes it once nothing needs it anymore.</summary>
    /// <returns>Null, or why the hook could not be installed.</returns>
    internal string? ObserveDictation(bool running)
    {
        if (_disposed) return null;
        // Without a shortcut there is no press to follow.
        _dictationRunning = running && _bindings.Count > 0;
        return UpdateHook();
    }

    private void ObserveEditing()
    {
        // The editor also works without the hook; it then misses only keys that no window receives.
        if (!_disposed && UpdateHook() is not null) AppDiagnostics.Write("shortcut.editor-hook.failed");
    }

    private string? UpdateHook()
    {
        if (NeedsHook) return StartKeyboard();
        StopKeyboard();
        return null;
    }

    // A press of a shortcut with an ordinary key. Windows posts it after the keyboard hooks have seen the key.
    private void Registered(string chord, bool stale)
    {
        if (_disposed || _interrupted || ShortcutRecorder.AnyEditing) return;
        var now = InputEventTiming.Now;
        var pressedAt = now - InputEventTiming.Age(unchecked((uint)NativeMethods.GetMessageTime()), now);
        // Like in the hook: pausing the media must not stop the dictation, and resuming it must not start another one.
        var parts = chord.Split('+');
        if (ShortcutKeys.TryParse(parts[^1], out var main) && OwnKeyboardInput.Triggered(main, HotkeyRegistration.Modifiers(parts), pressedAt)) return;
        if (_repeated is { } repeated && repeated.Chord == chord)
        {
            if (repeated.Repeats) { repeated.Repeat(pressedAt); return; }
            StopFollowing();
        }
        var recording = _isRecording();
        var paused = _paused?.Invoke() == true;
        if (!recording && (stale || paused)) return;
        // The hook comes first and the key state second: a release in between is then seen by one of them. Without the
        // hook a held shortcut could not end its recording, so none is started.
        if (StartKeyboard() is { } error && !recording)
        {
            AppDiagnostics.Write("shortcut.hook.failed");
            _reportError?.Invoke(error);
            return;
        }
        var (keys, held) = Read(chord);
        var mode = _mode();
        var actions = _state.Registered(chord, held, keys, pressedAt, recording, mode, paused, stale);
        if (keys == RegisteredKeys.Unreadable && !recording && actions.Count > 0 && mode != RecordingMode.Toggle) FollowRepeats(chord, pressedAt);
        else if (_state.AwaitsRelease) _releaseTimer.Start();
        foreach (var action in actions) _dispatch(action);
        // The owner has decided by now whether a dictation runs. A refused start needs no hook.
        if (!_isRecording()) UpdateHook();
    }

    // The keys of a registered shortcut that are down right now. While an app with higher rights is in front, Windows
    // answers "access denied" instead of the state, which must not look like a release.
    private static (RegisteredKeys Keys, IReadOnlyList<int> Held) Read(string chord)
    {
        if (KeysUnreadable()) return (RegisteredKeys.Unreadable, []);
        var held = new List<int>();
        var missing = false;
        foreach (var part in chord.Split('+'))
        {
            int[] keys = part switch
            {
                "CTRL" => [0xA2, 0xA3], "ALT" => [0xA4, 0xA5], "SHIFT" => [0xA0, 0xA1], "WIN" => [0x5B, 0x5C],
                _ => ShortcutKeys.TryParse(part, out var key) ? [key] : []
            };
            var before = held.Count;
            held.AddRange(keys.Where(key => (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0));
            missing |= held.Count == before;
        }
        return (missing ? RegisteredKeys.Released : RegisteredKeys.Held, held);
    }
    private const int AccessDenied = 5;

    private void FollowRepeats(string chord, long pressedAt)
    {
        var gap = KeyboardRepeatTiming.LongestGapMilliseconds;
        if (gap != long.MaxValue && !_regular.ReportRepeats(chord, true)) gap = long.MaxValue;
        _repeated = new(chord, pressedAt, gap);
        _releaseTimer.Start();
    }

    private void ObserveRelease()
    {
        var now = InputEventTiming.Now;
        HybridHotkeyAction? action;
        if (_repeated is { } repeated)
        {
            if (!repeated.Released(Read(repeated.Chord).Keys, now)) return;
            StopFollowing();
            action = _isRecording() ? repeated.Release(_mode()) : null;
        }
        else
        {
            // An app with higher rights that came to the front hides the keys; they are not released by that.
            if (KeysUnreadable()) return;
            action = _state.Observe(Held, now);
            if (!_state.AwaitsRelease) _releaseTimer.Stop();
        }
        _dispatch(action);
    }

    /// <summary>Whether an app with higher rights is in front. Windows then hides the keys from TypeWhisper and TypeWhisper's keys from the app.</summary>
    internal static bool KeysUnreadable()
    {
        Marshal.SetLastPInvokeError(0);
        return NativeMethods.GetAsyncKeyStateOrError(0x11) == 0 && Marshal.GetLastPInvokeError() == AccessDenied;
    }

    private void StopFollowing()
    {
        _releaseTimer.Stop();
        if (_repeated is not { } repeated) return;
        _repeated = null;
        if (repeated.Repeats) _regular.ReportRepeats(repeated.Chord, false);
    }
    private static readonly Func<long> LostReleaseFromRepeatTiming = () => HybridHotkeyState.LostReleaseAfter(KeyboardRepeatTiming.LongestGapMilliseconds);
    // Every shortcut hook sees the same event, so each lost key-up is logged once per event and key.
    // All hooks run on the UI thread.
    private static uint _droppedEvent;
    private static readonly HashSet<int> _droppedLogged = [];
    private static void LogDroppedKeys(IReadOnlyList<int> dropped, uint eventTime)
    {
        if (dropped.Count == 0) return;
        if (eventTime != _droppedEvent) { _droppedEvent = eventTime; _droppedLogged.Clear(); }
        foreach (var key in dropped.Where(_droppedLogged.Add))
            AppDiagnostics.Write("shortcut.lost-release kind=" + ShortcutKeys.DiagnosticKind(key));
    }

    // Runs on the mouse hook thread: only the decision whether the click belongs to a shortcut.
    bool IMouseShortcutHandler.Button(int key, bool down, uint time, string modifiers)
    {
        if (_disposed || _interrupted || !_mouseButtons.Contains(key)) return false;
        var editing = ShortcutRecorder.AnyEditing;
        bool owned;
        string? chord;
        lock (_mouseLock) owned = _mousePresses.Button(key, down, modifiers, _bindings, editing || _paused?.Invoke() != true, out chord);
        // Only clicks that a shortcut owns reach the gesture; a click left with the focused app never starts dictation.
        if (owned)
        {
            _mouseEvents.Enqueue((key, down, time, chord, editing));
            _queue.Enqueue(() => _drainMouse());
        }
        return owned;
    }

    void IMouseShortcutHandler.Reset()
    {
        lock (_mouseLock) _mousePresses.Reset();
    }

    internal void ObservePause() => _state.Suspend();
    // Read by the Enter hook, which runs on the same UI thread.
    internal bool HoldsKey(int key) => !_disposed && !_interrupted && _state.Holds(key);

    internal void Interrupt()
    {
        _interrupted = true;
        StopFollowing();
        AltGrControlDown = false;
        _state.ResetAfterInterruption([]);
        _mouseDown.Clear(); _mouseEvents.Clear(); ((IMouseShortcutHandler)this).Reset();
    }

    internal string? Recover()
    {
        if (_disposed) return null;
        // Without a hook there is nothing to restore: the RegisterHotKey reservations survive sleep and a locked session.
        if (NeedsHook)
        {
            var replacement = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _callback, NativeMethods.GetModuleHandle(null), 0);
            if (replacement == IntPtr.Zero)
                return Loc.T("Could not restore dictation keyboard hook (Windows error {0}). Retry after unlocking, or restart TypeWhisper.", Marshal.GetLastWin32Error());
            var previous = _hook;
            _hook = replacement; HookInstallations++;
            if (previous != IntPtr.Zero) NativeMethods.UnhookWindowsHookEx(previous);
        }
        else StopKeyboard();
        _state.ResetAfterInterruption(HeldKeys());
        _mouseDown.Clear(); _mouseEvents.Clear(); ((IMouseShortcutHandler)this).Reset();
        _interrupted = false;
        return null;
    }

    // Generic modifier VKs alias the physical left/right keys. Seeding both
    // would leave a phantom generic key down after the physical key-up.
    private static IEnumerable<int> HeldKeys() => Enumerable.Range(8, 247)
        .Where(key => key is not (0x10 or 0x11 or 0x12) && (NativeMethods.GetAsyncKeyState(key) & 0x8000) != 0);

    /// <summary>The shortcut another app has, when that made the last change fail.</summary>
    public string? Taken { get; private set; }

    public string? TryChange(string value)
    {
        Taken = null;
        var chords = ShortcutRules.Split(value).Select(ShortcutRules.Normalize).Distinct().ToArray();
        foreach (var chord in chords)
            if (ShortcutRules.Validate(chord, true) is string error) return error;
        var mouseButtons = chords.Where(ShortcutKeys.IsMouseChord)
            .Select(chord => ShortcutKeys.TryParse(chord.Split('+')[^1], out var button) ? button : 0).ToHashSet();
        // Install the keyboard and mouse hooks first, so a failure leaves the previous shortcuts untouched.
        var alwaysHooked = chords.Any(ShortcutRules.NeedsKeyboardHook);
        if (alwaysHooked && StartKeyboard() is { } keyboardError) return keyboardError;
        var hookAdded = false;
        if (mouseButtons.Count > 0 && !_mouseHooked)
        {
            if (MouseShortcutHook.Add(this) is { } hookError) { UpdateHook(); return hookError; }
            _mouseHooked = hookAdded = true;
        }
        var registrationError = _regular.TryChange(string.Join(",", chords.Where(c => !ShortcutRules.NeedsKeyboardHook(c))));
        if (registrationError is not null)
        {
            Taken = _regular.Taken;
            if (hookAdded) StopMouse();
            UpdateHook();
            return registrationError;
        }
        if (mouseButtons.Count == 0) StopMouse();
        StopFollowing();
        _alwaysHooked = alwaysHooked;
        _dictationRunning &= chords.Length > 0;
        UpdateHook();
        _bindings = chords.ToHashSet();
        _mouseButtons = mouseButtons;
        _state = new();
        _mouseDown.Clear(); _mouseEvents.Clear(); ((IMouseShortcutHandler)this).Reset();
        Value = string.Join(",", chords);
        return null;
    }
    private void StopMouse()
    {
        if (!_mouseHooked) return;
        MouseShortcutHook.Remove(this);
        _mouseHooked = false;
    }
    private string? StartKeyboard()
    {
        if (_hook != IntPtr.Zero) return null;
        _hook = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _callback, NativeMethods.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            return Loc.T("Could not install the keyboard hook for this shortcut (Windows error {0}). Restart TypeWhisper and try again.", Marshal.GetLastWin32Error());
        HookInstallations++;
        // Keys pressed before the hook existed must be released before they can start a gesture, like after an interruption.
        _state.ResetAfterInterruption(HeldKeys());
        return null;
    }
    private void StopKeyboard()
    {
        if (_hook == IntPtr.Zero) return;
        NativeMethods.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        if (_servesEditor) AltGrControlDown = false;
        _state.ResetAfterInterruption([]);
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_servesEditor) ShortcutRecorder.EditingChanged -= ObserveEditing;
        StopFollowing();
        StopKeyboard();
        StopMouse();
        _regular.Dispose();
    }
}
