namespace PhantomDM.Media;

public sealed record DashDownloadRequest(
    Uri Url,
    string OutputDirectory,
    string? FileName = null,
    int? MaxHeight = null,
    long? MaxBandwidth = null,
    string? PreferredAudioLanguage = null,
    bool IncludeAudio = true,
    bool IncludeSubtitles = true);

/// <summary>
/// Legal DASH downloader: unprotected static manifests and dynamic-manifest
/// snapshots (segments available at fetch time). ContentProtection (DRM) is
/// refused with <see cref="DrmProtectedException"/> before any segment fetch.
/// Multi-period manifests download the first period and say so in warnings.
/// </summary>
public sealed class DashDownloader
{
    private readonly SegmentTrackDownloader _tracks;
    private readonly MediaDownloadOptions _options;

    public DashDownloader(HttpClient httpClient, MediaDownloadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _options = options ?? new MediaDownloadOptions();
        _tracks = new SegmentTrackDownloader(httpClient, _options);
    }

    public async Task<DashManifest> ProbeAsync(Uri url, CancellationToken cancellationToken = default)
    {
        ValidateUrl(url);
        var xml = await _tracks.FetchTextAsync(url, cancellationToken).ConfigureAwait(false);
        return DashManifestParser.Parse(xml, url);
    }

    public async Task<MediaDownloadResult> DownloadAsync(
        DashDownloadRequest request,
        IProgress<MediaDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateUrl(request.Url);
        Directory.CreateDirectory(request.OutputDirectory);
        var warnings = new List<string>();
        var baseName = TrackNaming.BaseName(request.FileName, request.Url, "video");

        var manifest = await ProbeAsync(request.Url, cancellationToken).ConfigureAwait(false);
        if (manifest.IsDrmProtected)
        {
            throw new DrmProtectedException(manifest.ContentProtectionSchemeId);
        }

        if (manifest.Periods.Count > 1)
        {
            warnings.Add(
                $"Manifest has {manifest.Periods.Count} periods; only the first period was downloaded.");
        }

        if (manifest.IsDynamic)
        {
            warnings.Add("Dynamic manifest: downloaded the segments available at fetch time (snapshot).");
        }

        var period = manifest.Periods[0];
        var videoSet = period.AdaptationSets.FirstOrDefault(a => a.Kind == "video");
        var audioSet = request.IncludeAudio
            ? period.AdaptationSets
                .Where(a => a.Kind == "audio")
                .OrderByDescending(a => LanguageMatches(a.Language, request.PreferredAudioLanguage))
                .FirstOrDefault()
            : null;
        var subtitleSets = request.IncludeSubtitles
            ? period.AdaptationSets.Where(a => a.Kind == "text").ToList()
            : [];

        if (videoSet is null && audioSet is null)
        {
            throw new MediaManifestException("The DASH manifest has no video or audio adaptation set.");
        }

        string? videoPath = null;
        var description = string.Empty;
        if (videoSet is not null)
        {
            var representation = SelectRepresentation(
                videoSet.Representations, request.MaxHeight, request.MaxBandwidth);
            description = representation.Describe();
            var plan = DashManifestParser.BuildSegmentPlan(manifest, period, videoSet, representation);
            var extension = VideoExtension(videoSet, representation);
            videoPath = Path.Combine(request.OutputDirectory,
                audioSet is not null ? $"{baseName}.video{extension}" : $"{baseName}{extension}");
            await _tracks.DownloadAsync(
                "video", request.Url.AbsoluteUri, plan, videoPath,
                finalize: true, progress, cancellationToken).ConfigureAwait(false);
        }

        string? audioPath = null;
        if (audioSet is not null)
        {
            var representation = SelectRepresentation(audioSet.Representations, null, null);
            if (description.Length == 0)
            {
                description = representation.Describe();
            }

            var plan = DashManifestParser.BuildSegmentPlan(manifest, period, audioSet, representation);
            var extension = AudioExtension(audioSet, representation);
            audioPath = Path.Combine(request.OutputDirectory, $"{baseName}.audio{extension}");
            await _tracks.DownloadAsync(
                "audio", request.Url.AbsoluteUri + "#audio", plan, audioPath,
                finalize: true, progress, cancellationToken).ConfigureAwait(false);
        }

        var subtitlePaths = new List<string>();
        foreach (var subtitleSet in subtitleSets)
        {
            if (subtitleSet.Representations.Count == 0)
            {
                continue;
            }

            var representation = subtitleSet.Representations[0];
            var plan = DashManifestParser.BuildSegmentPlan(manifest, period, subtitleSet, representation);
            var language = string.IsNullOrEmpty(subtitleSet.Language) ? "sub" : subtitleSet.Language;
            var extension = (subtitleSet.MimeType ?? representation.MimeType ?? string.Empty)
                .Contains("ttml", StringComparison.OrdinalIgnoreCase) ? ".ttml" : ".vtt";
            var path = Path.Combine(request.OutputDirectory, $"{baseName}.{language}{extension}");
            await _tracks.DownloadAsync(
                "subtitles", request.Url.AbsoluteUri + "#sub-" + language, plan, path,
                finalize: true, progress, cancellationToken).ConfigureAwait(false);
            subtitlePaths.Add(path);
        }

        var (muxedPath, muxStatus, muxWarnings) = await TrackNaming.TryMuxAsync(
            _options, request.OutputDirectory, baseName, videoPath, audioPath, cancellationToken)
            .ConfigureAwait(false);
        warnings.AddRange(muxWarnings);

        return new MediaDownloadResult(
            videoPath, audioPath, subtitlePaths, muxedPath, muxStatus, description, warnings);
    }

    internal static DashRepresentation SelectRepresentation(
        IReadOnlyList<DashRepresentation> representations, int? maxHeight, long? maxBandwidth)
    {
        if (representations.Count == 0)
        {
            throw new MediaManifestException("Adaptation set has no representations.");
        }

        IEnumerable<DashRepresentation> pool = representations;
        if (maxBandwidth is { } cap)
        {
            var under = representations.Where(r => r.Bandwidth <= cap).ToList();
            pool = under.Count > 0 ? under : [representations.MinBy(r => r.Bandwidth)!];
        }

        if (maxHeight is { } heightCap)
        {
            var withHeight = pool.Where(r => r.Height is not null).ToList();
            if (withHeight.Count > 0)
            {
                var under = withHeight.Where(r => r.Height <= heightCap).ToList();
                pool = under.Count > 0 ? under : [withHeight.MinBy(r => r.Height)!];
            }
        }

        return pool.OrderByDescending(r => r.Bandwidth).First();
    }

    private static string VideoExtension(DashAdaptationSet set, DashRepresentation representation)
    {
        var mime = (representation.MimeType ?? set.MimeType ?? string.Empty).ToLowerInvariant();
        return mime.Contains("webm") ? ".webm" : ".mp4";
    }

    private static string AudioExtension(DashAdaptationSet set, DashRepresentation representation)
    {
        var mime = (representation.MimeType ?? set.MimeType ?? string.Empty).ToLowerInvariant();
        var codecs = (representation.Codecs ?? set.Codecs ?? string.Empty).ToLowerInvariant();
        if (mime.Contains("webm") || codecs.Contains("opus")) return ".webm";
        if (mime.Contains("mpeg") || codecs.Contains("mp3")) return ".mp3";
        return ".m4a";
    }

    private static bool LanguageMatches(string? actual, string? preferred) =>
        !string.IsNullOrEmpty(preferred) &&
        !string.IsNullOrEmpty(actual) &&
        (actual.Equals(preferred, StringComparison.OrdinalIgnoreCase) ||
         actual.StartsWith(preferred + "-", StringComparison.OrdinalIgnoreCase));

    private static void ValidateUrl(Uri url)
    {
        if (url.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Only http/https media URLs are supported.", nameof(url));
        }
    }
}
