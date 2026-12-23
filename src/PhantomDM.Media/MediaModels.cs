using PhantomDM.Domain;

namespace PhantomDM.Media;

/// <summary>Base type for media (HLS/DASH) failures.</summary>
public class MediaException : DownloadException
{
    public MediaException(string message) : base(message) { }
    public MediaException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// The stream is encrypted (HLS EXT-X-KEY with a method other than NONE).
/// PhantomDM does not decrypt protected streams; this is a hard refusal,
/// never a fallback that tries keys or bypasses.
/// </summary>
public sealed class EncryptedMediaException(string method)
    : MediaException(
        $"This stream is encrypted (EXT-X-KEY METHOD={method}). " +
        "PhantomDM only downloads unencrypted streams and will not bypass encryption.")
{
    public string Method { get; } = method;
}

/// <summary>The manifest declares ContentProtection (DRM). Hard refusal.</summary>
public sealed class DrmProtectedException(string? schemeId)
    : MediaException(
        "This stream is DRM-protected (ContentProtection" +
        (string.IsNullOrEmpty(schemeId) ? "" : $" scheme {schemeId}") +
        "). PhantomDM only downloads unprotected streams and will not bypass DRM.")
{
    public string? SchemeId { get; } = schemeId;
}

/// <summary>The manifest/playlist could not be parsed or is unsupported.</summary>
public sealed class MediaManifestException(string message) : MediaException(message);

/// <summary>Downloaded segments failed count/order/length verification.</summary>
public sealed class SegmentVerificationException(string message) : MediaException(message);

public enum MediaKind
{
    Unknown,
    Video,
    Audio,
    Subtitle,
    HlsPlaylist,
    DashManifest,
}

/// <summary>Knobs shared by the HLS and DASH downloaders.</summary>
public sealed class MediaDownloadOptions
{
    /// <summary>Maximum consecutive failed attempts per segment.</summary>
    public int MaxRetries { get; init; } = 5;
    public TimeSpan InitialRetryDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxParallelSegments { get; init; } = 4;
    public string UserAgent { get; init; } = "PhantomDM/0.1";

    /// <summary>Referer to send (from the page the media was detected on).</summary>
    public string? Referer { get; init; }

    /// <summary>
    /// Extra request headers supplied by the browser extension for this
    /// download only. Values are never logged or persisted.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Headers { get; init; }

    public bool OverwriteExisting { get; init; }

    /// <summary>Live HLS: stop capturing after this long and merge what arrived.</summary>
    public TimeSpan MaxLiveDuration { get; init; } = TimeSpan.FromHours(4);

    /// <summary>Live HLS poll interval; null derives it from target duration.</summary>
    public TimeSpan? LivePollInterval { get; init; }

    /// <summary>Try to mux separate video+audio tracks with ffmpeg when present.</summary>
    public bool AttemptMux { get; init; } = true;

    /// <summary>Explicit ffmpeg path; null searches PATH.</summary>
    public string? FfmpegPath { get; init; }

    /// <summary>Preferred mux container: "mp4" (default) or "mkv".</summary>
    public string MuxContainer { get; init; } = "mp4";
}

public sealed record MediaDownloadProgress(
    string Track,
    int SegmentsCompleted,
    int SegmentsTotal,
    long BytesDownloaded,
    string Status)
{
    public double? PercentComplete =>
        SegmentsTotal > 0 ? SegmentsCompleted * 100.0 / SegmentsTotal : null;
}

public enum MuxStatus
{
    /// <summary>Single track; nothing to mux.</summary>
    NotNeededSingleTrack,
    Muxed,
    FfmpegNotFound,
    MuxFailed,
    DisabledByOption,
}

public sealed record MediaDownloadResult(
    string? VideoPath,
    string? AudioPath,
    IReadOnlyList<string> SubtitlePaths,
    string? MuxedPath,
    MuxStatus MuxStatus,
    string SelectedVariantDescription,
    IReadOnlyList<string> Warnings);

/// <summary>One downloadable segment of a track, in playback order.</summary>
public sealed record MediaSegmentPlan(
    int Index,
    Uri Url,
    long? RangeFrom = null,
    long? RangeTo = null,
    double? DurationSeconds = null);
