using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Gemini;

internal static class GeminiTranscriptionClient
{
    private const string AudioMimeType = "audio/wav";

    /// <summary>
    /// The largest WAV sent inline. Google caps a request with inline data at 20 MB in total, and base64
    /// adds a third: 14 MB of audio (about 7 minutes of 16 kHz mono PCM) leaves room for the rest of the
    /// request. Longer recordings go through the Files API.
    /// </summary>
    internal const int MaxInlineAudioBytes = 14_000_000;

    /// <summary>
    /// Creates a stateless transcription interaction. Audio up to <paramref name="maxInlineAudioBytes"/>
    /// travels inline in that request; larger audio is uploaded first and the upload is deleted afterwards.
    /// </summary>
    public static async Task<PluginTranscriptionResult> TranscribeAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string modelId,
        byte[] wavAudio,
        IReadOnlyList<string> languageHints,
        IReadOnlyList<string> customVocabulary,
        GeminiTranscriptionMode mode,
        Action<PluginLogLevel, string>? log,
        CancellationToken ct,
        int maxInlineAudioBytes = MaxInlineAudioBytes)
    {
        if (wavAudio.Length == 0)
        {
            throw new PluginRequestException(
                "Audio is empty.",
                PluginRequestFailureKind.InvalidRequest);
        }

        if (wavAudio.Length <= maxInlineAudioBytes)
        {
            return await CreateInteractionAsync(
                httpClient,
                baseUrl,
                apiKey,
                CreateInteractionPayload(
                    modelId,
                    GeminiAudioInput.Inline(wavAudio),
                    languageHints,
                    customVocabulary,
                    mode),
                wavAudio,
                ct);
        }

        // The Files API accepts a caller-provided immutable resource name. Keep it even
        // if finalize succeeds but its metadata is missing, malformed, or times out.
        var fileName = "files/tw-" + Guid.NewGuid().ToString("N");
        string? cleanupName = null;
        var succeeded = false;
        try
        {
            var uploadedFile = await UploadAudioAsync(httpClient, baseUrl, apiKey, wavAudio,
                fileName, () => cleanupName = fileName, ct);
            ct.ThrowIfCancellationRequested();
            var result = await CreateInteractionAsync(
                httpClient,
                baseUrl,
                apiKey,
                CreateInteractionPayload(
                    modelId,
                    GeminiAudioInput.Uploaded(uploadedFile.Uri),
                    languageHints,
                    customVocabulary,
                    mode),
                wavAudio,
                ct);
            succeeded = true;
            return result;
        }
        finally
        {
            // The text does not wait for the cleanup. A failed request still waits, so its upload is
            // gone before the caller sees the error.
            if (cleanupName is not null && succeeded)
                _ = Task.Run(() => DeleteUploadBestEffortAsync(httpClient, baseUrl, apiKey, cleanupName, log));
            else if (cleanupName is not null)
                await DeleteUploadBestEffortAsync(httpClient, baseUrl, apiKey, cleanupName, log);
        }
    }

    private static async Task<PluginTranscriptionResult> CreateInteractionAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string payload,
        byte[] wavAudio,
        CancellationToken ct)
    {
        using var request = GeminiPlugin.CreateNativeRequest(
            HttpMethod.Post,
            $"{baseUrl}/interactions",
            apiKey);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var response = await SendAsync(httpClient, request, ct);
        var json = await response.Content.ReadAsStringAsync(ct);
        return new PluginTranscriptionResult(
            ParseInteractionText(json),
            DetectedLanguage: null,
            CalculateWavDurationSeconds(wavAudio),
            NoSpeechProbability: null);
    }

    internal static string CreateInteractionPayload(
        string modelId,
        GeminiAudioInput audio,
        IReadOnlyList<string> languageHints,
        IReadOnlyList<string> customVocabulary,
        GeminiTranscriptionMode mode)
    {
        var transcriptionConfig = new Dictionary<string, object?>
        {
            ["language_codes"] = languageHints,
            ["mode"] = mode == GeminiTranscriptionMode.Smart
                ? "smart"
                : new Dictionary<string, object?> { ["type"] = "verbatim" },
        };
        if (customVocabulary.Count > 0)
            transcriptionConfig["custom_vocabulary"] = customVocabulary;

        var payload = new Dictionary<string, object?>
        {
            ["model"] = modelId,
            ["input"] = new object[]
            {
                audio.InlineWav is { } inlineWav
                    ? new Dictionary<string, object?>
                    {
                        ["type"] = "audio",
                        // byte[] goes through the base64 writer. A base64 string would
                        // pass the default encoder, which writes every '+' as \u002B.
                        ["data"] = inlineWav,
                        ["mime_type"] = AudioMimeType,
                    }
                    : new Dictionary<string, object?>
                    {
                        ["type"] = "audio",
                        ["uri"] = audio.FileUri,
                        ["mime_type"] = AudioMimeType,
                    }
            },
            ["generation_config"] = new Dictionary<string, object?>
            {
                ["transcription_config"] = transcriptionConfig,
            },
            ["store"] = false,
        };

        return JsonSerializer.Serialize(payload);
    }

    internal static string ParseInteractionText(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("status", out var statusElement)
                && statusElement.ValueKind == JsonValueKind.String
                && statusElement.GetString() is { } status
                && !status.Equals("completed", StringComparison.OrdinalIgnoreCase))
            {
                var failureKind = status.Equals("incomplete", StringComparison.OrdinalIgnoreCase)
                    ? PluginRequestFailureKind.OutputIncomplete
                    : PluginRequestFailureKind.ServerError;
                throw new PluginRequestException(
                    $"Gemini transcription interaction ended with status '{status}'.",
                    failureKind);
            }

            if (TryGetString(root, "output_text", out var outputText) && !string.IsNullOrWhiteSpace(outputText))
                return outputText.Trim();

            if ((!root.TryGetProperty("steps", out var steps) && !root.TryGetProperty("outputs", out steps))
                || steps.ValueKind != JsonValueKind.Array)
            {
                throw new PluginRequestException(
                    "Gemini returned a transcription response without output steps.",
                    PluginRequestFailureKind.EmptyResponse);
            }

            foreach (var step in steps.EnumerateArray().Reverse())
            {
                if ((TryGetString(step, "type", out var type) && !type.Equals("model_output", StringComparison.OrdinalIgnoreCase))
                    || !step.TryGetProperty("content", out var content)
                    || content.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var parts = content
                    .EnumerateArray()
                    .Where(part => !TryGetString(part, "type", out var contentType)
                        || contentType.Equals("text", StringComparison.OrdinalIgnoreCase))
                    .Select(part => TryGetString(part, "text", out var text) ? text : null)
                    .Where(text => !string.IsNullOrWhiteSpace(text))
                    .ToList();
                if (parts.Count > 0)
                    return string.Concat(parts).Trim();
            }
        }
        catch (PluginRequestException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new PluginRequestException(
                "Gemini returned a malformed transcription response.",
                PluginRequestFailureKind.EmptyResponse,
                innerException: ex);
        }

        throw new PluginRequestException(
            "Gemini returned an empty transcription.",
            PluginRequestFailureKind.EmptyResponse);
    }

    internal static double CalculateWavDurationSeconds(byte[] wavAudio)
    {
        if (wavAudio.Length < 12
            || Encoding.ASCII.GetString(wavAudio, 0, 4) != "RIFF"
            || Encoding.ASCII.GetString(wavAudio, 8, 4) != "WAVE")
        {
            return 0;
        }

        var byteRate = 0;
        var dataSize = 0;
        for (var offset = 12; offset <= wavAudio.Length - 8;)
        {
            var chunkId = Encoding.ASCII.GetString(wavAudio, offset, 4);
            var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(wavAudio.AsSpan(offset + 4, 4));
            if (chunkSize < 0)
                break;

            var dataStart = offset + 8;
            if (chunkId == "fmt " && chunkSize >= 12 && dataStart <= wavAudio.Length - 12)
                byteRate = BinaryPrimitives.ReadInt32LittleEndian(wavAudio.AsSpan(dataStart + 8, 4));
            else if (chunkId == "data")
                dataSize = Math.Min(chunkSize, Math.Max(0, wavAudio.Length - dataStart));

            var paddedChunkSize = (long)chunkSize + (chunkSize & 1);
            if (paddedChunkSize > wavAudio.Length - (long)dataStart)
                break;
            offset = dataStart + (int)paddedChunkSize;
        }

        return byteRate > 0 && dataSize > 0
            ? dataSize / (double)byteRate
            : 0;
    }

    private static async Task<GeminiUploadedFile> UploadAudioAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        byte[] wavAudio,
        string fileName,
        Action uploadStarted,
        CancellationToken ct)
    {
        var uploadBaseUrl = baseUrl.Replace(
            "/v1beta",
            "/upload/v1beta",
            StringComparison.OrdinalIgnoreCase);
        using var startRequest = GeminiPlugin.CreateNativeRequest(
            HttpMethod.Post,
            $"{uploadBaseUrl}/files",
            apiKey);
        startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Protocol", "resumable");
        startRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "start");
        startRequest.Headers.TryAddWithoutValidation(
            "X-Goog-Upload-Header-Content-Length",
            wavAudio.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        startRequest.Headers.TryAddWithoutValidation(
            "X-Goog-Upload-Header-Content-Type",
            AudioMimeType);
        startRequest.Content = new StringContent(
            JsonSerializer.Serialize(new { file = new { name = fileName, display_name = "typewhisper-audio.wav" } }),
            Encoding.UTF8,
            "application/json");

        using var startResponse = await SendAsync(httpClient, startRequest, ct);
        uploadStarted();
        if (!startResponse.Headers.TryGetValues("X-Goog-Upload-URL", out var uploadUrls)
            || uploadUrls.FirstOrDefault() is not { } uploadUrl
            || string.IsNullOrWhiteSpace(uploadUrl))
        {
            throw new PluginRequestException(
                "Gemini did not return an upload URL.",
                PluginRequestFailureKind.EmptyResponse);
        }

        if (!Uri.TryCreate(uploadUrl, UriKind.Absolute, out var uploadUri) || uploadUri.Scheme != Uri.UriSchemeHttps
            || uploadUri.Host != new Uri(baseUrl).Host || !string.IsNullOrEmpty(uploadUri.UserInfo))
            throw new PluginRequestException("Gemini returned an invalid upload URL.", PluginRequestFailureKind.OutputIncomplete);
        using var uploadRequest = new HttpRequestMessage(HttpMethod.Post, uploadUri);
        uploadRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Offset", "0");
        uploadRequest.Headers.TryAddWithoutValidation("X-Goog-Upload-Command", "upload, finalize");
        uploadRequest.Content = new ByteArrayContent(wavAudio);
        uploadRequest.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(AudioMimeType);

        using var uploadResponse = await SendAsync(httpClient, uploadRequest, ct, HttpCompletionOption.ResponseHeadersRead);
        // Once the upload succeeds, obtain its cleanup identity even if the caller cancels.
        using var metadataDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string json;
        try { json = await uploadResponse.Content.ReadAsStringAsync(metadataDeadline.Token); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && metadataDeadline.IsCancellationRequested)
        {
            throw new PluginRequestException("Gemini upload metadata request timed out.",
                PluginRequestFailureKind.Timeout, innerException: ex);
        }
        var file = ParseUploadedFile(json);
        if (!string.Equals(file.Name, fileName, StringComparison.Ordinal))
            throw new PluginRequestException("Gemini returned an unexpected upload identity.", PluginRequestFailureKind.OutputIncomplete);
        return file;
    }

    private static GeminiUploadedFile ParseUploadedFile(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("file", out var file)
                || !TryGetString(file, "name", out var name)
                || !TryGetString(file, "uri", out var uri)
                || string.IsNullOrWhiteSpace(name)
                || string.IsNullOrWhiteSpace(uri)
                || !System.Text.RegularExpressions.Regex.IsMatch(name, @"\Afiles/[A-Za-z0-9_-]+\z"))
            {
                throw new PluginRequestException(
                    "Gemini returned incomplete uploaded-file metadata.",
                    PluginRequestFailureKind.EmptyResponse);
            }

            return new GeminiUploadedFile(name, uri);
        }
        catch (PluginRequestException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new PluginRequestException(
                "Gemini returned malformed uploaded-file metadata.",
                PluginRequestFailureKind.EmptyResponse,
                innerException: ex);
        }
    }

    private static async Task DeleteUploadBestEffortAsync(
        HttpClient httpClient,
        string baseUrl,
        string apiKey,
        string fileName,
        Action<PluginLogLevel, string>? log)
    {
        using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            using var request = GeminiPlugin.CreateNativeRequest(
                HttpMethod.Delete,
                $"{baseUrl}/{fileName.TrimStart('/')}",
                apiKey);
            using var response = await httpClient.SendAsync(request, cleanupCts.Token);
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound)
            {
                log?.Invoke(
                    PluginLogLevel.Warning,
                    $"Could not delete Gemini audio upload (HTTP {(int)response.StatusCode}).");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            log?.Invoke(
                PluginLogLevel.Warning,
                $"Could not delete Gemini audio upload ({ex.GetType().Name}).");
        }
    }

    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient httpClient,
        HttpRequestMessage request,
        CancellationToken ct,
        HttpCompletionOption completionOption = HttpCompletionOption.ResponseContentRead)
    {
        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, completionOption, ct);
        }
        catch (HttpRequestException ex)
        {
            ct.ThrowIfCancellationRequested();
            throw new PluginRequestException(
                $"Network error: {ex.Message}",
                PluginRequestFailureKind.Network,
                innerException: ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PluginRequestException(
                "Gemini API request timed out.",
                PluginRequestFailureKind.Timeout,
                innerException: ex);
        }

        if (response.IsSuccessStatusCode)
            return response;

        using (response)
        {
            var statusCode = (int)response.StatusCode;
            var retryAfter = response.Headers.RetryAfter?.Delta;
            if (retryAfter is null && response.Headers.RetryAfter?.Date is { } retryAt)
                retryAfter = retryAt - DateTimeOffset.UtcNow;

            var errorBody = await response.Content.ReadAsStringAsync(ct);

            var failureKind = statusCode switch
            {
                401 => PluginRequestFailureKind.Authentication,
                403 => PluginRequestFailureKind.Permission,
                408 => PluginRequestFailureKind.Timeout,
                413 => PluginRequestFailureKind.RequestTooLarge,
                429 => PluginRequestFailureKind.RateLimit,
                >= 500 and <= 599 => PluginRequestFailureKind.ServerError,
                >= 400 and <= 499 => PluginRequestFailureKind.InvalidRequest,
                _ => PluginRequestFailureKind.Unknown,
            };
            var message = statusCode switch
            {
                401 => "Invalid Gemini API key",
                429 => "Gemini rate limit reached, please wait",
                _ => $"Gemini API error {statusCode}: {OpenAiApiHelper.ExtractErrorMessage(errorBody)}",
            };
            throw new PluginRequestException(message, failureKind, statusCode, retryAfter);
        }
    }

    private static bool TryGetString(JsonElement element, string propertyName, out string value)
    {
        value = "";
        if (!element.TryGetProperty(propertyName, out var property)
            || property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString() ?? "";
        return true;
    }

    private sealed record GeminiUploadedFile(string Name, string Uri);
}

/// <summary>Audio for an interaction: either the WAV itself or the URI of its upload.</summary>
internal sealed record GeminiAudioInput(byte[]? InlineWav, string? FileUri)
{
    public static GeminiAudioInput Inline(byte[] wav) => new(wav, null);

    public static GeminiAudioInput Uploaded(string fileUri) => new(null, fileUri);
}
