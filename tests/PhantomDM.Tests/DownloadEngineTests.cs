using System.Net;
using PhantomDM.Application;
using PhantomDM.Domain;
using PhantomDM.DownloadEngine;
using PhantomDM.Infrastructure;
using PhantomDM.Shared;
using Xunit;

namespace PhantomDM.Tests;

public sealed class DownloadEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "phantomdm-tests", Guid.NewGuid().ToString("N"));

    public DownloadEngineTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of the per-test temp directory.
        }
    }

    private string OutputDir => Path.Combine(_root, "out");
    private string DbPath => Path.Combine(_root, "phantomdm.db");

    private (SegmentedDownloadEngine Engine, SqliteDownloadRepository Repository) CreateEngine(
        SimulatedHttpServer server)
    {
        var repository = new SqliteDownloadRepository(DbPath);
        var options = new DownloadEngineOptions
        {
            MaxRetries = 3,
            InitialRetryDelay = TimeSpan.FromMilliseconds(10),
            MaxRetryDelay = TimeSpan.FromMilliseconds(100),
            ProgressInterval = TimeSpan.FromMilliseconds(10),
            MinimumSegmentSize = 64 * 1024,
        };
        // Tests run against an in-process HttpMessageHandler simulation
        // (see SimulatedHttpServer): no sockets, no external network, and
        // no proxy involvement.
        var engine = new SegmentedDownloadEngine(server.CreateHttpClient(), repository, options);
        return (engine, repository);
    }

    private static byte[] MakeData(int size, int seed = 7)
    {
        var data = new byte[size];
        for (var i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31L + seed) % 251);
        }

        return data;
    }

    /// <summary>A well-behaved Range-capable file server handler.</summary>
    private static Func<TestRequest, TestResponse> RangeServer(
        Func<byte[]> dataProvider,
        Func<string> etagProvider,
        int chunkSize = 64 * 1024,
        TimeSpan delayPerChunk = default,
        string? contentDisposition = null)
    {
        return request =>
        {
            var data = dataProvider();
            var etag = etagProvider();
            var headers = new List<(string, string)>
            {
                ("Accept-Ranges", "bytes"),
                ("ETag", etag),
                ("Last-Modified", "Wed, 01 Jan 2025 00:00:00 GMT"),
                ("Content-Type", "application/octet-stream"),
            };
            if (contentDisposition is not null)
            {
                headers.Add(("Content-Disposition", contentDisposition));
            }

            if (request.Method == "HEAD")
            {
                return new TestResponse { Headers = headers, Body = data };
            }

            if (request.IfRange is not null && request.IfRange != etag)
            {
                return new TestResponse { Headers = headers, Body = data, ChunkSize = chunkSize, DelayPerChunk = delayPerChunk };
            }

            if (request.ParsedRange is { } range)
            {
                var from = Math.Clamp(range.From, 0, Math.Max(0, data.Length - 1));
                var to = Math.Clamp(range.To, from, data.Length - 1);
                var slice = data.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                headers.Add(("Content-Range", $"bytes {from}-{to}/{data.Length}"));
                return new TestResponse
                {
                    StatusCode = 206,
                    ReasonPhrase = "Partial Content",
                    Headers = headers,
                    Body = slice,
                    ChunkSize = chunkSize,
                    DelayPerChunk = delayPerChunk,
                };
            }

            return new TestResponse { Headers = headers, Body = data, ChunkSize = chunkSize, DelayPerChunk = delayPerChunk };
        };
    }

    private async Task AssertFileMatchesAsync(string path, byte[] expected)
    {
        Assert.True(File.Exists(path), $"Expected downloaded file at {path}");
        var actualHash = await HashHelper.ComputeSha256HexAsync(path);
        Assert.Equal(HashHelper.ComputeSha256Hex(expected), actualHash);
        Assert.Equal(expected.Length, new FileInfo(path).Length);
        Assert.False(File.Exists(path + ".part"), "Partial file should be renamed away on completion.");
    }

    [Fact]
    public async Task SingleConnectionDownloadMatchesHash()
    {
        var data = MakeData(1024 * 1024);
        using var server = new SimulatedHttpServer(RangeServer(() => data, () => "\"v1\""));
        var (engine, _) = CreateEngine(server);

        var record = await engine.DownloadAsync(
            new DownloadRequest(server.UriFor("file.bin"), OutputDir, ConnectionCount: 1));

        Assert.Equal(DownloadStatus.Completed, record.Status);
        await AssertFileMatchesAsync(record.SavePath, data);
    }

    [Fact]
    public async Task MultiSegmentDownloadMatchesHash()
    {
        var data = MakeData(4 * 1024 * 1024, seed: 13);
        using var server = new SimulatedHttpServer(RangeServer(() => data, () => "\"v1\""));
        var (engine, repository) = CreateEngine(server);

        var record = await engine.DownloadAsync(
            new DownloadRequest(server.UriFor("big.iso"), OutputDir, ConnectionCount: 8));

        Assert.Equal(DownloadStatus.Completed, record.Status);
        await AssertFileMatchesAsync(record.SavePath, data);

        var segments = await repository.GetSegmentsAsync(record.Id);
        Assert.True(segments.Count > 1, $"Expected multiple segments, got {segments.Count}.");
        Assert.All(segments, s => Assert.True(s.IsComplete));

        var rangeStarts = server.Requests
            .Where(r => r.Method == "GET" && r.ParsedRange.HasValue)
            .Select(r => r.ParsedRange!.Value.From)
            .Distinct()
            .ToList();
        Assert.True(rangeStarts.Count > 1, "Expected parallel range requests from different offsets.");
    }

    [Fact]
    public async Task ServerWithoutRangeFallsBackToSingleStream()
    {
        var data = MakeData(512 * 1024, seed: 21);
        using var server = new SimulatedHttpServer(_ => new TestResponse
        {
            Headers = [("Content-Type", "application/octet-stream")],
            Body = data,
        });
        var (engine, _) = CreateEngine(server);

        var probe = await engine.ProbeAsync(server.UriFor("plain.bin"));
        Assert.False(probe.SupportsRange);
        Assert.Equal(data.Length, probe.FileSize);

        var record = await engine.DownloadAsync(
            new DownloadRequest(server.UriFor("plain.bin"), OutputDir, ConnectionCount: 8));

        Assert.Equal(DownloadStatus.Completed, record.Status);
        Assert.False(record.SupportsResume);
        await AssertFileMatchesAsync(record.SavePath, data);
    }

    [Fact]
    public async Task PauseThenResumeWithNewEngineCompletesFromSavedOffsets()
    {
        var data = MakeData(2 * 1024 * 1024, seed: 33);
        using var server = new SimulatedHttpServer(RangeServer(
            () => data, () => "\"v1\"",
            chunkSize: 8 * 1024, delayPerChunk: TimeSpan.FromMilliseconds(12)));
        var (engine, repository) = CreateEngine(server);

        await PauseDownloadAfterBytesAsync(
            engine,
            new DownloadRequest(server.UriFor("slow.bin"), OutputDir, ConnectionCount: 4),
            thresholdBytes: 256 * 1024);

        var paused = Assert.Single(await repository.GetAllDownloadsAsync());
        Assert.Equal(DownloadStatus.Paused, paused.Status);
        Assert.True(paused.DownloadedBytes > 0, "Some bytes should be persisted before the pause.");
        Assert.True(paused.DownloadedBytes < data.Length, "Download should not have finished before the pause.");
        Assert.True(File.Exists(paused.TemporaryPath));

        // Simulate restarting the program: brand-new engine and repository
        // instances over the same database and partial file.
        server.ClearRequests();
        var (engine2, _) = CreateEngine(server);
        var resumed = await engine2.ResumeAsync(paused.Id);

        Assert.Equal(DownloadStatus.Completed, resumed.Status);
        await AssertFileMatchesAsync(resumed.SavePath, data);

        var segmentStarts = new HashSet<long> { 0, 512 * 1024, 1024 * 1024, 1536 * 1024 };
        var resumeStarts = server.Requests
            .Where(r => r.Method == "GET" && r.ParsedRange.HasValue)
            .Select(r => r.ParsedRange!.Value.From)
            .ToList();
        Assert.Contains(resumeStarts, start => start > 0 && !segmentStarts.Contains(start));
    }

    [Fact]
    public async Task ChangedFileOnResumeIsRejected()
    {
        var data = MakeData(2 * 1024 * 1024, seed: 41);
        var etag = "\"v1\"";
        using var server = new SimulatedHttpServer(RangeServer(
            () => data, () => etag,
            chunkSize: 8 * 1024, delayPerChunk: TimeSpan.FromMilliseconds(12)));
        var (engine, repository) = CreateEngine(server);

        await PauseDownloadAfterBytesAsync(
            engine,
            new DownloadRequest(server.UriFor("changing.bin"), OutputDir, ConnectionCount: 4),
            thresholdBytes: 256 * 1024);

        var paused = Assert.Single(await repository.GetAllDownloadsAsync());

        // The file on the server is replaced before resuming.
        data = MakeData(3 * 1024 * 1024, seed: 99);
        etag = "\"v2\"";

        var (engine2, _) = CreateEngine(server);
        await Assert.ThrowsAsync<RemoteFileChangedException>(() => engine2.ResumeAsync(paused.Id));
        Assert.False(File.Exists(paused.SavePath), "Changed file must never be merged into a final file.");
    }

    [Fact]
    public async Task RetryAfter503ThenSucceeds()
    {
        var data = MakeData(256 * 1024, seed: 55);
        var getAttempts = 0;
        var rangeHandler = RangeServer(() => data, () => "\"v1\"");
        using var server = new SimulatedHttpServer(request =>
        {
            if (request.Method == "GET" && Interlocked.Increment(ref getAttempts) == 1)
            {
                return TestResponse.Status(503, "Service Unavailable", ("Retry-After", "0"));
            }

            return rangeHandler(request);
        });
        var (engine, _) = CreateEngine(server);

        var record = await engine.DownloadAsync(
            new DownloadRequest(server.UriFor("flaky.bin"), OutputDir, ConnectionCount: 1));

        Assert.Equal(DownloadStatus.Completed, record.Status);
        Assert.True(getAttempts >= 2, $"Expected a retry, saw {getAttempts} GET attempts.");
        Assert.True(record.RetryCount >= 1);
        await AssertFileMatchesAsync(record.SavePath, data);
    }

    [Fact]
    public async Task NotFoundFailsClearly()
    {
        using var server = new SimulatedHttpServer(_ => TestResponse.Status(404, "Not Found"));
        var (engine, _) = CreateEngine(server);

        var exception = await Assert.ThrowsAsync<HttpDownloadException>(() => engine.DownloadAsync(
            new DownloadRequest(server.UriFor("missing.bin"), OutputDir, ConnectionCount: 1)));

        Assert.Equal(HttpStatusCode.NotFound, exception.StatusCode);
    }

    [Fact]
    public async Task ArabicFileNameFromContentDispositionIsPreserved()
    {
        var data = MakeData(128 * 1024, seed: 61);
        var arabicName = "ملف-تجريبي.zip";
        var encoded = Uri.EscapeDataString(arabicName);
        using var server = new SimulatedHttpServer(RangeServer(
            () => data, () => "\"v1\"",
            contentDisposition: $"attachment; filename*=UTF-8''{encoded}"));
        var (engine, _) = CreateEngine(server);

        var record = await engine.DownloadAsync(
            new DownloadRequest(server.UriFor("download"), OutputDir, ConnectionCount: 2));

        Assert.Equal(arabicName, record.FileName);
        await AssertFileMatchesAsync(Path.Combine(OutputDir, arabicName), data);
    }

    [Fact]
    public async Task UnknownContentLengthChunkedDownloadCompletes()
    {
        var data = MakeData(384 * 1024, seed: 71);
        using var server = new SimulatedHttpServer(request =>
            request.Method == "HEAD"
                ? new TestResponse { OmitContentLength = true, Body = [] }
                : new TestResponse { Chunked = true, ChunkSize = 16 * 1024, Body = data });
        var (engine, _) = CreateEngine(server);

        var probe = await engine.ProbeAsync(server.UriFor("stream.bin"));
        Assert.Null(probe.FileSize);
        Assert.False(probe.SupportsRange);

        var record = await engine.DownloadAsync(
            new DownloadRequest(server.UriFor("stream.bin"), OutputDir, ConnectionCount: 8));

        Assert.Equal(DownloadStatus.Completed, record.Status);
        Assert.Equal(data.Length, record.FileSize);
        await AssertFileMatchesAsync(record.SavePath, data);
    }

    [Fact]
    public async Task Sha256MismatchKeepsPartFileAndDoesNotRename()
    {
        var data = MakeData(128 * 1024, seed: 83);
        using var server = new SimulatedHttpServer(RangeServer(() => data, () => "\"v1\""));
        var (engine, _) = CreateEngine(server);

        await Assert.ThrowsAsync<HashMismatchException>(() => engine.DownloadAsync(
            new DownloadRequest(
                server.UriFor("checked.bin"), OutputDir, ConnectionCount: 1,
                ExpectedSha256: new string('0', 64))));

        Assert.False(File.Exists(Path.Combine(OutputDir, "checked.bin")));
        Assert.True(File.Exists(Path.Combine(OutputDir, "checked.bin.part")));
    }

    [Fact]
    public async Task ProbeFollowsRedirectAndReportsRangeSupport()
    {
        var data = MakeData(64 * 1024, seed: 91);
        var rangeHandler = RangeServer(() => data, () => "\"v9\"");
        using var server = new SimulatedHttpServer(request =>
            request.Path.StartsWith("/old", StringComparison.Ordinal)
                ? TestResponse.Status(302, "Found", ("Location", "/new/file.bin"))
                : rangeHandler(request));
        var (engine, _) = CreateEngine(server);

        var probe = await engine.ProbeAsync(server.UriFor("old"));

        Assert.EndsWith("/new/file.bin", probe.FinalUrl.AbsolutePath);
        Assert.Equal(data.Length, probe.FileSize);
        Assert.True(probe.SupportsRange);
        Assert.Equal("file.bin", probe.SuggestedFileName);
        Assert.Equal("\"v9\"", probe.ETag);
    }

    [Fact]
    public async Task RepositorySeedsCategoriesAndStoresSettings()
    {
        var repository = new SqliteDownloadRepository(DbPath);
        await repository.InitializeAsync();
        await repository.InitializeAsync(); // Idempotent.

        var categories = await repository.GetCategoriesAsync();
        Assert.Equal(7, categories.Count);
        Assert.Contains(categories, c => c.Name == "Videos" && c.Extensions.Contains("mp4"));

        await repository.SetSettingAsync("language", "ar");
        Assert.Equal("ar", await repository.GetSettingAsync("language"));
        Assert.Equal("1", await repository.GetSettingAsync("schema_version"));
    }

    [Theory]
    [InlineData("../../evil.exe", "evil.exe")]
    [InlineData("CON.txt", "CON_.txt")]
    [InlineData("ملف عربي.pdf", "ملف عربي.pdf")]
    [InlineData("bad:name?.zip", "bad_name_.zip")]
    [InlineData("", "download")]
    public void FileNameSanitizerProducesSafeNames(string input, string expected)
    {
        Assert.Equal(expected, FileNameSanitizer.Sanitize(input));
    }

    /// <summary>
    /// Starts a download and pauses it once real progress is reported.
    /// Cancelling after a fixed delay races the probe/record creation on
    /// slow machines (observed on the Windows CI runner: the token fired
    /// before any download record existed), so pause on bytes instead.
    /// </summary>
    private static async Task PauseDownloadAfterBytesAsync(
        SegmentedDownloadEngine engine, DownloadRequest request, long thresholdBytes)
    {
        using var pause = new CancellationTokenSource();
        var progress = new InlineProgress(p =>
        {
            if (p.DownloadedBytes >= thresholdBytes)
            {
                pause.Cancel();
            }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => engine.DownloadAsync(request, progress, pause.Token));
    }

    private sealed class InlineProgress(Action<DownloadProgress> onReport)
        : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => onReport(value);
    }

    [Theory]
    [InlineData("movie.MP4", "Videos")]
    [InlineData("setup.exe", "Programs")]
    [InlineData("archive.7z", "Compressed")]
    [InlineData("song.flac", "Music")]
    [InlineData("unknown.xyz", "Others")]
    public void CategoryClassifierMapsExtensions(string fileName, string expected)
    {
        Assert.Equal(expected, CategoryClassifier.Classify(fileName));
    }
}
