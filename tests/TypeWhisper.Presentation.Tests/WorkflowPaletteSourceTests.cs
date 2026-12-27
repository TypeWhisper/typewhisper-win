using System.Runtime.InteropServices;
using TypeWhisper.Presentation;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class WorkflowPaletteSourceTests
{
    private static Func<Task<WorkflowPaletteText>> Gives(string? text, bool isPrivate = false) => () => Task.FromResult(new WorkflowPaletteText(text, isPrivate));
    private static Func<Task<WorkflowPaletteText>> Fails(Exception error) => () => Task.FromException<WorkflowPaletteText>(error);

    [Fact]
    public async Task TheSelectionWinsAndIsNamed()
    {
        var source = await WorkflowPaletteSource.ReadAsync(Gives("Selected"), Fails(new InvalidOperationException("The clipboard must not be read.")));
        Assert.Equal((WorkflowPaletteSourceKind.Selection, "Selected", true), (source.Kind, source.Text, source.HasText));
        Assert.Equal(("Selection:", "Selected"), (source.Label, source.Preview));
    }

    public static TheoryData<Exception> CopyFailures => new()
    { new InvalidOperationException("nothing selected"), new TimeoutException(), new COMException() };

    [Theory]
    [MemberData(nameof(CopyFailures), DisableDiscoveryEnumeration = true)]
    public async Task OldClipboardTextIsUsedButNamed(Exception failure)
    {
        var source = await WorkflowPaletteSource.ReadAsync(Fails(failure), Gives("Older text"));
        Assert.Equal((WorkflowPaletteSourceKind.Clipboard, "Older text", true), (source.Kind, source.Text, source.HasText));
        Assert.Equal(("From the clipboard:", "Older text"), (source.Label, source.Preview));
        Assert.Equal(WorkflowPaletteSourceKind.Clipboard, (await WorkflowPaletteSource.ReadAsync(null, Gives("Older text"))).Kind);
    }

    [Fact]
    public async Task ASelectionThatIsTooLongNeverRunsOnTheClipboardText()
    {
        var source = await WorkflowPaletteSource.ReadAsync(Fails(new SelectionTooLongException("too long")), Gives("Older text"));
        Assert.Equal((WorkflowPaletteSourceKind.SelectionTooLong, "", false), (source.Kind, source.Text, source.HasText));
        Assert.Contains("too long", source.Message(canInsertRecent: true));
        Assert.Contains("recent transcription", source.Message(canInsertRecent: true));
        Assert.DoesNotContain("recent transcription", source.Message(canInsertRecent: false));
    }

    [Fact]
    public async Task WithoutAnyTextTheUsualMessageStays()
    {
        foreach (var clipboard in new[] { Gives(null), Gives("  "), Fails(new COMException()) })
        {
            var source = await WorkflowPaletteSource.ReadAsync(null, clipboard);
            Assert.Equal((WorkflowPaletteSourceKind.None, false), (source.Kind, source.HasText));
            Assert.StartsWith("Please select or copy", source.Message(canInsertRecent: false));
            Assert.StartsWith("No text is selected", source.Message(canInsertRecent: true));
        }
    }

    [Fact]
    public async Task PrivateTextInTheClipboardNeverReachesAWorkflow()
    {
        foreach (var selection in new[] { null, Gives(null), Fails(new InvalidOperationException("nothing selected")), Fails(new TimeoutException()) })
        {
            var source = await WorkflowPaletteSource.ReadAsync(selection, Gives("secret", isPrivate: true));
            Assert.Equal((WorkflowPaletteSourceKind.PrivateClipboard, "", false), (source.Kind, source.Text, source.HasText));
            Assert.Equal(("", ""), (source.Label, source.Preview));
            Assert.DoesNotContain("secret", source.ToString());
            Assert.Contains("private", source.Message(canInsertRecent: true));
            Assert.Contains("recent transcription", source.Message(canInsertRecent: true));
            Assert.Contains("private", source.Message(canInsertRecent: false));
            Assert.DoesNotContain("recent transcription", source.Message(canInsertRecent: false));
        }
    }

    [Fact]
    public async Task ASelectionMarkedAsPrivateIsProcessedButNotShown()
    {
        var source = await WorkflowPaletteSource.ReadAsync(Gives("secret", isPrivate: true), Gives("Older text"));
        Assert.Equal((WorkflowPaletteSourceKind.Selection, "secret", true), (source.Kind, source.Text, source.HasText));
        Assert.Equal("Private content", source.Preview);
    }

    [Fact]
    public async Task ThePreviewIsOneShortLine()
    {
        async Task<string> Preview(string text) => (await WorkflowPaletteSource.ReadAsync(Gives(text), Gives(null))).Preview;
        Assert.Equal("First Second third", await Preview("\r\n  First\r\n\r\nSecond\tthird \n"));
        Assert.Equal(new string('a', 160), await Preview(new string('a', 160)));
        Assert.Equal(new string('a', 160) + "\u2026", await Preview(new string('a', 161)));
        // An emoji at the limit is left out instead of cut in half.
        Assert.Equal(new string('a', 159) + "\u2026", await Preview(new string('a', 159) + "\U0001F600 more"));
    }
}
