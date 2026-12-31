using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class LentModelTests
{
    private string? _note;
    private int _saves;
    // A new instance stands for the next start of the app.
    private LentModel Start() => new(() => _note, note => { _note = note; _saves++; });

    [Fact]
    public void The_model_before_is_known_after_an_interrupted_recording()
    {
        Assert.Null(Start().Before);
        Start().Remember("plugin:whisper", "large");
        Assert.Equal(("plugin:whisper", "large"), Start().Before);
        Start().Forget();
        Assert.Null(Start().Before);
        Start().Forget();
        Assert.Equal(2, _saves);
    }

    [Fact]
    public void A_model_chosen_after_the_interruption_is_not_replaced_by_the_one_before()
    {
        Start().Remember("plugin:whisper", "large");
        Start().Chosen("plugin:whisper", "small");
        Assert.Null(Start().Before);
    }

    [Theory]
    // The model of another provider says nothing about this one.
    [InlineData("plugin:other", "small")]
    // The lent model may still be loaded, so choosing the one before again must not lose the note.
    [InlineData("plugin:whisper", "large")]
    public void Any_other_choice_keeps_the_note(string provider, string model)
    {
        Start().Remember("plugin:whisper", "large");
        Start().Chosen(provider, model);
        Assert.Equal(("plugin:whisper", "large"), Start().Before);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plugin:whisper")]
    [InlineData("plugin:whisper\n")]
    [InlineData("\nlarge")]
    public void A_damaged_note_puts_nothing_back(string note)
    {
        _note = note;
        Assert.Null(Start().Before);
    }
}
