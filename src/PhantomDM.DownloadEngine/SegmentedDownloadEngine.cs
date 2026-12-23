using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhantomDM.Application;
using PhantomDM.Domain;
using PhantomDM.Shared;

namespace PhantomDM.DownloadEngine;

/// <summary>
/// Segmented HTTP download engine. Files are written to a ".part" file at the
/// correct offsets via Range requests, segment state is persisted to the
/// repository as bytes land on disk, and the file is renamed to its final name
/// only after every range is complete (and the optional SHA-256 check passes).
/// </summary>
public sealed class SegmentedDownloadEngine : IDownloadEngine
{
    private readonly HttpClient _httpClient;
    private readonly IDownloadRepository _repository;
    private readonly DownloadEngineOptions _options;
    private readonly ILogger _logger;

    public SegmentedDownloadEngine(
        HttpClient httpClient,
        IDownloadRepository repository,
        DownloadEngineOptions? options = null,
        ILogger? logger = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _options = options ?? new DownloadEngineOptions();
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// HttpClient configured for downloading: many connections per server, no
    /// automatic decompression (it would break Range offsets and lengths).
    /// </summary>
    public static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 64,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(30),
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    // ------------------------------------------------------------------ Probe

    public async Task<DownloadProbeResult> ProbeAsync(Uri url, CancellationToken cancellationToken = default)
    {
        ValidateUrl(url);
        return await WithRetryAsync(
            () => ProbeOnceAsync(url, cancellationToken),
            "probe", url, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DownloadProbeResult> ProbeOnceAsync(Uri url, CancellationToken cancellationToken)
    {
        long? headSize = null;
        string? headETag = null;
        DateTimeOffset? headLastModified = null;
        string? headFileName = null;
        string? headContentType = null;
        var headAcceptsRanges = false;
        Uri finalUrl = url;

        using (var headRequest = CreateRequest(HttpMethod.Head, url))
        using (var headResponse = await _httpClient
                   .SendAsync(headRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                   .ConfigureAwait(false))
        {
            finalUrl = headResponse.RequestMessage?.RequestUri ?? url;
            if (headResponse.IsSuccessStatusCode)
            {
                headSize = headResponse.Content.Headers.ContentLength;
                headETag = headResponse.Headers.ETag?.ToString();
                headLastModified = headResponse.Content.Headers.LastModified;
                headFileName = GetContentDispositionFileName(headResponse);
                headContentType = headResponse.Content.Headers.ContentType?.MediaType;
                headAcceptsRanges = AcceptsByteRanges(headResponse);

                if (headSize.HasValue && headAcceptsRanges)
                {
                    return new DownloadProbeResult(
                        url, finalUrl, headSize, SupportsRange: true,
                        headETag, headLastModified,
                        headFileName ?? FileNameFromUrl(finalUrl), headContentType);
                }
            }
            // Any HEAD failure (405/501 from servers that reject HEAD, missing
            // length, no Accept-Ranges) falls through to a 1-byte Range probe.
        }

        using var probeRequest = CreateRequest(HttpMethod.Get, url);
        probeRequest.Headers.Range = new RangeHeaderValue(0, 0);
        using var probeResponse = await _httpClient
            .SendAsync(probeRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        finalUrl = probeResponse.RequestMessage?.RequestUri ?? finalUrl;

        if (probeResponse.StatusCode == HttpStatusCode.PartialContent)
        {
            var total = probeResponse.Content.Headers.ContentRange?.Length ?? headSize;
            return new DownloadProbeResult(
                url, finalUrl, total, SupportsRange: true,
                probeResponse.Headers.ETag?.ToString() ?? headETag,
                probeResponse.Content.Headers.LastModified ?? headLastModified,
                GetContentDispositionFileName(probeResponse) ?? headFileName ?? FileNameFromUrl(finalUrl),
                probeResponse.Content.Headers.ContentType?.MediaType ?? headContentType);
        }

        if (probeResponse.IsSuccessStatusCode)
        {
            // Server ignored the Range header: single-stream only.
            return new DownloadProbeResult(
                url, finalUrl,
                probeResponse.Content.Headers.ContentLength ?? headSize,
                SupportsRange: false,
                probeResponse.Headers.ETag?.ToString() ?? headETag,
                probeResponse.Content.Headers.LastModified ?? headLastModified,
                GetContentDispositionFileName(probeResponse) ?? headFileName ?? FileNameFromUrl(finalUrl),
                probeResponse.Content.Headers.ContentType?.MediaType ?? headContentType);
        }

        throw new HttpDownloadException(probeResponse.StatusCode, GetRetryAfter(probeResponse));
    }

    // --------------------------------------------------------------- Download

    public async Task<DownloadRecord> DownloadAsync(
        DownloadRequest request,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateUrl(request.Url);
        var connections = DownloadEngineOptions.ValidateConnectionCount(request.ConnectionCount);

        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var probe = await ProbeAsync(request.Url, cancellationToken).ConfigureAwait(false);

        var outputDirectory = Path.GetFullPath(request.OutputDirectory);
        Directory.CreateDirectory(outputDirectory);

        var fileName = FileNameSanitizer.Sanitize(request.FileName ?? probe.SuggestedFileName);
        var finalPath = Path.Combine(outputDirectory, fileName);
        var temporaryPath = finalPath + ".part";

        if (File.Exists(finalPath) && !request.OverwriteExisting)
        {
            throw new DownloadException(
                $"A file already exists at '{finalPath}'. Choose another name/folder or explicitly allow overwriting.");
        }

        if (File.Exists(temporaryPath) && !request.OverwriteExisting)
        {
            throw new DownloadException(
                $"A partial file already exists at '{temporaryPath}'. Resume that download or explicitly allow overwriting to restart it.");
        }

        var category = await _repository
            .GetCategoryByNameAsync(CategoryClassifier.Classify(fileName), cancellationToken)
            .ConfigureAwait(false);

        var record = new DownloadRecord
        {
            FileName = fileName,
            OriginalUrl = request.Url.ToString(),
            FinalUrl = probe.FinalUrl.ToString(),
            SourcePage = request.SourcePage,
            FileSize = probe.FileSize,
            SavePath = finalPath,
            TemporaryPath = temporaryPath,
            Status = DownloadStatus.Queued,
            CategoryId = category?.Id,
            ConnectionCount = connections,
            ETag = probe.ETag,
            LastModified = probe.LastModified,
            SupportsResume = probe.SupportsRange,
            ExpectedSha256 = NormalizeHash(request.ExpectedSha256),
            OverwriteExisting = request.OverwriteExisting,
        };

        var segments = PlanSegments(record, probe);
        await _repository.AddDownloadAsync(record, segments, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Download {DownloadId} created for host {Host}, size {FileSize}, range support {SupportsRange}, connections {Connections}.",
            record.Id, request.Url.Host, probe.FileSize, probe.SupportsRange, connections);

        return await RunAsync(record, probe, segments, progress, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DownloadRecord> ResumeAsync(
        Guid downloadId,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(false);

        var record = await _repository.GetDownloadAsync(downloadId, cancellationToken).ConfigureAwait(false)
            ?? throw new DownloadException($"No download with id {downloadId} exists in the database.");

        if (record.Status == DownloadStatus.Completed)
        {
            return record;
        }

        var segments = (await _repository.GetSegmentsAsync(downloadId, cancellationToken).ConfigureAwait(false)).ToList();
        var url = new Uri(record.OriginalUrl);
        var probe = await ProbeAsync(url, cancellationToken).ConfigureAwait(false);

        ValidateRemoteFileUnchanged(record, probe);

        record.FinalUrl = probe.FinalUrl.ToString();
        record.SupportsResume = probe.SupportsRange;
        record.ETag ??= probe.ETag;
        record.LastModified ??= probe.LastModified;

        if (segments.Count == 0)
        {
            record.FileSize ??= probe.FileSize;
            segments = PlanSegments(record, probe);
        }
        else if (!probe.SupportsRange)
        {
            // The server cannot resume; the single-stream path restarts cleanly.
            _logger.LogWarning(
                "Download {DownloadId}: server does not support Range requests, restarting from the beginning.",
                record.Id);
            segments = [SingleSegment(record)];
        }
        else if (!File.Exists(record.TemporaryPath))
        {
            if (segments.Any(s => s.DownloadedBytes > 0))
            {
                _logger.LogWarning(
                    "Download {DownloadId}: partial file is missing, restarting all segments from zero.",
                    record.Id);
            }

            foreach (var segment in segments)
            {
                segment.DownloadedBytes = 0;
                segment.Status = SegmentStatus.Pending;
            }
        }
        else if (record.FileSize.HasValue)
        {
            // If the .part file was truncated externally, never claim bytes
            // beyond what is actually on disk.
            var onDiskLength = new FileInfo(record.TemporaryPath).Length;
            if (onDiskLength < record.FileSize.Value)
            {
                foreach (var segment in segments)
                {
                    var maxClaimable = Math.Max(0, onDiskLength - segment.StartByte);
                    if (segment.DownloadedBytes > maxClaimable)
                    {
                        segment.DownloadedBytes = maxClaimable;
                        segment.Status = SegmentStatus.Pending;
                    }
                }
            }
        }

        record.DownloadedBytes = segments.Sum(s => s.DownloadedBytes);
        await _repository.SaveStateAsync(record, segments, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Download {DownloadId} resuming from {DownloadedBytes} of {FileSize} bytes.",
            record.Id, record.DownloadedBytes, record.FileSize);

        return await RunAsync(record, probe, segments, progress, cancellationToken).ConfigureAwait(false);
    }

    // -------------------------------------------------------------------- Run

    private async Task<DownloadRecord> RunAsync(
        DownloadRecord record,
        DownloadProbeResult probe,
        List<DownloadSegment> segments,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var tracker = new ProgressTracker(record, segments, progress, _options.ProgressInterval);
        record.Status = DownloadStatus.Downloading;
        record.StartedAt ??= DateTimeOffset.UtcNow;
        record.ErrorMessage = null;
        await _repository.SaveStateAsync(record, segments, cancellationToken).ConfigureAwait(false);
        tracker.Report(force: true);

        try
        {
            if (probe.SupportsRange && record.FileSize.HasValue && segments.All(s => s.EndByte.HasValue))
            {
                await RunSegmentedAsync(record, segments, tracker, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await RunSingleStreamAsync(record, segments, tracker, cancellationToken).ConfigureAwait(false);
            }

            await FinalizeAsync(record, segments, cancellationToken).ConfigureAwait(false);
            tracker.Report(force: true);
            return record;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            record.Status = DownloadStatus.Paused;
            foreach (var segment in segments.Where(s => s.Status == SegmentStatus.Downloading))
            {
                segment.Status = SegmentStatus.Paused;
            }

            record.DownloadedBytes = segments.Sum(s => s.DownloadedBytes);
            await _repository.SaveStateAsync(record, segments, CancellationToken.None).ConfigureAwait(false);
            tracker.Report(force: true);
            _logger.LogInformation(
                "Download {DownloadId} paused at {DownloadedBytes} bytes; state persisted for resume.",
                record.Id, record.DownloadedBytes);
            throw;
        }
        catch (Exception ex)
        {
            record.Status = DownloadStatus.Failed;
            record.ErrorMessage = ex.Message;
            foreach (var segment in segments.Where(s => s.Status == SegmentStatus.Downloading))
            {
                segment.Status = SegmentStatus.Failed;
            }

            record.DownloadedBytes = segments.Sum(s => s.DownloadedBytes);
            await _repository.SaveStateAsync(record, segments, CancellationToken.None).ConfigureAwait(false);
            tracker.Report(force: true);
            _logger.LogError(ex, "Download {DownloadId} failed: {Error}", record.Id, ex.Message);
            throw;
        }
    }

    private async Task FinalizeAsync(
        DownloadRecord record, List<DownloadSegment> segments, CancellationToken cancellationToken)
    {
        var downloaded = segments.Sum(s => s.DownloadedBytes);
        if (record.FileSize.HasValue && downloaded != record.FileSize.Value)
        {
            throw new DownloadException(
                $"Download incomplete: {downloaded} of {record.FileSize.Value} bytes received. The partial file was kept.");
        }

        if (segments.Any(s => s.EndByte.HasValue && !s.IsComplete))
        {
            throw new DownloadException("Download incomplete: not all segments finished. The partial file was kept.");
        }

        var partLength = new FileInfo(record.TemporaryPath).Length;
        if (record.FileSize.HasValue && partLength != record.FileSize.Value)
        {
            throw new DownloadException(
                $"Partial file length {partLength} does not match expected size {record.FileSize.Value}. Refusing to rename it.");
        }

        if (!string.IsNullOrEmpty(record.ExpectedSha256))
        {
            var actual = await HashHelper
                .ComputeSha256HexAsync(record.TemporaryPath, cancellationToken)
                .ConfigureAwait(false);
            if (!string.Equals(actual, record.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new HashMismatchException(record.ExpectedSha256, actual);
            }
        }

        var directory = Path.GetDirectoryName(record.SavePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.Move(record.TemporaryPath, record.SavePath, overwrite: record.OverwriteExisting);

        record.DownloadedBytes = downloaded;
        record.FileSize ??= downloaded;
        record.Status = DownloadStatus.Completed;
        record.CompletedAt = DateTimeOffset.UtcNow;
        record.ErrorMessage = null;
        await _repository.SaveStateAsync(record, segments, cancellationToken).ConfigureAwait(false);

        _logger.LogInformation(
            "Download {DownloadId} completed: {FileName} ({FileSize} bytes).",
            record.Id, record.FileName, downloaded);
    }

    // -------------------------------------------------------------- Segmented

    private async Task RunSegmentedAsync(
        DownloadRecord record,
        List<DownloadSegment> segments,
        ProgressTracker tracker,
        CancellationToken cancellationToken)
    {
        var total = record.FileSize!.Value;
        PreparePartFile(record.TemporaryPath, total);

        var incomplete = segments.Where(s => !s.IsComplete).ToList();
        if (incomplete.Count == 0)
        {
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var tasks = incomplete
            .Select(segment => DownloadSegmentGuardedAsync(record, segment, tracker, linked))
            .ToList();

        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // One segment failed or the user paused: stop the rest, wait for
            // them to persist their state, then surface the real cause.
            linked.Cancel();
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch
            {
                // Secondary cancellations/failures are expected here; the
                // original exception below is the one that matters.
            }

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            var firstFailure = tasks
                .Where(t => t.IsFaulted && t.Exception is not null)
                .SelectMany(t => t.Exception!.InnerExceptions)
                .FirstOrDefault(e => e is not OperationCanceledException);

            throw firstFailure ?? new DownloadException("A download segment failed.");
        }
    }

    private async Task DownloadSegmentGuardedAsync(
        DownloadRecord record,
        DownloadSegment segment,
        ProgressTracker tracker,
        CancellationTokenSource linked)
    {
        try
        {
            await DownloadSegmentAsync(record, segment, tracker, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            linked.Cancel();
            throw;
        }
    }

    private async Task DownloadSegmentAsync(
        DownloadRecord record,
        DownloadSegment segment,
        ProgressTracker tracker,
        CancellationToken cancellationToken)
    {
        segment.Status = SegmentStatus.Downloading;
        tracker.ConnectionStarted();
        try
        {
            var consecutiveFailures = 0;
            while (!segment.IsComplete)
            {
                var bytesBeforeAttempt = segment.DownloadedBytes;
                try
                {
                    await DownloadSegmentAttemptAsync(record, segment, tracker, cancellationToken)
                        .ConfigureAwait(false);
                    consecutiveFailures = 0;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    segment.Status = SegmentStatus.Paused;
                    await PersistSegmentQuietlyAsync(segment).ConfigureAwait(false);
                    throw;
                }
                catch (Exception ex) when (IsRetryable(ex) && consecutiveFailures < _options.MaxRetries)
                {
                    if (segment.DownloadedBytes > bytesBeforeAttempt)
                    {
                        consecutiveFailures = 0;
                    }

                    consecutiveFailures++;
                    tracker.RegisterRetry();
                    var delay = RetryDelay(consecutiveFailures, ex);
                    _logger.LogWarning(
                        "Download {DownloadId} segment {SegmentIndex} attempt failed ({Error}); retry {Attempt}/{MaxRetries} in {Delay}.",
                        record.Id, segment.SegmentIndex, ex.Message, consecutiveFailures, _options.MaxRetries, delay);
                    await PersistSegmentQuietlyAsync(segment).ConfigureAwait(false);
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    segment.Status = SegmentStatus.Failed;
                    await PersistSegmentQuietlyAsync(segment).ConfigureAwait(false);
                    throw;
                }
            }

            segment.Status = SegmentStatus.Completed;
            await PersistSegmentQuietlyAsync(segment).ConfigureAwait(false);
        }
        finally
        {
            tracker.ConnectionFinished();
        }
    }

    private async Task DownloadSegmentAttemptAsync(
        DownloadRecord record,
        DownloadSegment segment,
        ProgressTracker tracker,
        CancellationToken cancellationToken)
    {
        var from = segment.CurrentPosition;
        var to = segment.EndByte!.Value;

        using var request = CreateRequest(HttpMethod.Get, new Uri(record.FinalUrl ?? record.OriginalUrl));
        request.Headers.Range = new RangeHeaderValue(from, to);
        if (!string.IsNullOrEmpty(record.ETag) &&
            EntityTagHeaderValue.TryParse(record.ETag, out var etag))
        {
            request.Headers.IfRange = new RangeConditionHeaderValue(etag);
        }
        else if (record.LastModified.HasValue)
        {
            request.Headers.IfRange = new RangeConditionHeaderValue(record.LastModified.Value);
        }

        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.OK)
        {
            // Range ignored, or If-Range no longer matches: never merge this
            // full body into a partial file.
            throw new RemoteFileChangedException(
                "server answered a Range request with the full file (range not honored or validator changed)");
        }

        if (response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new HttpDownloadException(response.StatusCode, GetRetryAfter(response));
        }

        var contentRange = response.Content.Headers.ContentRange;
        if (contentRange?.From is { } rangeFrom && rangeFrom != from)
        {
            throw new DownloadException(
                $"Server returned a range starting at {rangeFrom} but {from} was requested. Refusing to write misaligned data.");
        }

        await using var network = await response.Content
            .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var file = new FileStream(
            record.TemporaryPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
            _options.BufferSize, useAsync: true);
        file.Seek(from, SeekOrigin.Begin);

        var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
        var lastPersist = DateTimeOffset.UtcNow;
        try
        {
            while (!segment.IsComplete)
            {
                var remaining = segment.Length!.Value - segment.DownloadedBytes;
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await network.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException(
                        $"Connection closed early at {segment.CurrentPosition} of segment end {to}.");
                }

                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);

                // Advance persisted state only after the bytes are on disk.
                segment.DownloadedBytes += read;
                segment.LastUpdatedAt = DateTimeOffset.UtcNow;
                tracker.Report();

                if (DateTimeOffset.UtcNow - lastPersist >= _options.ProgressInterval)
                {
                    lastPersist = DateTimeOffset.UtcNow;
                    await _repository.SaveSegmentProgressAsync(segment, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // ----------------------------------------------------------- Single stream

    private async Task RunSingleStreamAsync(
        DownloadRecord record,
        List<DownloadSegment> segments,
        ProgressTracker tracker,
        CancellationToken cancellationToken)
    {
        // No Range support (or unknown size): resume is impossible, so this
        // path always streams from byte zero into a truncated .part file.
        var segment = SingleSegment(record);
        segments.Clear();
        segments.Add(segment);
        record.DownloadedBytes = 0;
        await _repository.SaveStateAsync(record, segments, cancellationToken).ConfigureAwait(false);

        var consecutiveFailures = 0;
        while (true)
        {
            try
            {
                await DownloadSingleStreamAttemptAsync(record, segment, tracker, cancellationToken)
                    .ConfigureAwait(false);
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                segment.Status = SegmentStatus.Paused;
                await PersistSegmentQuietlyAsync(segment).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (IsRetryable(ex) && consecutiveFailures < _options.MaxRetries)
            {
                consecutiveFailures++;
                tracker.RegisterRetry();
                var delay = RetryDelay(consecutiveFailures, ex);
                _logger.LogWarning(
                    "Download {DownloadId} single-stream attempt failed ({Error}); retry {Attempt}/{MaxRetries} in {Delay}.",
                    record.Id, ex.Message, consecutiveFailures, _options.MaxRetries, delay);
                segment.DownloadedBytes = 0;
                segment.Status = SegmentStatus.Pending;
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                segment.Status = SegmentStatus.Failed;
                await PersistSegmentQuietlyAsync(segment).ConfigureAwait(false);
                throw;
            }
        }

        segment.Status = SegmentStatus.Completed;
        if (!segment.EndByte.HasValue)
        {
            segment.EndByte = segment.DownloadedBytes - 1;
        }

        record.FileSize ??= segment.DownloadedBytes;
        record.DownloadedBytes = segment.DownloadedBytes;
        await _repository.SaveStateAsync(record, segments, cancellationToken).ConfigureAwait(false);
    }

    private async Task DownloadSingleStreamAttemptAsync(
        DownloadRecord record,
        DownloadSegment segment,
        ProgressTracker tracker,
        CancellationToken cancellationToken)
    {
        segment.Status = SegmentStatus.Downloading;
        segment.DownloadedBytes = 0;
        tracker.ConnectionStarted();
        try
        {
            using var request = CreateRequest(HttpMethod.Get, new Uri(record.FinalUrl ?? record.OriginalUrl));
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new HttpDownloadException(response.StatusCode, GetRetryAfter(response));
            }

            if (response.Content.Headers.ContentLength is { } length)
            {
                if (record.FileSize.HasValue && record.FileSize.Value != length)
                {
                    throw new RemoteFileChangedException(
                        $"size changed from {record.FileSize.Value} to {length} bytes");
                }

                record.FileSize ??= length;
                segment.EndByte ??= length - 1;
            }

            var directory = Path.GetDirectoryName(record.TemporaryPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var network = await response.Content
                .ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var file = new FileStream(
                record.TemporaryPath, FileMode.Create, FileAccess.Write, FileShare.Read,
                _options.BufferSize, useAsync: true);

            var buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
            var lastPersist = DateTimeOffset.UtcNow;
            try
            {
                int read;
                while ((read = await network.ReadAsync(buffer.AsMemory(), cancellationToken)
                           .ConfigureAwait(false)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                    segment.DownloadedBytes += read;
                    segment.LastUpdatedAt = DateTimeOffset.UtcNow;
                    tracker.Report();

                    if (DateTimeOffset.UtcNow - lastPersist >= _options.ProgressInterval)
                    {
                        lastPersist = DateTimeOffset.UtcNow;
                        await _repository.SaveSegmentProgressAsync(segment, cancellationToken)
                            .ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            if (record.FileSize.HasValue && segment.DownloadedBytes != record.FileSize.Value)
            {
                throw new IOException(
                    $"Connection closed after {segment.DownloadedBytes} of {record.FileSize.Value} bytes.");
            }
        }
        finally
        {
            tracker.ConnectionFinished();
        }
    }

    // ----------------------------------------------------------------- Helpers

    private List<DownloadSegment> PlanSegments(DownloadRecord record, DownloadProbeResult probe)
    {
        if (!probe.SupportsRange || !probe.FileSize.HasValue || probe.FileSize.Value == 0)
        {
            return [SingleSegment(record, probe.FileSize)];
        }

        var total = probe.FileSize.Value;
        var maxUseful = (int)Math.Max(1, total / Math.Max(1, _options.MinimumSegmentSize));
        var count = Math.Min(record.ConnectionCount, maxUseful);

        var segments = new List<DownloadSegment>(count);
        var baseSize = total / count;
        var remainder = total % count;
        long start = 0;
        for (var i = 0; i < count; i++)
        {
            var length = baseSize + (i < remainder ? 1 : 0);
            segments.Add(new DownloadSegment
            {
                DownloadId = record.Id,
                SegmentIndex = i,
                StartByte = start,
                EndByte = start + length - 1,
                Status = SegmentStatus.Pending,
            });
            start += length;
        }

        return segments;
    }

    private static DownloadSegment SingleSegment(DownloadRecord record, long? size = null) => new()
    {
        DownloadId = record.Id,
        SegmentIndex = 0,
        StartByte = 0,
        EndByte = (size ?? record.FileSize) is { } value && value >= 0 ? value - 1 : null,
        Status = SegmentStatus.Pending,
    };

    private void PreparePartFile(string temporaryPath, long totalSize)
    {
        var directory = Path.GetDirectoryName(temporaryPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var existingLength = File.Exists(temporaryPath) ? new FileInfo(temporaryPath).Length : 0;
        if (existingLength < totalSize)
        {
            EnsureDiskSpace(temporaryPath, totalSize - existingLength);
        }

        using var file = new FileStream(
            temporaryPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
        if (file.Length != totalSize)
        {
            file.SetLength(totalSize);
        }
    }

    private void EnsureDiskSpace(string path, long neededBytes)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var drive = new DriveInfo(root);
            if (drive.IsReady && drive.AvailableFreeSpace < neededBytes)
            {
                throw new DownloadException(
                    $"Not enough free disk space: need {neededBytes} more bytes, only {drive.AvailableFreeSpace} available.");
            }
        }
        catch (DownloadException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not verify free disk space for {Path}; continuing.", path);
        }
    }

    private static void ValidateRemoteFileUnchanged(DownloadRecord record, DownloadProbeResult probe)
    {
        if (record.FileSize.HasValue && probe.FileSize.HasValue &&
            record.FileSize.Value != probe.FileSize.Value)
        {
            throw new RemoteFileChangedException(
                $"size changed from {record.FileSize.Value} to {probe.FileSize.Value} bytes");
        }

        if (!string.IsNullOrEmpty(record.ETag) && !string.IsNullOrEmpty(probe.ETag) &&
            !string.Equals(record.ETag, probe.ETag, StringComparison.Ordinal))
        {
            throw new RemoteFileChangedException("ETag changed");
        }

        if (string.IsNullOrEmpty(record.ETag) &&
            record.LastModified.HasValue && probe.LastModified.HasValue &&
            Math.Abs((record.LastModified.Value - probe.LastModified.Value).TotalSeconds) > 1)
        {
            throw new RemoteFileChangedException("Last-Modified changed");
        }
    }

    private async Task<T> WithRetryAsync<T>(
        Func<Task<T>> operation, string operationName, Uri url, CancellationToken cancellationToken)
    {
        var failures = 0;
        while (true)
        {
            try
            {
                return await operation().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (IsRetryable(ex) && failures < _options.MaxRetries)
            {
                failures++;
                var delay = RetryDelay(failures, ex);
                _logger.LogWarning(
                    "{Operation} for host {Host} failed ({Error}); retry {Attempt}/{MaxRetries} in {Delay}.",
                    operationName, url.Host, ex.Message, failures, _options.MaxRetries, delay);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private TimeSpan RetryDelay(int attempt, Exception exception)
    {
        if (exception is HttpDownloadException { RetryAfter: { } retryAfter })
        {
            // Respect the server, but never wait absurdly long.
            return retryAfter < TimeSpan.Zero ? TimeSpan.Zero
                : retryAfter > TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2)
                : retryAfter;
        }

        var exponential = _options.InitialRetryDelay.TotalMilliseconds * Math.Pow(2, attempt - 1);
        var capped = Math.Min(exponential, _options.MaxRetryDelay.TotalMilliseconds);
        var jitter = Random.Shared.Next(0, 250);
        return TimeSpan.FromMilliseconds(capped + jitter);
    }

    private static bool IsRetryable(Exception exception) => exception switch
    {
        HttpDownloadException http => http.IsRetryable,
        HttpRequestException => true,
        IOException => true,
        // HttpClient timeouts surface as TaskCanceledException without the
        // caller's token being cancelled (that case is handled earlier).
        TaskCanceledException => true,
        _ => false,
    };

    private async Task PersistSegmentQuietlyAsync(DownloadSegment segment)
    {
        try
        {
            segment.LastUpdatedAt = DateTimeOffset.UtcNow;
            await _repository.SaveSegmentProgressAsync(segment, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The authoritative state is saved again by RunAsync; log loudly
            // rather than masking the download's real outcome.
            _logger.LogError(ex, "Failed to persist progress for segment {SegmentIndex}.", segment.SegmentIndex);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, Uri url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.UserAgent.ParseAdd(_options.UserAgent);
        request.Headers.AcceptEncoding.ParseAdd("identity");
        return request;
    }

    private static bool AcceptsByteRanges(HttpResponseMessage response) =>
        response.Headers.AcceptRanges.Any(v => string.Equals(v, "bytes", StringComparison.OrdinalIgnoreCase));

    private static TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
        {
            return null;
        }

        if (retryAfter.Delta.HasValue)
        {
            return retryAfter.Delta.Value;
        }

        if (retryAfter.Date.HasValue)
        {
            var delta = retryAfter.Date.Value - DateTimeOffset.UtcNow;
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        }

        return null;
    }

    private static string? GetContentDispositionFileName(HttpResponseMessage response)
    {
        var disposition = response.Content.Headers.ContentDisposition;
        var name = disposition?.FileNameStar ?? disposition?.FileName;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        return name.Trim().Trim('"');
    }

    private static string FileNameFromUrl(Uri url)
    {
        var path = url.AbsolutePath.TrimEnd('/');
        var lastSegment = path[(path.LastIndexOf('/') + 1)..];
        var decoded = Uri.UnescapeDataString(lastSegment);
        return string.IsNullOrWhiteSpace(decoded) ? "download" : decoded;
    }

    private static string? NormalizeHash(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
        {
            return null;
        }

        var normalized = hash.Trim().ToLowerInvariant();
        if (normalized.Length != 64 || normalized.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new ArgumentException("Expected SHA-256 must be 64 hexadecimal characters.", nameof(hash));
        }

        return normalized;
    }

    private static void ValidateUrl(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (url.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException($"Only http/https URLs are supported, not '{url.Scheme}'.", nameof(url));
        }
    }

    /// <summary>Throttled progress reporting with a smoothed speed estimate.</summary>
    private sealed class ProgressTracker
    {
        private readonly DownloadRecord _record;
        private readonly List<DownloadSegment> _segments;
        private readonly IProgress<DownloadProgress>? _progress;
        private readonly TimeSpan _interval;
        private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
        private readonly object _gate = new();
        private long _lastBytes;
        private TimeSpan _lastReportAt = TimeSpan.Zero;
        private double _speed;
        private int _activeConnections;
        private int _retries;

        public ProgressTracker(
            DownloadRecord record,
            List<DownloadSegment> segments,
            IProgress<DownloadProgress>? progress,
            TimeSpan interval)
        {
            _record = record;
            _segments = segments;
            _progress = progress;
            _interval = interval;
            _lastBytes = segments.Sum(s => s.DownloadedBytes);
            _retries = record.RetryCount;
        }

        public void ConnectionStarted() => Interlocked.Increment(ref _activeConnections);
        public void ConnectionFinished() => Interlocked.Decrement(ref _activeConnections);

        public void RegisterRetry()
        {
            Interlocked.Increment(ref _retries);
            lock (_gate)
            {
                _record.RetryCount = _retries;
            }
        }

        public void Report(bool force = false)
        {
            if (_progress is null)
            {
                return;
            }

            lock (_gate)
            {
                var now = _stopwatch.Elapsed;
                if (!force && now - _lastReportAt < _interval)
                {
                    return;
                }

                var downloaded = _segments.Sum(s => s.DownloadedBytes);
                var elapsed = now - _lastReportAt;
                if (elapsed > TimeSpan.Zero && downloaded >= _lastBytes)
                {
                    var instant = (downloaded - _lastBytes) / elapsed.TotalSeconds;
                    _speed = _speed <= 0 ? instant : (_speed * 0.7) + (instant * 0.3);
                }

                _lastBytes = downloaded;
                _lastReportAt = now;

                TimeSpan? eta = null;
                if (_record.FileSize.HasValue && _speed > 0 && downloaded < _record.FileSize.Value)
                {
                    eta = TimeSpan.FromSeconds((_record.FileSize.Value - downloaded) / _speed);
                }

                _progress.Report(new DownloadProgress(
                    _record.Id,
                    downloaded,
                    _record.FileSize,
                    _speed,
                    eta,
                    Volatile.Read(ref _activeConnections),
                    _record.Status));
            }
        }
    }
}
