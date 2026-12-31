using TypeWhisper.Core.Models;
using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class LastDictationCopyTests
{
    private static LastCompletedDictationStore Completed()
    {
        var store = new LastCompletedDictationStore();
        store.TryPublish(new(new TranscriptionRecord
        {
            Id = "last", Timestamp = DateTime.UtcNow, SourceKind = "dictation", RawText = "raw text",
            FinalText = "Korrigierter Text\nZweite Zeile."
        }, false, true, "Review first, History off"));
        return store;
    }

    [Fact]
    public async Task CopiesExactFinalTextOnceWithoutHistoryOrPaste()
    {
        var store = Completed();
        var copied = new List<string>();
        Assert.Equal(LastDictationCopyResult.Copied, await LastDictationCopy.ExecuteAsync(store.Current, false, false, text => { copied.Add(text); return Task.FromResult(true); }));
        Assert.Equal("Korrigierter Text\nZweite Zeile.", Assert.Single(copied));
        Assert.NotNull(store.Current);
    }

    [Theory]
    [InlineData(true, false, LastDictationCopyResult.Ignored)]
    [InlineData(true, true, LastDictationCopyResult.Ignored)]
    [InlineData(false, true, LastDictationCopyResult.Busy)]
    public async Task ShutdownShortcutEditingAndActiveOperationsLeaveClipboardUntouched(bool blocked, bool busy, LastDictationCopyResult expected)
    {
        var calls = 0;
        Assert.Equal(expected, await LastDictationCopy.ExecuteAsync(Completed().Current, blocked, busy, _ => { calls++; return Task.FromResult(true); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task FreshSessionAndClosedSessionDoNotClearExistingClipboard()
    {
        var store = Completed();
        store.Close();
        var calls = 0;
        Assert.Equal(LastDictationCopyResult.Empty, await LastDictationCopy.ExecuteAsync(store.Current, false, false, _ => { calls++; return Task.FromResult(true); }));
        Assert.Equal(LastDictationCopyResult.Empty, await LastDictationCopy.ExecuteAsync(new LastCompletedDictationStore().Current, false, false, _ => { calls++; return Task.FromResult(true); }));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ClipboardFailureRetainsSnapshotForExplicitRetry()
    {
        var snapshot = Completed().Current;
        Assert.Equal(LastDictationCopyResult.ClipboardUnavailable,
            await LastDictationCopy.ExecuteAsync(snapshot, false, false, _ => throw new InvalidOperationException("Clipboard busy")));
        Assert.Equal(LastDictationCopyResult.ClipboardUnavailable,
            await LastDictationCopy.ExecuteAsync(snapshot, false, false, _ => Task.FromResult(false)));
        string? copied = null;
        Assert.Equal(LastDictationCopyResult.Copied, await LastDictationCopy.ExecuteAsync(snapshot, false, false, text => { copied = text; return Task.FromResult(true); }));
        Assert.Equal(snapshot!.Text, copied);
    }
}
