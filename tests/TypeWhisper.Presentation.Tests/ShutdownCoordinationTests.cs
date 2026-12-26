using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class ShutdownCoordinationTests
{
    [Fact]
    public async Task CancelRequestsImmediatelyButShutdownWaitsForNativeBarrier()
    {
        using var operation = new OperationCancellationScope();
        var token = operation.Begin();
        var native = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shutdown = new AsyncShutdownCoordinator();
        var released = false;
        var pending = shutdown.Run(async () =>
        {
            operation.Close();
            await native.Task;
            released = true;
        });
        Assert.True(token.IsCancellationRequested);
        Assert.False(pending.IsCompleted);
        Assert.False(released);
        Assert.Throws<ObjectDisposedException>(() => operation.Begin());
        Assert.Same(pending, shutdown.Run(() => throw new Exception("Must run only once")));
        native.SetResult();
        await pending;
        Assert.True(released);
    }

    [Fact]
    public async Task ReentrantShutdownObservesAlreadyPublishedCompletionAndFailuresRemainObservable()
    {
        var shutdown = new AsyncShutdownCoordinator();
        Task? reentrant = null;
        var failure = new IOException("release failed");
        var pending = shutdown.Run(() =>
        {
            reentrant = shutdown.Run(() => throw new Exception("Must not enter twice"));
            throw failure;
        });
        Assert.Same(pending, reentrant);
        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => pending));
        Assert.Same(pending, shutdown.Run(() => Task.CompletedTask));
    }

    [Fact]
    public void CallerCancellationLinksToFileOperationAndNewOperationsDoNotReuseCanceledToken()
    {
        using var lifetime = new OperationCancellationScope();
        using var caller = new CancellationTokenSource();
        var previous = lifetime.Begin(caller.Token);
        caller.Cancel();
        Assert.True(previous.IsCancellationRequested);
        var next = lifetime.Begin();
        Assert.False(next.IsCancellationRequested);
        lifetime.Cancel();
        Assert.True(next.IsCancellationRequested);
    }

    [Fact]
    public void ARefusalNamesItsReasonAndGivesWayToTheUser()
    {
        using var operation = new OperationCancellationScope();
        operation.Refuse("nothing runs");
        operation.Judge("nothing runs");
        Assert.Null(operation.Refusal);
        var token = operation.Begin();
        operation.Refuse("refused");
        Assert.True(token.IsCancellationRequested);
        Assert.Equal("refused", operation.Refusal);
        // Escape after the refusal: the user no longer wants this recording.
        operation.Cancel();
        Assert.Null(operation.Refusal);
        operation.Refuse("refused");
        operation.Judge("refused");
        Assert.Null(operation.Refusal);
        operation.Refuse("refused");
        Assert.False(operation.Begin().IsCancellationRequested);
        Assert.Null(operation.Refusal);
    }

    // The policy can change in either direction between the refusal and the end of the recording.
    [Fact]
    public void AFinishedRecordingIsJudgedByThePolicyThatAppliesThen()
    {
        using var operation = new OperationCancellationScope();
        var allowed = operation.Begin();
        operation.Judge(null);
        Assert.Equal(allowed, operation.Token);
        operation.Judge("refused at the stop");
        Assert.True(allowed.IsCancellationRequested);
        Assert.Equal("refused at the stop", operation.Refusal);
        operation.Judge("another reason");
        Assert.Equal("another reason", operation.Refusal);
        operation.Judge(null);
        Assert.False(operation.Token.IsCancellationRequested);
        Assert.Null(operation.Refusal);
        operation.Cancel();
        operation.Judge(null);
        Assert.True(operation.Token.IsCancellationRequested);
    }

    [Fact]
    public void AClosingAppDoesNotBeginARefusedRecordingAgain()
    {
        using var operation = new OperationCancellationScope();
        operation.Begin();
        operation.Refuse("refused");
        operation.Close();
        operation.Judge(null);
        operation.Judge("refused");
        Assert.True(operation.Token.IsCancellationRequested);
        Assert.Null(operation.Refusal);
    }

    // Every way to stop ends in this method, which only builds on Windows: the shortcut, the small window, the title bar,
    // the overlay, the tray icon, silence, the API and the command line.
    [Fact]
    public void AStopEndsTheRecordingBeforeThePolicyIsAsked()
    {
        var session = SettingsPlacesTests.Source("LocalDictationSession.cs");
        Assert.Contains("var stopping = _audio.IsRecording && !adoptEarlyCapture;", session, StringComparison.Ordinal);
        var stop = session.IndexOf("await _audio.StopRecordingWithRecoveryAsync();", StringComparison.Ordinal);
        var judged = session.IndexOf("_operationCancellation.Judge(TranscriptionPolicyRefusal());", StringComparison.Ordinal);
        var stream = session.IndexOf("await _cloudStream.FinishAsync(", StringComparison.Ordinal);
        var decode = session.IndexOf("await DecodeFinalAsync(", StringComparison.Ordinal);
        Assert.True(stop > 0 && judged > stop && stream > judged && decode > judged);
        Assert.Contains("_operationCancellation.Token.ThrowIfCancellationRequested();", session[judged..stream][200..], StringComparison.Ordinal);
    }
}
