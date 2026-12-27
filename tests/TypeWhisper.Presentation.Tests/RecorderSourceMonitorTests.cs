using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class RecorderSourceMonitorTests
{
    private static TimeSpan At(double seconds) => TimeSpan.FromSeconds(seconds);
    private static RecorderSourceMonitor Source(bool wanted = true, bool started = true, string? device = null)
    {
        var source = new RecorderSourceMonitor();
        source.Begin(wanted, started, device);
        return source;
    }

    [Fact]
    public void ALostSourceIsTriedAtOnceAndThenEverySecondAndLaterLessOften()
    {
        var source = Source(device: "Headphones");
        source.Lost(At(10));
        Assert.True(source.Missing);
        var tries = new List<double>();
        for (var second = 10.0; second <= 46; second++)
            if (source.RetryDue(At(second))) { tries.Add(second); source.RetryFailed(At(second)); }
        Assert.Equal([.. Enumerable.Range(10, 31).Select(second => (double)second), 42, 44, 46], tries);
        source.Resumed("Headphones");
        Assert.False(source.Missing);
        Assert.False(source.RetryDue(At(60)));
        Assert.Null(source.MovedTo);
    }

    [Fact]
    public void ASourceThatCouldNotStartIsTriedAgainAndSaysNothingAboutMovingWhenItJoins()
    {
        var source = Source(started: false);
        Assert.True(source.Missing);
        Assert.False(source.RetryDue(At(0.5)));
        Assert.True(source.RetryDue(At(1)));
        source.Resumed("Desk microphone");
        Assert.Null(source.MovedTo);
        Assert.Null(RecorderSourceMonitor.DescribeMoved(source, Source(wanted: false)));
    }

    [Fact]
    public void ASourceTheRecordingDoesNotUseIsNeverMissing()
    {
        var source = Source(wanted: false, started: false);
        source.Lost(At(1));
        Assert.False(source.Missing);
        Assert.Null(RecorderSourceMonitor.DescribeMissing(source, Source()));
    }

    [Fact]
    public void TheNoticeSaysWhatIsStillRecorded()
    {
        var missing = Source(started: false);
        Assert.Contains("Computer sound is still recorded", RecorderSourceMonitor.DescribeMissing(missing, Source()));
        Assert.Contains("microphone is still recorded", RecorderSourceMonitor.DescribeMissing(Source(), missing));
        Assert.Contains("as soon as it is back", RecorderSourceMonitor.DescribeMissing(missing, Source(wanted: false)));
        Assert.Contains("as soon as they are back", RecorderSourceMonitor.DescribeMissing(missing, Source(started: false)));
        missing.End();
        Assert.Null(RecorderSourceMonitor.DescribeMissing(missing, Source()));
    }

    [Fact]
    public void AMoveToAnotherDeviceIsNamed()
    {
        var system = Source(device: "Headphones");
        system.Lost(At(5));
        system.Resumed("Speakers");
        Assert.Equal("Computer sound now comes from Speakers.", RecorderSourceMonitor.DescribeMoved(Source(device: "Desk microphone"), system));
    }

    [Fact]
    public void ADeviceInPlaceOfTheChosenOneIsNamedUntilThatIsBack()
    {
        var microphone = new RecorderSourceMonitor();
        microphone.Begin(wanted: true, started: true, "Webcam", insteadOf: "Headset");
        Assert.Equal("“Headset” is not connected. Webcam is used until it is back.", RecorderSourceMonitor.DescribeMoved(microphone, Source(wanted: false)));
        microphone.Resumed("Headset");
        Assert.Equal("The microphone is now Headset.", RecorderSourceMonitor.DescribeMoved(microphone, Source(wanted: false)));
        microphone.Lost(At(5));
        Assert.Null(RecorderSourceMonitor.DescribeMoved(microphone, Source(wanted: false)));
        // An output chosen by an earlier version has no name.
        microphone.Resumed("Webcam", insteadOf: "");
        Assert.Equal("The chosen device is not connected. Webcam is used until it is back.", RecorderSourceMonitor.DescribeMoved(microphone, Source(wanted: false)));
    }

    [Fact]
    public void ADeviceTheUserChoseIsNoNews()
    {
        var system = Source(device: "Headphones");
        system.Lost(At(5));
        system.Resumed("Speakers");
        system.Switched("Monitor");
        Assert.Equal("Monitor", system.Device);
        Assert.False(system.Missing);
        Assert.Null(RecorderSourceMonitor.DescribeMoved(Source(wanted: false), system));
        system.Switched("Speakers", insteadOf: "Headphones");
        Assert.Equal("“Headphones” is not connected. Speakers is used until it is back.", RecorderSourceMonitor.DescribeMoved(Source(wanted: false), system));
    }
}
