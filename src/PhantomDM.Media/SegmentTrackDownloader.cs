using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PhantomDM.Domain;

namespace PhantomDM.Media;

/// <summary>
/// Downloads one track (ordered segment list) with bounded retry, resume via
/// a sidecar state file, order/count verification, and merge by concatenation.
///
/// Layout next to the final file <c>movie.ts</c>:
/// - <c>movie.ts.part</c> — merged output before the final rename;
/// - <c>movie.ts.part.state.json</c> — sidecar: manifest URL + per-segment
///   URL/length/completed, rewritten atomically after every segment;
/// - <c>movie.ts.part.segments/seg-000000.bin</c> — segment payloads.
/// A re-run with the same segment list skips completed segments whose files
/// still match the recorded length. If the segment list changed, stale state
/// is discarded and the track restarts (never merges mismatched segments).
/// </summary>
internal sealed class SegmentTrackDownloader
{
    private readonly HttpClient _httpClient;
    private readonly MediaDownloadOptions _options;

    public SegmentTrackDownloader(HttpClient httpClient, MediaDownloadOptions options)
    {
        _httpClient = httpClient;
        _options = options;
    }

    private sealed class SegmentState
    {
        public string Url { get; set; } = string.Empty;
        public long? RangeFrom { get; set; }
        public long? RangeTo { get; set; }
        public long Length { get; set; }
        public bool Completed { get; set; }
    }

    private sealed class TrackState
    {
        public string ManifestUrl { get; set; } = string.Empty;
        public List<SegmentState> Segments { get; set; } = [];
    }

    /// <summary>
    /// Downloads (or resumes) the track and merges it to
    /// <paramref name="finalPath"/>. Supports incremental calls for live HLS:
    /// pass a growing segment list with <paramref name="finalize"/>=false to
    /// fetch new segments, then a final call with finalize=true to merge.
    /// Returns total bytes of the merged file (or downloaded so far).
    /// </summary>
    public async Task<long> DownloadAsync(
        string trackName,
        string manifestUrl,
        IReadOnlyList<MediaSegmentPlan> segments,
        string finalPath,
        bool finalize,
        IProgress<MediaDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(finalPath))!;
        Directory.CreateDirectory(directory);
        var partPath = finalPath + ".part";
        var statePath = partPath + ".state.json";
        var segmentDirectory = partPath + ".segments";
        Directory.CreateDirectory(segmentDirectory);

        var state = await LoadOrCreateStateAsync(
            statePath, segmentDirectory, manifestUrl, segments, cancellationToken)
            .ConfigureAwait(false);

        long CompletedBytes() => state.Segments.Where(s => s.Completed).Sum(s => s.Length);
        int CompletedCount() => state.Segments.Count(s => s.Completed);

        void Report(string status) => progress?.Report(new MediaDownloadProgress(
            trackName, CompletedCount(), state.Segments.Count, CompletedBytes(), status));

        Report("downloading");

        var pending = segments
            .Where(s => !state.Segments[s.Index].Completed)
            .ToList();

        using var semaphore = new SemaphoreSlim(Math.Max(1, _options.MaxParallelSegments));
        var stateGate = new SemaphoreSlim(1, 1);

        async Task DownloadOneAsync(MediaSegmentPlan segment)
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var segmentPath = SegmentPath(segmentDirectory, segment.Index);
                var length = await DownloadSegmentWithRetryAsync(
                    segment, segmentPath, cancellationToken).ConfigureAwait(false);

                await stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    var entry = state.Segments[segment.Index];
                    entry.Length = length;
                    entry.Completed = true;
                    await SaveStateAsync(statePath, state, cancellationToken).ConfigureAwait(false);
                    Report("downloading");
                }
                finally
                {
                    stateGate.Release();
                }
            }
            finally
            {
                semaphore.Release();
            }
        }

        await Task.WhenAll(pending.Select(DownloadOneAsync)).ConfigureAwait(false);

        if (!finalize)
        {
            Report("live-capturing");
            return CompletedBytes();
        }

        // Verify count/order/lengths before merging: every planned segment
        // must be present on disk with exactly the recorded length.
        if (state.Segments.Count != segments.Count)
        {
            throw new SegmentVerificationException(
                $"Segment count mismatch for {trackName}: state has {state.Segments.Count}, plan has {segments.Count}.");
        }

        for (var i = 0; i < segments.Count; i++)
        {
            var entry = state.Segments[i];
            var segmentPath = SegmentPath(segmentDirectory, i);
            if (!entry.Completed || !File.Exists(segmentPath))
            {
                throw new SegmentVerificationException(
                    $"Segment {i} of {trackName} is missing; refusing to merge an incomplete track.");
            }

            var onDisk = new FileInfo(segmentPath).Length;
            if (onDisk != entry.Length)
            {
                throw new SegmentVerificationException(
                    $"Segment {i} of {trackName} has {onDisk} bytes on disk but state recorded {entry.Length}; refusing to merge.");
            }
        }

        Report("merging");
        long total = 0;
        await using (var output = new FileStream(
            partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            for (var i = 0; i < segments.Count; i++)
            {
                await using var input = new FileStream(
                    SegmentPath(segmentDirectory, i), FileMode.Open, FileAccess.Read,
                    FileShare.Read, 81920, useAsync: true);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                total += input.Length;
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (File.Exists(finalPath) && !_options.OverwriteExisting)
        {
            throw new IOException(
                $"The file '{Path.GetFileName(finalPath)}' already exists. Enable overwrite or choose another name; the merged .part file was kept.");
        }

        File.Move(partPath, finalPath, overwrite: _options.OverwriteExisting);

        // Clean up resume artifacts only after the final file is in place.
        try
        {
            Directory.Delete(segmentDirectory, recursive: true);
            File.Delete(statePath);
        }
        catch (IOException)
        {
            // Leftover state is harmless: a re-run would see a finished file.
        }

        Report("completed");
        return total;
    }

    private static string SegmentPath(string directory, int index) =>
        Path.Combine(directory, $"seg-{index:D6}.bin");

    private async Task<TrackState> LoadOrCreateStateAsync(
        string statePath,
        string segmentDirectory,
        string manifestUrl,
        IReadOnlyList<MediaSegmentPlan> segments,
        CancellationToken cancellationToken)
    {
        TrackState? existing = null;
        if (File.Exists(statePath))
        {
            try
            {
                var json = await File.ReadAllTextAsync(statePath, cancellationToken).ConfigureAwait(false);
                existing = JsonSerializer.Deserialize<TrackState>(json);
            }
            catch (JsonException)
            {
                existing = null; // corrupt sidecar: restart the track cleanly
            }
        }

        // Prefix match: a live playlist's plan grows between polls, so state
        // covering the first N segments stays valid when the plan expands.
        var matches = existing is not null &&
                      existing.ManifestUrl == manifestUrl &&
                      existing.Segments.Count <= segments.Count &&
                      segments.Take(existing.Segments.Count).All(s =>
                          existing.Segments[s.Index].Url == s.Url.AbsoluteUri &&
                          existing.Segments[s.Index].RangeFrom == s.RangeFrom &&
                          existing.Segments[s.Index].RangeTo == s.RangeTo);

        if (!matches)
        {
            // New download, or the manifest's segment list changed under us:
            // never merge segments from two different lists.
            if (Directory.Exists(segmentDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(segmentDirectory))
                {
                    File.Delete(file);
                }
            }

            existing = new TrackState { ManifestUrl = manifestUrl };
        }

        // Grow state for live playlists whose segment list expanded.
        while (existing!.Segments.Count < segments.Count)
        {
            var segment = segments[existing.Segments.Count];
            existing.Segments.Add(new SegmentState
            {
                Url = segment.Url.AbsoluteUri,
                RangeFrom = segment.RangeFrom,
                RangeTo = segment.RangeTo,
            });
        }

        // A completed flag only counts when the payload is still on disk with
        // the recorded length.
        for (var i = 0; i < existing.Segments.Count; i++)
        {
            var entry = existing.Segments[i];
            if (!entry.Completed)
            {
                continue;
            }

            var path = SegmentPath(segmentDirectory, i);
            if (!File.Exists(path) || new FileInfo(path).Length != entry.Length)
            {
                entry.Completed = false;
                entry.Length = 0;
            }
        }

        await SaveStateAsync(statePath, existing, cancellationToken).ConfigureAwait(false);
        return existing;
    }

    private static async Task SaveStateAsync(string statePath, TrackState state, CancellationToken cancellationToken)
    {
        var tempPath = statePath + ".tmp";
        var json = JsonSerializer.Serialize(state);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, statePath, overwrite: true);
    }

    private async Task<long> DownloadSegmentWithRetryAsync(
        MediaSegmentPlan segment, string segmentPath, CancellationToken cancellationToken)
    {
        var tempPath = segmentPath + ".tmp";
        Exception? lastError = null;

        for (var attempt = 0; attempt <= _options.MaxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = BuildRequest(segment.Url);
                if (segment.RangeFrom is not null)
                {
                    request.Headers.Range = new RangeHeaderValue(segment.RangeFrom, segment.RangeTo);
                }

                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    var retryAfter = response.Headers.RetryAfter?.Delta;
                    var error = new HttpDownloadException(response.StatusCode, retryAfter);
                    if (!error.IsRetryable)
                    {
                        throw error;
                    }

                    lastError = error;
                    if (attempt == _options.MaxRetries)
                    {
                        break;
                    }

                    await DelayBeforeRetryAsync(attempt, retryAfter, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                await using (var input = await response.Content
                    .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var output = new FileStream(
                    tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                File.Move(tempPath, segmentPath, overwrite: true);
                return new FileInfo(segmentPath).Length;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                lastError = ex;
                if (attempt == _options.MaxRetries)
                {
                    break;
                }

                await DelayBeforeRetryAsync(attempt, null, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new MediaException(
            $"Segment {segment.Index} failed after {_options.MaxRetries + 1} attempts: {lastError?.Message}",
            lastError ?? new InvalidOperationException("Unknown segment failure."));
    }

    internal HttpRequestMessage BuildRequest(Uri url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(_options.UserAgent);
        if (!string.IsNullOrEmpty(_options.Referer) &&
            Uri.TryCreate(_options.Referer, UriKind.Absolute, out var referer))
        {
            request.Headers.Referrer = referer;
        }

        if (_options.Headers is not null)
        {
            foreach (var (name, value) in _options.Headers)
            {
                // Values are used for this request only; never logged/stored.
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return request;
    }

    internal async Task<string> FetchTextAsync(Uri url, CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        for (var attempt = 0; attempt <= _options.MaxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = BuildRequest(url);
                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var retryAfter = response.Headers.RetryAfter?.Delta;
                    var error = new HttpDownloadException(response.StatusCode, retryAfter);
                    if (!error.IsRetryable)
                    {
                        throw error;
                    }

                    lastError = error;
                    if (attempt == _options.MaxRetries)
                    {
                        break;
                    }

                    await DelayBeforeRetryAsync(attempt, retryAfter, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                lastError = ex;
                if (attempt == _options.MaxRetries)
                {
                    break;
                }

                await DelayBeforeRetryAsync(attempt, null, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new MediaException(
            $"Fetching the manifest from {url.Host} failed: {lastError?.Message}",
            lastError ?? new InvalidOperationException("Unknown manifest failure."));
    }

    private async Task DelayBeforeRetryAsync(int attempt, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        var backoff = TimeSpan.FromMilliseconds(
            _options.InitialRetryDelay.TotalMilliseconds * Math.Pow(2, attempt));
        var delay = retryAfter is { } serverDelay && serverDelay > backoff ? serverDelay : backoff;
        if (delay > _options.MaxRetryDelay)
        {
            delay = _options.MaxRetryDelay;
        }

        if (delay > TimeSpan.Zero)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }
}
