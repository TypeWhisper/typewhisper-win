using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

internal enum HybridHotkeyAction { Toggle, Start, Stop, Cancel }

internal static class HybridHotkeyRepeat
{
    /// <summary>The longest gap between two key-downs of a held key, or long.MaxValue when keys never repeat.</summary>
    /// <param name="filterKeysOn">Whether the FilterKeys accessibility feature is on.</param>
    /// <param name="filterDelay">FilterKeys delay before a held key repeats; 0 when it never repeats.</param>
    /// <param name="filterRepeat">FilterKeys interval between repeats; 0 when it never repeats.</param>
    /// <param name="keyboardDelay">The keyboard delay setting 0-3, meaning 250-1000 ms.</param>
    internal static long LongestGap(bool filterKeysOn, uint filterDelay, uint filterRepeat, uint keyboardDelay) => filterKeysOn
        ? filterDelay == 0 || filterRepeat == 0 ? long.MaxValue : Math.Max(filterDelay, filterRepeat)
        // The normal repeat interval is always shorter than the delay.
        : (Math.Min(keyboardDelay, 3u) + 1) * 250;
}

/// <summary>What Windows tells about the keys of a registered shortcut when its press is handled.</summary>
internal enum RegisteredKeys { Held, Released, Unreadable }

/// <summary>
/// Follows a shortcut that was pressed while an app with higher rights is in front. Windows then hides the keys from the
/// keyboard hook and the key state, but still reports each repeat of the shortcut (WM_HOTKEY), so the end of the repeats
/// is the release. When in doubt the recording ends late rather than in the middle of a sentence.
/// </summary>
/// <param name="longestGap">See <see cref="HybridHotkeyRepeat.LongestGap"/>; long.MaxValue when keys never repeat.</param>
internal sealed class RepeatedShortcut(string chord, long pressedAt, long longestGap)
{
    internal const long MarginMilliseconds = 500;
    /// <summary>Without repeats the release stays unknown. The next press ends the recording, or this time does.</summary>
    internal const long LongestWithoutRepeatsMilliseconds = 60_000;
    private readonly long _pressedAt = pressedAt;
    private long _last = pressedAt;
    private bool _late;
    internal string Chord => chord;
    /// <summary>Whether another report of the shortcut is a repeat, not a new press.</summary>
    internal bool Repeats => longestGap != long.MaxValue;
    internal void Repeat(long at) { _last = Math.Max(_last, at); _late = false; }

    internal bool Released(RegisteredKeys keys, long now)
    {
        // Once the app in front no longer hides the keys, they decide.
        if (keys == RegisteredKeys.Held) { Repeat(now); return false; }
        if (keys == RegisteredKeys.Released) return true;
        if (now - _last <= (Repeats ? longestGap + MarginMilliseconds : LongestWithoutRepeatsMilliseconds)) return false;
        // After the UI thread was busy, this can run before the repeats that still wait in its queue.
        if (_late) return true;
        _late = true;
        return false;
    }

    /// <summary>What the release means: nothing for a tap, which keeps a Hybrid recording running.</summary>
    internal HybridHotkeyAction? Release(RecordingMode mode) => mode == RecordingMode.Hold
        || mode == RecordingMode.Hybrid && _last - _pressedAt >= HybridHotkeyState.HoldMilliseconds ? HybridHotkeyAction.Stop : null;
}

// Pure state machine; timestamps are monotonic milliseconds. No native input or audio.
internal sealed class HybridHotkeyState
{
    internal const long HoldMilliseconds = 300;
    // Stands in for the synthetic left Ctrl that AltGr sends; outside the virtual-key range.
    internal const int AltGrControl = 0x1A2;
    // A held key that is not a modifier repeats while it is the newest key. Without any event for this
    // long it was released and its key-up got lost, e.g. swallowed by another app's keyboard hook.
    // Windows can then still report it as down, which would block every shortcut until it is pressed again.
    internal const long DefaultLostReleaseMilliseconds = 1500;
    private long _lostReleaseMilliseconds = DefaultLostReleaseMilliseconds;
    private Func<long>? _lostReleaseSource;
    private bool _lostReleaseRead;
    /// <summary>Set from the keyboard repeat timing, so slow accessibility repeats still count as held.</summary>
    internal long LostReleaseMilliseconds
    {
        get
        {
            if (_lostReleaseSource is { } source && !_lostReleaseRead) { _lostReleaseMilliseconds = source(); _lostReleaseRead = true; }
            return _lostReleaseMilliseconds;
        }
        set { _lostReleaseMilliseconds = value; _lostReleaseSource = null; }
    }
    /// <summary>Takes the threshold for the next key event from <paramref name="source"/>, read only if that event compares a
    /// gap. Most key events do not (nothing else is held), so the system's repeat timing is not queried for them.</summary>
    internal void ReadLostReleaseFrom(Func<long> source) { _lostReleaseSource = source; _lostReleaseRead = false; }
    // Without repeats a quiet key may still be held, so nothing counts as a lost release.
    internal static long LostReleaseAfter(long longestRepeatGapMilliseconds) => longestRepeatGapMilliseconds == long.MaxValue
        ? long.MaxValue : Math.Max(DefaultLostReleaseMilliseconds, longestRepeatGapMilliseconds + 500);
    private readonly HashSet<int> _down = [];
    private readonly Dictionary<int, long> _lastEvent = [];
    private readonly List<int> _dropped = [];
    private string? _armed;
    private long _pressedAt;
    private bool _startedByGesture;
    // Whether the Alt key held now completed a shortcut.
    private bool _altUsed;
    private bool _blocked;
    // The keys held when the gesture was last invalidated.
    private readonly HashSet<int> _blockedWith = [];
    private RecordingMode? _mode;
    // The last main key press that Key() resolved, so the WM_HOTKEY of the same press does not act again.
    private (int Key, long At)? _resolved;
    // Windows stamps WM_HOTKEY like the key event, but posts it only after every hook has returned.
    private const long SamePressMilliseconds = 1000;
    private const long TickMilliseconds = 16;
    // Whether the running gesture began with WM_HOTKEY, so its hook was installed while the shortcut was held.
    private bool _registeredGesture;
    private long _heldUntil;
    // The shortcut that started a recording while Windows hid its keys, so its release is unknown here.
    private string? _hiddenGesture;

    internal void ResetAfterInterruption(IEnumerable<int> heldKeys)
    {
        _down.Clear();
        _lastEvent.Clear();
        _down.UnionWith(heldKeys);
        _armed = null; _startedByGesture = false; _mode = null; _hiddenGesture = null;
        Block(_down.Count > 0);
    }

    internal void Suspend()
    {
        _armed = null; _startedByGesture = false; Block(_down.Count > 0);
    }

    /// <summary>
    /// A press that Windows reports as a registered shortcut (WM_HOTKEY). It starts and stops like a press seen by the
    /// keyboard hook, which may not have been installed before it or may not see the app in front.
    /// </summary>
    /// <param name="chord">The registered shortcut, normalized.</param>
    /// <param name="held">The keys of the shortcut that are down now, read after the hook was installed.</param>
    /// <param name="keys">Whether all keys of the shortcut are still held, some were released, or Windows does not tell.</param>
    /// <param name="pressedAt">When the key was pressed, not when the message was handled.</param>
    internal IReadOnlyList<HybridHotkeyAction> Registered(string chord, IEnumerable<int> held, RegisteredKeys keys, long pressedAt,
        bool recording = false, RecordingMode mode = RecordingMode.Hybrid, bool paused = false, bool stale = false)
    {
        if (ResolvedByHook(chord, pressedAt)) return [];
        // Like in Key(): delayed input cannot start capture, but still stops one.
        if (paused || stale && !recording) return [];
        // Windows reports a held shortcut only once, so the gesture that is still armed lost its release.
        var released = _armed == chord && _startedByGesture || _hiddenGesture == chord;
        _down.Clear(); _lastEvent.Clear(); _dropped.Clear();
        _down.UnionWith(held);
        _mode = mode; _pressedAt = _heldUntil = pressedAt; ReleasesUsedAlt = false;
        _startedByGesture = _registeredGesture = !recording && keys == RegisteredKeys.Held;
        _armed = keys == RegisteredKeys.Held ? chord : null;
        _hiddenGesture = !recording && keys == RegisteredKeys.Unreadable ? chord : null;
        _altUsed = _armed is not null && _down.Any(IsAlt);
        Block(_armed is null && _down.Count > 0);
        if (recording) return mode == RecordingMode.Hold && !released ? [] : [HybridHotkeyAction.Stop];
        // A short press can be over before its message is handled. In Hybrid mode it is a tap, whose release time is unknown.
        return keys == RegisteredKeys.Released && mode == RecordingMode.Hold ? [HybridHotkeyAction.Start, HybridHotkeyAction.Stop] : [HybridHotkeyAction.Start];
    }

    // Whether the hook already acted on this press. Each press is reported once, so a quick second one that no hook saw counts.
    private bool ResolvedByHook(string chord, long pressedAt)
    {
        if (_resolved is not { } press || !ShortcutKeys.TryParse(chord.Split('+')[^1], out var key) || press.Key != key
            || pressedAt - press.At is < -TickMilliseconds or > SamePressMilliseconds) return false;
        _resolved = null;
        return true;
    }

    /// <summary>Whether the release of the running gesture has to be looked up with <see cref="Observe"/>.</summary>
    internal bool AwaitsRelease => _armed is not null && _registeredGesture && _mode != RecordingMode.Toggle;

    /// <summary>
    /// Ends a gesture that began with WM_HOTKEY and whose release no hook reported: it fell into the moment the hook was
    /// installed, or Windows skipped the hook while the start kept the UI thread busy.
    /// </summary>
    internal HybridHotkeyAction? Observe(Func<int, bool> held, long now)
    {
        if (!AwaitsRelease) return null;
        if (_down.RemoveWhere(key => !held(key)) == 0) { _heldUntil = now; return null; }
        // The release is at least as late as the last time the keys were seen held.
        var stop = _mode == RecordingMode.Hold || _heldUntil - _pressedAt >= HoldMilliseconds;
        _armed = null; _startedByGesture = false; Block(_down.Count > 0);
        return stop ? HybridHotkeyAction.Stop : null;
    }

    internal HybridHotkeyAction? Key(int key, bool down, long now, IReadOnlySet<string> bindings, bool recording = false,
        RecordingMode mode = RecordingMode.Hybrid, bool paused = false, Func<int, bool>? held = null, bool stale = false)
    {
        // A second key-down without auto-repeat in between follows a lost key-up, e.g. of a Toggle
        // shortcut that started a recording. It is a new press, so the key is released first.
        // When keys never repeat, every second key-down is one.
        if (down && _down.Contains(key) && _lastEvent.TryGetValue(key, out var last)
            && (LostReleaseMilliseconds == long.MaxValue || now - last > LostReleaseMilliseconds))
        {
            var released = Key(key, false, now, bindings, recording, mode, paused, held, stale);
            var dropped = _dropped.Append(key).ToArray();
            UnblockAfterLostRelease();
            var again = Key(key, true, now, bindings, recording, mode, paused, held, stale);
            _dropped.AddRange(dropped);
            return again ?? released;
        }
        HybridHotkeyAction? action = null;
        ReleasesUsedAlt = !down && _altUsed && IsAlt(key) && _down.Any(IsAlt);
        _dropped.Clear();
        foreach (var pressed in _down) _lastEvent.TryAdd(pressed, now);
        // Windows skips a low-level hook that misses its timeout, e.g. while capture starts on
        // the UI thread. A lost key-up would otherwise block the next press of the shortcut.
        // Keys of a running Hold or Hybrid gesture stay, so a held shortcut is never ended by this.
        if (held is not null && _down.RemoveWhere(pressed => !held(pressed) || LostRelease(pressed, key, now, mode, recording)) > 0)
        {
            if (_armed is not null && Chord() != _armed)
            {
                // The release time is unknown, so only a gesture started in Hold mode can infer a Stop;
                // a Hybrid gesture counts as a tap. Keys still held must be released before the next gesture.
                action = _startedByGesture && (_mode ?? mode) == RecordingMode.Hold ? HybridHotkeyAction.Stop : null;
                _armed = null; _startedByGesture = false; Block(_down.Count > 0);
            }
            else if (_down.Count == 0) Block(false);
            if (_dropped.Count > 0) UnblockAfterLostRelease();
        }
        // An Alt whose release got lost was dropped above; the next Alt is a new press.
        if (ReleasesUsedAlt || !_down.Any(IsAlt)) _altUsed = false;
        if (_mode is not null && _mode != mode)
        {
            // A changed setting must never reinterpret keys which are already held.
            action = _startedByGesture && recording ? HybridHotkeyAction.Cancel : action;
            _armed = null; _startedByGesture = false; Block(_down.Count > 0);
        }
        _mode = mode;
        if (_lastEvent.Count > _down.Count)
            foreach (var released in _lastEvent.Keys.Where(pressed => !_down.Contains(pressed)).ToArray()) _lastEvent.Remove(released);
        if (down) _lastEvent[key] = now;
        if (down && !_down.Add(key)) return action;
        if (!down) { _down.Remove(key); _lastEvent.Remove(key); }
        // Delayed input cannot start capture, including the remaining keys of that gesture.
        // Terminal actions still stop an existing recording after the UI recovers.
        if (paused || stale && !recording) { Suspend(); return null; }
        var chord = Chord();
        // A key that joins a shortcut which already acted, e.g. the D after Ctrl+Shift, is no press of its own.
        var joined = down && _armed is not null;
        if (_armed is not null && chord != _armed)
        {
            // Capture already started on key-down. A tap keeps it running.
            // Extra keys discard speculative capture instead of transcribing it.
            action = !_startedByGesture ? null : down ? HybridHotkeyAction.Cancel
                : mode == RecordingMode.Hold || mode == RecordingMode.Hybrid && now - _pressedAt >= HoldMilliseconds
                    ? HybridHotkeyAction.Stop : null;
            _armed = null; _startedByGesture = false; Block(true);
        }
        if (!_blocked && down && bindings.Contains(chord))
        {
            _armed = chord; _pressedAt = now;
            _altUsed = _down.Any(IsAlt);
            _startedByGesture = !recording; _registeredGesture = false; _hiddenGesture = null;
            // Keep a Stop inferred from a lost release when a hold-mode press is otherwise ignored.
            action = recording ? mode == RecordingMode.Hold ? action : HybridHotkeyAction.Stop : HybridHotkeyAction.Start;
        }
        // A shortcut the hook could not recognize, e.g. because another key is held, is left to its WM_HOTKEY.
        if (down && !IsModifier(key)) _resolved = joined || _armed is not null || action == HybridHotkeyAction.Cancel ? (key, now) : null;
        // Non-modifier keys outside a configured chord invalidate the gesture.
        if (down && _armed is null && !IsModifier(key)) Block(true);
        if (_down.Count == 0) Block(false);
        return action;
    }

    private void Block(bool blocked)
    {
        _blocked = blocked;
        _blockedWith.Clear();
        if (blocked) _blockedWith.UnionWith(_down);
    }

    // Once none of the keys behind the block is down anymore, the block only waited for a lost release.
    // Keys pressed since then started the next gesture, like after a release that arrived.
    private void UnblockAfterLostRelease()
    {
        if (_blocked && !_blockedWith.Overlaps(_down)) Block(false);
    }

    /// <summary>Whether the held shortcut that started the current recording includes this left or right modifier key.</summary>
    internal bool Holds(int key) => _armed is not null && _startedByGesture && (_down.Contains(key) || _down.Contains(key switch
    {
        0xA0 or 0xA1 => 0x10, 0xA2 or 0xA3 => 0x11, 0xA4 or 0xA5 => 0x12, _ => -1
    }) || key == 0xA2 && _down.Contains(AltGrControl));

    /// <summary>Whether the last event released an Alt key that was part of a shortcut, which must not open the menu of
    /// the app in front.</summary>
    internal bool ReleasesUsedAlt { get; private set; }

    /// <summary>Keys that the last event dropped as released because their key-up was lost.</summary>
    internal IReadOnlyList<int> DroppedKeys => _dropped;

    private bool LostRelease(int pressed, int key, long now, RecordingMode mode, bool recording)
    {
        // Only a Hold or Hybrid gesture whose own capture is still running keeps a quiet key; a rejected start does not.
        // Mouse buttons never repeat, so their silence says nothing; the mouse hook reports their release itself.
        if (_armed is not null && _startedByGesture && recording && (_mode ?? mode) != RecordingMode.Toggle || pressed == key || IsModifier(pressed)
            || ShortcutKeys.IsMouseButton(pressed) || now - _lastEvent[pressed] <= LostReleaseMilliseconds) return false;
        _dropped.Add(pressed);
        return true;
    }

    private static bool IsAlt(int key) => key is 0x12 or 0xA4 or 0xA5;
    private static bool IsModifier(int key) => key == AltGrControl || ShortcutKeys.IsModifier(key);
    // With a main key AltGr is Ctrl+Alt, as for RegisterHotKey. Without one it counts as neither,
    // so typing "@" or "Ś" with AltGr does not start and cancel a modifier-only shortcut.
    private string Chord()
    {
        var altGrAlone = _down.Contains(AltGrControl) && _down.All(IsModifier);
        return ShortcutRules.Normalize(string.Join("+", _down.Where(key => !altGrAlone || key is not (AltGrControl or 0xA5)).Select(key => key switch
        {
            0x11 or 0xA2 or 0xA3 or AltGrControl => "CTRL", 0x12 or 0xA4 or 0xA5 => "ALT",
            0x10 or 0xA0 or 0xA1 => "SHIFT", 0x5B or 0x5C => "WIN",
            _ => ShortcutKeys.Token(key)
        }).Distinct()));
    }
}
