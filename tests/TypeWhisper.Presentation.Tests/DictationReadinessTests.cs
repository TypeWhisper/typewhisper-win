using TypeWhisper.Presentation;
using Xunit;

public sealed class DictationReadinessTests
{
    private static readonly DictationFacts Working = new() { HasMicrophone = true, ModelReady = true, HasShortcut = true };

    [Fact]
    public void EverythingInPlaceIsReady() => Assert.Equal(DictationReadiness.Ready, Working.Readiness);

    [Fact]
    public void ARunningDictationComesBeforeEverythingElse()
    {
        var broken = new DictationFacts { Recording = true, Writing = true, MicrophoneBlocked = true, Paused = true };
        Assert.Equal(DictationReadiness.Recording, broken.Readiness);
        Assert.Equal(DictationReadiness.Writing, (broken with { Recording = false }).Readiness);
    }

    [Fact]
    public void MissingStepsShowOneAfterTheOther()
    {
        var facts = new DictationFacts { MicrophoneBlocked = true };
        Assert.Equal(DictationReadiness.MicrophoneBlocked, facts.Readiness);
        facts = facts with { MicrophoneBlocked = false };
        Assert.Equal(DictationReadiness.NoMicrophone, facts.Readiness);
        facts = facts with { HasMicrophone = true };
        Assert.Equal(DictationReadiness.NoSpeechRecognition, facts.Readiness);
        facts = facts with { ModelReady = true };
        Assert.Equal(DictationReadiness.NoShortcut, facts.Readiness);
        facts = facts with { HasShortcut = true, Paused = true };
        Assert.Equal(DictationReadiness.Paused, facts.Readiness);
        Assert.Equal(DictationReadiness.Ready, (facts with { Paused = false }).Readiness);
    }

    [Fact]
    public void ADownloadShowsItsProgressBeforeOtherProblems() =>
        Assert.Equal(DictationReadiness.Installing, new DictationFacts { Installing = true, Busy = true }.Readiness);

    [Fact]
    public void AStartingAppReportsNoProblemYet() =>
        Assert.Equal(DictationReadiness.Starting, new DictationFacts { Busy = true }.Readiness);

    [Fact]
    public void ADownloadBesideAWorkingModelChangesNothing() =>
        Assert.Equal(DictationReadiness.Ready, (Working with { Installing = true, Busy = true }).Readiness);
}
