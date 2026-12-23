using PhantomDM.Domain;

namespace PhantomDM.Application;

/// <summary>Engine-wide knobs. Defaults match the product specification.</summary>
public sealed class DownloadEngineOptions
{
    public static readonly int[] AllowedConnectionCounts = [1, 2, 4, 8, 16, 32, 64];

    public int DefaultConnectionCount { get; init; } = 8;

    /// <summary>Maximum consecutive failed attempts per segment before giving up.</summary>
    public int MaxRetries { get; init; } = 5;

    public int BufferSize { get; init; } = 81920;

    /// <summary>First retry delay; doubles each attempt up to <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often progress events and persisted segment state are refreshed.</summary>
    public TimeSpan ProgressInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Segments smaller than this are not worth splitting further.</summary>
    public long MinimumSegmentSize { get; init; } = 256 * 1024;

    public string UserAgent { get; init; } = "PhantomDM/0.1";

    public static int ValidateConnectionCount(int requested)
    {
        if (!AllowedConnectionCounts.Contains(requested))
        {
            throw new ArgumentOutOfRangeException(
                nameof(requested), requested,
                $"Connection count must be one of: {string.Join(", ", AllowedConnectionCounts)}.");
        }

        return requested;
    }
}

public sealed record DownloadRequest(
    Uri Url,
    string OutputDirectory,
    string? FileName = null,
    int ConnectionCount = 8,
    string? ExpectedSha256 = null,
    bool OverwriteExisting = false,
    string? SourcePage = null);

public sealed record DownloadProgress(
    Guid DownloadId,
    long DownloadedBytes,
    long? TotalBytes,
    double BytesPerSecond,
    TimeSpan? EstimatedTimeRemaining,
    int ActiveConnections,
    DownloadStatus Status)
{
    public double? PercentComplete =>
        TotalBytes is > 0 ? DownloadedBytes * 100.0 / TotalBytes.Value : null;
}

/// <summary>
/// The download engine contract used by the CLI now and the WPF UI later.
/// Cancelling the token pauses the download: state is persisted first, then
/// <see cref="OperationCanceledException"/> is thrown, and the download can be
/// resumed later (including by a new process) via <see cref="ResumeAsync"/>.
/// </summary>
public interface IDownloadEngine
{
    Task<DownloadProbeResult> ProbeAsync(Uri url, CancellationToken cancellationToken = default);

    Task<DownloadRecord> DownloadAsync(
        DownloadRequest request,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<DownloadRecord> ResumeAsync(
        Guid downloadId,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}

/// <summary>Persistence for downloads, segments, categories, and settings.</summary>
public interface IDownloadRepository
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task AddDownloadAsync(DownloadRecord record, IReadOnlyList<DownloadSegment> segments, CancellationToken cancellationToken = default);

    Task UpdateDownloadAsync(DownloadRecord record, CancellationToken cancellationToken = default);

    /// <summary>Persists the record and all of its segments in one transaction.</summary>
    Task SaveStateAsync(DownloadRecord record, IReadOnlyList<DownloadSegment> segments, CancellationToken cancellationToken = default);

    Task SaveSegmentProgressAsync(DownloadSegment segment, CancellationToken cancellationToken = default);

    Task<DownloadRecord?> GetDownloadAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DownloadRecord>> GetAllDownloadsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DownloadSegment>> GetSegmentsAsync(Guid downloadId, CancellationToken cancellationToken = default);

    Task DeleteDownloadAsync(Guid id, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Category>> GetCategoriesAsync(CancellationToken cancellationToken = default);

    Task<Category?> GetCategoryByNameAsync(string name, CancellationToken cancellationToken = default);

    Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default);

    Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default);
}
