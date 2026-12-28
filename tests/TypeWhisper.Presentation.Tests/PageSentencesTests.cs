using TypeWhisper.Core;
using TypeWhisper.WinUI;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

[Collection(ModelDownloadRequirementLanguageCollection.Name)]
public sealed class PageSentencesTests : IDisposable
{
    private readonly string _language = Loc.Language;

    public PageSentencesTests() => Loc.Use("en");
    public void Dispose() => Loc.Use(_language);

    [Fact]
    public void TheStatisticsSayHowMuchWasDictated()
    {
        Assert.Equal("You dictated 1 word in the last 7 days.", WorkflowSentence.Text(PageSentences.Usage(1, PageSentences.Period(7))));
        Assert.Equal("You dictated 12 words so far.", WorkflowSentence.Text(PageSentences.Usage(12, PageSentences.Period(null))));
        Assert.Equal("You dictated 12 words on 1/2.", WorkflowSentence.Text(PageSentences.Usage(12, PageSentences.Period("1/2", "1/2"))));
        Assert.Equal("You dictated 12 words from 1/2 to 1/3.", WorkflowSentence.Text(PageSentences.Usage(12, PageSentences.Period("1/2", "1/3"))));
        Assert.Equal("12 words", Assert.Single(PageSentences.Usage(12, PageSentences.Period(7)), words => words.Part == SentencePart.Amount).Text);
    }

    [Theory]
    [InlineData("en"), InlineData("de"), InlineData("ja"), InlineData("ru"), InlineData("zh-Hans")]
    public void EveryLanguageKeepsWhatCanBeClicked(string language)
    {
        Loc.Use(language);
        Assert.Single(PageSentences.Usage(5, PageSentences.Period(30)), words => words.Part == SentencePart.Amount);
    }
}
