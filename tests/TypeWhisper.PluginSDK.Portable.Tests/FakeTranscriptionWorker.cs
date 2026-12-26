using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK.Models;

/// <summary>A worker process that only keeps what it was asked for.</summary>
internal sealed class FakeTranscriptionWorker(TranscriptionAccelerationPreference device) : ITranscriptionWorkerConnection
{
    internal List<TranscriptionWorkerMessage> Requests { get; } = [];
    internal TaskCompletionSource Loading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TranscriptionAccelerationBackend Backend = TranscriptionAccelerationBackend.Cpu;
    internal TranscriptionWorkerError? LoadError;
    internal Task Answer = Task.CompletedTask;
    internal CancellationToken LoadToken;
    internal bool DownloadsOnLoad, LoadCanceled, Crashes;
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
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { LoadCanceled = true; throw; }
            if (LoadError is not null) return new() { Error = LoadError };
            State = new(request.ModelId, request.ModelId, device, new(Backend, "Fixture"));
            return new() { State = State };
        }
        if (Crashes) { IsAlive = false; throw new TranscriptionWorkerCrashedException("Fixture crash", 1, ""); }
        await Answer.WaitAsync(ct);
        return new() { State = State, Result = new("text", "en", 0, null, null, null) };
    }
    public ValueTask DisposeAsync() { IsAlive = false; return ValueTask.CompletedTask; }
}
