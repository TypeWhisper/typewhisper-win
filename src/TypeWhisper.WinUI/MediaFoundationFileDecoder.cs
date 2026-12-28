using NAudio.Wave;

namespace TypeWhisper.WinUI;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class MediaFoundationFileDecoder
{
    /// <summary>The limit of callers that name none: dictation recovery, local API requests and module diarization.</summary>
    internal static readonly TimeSpan DefaultMaximum = TimeSpan.FromHours(1);
    // Decoded audio is collected in blocks and copied once into the exact-size result. At the peak the blocks and the
    // result both exist, about twice the audio (2.3 GB for five hours); a growing list's spare capacity plus its
    // ToArray copy needed up to three times.
    private const int BlockSamples = 1 << 20;

    internal static Task<float[]> LoadAsync(string path, CancellationToken ct) => LoadAsync(path, DefaultMaximum, ct);

    internal static Task<float[]> LoadAsync(string path, TimeSpan maximum, CancellationToken ct) => Task.Run(() =>
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path)) throw new FileNotFoundException(Loc.T("The selected media file no longer exists."), path);
        var maximumSamples = (long)Math.Round(maximum.TotalSeconds * 16000);
        try
        {
            using var reader = new MediaFoundationReader(path);
            if (reader.TotalTime > maximum) throw TooLong(maximum);
            using var resampler = new MediaFoundationResampler(reader, new WaveFormat(16000, 16, 1)) { ResamplerQuality = 60 };
            var blocks = new List<float[]>();
            var block = new float[BlockSamples];
            var filled = 0;
            long total = 0;
            var buffer = new byte[16384];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var count = resampler.Read(buffer);
                ct.ThrowIfCancellationRequested();
                if (count == 0) break;
                if (count % 2 != 0) throw new InvalidOperationException("The media decoder returned incomplete audio samples.");
                if (total + count / 2 > maximumSamples) throw TooLong(maximum);
                for (var index = 0; index < count; index += 2)
                {
                    if (filled == block.Length) { blocks.Add(block); block = new float[BlockSamples]; filled = 0; }
                    block[filled++] = BitConverter.ToInt16(buffer, index) / 32768f;
                }
                total += count / 2;
            }
            if (total == 0) throw new InvalidOperationException(Loc.T("This file contains no decodable audio."));
            var samples = new float[total];
            var offset = 0;
            for (var index = 0; index < blocks.Count; index++)
            {
                blocks[index].CopyTo(samples, offset);
                offset += blocks[index].Length;
                blocks[index] = null!;
            }
            Array.Copy(block, 0, samples, offset, filled);
            return samples;
        }
        catch (System.Runtime.InteropServices.COMException ex)
        { throw new InvalidOperationException(Loc.T("Windows could not decode this media format. Export the audio as WAV and try again."), ex); }
    }, ct);

    internal static InvalidOperationException TooLong(TimeSpan maximum) => new(maximum > DefaultMaximum
        ? Loc.T("File transcription supports media up to {0} hours. Split this file into shorter parts.", (int)maximum.TotalHours)
        : Loc.T("File transcription supports media up to 60 minutes. Split this file into shorter parts."));
}
