using System;
using System.Collections.Generic;

namespace PhantomDM.App.Models;

/// <summary>One media item reported by the browser extension through the native host pipe.</summary>
public sealed class MediaItem
{
    public string Url { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;        // "video" | "audio" | "stream" | other
    public string? ContentType { get; set; }
    public long? Size { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public long? Bitrate { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Referer { get; set; }
    public string? UserAgent { get; set; }
    public string? GroupId { get; set; }
    public string? FileName { get; set; }

    // Filled in by the inbox service from the envelope.
    public string PageUrl { get; set; } = string.Empty;
    public string PageTitle { get; set; } = string.Empty;
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.Now;

    public bool IsVideo => Kind.Equals("video", StringComparison.OrdinalIgnoreCase)
        || (ContentType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ?? false);

    public bool IsAudio => Kind.Equals("audio", StringComparison.OrdinalIgnoreCase)
        || (ContentType?.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ?? false);

    /// <summary>Only confirmed quality is shown; unknown stays blank (never guessed).</summary>
    public string QualityText => Width is > 0 && Height is > 0 ? $"{Width}x{Height}" : string.Empty;

    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(FileName)) return FileName!;
            if (Uri.TryCreate(Url, UriKind.Absolute, out var uri))
            {
                var name = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/'));
                var slash = name.LastIndexOf('/');
                if (slash >= 0) name = name[(slash + 1)..];
                if (name.Length > 0) return name;
                return uri.Host;
            }
            return Url;
        }
    }
}

public sealed class MediaDetectedEventArgs : EventArgs
{
    public MediaDetectedEventArgs(IReadOnlyList<MediaItem> items) => Items = items;
    public IReadOnlyList<MediaItem> Items { get; }
}

public sealed class DownloadRequestEventArgs : EventArgs
{
    public required string Url { get; init; }
    public string? PageUrl { get; init; }
    public string? Referer { get; init; }
    public string? UserAgent { get; init; }
    public string? FileName { get; init; }
}
