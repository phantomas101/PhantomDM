using System.Net;
using System.Text;

namespace PhantomDM.Tests;

/// <summary>
/// In-process HTTP server simulation for tests, implemented as an
/// <see cref="HttpMessageHandler"/> instead of a raw-TCP listener.
///
/// Why not real sockets? The development sandbox used for Phase 1 blocks
/// direct TCP connections from the test process, so a loopback server could
/// never be reached there. This simulation gives the same control the raw
/// server did — Range/206 responses, HEAD, chunked bodies without
/// Content-Length, per-chunk delays that honor cancellation, redirects, and
/// error statuses with Retry-After — without any socket or external network.
///
/// Honest limit: this verifies the engine's HTTP semantics and state
/// handling, not real socket behavior. Real-network verification happens
/// when the app is exercised on Windows / against real servers in later
/// phases (see PROJECT_STATUS.md).
/// </summary>
public sealed class SimulatedHttpServer : IDisposable
{
    private readonly List<TestRequest> _requests = [];
    private readonly object _requestsGate = new();

    public SimulatedHttpServer(Func<TestRequest, TestResponse> handler)
    {
        Handler = handler;
        MessageHandler = new SimulatedMessageHandler(this);
    }

    public Func<TestRequest, TestResponse> Handler { get; set; }

    /// <summary>Handler to inject into the engine's HttpClient.</summary>
    public HttpMessageHandler MessageHandler { get; }

    /// <summary>
    /// Fake base address. No DNS or socket is involved: every request to it
    /// is intercepted by <see cref="MessageHandler"/>.
    /// </summary>
    public Uri BaseUri => new("http://phantomdm.test/");

    public Uri UriFor(string path) => new(BaseUri, path.TrimStart('/'));

    public IReadOnlyList<TestRequest> Requests
    {
        get
        {
            lock (_requestsGate)
            {
                return _requests.ToList();
            }
        }
    }

    public void ClearRequests()
    {
        lock (_requestsGate)
        {
            _requests.Clear();
        }
    }

    /// <summary>HttpClient wired to this simulation, mirroring engine settings.</summary>
    public HttpClient CreateHttpClient() =>
        new(MessageHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    private void Record(TestRequest request)
    {
        lock (_requestsGate)
        {
            _requests.Add(request);
        }
    }

    public void Dispose() => MessageHandler.Dispose();

    private sealed class SimulatedMessageHandler(SimulatedHttpServer server) : HttpMessageHandler
    {
        private const int MaxRedirects = 10;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Follow redirects the way SocketsHttpHandler with
            // AllowAutoRedirect would, so the engine sees the final URL in
            // response.RequestMessage exactly as in production.
            for (var hop = 0; ; hop++)
            {
                var testRequest = Convert(request);
                server.Record(testRequest);
                var testResponse = server.Handler(testRequest);

                var location = testResponse.Headers
                    .FirstOrDefault(h => string.Equals(h.Name, "Location", StringComparison.OrdinalIgnoreCase))
                    .Value;

                if (!IsRedirect(testResponse.StatusCode) || string.IsNullOrEmpty(location))
                {
                    var response = BuildResponse(request, testResponse);
                    response.RequestMessage = request;
                    return Task.FromResult(response);
                }

                if (hop >= MaxRedirects)
                {
                    throw new HttpRequestException($"Too many redirects (>{MaxRedirects}).");
                }

                request = CreateRedirectRequest(request, testResponse.StatusCode, location);
            }
        }

        private static bool IsRedirect(int statusCode) =>
            statusCode is 301 or 302 or 303 or 307 or 308;

        private static HttpRequestMessage CreateRedirectRequest(
            HttpRequestMessage original, int statusCode, string location)
        {
            var method = original.Method;
            if (statusCode == 303 ||
                ((statusCode is 301 or 302) && method == HttpMethod.Post))
            {
                method = HttpMethod.Get;
            }

            var redirected = new HttpRequestMessage(
                method, new Uri(original.RequestUri!, location));
            foreach (var header in original.Headers)
            {
                if (!string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase))
                {
                    redirected.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            return redirected;
        }

        private static TestRequest Convert(HttpRequestMessage request)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers)
            {
                headers[header.Key] = string.Join(", ", header.Value);
            }

            // Range / If-Range are typed headers; format them exactly as
            // they would appear on the wire so tests can parse them.
            if (request.Headers.Range is not null)
            {
                headers["Range"] = request.Headers.Range.ToString();
            }

            if (request.Headers.IfRange is not null)
            {
                headers["If-Range"] = request.Headers.IfRange.ToString();
            }

            return new TestRequest(
                request.Method.Method,
                request.RequestUri?.AbsolutePath ?? "/",
                headers);
        }

        private static HttpResponseMessage BuildResponse(
            HttpRequestMessage request, TestResponse testResponse)
        {
            var isHead = request.Method == HttpMethod.Head;
            long? declaredLength = testResponse.Chunked || testResponse.OmitContentLength
                ? null
                : testResponse.ContentLengthOverride ?? testResponse.Body.Length;

            var content = new SimulatedContent(
                // A HEAD response declares the length but carries no body.
                isHead ? [] : testResponse.Body,
                declaredLength,
                Math.Max(1024, testResponse.ChunkSize),
                testResponse.DelayPerChunk);

            var response = new HttpResponseMessage((HttpStatusCode)testResponse.StatusCode)
            {
                ReasonPhrase = testResponse.ReasonPhrase,
                Content = content,
            };

            foreach (var (name, value) in testResponse.Headers)
            {
                switch (name.ToLowerInvariant())
                {
                    case "content-length":
                    case "transfer-encoding":
                        // Handled via declaredLength / Chunked above.
                        break;
                    case "content-type":
                    case "content-range":
                    case "content-disposition":
                    case "content-encoding":
                    case "content-language":
                    case "last-modified":
                    case "expires":
                        content.Headers.TryAddWithoutValidation(name, value);
                        break;
                    default:
                        response.Headers.TryAddWithoutValidation(name, value);
                        break;
                }
            }

            if (declaredLength.HasValue)
            {
                content.Headers.ContentLength = declaredLength.Value;
            }

            if (testResponse.Chunked)
            {
                response.Headers.TransferEncodingChunked = true;
            }

            return response;
        }
    }

    /// <summary>
    /// Response body that streams in fixed-size chunks with an optional
    /// delay between chunks, so slow-download behavior (pause mid-transfer)
    /// is reproducible without a network.
    /// </summary>
    private sealed class SimulatedContent(
        byte[] body, long? declaredLength, int chunkSize, TimeSpan delayPerChunk) : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() =>
            Task.FromResult<Stream>(new DelayedChunkStream(body, chunkSize, delayPerChunk));

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(
            Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            await using var source = new DelayedChunkStream(body, chunkSize, delayPerChunk);
            await source.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            if (declaredLength.HasValue)
            {
                length = declaredLength.Value;
                return true;
            }

            // Unknown length (chunked / omitted): HttpClient must see no
            // Content-Length, exactly like a real chunked response.
            length = 0;
            return false;
        }
    }

    private sealed class DelayedChunkStream(byte[] body, int chunkSize, TimeSpan delayPerChunk) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => body.Length;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= body.Length)
            {
                return 0;
            }

            // Delay between chunks (not before the first), honoring
            // cancellation so a paused download stops promptly.
            if (_position > 0 && delayPerChunk > TimeSpan.Zero)
            {
                await Task.Delay(delayPerChunk, cancellationToken).ConfigureAwait(false);
            }

            var count = Math.Min(chunkSize, Math.Min(buffer.Length, body.Length - _position));
            body.AsSpan(_position, count).CopyTo(buffer.Span);
            _position += count;
            return count;
        }

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            // Synchronous reads are not used by the engine; serve them
            // without delay rather than blocking a thread.
            var read = Math.Min(chunkSize, Math.Min(count, body.Length - _position));
            if (read <= 0)
            {
                return 0;
            }

            body.AsSpan(_position, read).CopyTo(buffer.AsSpan(offset));
            _position += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}

public sealed record TestRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers)
{
    public string? Range => Headers.TryGetValue("Range", out var value) ? value : null;
    public string? IfRange => Headers.TryGetValue("If-Range", out var value) ? value : null;

    /// <summary>Parses "bytes=start-end" range headers; null when absent/invalid.</summary>
    public (long From, long To)? ParsedRange
    {
        get
        {
            if (Range is null || !Range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var parts = Range["bytes=".Length..].Split('-');
            return parts.Length == 2 &&
                   long.TryParse(parts[0], out var from) &&
                   long.TryParse(parts[1], out var to)
                ? (from, to)
                : null;
        }
    }
}

public sealed class TestResponse
{
    public int StatusCode { get; init; } = 200;
    public string ReasonPhrase { get; init; } = "OK";
    public List<(string Name, string Value)> Headers { get; init; } = [];
    public byte[] Body { get; init; } = [];
    public bool Chunked { get; init; }
    public bool OmitContentLength { get; init; }
    public long? ContentLengthOverride { get; init; }
    public int ChunkSize { get; init; } = 64 * 1024;
    public TimeSpan DelayPerChunk { get; init; } = TimeSpan.Zero;

    public static TestResponse Status(int statusCode, string reason, params (string, string)[] headers) => new()
    {
        StatusCode = statusCode,
        ReasonPhrase = reason,
        Headers = headers.ToList(),
        Body = Encoding.UTF8.GetBytes(reason),
    };
}
