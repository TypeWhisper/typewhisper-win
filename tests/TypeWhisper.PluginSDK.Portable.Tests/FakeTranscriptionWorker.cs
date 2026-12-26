using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Models;

/// <summary>A worker process that only keeps what it was asked for.</summary>
internal sealed class FakeTranscriptionWorker(TranscriptionAccelerationPreference device) : ITranscriptionWorkerConnection
{
    internal List<TranscriptionWorkerMessage> Requests { get; } = [];
    internal TaskCompletionSource Loading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TranscriptionAccelerationBackend Backend = TranscriptionAccelerationBackend.Cpu;
    internal string DisplayText = "Fixture";
    internal TranscriptionWorkerError? LoadError;
    internal string? DamagedModelId;
    internal Task Answer = Task.CompletedTask;
    internal TaskCompletionSource Downloaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal CancellationToken LoadToken;
    /// <summary>How long the process takes to end.</summary>
    internal Task Ending = Task.CompletedTask;
    internal bool DownloadsOnLoad, LoadCanceled, Crashes, InstallsRuntimeOnLoad;
    public TranscriptionAccelerationPreference Acceleration => device;
    public int ProcessId => 1;
    public bool IsAlive { get; private set; } = true;
    public TranscriptionWorkerState? State { get; private set; }

    public async Task<TranscriptionWorkerMessage> SendAsync(TranscriptionWorkerMessage request, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request);
        if (request.Command == TranscriptionWorkerCommands.Load)
        {
            LoadToken = ct;
            Loading.TrySetResult();
            if (DownloadsOnLoad)
                try { await Downloaded.Task.WaitAsync(ct); }
                catch (OperationCanceledException) { LoadCanceled = true; throw; }
            if (LoadError is not null) return new() { Error = LoadError };
            if (request.ModelId is { } id && id == DamagedModelId) return new() { State = State, Error = new("invalid-data", "Damaged") };
            if (InstallsRuntimeOnLoad)
                return new() { State = new(null, request.ModelId, device, new(Backend, DisplayText, RequiresRestart: true)), Error = new("invalid-operation", "Restart to load the runtime.") };
            State = new(request.ModelId, request.ModelId, device, new(Backend, DisplayText));
            return new() { State = State };
        }
        if (Crashes) { IsAlive = false; throw new TranscriptionWorkerCrashedException("Fixture crash", 1, ""); }
        await Answer.WaitAsync(ct);
        return new() { State = State, Result = new("text", "en", 0, null, null, null) };
    }
    public async ValueTask DisposeAsync() { await Ending; IsAlive = false; }
}
