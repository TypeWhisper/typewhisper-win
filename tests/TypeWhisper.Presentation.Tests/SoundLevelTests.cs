using TypeWhisper.Presentation;
using Xunit;

public sealed class SoundLevelTests
{
    [Fact]
    public void ALoudMomentBetweenTwoLooksIsNotMissedAndSilenceArrives()
    {
        var time = new Clock();
        var level = new SoundLevel(time);
        Assert.Equal(0, level.Take());
        level.Report(0.2f); level.Report(0.7f); level.Report(0.1f);
        Assert.Equal(0.7f, level.Take());
        // Nothing new yet: the last value stays, so the display does not flicker.
        time.Now += 60;
        Assert.Equal(0.7f, level.Take());
        level.Report(0.1f);
        Assert.Equal(0.1f, level.Take());
        // The source went quiet and reports nothing any more.
        time.Now += 250;
        Assert.Equal(0, level.Take());
        level.Report(float.NaN);
        Assert.Equal(0, level.Take());
        level.Report(3);
        Assert.Equal(1, level.Take());
    }

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; } = 1000;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }
}
