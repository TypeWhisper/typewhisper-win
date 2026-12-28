using System.Buffers.Binary;
using System.Numerics;
using Microsoft.Win32.SafeHandles;
using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;

namespace TypeWhisper.Plugin.ParakeetCtc;

/// <summary>Reads the first BZip2 stream of a file forward and decodes its blocks on several processor cores.</summary>
/// <remarks>
/// BZip2 compresses blocks of at most 900 KB independently of each other, but a decoder that reads the file as one stream
/// uses a single core. The blocks start at any bit, marked by a 48-bit number. Each one is copied into a stream of its own,
/// which the ordinary decoder reads and compares with the block's checksum. The checksum of the whole stream is compared
/// here. The marker can also occur inside a block by chance, about once in 20 TB; reading then fails.
/// </remarks>
internal sealed class ParallelBZip2Stream : Stream
{
    private const ulong BlockMagic = 0x314159265359, EndMagic = 0x177245385090;
    private const int HeaderBytes = 4, MarkerBits = 48, ChecksumBits = 32;
    private readonly SafeFileHandle _file;
    private readonly long _maximum;
    private readonly CancellationTokenSource _stop;
    private readonly int _parallel;
    private readonly byte[] _header = new byte[HeaderBytes];
    private readonly Queue<Task<ReadOnlyMemory<byte>>> _decoding = new();
    private List<long>? _markers;
    private int _next;
    private ReadOnlyMemory<byte> _current;
    private long _total;

    /// <summary>Opens <paramref name="path"/>. Reading fails once more than <paramref name="maximum"/> bytes were decoded.</summary>
    internal ParallelBZip2Stream(string path, long maximum, CancellationToken cancellationToken, int? parallel = null)
    {
        _maximum = maximum;
        // The app may be recording while the model is prepared, so some cores stay free.
        _parallel = parallel ?? Math.Clamp(Environment.ProcessorCount * 3 / 4, 1, 8);
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _stop.Token.ThrowIfCancellationRequested();
        if (buffer.IsEmpty) return 0;
        _markers ??= await Task.Run(FindMarkers, _stop.Token).ConfigureAwait(false);
        while (_current.IsEmpty)
        {
            // The last marker is the end of the stream, not a block.
            for (; _decoding.Count < _parallel && _next < _markers.Count - 1; _next++)
            {
                var (start, end) = (_markers[_next], _markers[_next + 1]);
                _decoding.Enqueue(Task.Run(() => Decode(start, end), _stop.Token));
            }
            if (!_decoding.TryDequeue(out var block)) return 0;
            _current = await block.ConfigureAwait(false);
            _total += _current.Length;
            if (_total > _maximum) throw new InvalidDataException("The BZip2 stream exceeds its size limit.");
        }
        var count = Math.Min(buffer.Length, _current.Length);
        _current[..count].CopyTo(buffer);
        _current = _current[count..];
        return count;
    }

    // Finds the bit position of every block and, last, of the end of the stream, and checks the stream's checksum.
    private List<long> FindMarkers()
    {
        if (RandomAccess.Read(_file, _header, 0) != HeaderBytes || !_header.AsSpan(0, 3).SequenceEqual("BZh"u8) || _header[3] is < (byte)'1' or > (byte)'9')
            throw new InvalidDataException("The file is not a BZip2 stream.");
        var markers = new List<long>();
        // A marker with its bit offset spans seven bytes, so that many are read again with the next part.
        const int span = 7;
        var buffer = new byte[4 * 1024 * 1024];
        var found = new List<(long Bit, bool End)>();
        for (long offset = HeaderBytes; ; offset += buffer.Length - span)
        {
            _stop.Token.ThrowIfCancellationRequested();
            var length = ReadFully(offset, buffer);
            found.Clear();
            for (var shift = 0; shift < 8; shift++)
            {
                Search(buffer.AsSpan(0, length), offset, BlockMagic, shift, end: false, found);
                Search(buffer.AsSpan(0, length), offset, EndMagic, shift, end: true, found);
            }
            found.Sort();
            foreach (var (bit, end) in found)
            {
                // The byte shared by two parts can show the same marker twice.
                if (markers.Count > 0 && bit <= markers[^1]) continue;
                markers.Add(bit);
                if (!end) continue;
                VerifyStreamChecksum(markers);
                return markers;
            }
            if (length < buffer.Length) throw new InvalidDataException("The BZip2 stream is incomplete.");
        }
    }

    private static void Search(ReadOnlySpan<byte> data, long offset, ulong magic, int shift, bool end, List<(long, bool)> found)
    {
        // Moved by the bit offset, the marker covers part of the first byte, five whole bytes and part of the seventh.
        Span<byte> pattern = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(pattern, magic << (16 - shift));
        var whole = pattern[1..6];
        int firstMask = 0xFF >> shift, lastMask = 0xFF & (0xFF00 >> shift);
        for (var from = 1; from < data.Length;)
        {
            var index = data[from..].IndexOf(whole);
            if (index < 0) return;
            var first = from + index - 1;
            from = first + 2;
            if ((data[first] & firstMask) != pattern[0]) continue;
            if (lastMask != 0 && (first + 6 >= data.Length || (data[first + 6] & lastMask) != pattern[6])) continue;
            found.Add(((offset + first) * 8 + shift, end));
        }
    }

    private void VerifyStreamChecksum(List<long> markers)
    {
        uint combined = 0;
        foreach (var marker in markers.SkipLast(1)) combined = BitOperations.RotateLeft(combined, 1) ^ Checksum(marker);
        if (combined != Checksum(markers[^1])) throw new InvalidDataException("The BZip2 stream is damaged.");
    }

    // The 32 bits after a marker: the checksum of the block, or of the whole stream after the end marker.
    private uint Checksum(long marker)
    {
        var bits = marker + MarkerBits;
        Span<byte> bytes = stackalloc byte[8];
        bytes.Clear();
        if (ReadFully(bits / 8, bytes[..5]) < (bits % 8 == 0 ? 4 : 5)) throw new InvalidDataException("The BZip2 stream is incomplete.");
        return (uint)(BinaryPrimitives.ReadUInt64BigEndian(bytes) >> (32 - (int)(bits % 8)));
    }

    // Copies the block into a stream of its own, header and end included, and decodes that.
    private ReadOnlyMemory<byte> Decode(long start, long end)
    {
        _stop.Token.ThrowIfCancellationRequested();
        var checksum = Checksum(start);
        var bits = end - start;
        var source = new byte[(start % 8 + bits + 7) / 8 + 1];
        if (ReadFully(start / 8, source) < source.Length - 1) throw new InvalidDataException("The BZip2 stream is incomplete.");
        var shift = (int)(start % 8);
        var stream = new byte[HeaderBytes + (bits + MarkerBits + ChecksumBits + 7) / 8];
        _header.CopyTo(stream, 0);
        var blockBytes = (int)((bits + 7) / 8);
        for (var i = 0; i < blockBytes; i++) stream[HeaderBytes + i] = (byte)((source[i] << shift) | (source[i + 1] >> (8 - shift)));
        // The bits behind the block belong to the next one.
        if (bits % 8 != 0) stream[HeaderBytes + blockBytes - 1] &= (byte)(0xFF00 >> (int)(bits % 8));
        Append(stream, bits, EndMagic, MarkerBits);
        Append(stream, bits + MarkerBits, checksum, ChecksumBits);

        // A block holds at most 900 KB, but long runs of one byte are stored shortened and can expand it many times over.
        using var output = new MemoryStream(1024 * 1024);
        try
        {
            using var decoder = BZip2Stream.Create(new MemoryStream(stream), CompressionMode.Decompress, false);
            var buffer = new byte[81920];
            int count;
            while ((count = decoder.Read(buffer, 0, buffer.Length)) > 0)
            {
                _stop.Token.ThrowIfCancellationRequested();
                if (output.Length + count > _maximum) throw new InvalidDataException("The BZip2 stream exceeds its size limit.");
                output.Write(buffer, 0, count);
            }
        }
        // The decoder has several exceptions for damaged data and can also run past its own tables.
        catch (Exception ex) when (ex is not (OperationCanceledException or InvalidDataException or OutOfMemoryException))
        { throw new InvalidDataException("A BZip2 block is damaged.", ex); }
        return output.GetBuffer().AsMemory(0, (int)output.Length);
    }

    private static void Append(byte[] stream, long bit, ulong value, int count)
    {
        for (var i = count - 1; i >= 0; i--, bit++)
            if ((value >> i & 1) != 0) stream[HeaderBytes + bit / 8] |= (byte)(0x80 >> (int)(bit % 8));
    }

    private int ReadFully(long offset, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length && RandomAccess.Read(_file, buffer[total..], offset + total) is > 0 and var count) total += count;
        return total;
    }

    public override async ValueTask DisposeAsync()
    {
        if (_file.IsClosed) return;
        // Blocks still being decoded read the file; it is closed, and may be deleted, only after they stopped.
        await _stop.CancelAsync().ConfigureAwait(false);
        while (_decoding.TryDequeue(out var block)) await ((Task)block).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _file.Dispose();
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing) { if (disposing) DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
