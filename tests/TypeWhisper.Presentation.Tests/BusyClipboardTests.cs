using TypeWhisper.WinUI;
using Xunit;

public class BusyClipboardTests
{
    private static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);

    [Fact]
    public async Task ACopyWaitsForTheOtherApp()
    {
        var attempts = 0;
        Assert.True(await ClipboardRetry.RunAsync(() => ++attempts == 5, () => true, _ => Task.CompletedTask));
        Assert.Equal(5, attempts);
    }

    [Fact]
    public async Task ACopyThatWorksIsNotRepeated()
    {
        var attempts = 0;
        Assert.True(await ClipboardRetry.RunAsync(() => { attempts++; return true; }, () => true, _ => throw new InvalidOperationException("Must not wait")));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task ACopyGivesUpAfterTheLimit()
    {
        var waited = TimeSpan.Zero;
        Assert.False(await ClipboardRetry.RunAsync(() => false, () => true, pause => { waited += pause; return Task.CompletedTask; }));
        Assert.Equal(ClipboardRetry.Limit, waited);
    }

    [Fact]
    public async Task ACopyThatWaitsNeverReplacesSomethingNewer()
    {
        var attempts = 0;
        var newer = false;
        Assert.False(await ClipboardRetry.RunAsync(() => ++attempts > 1, () => !newer, _ => { newer = true; return Task.CompletedTask; }));
        Assert.Equal(1, attempts);
    }

    // Shorter than what counts as a long hold, but right when the target wants to read.
    [Theory]
    [InlineData(30, false)]
    [InlineData(32, true)]
    [InlineData(44, true)]
    [InlineData(60, false)]
    public void AShortLookByAnotherAppCountsOnlyWhenTheTargetIsAboutToRead(double at, bool disturbs)
    {
        var seen = new ClipboardSightings();
        if (at < 31) seen.Look(ClipboardHolder.Other, Ms(at));
        seen.Look(ClipboardHolder.Nobody, Ms(31));
        seen.BeginPaste(Ms(31));
        if (at > 31) seen.Look(ClipboardHolder.Other, Ms(at));
        seen.Look(ClipboardHolder.Nobody, Ms(at + 40));
        Assert.Equal(disturbs, seen.Disturbed);
        Assert.False(seen.TargetRead);
    }

    [Fact]
    public void AnAppThatHasItOpenAtThePasteOrKeepsItLongDisturbs()
    {
        var open = new ClipboardSightings();
        open.Look(ClipboardHolder.Other, Ms(10));
        open.BeginPaste(Ms(11));
        Assert.True(open.Disturbed);

        var late = new ClipboardSightings();
        late.BeginPaste(Ms(20));
        late.Look(ClipboardHolder.Other, Ms(100));
        Assert.False(late.Disturbed);
        late.Look(ClipboardHolder.Other, Ms(121));
        Assert.True(late.Disturbed);
    }

    [Fact]
    public void ThePasteWaitsUntilTheOtherAppHasBeenDoneForAMoment()
    {
        var seen = new ClipboardSightings();
        Assert.True(seen.IsQuiet(Ms(1)));
        seen.Look(ClipboardHolder.Other, Ms(5));
        Assert.False(seen.IsQuiet(Ms(300)));
        seen.Look(ClipboardHolder.Nobody, Ms(6));
        Assert.False(seen.IsQuiet(Ms(7)));
        Assert.True(seen.IsQuiet(Ms(11)));
        Assert.True(seen.Listener);
    }

    [Fact]
    public void AReadByTheTargetCountsOnlyAfterThePaste()
    {
        var seen = new ClipboardSightings();
        seen.Look(ClipboardHolder.Target, Ms(5));
        Assert.True(seen.TargetOpen);
        Assert.True(seen.TargetOpened);
        Assert.False(seen.TargetRead);
        seen.Look(ClipboardHolder.Nobody, Ms(6));
        seen.BeginPaste(Ms(20));
        seen.Look(ClipboardHolder.Target, Ms(24));
        Assert.True(seen.TargetRead);
        Assert.False(seen.TargetOpen);
        Assert.False(seen.Disturbed);
    }
}
