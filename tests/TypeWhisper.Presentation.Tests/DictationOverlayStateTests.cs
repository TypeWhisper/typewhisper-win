using TypeWhisper.WinUI;
using TypeWhisper.Presentation;
using Xunit;

public sealed class DictationOverlayStateTests
{
    [Theory]
    [InlineData(6, false, 4)]
    [InlineData(6, true, 6)]
    [InlineData(0, true, 0)]
    [InlineData(1, false, 1)]
    [InlineData(2, false, 2)]
    [InlineData(3, false, 3)]
    public void ModelLoadingIsVisibleOnlyAfterADictationAttempt(int phase, bool attempted, int expected)
    {
        Assert.Equal((DictationPhase)expected, DictationOverlayState.VisiblePhase((DictationPhase)phase, attempted));
    }

    [Theory]
    [InlineData(6, false, 1)]
    [InlineData(0, false, 1)]
    [InlineData(1, false, 1)]
    [InlineData(6, true, 6)]
    [InlineData(1, true, 6)]
    [InlineData(3, false, 3)]
    [InlineData(2, true, 2)]
    public void CaptureDuringModelLoadingShowsRecordingUntilTheUserFinishes(int phase, bool stopped, int expected)
    {
        Assert.Equal((DictationPhase)expected, DictationOverlayState.VisiblePhase((DictationPhase)phase, false, earlyCapture: true, earlyStop: stopped));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    public void WordsInTheOverlayHideWhenRecordingStops(bool enabled, bool supported, bool visibleWhileRecording)
    {
        var state = new DictationOverlayState(DictationPhase.Recording, TimeSpan.Zero, "Recording", "Notepad");
        Assert.Equal(visibleWhileRecording, state.ShouldShowTranscript(OverlayMode.Overlay, enabled, supported));

        foreach (var phase in Enum.GetValues<DictationPhase>().Where(phase => phase != DictationPhase.Recording))
            Assert.False((state with { Phase = phase }).ShouldShowTranscript(OverlayMode.Overlay, enabled, supported));
    }

    [Fact]
    public void MinimalTranscriptStaysHiddenThroughoutDictation()
    {
        foreach (var phase in Enum.GetValues<DictationPhase>())
        {
            var state = new DictationOverlayState(phase, TimeSpan.Zero, "Status", "Notepad");
            Assert.False(state.ShouldShowTranscript(OverlayMode.Minimal, true, true));
        }
    }

    [Fact]
    public void ErrorsCopiesAndTheEscapeWarningShowWithTheOverlaySwitchedOff()
    {
        var state = new DictationOverlayState(DictationPhase.Recording, TimeSpan.Zero, "Status", "Notepad");
        Assert.True((state with { CancelWarning = "Press Esc again" }).IsImportant);
        foreach (var phase in Enum.GetValues<DictationPhase>())
            Assert.Equal(phase is DictationPhase.Error or DictationPhase.Copied, (state with { Phase = phase }).IsImportant);
    }

    [Fact]
    public void AFinishedDictationWhoseMicrophoneWentAwayShowsWithTheOverlaySwitchedOff()
    {
        // The text was inserted, but it ends where the microphone went away.
        var state = new DictationOverlayState(DictationPhase.Completed, TimeSpan.Zero, "Inserted", "Notepad", Warning: "Microphone disconnected");
        Assert.True(state.IsImportant);
        Assert.Equal(OverlayPresence.Dictation, state.PresenceAfterChange(OverlayVisibility.Never, onScreen: true));
        Assert.Equal(OverlayPresence.Hidden, state.PresenceAfterChange(OverlayVisibility.Never, onScreen: false));
        // It already says so while the text is on its way, since the user may still be speaking.
        foreach (var phase in Enum.GetValues<DictationPhase>())
            Assert.Equal(phase is DictationPhase.Processing or DictationPhase.Completed, (state with { Phase = phase }).ShowsWarning);
        Assert.False((state with { Warning = "" }).IsImportant);
    }

    [Theory]
    [InlineData(RecordingMode.Hybrid, "Hybrid")]
    [InlineData(RecordingMode.Toggle, "Toggle")]
    [InlineData(RecordingMode.Hold, "Hold")]
    public void RuntimeStateLabelsSelectedRecordingMode(RecordingMode mode, string label)
    {
        var state = new DictationOverlayState(DictationPhase.Recording, TimeSpan.Zero, "Recording", "Notepad", RecordingMode: mode);
        Assert.Equal(label, state.RecordingModeLabel);
    }

    [Theory]
    [InlineData(0, "READY")]
    [InlineData(1, "RECORDING")]
    [InlineData(2, "TRANSCRIBING")]
    [InlineData(3, "ERROR")]
    [InlineData(6, "LOADING MODEL")]
    [InlineData(7, "COPIED")]
    public void RuntimeStateRetainsRealSessionData(int phase, string label)
    {
        var state = new DictationOverlayState((DictationPhase)phase, TimeSpan.FromSeconds(12), "Session status", "Notepad");
        Assert.Equal(label, state.Label);
        Assert.Equal("Notepad", state.TargetApp);
        Assert.Equal(TimeSpan.FromSeconds(12), state.Duration);
        Assert.Equal("Session status", state.Message);
    }

    [Fact]
    public void BlockedPasteNoticeIsNotReplacedByAnEscapeWarning()
    {
        // A blocked paste has nothing left to cancel; its clipboard notice must stay readable.
        var state = new DictationOverlayState(DictationPhase.Copied, TimeSpan.Zero, "Not inserted", "Notepad", CancelWarning: "Press Esc again");
        Assert.False(state.ShowsCancelWarning);
        Assert.Equal("COPIED", state.Label);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(7)]
    public void AMessageWhoseTimeIsOverMakesWayForTheWaitingOverlayAndDoesNotComeBack(int phase)
    {
        // The session keeps the phase until the next dictation, the overlay shows the message for five seconds only.
        var state = new DictationOverlayState((DictationPhase)phase, TimeSpan.Zero, "Not inserted", "Notepad");
        Assert.Equal(OverlayPresence.Waiting, DictationOverlayState.PresenceBetweenDictations(OverlayVisibility.Always));
        Assert.Equal(OverlayPresence.Waiting, state.PresenceAfterChange(OverlayVisibility.Always, onScreen: false));
        Assert.Equal(OverlayPresence.Hidden, state.PresenceAfterChange(OverlayVisibility.DuringActivity, onScreen: false));
        Assert.Equal(OverlayPresence.Hidden, state.PresenceAfterChange(OverlayVisibility.Never, onScreen: false));
        // A setting changed while it is still readable must not take it away.
        foreach (var visibility in Enum.GetValues<OverlayVisibility>())
            Assert.Equal(OverlayPresence.Dictation, state.PresenceAfterChange(visibility, onScreen: true));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(6)]
    public void TurningTheOverlayOnShowsARunningDictationAtOnce(int phase)
    {
        var state = new DictationOverlayState((DictationPhase)phase, TimeSpan.Zero, "", "Notepad");
        Assert.Equal(OverlayPresence.Dictation, state.PresenceAfterChange(OverlayVisibility.DuringActivity, onScreen: false));
        Assert.Equal(OverlayPresence.Dictation, state.PresenceAfterChange(OverlayVisibility.Always, onScreen: false));
        Assert.Equal(OverlayPresence.Hidden, state.PresenceAfterChange(OverlayVisibility.Never, onScreen: true));
        Assert.Equal(OverlayPresence.Dictation, (state with { CancelWarning = "Press Esc again" }).PresenceAfterChange(OverlayVisibility.Never, onScreen: false));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void NothingToSayLeavesOnlyTheWaitingOverlay(int phase)
    {
        var state = new DictationOverlayState((DictationPhase)phase, TimeSpan.Zero, "", "Notepad");
        Assert.Equal(OverlayPresence.Waiting, state.PresenceAfterChange(OverlayVisibility.Always, onScreen: false));
        Assert.Equal(OverlayPresence.Hidden, state.PresenceAfterChange(OverlayVisibility.DuringActivity, onScreen: false));
    }

    [Fact]
    public void TheWaitingOverlaySaysReadyOnlyWhenADictationWouldStart()
    {
        Assert.Equal("Ready", ReadinessTexts.Waiting(DictationReadiness.Ready, loadingModel: false));
        // Another model can load while the one in use still works.
        Assert.Equal("Ready", ReadinessTexts.Waiting(DictationReadiness.Ready, loadingModel: true));
        Assert.Equal("Loading model…", ReadinessTexts.Waiting(DictationReadiness.Starting, loadingModel: true));
        Assert.Equal("Getting ready…", ReadinessTexts.Waiting(DictationReadiness.Starting, loadingModel: false));
        foreach (var state in Enum.GetValues<DictationReadiness>().Where(state => state != DictationReadiness.Ready))
            Assert.DoesNotContain("Ready", ReadinessTexts.Waiting(state, loadingModel: false));
    }

    [Fact]
    public void AChosenCopyIsACompletedDictationLabelledCopied()
    {
        var chosen = new DictationOverlayState(DictationPhase.Completed, TimeSpan.Zero, "Copied to clipboard", "Notepad", CopyChosen: true);
        Assert.Equal("COPIED", chosen.Label);
        Assert.Equal("DONE", (chosen with { CopyChosen = false }).Label);
        Assert.Equal("NOT TIDIED UP", (chosen with { CopyChosen = false, NotTidiedUp = true }).Label);
    }
}
