using System.Globalization;
using System.Text.RegularExpressions;

namespace PhantomDM.Media;

/// <summary>One media item reported by the browser extension's detector.</summary>
public sealed record DetectedMediaItem(
    Uri Url,
    MediaKind Kind,
    string? PageUrl = null,
    string? PageTitle = null,
    string? ContentType = null,
    long? ContentLength = null,
    int? Width = null,
    int? Height = null,
    long? Bandwidth = null,
    string? Label = null);

/// <summary>Detected items that belong to the same video, best first.</summary>
public sealed record MediaItemGroup(
    string GroupKey,
    string? PageTitle,
    IReadOnlyList<DetectedMediaItem> Items)
{
    /// <summary>Highest-resolution (then highest-bandwidth) item, if any.</summary>
    public DetectedMediaItem? Best =>
        Items.OrderByDescending(i => i.Height ?? 0)
             .ThenByDescending(i => i.Bandwidth ?? 0)
             .ThenByDescending(i => i.ContentLength ?? 0)
             .FirstOrDefault();
}

/// <summary>
/// Pure helpers for Advanced Browser Video Detection (engine side):
/// classifying URLs/content types, parsing sizes, and grouping the many
/// URLs one video produces (variants, segments, qualities) into one entry.
/// Quality/size are only ever reported from manifest/extension data —
/// nothing here invents a resolution or size.
/// </summary>
public static partial class MediaDetection
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".m4v", ".mov", ".mkv", ".avi", ".wmv", ".flv", ".3gp", ".ts", ".m4s",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".m4a", ".aac", ".ogg", ".oga", ".wav", ".flac", ".opus", ".wma",
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".vtt", ".srt", ".ass", ".ssa", ".ttml",
    };

    public static MediaKind Classify(Uri? url, string? contentType = null, string? fileName = null)
    {
        var type = contentType?.Split(';')[0].Trim().ToLowerInvariant();
        switch (type)
        {
            case "application/vnd.apple.mpegurl":
            case "application/x-mpegurl":
            case "audio/mpegurl":
            case "audio/x-mpegurl":
                return MediaKind.HlsPlaylist;
            case "application/dash+xml":
                return MediaKind.DashManifest;
            case "text/vtt":
                return MediaKind.Subtitle;
        }

        if (type is not null)
        {
            if (type.StartsWith("video/", StringComparison.Ordinal))
            {
                return MediaKind.Video;
            }

            if (type.StartsWith("audio/", StringComparison.Ordinal))
            {
                return MediaKind.Audio;
            }
        }

        var name = fileName ?? (url is null ? null : Uri.UnescapeDataString(url.AbsolutePath));
        var extension = name is null ? string.Empty : Path.GetExtension(name);
        if (extension.Equals(".m3u8", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".m3u", StringComparison.OrdinalIgnoreCase))
        {
            return MediaKind.HlsPlaylist;
        }

        if (extension.Equals(".mpd", StringComparison.OrdinalIgnoreCase))
        {
            return MediaKind.DashManifest;
        }

        if (VideoExtensions.Contains(extension))
        {
            return MediaKind.Video;
        }

        if (AudioExtensions.Contains(extension))
        {
            return MediaKind.Audio;
        }

        if (SubtitleExtensions.Contains(extension))
        {
            return MediaKind.Subtitle;
        }

        return MediaKind.Unknown;
    }

    public static bool IsMedia(Uri? url, string? contentType = null) =>
        Classify(url, contentType) != MediaKind.Unknown;

    /// <summary>Parses a Content-Length header value; null when absent/invalid.</summary>
    public static long? ParseContentLength(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) &&
               length >= 0
            ? length
            : null;
    }

    /// <summary>
    /// Key for grouping items of the same video. When the page URL is known it
    /// dominates (all variants/qualities detected on one page are one video).
    /// Otherwise the media URL is normalized: host + directory + file stem
    /// with quality/resolution/segment tokens stripped, so
    /// <c>movie_1080p.mp4</c>, <c>movie_720p.mp4</c> and
    /// <c>movie/seg-00012.ts</c> group together while different titles do not.
    /// </summary>
    public static string ComputeGroupKey(Uri mediaUrl, Uri? pageUrl = null)
    {
        ArgumentNullException.ThrowIfNull(mediaUrl);
        if (pageUrl is not null && pageUrl.Scheme is "http" or "https")
        {
            return $"page:{pageUrl.Host.ToLowerInvariant()}{NormalizePath(pageUrl.AbsolutePath)}";
        }

        var path = Uri.UnescapeDataString(mediaUrl.AbsolutePath);
        var directory = path[..(path.LastIndexOf('/') + 1)];
        var fileName = path[(path.LastIndexOf('/') + 1)..];
        var stem = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        stem = QualityTokenRegex().Replace(stem, string.Empty);
        stem = SegmentTokenRegex().Replace(stem, string.Empty);
        stem = SeparatorsRegex().Replace(stem, "-").Trim('-');
        if (stem.Length == 0)
        {
            // Pure segment name (seg-00012.ts): group by its directory.
            stem = directory.Trim('/').Split('/').LastOrDefault()?.ToLowerInvariant() ?? "media";
            stem = QualityTokenRegex().Replace(stem, string.Empty).Trim('-', '_', '.');
        }

        return $"media:{mediaUrl.Host.ToLowerInvariant()}{NormalizePath(directory)}{stem}";
    }

    public static IReadOnlyList<MediaItemGroup> GroupItems(IEnumerable<DetectedMediaItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        return items
            .GroupBy(i => ComputeGroupKey(
                i.Url,
                Uri.TryCreate(i.PageUrl, UriKind.Absolute, out var page) ? page : null))
            .Select(g => new MediaItemGroup(
                g.Key,
                g.Select(i => i.PageTitle).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)),
                g.DistinctBy(i => i.Url.AbsoluteUri).ToList()))
            .ToList();
    }

    private static string NormalizePath(string path)
    {
        var normalized = Uri.UnescapeDataString(path).ToLowerInvariant();
        return normalized.Length > 1 ? normalized.TrimEnd('/') : normalized;
    }

    [GeneratedRegex(@"(?i)(^|[-_.])(2160|1440|1080|720|540|480|360|240|144)p?($|[-_.])|(?i)(^|[-_.])(uhd|fhd|hd|sd|4k|8k)($|[-_.])")]
    private static partial Regex QualityTokenRegex();

    [GeneratedRegex(@"(?i)(^|[-_.])(seg(ment)?|chunk|part|frag(ment)?)[-_.]?\d+($|[-_.])|[-_.]\d{3,}$")]
    private static partial Regex SegmentTokenRegex();

    [GeneratedRegex(@"[-_.]+")]
    private static partial Regex SeparatorsRegex();
}
