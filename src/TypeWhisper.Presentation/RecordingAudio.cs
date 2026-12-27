using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TypeWhisper.Presentation;

/// <summary>
/// The sound of a recording, read in parts. A recording of the recorder stays on disk, so transcribing one of several hours
/// needs only the memory of a part.
/// </summary>
public sealed class RecordingAudio : IDisposable
{
    private readonly FileStream? _file;
    private readonly long _start;
    private readonly float[]? _samples;

    private RecordingAudio(FileStream file, long start, long length) => (_file, _start, Length) = (file, start, length);
    private RecordingAudio(float[] samples) => (_samples, Length) = (samples, samples.Length);

    /// <summary>The number of 16 kHz samples.</summary>
    public long Length { get; }

    /// <summary>Reads samples that were decoded before.</summary>
    public static RecordingAudio FromSamples(float[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        return new(samples);
    }

    /// <summary>Opens a WAV as the recorder writes it, 16-bit mono with 16 kHz, or returns null for any other file.</summary>
    public static RecordingAudio? TryOpen(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            Span<byte> head = stackalloc byte[12];
            if (file.ReadAtLeast(head, 12, false) < 12 || !head[..4].SequenceEqual("RIFF"u8) || !head[8..].SequenceEqual("WAVE"u8)) return Close();
            var known = false;
            Span<byte> chunk = stackalloc byte[8];
            Span<byte> format = stackalloc byte[16];
            while (file.ReadAtLeast(chunk, 8, false) == 8)
            {
                var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                var next = file.Position + size + (size & 1);
                if (chunk[..4].SequenceEqual("data"u8))
                    return known ? new(file, file.Position, Math.Min(size, file.Length - file.Position) / 2) : Close();
                if (chunk[..4].SequenceEqual("fmt "u8))
                {
                    if (size < 16 || file.ReadAtLeast(format, 16, false) < 16) return Close();
                    known = BinaryPrimitives.ReadUInt16LittleEndian(format) == 1 && BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) == 1
                        && BinaryPrimitives.ReadUInt32LittleEndian(format[4..]) == RecorderSpool.SampleRate && BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16;
                }
                if (next > file.Length) return Close();
                file.Position = next;
            }
            return Close();
        }
        catch { file.Dispose(); throw; }

        RecordingAudio? Close() { file.Dispose(); return null; }
    }

    /// <summary>Reads samples from a position, fewer at the end.</summary>
    public float[] Read(long offset, int count)
    {
        count = (int)Math.Clamp(Length - offset, 0, count);
        if (_samples is not null) return _samples.AsSpan((int)offset, count).ToArray();
        var pcm = new short[count];
        _file!.Position = _start + offset * 2;
        _file.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
        var samples = new float[count];
        for (var index = 0; index < count; index++) samples[index] = (BitConverter.IsLittleEndian ? pcm[index] : BinaryPrimitives.ReverseEndianness(pcm[index])) / 32768f;
        return samples;
    }

    /// <summary>Closes the file.</summary>
    public void Dispose() => _file?.Dispose();
}
