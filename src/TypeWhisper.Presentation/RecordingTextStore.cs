using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Presentation;

/// <summary>Where the text of a recording stands.</summary>
public enum RecordingTextStatus
{
    /// <summary>It is transcribed as soon as its turn comes.</summary>
    Waiting,
    /// <summary>The user has not said yet whether the sound may be sent to the selected service.</summary>
    Asking,
    /// <summary>It is being transcribed.</summary>
    Transcribing,
    /// <summary>The text is there.</summary>
    Ready,
    /// <summary>There is no text. The recording is unchanged and can be tried again.</summary>
    Failed
}

/// <summary>A model to transcribe with instead of the one for dictation.</summary>
/// <param name="Provider">The provider as the app lists it.</param>
/// <param name="Model">The identifier of its model.</param>
public sealed record RecordingModel(string Provider, string Model);

/// <summary>The text of a recording, or how far it is.</summary>
public sealed record RecordingText
{
    /// <summary>Where it stands.</summary>
    public RecordingTextStatus Status { get; init; }
    /// <summary>The service the user allowed to receive this recording, or null while it may only be transcribed on this PC.</summary>
    public string? AllowedService { get; init; }
    /// <summary>The model asked for this time, or null for the one recordings use when its turn comes.</summary>
    public RecordingModel? With { get; init; }
    /// <summary>How often it was begun, so that a recording that ends the app is not begun forever.</summary>
    public int Attempts { get; init; }
    /// <summary>Why it failed.</summary>
    public string? Error { get; init; }
    /// <summary>The text.</summary>
    public string Text { get; init; } = "";
    /// <summary>The timed segments, if the engine returned any.</summary>
    public IReadOnlyList<TranscriptionSegment> Segments { get; init; } = [];
    /// <summary>When its words were said, as <see cref="SpokenTimes.Saved"/> gives it. Empty when the engine gave no times of words.</summary>
    public IReadOnlyList<int> Times { get; init; } = [];
    /// <summary>The language of the text, when known.</summary>
    public string? Language { get; init; }
    /// <summary>The engine that was used.</summary>
    public string? Provider { get; init; }
    /// <summary>The model that was used.</summary>
    public string? Model { get; init; }
    /// <summary>The engine and model as shown to the user.</summary>
    public string? DisplayName { get; init; }
    /// <summary>The identifier of its History record, or null when there is none.</summary>
    public string? RecordId { get; init; }
    /// <summary>The length of the recording in seconds.</summary>
    public double Duration { get; init; }
    /// <summary>What did not work although there is a text.</summary>
    public string? Warning { get; init; }
    /// <summary>Why the last attempt gave no new text, although this one is still there.</summary>
    public string? RepeatError { get; init; }
    /// <summary>The finished text while the recording is transcribed again. It stays when that is stopped or fails.</summary>
    public RecordingText? Earlier { get; init; }
}

/// <summary>Keeps the text of each recording in a file named after it, away from the recordings themselves.</summary>
public sealed class RecordingTextStore(string directory)
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly string _directory = Path.GetFullPath(directory);

    // Keep path keys separate so even a manually chosen name ending in a hash cannot claim another text.
    private const string ByPath = "by-path";
    private const int LongestName = 120;
    internal static string Key(string recording)
    {
        var name = Path.GetFileNameWithoutExtension(recording);
        if (RecorderWavStore.IsRecordingName(recording)) return name;
        // The hash alone tells recordings apart. A long name would leave no room for it in a file name.
        if (name.Length > LongestName) name = name[..(char.IsHighSurrogate(name[LongestName - 1]) ? LongestName - 1 : LongestName)];
        var path = Path.GetFullPath(recording).ToUpperInvariant();
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path));
        return Path.Combine(ByPath, name + "-" + Convert.ToHexString(hash.AsSpan(0, 12)));
    }

    private string PathOf(string recording) => Path.Combine(_directory, Key(recording) + ".json");

    internal bool TryMoveLegacy(string name, string recording)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(_directory, ByPath));
            File.Move(Path.Combine(_directory, name + ".json"), PathOf(recording));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Reads all texts by recording key. A damaged file counts as no text.</summary>
    public Task<IReadOnlyDictionary<string, RecordingText>> ReadAllAsync() => Task.Run<IReadOnlyDictionary<string, RecordingText>>(() =>
    {
        var texts = new Dictionary<string, RecordingText>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { "", ByPath })
        {
            var root = Path.Combine(_directory, folder);
            if (!Directory.Exists(root)) continue;
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
                if (ReadFile(path) is { } text) texts[Path.Combine(folder, Path.GetFileNameWithoutExtension(path))] = text;
        }
        return texts;
    });

    /// <summary>Saves the text of a recording.</summary>
    public void Write(string recording, RecordingText text)
    {
        var path = PathOf(recording);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFileWriter.WriteAllText(path, JsonSerializer.Serialize(text, Json));
    }

    /// <summary>Removes the text of a recording.</summary>
    public void Delete(string recording)
    {
        var path = PathOf(recording);
        if (Directory.Exists(Path.GetDirectoryName(path))) File.Delete(path);
    }

    private static RecordingText? ReadFile(string path)
    {
        try { return JsonSerializer.Deserialize<RecordingText>(File.ReadAllText(path), Json) is { Text: not null, Segments: not null, Times: not null } text ? text : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
