using Xunit;

namespace TypeWhisper.Presentation.Tests;

public sealed class RecordingTextProcessorTests
{
    [Fact]
    public async Task RetryReusesOnlyCompletedResultsForTheSameInput()
    {
        var calls = 0;
        var attempts = 0;
        var processors = RecordingTextProcessors.Wrap([
            new("first", "1", 1, (text, _) => { calls++; return Task.FromResult(text + "!"); }),
            new("second", "1", 2, (text, _) => ++attempts == 1
                ? throw new OperationCanceledException() : Task.FromResult(text + "?"))
        ]);
        async Task<string> Run(string text)
        {
            foreach (var processor in processors) text = await processor.ProcessAsync(text, default);
            return text;
        }

        await Assert.ThrowsAsync<OperationCanceledException>(() => Run("one"));
        Assert.Equal("one!?", await Run("one"));
        Assert.Equal(1, calls);
        Assert.Equal("two!?", await Run("two"));
        Assert.Equal(2, calls);
    }
}
