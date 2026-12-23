using System.Net;

namespace PhantomDM.Application.Limiting;

/// <summary>
/// <see cref="DelegatingHandler"/> that throttles response-body reads through
/// a shared (global) <see cref="TokenBucket"/> and/or a per-download bucket.
/// Put it in the HttpClient pipeline between the engine and the transport:
/// <c>new HttpClient(new ThrottlingHandler(global, perDownload) { InnerHandler = new SocketsHttpHandler() })</c>.
/// Both buckets may be null/unlimited, in which case reads pass through
/// untouched (the body stream is not even wrapped).
/// </summary>
public sealed class ThrottlingHandler : DelegatingHandler
{
    private readonly TokenBucket? _globalBucket;
    private readonly TokenBucket? _perDownloadBucket;
    private readonly int _chunkSize;

    public ThrottlingHandler(TokenBucket? globalBucket = null, TokenBucket? perDownloadBucket = null, int chunkSize = 32 * 1024)
    {
        _globalBucket = globalBucket;
        _perDownloadBucket = perDownloadBucket;
        _chunkSize = Math.Max(1024, chunkSize);
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content is null || !IsThrottlingActive())
        {
            return response;
        }

        var inner = response.Content;
        var wrapped = new ThrottledContent(inner, _globalBucket, _perDownloadBucket, _chunkSize);
        foreach (var header in inner.Headers)
        {
            wrapped.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        response.Content = wrapped;
        return response;
    }

    private bool IsThrottlingActive() =>
        (_globalBucket is not null && !_globalBucket.IsUnlimited) ||
        (_perDownloadBucket is not null && !_perDownloadBucket.IsUnlimited);

    private sealed class ThrottledContent(
        HttpContent inner, TokenBucket? global, TokenBucket? perDownload, int chunkSize) : HttpContent
    {
        protected override async Task<Stream> CreateContentReadStreamAsync() =>
            new ThrottledStream(
                await inner.ReadAsStreamAsync().ConfigureAwait(false),
                global, perDownload, chunkSize);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var source = await CreateContentReadStreamAsync().ConfigureAwait(false);
            await source.CopyToAsync(stream, chunkSize, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            if (inner.Headers.ContentLength is { } declared)
            {
                length = declared;
                return true;
            }

            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ThrottledStream(
        Stream inner, TokenBucket? global, TokenBucket? perDownload, int chunkSize) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var slice = buffer.Length > chunkSize ? buffer[..chunkSize] : buffer;
            var read = await inner.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                if (global is not null)
                {
                    await global.WaitAsync(read, cancellationToken).ConfigureAwait(false);
                }

                if (perDownload is not null)
                {
                    await perDownload.WaitAsync(read, cancellationToken).ConfigureAwait(false);
                }
            }

            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
