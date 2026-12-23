using System;
using System.Net;
using System.Net.Http;
using System.Threading;

namespace PhantomDM.App.Services;

/// <summary>Extra request headers captured from the browser extension (session only).</summary>
public sealed record RequestHeaders(string? Referer, string? UserAgent);

/// <summary>
/// Builds the HttpClient handed to a SegmentedDownloadEngine instance:
/// SocketsHttpHandler (proxy from settings, TLS verification always on —
/// never disabled) wrapped by the throttling handler and optional
/// referer/user-agent injection for media downloads.
/// </summary>
public sealed class HttpClientFactoryService
{
    private readonly SettingsService _settings;
    private readonly SpeedLimiterService _limiter;

    public HttpClientFactoryService(SettingsService settings, SpeedLimiterService limiter)
    {
        _settings = settings;
        _limiter = limiter;
    }

    public HttpClient Create(TokenBucket? perDownloadBucket, RequestHeaders? headers = null)
    {
        var sockets = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            // TLS certificate verification intentionally left at the secure default.
        };

        var s = _settings.Current;
        if (s.ProxyEnabled && !string.IsNullOrWhiteSpace(s.ProxyHost))
        {
            var proxy = new WebProxy(s.ProxyHost, s.ProxyPort);
            if (!string.IsNullOrWhiteSpace(s.ProxyUser))
            {
                proxy.Credentials = new NetworkCredential(s.ProxyUser, _settings.GetProxyPassword());
            }
            sockets.Proxy = proxy;
            sockets.UseProxy = true;
        }

        HttpMessageHandler handler = new ThrottlingHandler(sockets, _limiter.GlobalBucket, perDownloadBucket);
        if (headers is not null && (!string.IsNullOrWhiteSpace(headers.Referer) || !string.IsNullOrWhiteSpace(headers.UserAgent)))
        {
            handler = new HeaderInjectionHandler(handler, headers);
        }

        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private sealed class HeaderInjectionHandler : DelegatingHandler
    {
        private readonly RequestHeaders _headers;

        public HeaderInjectionHandler(HttpMessageHandler inner, RequestHeaders headers) : base(inner) =>
            _headers = headers;

        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(_headers.Referer)
                && Uri.TryCreate(_headers.Referer, UriKind.Absolute, out var referer))
            {
                request.Headers.Referrer = referer;
            }
            if (!string.IsNullOrWhiteSpace(_headers.UserAgent))
            {
                request.Headers.UserAgent.Clear();
                request.Headers.TryAddWithoutValidation("User-Agent", _headers.UserAgent);
            }
            return base.SendAsync(request, cancellationToken);
        }
    }
}
