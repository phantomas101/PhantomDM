using System.Net;

namespace PhantomDM.Domain;

public class DownloadException : Exception
{
    public DownloadException(string message) : base(message) { }
    public DownloadException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>The server answered with a non-success HTTP status code.</summary>
public sealed class HttpDownloadException : DownloadException
{
    public HttpDownloadException(HttpStatusCode statusCode, TimeSpan? retryAfter = null)
        : base($"The server returned HTTP {(int)statusCode} ({statusCode}).")
    {
        StatusCode = statusCode;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode StatusCode { get; }
    public TimeSpan? RetryAfter { get; }

    public bool IsRetryable => StatusCode is
        HttpStatusCode.RequestTimeout or
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.InternalServerError or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;
}

/// <summary>
/// The remote file changed since the partial download was made. Merging old
/// and new bytes would corrupt the file, so the download must restart.
/// </summary>
public sealed class RemoteFileChangedException : DownloadException
{
    public RemoteFileChangedException(string detail)
        : base($"The file on the server changed ({detail}). Restart the download from the beginning instead of resuming.")
    {
    }
}

public sealed class HashMismatchException : DownloadException
{
    public HashMismatchException(string expected, string actual)
        : base($"SHA-256 verification failed. Expected {expected}, computed {actual}. The partial file was kept and not renamed.")
    {
        Expected = expected;
        Actual = actual;
    }

    public string Expected { get; }
    public string Actual { get; }
}
