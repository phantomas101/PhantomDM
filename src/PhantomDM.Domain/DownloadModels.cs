namespace PhantomDM.Domain;

public enum DownloadStatus
{
    Queued = 0,
    Probing = 1,
    Downloading = 2,
    Paused = 3,
    Completed = 4,
    Failed = 5,
    Canceled = 6,
}

public enum SegmentStatus
{
    Pending = 0,
    Downloading = 1,
    Completed = 2,
    Failed = 3,
    Paused = 4,
}

/// <summary>A single download job as persisted in the database.</summary>
public sealed class DownloadRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string FileName { get; set; } = string.Empty;
    public string OriginalUrl { get; set; } = string.Empty;
    public string? FinalUrl { get; set; }
    public string? SourcePage { get; set; }

    /// <summary>Total size in bytes when the server reports it; null when unknown.</summary>
    public long? FileSize { get; set; }

    public long DownloadedBytes { get; set; }

    /// <summary>Full path of the final file once the download completes.</summary>
    public string SavePath { get; set; } = string.Empty;

    /// <summary>Full path of the in-progress ".part" file.</summary>
    public string TemporaryPath { get; set; } = string.Empty;

    public DownloadStatus Status { get; set; } = DownloadStatus.Queued;
    public long? CategoryId { get; set; }
    public int ConnectionCount { get; set; } = 8;
    public long? SpeedLimitBytesPerSecond { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset LastUpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? ETag { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public bool SupportsResume { get; set; }
    public string? ErrorMessage { get; set; }
    public int Priority { get; set; }
    public int RetryCount { get; set; }
    public string? ExpectedSha256 { get; set; }

    /// <summary>True only when the user explicitly agreed to replace an existing final file.</summary>
    public bool OverwriteExisting { get; set; }
}

/// <summary>
/// One byte range of a download. <see cref="EndByte"/> is inclusive and is
/// null only for a single-stream download whose total size is unknown.
/// <see cref="DownloadedBytes"/> is only advanced after the bytes have been
/// written and flushed to the ".part" file, so persisted state never claims
/// data that is not on disk.
/// </summary>
public sealed class DownloadSegment
{
    public long Id { get; set; }
    public Guid DownloadId { get; set; }
    public int SegmentIndex { get; set; }
    public long StartByte { get; set; }
    public long? EndByte { get; set; }
    public long DownloadedBytes { get; set; }
    public SegmentStatus Status { get; set; } = SegmentStatus.Pending;
    public DateTimeOffset LastUpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Absolute offset of the next byte to request.</summary>
    public long CurrentPosition => StartByte + DownloadedBytes;

    public long? Length => EndByte.HasValue ? EndByte.Value - StartByte + 1 : null;

    public bool IsComplete => Length.HasValue && DownloadedBytes >= Length.Value;
}

public sealed class Category
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? FolderPath { get; set; }

    /// <summary>Comma-separated lower-case extensions without dots.</summary>
    public string Extensions { get; set; } = string.Empty;
}

/// <summary>Result of probing a URL before downloading it.</summary>
public sealed record DownloadProbeResult(
    Uri OriginalUrl,
    Uri FinalUrl,
    long? FileSize,
    bool SupportsRange,
    string? ETag,
    DateTimeOffset? LastModified,
    string SuggestedFileName,
    string? ContentType);
