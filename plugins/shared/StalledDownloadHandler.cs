namespace TypeWhisper.Plugin.Shared;

/// <summary>
/// Ends a download when the server sends nothing for a while. HttpClient.Timeout ends with the response headers when
/// the body is streamed, so a server that goes silent in the middle would keep a model download waiting forever.
/// Only the silence counts, not the length of the download: a slow connection keeps going.
/// </summary>
internal sealed class StalledDownloadHandler(TimeSpan? limit = null, HttpMessageHandler? inner = null)
    : DelegatingHandler(inner ?? new HttpClientHandler())
{
    private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(60);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await WithinAsync(_limit, token => new ValueTask<HttpResponseMessage>(base.SendAsync(request, token)), cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var watched = new StreamContent(new WatchedBody(body, _limit));
        foreach (var header in response.Content.Headers) watched.Headers.TryAddWithoutValidation(header.Key, header.Value);
        response.Content = watched;
        return response;
    }

    // The app recognizes the TimeoutException inside and shows its own text; older versions show this one.
    private static async ValueTask<T> WithinAsync<T>(TimeSpan limit, Func<CancellationToken, ValueTask<T>> wait, CancellationToken cancellationToken)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        silence.CancelAfter(limit);
        try { return await wait(silence.Token).ConfigureAwait(false); }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && silence.IsCancellationRequested)
        {
            throw new IOException($"The server has sent no data for {limit.TotalSeconds:0} seconds. Check your internet connection and start the download again.",
                new TimeoutException("The download stalled.", ex));
        }
    }

    private sealed class WatchedBody(Stream body, TimeSpan limit) : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            WithinAsync(limit, token => body.ReadAsync(buffer, token), cancellationToken);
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

        protected override void Dispose(bool disposing)
        {
            if (disposing) body.Dispose();
            base.Dispose(disposing);
        }
    }
}
