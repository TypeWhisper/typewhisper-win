using System.Net;
using TypeWhisper.Core.Models;

namespace TypeWhisper.Presentation;

/// <summary>What kept a workflow from changing the text of a dictation.</summary>
public enum WorkflowProblemKind
{
    /// <summary>Neither the workflow nor the default names a language model.</summary>
    NoModel,
    /// <summary>The chosen model is missing, not loaded, or its service refuses the key.</summary>
    ModelUnavailable,
    /// <summary>The service could not be reached.</summary>
    NoAnswer,
    /// <summary>The answer took longer than a dictation waits for it.</summary>
    TooSlow,
    /// <summary>A rule of the organization forbids the model.</summary>
    Refused,
    /// <summary>The workflow itself cannot run here, or the workflows could not be read.</summary>
    Settings,
    /// <summary>Anything else, such as an error from the service or an empty answer.</summary>
    Failed
}

/// <summary>A failed workflow step that already knows what to tell the user.</summary>
public sealed class WorkflowProblemException(WorkflowProblemKind kind, string? message = null, Exception? inner = null)
    : InvalidOperationException(message ?? WorkflowProblem.Describe(kind), inner)
{
    /// <summary>What went wrong.</summary>
    public WorkflowProblemKind Kind { get; } = kind;
}

/// <summary>Why a workflow did not change the text, in words for the user. Never holds dictated text or a service's own message.</summary>
public sealed record WorkflowProblem(WorkflowProblemKind Kind, string Message)
{
    /// <summary>A problem in the app's usual words for it.</summary>
    public WorkflowProblem(WorkflowProblemKind kind) : this(kind, Describe(kind)) { }

    /// <summary>The reason as the diagnostic log writes it.</summary>
    public string Reason => Kind switch
    {
        WorkflowProblemKind.NoModel => "no-model",
        WorkflowProblemKind.ModelUnavailable => "model-unavailable",
        WorkflowProblemKind.NoAnswer => "no-answer",
        WorkflowProblemKind.TooSlow => "too-slow",
        WorkflowProblemKind.Refused => "policy",
        WorkflowProblemKind.Settings => "settings",
        _ => "failed"
    };

    /// <summary>Classifies the failure of a workflow step. An aborted dictation is not one and must not get here.</summary>
    public static WorkflowProblem From(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                // A refusal names its reason; other wording would hide an administrator's decision.
                case ManagedPolicyDeniedException denied: return new(WorkflowProblemKind.Refused, denied.Message);
                case WorkflowProblemException known: return new(known.Kind, known.Message);
                case HttpRequestException http: return new(http.StatusCode switch
                {
                    null => WorkflowProblemKind.NoAnswer,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound => WorkflowProblemKind.ModelUnavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => WorkflowProblemKind.TooSlow,
                    _ => WorkflowProblemKind.Failed
                });
                // HttpClient reports its own time limit as a cancellation with this inside.
                case TimeoutException: return new(WorkflowProblemKind.TooSlow);
            }
        }
        return new(WorkflowProblemKind.Failed);
    }

    /// <summary>Whether a selection names a model at all, available or not.</summary>
    public static bool NamesModel(string? provider, string? model) =>
        !string.IsNullOrWhiteSpace(provider) && provider is not ("none" or WorkflowLlmDefaults.Inherit) && !string.IsNullOrWhiteSpace(model);

    internal static string Describe(WorkflowProblemKind kind) => kind switch
    {
        WorkflowProblemKind.NoModel => Loc.T("No language model is set up."),
        WorkflowProblemKind.ModelUnavailable => Loc.T("The chosen language model is not available."),
        WorkflowProblemKind.NoAnswer => Loc.T("The language model did not answer."),
        WorkflowProblemKind.TooSlow => Loc.T("The language model took too long."),
        _ => Loc.T("The language model reported an error.")
    };
}

/// <summary>How long a dictation waits for a workflow before it gives the text back.</summary>
public static class WorkflowTimeLimit
{
    /// <summary>
    /// Tidying up only improves a text that is already usable, so it may hold it back for less long. Long texts take
    /// longer to write, which counts by characters because not every language separates words.
    /// </summary>
    public static TimeSpan For(bool tidiesUp, string text) => TimeSpan.FromSeconds((tidiesUp ? 30 : 120) + text.Length / 15);

    /// <summary>Runs a request and reports one that is still running at the limit as too slow.</summary>
    public static async Task<T> RunAsync<T>(TimeSpan limit, Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        using var clock = CancellationTokenSource.CreateLinkedTokenSource(ct);
        clock.CancelAfter(limit);
        try { return await run(clock.Token); }
        catch (Exception ex) when (ex is not OutOfMemoryException && clock.IsCancellationRequested && !ct.IsCancellationRequested)
        { throw new WorkflowProblemException(WorkflowProblemKind.TooSlow); }
    }
}

/// <summary>Decides when a text that was inserted without tidying up is worth a notice, so that it does not come with every dictation.</summary>
public sealed class TidyUpNotices
{
    private readonly Dictionary<string, WorkflowProblem> _told = [];

    /// <summary>Whether to say it: only the first time, for another reason, or after it has worked in between.</summary>
    public bool Failed(string workflowId, WorkflowProblem problem)
    {
        if (_told.TryGetValue(workflowId, out var told) && told == problem) return false;
        _told[workflowId] = problem;
        return true;
    }

    /// <summary>The workflow tidied up again.</summary>
    public void Succeeded(string workflowId) => _told.Remove(workflowId);
}

/// <summary>What the user reads when a workflow did not change the dictated text.</summary>
public static class WorkflowProblemTexts
{
    /// <summary>The title over a text that was held back.</summary>
    public static string Title(WorkflowTemplate? template, string? name) => template switch
    {
        WorkflowTemplate.Translation => Loc.T("Not translated"),
        WorkflowTemplate.Summary => Loc.T("Not summarized"),
        _ when !string.IsNullOrWhiteSpace(name) => Loc.T("“{0}” did not run", name),
        _ => Loc.T("The workflow did not run")
    };

    /// <summary>Why a text was held back. A problem with the settings already says what to do with the text.</summary>
    public static string HeldBack(WorkflowProblem problem) =>
        problem.Kind == WorkflowProblemKind.Settings ? problem.Message : Loc.T("{0} Nothing was inserted.", problem.Message);

    /// <summary>What happened to a text that was not tidied up.</summary>
    /// <param name="problem">Why it was not.</param>
    /// <param name="inserted">Whether it went into the field, rather than to the clipboard or a page of TypeWhisper.</param>
    /// <param name="withoutEnter">Whether the workflow or the user wanted Enter after it.</param>
    public static string NotTidiedUp(WorkflowProblem problem, bool inserted, bool withoutEnter)
    {
        var text = inserted ? Loc.T("Inserted without tidying up. {0}", problem.Message) : Loc.T("Not tidied up. {0}", problem.Message);
        return withoutEnter ? text + " " + Loc.T("Enter was not pressed.") : text;
    }
}
