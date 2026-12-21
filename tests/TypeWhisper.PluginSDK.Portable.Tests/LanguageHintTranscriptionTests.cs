using Moq;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

public sealed class LanguageHintTranscriptionTests
{
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, "fr", false)]
    public async Task CapabilityAndExplicitLanguageDetermineInvocation(bool capability, string? language, bool hints)
    {
        var engine = new Mock<ITranscriptionEnginePlugin>();
        engine.SetupGet(e => e.SupportsLanguageHints).Returns(capability);
        engine.SetupGet(e => e.SupportedLanguages).Returns(["de", "en", "fr"]);
        var response = new PluginTranscriptionResult("Hello", "en", 1, 0.2f);
        string[] preferred = ["de", "en"];
        byte[] wav = [1, 2];
        engine.Setup(e => e.TranscribeWithLanguageHintsAsync(wav, preferred, false, null, default)).ReturnsAsync(response);
        engine.Setup(e => e.TranscribeAsync(wav, language, false, null, default)).ReturnsAsync(response);
        var actual = await LanguageHintTranscription.DecodeAsync(engine.Object, new float[1], () => wav, language, preferred, false, default);
        Assert.Same(response, actual);
        engine.Verify(e => e.TranscribeWithLanguageHintsAsync(wav, preferred, false, null, default), hints ? Times.Once() : Times.Never());
        engine.Verify(e => e.TranscribeAsync(wav, language, false, null, default), hints ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DictionaryPromptReachesOnlyCapableProvidersInBothWavPaths(bool dictionary, bool hints)
    {
        var engine = new Mock<ITranscriptionEnginePlugin>();
        engine.SetupGet(e => e.SupportsDictionaryTerms).Returns(dictionary);
        engine.SetupGet(e => e.SupportsLanguageHints).Returns(hints);
        engine.SetupGet(e => e.SupportedLanguages).Returns([]);
        var prompt = dictionary ? "TypeWhisper, Grüße" : null;
        byte[] wav = [1]; string[] preferred = ["de", "en"];
        var response = new PluginTranscriptionResult("Hello", "en", 1, null);
        engine.Setup(e => e.TranscribeAsync(wav, null, false, prompt, default)).ReturnsAsync(response);
        engine.Setup(e => e.TranscribeWithLanguageHintsAsync(wav, preferred, false, prompt, default)).ReturnsAsync(response);
        Assert.Same(response, await LanguageHintTranscription.DecodeAsync(engine.Object, ReadOnlyMemory<float>.Empty, () => wav,
            null, preferred, false, default, ["TypeWhisper", "Grüße"]));
        engine.Verify(e => e.TranscribeAsync(wav, null, false, prompt, default), hints ? Times.Never() : Times.Once());
        engine.Verify(e => e.TranscribeWithLanguageHintsAsync(wav, preferred, false, prompt, default), hints ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DictionaryBudgetIsAppliedBeforeEitherWavRequest(bool hints)
    {
        var engine = new Mock<ITranscriptionEnginePlugin>();
        engine.SetupGet(e => e.SupportsDictionaryTerms).Returns(true);
        engine.SetupGet(e => e.DictionaryTermsBudget).Returns(new DictionaryTermsBudget(MaxTotalChars: 6));
        engine.SetupGet(e => e.SupportsLanguageHints).Returns(hints);
        engine.SetupGet(e => e.SupportedLanguages).Returns([]);
        byte[] wav = [1]; string[] preferred = ["de"];
        var response = new PluginTranscriptionResult("AA BB", "de", 1, null);
        engine.Setup(e => e.TranscribeAsync(wav, null, false, "AA, BB", default)).ReturnsAsync(response);
        engine.Setup(e => e.TranscribeWithLanguageHintsAsync(wav, preferred, false, "AA, BB", default)).ReturnsAsync(response);
        Assert.Same(response, await LanguageHintTranscription.DecodeAsync(engine.Object, ReadOnlyMemory<float>.Empty,
            () => wav, null, preferred, false, default, ["AA", "BB", "CC"]));
    }

    [Fact]
    public async Task UnsupportedPcmKeepsOriginalSamplesAndDoesNotEncodeOrForceFirstHint()
    {
        var engine = new Mock<IPcmTranscriptionEnginePlugin>();
        float[] samples = [0.123456f];
        var result = new PluginTranscriptionResult("Hallo", "de", 1, null);
        engine.Setup(e => e.TranscribePcmAsync(samples, null, false, default)).ReturnsAsync(result);
        Assert.Same(result, await LanguageHintTranscription.DecodeAsync(engine.Object, samples,
            () => throw new InvalidOperationException("Must not encode PCM"), null, ["en", "de"], false, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DictionaryPromptReachesOnlyCapablePcmEngines(bool dictionary)
    {
        var engine = new Mock<IPcmTranscriptionEnginePlugin>();
        engine.SetupGet(e => e.SupportsDictionaryTerms).Returns(dictionary);
        engine.SetupGet(e => e.DictionaryTermsBudget).Returns(new DictionaryTermsBudget(MaxTotalChars: 6));
        float[] samples = [0.5f];
        var result = new PluginTranscriptionResult("AA BB", "de", 1, null);
        engine.Setup(e => e.TranscribePcmAsync(samples, "de", false, default)).ReturnsAsync(result);
        engine.Setup(e => e.TranscribePcmWithPromptAsync(samples, "de", false, "AA, BB", default)).ReturnsAsync(result);
        Assert.Same(result, await LanguageHintTranscription.DecodeAsync(engine.Object, samples,
            () => throw new InvalidOperationException("Must not encode PCM"), "de", [], false, default, ["AA", "BB", "CC"]));
        engine.Verify(e => e.TranscribePcmWithPromptAsync(samples, "de", false, "AA, BB", default), dictionary ? Times.Once() : Times.Never());
        engine.Verify(e => e.TranscribePcmAsync(samples, "de", false, default), dictionary ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task PcmEnginesWithoutThePromptMemberKeepTheirPcmBehavior()
    {
        var engine = new Mock<IPcmTranscriptionEnginePlugin> { CallBase = true };
        float[] samples = [0.5f];
        var result = new PluginTranscriptionResult("Hallo", "de", 1, null);
        engine.Setup(e => e.TranscribePcmAsync(samples, "de", false, default)).ReturnsAsync(result);
        Assert.Same(result, await engine.Object.TranscribePcmWithPromptAsync(samples, "de", false, "TypeWhisper", default));
    }

    [Fact]
    public async Task CapablePcmUsesExplicitWavHintsContract()
    {
        var engine = new Mock<IPcmTranscriptionEnginePlugin>();
        engine.SetupGet(e => e.SupportsLanguageHints).Returns(true);
        engine.SetupGet(e => e.SupportedLanguages).Returns([]);
        string[] hints = ["de", "en"]; byte[] wav = [1];
        var result = new PluginTranscriptionResult("Hallo", "de", 1, null);
        engine.Setup(e => e.TranscribeWithLanguageHintsAsync(wav, hints, false, null, default)).ReturnsAsync(result);
        Assert.Same(result, await LanguageHintTranscription.DecodeAsync(engine.Object, new float[1], () => wav, null, hints, false, default));
        engine.Verify(e => e.TranscribePcmAsync(It.IsAny<ReadOnlyMemory<float>>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("TypeWhisper")]
    public async Task CapablePcmEnginesGetEveryLanguageWithTheOriginalSamples(string? term)
    {
        var engine = new Mock<IPcmTranscriptionEnginePlugin>();
        engine.SetupGet(e => e.SupportsPcmLanguageHints).Returns(true);
        engine.SetupGet(e => e.SupportsDictionaryTerms).Returns(true);
        engine.SetupGet(e => e.SupportedLanguages).Returns(["en", "de", "fr"]);
        float[] samples = [0.5f]; string[] hints = ["fr", "de", "en"];
        var result = new PluginTranscriptionResult("Hallo", "de", 1, null);
        engine.Setup(e => e.TranscribePcmWithLanguageHintsAsync(samples, hints, false, term, default)).ReturnsAsync(result);
        Assert.True(LanguageHintTranscription.AcceptsLanguageHints(engine.Object));
        Assert.Same(result, await LanguageHintTranscription.DecodeAsync(engine.Object, samples,
            () => throw new InvalidOperationException("Must not encode PCM"), null, hints, false, default, term is null ? null : [term]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("TypeWhisper")]
    public async Task PcmEnginesWithoutTheLanguageHintMemberUseTheFirstLanguage(string? prompt)
    {
        var engine = new Mock<IPcmTranscriptionEnginePlugin> { CallBase = true };
        float[] samples = [0.5f];
        var result = new PluginTranscriptionResult("Hallo", "de", 1, null);
        engine.Setup(e => e.TranscribePcmAsync(samples, "de", false, default)).ReturnsAsync(result);
        Assert.False(LanguageHintTranscription.AcceptsLanguageHints(engine.Object));
        Assert.Same(result, await engine.Object.TranscribePcmWithLanguageHintsAsync(samples, ["de", "en"], false, prompt, default));
    }

    [Fact]
    public async Task UnsupportedHintIsRejectedBeforeAudioEncoding()
    {
        var engine = new Mock<ITranscriptionEnginePlugin>();
        engine.SetupGet(e => e.SupportsLanguageHints).Returns(true);
        engine.SetupGet(e => e.SupportedLanguages).Returns(["en"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => LanguageHintTranscription.DecodeAsync(engine.Object, new float[1],
            () => throw new Exception("Must not encode"), null, ["de"], false, default));
    }
}
