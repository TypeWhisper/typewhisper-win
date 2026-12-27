using TypeWhisper.Presentation;
using TypeWhisper.WinUI;
using Xunit;

public sealed class ShortcutStartNoticeTests
{
    private readonly ShortcutProblems _problems = new();
    private readonly List<(string, ShortcutProblem)> _workflows = [];
    private string? Notice(string? cancelFailure = null, string? workflowFailure = null) => ShortcutStartNotice.Text(Broken(cancelFailure, workflowFailure));
    private IReadOnlyList<BrokenShortcut> Broken(string? cancelFailure = null, string? workflowFailure = null) =>
        ShortcutStartNotice.Find([.. GlobalShortcuts.All, new("module:notes", GlobalShortcutRole.Action, "Notes")], _problems.Of, cancelFailure, _workflows, workflowFailure);
    private static RefusedShortcut[] Refused(string chords) => [.. chords.Split(',').Select(chord => new RefusedShortcut(chord, "Refused.", true))];
    private void Taken(string key, string chords) => _problems.Loaded(key, chords, Refused(chords), "Refused.");
    private void TakenByWorkflow(string name, string chords) => _workflows.Add((name, ShortcutProblem.Of(GlobalShortcuts.Workflows, chords.Split(','), Refused(chords))!));

    [Fact]
    public void NothingIsSaidWhenEverythingWorks() => Assert.Null(Notice());

    [Fact]
    public void ASingleOneKeepsItsWords()
    {
        Taken(GlobalShortcuts.MainDictation, "F9");
        Assert.Equal("F9 is used by another app. Assign a different dictation shortcut in Settings.", Notice());
        _problems.Changed(GlobalShortcuts.MainDictation, "", [], null);
        Taken(GlobalShortcuts.Recorder, "F8,F9");
        Assert.Equal("Used by other apps: F8, F9.", Notice());
        _problems.Changed(GlobalShortcuts.Recorder, "", [], null);
        TakenByWorkflow("Mail", "CTRL+J");
        Assert.Equal("Mail: Ctrl + J is used by another app.", Notice());
    }

    [Fact]
    public void OneNoticeNamesAllWithTheMainDictationFirstAndTheWorkflowsLast()
    {
        TakenByWorkflow("Mail", "CTRL+J");
        Taken("module:notes", "F7");
        Taken(GlobalShortcuts.MainDictation, "F9");
        Assert.Equal("Main dictation: F9 is used by another app.\nNotes: F7 is used by another app.\nMail: Ctrl + J is used by another app.", Notice());
    }

    [Theory]
    [InlineData("F9", "F7", "F8", 3)]
    [InlineData("F9", "F7", "F8,CTRL+J", 4)]
    [InlineData("F9,F10,F11", "F7", "F8", 5)]
    public void FromFourOnTheNoticeSaysHowManyAndWhere(string main, string recorder, string workflow, int count)
    {
        Taken(GlobalShortcuts.MainDictation, main);
        Taken(GlobalShortcuts.Recorder, recorder);
        TakenByWorkflow("Mail", workflow);
        if (count < 4) Assert.Equal(3, Notice()!.Split('\n').Length);
        else Assert.Equal(count + " shortcuts do not work. See \"All shortcuts\" in the settings.", Notice());
    }

    // The page that the notice leads to has room for all of them.
    [Fact]
    public void TheListNamesEveryOneInTheSameOrderHoweverManyThereAre()
    {
        TakenByWorkflow("Mail", "CTRL+J");
        Taken("module:notes", "F7");
        Taken(GlobalShortcuts.Recorder, "CTRL+SHIFT+R");
        Taken(GlobalShortcuts.MainDictation, "F8,F9");
        Assert.Equal(["Main dictation: Used by other apps: F8, F9.", "Recorder: Ctrl + Shift + R is used by another app.",
            "Notes: F7 is used by another app.", "Mail: Ctrl + J is used by another app."], Broken().Select(shortcut => shortcut.Line));
        _problems.Changed(GlobalShortcuts.MainDictation, "", [], null);
        _problems.Changed("module:notes", "", [], null);
        _workflows.Clear();
        // A single one has its name here, too.
        Assert.Equal(["Recorder: Ctrl + Shift + R is used by another app."], Broken().Select(shortcut => shortcut.Line));
    }

    [Fact]
    public void OnlyTheShortcutsThatDoNotWorkCount()
    {
        var problem = _problems.Loaded(GlobalShortcuts.MainDictation, "F6,F7,F8,F9", Refused("F9"), "Refused.")!;
        Assert.Equal(1, problem.Count);
        Assert.StartsWith("F9 is used by another app.", Notice());
    }

    [Fact]
    public void WhatFailedAsAWholeIsNamedToo()
    {
        Taken(GlobalShortcuts.MainDictation, "F9");
        Assert.Equal("Main dictation: F9 is used by another app.\nNo cancelling.\nNo workflows.", Notice("No cancelling.", "No workflows."));
        _problems.Changed(GlobalShortcuts.MainDictation, "", [], null);
        Assert.Equal("No workflows.", Notice(workflowFailure: "No workflows."));
    }
}
