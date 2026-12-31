using TypeWhisper.WinUI;
using TypeWhisper.Presentation;
using Xunit;

public class HybridHotkeyStateTests
{
    [Theory]
    [InlineData(RecordingMode.Toggle, 50, false)]
    [InlineData(RecordingMode.Toggle, 1000, false)]
    [InlineData(RecordingMode.Hold, 50, true)]
    [InlineData(RecordingMode.Hold, 1000, true)]
    public void ExplicitModeDeterminesReleaseRegardlessOfDuration(RecordingMode mode, int duration, bool stop)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        Assert.Null(state.Key(0xA2, true, 0, bindings, mode: mode));
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 0, bindings, mode: mode));
        Assert.Null(state.Key(0xA0, true, 25, bindings, true, mode));
        Assert.Equal(stop ? HybridHotkeyAction.Stop : (HybridHotkeyAction?)null,
            state.Key(0xA0, false, duration, bindings, true, mode));
        Assert.Null(state.Key(0xA2, false, duration + 10, bindings, !stop, mode));
        state.Key(0xA2, true, duration + 20, bindings, !stop, mode);
        Assert.Equal(stop ? HybridHotkeyAction.Start : HybridHotkeyAction.Stop,
            state.Key(0xA0, true, duration + 30, bindings, !stop, mode));
    }

    [Fact]
    public void ChordSentWithGenericModifierKeysStartsDictation()
    {
        // Gesture and macro tools send VK_CONTROL, VK_SHIFT and VK_MENU instead of the left or right keys.
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { ShortcutRules.Normalize("CTRL+ALT+SHIFT+M") };
        Assert.Null(state.Key(0x11, true, 0, bindings));
        Assert.Null(state.Key(0x10, true, 0, bindings));
        Assert.Null(state.Key(0x12, true, 0, bindings));
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x4D, true, 0, bindings));
        Assert.Null(state.Key(0x4D, false, 1, bindings, true));
        Assert.Null(state.Key(0x12, false, 1, bindings, true));
        Assert.Null(state.Key(0x10, false, 1, bindings, true));
        Assert.Null(state.Key(0x11, false, 1, bindings, true));
        state.Key(0x11, true, 500, bindings, true);
        state.Key(0x10, true, 500, bindings, true);
        state.Key(0x12, true, 500, bindings, true);
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0x4D, true, 500, bindings, true));
    }

    [Theory]
    [InlineData(0x10u, TypeWhisper.WinUI.Platform.OwnKeyboardInput.Marker, true)]
    [InlineData(0x10u, 0u, false)]
    [InlineData(0x00u, TypeWhisper.WinUI.Platform.OwnKeyboardInput.Marker, false)]
    public void OnlyInjectedKeysWithOurMarkerAreSkipped(uint flags, uint extra, bool own) =>
        Assert.Equal(own, TypeWhisper.WinUI.Platform.OwnKeyboardInput.Sent(flags, extra));

    [Fact]
    public void ARegisteredShortcutIgnoresTheKeysWeSend()
    {
        // The times are far from those of the running system, so no other test can interfere.
        const int playPause = 0xB3;
        const long paused = -100_000, resumed = paused + 300;
        TypeWhisper.WinUI.Platform.OwnKeyboardInput.Sending(playPause, 0, paused);
        TypeWhisper.WinUI.Platform.OwnKeyboardInput.Sending(playPause, 0, resumed);
        Assert.False(TypeWhisper.WinUI.Platform.OwnKeyboardInput.Triggered(0xB2, 0, paused));
        Assert.False(TypeWhisper.WinUI.Platform.OwnKeyboardInput.Triggered(playPause, 0, paused - 1000));
        // Both messages can be handled late, after both keys were sent. The event time can be one tick early.
        Assert.True(TypeWhisper.WinUI.Platform.OwnKeyboardInput.Triggered(playPause, 0, paused - 16));
        Assert.True(TypeWhisper.WinUI.Platform.OwnKeyboardInput.Triggered(playPause, 0, resumed + 5));
        // The user's own press right afterwards counts.
        Assert.False(TypeWhisper.WinUI.Platform.OwnKeyboardInput.Triggered(playPause, 0, resumed + 200));
    }

    [Fact]
    public void AnOwnPasteDoesNotSwallowAShortcutWithOtherModifiers()
    {
        const int v = 0x56;
        const uint control = TypeWhisper.WinUI.Platform.OwnKeyboardInput.Control, alt = TypeWhisper.WinUI.Platform.OwnKeyboardInput.Alt;
        const long pasted = -200_000;
        TypeWhisper.WinUI.Platform.OwnKeyboardInput.Sending(v, control, pasted);
        // Ctrl+Alt+V and V alone are the user's; Ctrl+V is the paste.
        Assert.False(TypeWhisper.WinUI.Platform.OwnKeyboardInput.Triggered(v, control | alt, pasted + 200));
        Assert.False(TypeWhisper.WinUI.Platform.OwnKeyboardInput.Triggered(v, 0, pasted + 200));
        Assert.True(TypeWhisper.WinUI.Platform.OwnKeyboardInput.Triggered(v, control, pasted + 5));
    }

    [Fact]
    public void TypingWithAltGrDoesNotStartAModifierOnlyCtrlAltShortcut()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+ALT" };
        // AltGr+Q types "@" on a German keyboard.
        Assert.Null(state.Key(HybridHotkeyState.AltGrControl, true, 0, bindings));
        Assert.Null(state.Key(0xA5, true, 0, bindings));
        Assert.Null(state.Key('Q', true, 10, bindings));
        Assert.Null(state.Key('Q', false, 20, bindings));
        Assert.Null(state.Key(HybridHotkeyState.AltGrControl, false, 30, bindings));
        Assert.Null(state.Key(0xA5, false, 30, bindings));
        Assert.Null(state.Key(0xA2, true, 40, bindings));
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA4, true, 40, bindings));
    }

    [Fact]
    public void TypingWithAltGrAndShiftDoesNotStartAModifierOnlyAltShiftShortcut()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "ALT+SHIFT" };
        // AltGr+Shift+S types "Ś" on a Polish keyboard.
        Assert.Null(state.Key(HybridHotkeyState.AltGrControl, true, 0, bindings));
        Assert.Null(state.Key(0xA5, true, 0, bindings));
        Assert.Null(state.Key(0xA0, true, 10, bindings));
        Assert.Null(state.Key('S', true, 20, bindings));
        Assert.Null(state.Key('S', false, 30, bindings));
        Assert.Null(state.Key(0xA0, false, 40, bindings));
        Assert.Null(state.Key(HybridHotkeyState.AltGrControl, false, 50, bindings));
        Assert.Null(state.Key(0xA5, false, 50, bindings));
        Assert.Null(state.Key(0xA4, true, 60, bindings));
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 60, bindings));
    }

    [Fact]
    public void AltGrStillCountsAsCtrlAltWithAMainKey()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+ALT+A" };
        Assert.Null(state.Key(HybridHotkeyState.AltGrControl, true, 0, bindings));
        Assert.Null(state.Key(0xA5, true, 0, bindings));
        Assert.Equal(HybridHotkeyAction.Start, state.Key('A', true, 10, bindings));
    }

    [Theory]
    [InlineData(RecordingMode.Toggle)]
    [InlineData(RecordingMode.Hold)]
    public void ModeChangeCannotCompleteAnAlreadyHeldChord(RecordingMode mode)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        state.Key(0xA2, true, 0, bindings);
        Assert.Null(state.Key(0xA0, true, 10, bindings, mode: mode));
        Assert.Null(state.Key(0xA0, false, 20, bindings, mode: mode));
        Assert.Null(state.Key(0xA0, true, 30, bindings, mode: mode));
        Assert.Null(state.Key(0xA0, false, 40, bindings, mode: mode));
        Assert.Null(state.Key(0xA2, false, 50, bindings, mode: mode));
        state.Key(0xA2, true, 60, bindings, mode: mode);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 70, bindings, mode: mode));
    }

    [Fact]
    public void ModeChangeOnRepeatedKeyCancelsOwnedGestureAndWaitsForRelease()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        state.Key(0xA2, true, 0, bindings);
        state.Key(0xA0, true, 10, bindings);
        Assert.Equal(HybridHotkeyAction.Cancel, state.Key(0xA0, true, 20, bindings, true, RecordingMode.Toggle));
        Assert.Null(state.Key(0xA0, false, 30, bindings, false, RecordingMode.Toggle));
        Assert.Null(state.Key(0xA2, false, 40, bindings, false, RecordingMode.Toggle));
        state.Key(0xA2, true, 50, bindings, false, RecordingMode.Toggle);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 60, bindings, false, RecordingMode.Toggle));
    }

    [Fact]
    public void HoldGestureDoesNotStopRecordingStartedElsewhere()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        state.Key(0xA2, true, 0, bindings, true, RecordingMode.Hold);
        Assert.Null(state.Key(0xA0, true, 10, bindings, true, RecordingMode.Hold));
        Assert.Null(state.Key(0xA0, false, 20, bindings, true, RecordingMode.Hold));
        Assert.Null(state.Key(0xA2, false, 30, bindings, true, RecordingMode.Hold));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TapStartsImmediatelyAndKeepsRecording(bool functionKey)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { functionKey ? "CTRL+SHIFT+F9" : "CTRL+SHIFT" };
        state.Key(0xA2, true, 0, bindings);
        var action = state.Key(0xA0, true, 0, bindings);
        if (functionKey) { Assert.Null(action); action = state.Key(0x78, true, 0, bindings); }
        Assert.Equal(HybridHotkeyAction.Start, action);
        Assert.Null(state.Key(functionKey ? 0x78 : 0xA0, false, 100, bindings, true));
        Assert.Null(state.Key(0xA2, false, 110, bindings));
        Assert.Null(state.Key(0xA0, false, 120, bindings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HoldStartsAndReleaseStopsWithoutToggle(bool functionKey)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { functionKey ? "CTRL+SHIFT+F9" : "CTRL+SHIFT" };
        state.Key(0xA3, true, 0, bindings);
        var action = state.Key(0xA1, true, 0, bindings);
        if (functionKey) { Assert.Null(action); action = state.Key(0x78, true, 0, bindings); }
        Assert.Equal(HybridHotkeyAction.Start, action);
        Assert.Null(state.Key(functionKey ? 0x78 : 0xA1, true, 700, bindings));
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(functionKey ? 0x78 : 0xA1, false, 1000, bindings));
        Assert.Null(state.Key(0xA3, false, 1100, bindings));
        Assert.Null(state.Key(0xA1, false, 1200, bindings));
    }

    [Fact]
    public void ExtraKeyCancelsPendingModifierGesture()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        state.Key(0xA2, true, 0, bindings);
        state.Key(0xA0, true, 0, bindings);
        Assert.Equal(HybridHotkeyAction.Cancel, state.Key(0x41, true, 50, bindings));
        Assert.Null(state.Key(0x41, false, 450, bindings));
        Assert.Null(state.Key(0xA0, false, 460, bindings));
        Assert.Null(state.Key(0xA2, false, 470, bindings));
        state.Key(0xA2, true, 500, bindings);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 500, bindings));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(1000)]
    public void ExistingRecordingStopsOnPressAndNeverRestarts(int duration)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        state.Key(0xA3, true, 0, bindings, true);
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0xA1, true, 0, bindings, true));
        Assert.Null(state.Key(0xA1, false, duration, bindings, false));
        Assert.Null(state.Key(0xA3, false, duration + 10, bindings, false));
    }

    [Theory]
    [InlineData(299, false)]
    [InlineData(300, true)]
    public void ThresholdOnlyDeterminesReleaseBehavior(int duration, bool stop)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        state.Key(0xA2, true, 0, bindings);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 0, bindings));
        Assert.Equal(stop ? HybridHotkeyAction.Stop : (HybridHotkeyAction?)null,
            state.Key(0xA0, false, duration, bindings, true));
    }

    [Theory]
    [InlineData(0x50)]
    [InlineData(0xA2)]
    public void LostReleaseDoesNotSwallowTheNextToggleStop(int lostKey)
    {
        // Issue #528: Windows skipped the hook for a release while capture started.
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+P" };
        var physical = new HashSet<int>();
        HybridHotkeyAction? Press(int key, bool down, long now, bool recording, bool observed = true)
        {
            if (!observed) { physical.Remove(key); return null; }
            var action = state.Key(key, down, now, bindings, recording, RecordingMode.Toggle, held: physical.Contains);
            if (down) physical.Add(key); else physical.Remove(key);
            return action;
        }
        Press(0xA2, true, 0, false);
        Assert.Equal(HybridHotkeyAction.Start, Press(0x50, true, 10, false));
        Assert.Null(Press(0x50, false, 100, true, observed: lostKey != 0x50));
        Assert.Null(Press(0xA2, false, 110, true, observed: false));
        Assert.Null(Press(0xA2, true, 5000, true));
        Assert.Equal(HybridHotkeyAction.Stop, Press(0x50, true, 5010, true));
    }

    [Theory]
    [InlineData(RecordingMode.Hold, true)]
    [InlineData(RecordingMode.Hybrid, false)]
    public void LostReleaseStopsOnlyWhenTheModeDoesNotDependOnHoldDuration(RecordingMode mode, bool stop)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        var physical = new HashSet<int> { 0xA2 };
        state.Key(0xA2, true, 0, bindings, mode: mode, held: physical.Contains);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 0, bindings, mode: mode, held: physical.Contains));
        physical.Clear();
        // The next event arrives long after the press, but the release may have been a short tap.
        Assert.Equal(stop ? HybridHotkeyAction.Stop : (HybridHotkeyAction?)null,
            state.Key(0x41, true, 2000, bindings, true, mode, held: physical.Contains));
    }

    [Fact]
    public void PartiallyLostReleaseEndsTheGestureAsATap()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        var physical = new HashSet<int> { 0xA2 };
        state.Key(0xA2, true, 0, bindings, held: physical.Contains);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 0, bindings, held: physical.Contains));
        // Shift-up is lost; Ctrl stays held long past the hold threshold.
        Assert.Null(state.Key(0xA2, false, 1000, bindings, true, held: physical.Contains));
        physical.Clear();
        state.Key(0xA2, true, 2000, bindings, true, held: physical.Contains);
        physical.Add(0xA2);
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0xA0, true, 2010, bindings, true, held: physical.Contains));
    }

    [Fact]
    public void PartiallyLostReleaseDoesNotCancelOnTheNextKey()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+P" };
        var physical = new HashSet<int> { 0xA2 };
        state.Key(0xA2, true, 0, bindings, held: physical.Contains);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x50, true, 10, bindings, held: physical.Contains));
        // Ctrl-up is lost while P stays held; an unrelated key must not discard the capture.
        physical.Clear(); physical.Add(0x50);
        Assert.Null(state.Key(0x41, true, 50, bindings, true, held: physical.Contains));
        physical.Add(0x41);
        Assert.Null(state.Key(0x41, false, 60, bindings, true, held: physical.Contains));
        physical.Remove(0x41);
        Assert.Null(state.Key(0x50, false, 70, bindings, true, held: physical.Contains));
    }

    [Fact]
    public void LostHoldReleaseStopsEvenAfterTheModeChanges()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        var physical = new HashSet<int> { 0xA2 };
        state.Key(0xA2, true, 0, bindings, mode: RecordingMode.Hold, held: physical.Contains);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 0, bindings, mode: RecordingMode.Hold, held: physical.Contains));
        physical.Clear();
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0x41, true, 2000, bindings, true, RecordingMode.Toggle, held: physical.Contains));
    }

    [Fact]
    public void RepeatedHeldKeysAreNotTreatedAsLost()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+P" };
        var physical = new HashSet<int> { 0xA2 };
        state.Key(0xA2, true, 0, bindings, mode: RecordingMode.Toggle, held: _ => false);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x50, true, 10, bindings, false, RecordingMode.Toggle, held: physical.Contains));
        physical.Add(0x50);
        Assert.Null(state.Key(0x50, true, 40, bindings, true, RecordingMode.Toggle, held: physical.Contains));
        Assert.Null(state.Key(0x50, false, 80, bindings, true, RecordingMode.Toggle, held: physical.Contains));
    }

    [Fact]
    public void HeldShortcutThatStartedTheRecordingOwnsItsModifiers()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        Assert.False(state.Holds(0xA2));
        state.Key(0xA2, true, 0, bindings, mode: RecordingMode.Hold);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 10, bindings, mode: RecordingMode.Hold));

        Assert.True(state.Holds(0xA2));
        Assert.True(state.Holds(0xA0));
        Assert.False(state.Holds(0xA4));
        Assert.False(state.Holds(0x5B));
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0xA0, false, 500, bindings, true, RecordingMode.Hold));
        Assert.False(state.Holds(0xA2));
    }

    [Fact]
    public void ShortcutPressedToStopDoesNotOwnModifiers()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        state.Key(0xA2, true, 0, bindings, true, RecordingMode.Toggle);
        state.Key(0xA0, true, 10, bindings, true, RecordingMode.Toggle);

        Assert.False(state.Holds(0xA2));
    }

    // #709: another app's hook swallowed a key-up, and Windows still reports the key as down.
    [Fact]
    public void KeyWithLostReleaseStopsBlockingShortcutsAfterItGoesQuiet()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { ShortcutRules.Normalize("CTRL+SHIFT+SPACE") };
        static bool Held(int key) => true;
        state.Key(0xFF, true, 0, bindings, held: Held);
        Assert.Null(state.Key(0xA2, true, 1000, bindings, held: Held));
        state.Key(0xA2, false, 1100, bindings, held: key => key == 0xFF);

        Assert.Null(state.Key(0xA2, true, 1600, bindings, held: Held));
        Assert.Equal([0xFF], state.DroppedKeys);
        Assert.Null(state.Key(0xA0, true, 1610, bindings, held: Held));
        Assert.Empty(state.DroppedKeys);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x20, true, 1620, bindings, held: Held));
    }

    [Fact]
    public void HeldKeyThatRepeatsKeepsBlockingShortcuts()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { ShortcutRules.Normalize("CTRL+SHIFT+SPACE") };
        static bool Held(int key) => true;
        for (var time = 0; time <= 3000; time += 500) state.Key(0x41, true, time, bindings, held: Held);
        state.Key(0xA2, true, 3400, bindings, held: Held);
        state.Key(0xA0, true, 3410, bindings, held: Held);

        Assert.Null(state.Key(0x20, true, 3420, bindings, held: Held));
        Assert.Empty(state.DroppedKeys);
    }

    [Fact]
    public void ModifiersHeldForLongStillStartShortcuts()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { ShortcutRules.Normalize("CTRL+SHIFT+SPACE") };
        static bool Held(int key) => true;
        state.Key(0xA2, true, 0, bindings, held: Held);
        state.Key(0xA0, true, 5000, bindings, held: Held);

        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x20, true, 9000, bindings, held: Held));
    }

    [Fact]
    public void HeldShortcutKeyIsNeverDroppedWhileItsGestureRuns()
    {
        // Some media keys do not repeat while held, so push-to-talk on one stays quiet.
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "F13" };
        static bool Held(int key) => true;
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7C, true, 0, bindings, mode: RecordingMode.Hold, held: Held));
        Assert.Null(state.Key(0x41, false, 5000, bindings, true, RecordingMode.Hold, held: Held));
        Assert.Empty(state.DroppedKeys);

        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0x7C, false, 6000, bindings, true, RecordingMode.Hold, held: Held));
    }

    [Theory]
    [InlineData(RecordingMode.Toggle)]
    [InlineData(RecordingMode.Hold)]
    public void NextPressOfAShortcutWhoseReleaseWasLostStopsTheRecording(RecordingMode mode)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "F13" };
        static bool Held(int key) => true;
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7C, true, 0, bindings, mode: mode, held: Held));

        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0x7C, true, 5000, bindings, true, mode, held: Held));
        Assert.Equal([0x7C], state.DroppedKeys);
    }

    [Fact]
    public void AutoRepeatOfAToggleShortcutIsNotANewPress()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "F13" };
        static bool Held(int key) => true;
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7C, true, 0, bindings, mode: RecordingMode.Toggle, held: Held));
        for (var time = 500; time <= 4000; time += 500)
            Assert.Null(state.Key(0x7C, true, time, bindings, true, RecordingMode.Toggle, held: Held));
        Assert.Empty(state.DroppedKeys);
    }

    [Fact]
    public void ToggleShortcutWithLostReleaseDoesNotBlockItsOtherShortcuts()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "F13", ShortcutRules.Normalize("CTRL+SHIFT+SPACE") };
        static bool Held(int key) => true;
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7C, true, 0, bindings, mode: RecordingMode.Toggle, held: Held));

        Assert.Null(state.Key(0xA2, true, 5000, bindings, true, RecordingMode.Toggle, held: Held));
        Assert.Equal([0x7C], state.DroppedKeys);
        Assert.Null(state.Key(0xA0, true, 5010, bindings, true, RecordingMode.Toggle, held: Held));
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0x20, true, 5020, bindings, true, RecordingMode.Toggle, held: Held));
    }

    [Fact]
    public void LostReleaseFoundWhileAModifierIsHeldDoesNotBlockTheShortcut()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { ShortcutRules.Normalize("CTRL+SHIFT+SPACE") };
        static bool Held(int key) => true;
        state.Key(0xFF, true, 0, bindings, held: Held);
        state.Key(0xA2, true, 1000, bindings, held: Held);
        state.Key(0xA0, true, 1600, bindings, held: Held);
        Assert.Equal([0xFF], state.DroppedKeys);

        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x20, true, 1610, bindings, held: Held));
    }

    [Fact]
    public void LostReleaseDoesNotLiftABlockFromKeysTypedLater()
    {
        // Ctrl+Left was typed after the lost key, and Ctrl is still held.
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { ShortcutRules.Normalize("CTRL+SHIFT+SPACE") };
        state.Key(0xFF, true, 0, bindings, held: _ => true);
        state.Key(0xA2, true, 500, bindings, held: _ => true);
        state.Key(0x25, true, 600, bindings, held: _ => true);
        state.Key(0x25, false, 700, bindings, held: _ => true);
        state.Key(0xA0, true, 2000, bindings, held: key => key != 0x25);
        Assert.Equal([0xFF], state.DroppedKeys);

        Assert.Null(state.Key(0x20, true, 2010, bindings, held: key => key != 0x25));
    }

    [Fact]
    public void NextPressOfAModifierChordWhoseReleaseWasLostStopsTheRecording()
    {
        // Shift-up of a Toggle Ctrl+Shift shortcut got lost and Windows still reports Shift as held.
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+SHIFT" };
        static bool Held(int key) => true;
        state.Key(0xA2, true, 0, bindings, mode: RecordingMode.Toggle, held: Held);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0xA0, true, 10, bindings, mode: RecordingMode.Toggle, held: Held));
        Assert.Null(state.Key(0xA2, false, 100, bindings, true, RecordingMode.Toggle, held: Held));

        Assert.Null(state.Key(0xA2, true, 3000, bindings, true, RecordingMode.Toggle, held: Held));
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0xA0, true, 3010, bindings, true, RecordingMode.Toggle, held: Held));
    }

    [Theory]
    [InlineData(250, 1500)]
    [InlineData(1000, 1500)]
    [InlineData(2000, 2500)]
    [InlineData(20000, 20500)]
    [InlineData(long.MaxValue, long.MaxValue)]
    public void LostReleaseWaitsLongerThanTheSlowestRepeat(long repeatGap, long threshold) =>
        Assert.Equal(threshold, HybridHotkeyState.LostReleaseAfter(repeatGap));

    [Fact]
    public void SlowAccessibilityRepeatsOfAHeldShortcutAreNotNewPresses()
    {
        // FilterKeys can repeat a held key only every two seconds.
        var state = new HybridHotkeyState { LostReleaseMilliseconds = HybridHotkeyState.LostReleaseAfter(2000) };
        var bindings = new HashSet<string> { "F13" };
        static bool Held(int key) => true;
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7C, true, 0, bindings, mode: RecordingMode.Hold, held: Held));
        Assert.Null(state.Key(0x7C, true, 2000, bindings, true, RecordingMode.Hold, held: Held));
        Assert.Null(state.Key(0x7C, true, 4000, bindings, true, RecordingMode.Hold, held: Held));
        Assert.Empty(state.DroppedKeys);

        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0x7C, false, 5000, bindings, true, RecordingMode.Hold, held: Held));
    }

    [Fact]
    public void TypingWithoutAHeldKeyNeverReadsTheRepeatTiming()
    {
        // Letters, a modifier and a capital letter: no event compares the gap of another held key.
        var reads = 0;
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { ShortcutRules.Normalize("CTRL+SHIFT") };
        static bool Held(int key) => true;
        long Source() { reads++; return HybridHotkeyState.DefaultLostReleaseMilliseconds; }
        foreach (var (key, down, time) in new[] { (0x41, true, 0L), (0x41, false, 60L), (0x42, true, 120L), (0x42, false, 180L),
            (0xA0, true, 240L), (0x43, true, 300L), (0x43, false, 360L), (0xA0, false, 420L) })
        {
            state.ReadLostReleaseFrom(Source);
            state.Key(key, down, time, bindings, held: Held);
        }
        Assert.Equal(0, reads);
    }

    [Fact]
    public void AnAutoRepeatReadsTheRepeatTimingOnce()
    {
        var reads = 0;
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "F13" };
        static bool Held(int key) => true;
        long Source() { reads++; return HybridHotkeyState.LostReleaseAfter(2000); }
        state.ReadLostReleaseFrom(Source);
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7C, true, 0, bindings, mode: RecordingMode.Hold, held: Held));
        Assert.Equal(0, reads);
        // A slow accessibility repeat of the held key compares its gap with the threshold read for this event.
        state.ReadLostReleaseFrom(Source);
        Assert.Null(state.Key(0x7C, true, 2000, bindings, true, RecordingMode.Hold, held: Held));
        Assert.Equal(1, reads);
        Assert.Empty(state.DroppedKeys);
    }

    [Theory]
    [InlineData(false, 0u, 0u, 0u, 250L)]
    [InlineData(false, 0u, 0u, 3u, 1000L)]
    [InlineData(true, 2000u, 500u, 1u, 2000L)]
    [InlineData(true, 1000u, 20000u, 1u, 20000L)]
    [InlineData(true, 0u, 0u, 1u, long.MaxValue)]
    [InlineData(true, 1000u, 0u, 1u, long.MaxValue)]
    public void RepeatGapFollowsKeyboardAndFilterKeysSettings(bool filterOn, uint delay, uint repeat, uint keyboardDelay, long gap) =>
        Assert.Equal(gap, HybridHotkeyRepeat.LongestGap(filterOn, delay, repeat, keyboardDelay));

    [Fact]
    public void WithoutKeyRepeatAQuietHeldKeyKeepsBlocking()
    {
        // FilterKeys without repeats: a held key stays quiet, so it is never taken as released.
        var state = new HybridHotkeyState { LostReleaseMilliseconds = HybridHotkeyState.LostReleaseAfter(long.MaxValue) };
        var bindings = new HashSet<string> { ShortcutRules.Normalize("CTRL+SHIFT+SPACE") };
        static bool Held(int key) => true;
        state.Key(0x41, true, 0, bindings, held: Held);
        state.Key(0xA2, true, 60000, bindings, held: Held);
        state.Key(0xA0, true, 60010, bindings, held: Held);

        Assert.Null(state.Key(0x20, true, 60020, bindings, held: Held));
        Assert.Empty(state.DroppedKeys);
    }

    [Fact]
    public void WithoutKeyRepeatASecondPressAfterALostReleaseIsANewPress()
    {
        var state = new HybridHotkeyState { LostReleaseMilliseconds = HybridHotkeyState.LostReleaseAfter(long.MaxValue) };
        var bindings = new HashSet<string> { "F13" };
        static bool Held(int key) => true;
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7C, true, 0, bindings, mode: RecordingMode.Toggle, held: Held));

        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0x7C, true, 300, bindings, true, RecordingMode.Toggle, held: Held));
    }

    [Fact]
    public void PressThatOnlyStoppedAnotherRecordingDoesNotKeepItsQuietKey()
    {
        // F13 stopped a recording started elsewhere, then its key-up got lost.
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "F13", "F14" };
        static bool Held(int key) => true;
        Assert.Equal(HybridHotkeyAction.Stop, state.Key(0x7C, true, 0, bindings, true, RecordingMode.Hybrid, held: Held));

        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7D, true, 5000, bindings, mode: RecordingMode.Hybrid, held: Held));
        Assert.Equal([0x7C], state.DroppedKeys);
    }

    [Fact]
    public void RejectedStartDoesNotKeepItsQuietKey()
    {
        // The app could not start, so no capture runs, and the key-up of that press got lost.
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "F13", "F14" };
        static bool Held(int key) => true;
        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7C, true, 0, bindings, mode: RecordingMode.Hold, held: Held));

        Assert.Equal(HybridHotkeyAction.Start, state.Key(0x7D, true, 5000, bindings, mode: RecordingMode.Hold, held: Held));
        Assert.Equal([0x7C], state.DroppedKeys);
    }

    [Theory]
    // Ctrl+Alt with either key pressed or released first, Alt+D, right Alt as a generic key, and no Alt at all (#861).
    [InlineData("CTRL+ALT", new[] { 0xA2, 0xA4 }, new[] { 0xA4, 0xA2 }, 0xA4)]
    [InlineData("CTRL+ALT", new[] { 0xA4, 0xA2 }, new[] { 0xA2, 0xA4 }, 0xA4)]
    [InlineData("ALT+D", new[] { 0xA4, 0x44 }, new[] { 0xA4, 0x44 }, 0xA4)]
    [InlineData("CTRL+ALT", new[] { 0x11, 0x12 }, new[] { 0x12, 0x11 }, 0x12)]
    [InlineData("CTRL+SHIFT", new[] { 0xA2, 0xA0 }, new[] { 0xA0, 0xA2 }, -1)]
    public void OnlyTheReleaseOfAnAltUsedByAShortcutIsReported(string chord, int[] press, int[] release, int alt)
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { chord };
        // The tap that starts a dictation and the one that stops it.
        foreach (var recording in new[] { false, true })
        {
            foreach (var key in press) { state.Key(key, true, 0, bindings, recording); Assert.False(state.ReleasesUsedAlt); }
            foreach (var key in release)
            {
                state.Key(key, false, 100, bindings, true);
                Assert.Equal(key == alt, state.ReleasesUsedAlt);
            }
        }
    }

    [Fact]
    public void AltOutsideAShortcutStillOpensTheMenuOfTheAppInFront()
    {
        var state = new HybridHotkeyState();
        var bindings = new HashSet<string> { "CTRL+ALT" };
        void Tap(bool paused, params int[] keys)
        {
            foreach (var key in keys) state.Key(key, true, 0, bindings, paused: paused);
            foreach (var key in keys.Reverse()) { state.Key(key, false, 10, bindings, paused: paused); Assert.False(state.ReleasesUsedAlt); }
        }
        Tap(false, 0xA4);
        // A paused shortcut does nothing, so its keys belong to the app.
        Tap(true, 0xA2, 0xA4);
        // An Alt whose release got lost does not count for the next, unrelated press.
        state.Key(0xA2, true, 20, bindings);
        state.Key(0xA4, true, 20, bindings);
        state.Key(0xA2, false, 30, bindings, held: _ => false);
        Tap(false, 0xA4);
        // Also when that press is the first event after the lost release.
        state.Key(0xA2, true, 40, bindings);
        state.Key(0xA4, true, 40, bindings);
        state.Key(0xA2, false, 50, bindings, held: _ => true);
        state.Key(0xA4, true, 60, bindings, held: _ => false);
        state.Key(0xA4, false, 70, bindings);
        Assert.False(state.ReleasesUsedAlt);
    }
}
