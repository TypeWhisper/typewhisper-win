using System.Buffers.Binary;
using System.Text.Json;

namespace TypeWhisper.Presentation;

/// <summary>
/// What a recording says about itself. It is kept inside the WAV file, in a part of its own that other programs skip, so it
/// stays with the recording wherever that goes.
/// </summary>
/// <param name="Title">The name the user gave it, or null.</param>
/// <param name="Microphone">Whether the microphone was recorded.</param>
/// <param name="ComputerSound">Whether the sound of the computer was recorded.</param>
public sealed record RecordingInfo(string? Title, bool Microphone, bool ComputerSound)
{
    private const int MaximumBytes = 16 * 1024;
    // Every character can take six bytes, and what does not fit in the part is not read again.
    private const int MaximumTitle = 512;
    internal static ReadOnlySpan<byte> ChunkId => "twrc"u8;

    /// <summary>The name as a recording keeps it, or null when there is none.</summary>
    internal static string? Shortened(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        title = title.Trim();
        return title.Length <= MaximumTitle ? title : title[..(char.IsHighSurrogate(title[MaximumTitle - 1]) ? MaximumTitle - 1 : MaximumTitle)].TrimEnd();
    }

    /// <summary>The part of the WAV file, with its head and an even length.</summary>
    internal byte[] ToChunk()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(this);
        var chunk = new byte[8 + json.Length + (json.Length & 1)];
        ChunkId.CopyTo(chunk);
        BinaryPrimitives.WriteInt32LittleEndian(chunk.AsSpan(4), json.Length);
        json.CopyTo(chunk, 8);
        return chunk;
    }

    /// <summary>Reads the part without its head. Null when it is damaged: the sound is there anyway.</summary>
    internal static RecordingInfo? Read(Stream wave, uint length)
    {
        if (length is 0 or > MaximumBytes) return null;
        var json = new byte[length];
        if (wave.ReadAtLeast(json, json.Length, false) < json.Length) return null;
        try { return JsonSerializer.Deserialize<RecordingInfo>(json); }
        catch (JsonException) { return null; }
    }
}
