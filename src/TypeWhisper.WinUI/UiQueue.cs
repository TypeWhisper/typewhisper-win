using System.Diagnostics;
using Microsoft.UI.Dispatching;

namespace TypeWhisper.WinUI;

/// <summary>
/// Runs code on the UI thread later. An exception that leaves a callback of the queue or of its timers ends the app and
/// reaches none of its handlers for unhandled exceptions, so nothing would say what went wrong. Everything that waits for
/// the UI thread comes through here instead: a failure is written to the diagnostic log and the app goes on.
/// </summary>
internal static class UiQueue
{
    private static readonly long RepeatInterval = Stopwatch.Frequency * 10;
    private static readonly Lock Gate = new();
    private static (Type Type, int Code, System.Reflection.MethodBase? Method) _last;
    private static long _lastAt;

    internal static bool Enqueue(this DispatcherQueue queue, Action action) => queue.TryEnqueue(() => Run(action));

    internal static bool Enqueue(this DispatcherQueue queue, DispatcherQueuePriority priority, Action action) => queue.TryEnqueue(priority, () => Run(action));

    /// <summary>Runs the action with every tick.</summary>
    internal static void OnTick(this DispatcherQueueTimer timer, Action action) => timer.Tick += (_, _) => Run(action);

    private static void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) { Report(ex); }
    }

    // A timer that fails would fill the log with the same line.
    private static void Report(Exception error)
    {
        var failure = (error.GetType(), error.HResult, new StackTrace(error, false).GetFrame(0)?.GetMethod());
        lock (Gate)
        {
            var now = Stopwatch.GetTimestamp();
            if (failure == _last && now - _lastAt < RepeatInterval) return;
            (_last, _lastAt) = (failure, now);
        }
        AppDiagnostics.WriteFailure("app.queued-exception", error);
    }

    /// <summary>
    /// What follows an await on the UI thread, and the exceptions of async methods that nobody waits for, go the same way.
    /// </summary>
    internal sealed class Context(DispatcherQueue queue) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => queue.Enqueue(() => callback(state));

        public override void Send(SendOrPostCallback callback, object? state)
        {
            if (!queue.HasThreadAccess) throw new NotSupportedException();
            callback(state);
        }

        public override SynchronizationContext CreateCopy() => new Context(queue);
    }
}
