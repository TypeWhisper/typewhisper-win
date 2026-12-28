using System.Buffers.Binary;

namespace TypeWhisper.Presentation.Tests;

// Drives the spooled recorder with the whole-segment sample arrays the tests describe. Segments go into the
// system track, which the spool does not normalize, so a test's samples come back only quantized to 16 bits.
internal static class TestRecorder
{
    internal static string SpoolDirectory { get; } = Path.Combine(Path.GetTempPath(), "typewhisper-recorder-spool-tests");

    internal static RecorderController Create(Func<IDisposable> reserve, Func<bool, bool, Task> start,
        Func<Task<float[]>> stop, Func<float[], Task<string>> save) =>
        CreatePublishing(reserve, start, stop, spool => save(Read(spool)));

    internal static RecorderController CreatePublishing(Func<IDisposable> reserve, Func<bool, bool, Task> start,
        Func<Task<float[]>> stop, Func<RecorderSpool, Task<string>> save)
    {
        RecorderSpool? current = null;
        return new RecorderController(reserve, () => new RecorderSpool(SpoolDirectory),
            (spool, microphone, system) => { current = spool; return start(microphone, system); },
            async () =>
            {
                var samples = await stop();
                current!.Append(RecorderTrack.System, samples);
                current.EndSegment(TimeSpan.FromSeconds(samples.Length / (double)RecorderSpool.SampleRate));
            },
            save);
    }

    /// <summary>The published samples of a spool, as the WAV holds them.</summary>
    internal static float[] Read(RecorderSpool spool)
    {
        using var output = new MemoryStream();
        spool.WriteWave(output);
        return Samples(output.ToArray());
    }

    internal static float[] Samples(byte[] wave)
    {
        // What the recording says about itself follows the sound.
        var data = wave.AsSpan(44, BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(40)));
        var samples = new float[data.Length / 2];
        for (var index = 0; index < samples.Length; index++)
            samples[index] = BinaryPrimitives.ReadInt16LittleEndian(data[(index * 2)..]) / 32767f;
        return samples;
    }

    /// <summary>The samples as a published recording returns them.</summary>
    internal static float[] Quantize(params float[] samples) =>
        samples.Select(sample => (short)(Math.Clamp(sample, -1f, 1f) * short.MaxValue) / 32767f).ToArray();

    /// <summary>Publishes samples as a one-segment recording.</summary>
    internal static async Task<string> SaveAsync(string directory, float[] samples, string? title = null)
    {
        var spool = new RecorderSpool(SpoolDirectory);
        spool.Append(RecorderTrack.System, samples);
        spool.EndSegment(TimeSpan.FromSeconds(samples.Length / (double)RecorderSpool.SampleRate));
        try { return await RecorderWavStore.SaveAsync(directory, spool, title); }
        finally { spool.Delete(); }
    }
}
