using TypeWhisper.WinUI;
using Xunit;
using static TypeWhisper.WinUI.HybridHotkeyAction;

namespace TypeWhisper.Presentation.Tests;

/// <summary>Dictation shortcuts that start through WM_HOTKEY, while no keyboard hook is installed.</summary>
public class RegisteredHotkeyTests
{
    private const string Chord = "CTRL+SHIFT+D";
    private static readonly int[] Keys = [0xA2, 0xA0, 'D'];
    private static readonly HashSet<string> Bindings = [Chord];

    private static HybridHotkeyState Started(RecordingMode mode, long at = 0)
    {
        var state = new HybridHotkeyState();
        Assert.Equal([Start], state.Registered(Chord, Keys, RegisteredKeys.Held, at, mode: mode));
        return state;
    }

    private static HybridHotkeyAction? Release(HybridHotkeyState state, long at, RecordingMode mode, bool recording = true)
    {
        HybridHotkeyAction? result = null;
        foreach (var key in Keys.Reverse())
        {
            // Every key is released, also after the action.
            var action = state.Key(key, false, at, Bindings, recording && result is null, mode);
            result ??= action;
        }
        return result;
    }

    [Theory]
    [InlineData(RecordingMode.Toggle, 50, false)]
    [InlineData(RecordingMode.Toggle, 1000, false)]
    [InlineData(RecordingMode.Hold, 50, true)]
    [InlineData(RecordingMode.Hold, 1000, true)]
    [InlineData(RecordingMode.Hybrid, 299, false)]
    [InlineData(RecordingMode.Hybrid, 300, true)]
    public void ReleaseSeenByTheHookEndsTheGestureLikeBefore(RecordingMode mode, int duration, bool stop)
    {
        // The time counts from the key press, not from the moment the message was handled.
        var state = Started(mode, 100);
        Assert.Null(state.Key('D', true, 120, Bindings, true, mode));
        Assert.Equal(stop ? Stop : null, Release(state, 100 + duration, mode));
        Assert.Equal([stop ? Start : Stop], state.Registered(Chord, Keys, RegisteredKeys.Held, 2000, !stop, mode));
    }

    [Theory]
    [InlineData(RecordingMode.Toggle, false)]
    [InlineData(RecordingMode.Hybrid, false)]
    [InlineData(RecordingMode.Hold, true)]
    public void ShortPressThatIsOverBeforeItsMessageIsHandled(RecordingMode mode, bool stop)
    {
        var state = new HybridHotkeyState();
        Assert.Equal(stop ? [Start, Stop] : [Start], state.Registered(Chord, [], RegisteredKeys.Released, 0, mode: mode));
        Assert.False(state.AwaitsRelease);
        Assert.Equal([stop ? Start : Stop], state.Registered(Chord, Keys, RegisteredKeys.Held, 400, !stop, mode));
    }

    [Theory]
    [InlineData(RecordingMode.Toggle)]
    [InlineData(RecordingMode.Hybrid)]
    [InlineData(RecordingMode.Hold)]
    public void PartlyReleasedShortcutDoesNotBlockTheNextPress(RecordingMode mode)
    {
        var state = new HybridHotkeyState();
        var hold = mode == RecordingMode.Hold;
        Assert.Equal(hold ? [Start, Stop] : [Start], state.Registered(Chord, [0xA2, 0xA0], RegisteredKeys.Released, 0, mode: mode));
        // Ctrl and Shift stay down, only the main key is pressed again.
        Assert.Equal([hold ? Start : Stop], state.Registered(Chord, Keys, RegisteredKeys.Held, 200, !hold, mode));
    }

    [Theory]
    [InlineData(RecordingMode.Toggle)]
    [InlineData(RecordingMode.Hybrid)]
    [InlineData(RecordingMode.Hold)]
    public void PressTheHookResolvedDoesNotActAgain(RecordingMode mode)
    {
        // The hook sees the key first. Its WM_HOTKEY for the same press follows, with the same time.
        var state = new HybridHotkeyState();
        state.Key(0xA2, true, 0, Bindings, mode: mode);
        state.Key(0xA0, true, 10, Bindings, mode: mode);
        Assert.Equal(Start, state.Key('D', true, 20, Bindings, mode: mode));
        Assert.Empty(state.Registered(Chord, Keys, RegisteredKeys.Held, 20, true, mode));
        Assert.Equal(mode == RecordingMode.Toggle ? null : Stop, Release(state, 600, mode));
        // Only that one press is skipped, so a quick second one that no hook saw still counts.
        state.Key(0xA2, true, 700, Bindings, false, mode);
        state.Key(0xA0, true, 700, Bindings, false, mode);
        Assert.Equal(Start, state.Key('D', true, 700, Bindings, false, mode));
        Assert.Empty(state.Registered(Chord, Keys, RegisteredKeys.Held, 700, true, mode));
        Assert.Equal([Stop], state.Registered(Chord, Keys, RegisteredKeys.Held, 900, true, mode));
    }

    [Fact]
    public void StopSeenByTheHookIsNotFollowedByAStart()
    {
        var state = Started(RecordingMode.Toggle);
        Release(state, 50, RecordingMode.Toggle);
        state.Key(0xA2, true, 1000, Bindings, true, RecordingMode.Toggle);
        state.Key(0xA0, true, 1010, Bindings, true, RecordingMode.Toggle);
        Assert.Equal(Stop, state.Key('D', true, 1020, Bindings, true, RecordingMode.Toggle));
        // The recording has already ended when the message of the same press arrives.
        Assert.Empty(state.Registered(Chord, Keys, RegisteredKeys.Held, 1020, false, RecordingMode.Toggle));
    }

    [Theory]
    [InlineData(RecordingMode.Toggle, null)]
    [InlineData(RecordingMode.Hybrid, nameof(Cancel))]
    [InlineData(RecordingMode.Hold, nameof(Cancel))]
    public void ExtraKeyDiscardsAHeldGesture(RecordingMode mode, string? expected)
    {
        var state = Started(mode);
        // In Toggle mode the shortcut is normally released before the next key.
        if (mode == RecordingMode.Toggle) Release(state, 80, mode);
        Assert.Equal(expected, state.Key('W', true, 100, Bindings, true, mode)?.ToString());
    }

    [Fact]
    public void ShortcutStartsWhileAnUnrelatedKeyIsHeld()
    {
        // Without a hook the held W is unknown, and it must not end the recording by itself.
        var state = Started(RecordingMode.Hold);
        Assert.Equal(Stop, Release(state, 500, RecordingMode.Hold));
    }

    [Theory]
    [InlineData(RecordingMode.Toggle)]
    [InlineData(RecordingMode.Hybrid)]
    [InlineData(RecordingMode.Hold)]
    public void PausedOrDelayedPressStartsNothing(RecordingMode mode)
    {
        var state = new HybridHotkeyState();
        Assert.Empty(state.Registered(Chord, Keys, RegisteredKeys.Held, 0, mode: mode, paused: true));
        Assert.Empty(state.Registered(Chord, Keys, RegisteredKeys.Held, 0, mode: mode, stale: true));
        Assert.False(state.AwaitsRelease);
        Assert.Equal([Start], state.Registered(Chord, Keys, RegisteredKeys.Held, 1000, mode: mode));
    }

    [Fact]
    public void DelayedPressStillStopsARecording() => Assert.Equal([Stop],
        new HybridHotkeyState().Registered(Chord, Keys, RegisteredKeys.Held, 0, true, RecordingMode.Toggle, stale: true));

    [Theory]
    [InlineData(RecordingMode.Hold, 60, nameof(Stop))]
    [InlineData(RecordingMode.Hybrid, 200, null)]
    [InlineData(RecordingMode.Hybrid, 400, nameof(Stop))]
    public void ReleaseTheHookMissedIsLookedUp(RecordingMode mode, int lastHeld, string? expected)
    {
        var state = Started(mode);
        Assert.True(state.AwaitsRelease);
        Assert.Null(state.Observe(_ => true, lastHeld));
        Assert.Equal(expected, state.Observe(key => key != 'D', lastHeld + 50)?.ToString());
        Assert.False(state.AwaitsRelease);
        // The release reaches the hook after all, or a second look follows: nothing happens twice.
        Assert.Null(state.Observe(_ => false, lastHeld + 100));
        Assert.Null(Release(state, lastHeld + 100, mode, expected is null));
    }

    [Fact]
    public void ToggleDoesNotWaitForARelease() => Assert.False(Started(RecordingMode.Toggle).AwaitsRelease);

    [Fact]
    public void GestureOfTheHookIsNotLookedUp()
    {
        var state = new HybridHotkeyState();
        foreach (var key in Keys) state.Key(key, true, 0, Bindings, mode: RecordingMode.Hold);
        Assert.False(state.AwaitsRelease);
    }

    [Theory]
    [InlineData(RecordingMode.Toggle)]
    [InlineData(RecordingMode.Hybrid)]
    [InlineData(RecordingMode.Hold)]
    public void InterruptionForgetsTheGestureButNotTheShortcut(RecordingMode mode)
    {
        var state = Started(mode);
        state.ResetAfterInterruption([]);
        Assert.False(state.AwaitsRelease);
        Assert.Null(Release(state, 500, mode));
        Assert.Equal([Start], state.Registered(Chord, Keys, RegisteredKeys.Held, 9000, mode: mode));
    }

    [Fact]
    public void HoldIgnoresAPressWhileAnotherStartIsRecording()
    {
        // The recording was started elsewhere, e.g. through the API.
        Assert.Empty(new HybridHotkeyState().Registered(Chord, Keys, RegisteredKeys.Held, 0, true, RecordingMode.Hold));
        // A second press of the same shortcut means that the release of the first one got lost.
        Assert.Equal([Stop], Started(RecordingMode.Hold).Registered(Chord, Keys, RegisteredKeys.Held, 5000, true, RecordingMode.Hold));
    }

    [Fact]
    public void SeveralShortcutsShareOneRecording()
    {
        const string other = "ALT+SHIFT+F9";
        HashSet<string> both = ["CTRL+SHIFT", Chord, other];
        var state = new HybridHotkeyState();
        Assert.Equal([Start], state.Registered(other, [0xA4, 0xA0, 0x78], RegisteredKeys.Held, 0, mode: RecordingMode.Toggle));
        foreach (var key in new[] { 0x78, 0xA0, 0xA4 }) Assert.Null(state.Key(key, false, 100, both, true, RecordingMode.Toggle));
        // The modifier-only shortcut is only seen by the hook, and ends the recording of the other one.
        Assert.Null(state.Key(0xA2, true, 1000, both, true, RecordingMode.Toggle));
        Assert.Equal(Stop, state.Key(0xA0, true, 1010, both, true, RecordingMode.Toggle));
    }

    [Fact]
    public void ModifierShortcutThatGrowsIntoAnotherOneIsStillDiscarded()
    {
        // Ctrl+Shift starts, the D of Ctrl+Shift+D discards that start. Its WM_HOTKEY must not start again.
        HashSet<string> both = ["CTRL+SHIFT", Chord];
        var state = new HybridHotkeyState();
        state.Key(0xA2, true, 0, both, mode: RecordingMode.Toggle);
        Assert.Equal(Start, state.Key(0xA0, true, 10, both, mode: RecordingMode.Toggle));
        Assert.Equal(Cancel, state.Key('D', true, 60, both, true, RecordingMode.Toggle));
        Assert.Empty(state.Registered(Chord, Keys, RegisteredKeys.Held, 60, false, RecordingMode.Toggle));
    }

    [Fact]
    public void ModifierShortcutThatStopsIsNotFollowedByAStartOfTheLongerOne()
    {
        HashSet<string> both = ["CTRL+SHIFT", Chord];
        var state = new HybridHotkeyState();
        state.Key(0xA2, true, 0, both, true, RecordingMode.Toggle);
        Assert.Equal(Stop, state.Key(0xA0, true, 10, both, true, RecordingMode.Toggle));
        // By the time the D follows, the recording has ended.
        Assert.Null(state.Key('D', true, 150, both, false, RecordingMode.Toggle));
        Assert.Empty(state.Registered(Chord, Keys, RegisteredKeys.Held, 150, false, RecordingMode.Toggle));
    }

    [Fact]
    public void HeldShortcutIsKnownToTheEnterAndAltHandling()
    {
        var state = new HybridHotkeyState();
        state.Registered("CTRL+ALT+K", [0xA2, 0xA4, 'K'], RegisteredKeys.Held, 0, mode: RecordingMode.Hold);
        Assert.True(state.Holds(0xA2));
        Assert.True(state.Holds(0xA4));
        Assert.False(state.Holds(0xA0));
        HashSet<string> bindings = ["CTRL+ALT+K"];
        Assert.Equal(Stop, state.Key('K', false, 500, bindings, true, RecordingMode.Hold));
        Assert.False(state.Holds(0xA2));
        state.Key(0xA4, false, 510, bindings, false, RecordingMode.Hold);
        Assert.True(state.ReleasesUsedAlt);
    }

    [Theory]
    [InlineData(RecordingMode.Toggle)]
    [InlineData(RecordingMode.Hybrid)]
    [InlineData(RecordingMode.Hold)]
    public void HiddenKeysStartOnceAndTheNextPressStops(RecordingMode mode)
    {
        var state = new HybridHotkeyState();
        // Not a release: Hold must not stop right away.
        Assert.Equal([Start], state.Registered(Chord, [], RegisteredKeys.Unreadable, 0, mode: mode));
        Assert.False(state.AwaitsRelease);
        Assert.Equal([Stop], state.Registered(Chord, [], RegisteredKeys.Unreadable, 3000, true, mode));
        // That press was the stop. Hold ignores another one while a recording from elsewhere runs.
        Assert.Equal(mode == RecordingMode.Hold ? [] : [Stop], state.Registered(Chord, [], RegisteredKeys.Unreadable, 6000, true, mode));
    }

    [Theory]
    [InlineData(250)]
    [InlineData(1000)]
    public void EndOfTheRepeatsIsTheRelease(long gap)
    {
        var held = new RepeatedShortcut(Chord, 0, gap);
        // Nothing for the whole delay before the first repeat, and some more.
        for (long now = 50; now <= gap + RepeatedShortcut.MarginMilliseconds; now += 50) Assert.False(held.Released(RegisteredKeys.Unreadable, now));
        long last = 0;
        for (long at = gap; at < 20_000; at += 33) { held.Repeat(last = at); Assert.False(held.Released(RegisteredKeys.Unreadable, at + 20)); }
        var end = last + gap + RepeatedShortcut.MarginMilliseconds;
        Assert.False(held.Released(RegisteredKeys.Unreadable, end));
        Assert.False(held.Released(RegisteredKeys.Unreadable, end + 50));
        Assert.True(held.Released(RegisteredKeys.Unreadable, end + 100));
        Assert.Equal(Stop, held.Release(RecordingMode.Hold));
        Assert.Equal(Stop, held.Release(RecordingMode.Hybrid));
    }

    [Fact]
    public void RepeatsThatWaitedForABusyUiThreadStillCount()
    {
        var held = new RepeatedShortcut(Chord, 0, 250);
        held.Repeat(250);
        // The timer runs first after a pause of three seconds, then the repeats of that time are handled.
        Assert.False(held.Released(RegisteredKeys.Unreadable, 3250));
        held.Repeat(3240);
        Assert.False(held.Released(RegisteredKeys.Unreadable, 3300));
        Assert.False(held.Released(RegisteredKeys.Unreadable, 3900));
        // The next quiet time is checked twice again.
        Assert.False(held.Released(RegisteredKeys.Unreadable, 4000));
        Assert.True(held.Released(RegisteredKeys.Unreadable, 4050));
    }

    [Fact]
    public void TapWithoutRepeatsEndsHoldAndKeepsHybridRunning()
    {
        var tap = new RepeatedShortcut(Chord, 0, 250);
        // The first repeat may come clearly later than the setting says.
        Assert.False(tap.Released(RegisteredKeys.Unreadable, 650));
        Assert.False(tap.Released(RegisteredKeys.Unreadable, 750));
        Assert.False(tap.Released(RegisteredKeys.Unreadable, 751));
        Assert.True(tap.Released(RegisteredKeys.Unreadable, 801));
        Assert.Equal(Stop, tap.Release(RecordingMode.Hold));
        Assert.Null(tap.Release(RecordingMode.Hybrid));
    }

    [Fact]
    public void ReadableKeysDecideOverTheRepeats()
    {
        var held = new RepeatedShortcut(Chord, 0, 250);
        Assert.False(held.Released(RegisteredKeys.Held, 5000));
        Assert.False(held.Released(RegisteredKeys.Unreadable, 5700));
        Assert.True(held.Released(RegisteredKeys.Released, 5710));
        Assert.Equal(Stop, held.Release(RecordingMode.Hybrid));
    }

    [Fact]
    public void RecordingWithoutKeyRepeatsHasAnEnd()
    {
        var held = new RepeatedShortcut(Chord, 0, long.MaxValue);
        Assert.False(held.Repeats);
        Assert.False(held.Released(RegisteredKeys.Unreadable, RepeatedShortcut.LongestWithoutRepeatsMilliseconds));
        Assert.False(held.Released(RegisteredKeys.Unreadable, RepeatedShortcut.LongestWithoutRepeatsMilliseconds + 50));
        Assert.True(held.Released(RegisteredKeys.Unreadable, RepeatedShortcut.LongestWithoutRepeatsMilliseconds + 100));
        Assert.Equal(Stop, held.Release(RecordingMode.Hold));
    }

    [Theory]
    [InlineData("CTRL+SHIFT", true)]
    [InlineData("WIN+ALT", true)]
    [InlineData("CTRL+SHIFT+D", false)]
    [InlineData("F9", false)]
    public void OnlyModifierShortcutsNeedTheKeyboardHookWhileNothingRuns(string chord, bool hook) =>
        Assert.Equal(hook, ShortcutRules.NeedsKeyboardHook(chord));

    [Fact]
    public void MouseShortcutsKeepTheirHook() =>
        Assert.True(ShortcutRules.NeedsKeyboardHook("CTRL+" + ShortcutKeys.Token(0x05)));
}
