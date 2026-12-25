using Xunit;

namespace TypeWhisper.Presentation.Tests;

public class StartupPresentationTests
{
    [Theory]
    [InlineData(false, false, StartupPresentation.SmallWindow)]
    [InlineData(true, false, StartupPresentation.Tray)]
    [InlineData(false, true, StartupPresentation.Tray)]
    [InlineData(true, true, StartupPresentation.Tray)]
    public void OnlyAStartByHandOpensTheSmallWindow(bool autostart, bool afterUpdate, StartupPresentation expected)
    {
        var request = ApplicationActivationRequest.Parse([], autostart);
        Assert.Equal(expected, StartupPresentationPolicy.Resolve(request, true, afterUpdate));
        Assert.Equal(StartupPresentation.Setup, StartupPresentationPolicy.Resolve(request, false, afterUpdate));
    }

    [Fact]
    public void TheCommandOfTheRunKeyStartsQuietly()
    {
        var command = ApplicationActivationRequest.ParseCommandLine("\"C:\\TypeWhisper\\current\\TypeWhisper.exe\" --minimized");
        Assert.Equal(StartupPresentation.Tray, StartupPresentationPolicy.Resolve(command, true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MinimizedLaunchStillResumesUnfinishedSetup(bool completed)
    {
        Assert.Equal(completed ? StartupPresentation.Tray : StartupPresentation.Setup,
            StartupPresentationPolicy.Resolve(ApplicationActivationRequest.Parse(["--minimized"]), completed));
    }

    [Theory]
    [InlineData("--setup")]
    [InlineData("--settings")]
    [InlineData("--files")]
    [InlineData("--history")]
    [InlineData("--unknown")]
    public void ExplicitRoutesAndErrorsAreNotHidden(string argument)
    {
        foreach (var completed in new[] { true, false })
            foreach (var afterUpdate in new[] { true, false })
                Assert.Equal(StartupPresentation.RequestedDestination,
                    StartupPresentationPolicy.Resolve(ApplicationActivationRequest.Parse([argument]), completed, afterUpdate));
    }

    [Fact]
    public void FileAndAccountActivationsArePreserved()
    {
        var file = ApplicationActivationRequest.Parse(["--transcribe-file", @"C:\audio.wav"]);
        var callback = new ApplicationActivationRequest(null, [], null, true) { AccountCallback = new Uri("typewhisper://callback") };
        Assert.Equal(StartupPresentation.RequestedDestination, StartupPresentationPolicy.Resolve(file, true));
        Assert.Equal(StartupPresentation.RequestedDestination, StartupPresentationPolicy.Resolve(callback, true));
    }

    [Fact]
    public void InitialLaunchPolicyDoesNotSuppressSubsequentOpenRequests()
    {
        var request = ApplicationActivationRequest.Parse([]);
        Assert.Equal(StartupPresentation.Tray, StartupPresentationPolicy.Resolve(request, true, afterUpdate: true));
        Assert.True(request.ShowWindow);
    }
}
