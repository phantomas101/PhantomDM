using System.Globalization;

namespace PhantomDM.Media;

public sealed record HlsVariant(
    Uri Url,
    long Bandwidth,
    long? AverageBandwidth,
    int? Width,
    int? Height,
    string? Codecs,
    double? FrameRate,
    string? AudioGroupId,
    string? SubtitleGroupId,
    string? Name)
{
    public string Describe() =>
        (Width is not null && Height is not null ? $"{Width}x{Height} " : "") +
        $"{Bandwidth / 1000} kbps" +
        (string.IsNullOrEmpty(Codecs) ? "" : $" ({Codecs})");
}

public sealed record HlsRendition(
    string Type, // AUDIO or SUBTITLES
    string GroupId,
    string Name,
    string? Language,
    Uri? Url,
    bool IsDefault,
    bool AutoSelect,
    string? Channels);

public sealed record HlsMasterPlaylist(
    Uri SourceUrl,
    IReadOnlyList<HlsVariant> Variants,
    IReadOnlyList<HlsRendition> Renditions)
{
    public IReadOnlyList<HlsRendition> AudioRenditions(string? groupId) =>
        Renditions.Where(r => r.Type == "AUDIO" && (groupId is null || r.GroupId == groupId)).ToList();

    public IReadOnlyList<HlsRendition> SubtitleRenditions(string? groupId) =>
        Renditions.Where(r => r.Type == "SUBTITLES" && (groupId is null || r.GroupId == groupId)).ToList();
}

public sealed record HlsSegment(
    Uri Url,
    double DurationSeconds,
    long SequenceNumber,
    long? ByteRangeLength = null,
    long? ByteRangeOffset = null);

public sealed record HlsMediaPlaylist(
    Uri SourceUrl,
    double? TargetDurationSeconds,
    long MediaSequence,
    IReadOnlyList<HlsSegment> Segments,
    Uri? InitSegmentUrl,
    long? InitByteRangeLength,
    long? InitByteRangeOffset,
    string? EncryptionMethod,
    bool HasEndList,
    string? PlaylistType)
{
    /// <summary>Live/event playlist without EXT-X-ENDLIST.</summary>
    public bool IsLive => !HasEndList;

    public double TotalDurationSeconds => Segments.Sum(s => s.DurationSeconds);
}

/// <summary>
/// HLS playlist parsing (RFC 8216 subset PhantomDM downloads): master
/// playlists with variants and audio/subtitle renditions, media playlists
/// with segments, EXT-X-MAP init segments, EXT-X-BYTERANGE, and EXT-X-KEY
/// detection. Encryption is only <i>reported</i> here; the downloader refuses
/// anything but METHOD=NONE — there is no key fetching or decryption.
/// Relative URLs resolve against the playlist URL.
/// </summary>
public static class HlsPlaylistParser
{
    public static bool IsMasterPlaylist(string text) =>
        text.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal);

    public static void EnsurePlaylist(string text, Uri sourceUrl)
    {
        if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
        {
            throw new MediaManifestException(
                $"The response from {sourceUrl.Host} is not an HLS playlist (missing #EXTM3U).");
        }
    }

    public static HlsMasterPlaylist ParseMaster(string text, Uri sourceUrl)
    {
        EnsurePlaylist(text, sourceUrl);
        var variants = new List<HlsVariant>();
        var renditions = new List<HlsRendition>();
        Dictionary<string, string>? pendingVariant = null;

        foreach (var rawLine in Lines(text))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(line["#EXT-X-MEDIA:".Length..]);
                var type = Get(attrs, "TYPE")?.ToUpperInvariant() ?? string.Empty;
                if (type is "AUDIO" or "SUBTITLES")
                {
                    renditions.Add(new HlsRendition(
                        type,
                        Get(attrs, "GROUP-ID") ?? string.Empty,
                        Get(attrs, "NAME") ?? string.Empty,
                        Get(attrs, "LANGUAGE"),
                        Resolve(sourceUrl, Get(attrs, "URI")),
                        IsYes(Get(attrs, "DEFAULT")),
                        IsYes(Get(attrs, "AUTOSELECT")),
                        Get(attrs, "CHANNELS")));
                }
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                pendingVariant = ParseAttributes(line["#EXT-X-STREAM-INF:".Length..]);
            }
            else if (!line.StartsWith('#') && pendingVariant is not null)
            {
                var attrs = pendingVariant;
                pendingVariant = null;
                int? width = null, height = null;
                var resolution = Get(attrs, "RESOLUTION");
                if (resolution is not null)
                {
                    var parts = resolution.Split('x', 'X');
                    if (parts.Length == 2 &&
                        int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                    {
                        width = w;
                        height = h;
                    }
                }

                variants.Add(new HlsVariant(
                    Resolve(sourceUrl, line)!,
                    ParseLong(Get(attrs, "BANDWIDTH")) ?? 0,
                    ParseLong(Get(attrs, "AVERAGE-BANDWIDTH")),
                    width, height,
                    Get(attrs, "CODECS"),
                    ParseDouble(Get(attrs, "FRAME-RATE")),
                    Get(attrs, "AUDIO"),
                    Get(attrs, "SUBTITLES"),
                    Get(attrs, "NAME")));
            }
        }

        if (variants.Count == 0)
        {
            throw new MediaManifestException("The HLS master playlist contains no variants.");
        }

        return new HlsMasterPlaylist(sourceUrl, variants, renditions);
    }

    public static HlsMediaPlaylist ParseMedia(string text, Uri sourceUrl)
    {
        EnsurePlaylist(text, sourceUrl);
        var segments = new List<HlsSegment>();
        double? targetDuration = null;
        long mediaSequence = 0;
        Uri? initUrl = null;
        long? initLength = null, initOffset = null;
        string? encryptionMethod = null;
        var hasEndList = false;
        string? playlistType = null;

        double pendingDuration = 0;
        long? pendingRangeLength = null, pendingRangeOffset = null;
        long nextRangeOffset = 0;

        foreach (var rawLine in Lines(text))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal))
            {
                targetDuration = ParseDouble(Value(line));
            }
            else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                mediaSequence = ParseLong(Value(line)) ?? 0;
            }
            else if (line.StartsWith("#EXT-X-PLAYLIST-TYPE:", StringComparison.Ordinal))
            {
                playlistType = Value(line);
            }
            else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(line["#EXT-X-MAP:".Length..]);
                initUrl = Resolve(sourceUrl, Get(attrs, "URI"));
                (initLength, initOffset) = ParseByteRange(Get(attrs, "BYTERANGE"));
            }
            else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var attrs = ParseAttributes(line["#EXT-X-KEY:".Length..]);
                var method = Get(attrs, "METHOD")?.ToUpperInvariant();
                if (!string.IsNullOrEmpty(method) && method != "NONE")
                {
                    encryptionMethod = method;
                }
            }
            else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal))
            {
                (pendingRangeLength, pendingRangeOffset) = ParseByteRange(Value(line));
                pendingRangeOffset ??= nextRangeOffset;
            }
            else if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
            {
                var value = Value(line).Split(',')[0];
                pendingDuration = ParseDouble(value) ?? 0;
            }
            else if (line == "#EXT-X-ENDLIST")
            {
                hasEndList = true;
            }
            else if (!line.StartsWith('#'))
            {
                segments.Add(new HlsSegment(
                    Resolve(sourceUrl, line)!,
                    pendingDuration,
                    mediaSequence + segments.Count,
                    pendingRangeLength,
                    pendingRangeOffset));
                if (pendingRangeLength is not null)
                {
                    nextRangeOffset = (pendingRangeOffset ?? 0) + pendingRangeLength.Value;
                }

                pendingDuration = 0;
                pendingRangeLength = null;
                pendingRangeOffset = null;
            }
        }

        return new HlsMediaPlaylist(
            sourceUrl, targetDuration, mediaSequence, segments,
            initUrl, initLength, initOffset, encryptionMethod, hasEndList, playlistType);
    }

    /// <summary>
    /// Picks a variant: best (highest bandwidth) by default; with
    /// <paramref name="maxHeight"/> the highest variant at or under the cap
    /// (or the smallest above it when none fit); with
    /// <paramref name="maxBandwidth"/> the highest bandwidth at or under it.
    /// </summary>
    public static HlsVariant SelectVariant(
        IReadOnlyList<HlsVariant> variants, int? maxHeight = null, long? maxBandwidth = null)
    {
        if (variants.Count == 0)
        {
            throw new MediaManifestException("No HLS variants to select from.");
        }

        IEnumerable<HlsVariant> pool = variants;
        if (maxBandwidth is { } cap)
        {
            var under = variants.Where(v => v.Bandwidth <= cap).ToList();
            pool = under.Count > 0 ? under : [variants.MinBy(v => v.Bandwidth)!];
        }

        if (maxHeight is { } heightCap)
        {
            var withHeight = pool.Where(v => v.Height is not null).ToList();
            if (withHeight.Count > 0)
            {
                var under = withHeight.Where(v => v.Height <= heightCap).ToList();
                pool = under.Count > 0
                    ? under
                    : [withHeight.MinBy(v => v.Height)!];
            }
        }

        return pool.OrderByDescending(v => v.Bandwidth).First();
    }

    // ------------------------------------------------------------- helpers

    internal static IEnumerable<string> Lines(string text) => text.Split('\n');

    private static string Value(string line) => line[(line.IndexOf(':') + 1)..].Trim();

    private static string? Get(Dictionary<string, string> attrs, string key) =>
        attrs.TryGetValue(key, out var value) ? value : null;

    private static bool IsYes(string? value) =>
        string.Equals(value, "YES", StringComparison.OrdinalIgnoreCase);

    private static long? ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;

    private static double? ParseDouble(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;

    private static (long? Length, long? Offset) ParseByteRange(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return (null, null);
        }

        var parts = value.Split('@');
        var length = ParseLong(parts[0]);
        var offset = parts.Length > 1 ? ParseLong(parts[1]) : null;
        return (length, offset);
    }

    internal static Uri? Resolve(Uri baseUrl, string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        return new Uri(baseUrl, reference.Trim());
    }

    /// <summary>Parses an HLS attribute list, honoring quoted commas/equals.</summary>
    internal static Dictionary<string, string> ParseAttributes(string text)
    {
        var attrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var i = 0;
        while (i < text.Length)
        {
            var eq = text.IndexOf('=', i);
            if (eq < 0)
            {
                break;
            }

            var key = text[i..eq].Trim();
            i = eq + 1;
            string value;
            if (i < text.Length && text[i] == '"')
            {
                var end = text.IndexOf('"', i + 1);
                if (end < 0)
                {
                    end = text.Length;
                }

                value = text[(i + 1)..end];
                i = Math.Min(end + 1, text.Length);
                if (i < text.Length && text[i] == ',')
                {
                    i++;
                }
            }
            else
            {
                var end = text.IndexOf(',', i);
                if (end < 0)
                {
                    end = text.Length;
                }

                value = text[i..end].Trim();
                i = Math.Min(end + 1, text.Length);
            }

            if (key.Length > 0)
            {
                attrs[key] = value;
            }
        }

        return attrs;
    }
}
