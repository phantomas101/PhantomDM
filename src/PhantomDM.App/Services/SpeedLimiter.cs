using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PhantomDM.App.Services;

/// <summary>
/// Token bucket: RateBytesPerSecond == 0 means unlimited. WaitAsync reserves
/// tokens for a chunk and delays asynchronously until they are available.
/// One global instance is shared by every download (true aggregate cap);
/// each download may also have its own bucket. Rate can change live.
/// </summary>
public sealed class TokenBucket
{
    private readonly object _gate = new();
    private double _tokens;
    private DateTimeOffset _lastRefill = DateTimeOffset.UtcNow;
    private long _rate;

    public TokenBucket(long rateBytesPerSecond = 0) => _rate = rateBytesPerSecond;

    public long RateBytesPerSecond
    {
        get { lock (_gate) return _rate; }
        set
        {
            lock (_gate)
            {
                _rate = Math.Max(0, value);
                _tokens = Math.Min(_tokens, BurstCapacity);
                _lastRefill = DateTimeOffset.UtcNow;
            }
        }
    }

    // Allow a 1-second burst so small reads are not starved at low rates,
    // but never more than 256 KB of credit.
    private double BurstCapacity => _rate <= 0 ? 0 : Math.Min(_rate, 256 * 1024);

    public async Task WaitAsync(int byteCount, CancellationToken cancellationToken)
    {
        if (byteCount <= 0) return;
        TimeSpan delay;
        lock (_gate)
        {
            if (_rate <= 0) return;
            var now = DateTimeOffset.UtcNow;
            var elapsed = (now - _lastRefill).TotalSeconds;
            _lastRefill = now;
            _tokens = Math.Min(BurstCapacity, _tokens + elapsed * _rate);
            _tokens -= byteCount;
            delay = _tokens >= 0
                ? TimeSpan.Zero
                : TimeSpan.FromSeconds(-_tokens / _rate);
        }
        if (delay > TimeSpan.Zero)
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// DelegatingHandler that throttles the response body stream through the
/// global bucket and (optionally) a per-download bucket. The engine receives
/// an HttpClient built on this handler, so limiting is genuine: bytes are
/// only handed to the engine at the configured rate.
/// </summary>
public sealed class ThrottlingHandler : DelegatingHandler
{
    private readonly TokenBucket _global;
    private readonly TokenBucket? _perDownload;

    public ThrottlingHandler(HttpMessageHandler inner, TokenBucket global, TokenBucket? perDownload)
        : base(inner)
    {
        _global = global;
        _perDownload = perDownload;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content is null) return response;

        var original = response.Content;
        var stream = await original.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var throttled = new ThrottledStream(stream, _global, _perDownload);
        var content = new StreamContent(throttled);
        foreach (var header in original.Headers)
            content.Headers.TryAddWithoutValidation(header.Key, header.Value);
        response.Content = content;
        return response;
    }

    private sealed class ThrottledStream : Stream
    {
        private readonly Stream _inner;
        private readonly TokenBucket _global;
        private readonly TokenBucket? _perDownload;

        public ThrottledStream(Stream inner, TokenBucket global, TokenBucket? perDownload)
        {
            _inner = inner;
            _global = global;
            _perDownload = perDownload;
        }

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
            // Cap chunk size so a low rate still paces smoothly instead of
            // one huge read followed by a long stall.
            var limit = ChunkLimit();
            var slice = buffer.Length > limit ? buffer[..limit] : buffer;
            var read = await _inner.ReadAsync(slice, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                await _global.WaitAsync(read, cancellationToken).ConfigureAwait(false);
                if (_perDownload is not null)
                    await _perDownload.WaitAsync(read, cancellationToken).ConfigureAwait(false);
            }
            return read;
        }

        public override async Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var limit = Math.Min(count, ChunkLimit());
            var read = await _inner.ReadAsync(buffer.AsMemory(offset, limit), cancellationToken)
                .ConfigureAwait(false);
            if (read > 0)
            {
                await _global.WaitAsync(read, cancellationToken).ConfigureAwait(false);
                if (_perDownload is not null)
                    await _perDownload.WaitAsync(read, cancellationToken).ConfigureAwait(false);
            }
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        private int ChunkLimit()
        {
            var rate = _global.RateBytesPerSecond;
            if (_perDownload is not null && _perDownload.RateBytesPerSecond > 0)
                rate = rate > 0 ? Math.Min(rate, _perDownload.RateBytesPerSecond) : _perDownload.RateBytesPerSecond;
            if (rate <= 0) return 81920;
            // ~10 chunks per second at the configured rate, clamped.
            return (int)Math.Clamp(rate / 10, 1024, 81920);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await _inner.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }
    }
}

/// <summary>Owns the shared global bucket and builds per-download HttpClients.</summary>
public sealed class SpeedLimiterService
{
    public TokenBucket GlobalBucket { get; } = new();

    public void SetGlobalLimit(long? bytesPerSecond) =>
        GlobalBucket.RateBytesPerSecond = bytesPerSecond ?? 0;

    public static readonly (string LabelKey, long? BytesPerSecond)[] Presets =
    [
        ("Str_SpeedUnlimited", null),
        ("Str_Speed100K", 100L * 1024),
        ("Str_Speed250K", 250L * 1024),
        ("Str_Speed500K", 500L * 1024),
        ("Str_Speed1M", 1L * 1024 * 1024),
        ("Str_Speed2M", 2L * 1024 * 1024),
        ("Str_Speed5M", 5L * 1024 * 1024),
        ("Str_Speed10M", 10L * 1024 * 1024),
    ];
}
