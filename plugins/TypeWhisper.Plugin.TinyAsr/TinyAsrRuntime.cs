namespace TypeWhisper.Plugin.TinyAsr;

/// <summary>
/// Keeps the helper program and what it has loaded between transcriptions. A program that ended by itself is replaced by the
/// next request. After <see cref="Unload"/> a transcription that still runs keeps its program until it is done.
/// </summary>
internal sealed class TinyAsrRuntime(string executable, Func<TinyAsrAssets> assets, int? threads = null)
{
    // The text is the same with any number. More than four threads hardly help these small models.
    private readonly int _threads = threads ?? Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    private readonly Lock _sync = new();
    private Loaded? _current;

    private sealed class Loaded(TinyAsrHelper helper)
    {
        internal TinyAsrHelper Helper { get; } = helper;
        internal Dictionary<string, Task<ulong>> Models { get; } = [];
        internal Task<ulong>? Detector { get; set; }
        internal int Users { get; set; }
        internal bool Retired { get; set; }
        internal TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>The process that runs now, for tests and measurements.</summary>
    internal int? ProcessId { get { lock (_sync) return _current is { Helper.IsRunning: true } current ? current.Helper.ProcessId : null; } }

    /// <summary>A running helper program for one transcription.</summary>
    internal sealed class Lease : IDisposable
    {
        private readonly TinyAsrRuntime _owner;
        private readonly Loaded _loaded;
        private int _disposed;

        internal Lease(TinyAsrRuntime owner)
        {
            _owner = owner;
            _loaded = owner.Enter();
        }

        internal TinyAsrHelper Helper => _loaded.Helper;

        internal Task<ulong> ModelAsync(TinyAsrPack pack, CancellationToken ct)
        {
            Task<ulong> load;
            lock (_owner._sync)
            {
                if (!_loaded.Models.TryGetValue(pack.Id, out load!) || load.IsFaulted) _loaded.Models[pack.Id] = load = LoadAsync();
            }
            return load.WaitAsync(ct);

            async Task<ulong> LoadAsync()
            {
                var files = _owner.Assets;
                return (await Helper.LoadModelAsync(files.PathOf(pack.File), files.VoiceActivityPath, _owner._threads).ConfigureAwait(false)).Handle;
            }
        }

        internal Task<ulong> DetectorAsync(CancellationToken ct)
        {
            Task<ulong> load;
            lock (_owner._sync)
            {
                if (_loaded.Detector is null or { IsFaulted: true })
                    _loaded.Detector = Helper.LoadDetectorAsync(_owner.Assets.LanguageDetectorPath, _owner.Assets.VoiceActivityPath, _owner._threads);
                load = _loaded.Detector;
            }
            return load.WaitAsync(ct);
        }

        public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.Leave(_loaded); }
    }

    private TinyAsrAssets Assets => assets();

    internal Lease Use() => new(this);

    private Loaded Enter()
    {
        lock (_sync)
        {
            if (_current is { Helper.IsRunning: false } stopped) Retire(stopped);
            _current ??= new(new TinyAsrHelper(executable));
            _current.Users++;
            return _current;
        }
    }

    private void Leave(Loaded loaded)
    {
        lock (_sync)
        {
            loaded.Users--;
            if (loaded is { Retired: true, Users: 0 }) End(loaded);
        }
    }

    /// <summary>Ends the program once nothing uses it. The task ends with the process.</summary>
    internal Task Unload()
    {
        lock (_sync)
        {
            if (_current is not { } current) return Task.CompletedTask;
            Retire(current);
            return current.Ended.Task;
        }
    }

    private void Retire(Loaded loaded)
    {
        loaded.Retired = true;
        if (ReferenceEquals(_current, loaded)) _current = null;
        if (loaded.Users == 0) End(loaded);
    }

    private static void End(Loaded loaded) => _ = Task.Run(async () =>
    {
        try { await loaded.Helper.DisposeAsync().ConfigureAwait(false); }
        finally { loaded.Ended.TrySetResult(); }
    });

    /// <summary>Runs the work once more when the program stopped during it.</summary>
    internal async Task<T> WithRestartAsync<T>(Func<Lease, Task<T>> work, CancellationToken ct)
    {
        try { using var lease = Use(); return await work(lease).ConfigureAwait(false); }
        catch (TinyAsrStoppedException) when (!ct.IsCancellationRequested) { }
        using var again = Use();
        return await work(again).ConfigureAwait(false);
    }
}
