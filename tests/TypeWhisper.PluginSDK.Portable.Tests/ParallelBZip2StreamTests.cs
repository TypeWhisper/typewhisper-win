using SharpCompress.Compressors;
using SharpCompress.Compressors.BZip2;
using TypeWhisper.Plugin.ParakeetCtc;

namespace TypeWhisper.PluginSDK.Portable.Tests;

public sealed class ParallelBZip2StreamTests : IDisposable
{
    private const long Maximum = 64 * 1024 * 1024;
    private readonly string _path = Path.Combine(Path.GetTempPath(), "parallel-bzip2-test-" + Guid.NewGuid());

    // Compressing takes most of the time, so the tests share the streams.
    private static readonly Lazy<(byte[] Content, byte[] Compressed)[]> Samples = new(() =>
        [.. Enumerable.Range(1, 3).AsParallel().AsOrdered().Select(seed => Content(seed)).Select(content => (content, Compress(content)))]);

    // Random bytes with runs in between, long enough for several blocks.
    private static byte[] Content(int seed)
    {
        var random = new Random(seed);
        var content = new byte[2_200_000];
        random.NextBytes(content);
        for (var i = 0; i < 50; i++) content.AsSpan(random.Next(content.Length - 5000), random.Next(5000)).Fill((byte)i);
        return content;
    }

    private static byte[] Compress(byte[] content)
    {
        using var compressed = new MemoryStream();
        using (var compressor = BZip2Stream.Create(compressed, CompressionMode.Compress, false, leaveOpen: true))
        {
            compressor.Write(content);
            compressor.Finish();
        }
        return compressed.ToArray();
    }

    // The bit positions of the 48-bit number that starts every block.
    private static List<long> Blocks(byte[] compressed)
    {
        var blocks = new List<long>();
        ulong window = 0;
        for (long bit = 0; bit < compressed.Length * 8L; bit++)
        {
            window = (window << 1 | (uint)(compressed[bit / 8] >> (int)(7 - bit % 8) & 1)) & 0xFFFFFFFFFFFF;
            if (window == 0x314159265359) blocks.Add(bit - 47);
        }
        return blocks;
    }

    private async Task<byte[]> ReadAsync(byte[] compressed, int parallel = 4, long maximum = Maximum)
    {
        await File.WriteAllBytesAsync(_path, compressed);
        await using var input = new ParallelBZip2Stream(_path, maximum, CancellationToken.None, parallel);
        using var output = new MemoryStream();
        await input.CopyToAsync(output);
        return output.ToArray();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(16)]
    public async Task BlocksAtAnyBitPositionAreReadInOrder(int parallel)
    {
        var positions = new HashSet<long>();
        foreach (var (content, compressed) in Samples.Value)
        {
            positions.UnionWith(Blocks(compressed).Select(bit => bit % 8));
            Assert.Equal(content, await ReadAsync(compressed, parallel));
        }
        Assert.True(positions.Count >= 4, "The blocks start at too few different bit positions.");
    }

    [Fact]
    public async Task AnEmptyStreamHasNoContent() => Assert.Empty(await ReadAsync(Compress([])));

    [Fact]
    public async Task OnlyTheFirstOfSeveralStreamsIsRead() =>
        Assert.Equal(new byte[] { 1, 2, 3 }, await ReadAsync([.. Compress([1, 2, 3]), .. Compress([4, 5, 6])]));

    [Fact]
    public async Task DamagedContentIsRejected()
    {
        var intact = Samples.Value[0].Compressed;
        var second = Blocks(intact)[1];
        var damaged = new Dictionary<string, byte[]>
        {
            ["content of a block"] = Flip(intact, second + 2_000_000),
            // The block still decodes, but to other bytes; only its checksum shows that.
            ["first byte of a block"] = Flip(intact, second + 104),
            ["checksum of a block"] = Flip(intact, second + 50),
            ["start of a block"] = Flip(intact, second + 5),
            ["checksum of the stream"] = Flip(intact, intact.Length * 8L - 12),
            ["missing end"] = intact[..(intact.Length / 2)],
            ["header"] = Flip(intact, 3),
            ["no content"] = [],
        };
        foreach (var (name, compressed) in damaged)
            Assert.True(await Record.ExceptionAsync(() => ReadAsync(compressed)) is InvalidDataException, name);

        static byte[] Flip(byte[] source, long bit)
        {
            var copy = source.ToArray();
            copy[bit / 8] ^= (byte)(0x80 >> (int)(bit % 8));
            return copy;
        }
    }

    [Fact]
    public async Task TheSizeLimitCoversOneBlockAndAllBlocksTogether()
    {
        // Twenty million equal bytes fit into one block.
        var run = Compress(new byte[20_000_000]);
        Assert.Single(Blocks(run));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(run, maximum: 19_999_999));
        Assert.Equal(20_000_000, (await ReadAsync(run, maximum: 20_000_000)).Length);
        var several = Samples.Value[0].Compressed;
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadAsync(several, maximum: 2_199_999));
        Assert.Equal(2_200_000, (await ReadAsync(several, maximum: 2_200_000)).Length);
    }

    [Fact]
    public async Task CancellationStopsReadingAndDisposalReleasesTheFile()
    {
        await File.WriteAllBytesAsync(_path, Samples.Value[0].Compressed);
        using var cancellation = new CancellationTokenSource();
        var input = new ParallelBZip2Stream(_path, Maximum, cancellation.Token, parallel: 2);
        var buffer = new byte[100_000];
        Assert.True(await input.ReadAsync(buffer, cancellation.Token) > 0);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => input.CopyToAsync(Stream.Null));
        await input.DisposeAsync();
        await input.DisposeAsync();
        using var exclusive = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose() => File.Delete(_path);
}
