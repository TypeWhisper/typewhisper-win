using Microsoft.UI.Dispatching;
using TypeWhisper.Core.Services.Sync;

namespace TypeWhisper.WinUI;

internal static partial class WinUICloudSync
{
    private static PersistedCloudFolderSync? _service;
    private static CloudFolderSyncRunner? _runner;
    private static DispatcherQueue? _dispatcher;
    private static DispatcherQueueTimer? _timer;
    private static bool _closing;
    private static int _heldForReview;
    // Stays until the folder changes again, because nobody can tell from the next pass.
    private static string? _changeNotice;
    internal static bool ChoosingFolder { get; set; }
    internal static bool Busy => _runner is { IsRunning: true } or { IsChangingFolder: true };
    internal static bool CanUse => PremiumView.Access.Current.Commercial;
    internal static CloudFolderSyncPreferences Preferences => _service?.Preferences ?? new();
    internal static string Status { get; private set; } = Loc.T("Choose the same cloud folder on both devices.");
    internal static event Action? Changed;
    internal static event Action? DataChanged;

    // Startup starts automatic sync after its license and account checks; a page opened before them only loads it.
    internal static bool AwaitStartupChecks { get; set; }
    internal static void Open(DispatcherQueue dispatcher)
    {
        if (AwaitStartupChecks) Load(dispatcher);
        else Initialize(dispatcher);
    }

    // When startup fails before it starts sync, a page opened meanwhile starts it once the license check has finished,
    // as a page opened afterwards would.
    internal static void EndStartupWait()
    {
        AwaitStartupChecks = false;
        if (_dispatcher is { } dispatcher) Initialize(dispatcher);
    }

    private static void Load(DispatcherQueue dispatcher)
    {
        if (_dispatcher is not null || _closing) return;
        _dispatcher = dispatcher;
        try
        {
            _service = new(WinUIProfile.Root);
            _runner = new(_service, _history, () => History, () => CanUse, PublishAsync);
            _runner.PassEnded += Show;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Status = Loc.T("Could not load sync preferences: {0}", ex.Message); }
    }

    internal static void Initialize(DispatcherQueue dispatcher)
    {
        Load(dispatcher);
        if (_timer is not null || _closing) return;
        _timer = dispatcher.CreateTimer(); _timer.Interval = TimeSpan.FromSeconds(15);
        _timer.Tick += (_, _) => { if (!ChoosingFolder) _ = SyncAsync(); };
        _timer.Start();
        PremiumView.Access.Changed += AccessChanged;
        // A page opened during startup shows the checked license.
        Changed?.Invoke();
        _ = SyncAsync();
    }
    private static void AccessChanged() { Changed?.Invoke(); }

    // Also while a pass runs: a folder that does not answer must not keep anybody from choosing another one.
    internal static async Task ConfigureAsync(string? folder, bool enabled)
    {
        if (_closing || _runner is { IsChangingFolder: true }) return;
        try
        {
            if (_service is null || _runner is null) throw new InvalidOperationException(Loc.T("Sync storage is unavailable."));
            if (enabled && !CanUse) throw new InvalidOperationException(Loc.T("Cloud folder sync requires a commercial license."));
            var isAnother = _service.IsAnotherFolder(_service.Check(folder, enabled));
            var change = _runner.ChangeFolderAsync(folder, enabled);
            if (!change.IsCompleted)
            {
                Status = isAnother ? Loc.T("Sending your latest changes to the previous folder…") : Loc.T("Synchronizing…");
                Changed?.Invoke();
            }
            var sent = await change;
            if (isAnother)
            {
                _changeNotice = sent ? null : Loc.T("TypeWhisper could not finish syncing with the previous folder. Your latest changes may be missing there. They are kept on this PC.");
                if (!sent) AppDiagnostics.Write("sync.folder.previous-incomplete");
            }
            Status = WithNotice(enabled ? Loc.T("Automatic sync is on. Checking every 15 seconds.") : Loc.T("Sync paused. Local and cloud files are kept."));
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Status = ex.Message; }
        Changed?.Invoke();
        _ = SyncAsync();
    }

    internal static Task SyncAsync()
    {
        if (_closing || _runner is not { CanStart: true } runner) return Task.CompletedTask;
        var pass = runner.SyncAsync();
        if (runner.IsRunning) { Status = WithNotice(Loc.T("Synchronizing…")); Changed?.Invoke(); }
        return pass;
    }

    private static Task PublishAsync(Action action, bool changed)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher!.TryEnqueue(() =>
        {
            try { action(); completion.SetResult(); }
            catch (Exception ex) { completion.SetException(ex); }
            finally { if (changed) DataChanged?.Invoke(); }
        })) completion.SetException(new InvalidOperationException(Loc.T("The app is closing.")));
        return completion.Task;
    }

    private static void Show(CloudFolderSyncPass pass)
    {
        if (pass.Dictionary is { } dictionary)
        {
            // Received entries saved turned off stay listed until the app restarts, not just until the next pass.
            _heldForReview += dictionary.HeldForReview;
            if (dictionary.HeldForReview > 0) AppDiagnostics.Write("sync.lexicon.held-for-review");
        }
        // A folder change says itself what it does.
        if (_runner is { IsChangingFolder: true }) return;
        if (pass.Error is OperationCanceledException) Status = Loc.T("Sync canceled.");
        else if (pass.Error is { } error) Status = Loc.T("Sync could not finish: {0}", error.Message);
        else if (pass.Dictionary is { } result)
        {
            Status = Loc.T("Synced at {0:t} · {1} sent · {2} applied", result.SyncedAt.ToLocalTime(), result.OperationsWritten, result.MutationsApplied);
            if (pass.History is { } history) Status += " · " + Describe(history);
            if (_heldForReview > 0)
                Status += " · " + Loc.T("{0} received entries use a regular expression, line breaks or the clipboard and were turned off. Review them in Dictionary or Snippets and turn them on if you trust them.", _heldForReview);
        }
        Status = WithNotice(Status);
        Changed?.Invoke();
    }

    private static string WithNotice(string status) => _changeNotice is null ? status : status + "\n" + _changeNotice;

    internal static Task ShutdownAsync()
    {
        _closing = true; _timer?.Stop(); PremiumView.Access.Changed -= AccessChanged;
        return _runner?.StopAsync() ?? Task.CompletedTask;
    }
}
