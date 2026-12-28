using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class ApplicationActivationTests
{
    [Theory]
    [InlineData("")]
    [InlineData("\"C:\\Program Files\\TypeWhisper.exe\" ")]
    [InlineData("TypeWhisper.exe ")]
    public void PackagedAndUnpackagedLaunchArgumentsPreserveFileSwitch(string prefix)
    {
        var request = ApplicationActivationRequest.ParseLaunchArguments(
            prefix + "--transcribe-file \"C:\\My audio\\Übung.wav\"", @"C:\Program Files\TypeWhisper.exe");
        Assert.Null(request.Error);
        Assert.Equal("--files", request.Route);
        Assert.Equal(@"C:\My audio\Übung.wav", Assert.Single(request.Files));
    }

    [Fact]
    public void ArgumentOnlyLaunchDoesNotDropNavigationOrUnknownFirstToken()
    {
        Assert.Equal("--settings", ApplicationActivationRequest.ParseLaunchArguments("--settings", @"C:\TypeWhisper.exe").Route);
        Assert.NotNull(ApplicationActivationRequest.ParseLaunchArguments("unexpected --settings", @"C:\TypeWhisper.exe").Error);
        Assert.NotNull(ApplicationActivationRequest.ParseLaunchArguments("other.exe --settings", @"C:\TypeWhisper.exe").Error);
        Assert.False(ApplicationActivationRequest.ParseLaunchArguments("", @"C:\TypeWhisper.exe", true).ShowWindow);
    }

    [Fact]
    public void HistoryRouteShowsTheHistory()
    {
        var request = ApplicationActivationRequest.Parse(["--history"], startup: true);
        Assert.Null(request.Error);
        Assert.Equal("--history", request.Route);
        Assert.Null(request.SettingsCategory);
        Assert.True(request.ShowWindow);
        Assert.True(request.OnlyNavigates);
        Assert.Null(request.HistoryRecordId);
        Assert.NotNull(ApplicationActivationRequest.Parse(["--history", "--statistics"]).Error);
    }

    [Fact]
    public void HistoryRouteCanOpenOneEntry()
    {
        var request = ApplicationActivationRequest.Parse(["--history", "b7838317-e9bc-4ff3-8c1a-ebe3b7b93105"]);
        Assert.Null(request.Error);
        Assert.Equal("--history", request.Route);
        Assert.Equal("b7838317-e9bc-4ff3-8c1a-ebe3b7b93105", request.HistoryRecordId);
        var restored = "backup:" + new string('a', 64);
        Assert.Equal(restored, ApplicationActivationRequest.Parse(["--history", restored]).HistoryRecordId);
        Assert.NotNull(ApplicationActivationRequest.Parse(["--history", @"..\entry"]).Error);
        Assert.NotNull(ApplicationActivationRequest.Parse(["--history", "one", "two"]).Error);
    }

    [Theory]
    [InlineData("advanced", "Advanced")]
    [InlineData("models", "Models")]
    [InlineData("History", "Privacy")]
    [InlineData("recovery", "Files & recovery")]
    [InlineData("start", "Start")]
    [InlineData("more", "More")]
    [InlineData("memory", "Memory")]
    [InlineData("plugin:com.typewhisper.sherpa-onnx", "plugin:com.typewhisper.sherpa-onnx")]
    public void PageOpensTheNamedSettingsPage(string page, string category)
    {
        var request = ApplicationActivationRequest.Parse(["--settings", "--page", page], startup: true);
        Assert.Null(request.Error);
        Assert.Equal("--settings", request.Route);
        Assert.Equal(category, request.SettingsCategory);
        Assert.True(request.ShowWindow);
    }

    [Theory]
    [InlineData("advanced/ManagedPolicy", "Advanced", "ManagedPolicy")]
    [InlineData("dictation/Language", "Dictation", "Language")]
    [InlineData("about", "Account & about", null)]
    public void PageRowKeyScrollsToTheRow(string page, string category, string? key)
    {
        var request = ApplicationActivationRequest.Parse(["--page", page]);
        Assert.Null(request.Error);
        Assert.Equal(category, request.SettingsCategory);
        Assert.Equal(key, request.SettingsRowKey);
    }

    [Theory]
    [InlineData("--page")]
    [InlineData("--page", "--settings")]
    [InlineData("--page", "unknown")]
    [InlineData("--page", "unknown/Row")]
    [InlineData("--page", "advanced/")]
    [InlineData("--page", "advanced/../Row")]
    [InlineData("--page", "advanced/Row/More")]
    [InlineData("--page", "plugin:")]
    [InlineData("--page", "plugin:../other")]
    [InlineData("--page", "advanced", "--page", "about")]
    [InlineData("--dictionary", "--page", "advanced")]
    [InlineData("--page", "advanced", "--dictionary")]
    public void PageRejectsMissingUnknownOrConflictingDestinations(params string[] arguments)
    {
        var request = ApplicationActivationRequest.Parse(arguments);
        Assert.NotNull(request.Error);
        Assert.Null(request.SettingsCategory);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void FailedRequestIsConsumedAndLaterRequestsContinueEvenIfReportingFails(bool reportingFails, bool beforeStartup)
    {
        var inbox = new ActivationInbox();
        inbox.Add(ApplicationActivationRequest.Parse(["--settings"]));
        inbox.Add(ApplicationActivationRequest.Parse(["--files"]));
        var routes = new List<string?>();
        var reported = 0;
        Action<ApplicationActivationRequest> handle = request =>
        {
            routes.Add(request.Route);
            if (request.Route == "--settings") throw new InvalidOperationException("View failed");
        };
        Action<Exception> report = error =>
        {
            reported++; Assert.Equal("View failed", error.Message);
            if (reportingFails) throw new InvalidOperationException("Error view failed");
        };
        if (beforeStartup) inbox.DispatchNavigation(handle, report);
        else inbox.Dispatch(handle, report);
        Assert.Equal(new[] { "--settings", "--files" }, routes);
        Assert.Equal(1, reported);
        Assert.Empty(inbox.Drain());
    }

    [Fact]
    public void NavigationBeforeStartupStopsAtTheFirstRequestThatNeedsTheSession()
    {
        var inbox = new ActivationInbox();
        inbox.Add(ApplicationActivationRequest.Parse(["--settings", "--page", "shortcuts"]));
        inbox.Add(ApplicationActivationRequest.Parse(["--history"]));
        inbox.Add(ApplicationActivationRequest.Parse(["--transcribe-file", @"C:\audio.wav"]));
        inbox.Add(ApplicationActivationRequest.Parse(["--dictionary"]));
        var routes = new List<string?>();
        inbox.DispatchNavigation(request => routes.Add(request.Route), _ => { });
        Assert.Equal(new[] { "--settings", "--history" }, routes);
        // Still waiting: the file request, and the page queued behind it keeps its place.
        inbox.DispatchNavigation(request => routes.Add(request.Route), _ => { });
        Assert.Equal(2, routes.Count);
        inbox.Dispatch(request => routes.Add(request.Route), _ => { });
        Assert.Equal(new[] { "--settings", "--history", "--files", "--dictionary" }, routes);
    }

    [Fact]
    public void FilesSharesAccountCallbacksAndErrorsWaitForStartup()
    {
        var share = ApplicationActivationRequest.Parse(["--files"]) with { AwaitsSharedFiles = true };
        Assert.False(share.OnlyNavigates);
        Assert.Equal(StartupPresentation.RequestedDestination, StartupPresentationPolicy.Resolve(share, setupCompleted: true));
        Assert.True(ApplicationActivationRequest.Parse(["--files"]).OnlyNavigates);
        ApplicationActivationRequest[] waiting =
        [
            ApplicationActivationRequest.Parse(["--transcribe-file", @"C:\audio.wav"]), share,
            new(null, [], null, true) { AccountCallback = new Uri("typewhisper://callback") },
            ApplicationActivationRequest.Parse(["--unknown"])
        ];
        foreach (var request in waiting)
        {
            var inbox = new ActivationInbox();
            inbox.Add(request);
            var handled = new List<ApplicationActivationRequest>();
            inbox.DispatchNavigation(handled.Add, _ => { });
            Assert.Empty(handled);
            inbox.Dispatch(handled.Add, _ => { });
            Assert.Same(request, Assert.Single(handled));
        }
    }

    [Fact]
    public void OverflowWhileWaitingIsReportedOnceStartupHasFinished()
    {
        var inbox = new ActivationInbox();
        inbox.Add(ApplicationActivationRequest.Parse(["--transcribe-file", @"C:\audio.wav"]));
        for (var i = 0; i < 8; i++) inbox.Add(ApplicationActivationRequest.Parse(["--settings"]));
        var handled = new List<ApplicationActivationRequest>();
        inbox.DispatchNavigation(handled.Add, _ => { });
        Assert.Empty(handled);
        inbox.Dispatch(handled.Add, _ => { });
        Assert.Equal(9, handled.Count);
        Assert.Equal("--files", handled[0].Route);
        Assert.NotNull(handled[^1].Error);
    }
    [Fact]
    public void RedirectAndInitialArgumentsProduceTheSameFileRequest()
    {
        var initial = ApplicationActivationRequest.Parse(["--transcribe-file", @"C:\My audio\Übung.wav", @"\\server\share\two.wav"]);
        var redirected = ApplicationActivationRequest.ParseCommandLine("\"C:\\Program Files\\TypeWhisper.exe\" --transcribe-file \"C:\\My audio\\Übung.wav\" \\\\server\\share\\two.wav");
        Assert.Null(initial.Error); Assert.Null(redirected.Error);
        Assert.Equal(initial.Route, redirected.Route);
        Assert.Equal(initial.Files, redirected.Files);
        Assert.True(redirected.ShowWindow);
    }

    [Fact]
    public void WindowsTrailingBackslashBeforeClosingQuoteIsPreserved()
    {
        var request = ApplicationActivationRequest.ParseCommandLine("app.exe --transcribe-file \"C:\\audio\\\\\"");
        Assert.Equal(@"C:\audio\", Assert.Single(request.Files));
    }

    [Theory]
    [InlineData("app.exe --transcribe-file")]
    [InlineData("app.exe --transcribe-file relative.wav")]
    [InlineData("app.exe --transcribe-file C:relative.wav")]
    [InlineData("app.exe --unknown")]
    [InlineData("app.exe --settings --files")]
    public void InvalidActivationsHaveVisibleErrorsAndNoPartialFiles(string command)
    {
        var request = ApplicationActivationRequest.ParseCommandLine(command);
        Assert.NotNull(request.Error); Assert.True(request.ShowWindow); Assert.Empty(request.Files);
    }

    [Fact]
    public void NavigationOverridesMinimizedAndStartupIsOtherwiseSilent()
    {
        Assert.False(ApplicationActivationRequest.Parse([], true).ShowWindow);
        Assert.False(ApplicationActivationRequest.Parse(["--minimized"]).ShowWindow);
        var explicitRequest = ApplicationActivationRequest.ParseCommandLine("app.exe --minimized --settings", true);
        Assert.True(explicitRequest.ShowWindow); Assert.Equal("--settings", explicitRequest.Route);
    }

    [Fact]
    public void LegacyVelopackStartupShortcutStartsMinimized()
    {
        var request = ApplicationActivationRequest.ParseCommandLine("\"C:\\TypeWhisper\\current\\TypeWhisper.exe\"  -a \"--minimized\"");
        Assert.Null(request.Error); Assert.False(request.ShowWindow); Assert.Null(request.Route);
    }

    [Fact]
    public void FileAndPendingRequestLimitsRejectExcessWithoutTruncatingSilently()
    {
        var files = Enumerable.Range(0, 21).Select(i => $@"C:\audio\{i}.wav");
        Assert.NotNull(ApplicationActivationRequest.Parse(new[] { "--transcribe-file" }.Concat(files)).Error);
        var inbox = new ActivationInbox();
        for (var i = 0; i < 10; i++) inbox.Add(ApplicationActivationRequest.Parse(["--files"]));
        var drained = inbox.Drain();
        Assert.Equal(9, drained.Count); Assert.NotNull(drained[^1].Error);
        Assert.Empty(inbox.Drain());
        inbox.Close(); inbox.Add(ApplicationActivationRequest.Parse(["--files"]));
        Assert.Empty(inbox.Drain());
    }

    [Fact]
    public void AddingAFileLeavesTheExistingQueueIdleWithoutAResult()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".wav");
        File.WriteAllBytes(path, [1, 2, 3]);
        try
        {
            var queue = new FileTranscriptionQueue();
            Assert.Null(queue.Add(path));
            Assert.False(queue.Running);
            Assert.Equal(FileTranscriptionStatus.Queued, Assert.Single(queue.Jobs).Status);
            Assert.Null(queue.Jobs[0].Result);
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        }
        finally { File.Delete(path); }
    }
}
