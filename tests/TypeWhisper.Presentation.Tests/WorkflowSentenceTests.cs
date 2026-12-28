using System.Text.RegularExpressions;
using TypeWhisper.Core;
using TypeWhisper.Core.Models;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

[Collection(ModelDownloadRequirementLanguageCollection.Name)]
public sealed class WorkflowSentenceTests : IDisposable
{
    private static readonly SentenceNames Names = new(process => process == "outlook" ? "Outlook" : process, id => id == "notes" ? "Notes" : id, chord => chord.Replace("+", " + "));
    private readonly string _language = Loc.Language;

    public void Dispose() => Loc.Use(_language);

    private static Workflow Make(WorkflowTrigger trigger, WorkflowTemplate template = WorkflowTemplate.CleanedText, WorkflowOutput? output = null, WorkflowBehavior? behavior = null) =>
        new() { Id = "a", Name = "Mail", Template = template, Trigger = trigger, Output = output ?? new(), Behavior = behavior ?? new() };

    private static string Say(Workflow workflow) => WorkflowSentence.Text(WorkflowSentence.Of(workflow, Names));

    public static TheoryData<string, string> Occasions => new()
    {
        { "app", "When I dictate in Outlook, tidy up the text and insert it." },
        { "website", "When I dictate on example.com, tidy up the text and insert it." },
        { "both", "When I dictate on example.com in Outlook, tidy up the text and insert it." },
        { "either", "When I dictate in Outlook or on example.com, tidy up the text and insert it." },
        { "dictate", "When I press Ctrl + Alt + E and speak, tidy up the text and insert it." },
        { "selection", "When I select text and press Ctrl + Alt + E, tidy up the text and show it to me first." },
        { "global", "In all other cases, tidy up the text and insert it." },
        { "manual", "When I choose this workflow, tidy up the text." }
    };

    private static WorkflowTrigger Trigger(string occasion) => occasion switch
    {
        "app" => WorkflowTrigger.App("outlook"),
        "website" => WorkflowTrigger.Website("example.com"),
        "both" => WorkflowTrigger.App("outlook") with { WebsitePatterns = ["example.com"] },
        "either" => WorkflowTrigger.Website("example.com") with { ProcessNames = ["outlook"], ContextMatchMode = WorkflowContextMatchMode.Any },
        "dictate" => WorkflowTrigger.Hotkey("Ctrl+Alt+E"),
        "selection" => WorkflowTrigger.Hotkey(WorkflowHotkeyBehavior.ProcessSelectedText, "Ctrl+Alt+E"),
        "global" => WorkflowTrigger.Global(),
        _ => WorkflowTrigger.Manual()
    };

    [Theory, MemberData(nameof(Occasions))]
    public void EveryOccasionHasASentence(string occasion, string sentence)
    {
        Loc.Use("en");
        Assert.Equal(sentence, Say(Make(Trigger(occasion))));
    }

    [Fact]
    public void AClickKnowsWhatItsWordsSay()
    {
        Loc.Use("en");
        Assert.Equal([SentencePart.Plain, SentencePart.Apps, SentencePart.Plain, SentencePart.Work, SentencePart.Plain, SentencePart.Output, SentencePart.Plain],
            WorkflowSentence.Of(Make(Trigger("app")), Names).Select(words => words.Part));
        Assert.Equal(new SentenceWords("In all other cases", SentencePart.Occasion), WorkflowSentence.Of(Make(Trigger("global")), Names)[0]);
    }

    [Theory]
    [InlineData(null, WorkflowAutoEnterMode.Never, null, "insert it")]
    [InlineData(null, WorkflowAutoEnterMode.Always, null, "insert it with Enter")]
    [InlineData(null, WorkflowAutoEnterMode.SpokenCommand, null, "insert it")]
    [InlineData("outlook", WorkflowAutoEnterMode.Never, null, "insert it in Outlook")]
    [InlineData("outlook", WorkflowAutoEnterMode.Always, null, "insert it in Outlook with Enter")]
    [InlineData("outlook", WorkflowAutoEnterMode.Always, "notes", "send it to Notes")]
    public void TheSentenceSaysWhereTheTextGoes(string? app, WorkflowAutoEnterMode enter, string? action, string output)
    {
        Loc.Use("en");
        Assert.Equal(output, WorkflowSentence.Output(Make(Trigger("app"), output: new WorkflowOutput { TargetAppProcessName = app, TargetActionPluginId = action }.WithAutoEnterMode(enter)), Names));
    }

    [Fact]
    public void AnActionIsNamedForEveryOccasion()
    {
        Loc.Use("en");
        foreach (var occasion in Occasions.Select(row => (string)row[0]))
            Assert.EndsWith("send it to Notes.", Say(Make(Trigger(occasion), output: new() { TargetActionPluginId = "notes" })));
    }

    [Theory]
    [InlineData("German", "de", "übersetze ins Deutsche")]
    [InlineData("german ", "de", "übersetze ins Deutsche")]
    [InlineData(null, "de", "übersetze ins Englische")]
    [InlineData("Klingon", "de", "übersetze in die Sprache Klingon")]
    [InlineData("German", "ru", "переведи на немецкий")]
    public void ATranslationNamesItsLanguageAsTheLanguageOfTheAppDoes(string? target, string language, string phrase)
    {
        Loc.Use(language);
        Assert.Equal(phrase, WorkflowSentence.Translate(target));
    }

    [Fact]
    public void ADictationThatTheModelTranslatesIsATranslation()
    {
        Loc.Use("en");
        Assert.Equal("translate into English", WorkflowSentence.Work(Make(Trigger("dictate"), WorkflowTemplate.Dictation, behavior: new() { SelectedTask = "translate" })));
        Assert.Equal("leave the text as it is", WorkflowSentence.Work(Make(Trigger("dictate"), WorkflowTemplate.Dictation)));
        Assert.Equal("apply “Mail”", WorkflowSentence.Work(Make(Trigger("dictate"), WorkflowTemplate.Custom)));
    }

    [Theory]
    [InlineData(1, "a0")]
    [InlineData(2, "a0 or a1")]
    [InlineData(3, "a0, a1 or a2")]
    [InlineData(12, "a0, a1 or 10 more")]
    public void ManyAppsStayShort(int count, string text)
    {
        Loc.Use("en");
        Assert.Contains($"in {text}, ", Say(Make(WorkflowTrigger.App([.. Enumerable.Range(0, count).Select(index => $"a{index}")]))));
    }

    [Fact]
    public void BracesAndBracketsInANameStayWhatTheyAre()
    {
        Loc.Use("en");
        Assert.Contains("“[a] {0}”", Say(Make(Trigger("app"), WorkflowTemplate.Custom) with { Name = "[a] {0}" }));
    }

    // Each language orders the places in its own way, but none may lose one.
    [Theory]
    [InlineData("de")]
    [InlineData("ja")]
    [InlineData("ru")]
    [InlineData("zh-Hans")]
    public void EveryLanguageSaysTheWholeSentence(string language)
    {
        foreach (var occasion in Occasions.Select(row => (string)row[0]))
            foreach (var template in Enum.GetValues<WorkflowTemplate>())
            {
                var workflow = Make(Trigger(occasion), template, new() { TargetActionPluginId = "notes" });
                Loc.Use("en");
                var english = WorkflowSentence.Of(workflow, Names);
                Loc.Use(language);
                var translated = WorkflowSentence.Of(workflow, Names);
                Assert.Equal(english.Where(words => words.Part != SentencePart.Plain).Select(words => words.Part).Order(),
                    translated.Where(words => words.Part != SentencePart.Plain).Select(words => words.Part).Order());
                Assert.DoesNotMatch(new Regex(@"[\[\]{}]"), WorkflowSentence.Text(translated));
                Assert.NotEqual(WorkflowSentence.Text(english), WorkflowSentence.Text(translated));
            }
    }

    [Fact]
    public void TheJapaneseSentencePutsTheAppInsideTheWebsiteFirst()
    {
        Loc.Use("ja");
        Assert.Equal("Outlook の example.com で音声入力すると、文章を整えて、挿入します。", Say(Make(Trigger("both"))));
    }
}
