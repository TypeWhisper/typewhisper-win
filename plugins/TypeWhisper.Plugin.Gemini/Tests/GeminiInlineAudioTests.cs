using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using TypeWhisper.Plugin.Gemini;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginSystem.Tests;

public sealed partial class GeminiPluginTests
{
    private const string CompletedInteraction = """
        {"status":"completed","steps":[{"type":"model_output","content":[{"type":"text","text":"Hallo Welt"}]}]}
        """;

    [Fact]
    public async Task TranscribeSendsShortRecordingsInlineWithoutUploadOrDelete()
    {
        var wav = CreatePcm16Wav();
        string? interactionBody = null;
        var requests = new ConcurrentQueue<string>();
        using var http = new HttpClient(new CapturingHandler((request, body) =>
        {
            requests.Enqueue($"{request.Method} {request.RequestUri!.AbsolutePath}");
            Assert.Equal("/v1beta/interactions", request.RequestUri.AbsolutePath);
            Assert.Equal("gemini-key", Assert.Single(request.Headers.GetValues("x-goog-api-key")));
            interactionBody = body;
            return JsonResponse(CompletedInteraction);
        }));
        var host = new TestPluginHostServices();
        host.Secrets["api-key"] = "gemini-key";
        using var plugin = new GeminiPlugin(http);
        await plugin.ActivateAsync(host);

        var result = await plugin.TranscribeWithLanguageHintsAsync(wav, ["de"], false, "TypeWhisper", default);

        Assert.Equal("Hallo Welt", result.Text);
        Assert.Equal(1, result.DurationSeconds, precision: 3);
        Assert.Equal(["POST /v1beta/interactions"], requests.ToArray());
        using var payload = JsonDocument.Parse(interactionBody!);
        var root = payload.RootElement;
        Assert.Equal("gemini-transcribe-1", root.GetProperty("model").GetString());
        Assert.False(root.GetProperty("store").GetBoolean());
        var audio = Assert.Single(root.GetProperty("input").EnumerateArray().ToArray());
        Assert.Equal("audio", audio.GetProperty("type").GetString());
        Assert.Equal("audio/wav", audio.GetProperty("mime_type").GetString());
        Assert.Equal(wav, Convert.FromBase64String(audio.GetProperty("data").GetString()!));
        Assert.False(audio.TryGetProperty("uri", out _));
        var config = root.GetProperty("generation_config").GetProperty("transcription_config");
        Assert.Equal(["de-DE"], config.GetProperty("language_codes").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(["TypeWhisper"], config.GetProperty("custom_vocabulary").EnumerateArray().Select(value => value.GetString()));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task TranscribeUploadsOnlyAudioAboveTheInlineLimit(int extraBytes, bool uploads)
    {
        var wav = CreatePcm16Wav();
        var paths = new ConcurrentQueue<string>();
        using var http = new HttpClient(UploadingHandler(paths));

        await GeminiTranscriptionClient.TranscribeAsync(http, "https://generativelanguage.googleapis.com/v1beta",
            "fixture", "gemini-transcribe-1", wav, [], [], GeminiTranscriptionMode.Smart, null, default,
            maxInlineAudioBytes: wav.Length - extraBytes);

        Assert.Equal(uploads, paths.Contains("/upload/v1beta/files"));
        Assert.Contains("/v1beta/interactions", paths);
    }

    [Fact]
    public async Task TranscribeReturnsTheTextBeforeTheUploadIsDeleted()
    {
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleteFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paths = new ConcurrentQueue<string>();
        using var http = new HttpClient(UploadingHandler(paths, async () =>
        {
            deleteStarted.TrySetResult();
            await releaseDelete.Task;
            deleteFinished.TrySetResult();
        }));

        var result = await GeminiTranscriptionClient.TranscribeAsync(http, "https://generativelanguage.googleapis.com/v1beta",
            "fixture", "gemini-transcribe-1", CreatePcm16Wav(), [], [], GeminiTranscriptionMode.Smart, null, default,
            maxInlineAudioBytes: 0).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("Hallo Welt", result.Text);
        await deleteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(deleteFinished.Task.IsCompleted);
        releaseDelete.SetResult();
        await deleteFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void InlineLimitKeepsTheSerializedRequestBelowGooglesTwentyMegabyteCap()
    {
        // FB EF BE encodes to "++++", the worst case if '+' were escaped as \u002B.
        var wav = new byte[GeminiTranscriptionClient.MaxInlineAudioBytes];
        for (var i = 0; i < wav.Length; i++)
            wav[i] = (i % 3) switch { 0 => 0xFB, 1 => 0xEF, _ => 0xBE };

        var payload = GeminiTranscriptionClient.CreateInteractionPayload(
            "gemini-transcribe-1",
            GeminiAudioInput.Inline(wav),
            ["de-DE"],
            ["TypeWhisper"],
            GeminiTranscriptionMode.Verbatim);

        Assert.True(Encoding.UTF8.GetByteCount(payload) < 20_000_000);
        Assert.DoesNotContain("\\u002B", payload, StringComparison.Ordinal);
        using var document = JsonDocument.Parse(payload);
        var data = document.RootElement.GetProperty("input")[0].GetProperty("data").GetString()!;
        Assert.Equal(wav, Convert.FromBase64String(data));
        Assert.True(GeminiTranscriptionClient.MaxInlineAudioBytes > 16_000 * 2 * 60 * 5);
    }

    /// <summary>Answers the Files API upload, the interaction and the delete like Gemini does.</summary>
    private static CapturingHandler UploadingHandler(ConcurrentQueue<string> paths, Func<Task>? onDelete = null)
    {
        string? uploadedName = null;
        return new CapturingHandler((request, body) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Enqueue(path);
            if (request.Method == HttpMethod.Delete)
            {
                Assert.Equal("/v1beta/" + uploadedName, path);
                onDelete?.Invoke().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (path == "/upload/v1beta/files")
            {
                using var metadata = JsonDocument.Parse(body!);
                uploadedName = metadata.RootElement.GetProperty("file").GetProperty("name").GetString();
                var started = new HttpResponseMessage(HttpStatusCode.OK);
                started.Headers.Add("X-Goog-Upload-URL", "https://generativelanguage.googleapis.com/upload/session");
                return started;
            }

            if (path == "/upload/session")
            {
                return JsonResponse(JsonSerializer.Serialize(new
                {
                    file = new { name = uploadedName, uri = "https://generativelanguage.googleapis.com/v1beta/" + uploadedName },
                }));
            }

            Assert.Equal("/v1beta/interactions", path);
            using (var interaction = JsonDocument.Parse(body!))
            {
                var audio = interaction.RootElement.GetProperty("input")[0];
                Assert.Equal(uploadedName is not null, audio.TryGetProperty("uri", out _));
                Assert.Equal(uploadedName is null, audio.TryGetProperty("data", out _));
            }

            return JsonResponse(CompletedInteraction);
        });
    }
}
