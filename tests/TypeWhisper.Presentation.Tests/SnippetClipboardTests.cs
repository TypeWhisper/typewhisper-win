using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class SnippetClipboardTests
{
    [Theory]
    [InlineData(SpokenSource.Recording, "")]
    [InlineData(SpokenSource.WatchedFile, "")]
    [InlineData(SpokenSource.ChosenFile, "copied")]
    public async Task OnlyAFileTheUserAddedReadsTheClipboard(SpokenSource source, string expected)
    {
        var reads = 0;
        var text = await SnippetClipboard.For(source, _ => { reads++; return Task.FromResult("copied"); })(default);
        Assert.Equal(expected, text);
        Assert.Equal(expected.Length == 0 ? 0 : 1, reads);
    }
}
