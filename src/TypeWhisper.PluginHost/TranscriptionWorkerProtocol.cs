using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using TypeWhisper.Core;
using TypeWhisper.Core.Models;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;

namespace TypeWhisper.PluginHost;

// One frame is an 8-byte little-endian prefix (header length, payload length), a UTF-8 JSON header
// and an optional binary payload. Audio travels as payload so it never passes through JSON, and the
// protocol uses its own pipe so native libraries writing to stdout or stderr cannot corrupt it.
internal static class TranscriptionWorkerProtocol
{
    internal const int Version = 1;
    internal const string ModelDownloadRefused = "model-download-refused";
    internal const string ConnectionFailed = "connection";
    // Responses carry the full result, including segments and token timings of long files, in the header.
    private const int MaximumHeaderBytes = 64 << 20;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static async Task WriteAsync(Stream stream, TranscriptionWorkerMessage message, ReadOnlyMemory<byte> payload, CancellationToken ct)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        // Checked before anything is written, so the stream stays usable for an error response.
        if (header.Length > MaximumHeaderBytes) throw new InvalidDataException("The transcription result is too large to return.");
        var prefix = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, header.Length);
        BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(4), payload.Length);
        await stream.WriteAsync(prefix, ct).ConfigureAwait(false);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty) await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Returns null at a clean end of stream; a frame cut short throws.</summary>
    internal static async Task<(TranscriptionWorkerMessage Message, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var prefix = new byte[8];
        var read = await stream.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < prefix.Length) throw new EndOfStreamException("The transcription worker closed the connection mid-frame.");
        var headerLength = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(4));
        if (headerLength is <= 0 or > MaximumHeaderBytes || payloadLength < 0)
            throw new InvalidDataException("The transcription worker sent an invalid frame.");
        var header = new byte[headerLength];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var payload = payloadLength == 0 ? [] : new byte[payloadLength];
        if (payloadLength > 0) await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        var message = JsonSerializer.Deserialize<TranscriptionWorkerMessage>(header, Json)
            ?? throw new InvalidDataException("The transcription worker sent an empty frame.");
        return (message, payload);
    }

    // Plugin exceptions keep their kind and message across the process boundary, because the host
    // shows the message and some callers distinguish unsupported requests from failures.
    internal static TranscriptionWorkerError ToError(Exception exception)
    {
        if (IsConnectionFailure(exception)) return new(ConnectionFailed, exception.Message) { HttpStatus = (int?)(exception as HttpRequestException)?.StatusCode };
        if (exception is OperationCanceledException) return new("canceled", exception.Message);
        if (AppControlBlock.Find(exception) is { } blocked) return new("app-control", Detail(blocked));
        if (MissingVisualCppRuntime.Find(exception) is { } failed) return new("missing-vc-runtime", Detail(failed));
        return new(KindOf(exception), exception.Message);

        // A file Windows did not load keeps the messages that name it, for the host's log (issue #823): the plugin's own
        // and, when the cause was found deeper in the chain, that one's too.
        string Detail(Exception cause) => ReferenceEquals(cause, exception) ? exception.Message : exception.Message + " " + cause.Message;
    }

    /// <summary>What the host logs for an error whose message for the user leaves out the plugin's own, which names the file.</summary>
    internal static string? LogText(TranscriptionWorkerError error) => error.Kind switch
    {
        "app-control" => "Windows App Control blocked a native file: " + error.Message,
        "missing-vc-runtime" => "The Visual C++ runtime is missing: " + error.Message,
        ConnectionFailed => "A download failed: " + error.Message,
        _ => null
    };

    // HttpClient reports its own time limit as a cancellation.
    private static bool IsConnectionFailure(Exception exception) => exception is HttpRequestException or SocketException or HttpIOException
        or IOException { InnerException: SocketException } or OperationCanceledException { InnerException: TimeoutException };

    private static string KindOf(Exception exception) => exception switch
    {
        ManagedPolicyDeniedException => ModelDownloadRefused,
        NotSupportedException => "not-supported",
        ArgumentException => "argument",
        FileNotFoundException or DirectoryNotFoundException => "file-not-found",
        InvalidDataException => "invalid-data",
        UnauthorizedAccessException => "unauthorized",
        IOException => "io",
        TimeoutException => "timeout",
        _ => "invalid-operation"
    };

    internal static Exception ToException(TranscriptionWorkerError error) => error.Kind switch
    {
        "canceled" => new OperationCanceledException(error.Message),
        "not-supported" => new NotSupportedException(error.Message),
        "argument" => new ArgumentException(error.Message),
        "file-not-found" => new FileNotFoundException(error.Message),
        "invalid-data" => new InvalidDataException(error.Message),
        "unauthorized" => new UnauthorizedAccessException(error.Message),
        "io" => new IOException(error.Message),
        "timeout" => new TimeoutException(error.Message),
        // Windows and .NET word these in English and for developers; the log keeps their text.
        ConnectionFailed => new HttpRequestException(error.HttpStatus is { } status
            ? Loc.T("The server answered with an error (HTTP {0}). Try again later.", status)
            : Loc.T("The server could not be reached. Check your internet connection and try again."),
            new InvalidOperationException(error.Message), (HttpStatusCode?)error.HttpStatus),
        // The only rule a worker is told about is the one for downloads.
        ModelDownloadRefused => new ManagedPolicyDeniedException("model-download", error.Message),
        // The plugin's text names the file for the log; the user is told why Windows did not load it.
        "app-control" => new AppControlBlockedException(AppControlBlock.Message, new InvalidOperationException(error.Message)),
        "missing-vc-runtime" => new MissingVisualCppRuntimeException(new InvalidOperationException(error.Message)),
        _ => new InvalidOperationException(error.Message)
    };

    internal static TranscriptionWorkerResult ToResult(PluginTranscriptionResult result) => new(result.Text, result.DetectedLanguage,
        result.DurationSeconds, result.NoSpeechProbability,
        result.Segments.Select(segment => new TranscriptionWorkerSegment(segment.Text, segment.Start, segment.End, segment.NoSpeechProbability)).ToArray(),
        result.TokenTimings.Select(timing => new TranscriptionWorkerTiming(timing.Text, timing.StartSeconds, timing.EndSeconds)).ToArray());

    internal static PluginTranscriptionResult FromResult(TranscriptionWorkerResult result) =>
        new(result.Text, result.DetectedLanguage, result.DurationSeconds, result.NoSpeechProbability)
        {
            Segments = Array.AsReadOnly((result.Segments ?? []).Select(segment => new PluginTranscriptionSegment(segment.Text, segment.Start, segment.End)
                { NoSpeechProbability = segment.NoSpeechProbability }).ToArray()),
            TokenTimings = Array.AsReadOnly((result.TokenTimings ?? []).Select(timing => new VocabularyTokenTiming(timing.Text, timing.Start, timing.End)).ToArray())
        };
}

// Both readers ignore frame types they do not know, so a type added here needs no protocol version.
internal static class TranscriptionWorkerMessageTypes
{
    internal const string Hello = "hello";
    internal const string Request = "request";
    internal const string Cancel = "cancel";
    internal const string Response = "response";
    internal const string Log = "log";
    /// <summary>Sent by the worker with the request id while that request runs; carries nothing else.</summary>
    internal const string Heartbeat = "heartbeat";
}

internal static class TranscriptionWorkerCommands
{
    internal const string Load = "load";
    internal const string Transcribe = "transcribe";
    internal const string Shutdown = "shutdown";
}

internal static class TranscriptionWorkerAudioFormats
{
    internal const string Pcm = "pcm-f32le";
    internal const string Wav = "wav";
}

/// <summary><see cref="TranscriptionWorkerMessage.Purpose"/> values; null is <see cref="TranscriptionPurpose.Verbatim"/>.</summary>
internal static class TranscriptionWorkerPurposes
{
    internal const string Dictation = "dictation";
}

/// <summary>The single envelope of every frame; unused fields stay null.</summary>
internal sealed record TranscriptionWorkerMessage
{
    public string Type { get; init; } = "";
    public long Id { get; init; }
    public int ProtocolVersion { get; init; }
    public int ProcessId { get; init; }
    public string? Command { get; init; }
    public string? ModelId { get; init; }
    public string? Language { get; init; }
    public string[]? LanguageHints { get; init; }
    public bool Translate { get; init; }
    public string? Prompt { get; init; }
    public string? AudioFormat { get; init; }
    /// <summary>In a transcription request: <see cref="TranscriptionWorkerPurposes.Dictation"/> for a dictation, otherwise null.</summary>
    public string? Purpose { get; init; }
    /// <summary>In a load or transcription request: why the engine may not download files, or null when it may.</summary>
    public string? ModelDownloadRefusal { get; init; }
    /// <summary>The host's own mark for a load that may take as long as a large download. Nothing else waits for it.</summary>
    [JsonIgnore] public bool InBackground { get; init; }
    public TranscriptionWorkerResult? Result { get; init; }
    public TranscriptionWorkerError? Error { get; init; }
    public TranscriptionWorkerState? State { get; init; }
    public PluginLogLevel? LogLevel { get; init; }
    public string? LogMessage { get; init; }
    /// <summary>In <see cref="TranscriptionWorkerMessageTypes.Hello"/>: how often the worker will beat while a request runs; null when it never does.</summary>
    public TimeSpan? HeartbeatInterval { get; init; }
}

internal sealed record TranscriptionWorkerError(string Kind, string Message)
{
    /// <summary>What the server answered when a download failed; null when it could not be reached.</summary>
    public int? HttpStatus { get; init; }
}

/// <summary>The worker engine's own view after each command, so the host can report what actually ran.</summary>
internal sealed record TranscriptionWorkerState(string? SelectedModelId, string? LoadedModelId,
    TranscriptionAccelerationPreference Preference, TranscriptionAccelerationStatus Status);

internal sealed record TranscriptionWorkerResult(string Text, string? DetectedLanguage, double DurationSeconds,
    float? NoSpeechProbability, TranscriptionWorkerSegment[]? Segments, TranscriptionWorkerTiming[]? TokenTimings);

internal sealed record TranscriptionWorkerSegment(string Text, double Start, double End, float? NoSpeechProbability = null);

internal sealed record TranscriptionWorkerTiming(string Text, double Start, double End);
