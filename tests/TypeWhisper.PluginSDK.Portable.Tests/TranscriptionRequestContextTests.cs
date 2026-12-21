using TypeWhisper.PluginSDK.Models;

public sealed class TranscriptionRequestContextTests
{
    [Fact]
    public async Task ThePurposeFlowsWithTheCallAndScopesRestoreTheOuterValue()
    {
        Assert.Equal(TranscriptionPurpose.Verbatim, TranscriptionRequestContext.Purpose);
        var outer = TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation);
        await Task.Yield();
        Assert.Equal(TranscriptionPurpose.Dictation, await Task.Run(() => TranscriptionRequestContext.Purpose));
        using (TranscriptionRequestContext.Begin(TranscriptionPurpose.Verbatim))
            Assert.Equal(TranscriptionPurpose.Verbatim, TranscriptionRequestContext.Purpose);
        Assert.Equal(TranscriptionPurpose.Dictation, TranscriptionRequestContext.Purpose);
        outer.Dispose();
        // A second dispose must not restore a value a later scope set.
        using (TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation))
        {
            outer.Dispose();
            Assert.Equal(TranscriptionPurpose.Dictation, TranscriptionRequestContext.Purpose);
        }
        Assert.Equal(TranscriptionPurpose.Verbatim, TranscriptionRequestContext.Purpose);
    }

    [Fact]
    public async Task APurposeSetInsideACallDoesNotLeakToTheCaller()
    {
        async Task<TranscriptionPurpose> Dictate()
        {
            TranscriptionRequestContext.Begin(TranscriptionPurpose.Dictation);
            await Task.Yield();
            return TranscriptionRequestContext.Purpose;
        }
        Assert.Equal(TranscriptionPurpose.Dictation, await Dictate());
        Assert.Equal(TranscriptionPurpose.Verbatim, TranscriptionRequestContext.Purpose);
    }

    [Fact]
    public async Task TheDictationFieldFlowsWithTheCallAndScopesRestoreTheOuterReader()
    {
        Assert.Null(TranscriptionRequestContext.DictationField);
        var first = new FieldReader();
        var outer = TranscriptionRequestContext.BeginDictationField(first);
        await Task.Yield();
        Assert.Same(first, await Task.Run(() => TranscriptionRequestContext.DictationField));
        using (TranscriptionRequestContext.BeginDictationField(null))
            Assert.Null(TranscriptionRequestContext.DictationField);
        Assert.Same(first, TranscriptionRequestContext.DictationField);
        outer.Dispose();
        // A second dispose must not restore a reader a later scope set.
        var second = new FieldReader();
        using (TranscriptionRequestContext.BeginDictationField(second))
        {
            outer.Dispose();
            Assert.Same(second, TranscriptionRequestContext.DictationField);
        }
        Assert.Null(TranscriptionRequestContext.DictationField);
    }

    private sealed class FieldReader : IDictationFieldReader
    {
        public Task<DictationFieldContext?> ReadAsync(int maximumCharacters, CancellationToken ct) =>
            Task.FromResult<DictationFieldContext?>(null);
    }

    [Fact]
    public void UndefinedPurposesAreRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => TranscriptionRequestContext.Begin((TranscriptionPurpose)7));
}
