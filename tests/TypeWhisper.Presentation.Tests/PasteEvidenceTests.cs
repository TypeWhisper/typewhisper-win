using TypeWhisper.WinUI;
using Xunit;

public class PasteEvidenceTests
{
    [Theory]
    [InlineData("", "Hallo Welt.", "Hallo Welt.")]
    [InlineData("Hi. ", "Hi. Hallo Welt. ", "Hallo Welt.")]
    // Fields change quotes, spaces and line breaks.
    [InlineData("", "She said \u201cyes\u201d and left", "She said \"yes\"\nand left")]
    // Only the end of a long text fits into the part that is read.
    [InlineData("", "nd the last words of a long dictation are here.", "This starts much earlier and the last words of a long dictation are here.")]
    [InlineData("a", "a\n", "\n")]
    // Text without letters shows by its marks.
    [InlineData("a ", "a -> ", "->")]
    public void TextThatShowsUpCounts(string before, string after, string pasted) => Assert.True(PasteEvidence.Shows(before, after, pasted));

    [Theory]
    [InlineData("Hallo", "Hallo", "Hallo")]
    [InlineData("Hallo", "Hallo x", "Guten Morgen")]
    [InlineData("Hallo", null, "Guten Morgen")]
    // The user typed while a line break or a mark got lost.
    [InlineData("a", "ab", "\n")]
    [InlineData("a", "ab", "?")]
    [InlineData("what?", "what? b", "?")]
    public void UnchangedOrOtherTextDoesNot(string before, string? after, string pasted) => Assert.False(PasteEvidence.Shows(before, after, pasted));

    [Fact]
    public void SameTextPastedAgainShowsByItsCaret()
    {
        Assert.False(PasteEvidence.Shows("Guten Morgen ", "Guten Morgen ", "Guten Morgen "));
        Assert.True(PasteEvidence.Shows("Guten Morgen ", "Guten Morgen ", "Guten Morgen ", added: "Guten Morgen "));
        Assert.False(PasteEvidence.Shows("Hallo", "Hallo", "Guten Morgen", added: "Hallo"));
        // Somebody types behind the text that stood there while the paste got lost.
        Assert.False(PasteEvidence.Shows("hello", "hello x", "hello"));
        Assert.False(PasteEvidence.Shows("hello", "hello x", "hello", added: " x"));
    }

    [Fact]
    public void ALineBreakIsNotFoundInAnotherField()
    {
        // The focus moved on, so there is no text from before.
        Assert.False(PasteEvidence.Shows(null, "some text\n", "\n"));
        Assert.True(PasteEvidence.Shows("a", "a", "\n", added: "\r\n"));
        Assert.False(PasteEvidence.Shows("a", "ab", "\n", added: "b"));
    }

    private static readonly PasteEvidence.Look Field = new(Readable: true, TakesText: true, Shown: false, Changed: false, TargetRead: false,
        ShowsPastes: false, TimeToShow: true, FocusKnown: true, SameField: true);

    [Fact]
    public void LostPasteIsNeverASuccess()
    {
        foreach (var submit in new[] { false, true })
        {
            Assert.Null(PasteEvidence.Decide(Field, submit, last: false));
            Assert.Equal(new PasteArrival(false, false), PasteEvidence.Decide(Field, submit, last: true));
            // Text the user typed meanwhile is no evidence either.
            Assert.Equal(new PasteArrival(false, false), PasteEvidence.Decide(Field with { Changed = true }, submit, last: true));
            // The target opened the clipboard, but got nothing the second time: a field that shows pastes stays without the text.
            var silent = Field with { TargetRead = true, ShowsPastes = true };
            Assert.Null(PasteEvidence.Decide(silent, submit, last: false));
            Assert.Equal(new PasteArrival(false, false), PasteEvidence.Decide(silent, submit, last: true));
        }
    }

    [Fact]
    public void ShownTextCountsAtOnceAndAllowsEnterInItsField()
    {
        Assert.Equal(new PasteArrival(true, true), PasteEvidence.Decide(Field with { Shown = true }, submit: true, last: false));
        Assert.Equal(new PasteArrival(true, false), PasteEvidence.Decide(Field with { Shown = true, SameField = false }, submit: true, last: false));
    }

    [Fact]
    public void ReadByTheTargetCountsButEnterWaitsForTheText()
    {
        var read = Field with { TargetRead = true };
        Assert.Equal(new PasteArrival(true, true), PasteEvidence.Decide(read, submit: false, last: false));
        Assert.Null(PasteEvidence.Decide(read with { TimeToShow = false }, submit: false, last: false));
        Assert.Null(PasteEvidence.Decide(read, submit: true, last: false));
        Assert.Equal(new PasteArrival(true, false), PasteEvidence.Decide(read, submit: true, last: true));
        Assert.Equal(new PasteArrival(true, true), PasteEvidence.Decide(read with { Changed = true }, submit: true, last: false));
        Assert.Equal(new PasteArrival(true, true), PasteEvidence.Decide(read with { Readable = false }, submit: true, last: false));
    }

    [Fact]
    public void ReadForAListOrAPageInsertsNothing()
    {
        var list = Field with { Readable = false, TakesText = false, TargetRead = true };
        Assert.Null(PasteEvidence.Decide(list, submit: false, last: false));
        Assert.False(PasteEvidence.Decide(list, submit: false, last: true)!.Value.Arrived);
        // A chat app moved the paste into its message field, where it shows.
        Assert.True(PasteEvidence.Decide(list with { Shown = true, SameField = false }, submit: false, last: false)!.Value.Arrived);
    }

    // Alacritty shows no text and opens the clipboard without a window, so nothing can ever be seen there.
    [Fact]
    public void AppThatCannotTellIsUncheckedAndKeepsEnter()
    {
        var silent = Field with { Readable = false };
        Assert.Null(PasteEvidence.Decide(silent, submit: false, last: false));
        Assert.Equal(new PasteArrival(false, true, Unchecked: true), PasteEvidence.Decide(silent, submit: true, last: true));
    }

    // Windows keeps the keys from an app with higher rights and reports them as sent, so such a paste never arrives.
    [Fact]
    public void KeysThatWindowsKeptFromTheAppAreNotAnInsertion()
    {
        var elevated = Field with { Readable = false, KeysRefused = true };
        Assert.Null(PasteEvidence.Decide(elevated, submit: false, last: false));
        var arrival = PasteEvidence.Decide(elevated, submit: false, last: true)!.Value;
        Assert.False(arrival.Arrived);
        Assert.False(arrival.Unchecked);
        Assert.False(PasteEvidence.Unchecked(canTell: false, disturbed: false, keysRefused: true));
    }

    // On a PC used by remote desktop, such an app found the clipboard in use, and the text was only in the history.
    [Fact]
    public void AnAppThatReadEarlierPastesButNotThisOneIsNoSuccess()
    {
        var silent = Field with { Readable = false, ReadExpected = true };
        Assert.Null(PasteEvidence.Decide(silent, submit: false, last: false));
        Assert.Equal(new PasteArrival(false, true, Unchecked: false), PasteEvidence.Decide(silent, submit: false, last: true));
        Assert.True(PasteEvidence.Decide(silent with { TargetRead = true }, submit: false, last: false)!.Value.Arrived);
        Assert.False(PasteEvidence.Unchecked(canTell: false, disturbed: false, keysRefused: false, readExpected: true));
    }

    [Fact]
    public void MissingEvidenceCountsWhereSomethingSuggestsAFailure()
    {
        // Another app kept the clipboard, the field shows its text, or it takes none.
        foreach (var look in new[] { Field with { Readable = false, Disturbed = true }, Field, Field with { Readable = false, TakesText = false } })
        {
            var arrival = PasteEvidence.Decide(look, submit: false, last: true)!.Value;
            Assert.False(arrival.Arrived);
            Assert.False(arrival.Unchecked);
        }
        // A read by the target is evidence, whatever another app did.
        Assert.Equal(new PasteArrival(true, true), PasteEvidence.Decide(Field with { Readable = false, TargetRead = true, Disturbed = true }, submit: false, last: false));
    }
}
