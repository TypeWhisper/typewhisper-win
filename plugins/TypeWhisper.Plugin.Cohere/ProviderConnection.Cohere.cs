using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Helpers;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.Plugin.Shared;

// Cohere part of the connection; the shared core is linked from plugins/shared/ProviderConnection.cs.
internal sealed partial class ProviderConnection
{
    private static partial string NormalizeLanguage(string language) => language;
    private static partial IEnumerable<string> ParseTerms(string? prompt) =>
        prompt?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
    /// <summary>The <c>language</c> value that lets Cohere Transcribe 2 and 2 Nano detect the language.</summary>
    internal const string AutoLanguage = "auto";
    /// <summary>Saved value that records the 1.2.0 model migration; not a setting, so the settings page never shows or writes it.</summary>
    internal const string ModelMigrationKey = "modelMigration";
    internal const string ModelMigrationVersion = "1.2.0";
    /// <summary>
    /// Once per saved configuration, moves a model saved by a version before 1.2.0 from <paramref name="retired"/> to
    /// <paramref name="replacement"/>. Every configuration this version writes carries the marker, so a model chosen after
    /// the update stays. Only a configuration that needs the move is written here; otherwise the marker waits in memory for
    /// the next save, and a fresh installation writes nothing on start. A failed write keeps the move for this session and
    /// repeats it on the next start.
    /// </summary>
    internal async Task MigrateSavedModelAsync(string retired, string replacement)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var current = Volatile.Read(ref _configuration);
            if (Host is not { } host || current.Values.ContainsKey(ModelMigrationKey)) return;
            var values = new Dictionary<string, string>(current.Values) { [ModelMigrationKey] = ModelMigrationVersion };
            var moves = current.Values.GetValueOrDefault("model") == retired;
            if (moves) values["model"] = replacement;
            var next = current with { Values = values };
            if (moves)
            {
                try { host.SetSetting("configuration", next); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { host.Log(PluginLogLevel.Warning, "The Cohere transcription model could not be moved to Cohere Transcribe 2 in the saved settings; it moves again on the next start."); }
            }
            _configuration = next;
        }
        finally { _gate.Release(); }
    }
    internal async Task<PluginTranscriptionResult> MultipartAsync(string url, string model, byte[] audio, string language,
        string? prompt, CancellationToken ct, string? key = null, string fileField = "file", bool wordTimestamps = false)
    {
        using var request = Request(HttpMethod.Post, url, key);
        using var form = new MultipartFormDataContent();
        foreach (var (name, value) in TranscriptionFields(model, language, wordTimestamps)) form.Add(new StringContent(value), name);
        if (!string.IsNullOrWhiteSpace(prompt)) form.Add(new StringContent(prompt), "prompt");
        // Cohere requires every scalar field before the file part.
        var file = new ByteArrayContent(audio); file.Headers.ContentType = new("audio/wav"); form.Add(file, fileField, "audio.wav");
        request.Content = form;
        using var document = await ReadAsync(request, ct);
        return TranscriptionResult(document.RootElement, language);
    }
    /// <summary>
    /// The scalar form fields in request order. Cohere requires <c>language</c>, gets the model's
    /// <c>transcript_mode</c> (<c>clean</c> only for Transcribe 2 and 2 Nano), takes word times only with
    /// <c>response_format=verbose_json</c>, and accepts only <c>word</c> as granularity.
    /// </summary>
    internal static IReadOnlyList<(string Name, string Value)> TranscriptionFields(string model, string language, bool wordTimestamps)
    {
        List<(string, string)> fields = [("model", model), ("language", language)];
        if (TypeWhisper.Plugin.Cohere.CohereModels.TranscriptMode(model) is { } mode) fields.Add(("transcript_mode", mode));
        if (wordTimestamps) { fields.Add(("response_format", "verbose_json")); fields.Add(("timestamp_granularities[]", "word")); }
        return fields;
    }
    /// <summary>
    /// Reads a plain or verbose_json answer. With <c>language=auto</c> Cohere reports no detected language, so none is
    /// reported; otherwise the answer's language or the requested one. Word times become token timings in seconds.
    /// </summary>
    internal static PluginTranscriptionResult TranscriptionResult(JsonElement root, string language)
    {
        var text = Text(root, "text") ?? throw InvalidResponse();
        var segments = new List<PluginTranscriptionSegment>(); float? noSpeech = null;
        if (root.TryGetProperty("segments", out var rawSegments) && rawSegments.ValueKind == JsonValueKind.Array)
        {
            foreach (var segment in rawSegments.EnumerateArray())
            {
                var start = Number(segment, "start"); var end = Number(segment, "end");
                if (end >= start && Text(segment, "text") is { } segmentText) segments.Add(new(segmentText, start, end));
                var probability = Number(segment, "no_speech_prob", -1);
                if (probability is >= 0 and <= 1) noSpeech = noSpeech is null ? (float)probability : Math.Min(noSpeech.Value, (float)probability);
            }
        }
        var detected = language == AutoLanguage ? null
            : Text(root, "language") is { Length: > 0 } reported && Language(reported) is { } code ? code : Language(language);
        return new(text.Trim(), detected, Seconds(root, "duration") ?? 0, noSpeech) { Segments = segments, TokenTimings = Words(root) };
    }
    internal static IReadOnlyList<VocabularyTokenTiming> Words(JsonElement root)
    {
        if (!root.TryGetProperty("words", out var words) || words.ValueKind != JsonValueKind.Array) return [];
        var result = new List<VocabularyTokenTiming>();
        foreach (var word in words.EnumerateArray())
        {
            // Skip a malformed word instead of failing the transcript: the text is complete without word times.
            if (Text(word, "word") is not { } text || string.IsNullOrWhiteSpace(text)) continue;
            if (Seconds(word, "start") is not { } start || Seconds(word, "end") is not { } end || end < start) continue;
            result.Add(new(text.Trim(), start, end));
        }
        return result;
    }
    // Cohere returns duration as a string ("3.779") and word times as numbers; accept both.
    private static double? Seconds(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value)) return null;
        double number;
        if (value.ValueKind == JsonValueKind.Number) { if (!value.TryGetDouble(out number)) return null; }
        else if (value.ValueKind != JsonValueKind.String
            || !double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return null;
        return double.IsFinite(number) && number >= 0 ? number : null;
    }
    internal static bool ValidModelId(string? model) => !string.IsNullOrWhiteSpace(model) && model.Length <= 256
        && !model.Any(character => char.IsWhiteSpace(character) || char.IsControl(character));
    internal async Task<string> ChatAsync(string url, string model, string system, string input, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!ValidModelId(model)) throw new ArgumentException("Invalid model ID.");
        var body = new Dictionary<string, object>
        {
            ["model"] = model, ["messages"] = new[] { new { role = "system", content = system }, new { role = "user", content = input } },
            ["max_tokens"] = Math.Min(8192, LlmOutputTokenBudget.CalculateWithReasoningReserve(system, input))
        };
        if (Get("temperatureMode", "providerDefault") == "custom")
        {
            if (!double.TryParse(Get("temperature", "0.3"), NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature)
                || !double.IsFinite(temperature) || temperature < 0 || temperature > 2)
                throw new PluginRequestException("The saved Cohere temperature must be a number from 0 to 2.", PluginRequestFailureKind.Configuration);
            body["temperature"] = temperature;
        }
        using var request = Request(HttpMethod.Post, url); request.Content = Json(body);
        using var document = await ReadAsync(request, ct); var root = document.RootElement;
        LlmResponseTruncationGuard.ThrowIfOpenAiChatCompletionTruncated(root, "Provider");
        var choices = Required(root, "choices", JsonValueKind.Array);
        if (choices.GetArrayLength() == 0 || Text(choices[0], "finish_reason") != "stop") throw InvalidResponse();
        return RequiredText(Required(choices[0], "message", JsonValueKind.Object), "content").Trim();
    }
}
