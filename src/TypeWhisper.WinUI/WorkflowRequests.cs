using TypeWhisper.PluginSDK;
using TypeWhisper.Presentation;

namespace TypeWhisper.WinUI;

/// <summary>Requests of a dictation's workflow to a language model.</summary>
internal static class WorkflowRequests
{
    /// <summary>Runs a request within its time limit and puts what a plugin reports about a failure into the words of the app.</summary>
    internal static async Task<string> RunAsync(TimeSpan limit, Func<CancellationToken, Task<string>> request, CancellationToken ct)
    {
        try { return await WorkflowTimeLimit.RunAsync(limit, request, ct).ConfigureAwait(false); }
        catch (PluginRequestException ex) when (!ct.IsCancellationRequested) { throw new WorkflowProblemException(Kind(ex.FailureKind), inner: ex); }
    }

    private static WorkflowProblemKind Kind(PluginRequestFailureKind failure) => failure switch
    {
        PluginRequestFailureKind.Network => WorkflowProblemKind.NoAnswer,
        PluginRequestFailureKind.Timeout => WorkflowProblemKind.TooSlow,
        PluginRequestFailureKind.Authentication or PluginRequestFailureKind.Permission or PluginRequestFailureKind.Configuration => WorkflowProblemKind.ModelUnavailable,
        _ => WorkflowProblemKind.Failed
    };
}
