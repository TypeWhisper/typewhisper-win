using System.Net;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginSDK;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class WorkflowProblemTests
{
    private static WorkflowProblem Problem(WorkflowProblemKind kind = WorkflowProblemKind.NoModel) => new(kind);

    [Fact]
    public void AFailedRequestIsNamedByItsCause()
    {
        Assert.Equal(WorkflowProblemKind.NoAnswer, WorkflowProblem.From(new HttpRequestException("secret host")).Kind);
        Assert.Equal(WorkflowProblemKind.NoAnswer, WorkflowProblem.From(new InvalidOperationException("outer", new HttpRequestException("refused"))).Kind);
        Assert.Equal(WorkflowProblemKind.ModelUnavailable, WorkflowProblem.From(new HttpRequestException("key", null, HttpStatusCode.Unauthorized)).Kind);
        Assert.Equal(WorkflowProblemKind.Failed, WorkflowProblem.From(new HttpRequestException("down", null, HttpStatusCode.InternalServerError)).Kind);
        // What HttpClient throws once its own time limit is over.
        Assert.Equal(WorkflowProblemKind.TooSlow, WorkflowProblem.From(new TaskCanceledException("timed out", new TimeoutException())).Kind);
        Assert.Equal(WorkflowProblemKind.Failed, WorkflowProblem.From(new OperationCanceledException()).Kind);
        Assert.DoesNotContain("secret host", WorkflowProblem.From(new HttpRequestException("secret host")).Message);
    }

    [Theory]
    [InlineData(PluginRequestFailureKind.Network, WorkflowProblemKind.NoAnswer)]
    [InlineData(PluginRequestFailureKind.Timeout, WorkflowProblemKind.TooSlow)]
    [InlineData(PluginRequestFailureKind.Authentication, WorkflowProblemKind.ModelUnavailable)]
    [InlineData(PluginRequestFailureKind.RateLimit, WorkflowProblemKind.Failed)]
    public async Task WhatAPluginReportsIsPutIntoTheWordsOfTheApp(PluginRequestFailureKind reported, WorkflowProblemKind expected)
    {
        var error = await Assert.ThrowsAsync<WorkflowProblemException>(() => WorkflowRequests.RunAsync(TimeSpan.FromMinutes(1),
            _ => Task.FromException<string>(new PluginRequestException("text of the service", reported)), default));

        Assert.Equal(new WorkflowProblem(expected), WorkflowProblem.From(error));
        Assert.IsType<PluginRequestException>(error.InnerException);
    }

    [Fact]
    public async Task ASlowModelIsGivenUpAtTheLimit()
    {
        var error = await Assert.ThrowsAsync<WorkflowProblemException>(() => WorkflowTimeLimit.RunAsync(TimeSpan.FromMilliseconds(20),
            async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; }, default));
        Assert.Equal(WorkflowProblemKind.TooSlow, error.Kind);
    }

    [Fact]
    public async Task AnAbortedDictationIsNotASlowModel()
    {
        using var aborted = new CancellationTokenSource();
        var run = DictationTextPipeline.ProcessAsync("source", new(), "en", ct: aborted.Token,
            workflow: (_, token) => WorkflowTimeLimit.RunAsync(TimeSpan.FromMinutes(1), async ct => { await Task.Delay(Timeout.Infinite, ct); return ""; }, token));
        aborted.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task ACancellationFromWithinARequestKeepsTheText()
    {
        var result = await DictationTextPipeline.ProcessAsync("source", new(), "en",
            workflow: (_, _) => Task.FromException<string>(new TaskCanceledException("timed out", new TimeoutException())));
        Assert.Equal("source", result.Text);
        Assert.Equal(WorkflowProblemKind.TooSlow, result.WorkflowProblem?.Kind);
    }

    [Fact]
    public void TidyingUpWaitsLessLongAndLongTextsGetMoreTime()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), WorkflowTimeLimit.For(tidiesUp: true, "Short."));
        Assert.Equal(TimeSpan.FromSeconds(120), WorkflowTimeLimit.For(tidiesUp: false, "Short."));
        Assert.Equal(TimeSpan.FromSeconds(130), WorkflowTimeLimit.For(tidiesUp: true, new('a', 1500)));
    }

    [Fact]
    public void TheNoticeComesOncePerReasonAndAgainAfterItWorked()
    {
        var notices = new TidyUpNotices();
        Assert.True(notices.Failed("a", Problem()));
        Assert.False(notices.Failed("a", Problem()));
        Assert.True(notices.Failed("b", Problem()));
        Assert.True(notices.Failed("a", Problem(WorkflowProblemKind.TooSlow)));
        notices.Succeeded("a");
        Assert.True(notices.Failed("a", Problem(WorkflowProblemKind.TooSlow)));
    }

    [Theory]
    [InlineData(WorkflowTemplate.CleanedText, null, true)]
    [InlineData(WorkflowTemplate.CleanedText, "com.example.notes", false)]
    [InlineData(WorkflowTemplate.Translation, null, false)]
    [InlineData(WorkflowTemplate.Summary, null, false)]
    [InlineData(WorkflowTemplate.Custom, null, false)]
    public void OnlyATextThatIsTidiedUpAndInsertedCanDoWithoutTheModel(WorkflowTemplate template, string? action, bool expected)
    {
        var snapshot = AutomaticWorkflowSnapshot.Select([Workflow(template) with { Output = new() { TargetActionPluginId = action } }], null)!;
        Assert.Null(snapshot.Error);
        Assert.Equal(expected, snapshot.OnlyTidiesUp);
    }

    [Fact]
    public void ABrokenWorkflowNeverPassesAsTidyingUp()
    {
        Assert.False(AutomaticWorkflowSnapshot.Unavailable().OnlyTidiesUp);
        Assert.False(AutomaticWorkflowSnapshot.Select([Workflow(WorkflowTemplate.CleanedText) with { Output = new() { Format = "markdown" } }], null)!.OnlyTidiesUp);
    }

    [Fact]
    public void TheTextsSayWhatHappenedAndWhy()
    {
        Assert.Equal("Inserted without tidying up. No language model is set up.", WorkflowProblemTexts.NotTidiedUp(Problem(), inserted: true, withoutEnter: false));
        Assert.Equal("Not tidied up. No language model is set up. Enter was not pressed.", WorkflowProblemTexts.NotTidiedUp(Problem(), inserted: false, withoutEnter: true));
        Assert.Equal("The language model took too long. Nothing was inserted.", WorkflowProblemTexts.HeldBack(Problem(WorkflowProblemKind.TooSlow)));
        Assert.Equal("Broken; nothing was pasted.", WorkflowProblemTexts.HeldBack(new(WorkflowProblemKind.Settings, "Broken; nothing was pasted.")));
        Assert.Equal("Not translated", WorkflowProblemTexts.Title(WorkflowTemplate.Translation, "English"));
        Assert.Equal("Not summarized", WorkflowProblemTexts.Title(WorkflowTemplate.Summary, "Short"));
        Assert.Equal("“Mail” did not run", WorkflowProblemTexts.Title(WorkflowTemplate.EmailReply, "Mail"));
        Assert.Equal("The workflow did not run", WorkflowProblemTexts.Title(null, null));
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("none", "model", false)]
    [InlineData(WorkflowLlmDefaults.Inherit, "", false)]
    [InlineData("provider", " ", false)]
    [InlineData("provider", "model", true)]
    public void ASelectionNamesAModelOnlyWithBothParts(string? provider, string? model, bool expected) =>
        Assert.Equal(expected, WorkflowProblem.NamesModel(provider, model));

    [Fact]
    public void EveryReasonReachesTheDiagnosticLog()
    {
        foreach (var kind in Enum.GetValues<WorkflowProblemKind>())
        {
            var line = DiagnosticLogFile.Admit(new(DateTimeOffset.UtcNow, "workflow.failed",
                Data: new Dictionary<string, string> { ["reason"] = Problem(kind).Reason, ["kind"] = "CleanedText" }));
            Assert.Equal(Problem(kind).Reason, line.Data?["reason"]);
            Assert.Equal("CleanedText", line.Data?["kind"]);
        }
    }

    private static Workflow Workflow(WorkflowTemplate template) => new()
    {
        Id = "workflow", Name = "Workflow", Template = template, Trigger = WorkflowTrigger.Global(),
        Behavior = new() { ProviderOverride = "provider", ModelOverride = "model", FineTuning = "Keep names." }
    };
}
