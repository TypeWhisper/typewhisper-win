using System.Net;
using System.Security.Cryptography;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Diarization.Nemotron.Tests;

public sealed class VoicePrintsTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "nemotron-voices-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { /* Nothing was written, or Windows still holds a file. */ }
        catch (UnauthorizedAccessException) { /* Left in the temporary folder. */ }
    }

    // A tone under a rising one, so that every band changes over time.
    private static float[] Tones(int samples) => Enumerable.Range(0, samples).Select(n =>
        (float)((0.3 * Math.Sin(2 * Math.PI * 220 * n / 16000)) + (0.1 * Math.Sin(2 * Math.PI * (500 + (n / 16.0)) * n / 16000)))).ToArray();

    [Fact]
    public void FeaturesMatchKaldi()
    {
        var features = VoiceFeatures.Compute(Tones(8000));

        Assert.Equal(48 * VoiceFeatures.Mels, features.Length);
        // From kaldi-native-fbank 1.x with 80 bands, a Hamming window, no dither and only whole frames.
        foreach (var (frame, band, expected) in new[] { (0, 0, 1.5451), (0, 10, -0.0049), (10, 25, -1.0813), (24, 40, -0.3290), (47, 79, 0.4725), (33, 60, -0.4684) })
            Assert.Equal(expected, features[(frame * VoiceFeatures.Mels) + band], 0.002);
    }

    [Fact]
    public void SpeechShorterThanAFrameHasNoFeatures()
    {
        Assert.Empty(VoiceFeatures.Compute(new float[399]));
        Assert.Equal(VoiceFeatures.Mels, VoiceFeatures.Compute(new float[400]).Length);
    }

    [Fact]
    public void OnlyStretchesWithOneSpeakerDescribeAVoice()
    {
        var pieces = VoicePrints.Pieces([new("S1", 0, 5), new("S2", 4, 8), new("S1", 10, 10.5), new("S3", 4.2, 4.8), new("S2", 20, 45)], 40);

        Assert.Equal([(0, 4)], pieces["S1"]);
        Assert.Equal([(5, 8), (20, 30), (30, 40)], pieces["S2"]);
        Assert.False(pieces.ContainsKey("S3"));
    }

    [Fact]
    public void TurnsOfOneSpeakerThatTouchBelongTogether() =>
        Assert.Equal([(1, 2.4)], VoicePrints.Pieces([new("S1", 1, 1.7), new("S1", 1.7, 2.4)], 60)["S1"]);

    [Fact]
    public void LongRecordingsAreDescribedFromAllTheirParts()
    {
        var pieces = VoicePrints.Pieces([new("S1", 0, 3600)], 3600)["S1"];

        Assert.InRange(pieces.Sum(piece => piece.End - piece.Start), 160, VoicePrints.EnoughSeconds + VoicePrints.LongestPieceSeconds);
        Assert.InRange(pieces[0].Start, 0, 300);
        Assert.InRange(pieces[^1].Start, 3200, 3600);
    }

    [Fact]
    public void APrintIsTheWeightedMeanAtLengthOne()
    {
        // The first piece says (3, 0), the second one (0, 5): both count by their duration, not by their size.
        var prints = VoicePrints.Describe(new Scripted(length => length == 48000 ? [3, 0] : [0, 5]), new float[160000],
            [new("S1", 0, 3), new("S2", 3, 4), new("S1", 5, 9)], null, default);

        Assert.Equal([0.6f, 0.8f], prints["S1"], (a, b) => Math.Abs(a - b) < 1e-5);
        Assert.Equal([0f, 1f], prints["S2"]);
    }

    [Fact]
    public void APrintWithoutAValueIsLeftOut() =>
        Assert.Empty(VoicePrints.Describe(new Scripted(_ => [float.NaN, 1]), new float[160000], [new("S1", 0, 3)], null, default));

    [Fact]
    public async Task VoicesNeedTheirOwnModelAndGoWithTheOthers()
    {
        var content = RandomNumberGenerator.GetBytes(2048);
        var file = new NemotronModelFile("voxceleb_resnet34_LM.onnx", "https://huggingface.co/test/voices.onnx", content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));
        string? opened = null;
        using var http = new HttpClient(new Served(content));
        using var plugin = new NemotronDiarizationPlugin(http, [file], path => { opened = path; return new Scripted(_ => [1, 0]); });
        var host = new VocabularyHostServices(Path.Join(_root, "data"));
        await plugin.ActivateAsync(host);
        IAudioDiarizationProvider provider = plugin;
        var request = new PluginDiarizationRequest(new float[160000]);

        Assert.False(provider.IsSpeakerVoiceModelInstalled);
        Assert.Equal(PluginDiarizationFailureKind.ModelsNotInstalled,
            (await Assert.ThrowsAsync<PluginDiarizationException>(() => provider.DescribeSpeakerVoicesAsync(request, [new("S1", 0, 3)], null, default))).FailureKind);

        await provider.PrepareSpeakerVoiceModelAsync(null, default);
        Assert.True(provider.IsSpeakerVoiceModelInstalled);
        Assert.False(provider.AreDiarizationModelsInstalled);
        Assert.Equal([1f, 0f], (await provider.DescribeSpeakerVoicesAsync(request, [new("S1", 0, 3)], null, default))["S1"]);
        Assert.True(File.Exists(opened));

        await provider.DeleteDiarizationModelsAsync(default);
        Assert.False(provider.IsSpeakerVoiceModelInstalled);
        Assert.False(File.Exists(opened));
    }

    private sealed class Scripted(Func<int, float[]> print) : IVoicePrintModel
    {
        public float[] Print(ReadOnlySpan<float> samples, CancellationToken cancellationToken) => print(samples.Length);
    }

    private sealed class Served(byte[] content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new ByteArrayContent(content) });
    }
}
