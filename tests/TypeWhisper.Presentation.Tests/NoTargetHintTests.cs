using TypeWhisper.Presentation;
using Xunit;

public sealed class NoTargetHintTests
{
    private readonly List<string> _shown = [];
    private bool _visible;
    private int _extended;
    private readonly NoTargetHint _hint;

    public NoTargetHintTests() => _hint = new(text => { _hint!.Replaced(); _shown.Add(text); _visible = true; },
        () => { if (_visible) _extended++; return _visible; }, () => _visible = false);

    [Fact]
    public void PressingAgainKeepsTheOneHintWithoutReadingItAgain()
    {
        _hint.Missed("Hint"); _hint.Missed("Hint"); _hint.Missed("Hint");
        Assert.Equal(["Hint"], _shown);
        Assert.Equal(2, _extended);
    }

    [Fact]
    public void AfterItsTimeOrWithOtherKeysTheHintComesAgain()
    {
        _hint.Missed("Hint");
        _visible = false;
        _hint.Missed("Hint");
        _hint.Missed("Other keys");
        Assert.Equal(["Hint", "Hint", "Other keys"], _shown);
    }

    [Fact]
    public void TheHintEndsWithTheStartOfADictation()
    {
        _hint.Missed("Hint");
        _hint.Observe(false);
        Assert.True(_visible);
        _hint.Observe(true);
        Assert.False(_visible);
        _hint.Observe(false);
        _hint.Missed("Hint");
        Assert.Equal(["Hint", "Hint"], _shown);
    }

    // The microphone can open while the model loads, before it is known that the text has no place.
    [Fact]
    public void TheEndOfTheRefusedDictationLeavesTheHint()
    {
        _hint.Observe(true);
        _hint.Missed("Hint");
        _hint.Observe(true);
        _hint.Observe(false);
        Assert.True(_visible);
    }

    [Fact]
    public void AnotherNoticeInItsPlaceStays()
    {
        _hint.Missed("Hint");
        _hint.Replaced();
        _hint.Observe(true);
        Assert.True(_visible);
        _hint.Missed("Hint");
        Assert.Equal(["Hint", "Hint"], _shown);
    }

    [Fact]
    public void TheHintNamesTheKeysWhenThereAreSome()
    {
        Assert.Equal("Focus a text field in another app, then press Ctrl + Alt + D.", NoTargetHint.Text("Ctrl + Alt + D"));
        Assert.Equal("Focus a text field in another app, then press your shortcut.", NoTargetHint.Text(""));
    }
}
