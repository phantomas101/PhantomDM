namespace PhantomDM.Media;

public sealed record HlsDownloadRequest(
    Uri Url,
    string OutputDirectory,
    string? FileName = null,
    int? MaxHeight = null,
    long? MaxBandwidth = null,
    string? PreferredAudioLanguage = null,
    bool IncludeAudio = true,
    bool IncludeSubtitles = true,
    IReadOnlyList<string>? SubtitleLanguages = null,
    bool DownloadAllSubtitles = false);

public sealed record HlsProbeResult(
    bool IsMaster,
    HlsMasterPlaylist? Master,
    HlsMediaPlaylist? Media);

/// <summary>
/// Legal HLS downloader: unencrypted VOD and live playlists only.
/// Encrypted streams (EXT-X-KEY other than NONE) are refused with
/// <see cref="EncryptedMediaException"/> before any segment is fetched.
/// Live playlists are polled until EXT-X-ENDLIST, cancellation, or
/// <see cref="MediaDownloadOptions.MaxLiveDuration"/> (then what was
/// captured is merged and a warning is returned).
/// </summary>
public sealed class HlsDownloader
{
    private readonly SegmentTrackDownloader _tracks;
    private readonly MediaDownloadOptions _options;

    public HlsDownloader(HttpClient httpClient, MediaDownloadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _options = options ?? new MediaDownloadOptions();
        _tracks = new SegmentTrackDownloader(httpClient, _options);
    }

    public async Task<HlsProbeResult> ProbeAsync(Uri url, CancellationToken cancellationToken = default)
    {
        ValidateUrl(url);
        var text = await _tracks.FetchTextAsync(url, cancellationToken).ConfigureAwait(false);
        return HlsPlaylistParser.IsMasterPlaylist(text)
            ? new HlsProbeResult(true, HlsPlaylistParser.ParseMaster(text, url), null)
            : new HlsProbeResult(false, null, HlsPlaylistParser.ParseMedia(text, url));
    }

    public async Task<MediaDownloadResult> DownloadAsync(
        HlsDownloadRequest request,
        IProgress<MediaDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateUrl(request.Url);
        Directory.CreateDirectory(request.OutputDirectory);
        var warnings = new List<string>();
        var baseName = TrackNaming.BaseName(request.FileName, request.Url, "video");

        var text = await _tracks.FetchTextAsync(request.Url, cancellationToken).ConfigureAwait(false);

        Uri variantUrl;
        string variantDescription;
        HlsRendition? audioRendition = null;
        var subtitleRenditions = new List<HlsRendition>();

        if (HlsPlaylistParser.IsMasterPlaylist(text))
        {
            var master = HlsPlaylistParser.ParseMaster(text, request.Url);
            var variant = HlsPlaylistParser.SelectVariant(
                master.Variants, request.MaxHeight, request.MaxBandwidth);
            variantUrl = variant.Url;
            variantDescription = variant.Describe();

            if (request.IncludeAudio && variant.AudioGroupId is not null)
            {
                var audios = master.AudioRenditions(variant.AudioGroupId)
                    .Where(r => r.Url is not null).ToList();
                audioRendition =
                    audios.FirstOrDefault(r => LanguageMatches(r.Language, request.PreferredAudioLanguage)) ??
                    audios.FirstOrDefault(r => r.IsDefault) ??
                    audios.FirstOrDefault();
            }

            if (request.IncludeSubtitles && variant.SubtitleGroupId is not null)
            {
                var subtitles = master.SubtitleRenditions(variant.SubtitleGroupId)
                    .Where(r => r.Url is not null).ToList();
                if (request.DownloadAllSubtitles)
                {
                    subtitleRenditions = subtitles;
                }
                else if (request.SubtitleLanguages is { Count: > 0 } languages)
                {
                    subtitleRenditions = subtitles
                        .Where(r => languages.Any(l => LanguageMatches(r.Language, l)))
                        .ToList();
                }
                else
                {
                    var chosen = subtitles.FirstOrDefault(r => r.IsDefault) ?? subtitles.FirstOrDefault();
                    if (chosen is not null)
                    {
                        subtitleRenditions = [chosen];
                    }
                }
            }
        }
        else
        {
            variantUrl = request.Url;
            variantDescription = "single media playlist";
        }

        var hasSeparateAudio = audioRendition is not null;
        var videoExtensionHint = ".ts"; // refined after first playlist fetch below

        // Fetch the variant playlist once up front to refuse encryption and
        // learn the container before choosing the output name.
        var variantText = variantUrl == request.Url && !HlsPlaylistParser.IsMasterPlaylist(text)
            ? text
            : await _tracks.FetchTextAsync(variantUrl, cancellationToken).ConfigureAwait(false);
        var firstPlaylist = HlsPlaylistParser.ParseMedia(variantText, variantUrl);
        EnsureNotEncrypted(firstPlaylist);
        videoExtensionHint = firstPlaylist.InitSegmentUrl is not null
            ? ".mp4"
            : TrackNaming.SegmentExtension(firstPlaylist.Segments.FirstOrDefault()?.Url, ".ts");

        var videoPath = Path.Combine(request.OutputDirectory,
            hasSeparateAudio ? $"{baseName}.video{videoExtensionHint}" : $"{baseName}{videoExtensionHint}");

        await DownloadMediaPlaylistAsync(
            "video", variantUrl, firstPlaylist, videoPath, warnings, progress, cancellationToken)
            .ConfigureAwait(false);

        string? audioPath = null;
        if (audioRendition?.Url is not null)
        {
            var audioPlaylistText = await _tracks.FetchTextAsync(audioRendition.Url, cancellationToken)
                .ConfigureAwait(false);
            var audioPlaylist = HlsPlaylistParser.ParseMedia(audioPlaylistText, audioRendition.Url);
            EnsureNotEncrypted(audioPlaylist);
            var audioExtension = audioPlaylist.InitSegmentUrl is not null
                ? ".m4a"
                : TrackNaming.SegmentExtension(audioPlaylist.Segments.FirstOrDefault()?.Url, ".m4a");
            audioPath = Path.Combine(request.OutputDirectory, $"{baseName}.audio{audioExtension}");
            await DownloadMediaPlaylistAsync(
                "audio", audioRendition.Url, audioPlaylist, audioPath, warnings, progress, cancellationToken)
                .ConfigureAwait(false);
        }

        var subtitlePaths = new List<string>();
        foreach (var subtitle in subtitleRenditions)
        {
            var path = await DownloadSubtitleAsync(
                subtitle, request.OutputDirectory, baseName, progress, cancellationToken)
                .ConfigureAwait(false);
            if (path is not null)
            {
                subtitlePaths.Add(path);
            }
        }

        var (muxedPath, muxStatus, muxWarnings) = await TrackNaming.TryMuxAsync(
            _options, request.OutputDirectory, baseName, videoPath, audioPath, cancellationToken)
            .ConfigureAwait(false);
        warnings.AddRange(muxWarnings);

        return new MediaDownloadResult(
            videoPath, audioPath, subtitlePaths, muxedPath, muxStatus,
            variantDescription, warnings);
    }

    private async Task<string?> DownloadSubtitleAsync(
        HlsRendition subtitle,
        string outputDirectory,
        string baseName,
        IProgress<MediaDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (subtitle.Url is null)
        {
            return null;
        }

        var text = await _tracks.FetchTextAsync(subtitle.Url, cancellationToken).ConfigureAwait(false);
        var language = string.IsNullOrEmpty(subtitle.Language) ? "sub" : subtitle.Language;
        var path = Path.Combine(outputDirectory, $"{baseName}.{language}.vtt");

        if (text.TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
        {
            // Direct WebVTT file.
            await File.WriteAllTextAsync(path, text, cancellationToken).ConfigureAwait(false);
            progress?.Report(new MediaDownloadProgress("subtitles", 1, 1, text.Length, "completed"));
            return path;
        }

        // Subtitle media playlist: segments are WebVTT fragments; merge them.
        var playlist = HlsPlaylistParser.ParseMedia(text, subtitle.Url);
        EnsureNotEncrypted(playlist);
        var segments = ToSegmentPlan(playlist);
        await _tracks.DownloadAsync(
            "subtitles", subtitle.Url.AbsoluteUri, segments, path,
            finalize: true, progress, cancellationToken).ConfigureAwait(false);
        return path;
    }

    /// <summary>
    /// Downloads a media playlist; for live playlists, keeps polling and
    /// appending new segments (by sequence number) until ENDLIST, the max
    /// live duration, or cancellation.
    /// </summary>
    private async Task DownloadMediaPlaylistAsync(
        string trackName,
        Uri playlistUrl,
        HlsMediaPlaylist firstPlaylist,
        string outputPath,
        List<string> warnings,
        IProgress<MediaDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var collected = new List<HlsSegment>();
        var seenSequences = new HashSet<long>();
        Uri? initUrl = firstPlaylist.InitSegmentUrl;
        long? initLength = firstPlaylist.InitByteRangeLength;
        long? initOffset = firstPlaylist.InitByteRangeOffset;

        void Collect(HlsMediaPlaylist playlist)
        {
            EnsureNotEncrypted(playlist);
            initUrl ??= playlist.InitSegmentUrl;
            foreach (var segment in playlist.Segments)
            {
                if (seenSequences.Add(segment.SequenceNumber))
                {
                    collected.Add(segment);
                }
            }

            collected.Sort((a, b) => a.SequenceNumber.CompareTo(b.SequenceNumber));
        }

        List<MediaSegmentPlan> BuildPlan()
        {
            var plan = new List<MediaSegmentPlan>();
            if (initUrl is not null)
            {
                plan.Add(new MediaSegmentPlan(0, initUrl,
                    initLength is not null ? initOffset ?? 0 : null,
                    initLength is not null ? (initOffset ?? 0) + initLength.Value - 1 : null));
            }

            foreach (var segment in collected)
            {
                plan.Add(new MediaSegmentPlan(
                    plan.Count, segment.Url,
                    segment.ByteRangeLength is not null ? segment.ByteRangeOffset ?? 0 : null,
                    segment.ByteRangeLength is not null
                        ? (segment.ByteRangeOffset ?? 0) + segment.ByteRangeLength.Value - 1
                        : null,
                    segment.DurationSeconds));
            }

            return plan;
        }

        Collect(firstPlaylist);
        if (!firstPlaylist.IsLive)
        {
            if (collected.Count == 0)
            {
                throw new MediaManifestException($"The {trackName} playlist contains no segments.");
            }

            await _tracks.DownloadAsync(
                trackName, playlistUrl.AbsoluteUri, BuildPlan(), outputPath,
                finalize: true, progress, cancellationToken).ConfigureAwait(false);
            return;
        }

        // Live: poll until ENDLIST / max duration / cancellation.
        var started = DateTimeOffset.UtcNow;
        var pollInterval = _options.LivePollInterval ??
                           TimeSpan.FromSeconds(Math.Clamp((firstPlaylist.TargetDurationSeconds ?? 6) / 2, 1, 10));
        var playlist = firstPlaylist;
        while (true)
        {
            await _tracks.DownloadAsync(
                trackName, playlistUrl.AbsoluteUri, BuildPlan(), outputPath,
                finalize: false, progress, cancellationToken).ConfigureAwait(false);

            if (!playlist.IsLive)
            {
                break;
            }

            if (DateTimeOffset.UtcNow - started >= _options.MaxLiveDuration)
            {
                warnings.Add(
                    $"Live {trackName} capture stopped at the maximum duration " +
                    $"({_options.MaxLiveDuration}); merged {collected.Count} segments captured so far.");
                break;
            }

            await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
            var nextText = await _tracks.FetchTextAsync(playlistUrl, cancellationToken).ConfigureAwait(false);
            playlist = HlsPlaylistParser.ParseMedia(nextText, playlistUrl);
            Collect(playlist);
        }

        if (collected.Count == 0)
        {
            throw new MediaManifestException($"The live {trackName} playlist produced no segments.");
        }

        await _tracks.DownloadAsync(
            trackName, playlistUrl.AbsoluteUri, BuildPlan(), outputPath,
            finalize: true, progress, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<MediaSegmentPlan> ToSegmentPlan(HlsMediaPlaylist playlist)
    {
        var plan = new List<MediaSegmentPlan>();
        if (playlist.InitSegmentUrl is not null)
        {
            plan.Add(new MediaSegmentPlan(0, playlist.InitSegmentUrl));
        }

        foreach (var segment in playlist.Segments)
        {
            plan.Add(new MediaSegmentPlan(plan.Count, segment.Url,
                segment.ByteRangeLength is not null ? segment.ByteRangeOffset ?? 0 : null,
                segment.ByteRangeLength is not null
                    ? (segment.ByteRangeOffset ?? 0) + segment.ByteRangeLength.Value - 1
                    : null,
                segment.DurationSeconds));
        }

        return plan;
    }

    private static void EnsureNotEncrypted(HlsMediaPlaylist playlist)
    {
        if (!string.IsNullOrEmpty(playlist.EncryptionMethod))
        {
            throw new EncryptedMediaException(playlist.EncryptionMethod);
        }
    }

    private static bool LanguageMatches(string? actual, string? preferred) =>
        !string.IsNullOrEmpty(preferred) &&
        !string.IsNullOrEmpty(actual) &&
        (actual.Equals(preferred, StringComparison.OrdinalIgnoreCase) ||
         actual.StartsWith(preferred + "-", StringComparison.OrdinalIgnoreCase) ||
         preferred.StartsWith(actual + "-", StringComparison.OrdinalIgnoreCase));

    private static void ValidateUrl(Uri url)
    {
        if (url.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException("Only http/https media URLs are supported.", nameof(url));
        }
    }
}
