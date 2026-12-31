using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TypeWhisper.Presentation;

/// <summary>A source of a recorder recording; each one is spooled into its own track.</summary>
public enum RecorderTrack
{
    /// <summary>The microphone.</summary>
    Microphone,
    /// <summary>The system audio output.</summary>
    System
}

/// <summary>
/// Keeps a running recording on disk instead of in memory, so its length is bounded by
/// <see cref="MaximumDuration"/> and not by memory (issue #859). Each source goes into its own 16-bit
/// track file; <see cref="EndSegment"/> aligns the tracks to the shared timeline after every pause,
/// and <see cref="WriteWave"/> puts them into the published WAV.
/// </summary>
/// <remarks>
/// Appending and ending segments never touch the disk; <see cref="Flush"/> does. A failed write keeps
/// the audio in memory until a later flush succeeds, so a full disk loses nothing while it is fixed.
/// Track files of a recording that was never published (the app ended mid-recording) are found by
/// <see cref="FindUnpublished"/> and can still be published.
/// </remarks>
public sealed class RecorderSpool : IDisposable
{
    /// <summary>The fixed sample rate of every track and of the published WAV.</summary>
    public const int SampleRate = 16000;
    /// <summary>The longest recording: five hours, the length cloud providers such as Soniox accept in one file.</summary>
    public static readonly TimeSpan MaximumDuration = TimeSpan.FromHours(5);
    /// <summary>The most active samples in one recording.</summary>
    public const int MaximumSamples = SampleRate * 60 * 60 * 5;
    /// <summary>The track file extension, so unpublished recordings can be found again.</summary>
    public const string TrackExtension = ".pcm";
    // A quiet microphone is raised to this peak, as a dictation capture is (AudioRecordingService.NormalizationTarget).
    private const float MicrophoneNormalizationTarget = 0.707f;
    private const int BlockSamples = 64 * 1024;
    private readonly object _lock = new();
    private readonly Track?[] _tracks = new Track?[2];
    private readonly string _directory;
    private readonly string _id;
    private bool _disposed;

    /// <summary>Starts an empty recording whose track files are created in <paramref name="directory"/> when first written.</summary>
    /// <param name="directory">Where the track files are kept.</param>
    /// <param name="audioOnly">Whether the recording never becomes text by itself.</param>
    public RecorderSpool(string directory, bool audioOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _id = Guid.NewGuid().ToString("N");
        AudioOnly = audioOnly;
        if (!audioOnly) return;
        // Has to survive a crash. A mark that cannot be written must not keep the recording from starting; Flush tries again.
        try { Mark(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private RecorderSpool(string directory, string id, IEnumerable<string> paths)
    {
        _directory = directory;
        _id = id;
        foreach (var path in paths)
            if (TryParse(path, out _, out var track))
                _tracks[(int)track] = Track.Existing(path);
        SampleCount = (int)Math.Min(MaximumSamples, _tracks.Max(track => track?.Length ?? 0));
        AudioOnly = _marked = File.Exists(AudioOnlyMark);
    }

    private bool _marked;
    private void Mark()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(AudioOnlyMark, []);
        _marked = true;
    }

    private string AudioOnlyMark => Path.Combine(_directory, _id + ".audio-only");
    /// <summary>Whether the recording never becomes text by itself, also when it is found again after a crash.</summary>
    public bool AudioOnly { get; }

    /// <summary>The active samples of all ended segments.</summary>
    public int SampleCount { get; private set; }
    /// <summary>The active duration of all ended segments.</summary>
    public TimeSpan Duration => TimeSpan.FromSeconds((double)SampleCount / SampleRate);
    /// <summary>Whether the recording reached <see cref="MaximumSamples"/>.</summary>
    public bool Full => SampleCount >= MaximumSamples;
    /// <summary>The recording's stable identifier: its track files and its published WAV are named after it.</summary>
    public string Id => _id;

    /// <summary>Queues samples of the running segment; empty input leaves the track untouched.</summary>
    public void Append(RecorderTrack track, ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            GetOrCreate(track).Append(samples);
        }
    }

    /// <summary>
    /// Fills a track with silence up to <paramref name="elapsed"/> of the running segment before a source that was missing
    /// delivers again, so its audio keeps its place beside the other source. A track that is already longer stays as it is.
    /// </summary>
    public void AlignTrack(RecorderTrack track, TimeSpan elapsed)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var target = GetOrCreate(track);
            var position = (long)Math.Clamp(SampleCount + Math.Round(elapsed.TotalSeconds * SampleRate), 0, MaximumSamples);
            if (position > target.Length) target.Fit(position);
        }
    }

    private Track GetOrCreate(RecorderTrack track)
    {
        ref var target = ref _tracks[(int)track];
        if (target is null)
        {
            target = new Track(Path.Combine(_directory, $"{_id}-{TrackName(track)}{TrackExtension}"));
            // A source that joins in a later segment starts on the shared timeline.
            target.Fit(SampleCount);
        }
        return target;
    }

    /// <summary>
    /// Ends the running segment at <paramref name="elapsed"/> of the shared timeline: every track is padded with silence
    /// or clipped to that end, so pauses add nothing and the sources stay aligned. A segment in which no source delivered
    /// audio adds nothing. Returns the samples the segment added.
    /// </summary>
    public int EndSegment(TimeSpan elapsed)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var received = _tracks.Any(track => track?.Received == true);
            var added = received ? (int)Math.Clamp(Math.Round(elapsed.TotalSeconds * SampleRate), 0, MaximumSamples - SampleCount) : 0;
            SampleCount += added;
            foreach (var track in _tracks)
            {
                if (track is null) continue;
                track.Fit(SampleCount);
                track.Received = false;
            }
            return added;
        }
    }

    /// <summary>
    /// Writes queued audio to the track files; a failure keeps it queued for the next flush. Every track is attempted,
    /// so a track that cannot be written does not hold back the other; the first failure is rethrown.
    /// </summary>
    public void Flush()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FlushTracks();
        }
    }

    private void FlushTracks()
    {
        // No audio reaches the disk without its mark, or it would become text after a crash. It stays in memory until then.
        if (AudioOnly && !_marked) Mark();
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure = null;
        foreach (var track in _tracks)
        {
            try { track?.Flush(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { failure ??= System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
        }
        failure?.Throw();
    }

    /// <summary>The samples that <see cref="Read"/> can deliver while the recording runs. Their last second is left out, because
    /// the sources do not arrive at the same moment.</summary>
    public long ReadableSamples
    {
        get { lock (_lock) return _disposed ? 0 : Math.Max(0, _tracks.Max(track => track?.Written ?? 0) - SampleRate); }
    }

    /// <summary>Reads a stretch of the running recording from disk, both sources together. The recording goes on meanwhile. What
    /// cannot be read is silent, and after the recording was removed there is nothing.</summary>
    public float[] Read(long offset, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset); ArgumentOutOfRangeException.ThrowIfNegative(count);
        var parts = new List<(FileStream Reader, float Gain)>(2);
        try
        {
            // The files are opened while nobody can remove them, and read without holding up the sources.
            lock (_lock)
            {
                if (_disposed) return [];
                foreach (var track in _tracks)
                    // Quiet speech is raised as in the saved recording, only that the loudest moment may still come. The pauses
                    // stay as quiet beside it as they are.
                    if (track is { Written: var written } && written > offset)
                        parts.Add((track.OpenRead(), ReferenceEquals(track, _tracks[(int)RecorderTrack.Microphone]) ? NormalizationGain(track.Loudest / (float)short.MaxValue) : 1f));
            }
            var mixed = new float[count];
            var block = new short[count];
            foreach (var (reader, gain) in parts)
            {
                reader.Position = offset * 2;
                var samples = block.AsSpan(0, reader.ReadAtLeast(MemoryMarshal.AsBytes(block.AsSpan()), count * 2, throwOnEndOfStream: false) / 2);
                for (var index = 0; index < samples.Length; index++) mixed[index] += samples[index] * gain / 32768f;
            }
            for (var index = 0; index < count; index++) mixed[index] = Math.Clamp(mixed[index], -1f, 1f);
            return mixed;
        }
        finally { foreach (var (reader, _) in parts) reader.Dispose(); }
    }

    /// <summary>Writes the recording as a 16 kHz 16-bit WAV after flushing every track.</summary>
    /// <param name="output">Where the WAV goes.</param>
    /// <param name="title">The name the user gave the recording. It is kept in the file with the sources.</param>
    /// <param name="separate">Keeps two sources apart, the microphone on the left and the computer sound on the right.
    /// Otherwise, and for a single source, the file is mono.</param>
    /// <exception cref="InvalidOperationException">No audio was captured.</exception>
    public void WriteWave(Stream output, string? title = null, bool separate = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            FlushTracks();
            var tracks = _tracks.Where(track => track is { Length: > 0 }).Select(track => track!).ToArray();
            var length = (int)Math.Min(MaximumSamples, tracks.Length == 0 ? 0 : tracks.Max(track => track.Length));
            if (length == 0) throw new InvalidOperationException(Loc.T("No usable audio was captured."));
            var microphone = _tracks[(int)RecorderTrack.Microphone];
            var microphoneGain = microphone is { Length: > 0 } ? NormalizationGain(microphone.Peak(length)) : 1f;

            var info = new RecordingInfo(RecordingInfo.Shortened(title), microphone is { Length: > 0 },
                _tracks[(int)RecorderTrack.System] is { Length: > 0 }).ToChunk();
            // Afterwards the sources can no longer be told apart, unless the user keeps both.
            var (speech, echo) = MeasureSpeech();
            info = [.. info, .. speech?.ToChunk() ?? []];
            var channels = separate && tracks.Length == 2 ? 2 : 1;
            // A call from loudspeakers would be in the mix twice, and the late copy sounds like further people.
            var ducking = channels == 1 && echo ? new EchoDucking() : null;
            var header = new byte[44];
            "RIFF"u8.CopyTo(header);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), 36 + length * 2 * channels + info.Length);
            "WAVEfmt "u8.CopyTo(header.AsSpan(8));
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), 16);
            BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(20), 1);
            BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(22), (short)channels);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24), SampleRate);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), SampleRate * 2 * channels);
            BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(32), (short)(2 * channels));
            BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(34), 16);
            "data"u8.CopyTo(header.AsSpan(36));
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(40), length * 2 * channels);
            output.Write(header);

            var readers = new List<FileStream>(tracks.Length);
            try
            {
                // Opened one by one inside the try, so a track that cannot be opened closes those opened before it.
                foreach (var track in tracks) readers.Add(track.OpenRead());
                var mixed = new int[BlockSamples * channels];
                var block = new short[BlockSamples];
                var bytes = new byte[BlockSamples * 2 * channels];
                for (var offset = 0; offset < length; offset += BlockSamples)
                {
                    var count = Math.Min(BlockSamples, length - offset);
                    Array.Clear(mixed, 0, count * channels);
                    // From the last source to the first: how far the microphone is lowered depends on the computer sound.
                    for (var index = tracks.Length - 1; index >= 0; index--)
                    {
                        var available = (int)Math.Clamp(tracks[index].Length - offset, 0, count);
                        if (available == 0) continue;
                        readers[index].ReadExactly(MemoryMarshal.AsBytes(block.AsSpan(0, available)));
                        var gain = ReferenceEquals(tracks[index], microphone) ? microphoneGain : 1f;
                        // The tracks are in the order of the sources, the microphone first.
                        var side = channels == 1 ? 0 : index;
                        if (ducking is not null && ReferenceEquals(tracks[index], microphone))
                        {
                            for (var sample = 0; sample < available; sample++) mixed[sample] += (int)(block[sample] * gain * ducking.Gain(mixed[sample] / 32768f));
                            continue;
                        }
                        for (var sample = 0; sample < available; sample++)
                            mixed[sample * channels + side] += gain == 1f ? block[sample] : (int)(block[sample] * gain);
                    }
                    for (var sample = 0; sample < count * channels; sample++)
                        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(sample * 2), (short)Math.Clamp(mixed[sample], -short.MaxValue, short.MaxValue));
                    output.Write(bytes, 0, count * 2 * channels);
                }
                output.Write(info);
                // The track files are deleted next. A file that is only in the memory of Windows would be lost with the power.
                if (output is FileStream file) file.Flush(flushToDisk: true);
                else output.Flush();
            }
            finally { foreach (var reader in readers) reader.Dispose(); }
        }
    }

    // Tells the user's voice from the others' when the speakers are detected. The recording is complete without it.
    private (ChannelSpeech? Speech, bool Echo) MeasureSpeech()
    {
        if (_tracks[(int)RecorderTrack.Microphone] is not { Length: > 0 } microphone || _tracks[(int)RecorderTrack.System] is not { Length: > 0 } system) return default;
        try
        {
            using var first = microphone.OpenRead();
            using var second = system.OpenRead();
            var speech = SpeakerChannelMeter.Measure(new(first.SafeFileHandle, 0, first.Length / 2), new(second.SafeFileHandle, 0, second.Length / 2), out var echo);
            return (speech, echo);
        }
        catch (Exception) { return default; }
    }

    /// <summary>Removes the track files after the recording was published or discarded.</summary>
    public void Delete()
    {
        lock (_lock)
        {
            _disposed = true;
            List<Exception>? failures = null;
            foreach (var track in _tracks)
            {
                if (track is null) continue;
                try { track.Delete(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { (failures ??= []).Add(ex); }
            }
            // As long as audio is left, the mark still has to be there.
            if (failures is not null) throw new AggregateException(failures);
            if (AudioOnly) File.Delete(AudioOnlyMark);
        }
    }

    /// <summary>Closes the track files and keeps them, so the recording can still be published later.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (var track in _tracks) track?.Close();
        }
    }

    /// <summary>Finds recordings whose track files remain in <paramref name="directory"/> because they were never published.</summary>
    public static IReadOnlyList<RecorderSpool> FindUnpublished(string directory)
    {
        var full = Path.GetFullPath(directory);
        if (!Directory.Exists(full)) return [];
        return Directory.EnumerateFiles(full, "*" + TrackExtension)
            .Select(path => (Path: path, Valid: TryParse(path, out var id, out _), Id: id))
            .Where(item => item.Valid)
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => new RecorderSpool(full, group.Key, group.Select(item => item.Path)))
            .ToArray();
    }

    private static float NormalizationGain(float peak)
    {
        if (peak < 0.01f) return 1f;
        var gain = MicrophoneNormalizationTarget / peak;
        return gain <= 1f ? 1f : gain;
    }

    private static string TrackName(RecorderTrack track) => track == RecorderTrack.Microphone ? "microphone" : "system";

    private static bool TryParse(string path, out string id, out RecorderTrack track)
    {
        id = ""; track = default;
        var name = Path.GetFileNameWithoutExtension(path);
        var separator = name.LastIndexOf('-');
        if (separator != 32 || !Guid.TryParseExact(name[..separator], "N", out _)) return false;
        id = name[..separator];
        switch (name[(separator + 1)..])
        {
            case "microphone": track = RecorderTrack.Microphone; return true;
            case "system": track = RecorderTrack.System; return true;
            default: return false;
        }
    }

    // One source's 16-bit samples. Length counts what is on disk plus what is queued; queued silence
    // is a count, not an allocation, so padding a source across a long pause costs no memory.
    private sealed class Track(string path)
    {
        private static readonly short[] Silence = new short[BlockSamples];
        private readonly Queue<(short[]? Samples, long Count)> _queued = new();
        private FileStream? _stream;
        private long _written;
        private long _queuedCount;
        internal string Path { get; } = path;
        internal bool Created { get; private set; }
        internal bool Received { get; set; }
        internal long Length => _written + _queuedCount;
        internal long Written => _written;
        // The highest level since the app opened the track.
        internal int Loudest { get; private set; }

        internal static Track Existing(string path)
        {
            var track = new Track(path) { Created = true };
            track._written = new FileInfo(path).Length / 2;
            return track;
        }

        internal void Append(ReadOnlySpan<float> samples)
        {
            var converted = new short[samples.Length];
            for (var index = 0; index < samples.Length; index++)
            {
                var sample = samples[index];
                converted[index] = float.IsFinite(sample) ? (short)(Math.Clamp(sample, -1f, 1f) * short.MaxValue) : (short)0;
                Loudest = Math.Max(Loudest, Math.Abs((int)converted[index]));
            }
            _queued.Enqueue((converted, converted.Length));
            _queuedCount += converted.Length;
            Received = true;
        }

        internal void Fit(long length)
        {
            if (length > Length)
            {
                var silence = length - Length;
                _queued.Enqueue((null, silence));
                _queuedCount += silence;
                return;
            }
            var excess = Length - length;
            if (excess == 0) return;
            // Clip queued audio from its end, then the written part; a later write overwrites what was clipped.
            var kept = new List<(short[]? Samples, long Count)>(_queued);
            while (excess > 0 && kept.Count > 0)
            {
                var (samples, count) = kept[^1];
                kept.RemoveAt(kept.Count - 1);
                _queuedCount -= count;
                if (count > excess)
                {
                    var remaining = count - excess;
                    kept.Add((samples is null ? null : samples[..(int)remaining], remaining));
                    _queuedCount += remaining;
                    excess = 0;
                }
                else excess -= count;
            }
            _queued.Clear();
            foreach (var item in kept) _queued.Enqueue(item);
            _written -= excess;
        }

        internal void Flush()
        {
            if (_queued.Count > 0 && _stream is null)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                _stream = new FileStream(Path, Created ? FileMode.OpenOrCreate : FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
                Created = true;
            }
            while (_stream is not null && _queued.TryPeek(out var item))
            {
                // Position from what was written, so a write that failed halfway is overwritten by the retry.
                _stream.Position = _written * 2;
                if (item.Samples is { } samples) _stream.Write(MemoryMarshal.AsBytes(samples.AsSpan()));
                else
                    for (var left = item.Count; left > 0; left -= Silence.Length)
                        _stream.Write(MemoryMarshal.AsBytes(Silence.AsSpan(0, (int)Math.Min(left, Silence.Length))));
                _stream.Flush();
                _queued.Dequeue();
                _written += item.Count;
                _queuedCount -= item.Count;
            }
            // Drop anything a clip left behind, so the file holds exactly the track.
            if (_stream is not null && _stream.Length != _written * 2) _stream.SetLength(_written * 2);
        }

        internal float Peak(int length)
        {
            using var reader = OpenRead();
            var block = new short[BlockSamples];
            var peak = 0;
            for (long offset = 0; offset < Math.Min(length, Length); offset += BlockSamples)
            {
                var count = (int)Math.Min(BlockSamples, Math.Min(length, Length) - offset);
                reader.ReadExactly(MemoryMarshal.AsBytes(block.AsSpan(0, count)));
                for (var index = 0; index < count; index++) peak = Math.Max(peak, Math.Abs((int)block[index]));
            }
            return peak / (float)short.MaxValue;
        }

        internal FileStream OpenRead() =>
            new(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan);

        internal void Close()
        {
            _stream?.Dispose();
            _stream = null;
        }

        internal void Delete()
        {
            Close();
            if (File.Exists(Path)) File.Delete(Path);
        }
    }
}
