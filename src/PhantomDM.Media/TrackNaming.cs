using PhantomDM.Shared;

namespace PhantomDM.Media;

internal static class TrackNaming
{
    /// <summary>Sanitized base name (no extension) for output tracks.</summary>
    public static string BaseName(string? requestedFileName, Uri manifestUrl, string fallback)
    {
        var candidate = requestedFileName;
        if (string.IsNullOrWhiteSpace(candidate))
        {
            var pathName = Path.GetFileNameWithoutExtension(
                Uri.UnescapeDataString(manifestUrl.AbsolutePath));
            candidate = string.IsNullOrWhiteSpace(pathName) ? fallback : pathName;
        }

        var sanitized = FileNameSanitizer.Sanitize(candidate, fallback);
        var stem = Path.GetFileNameWithoutExtension(sanitized);
        return string.IsNullOrWhiteSpace(stem) ? fallback : stem;
    }

    /// <summary>Extension (with dot) implied by a segment URL, or the fallback.</summary>
    public static string SegmentExtension(Uri? segmentUrl, string fallback)
    {
        if (segmentUrl is null)
        {
            return fallback;
        }

        var extension = Path.GetExtension(Uri.UnescapeDataString(segmentUrl.AbsolutePath))
            .ToLowerInvariant();
        return extension is ".ts" or ".mp4" or ".m4s" or ".m4a" or ".aac" or ".mp3" or ".webm" or ".vtt"
            ? extension == ".m4s" ? ".mp4" : extension
            : fallback;
    }

    /// <summary>
    /// Muxes video+audio when options allow and ffmpeg exists; otherwise
    /// reports exactly why not. On mp4 failure, retries once as mkv.
    /// </summary>
    public static async Task<(string? MuxedPath, MuxStatus Status, List<string> Warnings)> TryMuxAsync(
        MediaDownloadOptions options,
        string outputDirectory,
        string baseName,
        string? videoPath,
        string? audioPath,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        if (videoPath is null || audioPath is null)
        {
            return (null, MuxStatus.NotNeededSingleTrack, warnings);
        }

        if (!options.AttemptMux)
        {
            warnings.Add("Muxing disabled; video and audio delivered as separate tracks.");
            return (null, MuxStatus.DisabledByOption, warnings);
        }

        var ffmpeg = FfmpegMuxer.FindFfmpeg(options.FfmpegPath);
        if (ffmpeg is null)
        {
            warnings.Add("ffmpeg was not found on PATH; video and audio delivered as separate tracks.");
            return (null, MuxStatus.FfmpegNotFound, warnings);
        }

        var container = options.MuxContainer.Equals("mkv", StringComparison.OrdinalIgnoreCase)
            ? "mkv"
            : "mp4";
        var outputPath = Path.Combine(outputDirectory, $"{baseName}.{container}");
        var result = await FfmpegMuxer.MuxAsync(ffmpeg, videoPath, audioPath, outputPath, cancellationToken)
            .ConfigureAwait(false);
        if (result.Success)
        {
            return (outputPath, MuxStatus.Muxed, warnings);
        }

        if (container == "mp4")
        {
            var mkvPath = Path.Combine(outputDirectory, $"{baseName}.mkv");
            var retry = await FfmpegMuxer.MuxAsync(ffmpeg, videoPath, audioPath, mkvPath, cancellationToken)
                .ConfigureAwait(false);
            if (retry.Success)
            {
                warnings.Add("Muxing to mp4 failed; delivered as mkv instead.");
                return (mkvPath, MuxStatus.Muxed, warnings);
            }
        }

        warnings.Add($"Muxing failed ({result.Error}); video and audio delivered as separate tracks.");
        return (null, MuxStatus.MuxFailed, warnings);
    }
}
