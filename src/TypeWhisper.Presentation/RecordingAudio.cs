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

    private readonly int _channels = 1;

    private RecordingAudio(FileStream file, long start, long length, int channels) => (_file, _start, Length, _channels) = (file, start, length, channels);
    private RecordingAudio(float[] samples) => (_samples, Length) = (samples, samples.Length);

    /// <summary>The number of 16 kHz samples.</summary>
    public long Length { get; }

    /// <summary>Reads samples that were decoded before.</summary>
    public static RecordingAudio FromSamples(float[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        return new(samples);
    }

    /// <summary>Opens a WAV as the recorder writes it, 16-bit with 16 kHz, or returns null for any other file.
    /// Sources that were kept apart are put together again.</summary>
    public static RecordingAudio? TryOpen(string path)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            Span<byte> head = stackalloc byte[12];
            if (file.ReadAtLeast(head, 12, false) < 12 || !head[..4].SequenceEqual("RIFF"u8) || !head[8..].SequenceEqual("WAVE"u8)) return Close();
            var channels = 0;
            Span<byte> chunk = stackalloc byte[8];
            Span<byte> format = stackalloc byte[16];
            while (file.ReadAtLeast(chunk, 8, false) == 8)
            {
                var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                var next = file.Position + size + (size & 1);
                if (chunk[..4].SequenceEqual("data"u8))
                {
                    var start = file.Position;
                    // Only the recorder puts one source on each side. In any other stereo file both sides are the same sound.
                    if (channels == 0 || channels == 2 && !IsRecording(next)) return Close();
                    return new(file, start, Math.Min(size, file.Length - start) / 2 / channels, channels);
                }
                if (chunk[..4].SequenceEqual("fmt "u8))
                {
                    if (size < 16 || file.ReadAtLeast(format, 16, false) < 16) return Close();
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(format) == 1 && BinaryPrimitives.ReadUInt16LittleEndian(format[2..]) is var count and (1 or 2)
                        && BinaryPrimitives.ReadUInt32LittleEndian(format[4..]) == RecorderSpool.SampleRate && BinaryPrimitives.ReadUInt16LittleEndian(format[14..]) == 16 ? count : 0;
                }
                if (next > file.Length) return Close();
                file.Position = next;
            }
            return Close();
        }
        catch { file.Dispose(); throw; }

        RecordingAudio? Close() { file.Dispose(); return null; }

        bool IsRecording(long position)
        {
            Span<byte> chunk = stackalloc byte[8];
            while (position + 8 <= file.Length)
            {
                file.Position = position;
                if (file.ReadAtLeast(chunk, 8, false) < 8) return false;
                if (chunk[..4].SequenceEqual(RecordingInfo.ChunkId)) return true;
                var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
                position += 8L + size + (size & 1);
            }
            return false;
        }
    }

    /// <summary>Reads samples from a position, fewer at the end.</summary>
    public float[] Read(long offset, int count)
    {
        count = (int)Math.Clamp(Length - offset, 0, count);
        if (_samples is not null) return _samples.AsSpan((int)offset, count).ToArray();
        var pcm = new short[count * _channels];
        _file!.Position = _start + offset * 2 * _channels;
        _file.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
        var samples = new float[count];
        if (!BitConverter.IsLittleEndian) BinaryPrimitives.ReverseEndianness(pcm, pcm);
        // As loud as the recorder mixes them.
        for (var index = 0; index < count; index++)
            samples[index] = (_channels == 1 ? pcm[index] : Math.Clamp(pcm[index * 2] + pcm[index * 2 + 1], -short.MaxValue, short.MaxValue)) / 32768f;
        return samples;
    }

    /// <summary>How loud a stretch is over its course, from 0 to 1 with 1 as its loudest moment.</summary>
    /// <param name="start">Where it begins.</param>
    /// <param name="length">How long it is, a minute at most.</param>
    /// <param name="count">How many values.</param>
    public float[] Peaks(TimeSpan start, TimeSpan length, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var samples = Read((long)Math.Clamp(start.TotalSeconds * RecorderSpool.SampleRate, 0, Length), (int)(Math.Clamp(length.TotalSeconds, 0, 60) * RecorderSpool.SampleRate));
        var peaks = new float[count];
        for (var index = 0; index < samples.Length; index++)
        {
            var place = (int)((long)index * count / samples.Length);
            peaks[place] = Math.Max(peaks[place], Math.Abs(samples[index]));
        }
        var loudest = peaks.Max();
        if (loudest > 0) for (var index = 0; index < count; index++) peaks[index] /= loudest;
        return peaks;
    }

    /// <summary>Whether the microphone and the sound of the computer are kept apart in it.</summary>
    public bool KeepsSourcesApart => _channels == 2;

    /// <summary>How much of the loudness of a stretch came from the microphone, from 0 to 1. Null when the sources are not kept apart or nothing is heard.</summary>
    /// <param name="startSeconds">Where the stretch begins.</param>
    /// <param name="endSeconds">Where it ends.</param>
    public double? MicrophoneShare(double startSeconds, double endSeconds)
    {
        if (!KeepsSourcesApart) return null;
        var start = (long)Math.Clamp(startSeconds * RecorderSpool.SampleRate, 0, Length);
        // Half a minute says enough about who speaks.
        var count = (int)Math.Clamp((endSeconds - startSeconds) * RecorderSpool.SampleRate, 0, Math.Min(Length - start, 30L * RecorderSpool.SampleRate));
        var pcm = new short[count * 2];
        _file!.Position = _start + start * 4;
        _file.ReadExactly(MemoryMarshal.AsBytes(pcm.AsSpan()));
        if (!BitConverter.IsLittleEndian) BinaryPrimitives.ReverseEndianness(pcm, pcm);
        double microphone = 0, computer = 0;
        for (var index = 0; index < count; index++)
        {
            microphone += (double)pcm[index * 2] * pcm[index * 2];
            computer += (double)pcm[index * 2 + 1] * pcm[index * 2 + 1];
        }
        return microphone + computer > 0 ? microphone / (microphone + computer) : null;
    }

    /// <summary>Closes the file.</summary>
    public void Dispose() => _file?.Dispose();
}
