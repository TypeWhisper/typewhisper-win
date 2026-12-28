using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

// The workflows that can be chosen while a recording runs.
public sealed class RunningWorkflowChoiceTests
{
    private static readonly RunningRecording Recording = new()
    {
        Task = TranscriptionTask.Transcribe, InheritedTask = TranscriptionTask.Transcribe, Language = "auto", InheritsLanguage = true, Model = "local:canary"
    };

    private static Workflow Item(string id, WorkflowBehavior? behavior = null, WorkflowTrigger? trigger = null, WorkflowOutput? output = null) => new()
    {
        Id = id, Name = id, Template = WorkflowTemplate.CleanedText, Trigger = trigger ?? WorkflowTrigger.Manual(),
        Behavior = behavior ?? new(), Output = output ?? new()
    };

    private static RunningWorkflowChoice Offered(AutomaticWorkflowSnapshot? start, params Workflow[] workflows)
    {
        var choice = new RunningWorkflowChoice();
        choice.Offer(start, workflows, Recording, _ => true);
        return choice;
    }

    [Fact]
    public void EveryTriggerCanBeChosenExceptSelectedText()
    {
        var choice = Offered(null, Item("manual"), Item("app", trigger: WorkflowTrigger.App("outlook")), Item("global", trigger: WorkflowTrigger.Global()),
            Item("shortcut", trigger: WorkflowTrigger.Hotkey(["CTRL+F9"], WorkflowHotkeyBehavior.StartDictation)),
            Item("selection", trigger: WorkflowTrigger.Hotkey(["CTRL+F10"], WorkflowHotkeyBehavior.ProcessSelectedText)),
            Item("off") with { IsEnabled = false });

        Assert.Equal(["manual", "app", "global", "shortcut"], choice.Workflows.Select(workflow => workflow.Id));
    }

    [Theory]
    [InlineData(null, null, null, true)]
    [InlineData("auto", "transcribe", "local:canary", true)]
    [InlineData("de", null, null, false)]
    [InlineData(null, "translate", null, false)]
    [InlineData(null, null, "local:other", false)]
    public void AWorkflowThatWouldRecordDifferentlyIsNotOffered(string? language, string? task, string? model, bool offered)
    {
        var workflow = Item("item", new() { InputLanguage = language, SelectedTask = task, TranscriptionModelOverride = model }) with { Template = WorkflowTemplate.Dictation };

        Assert.Equal(offered, RunningWorkflowChoice.Fits(workflow, Recording));
    }

    [Fact]
    public void AStartWithItsOwnLanguageTaskOrModelLeavesOutTheOnesThatInherit()
    {
        var inherits = Item("inherits");

        Assert.False(RunningWorkflowChoice.Fits(inherits, Recording with { Language = "en", InheritsLanguage = false }));
        Assert.False(RunningWorkflowChoice.Fits(inherits, Recording with { Task = TranscriptionTask.Translate }));
        Assert.False(RunningWorkflowChoice.Fits(inherits, Recording with { ModelFromWorkflow = true }));
        Assert.True(RunningWorkflowChoice.Fits(Item("same", new() { InputLanguage = "EN" }), Recording with { Language = "en", InheritsLanguage = false }));
        // Several languages as hints are not the automatic detection a workflow asks for.
        Assert.False(RunningWorkflowChoice.Fits(Item("automatic", new() { InputLanguage = "auto" }), Recording with { HasLanguageHints = true }));
    }

    [Fact]
    public void WithoutAFieldOnlyWorkflowsThatNeedNoneFit()
    {
        var recording = Recording with { WithoutField = true };

        Assert.False(RunningWorkflowChoice.Fits(Item("here"), recording));
        Assert.True(RunningWorkflowChoice.Fits(Item("app", output: new() { TargetAppProcessName = "discord" }), recording));
        Assert.True(RunningWorkflowChoice.Fits(Item("action", output: new() { TargetActionPluginId = "plugin" }), recording));
    }

    [Fact]
    public void TheChoiceHandlesTheTextAndAutomaticBringsTheStartBack()
    {
        var rule = Item("rule", trigger: WorkflowTrigger.App("outlook"));
        var start = AutomaticWorkflowSnapshot.Select([rule], "outlook");
        var choice = Offered(start, rule, Item("note", output: new() { TargetAppProcessName = "notes" }));

        // The rule of the start is what the automatic choice stands for.
        Assert.Equal("note", Assert.Single(choice.Workflows).Id);
        Assert.Equal("rule", choice.StartName);

        Assert.True(choice.TryChoose("note", out var chosen));
        Assert.Equal(("note", "notes", null), (chosen!.Id, chosen.TargetApp, chosen.Error));
        Assert.Equal("note", choice.ChosenId);

        Assert.True(choice.TryChoose(null, out chosen));
        Assert.Same(start, chosen);
        Assert.Null(choice.ChosenId);
    }

    [Fact]
    public void AChoiceThatFailsKeepsThePreviousOne()
    {
        var ready = true;
        var choice = new RunningWorkflowChoice();
        choice.Offer(null, [Item("mail"), Item("note")], Recording, workflow => ready || workflow.Id == "mail");
        Assert.True(choice.TryChoose("mail", out _));

        ready = false;
        Assert.False(choice.TryChoose("note", out _));
        Assert.Equal("mail", choice.ChosenId);
        Assert.False(choice.TryChoose("deleted", out _));
        Assert.Equal("mail", choice.ChosenId);
    }

    [Fact]
    public void AWorkflowWhoseModelIsMissingIsNotOffered()
    {
        var choice = new RunningWorkflowChoice();
        choice.Offer(null, [Item("mail"), Item("note")], Recording, workflow => workflow.Id == "note");
        Assert.Equal("note", Assert.Single(choice.Workflows).Id);
    }

    [Fact]
    public void AListThatCannotBeReadOffersNothingOfThePreviousRecording()
    {
        var choice = Offered(null, Item("mail"));

        Assert.Throws<IOException>(() => choice.Offer(null, Unreadable(), Recording, _ => true));

        Assert.Empty(choice.Workflows);
        Assert.False(choice.TryChoose("mail", out _));

        static IEnumerable<Workflow> Unreadable()
        {
            yield return Item("note");
            throw new IOException();
        }
    }

    [Fact]
    public void AfterTheRecordingNothingCanBeChosen()
    {
        var choice = Offered(null, Item("mail"));
        Assert.True(choice.TryChoose("mail", out _));

        choice.End();

        Assert.Empty(choice.Workflows);
        Assert.Null(choice.ChosenId);
        Assert.False(choice.TryChoose("mail", out _));
    }
}
