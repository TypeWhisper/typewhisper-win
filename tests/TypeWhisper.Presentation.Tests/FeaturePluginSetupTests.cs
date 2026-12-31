using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class FeaturePluginSetupTests
{
    // A plugin that gets there step by step.
    private sealed class Feature
    {
        public FeaturePluginNeed Need { get; set; } = FeaturePluginNeed.Plugin;
        public List<string> Steps { get; } = [];
        public string? Error { get; set; }
        public Func<IProgress<double>, CancellationToken, Task>? Download { get; set; }
        public Action? Turned { get; set; }
        public FeaturePluginSetup Setup { get; }

        public Feature() => Setup = new(new(
            () => Need,
            (progress, _) => { progress.Report(.5); return Step("install", FeaturePluginNeed.TurnedOn); },
            _ => { Turned?.Invoke(); return Step("on", FeaturePluginNeed.Model); },
            async (progress, ct) => { if (Download is not null) await Download(progress, ct); return await Step("download", FeaturePluginNeed.Nothing); },
            ex => "described " + ex.Message));

        private Task<string?> Step(string name, FeaturePluginNeed next)
        {
            Steps.Add(name);
            if (Error is { } error) return Task.FromResult<string?>(error);
            Need = next;
            return Task.FromResult<string?>(null);
        }
    }

    [Fact]
    public async Task DoesEveryStepInOrderAndSaysWhatItDoes()
    {
        var feature = new Feature { Download = (progress, _) => { progress.Report(.25); progress.Report(.2501); progress.Report(double.NaN); return Task.CompletedTask; } };
        var seen = new List<FeaturePluginState>();
        var setup = feature.Setup;
        setup.Changed += () => seen.Add(setup.State);
        var ready = new List<int>();
        Assert.True(await setup.RunAsync(() => ready.Add(feature.Steps.Count)));
        Assert.Equal(["install", "on", "download"], feature.Steps);
        // The switch goes on as soon as the plugin runs, not only after some hundred megabytes.
        Assert.Equal([2], ready);
        await Until(() => seen.Count == 6);
        Assert.Equal([
            new(FeaturePluginStage.Installing), new(FeaturePluginStage.Installing, .5), new(FeaturePluginStage.TurningOn),
            new(FeaturePluginStage.Downloading), new(FeaturePluginStage.Downloading, .25), new(FeaturePluginStage.Ready)], seen);
    }

    [Theory]
    [InlineData(FeaturePluginNeed.TurnedOn, "on,download")]
    [InlineData(FeaturePluginNeed.Model, "download")]
    [InlineData(FeaturePluginNeed.Nothing, "")]
    public async Task DoesOnlyWhatIsMissing(FeaturePluginNeed need, string steps)
    {
        var feature = new Feature { Need = need };
        var ready = 0;
        Assert.True(await feature.Setup.RunAsync(() => ready++));
        Assert.Equal(steps, string.Join(',', feature.Steps));
        Assert.Equal(1, ready);
    }

    [Fact]
    public async Task ASecondClickJoinsTheFirst()
    {
        var gate = new TaskCompletionSource();
        var feature = new Feature { Need = FeaturePluginNeed.Model, Download = (_, _) => gate.Task };
        var first = feature.Setup.RunAsync();
        var ready = 0;
        var second = feature.Setup.RunAsync(() => ready++);
        Assert.Same(first, second);
        Assert.True(feature.Setup.State.IsRunning);
        gate.SetResult();
        Assert.True(await second);
        Assert.Equal(["download"], feature.Steps);
    }

    [Fact]
    public async Task AFailedStepEndsItAndTheNextAttemptGoesOnFromThere()
    {
        var feature = new Feature { Need = FeaturePluginNeed.TurnedOn, Error = "No." };
        var ready = 0;
        Assert.False(await feature.Setup.RunAsync(() => ready++));
        Assert.Equal(new(FeaturePluginStage.Failed, Error: "No."), feature.Setup.State);
        feature.Setup.Dismiss();
        Assert.Equal(FeaturePluginStage.Idle, feature.Setup.State.Stage);
        feature.Error = null;
        Assert.True(await feature.Setup.RunAsync());
        // Somebody who gave up on the first attempt is not told about the second.
        Assert.Equal(0, ready);
        Assert.Equal(["on", "on", "download"], feature.Steps);
        feature.Setup.Dismiss();
        Assert.Equal(FeaturePluginStage.Ready, feature.Setup.State.Stage);
    }

    [Fact]
    public async Task AnExceptionOfAStepIsDescribed()
    {
        var feature = new Feature { Need = FeaturePluginNeed.Model, Download = (_, _) => throw new IOException("disk") };
        Assert.False(await feature.Setup.RunAsync());
        Assert.Equal(new(FeaturePluginStage.Failed, Error: "described disk"), feature.Setup.State);
        // A cancellation that nobody asked for is a failure as well.
        feature.Download = (_, _) => throw new OperationCanceledException("timeout");
        Assert.False(await feature.Setup.RunAsync());
        Assert.Equal(FeaturePluginStage.Failed, feature.Setup.State.Stage);
    }

    [Fact]
    public async Task AStepWithoutEffectDoesNotRunForever()
    {
        var setup = new FeaturePluginSetup(new(() => FeaturePluginNeed.TurnedOn, (_, _) => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult<string?>(null), _ => "described"));
        Assert.False(await setup.RunAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(new(FeaturePluginStage.Failed, Error: "described"), setup.State);
    }

    [Fact]
    public async Task CancelStopsItAndItCanBeStartedAgain()
    {
        var feature = new Feature { Need = FeaturePluginNeed.Model, Download = (_, ct) => Task.Delay(Timeout.Infinite, ct) };
        var run = feature.Setup.RunAsync();
        feature.Setup.Cancel();
        Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(FeaturePluginStage.Canceled, feature.Setup.State.Stage);
        feature.Download = null;
        Assert.True(await feature.Setup.RunAsync());
    }

    [Fact]
    public async Task ShutdownStopsItForGood()
    {
        var feature = new Feature { Need = FeaturePluginNeed.Model, Download = (_, ct) => Task.Delay(Timeout.Infinite, ct) };
        var run = feature.Setup.RunAsync();
        await feature.Setup.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(run.IsCompleted);
        feature.Download = null;
        Assert.False(await feature.Setup.RunAsync());
        Assert.Empty(feature.Steps);
    }

    [Fact]
    public async Task AListenerThatThrowsDoesNotEndIt()
    {
        var feature = new Feature();
        feature.Setup.Changed += () => throw new InvalidOperationException();
        Assert.True(await feature.Setup.RunAsync());
    }

    private static async Task Until(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
