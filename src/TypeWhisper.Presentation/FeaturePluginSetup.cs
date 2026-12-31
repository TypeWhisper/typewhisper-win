namespace TypeWhisper.Presentation;

/// <summary>What a feature still needs before it can run, in the order it is done.</summary>
public enum FeaturePluginNeed
{
    /// <summary>Its plugin is not installed.</summary>
    Plugin,
    /// <summary>Its plugin is installed and turned off.</summary>
    TurnedOn,
    /// <summary>Its plugin runs and the model is missing.</summary>
    Model,
    /// <summary>Everything is there.</summary>
    Nothing
}

/// <summary>Where a <see cref="FeaturePluginSetup"/> stands.</summary>
public enum FeaturePluginStage
{
    /// <summary>Nothing was asked for yet, or its failure was dismissed.</summary>
    Idle,
    /// <summary>The plugin is downloaded and installed.</summary>
    Installing,
    /// <summary>The plugin starts.</summary>
    TurningOn,
    /// <summary>The model is downloaded.</summary>
    Downloading,
    /// <summary>The feature can run.</summary>
    Ready,
    /// <summary>A step did not work.</summary>
    Failed,
    /// <summary>Somebody stopped it.</summary>
    Canceled
}

/// <summary>What the page shows of a setup.</summary>
/// <param name="Stage">Where it stands.</param>
/// <param name="Progress">The completed part of this stage from 0 to 1, or null when nobody knows it.</param>
/// <param name="Error">Why it failed, in words for the user.</param>
public sealed record FeaturePluginState(FeaturePluginStage Stage, double? Progress = null, string? Error = null)
{
    /// <summary>Whether something is being set up.</summary>
    public bool IsRunning => Stage is FeaturePluginStage.Installing or FeaturePluginStage.TurningOn or FeaturePluginStage.Downloading;
}

/// <summary>The steps of a <see cref="FeaturePluginSetup"/>. Each returns why it did not work, in words for the user, or null.</summary>
/// <param name="Need">What is missing now.</param>
/// <param name="Install">Installs the plugin.</param>
/// <param name="TurnOn">Turns the plugin on.</param>
/// <param name="Download">Downloads the model.</param>
/// <param name="Describe">Puts an unexpected exception of a step into words for the user.</param>
public sealed record FeaturePluginSteps(
    Func<FeaturePluginNeed> Need,
    Func<IProgress<double>, CancellationToken, Task<string?>> Install,
    Func<CancellationToken, Task<string?>> TurnOn,
    Func<IProgress<double>, CancellationToken, Task<string?>> Download,
    Func<Exception, string> Describe);

/// <summary>
/// Gets a feature that needs a plugin ready in one go: installs the plugin, turns it on and downloads its model, only
/// what is missing of it. It belongs to no page, so it goes on when the user leaves. Members can be used from any thread.
/// </summary>
public sealed class FeaturePluginSetup(FeaturePluginSteps steps)
{
    private readonly Lock _sync = new();
    private FeaturePluginState _state = new(FeaturePluginStage.Idle);
    private CancellationTokenSource? _cancellation;
    private Task<bool> _run = Task.FromResult(false);
    private Action? _pluginReady;
    private bool _closed;

    /// <summary>Raised on any thread after <see cref="State"/> changed.</summary>
    public event Action? Changed;

    /// <summary>Where it stands.</summary>
    public FeaturePluginState State { get { lock (_sync) return _state; } }

    /// <summary>What is missing now.</summary>
    public FeaturePluginNeed Need => steps.Need();

    /// <summary>Sets up what is missing, or joins the setup that runs. Returns whether the feature can run now.</summary>
    /// <param name="pluginReady">Called once as soon as the plugin runs, before its model is downloaded.</param>
    public Task<bool> RunAsync(Action? pluginReady = null)
    {
        TaskCompletionSource<bool> completion;
        CancellationTokenSource cancellation;
        lock (_sync)
        {
            if (_closed) return Task.FromResult(false);
            _pluginReady += pluginReady;
            if (!_run.IsCompleted) return _run;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _run = completion.Task;
            cancellation = _cancellation = new();
        }
        _ = CompleteAsync();
        return completion.Task;

        async Task CompleteAsync()
        {
            var end = await RunStepsAsync(cancellation.Token).ConfigureAwait(false);
            lock (_sync)
            {
                _cancellation = null;
                _pluginReady = null;
                _state = end;
                // Together with the state, so nobody joins a setup that has ended, and before the announcement, so
                // whoever hears it can start again.
                completion.SetResult(end.Stage == FeaturePluginStage.Ready);
            }
            cancellation.Dispose();
            Announce();
        }
    }

    /// <summary>Stops the setup. What is downloaded stays for the next time.</summary>
    public void Cancel()
    {
        lock (_sync) _cancellation?.Cancel();
    }

    /// <summary>Forgets a failure that the user has seen.</summary>
    public void Dismiss()
    {
        lock (_sync)
        {
            if (_state.Stage is not (FeaturePluginStage.Failed or FeaturePluginStage.Canceled)) return;
            _state = new(FeaturePluginStage.Idle);
        }
        Announce();
    }

    /// <summary>Stops the setup for good and waits for it.</summary>
    public Task ShutdownAsync()
    {
        lock (_sync) { _closed = true; _cancellation?.Cancel(); return _run; }
    }

    private async Task<FeaturePluginState> RunStepsAsync(CancellationToken token)
    {
        try
        {
            FeaturePluginNeed? before = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var need = steps.Need();
                if (need is FeaturePluginNeed.Model or FeaturePluginNeed.Nothing) PluginReady();
                if (need == FeaturePluginNeed.Nothing) return new(FeaturePluginStage.Ready);
                // A step that says it worked and changed nothing would run forever.
                if (need == before) throw new InvalidOperationException("The setup step had no effect: " + need);
                before = need;
                var stage = need switch { FeaturePluginNeed.Plugin => FeaturePluginStage.Installing, FeaturePluginNeed.TurnedOn => FeaturePluginStage.TurningOn, _ => FeaturePluginStage.Downloading };
                Move(new(stage));
                var error = await (need switch
                {
                    FeaturePluginNeed.Plugin => steps.Install(new Percent(this, stage), token),
                    FeaturePluginNeed.TurnedOn => steps.TurnOn(token),
                    _ => steps.Download(new Percent(this, stage), token)
                }).ConfigureAwait(false);
                // A step that was stopped can return a text for that.
                token.ThrowIfCancellationRequested();
                if (error is not null) return new(FeaturePluginStage.Failed, Error: error);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new(FeaturePluginStage.Canceled); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new(FeaturePluginStage.Failed, Error: steps.Describe(ex)); }
    }

    private void PluginReady()
    {
        Action? ready;
        lock (_sync) { ready = _pluginReady; _pluginReady = null; }
        ready?.Invoke();
    }

    private void Move(FeaturePluginState state)
    {
        lock (_sync) _state = state;
        Announce();
    }

    private void Announce()
    {
        foreach (var listener in Changed?.GetInvocationList() ?? [])
            try { ((Action)listener)(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Trace.WriteLine("Setup listener failed: " + ex.GetType().Name); }
    }

    // Downloads report every block they read. Only a whole percent is worth a look at the page.
    private sealed class Percent(FeaturePluginSetup owner, FeaturePluginStage stage) : IProgress<double>
    {
        private int _last = -1;

        public void Report(double value)
        {
            if (!double.IsFinite(value)) return;
            var percent = (int)(Math.Clamp(value, 0, 1) * 100);
            if (Interlocked.Exchange(ref _last, percent) == percent) return;
            lock (owner._sync)
            {
                if (owner._state.Stage != stage) return;
                owner._state = new(stage, percent / 100.0);
            }
            owner.Announce();
        }
    }
}
