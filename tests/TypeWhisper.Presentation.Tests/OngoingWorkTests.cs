using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class OngoingWorkTests
{
    private sealed class Clock : TimeProvider
    {
        private long _now = 1;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => _now;
        internal void Pass(double seconds) => _now += (long)(seconds * 1000);
    }

    private readonly Clock _clock = new();
    private readonly OngoingWork _work;

    public OngoingWorkTests() => _work = new(_clock);

    private OngoingWork.Operation Begin(string name, Func<bool>? retry = null, Action? stop = null, string page = "Models") =>
        _work.Begin(new(OngoingWorkKind.Download, name, name, [page, "plugin:x"]) { Retry = retry, Stop = stop });

    private OngoingWorkView Read(string? page = "Start", bool hidden = false) => _work.Read(page, hidden);
    private string[] Shown(string? page = "Start", bool hidden = false) => [.. Read(page, hidden).Items.Select(item => item.Text)];

    [Fact]
    public void AppearsAfterFiveSeconds()
    {
        Begin("a");
        _clock.Pass(4);
        var early = Read();
        Assert.Empty(early.Items);
        Assert.Equal(TimeSpan.FromSeconds(1), early.Next);
        _clock.Pass(1);
        Assert.Equal(["a"], Shown());
        Assert.Null(Read().Next);
    }

    [Theory]
    [InlineData("Models")]
    [InlineData("plugin:x")]
    public void TheOwnPageShowsItWithoutABar(string page)
    {
        var a = Begin("a");
        _clock.Pass(9);
        Assert.Empty(Shown(page));
        Assert.Equal(["a"], Shown());
        Assert.Empty(Shown(page));
        // How it ended was seen there.
        a.Fail("failed");
        Assert.Empty(Shown(page));
        Assert.Empty(Shown());
        Assert.True(_work.IsEmpty);
    }

    [Fact]
    public void WhatIsSoonOverIsNeverMentioned()
    {
        var a = Begin("a");
        _clock.Pass(3);
        Read();
        a.Succeed("a is ready");
        Assert.Empty(Shown());
        Assert.True(_work.IsEmpty);
    }

    [Fact]
    public void AFailureIsMentionedEvenWhenItComesEarly()
    {
        var a = Begin("a");
        _clock.Pass(1);
        a.Fail("failed", "why");
        _clock.Pass(1000);
        var item = Assert.Single(Read().Items);
        Assert.Equal(("failed", "why", OngoingWorkState.Failed), (item.Text, item.Detail, item.State));
        _work.Dismiss(item.Id);
        Assert.Empty(Shown());
    }

    [Fact]
    public void SaysForFourSecondsThatItIsReady()
    {
        var a = Begin("a");
        _clock.Pass(5);
        Read();
        a.Succeed("a is ready");
        var ready = Read();
        Assert.Equal("a is ready", Assert.Single(ready.Items).Text);
        Assert.Equal(TimeSpan.FromSeconds(4), ready.Next);
        _clock.Pass(3.9);
        Assert.Single(Shown());
        _clock.Pass(0.1);
        Assert.Empty(Shown());
        Assert.True(_work.IsEmpty);
    }

    [Fact]
    public void HidesDuringARecordingAndSaysAfterwardsHowItEnded()
    {
        var a = Begin("a"); var b = Begin("b");
        _clock.Pass(5);
        Read();
        _work.Expand(Read().Items);
        Assert.Empty(Shown(hidden: true));
        a.Succeed("a is ready"); b.Fail("b failed");
        _clock.Pass(60);
        Assert.Empty(Shown(hidden: true));
        var after = Read();
        Assert.False(after.Expanded);
        Assert.Equal(["b failed", "a is ready"], after.Items.Select(item => item.Text));
    }

    [Fact]
    public void WhatEndsWithoutAWordStaysTwoSecondsUnlessItWasStoppedHere()
    {
        var stopped = 0;
        var a = Begin("a", stop: () => stopped++); var b = Begin("b", stop: () => stopped++);
        _clock.Pass(5);
        var items = Read().Items;
        a.End();
        Assert.Equal(["a", "b"], Shown());
        Assert.False(Read().Items[0].CanStop);
        _work.Stop(items[1].Id); _work.Stop(items[1].Id);
        Assert.Equal(1, stopped);
        Assert.True(Read().Items[1].Stopping);
        b.End();
        Assert.Equal(["a"], Shown());
        _clock.Pass(2);
        Assert.Empty(Shown());
    }

    [Fact]
    public void StoppingSomethingThatEndsInTheSameMomentDoesNothing()
    {
        var source = new CancellationTokenSource();
        Begin("a", stop: source.Cancel);
        _clock.Pass(5);
        var item = Read().Items[0];
        source.Dispose();
        _work.Stop(item.Id);
        Assert.True(Read().Items[0].Stopping);
    }

    private OngoingWork.Operation Prepare(string name) => _work.Begin(new(OngoingWorkKind.Preparation, name, "preparing " + name, ["Models"]));

    [Fact]
    public void ModelThatLoadsAfterItsDownloadStaysTheSameBar()
    {
        var download = Begin("a");
        _clock.Pass(5);
        Begin("b");
        _clock.Pass(5);
        var before = Read().Items;
        download.Report(1);
        var load = Prepare("a");
        var after = Read().Items;
        Assert.Equal(["preparing a", "b"], after.Select(item => item.Text));
        Assert.Equal(before.Select(item => item.Id), after.Select(item => item.Id));
        Assert.Null(after[0].Progress);
        // The end of the download comes late and says nothing any more.
        download.Succeed("a is ready");
        Assert.Equal("preparing a", Read().Items[0].Text);
        load.Succeed("a is ready");
        Assert.Equal(OngoingWorkState.Ready, Read().Items[0].State);
    }

    [Fact]
    public void DownloadAndLoadCountTogether()
    {
        Begin("a");
        _clock.Pass(3);
        Prepare("a");
        Assert.Equal(TimeSpan.FromSeconds(2), Read().Next);
        _clock.Pass(2);
        Assert.Equal(["preparing a"], Shown());
    }

    [Fact]
    public void FailuresLieBeforeFinishedBeforeRunningAndTheOldestFirst()
    {
        var a = Begin("a"); Begin("b"); var c = Begin("c"); var d = Begin("d");
        _clock.Pass(5);
        Assert.Equal(["a", "b", "c", "d"], Shown());
        c.Succeed("c ready");
        Assert.Equal(["c ready", "a", "b", "d"], Shown());
        _clock.Pass(2);
        d.Fail("d failed"); a.Succeed("a ready");
        // Behind a failure they still go after four seconds.
        Assert.Equal(["d failed", "a ready", "c ready", "b"], Shown());
        _clock.Pass(2);
        Assert.Equal(["d failed", "a ready", "b"], Shown());
        _clock.Pass(2);
        Assert.Equal(["d failed", "b"], Shown());
    }

    [Fact]
    public void FinishedOnesComeToTheFrontOneAfterTheOther()
    {
        var a = Begin("a"); var b = Begin("b"); Begin("c");
        _clock.Pass(5);
        Read();
        a.Succeed("a ready"); b.Succeed("b ready");
        Assert.Equal("a ready", Shown()[0]);
        _clock.Pass(4);
        Assert.Equal(["b ready", "c"], Shown());
        _clock.Pass(4);
        Assert.Equal(["c"], Shown());
    }

    [Fact]
    public void NothingMovesWhileAllAreShown()
    {
        var a = Begin("a"); var b = Begin("b"); Begin("c");
        _clock.Pass(5);
        _work.Expand(Read().Items);
        Assert.True(Read().Expanded);
        b.Succeed("b ready");
        _clock.Pass(60);
        Assert.Equal(["a", "b ready", "c"], Shown());
        Begin("d"); a.Fail("a failed");
        _clock.Pass(5);
        Assert.Equal(["a failed", "b ready", "c", "d"], Shown());
        Assert.True(_work.Collapse());
        Assert.False(_work.Collapse());
        Assert.Equal(["a failed", "c", "d"], Shown());
    }

    [Fact]
    public void TheLastOneIsAnOrdinaryBarAgain()
    {
        var a = Begin("a"); var b = Begin("b");
        _work.Expand(Read().Items);
        Assert.False(Read().Expanded);
        _clock.Pass(5);
        _work.Expand(Read().Items);
        _clock.Pass(5);
        b.End();
        Assert.Equal((1, false), (Read().Items.Count, Read().Expanded));
        a.Succeed("a ready");
        Assert.Equal(TimeSpan.FromSeconds(4), Read().Next);
    }

    [Fact]
    public void AnotherAttemptTakesThePlaceOfTheFailedOneAtOnce()
    {
        OngoingWork.Operation? again = null;
        var a = Begin("a", () => { again = Begin("a"); return true; }); Begin("b");
        _clock.Pass(5);
        _work.Expand(Read().Items);
        a.Fail("a failed");
        var failed = Read().Items[0];
        Assert.True(failed.CanRetry);
        Assert.True(_work.Retry(failed.Id));
        Assert.Equal(["a", "b"], Shown());
        // The attempt before no longer counts.
        a.Succeed("old");
        again!.Report(0.5);
        Assert.Equal(0.5, Read().Items[0].Progress);
        Assert.False(_work.Retry(failed.Id));
    }

    [Fact]
    public void AFailureStaysWhenAnotherAttemptCannotBegin()
    {
        Begin("a", () => false).Fail("a failed");
        Assert.False(_work.Retry(Read().Items[0].Id));
        Assert.Equal(["a failed"], Shown());
    }

    [Fact]
    public void ReportsOnlyWhatCanBeSeen()
    {
        var changes = 0;
        var a = Begin("a");
        _work.Changed += () => changes++;
        for (var i = 0; i <= 1000; i++) a.Report(i / 1000d);
        Assert.InRange(changes, 100, 102);
        a.Report(double.NaN);
        _clock.Pass(5);
        Assert.Null(Assert.Single(Read().Items).Progress);
        a.Report(7);
        Assert.Equal(1, Read().Items[0].Progress);
        a.Succeed("ready"); changes = 0;
        a.Report(0.2); a.Fail("late"); a.End();
        Assert.Equal(0, changes);
        Assert.Equal("ready", Read().Items[0].Text);
    }

    [Fact]
    public async Task FilesOfOneRunAreOneOperation()
    {
        var queue = new FileTranscriptionQueue();
        foreach (var name in new[] { "a.wav", "b.wav", "c.wav" }) Assert.Null(queue.Add(Path.Combine(Path.GetTempPath(), name)));
        var said = new List<string>();
        var jobs = queue.Jobs.ToArray();
        void Say() => said.Add(OngoingFiles.Running(jobs));
        queue.Changed += Say;
        var work = _work.Begin(new(OngoingWorkKind.Files, "files", OngoingFiles.Running(jobs), ["Files"]));
        _clock.Pass(5);
        Read();
        await queue.RunAsync((path, _, _) => path.EndsWith("b.wav", StringComparison.Ordinal) ? throw new IOException("broken")
            : Task.FromResult(new FileTranscriptionOutput("text", "p", "m", 1, [])));
        queue.Changed -= Say;
        Assert.Equal(["Transcribing 1 of 3", "Transcribing 2 of 3", "Transcribing 3 of 3"], said.Distinct());
        OngoingFiles.Finish(work, jobs);
        var item = Read().Items.Single();
        Assert.Equal((OngoingWorkState.Failed, "1 of 3 files failed", "b.wav: broken"), (item.State, item.Text, item.Detail));

        Assert.Equal("Transcribing a.wav", OngoingFiles.Running([jobs[0]]));
        var single = _work.Begin(new(OngoingWorkKind.Files, "files", "a", ["Files"]));
        OngoingFiles.Finish(single, [jobs[0]]);
        Assert.Equal("a.wav is ready", Read().Items.Single().Text);
        var both = _work.Begin(new(OngoingWorkKind.Files, "files", "a", ["Files"]));
        _clock.Pass(5); Read();
        OngoingFiles.Finish(both, [jobs[0], jobs[2]]);
        Assert.Equal("2 files are ready", Read().Items.Single().Text);

        // Stopping one file does not hide that another one failed.
        Assert.True(queue.Repeat(jobs[2]));
        await queue.RunAsync((_, _, ct) => { queue.Cancel(); throw new OperationCanceledException(ct); });
        Assert.True(jobs[2].RepeatStopped);
        var mixed = _work.Begin(new(OngoingWorkKind.Files, "files", "a", ["Files"]));
        _clock.Pass(5); Read();
        OngoingFiles.Finish(mixed, jobs);
        Assert.Equal("1 of 3 files failed", Read().Items.Single().Text);
        var stopped = _work.Begin(new(OngoingWorkKind.Files, "files", "a", ["Files"]));
        _clock.Pass(5); Read();
        OngoingFiles.Finish(stopped, [jobs[0], jobs[2]]);
        Assert.Empty(Read().Items);
    }

    [Fact]
    public async Task ACanceledDownloadSaysSo()
    {
        var download = new ModelDownloadController();
        await download.RunAsync((_, _) => throw new IOException());
        Assert.False(download.State.Canceled);
        var running = download.RunAsync((_, ct) => Task.Delay(Timeout.Infinite, ct));
        Assert.False(download.State.Canceled);
        await download.CancelAndDrainAsync(); await running;
        Assert.True(download.State.Canceled);
        await download.RunAsync((_, _) => Task.CompletedTask);
        Assert.False(download.State.Canceled);
    }
}
