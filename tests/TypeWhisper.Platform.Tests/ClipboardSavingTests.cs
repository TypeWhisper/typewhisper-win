using TypeWhisper.WinUI.Platform;

namespace TypeWhisper.Platform.Tests;

public sealed class ClipboardSavingTests
{
    [Fact]
    public void ALateSaveChangesNothingAfterTheCallerGaveUp()
    {
        var saving = new ClipboardSaving();

        Assert.True(saving.TryAbandon());
        Assert.True(saving.Abandoned);
        Assert.False(saving.TryReplace());
    }

    [Fact]
    public void TheCallerWaitsOnceTheClipboardIsBeingReplaced()
    {
        var saving = new ClipboardSaving();

        Assert.True(saving.TryReplace());
        Assert.False(saving.TryAbandon());
        Assert.False(saving.Abandoned);
    }
}
