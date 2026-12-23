using System.Diagnostics;
using System.Net;
using System.Text;
using PhantomDM.Application;
using PhantomDM.Application.ImportExport;
using PhantomDM.Application.Limiting;
using PhantomDM.Application.Queue;
using PhantomDM.Application.Scheduling;
using PhantomDM.Domain;
using Xunit;

namespace PhantomDM.Tests;

public sealed class QueueLimiterSchedulerTests
{
    /// <summary>Synchronous IProgress (Progress&lt;T&gt; posts async and races asserts).</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    // ------------------------------------------------------------- fake engine

    /// <summary>
    /// Engine whose downloads block on per-URL gates the test releases.
    /// No fixed sleeps: tests wait on observable state (started list).
    /// </summary>
    private sealed class FakeEngine : IDownloadEngine
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, TaskCompletionSource> _gates = new();
        private int _current;

        public List<string> Started { get; } = [];
        public int MaxConcurrent { get; private set; }
        public int ResumeCalls { get; private set; }

        public void Gate(string url)
        {
            lock (_gate)
            {
                _gates[url] = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Release(string url)
        {
            lock (_gate)
            {
                if (_gates.TryGetValue(url, out var gate))
                {
                    gate.TrySetResult();
                }
            }
        }

        public Task<DownloadProbeResult> ProbeAsync(Uri url, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task<DownloadRecord> DownloadAsync(
            DownloadRequest request,
            IProgress<DownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Task? wait;
            lock (_gate)
            {
                Started.Add(request.Url.AbsoluteUri);
                _current++;
                MaxConcurrent = Math.Max(MaxConcurrent, _current);
                wait = _gates.TryGetValue(request.Url.AbsoluteUri, out var gate)
                    ? gate.Task
                    : null;
            }

            try
            {
                if (wait is not null)
                {
                    await wait.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                return new DownloadRecord
                {
                    FileName = Path.GetFileName(request.Url.AbsolutePath),
                    OriginalUrl = request.Url.AbsoluteUri,
                    Status = DownloadStatus.Completed,
                };
            }
            finally
            {
                lock (_gate) { _current--; }
            }
        }

        public Task<DownloadRecord> ResumeAsync(
            Guid downloadId,
            IProgress<DownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                ResumeCalls++;
                Started.Add("resume:" + downloadId);
            }

            return Task.FromResult(new DownloadRecord
            {
                Id = downloadId,
                Status = DownloadStatus.Completed,
            });
        }
    }

    private static DownloadRequest Request(string name) =>
        new(new Uri($"http://queue.test/{name}"), Path.GetTempPath());

    private static async Task WaitUntilAsync(Func<bool> condition, string because)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(15))
            {
                throw new TimeoutException($"Condition not met: {because}");
            }

            await Task.Delay(5);
        }
    }

    // ------------------------------------------------------------------ queue

    [Fact]
    public async Task Queue_ConcurrencyCap_AndAutoStartNext()
    {
        var engine = new FakeEngine();
        foreach (var name in new[] { "a.bin", "b.bin", "c.bin", "d.bin" })
        {
            engine.Gate($"http://queue.test/{name}");
        }

        var queue = new DownloadQueueManager(engine, maxSimultaneous: 2);
        foreach (var name in new[] { "a.bin", "b.bin", "c.bin", "d.bin" })
        {
            queue.Enqueue(Request(name));
        }

        await WaitUntilAsync(() => engine.Started.Count == 2, "two downloads start");
        Assert.Equal(2, queue.RunningCount);

        engine.Release("http://queue.test/a.bin");
        await WaitUntilAsync(() => engine.Started.Count == 3, "third auto-starts");
        Assert.Equal(2, engine.MaxConcurrent);

        engine.Release("http://queue.test/b.bin");
        engine.Release("http://queue.test/c.bin");
        engine.Release("http://queue.test/d.bin");
        await queue.WaitForIdleAsync();
        Assert.All(queue.Items, i => Assert.Equal(QueueItemState.Completed, i.State));
        Assert.Equal(2, engine.MaxConcurrent);
    }

    [Fact]
    public async Task Queue_Priority_AndMoveToTop()
    {
        var engine = new FakeEngine();
        engine.Gate("http://queue.test/first.bin");
        engine.Gate("http://queue.test/low.bin");
        engine.Gate("http://queue.test/high.bin");
        engine.Gate("http://queue.test/moved.bin");

        var queue = new DownloadQueueManager(engine, maxSimultaneous: 1);
        queue.Enqueue(Request("first.bin"));
        await WaitUntilAsync(() => engine.Started.Count == 1, "first starts");
        queue.Enqueue(Request("low.bin"), DownloadPriority.Low);
        queue.Enqueue(Request("high.bin"), DownloadPriority.High);
        var movedId = queue.Enqueue(Request("moved.bin"), DownloadPriority.Low);
        queue.MoveToTop(movedId);

        engine.Release("http://queue.test/first.bin");
        await WaitUntilAsync(() => engine.Started.Count == 2, "next starts");
        Assert.EndsWith("moved.bin", engine.Started[1]);

        engine.Release("http://queue.test/moved.bin");
        await WaitUntilAsync(() => engine.Started.Count == 3, "high starts");
        Assert.EndsWith("high.bin", engine.Started[2]);

        engine.Release("http://queue.test/high.bin");
        engine.Release("http://queue.test/low.bin");
        await queue.WaitForIdleAsync();
    }

    [Fact]
    public async Task Queue_StartNow_BypassesCap_AndPauseResume()
    {
        var engine = new FakeEngine();
        engine.Gate("http://queue.test/a.bin");
        engine.Gate("http://queue.test/b.bin");

        var queue = new DownloadQueueManager(engine, maxSimultaneous: 1);
        var aId = queue.Enqueue(Request("a.bin"));
        var bId = queue.Enqueue(Request("b.bin"));
        await WaitUntilAsync(() => engine.Started.Count == 1, "a starts");

        Assert.True(queue.StartNow(bId));
        await WaitUntilAsync(() => engine.Started.Count == 2, "b starts despite cap");
        Assert.Equal(2, queue.RunningCount);

        // Pause a (gate still closed): engine observes cancellation.
        await queue.PauseAsync(aId);
        Assert.Equal(QueueItemState.Paused, queue.GetItem(aId)!.State);

        engine.Release("http://queue.test/a.bin");
        engine.Release("http://queue.test/b.bin");
        Assert.True(queue.Resume(aId));
        await queue.WaitForIdleAsync();
        Assert.All(queue.Items, i => Assert.Equal(QueueItemState.Completed, i.State));
    }

    [Fact]
    public async Task Queue_PauseAll_ResumeAll_StopAll_AndResumeById()
    {
        var engine = new FakeEngine();
        engine.Gate("http://queue.test/a.bin");
        var queue = new DownloadQueueManager(engine, maxSimultaneous: 2);
        queue.Enqueue(Request("a.bin"));
        var resumeId = queue.EnqueueResume(Guid.NewGuid());
        await WaitUntilAsync(() => engine.Started.Count == 2, "both start");
        Assert.Equal(1, engine.ResumeCalls);
        await WaitUntilAsync(
            () => queue.GetItem(resumeId)!.State == QueueItemState.Completed, "resume completes");

        await queue.PauseAllAsync();
        Assert.Contains(queue.Items, i => i.State == QueueItemState.Paused);

        engine.Release("http://queue.test/a.bin");
        queue.ResumeAll();
        await queue.WaitForIdleAsync();
        Assert.All(queue.Items, i => Assert.Equal(QueueItemState.Completed, i.State));

        // StopAll on a fresh gated item.
        engine.Gate("http://queue.test/c.bin");
        var cId = queue.Enqueue(Request("c.bin"));
        await WaitUntilAsync(() => engine.Started.Any(s => s.EndsWith("c.bin")), "c starts");
        await queue.StopAllAsync();
        Assert.Equal(QueueItemState.Canceled, queue.GetItem(cId)!.State);
    }

    // ---------------------------------------------------------------- limiter

    [Fact]
    public async Task TokenBucket_ActuallyLimitsThroughput()
    {
        // 50 KB/s with a 10 KB burst: moving 60 KB must take about a second.
        var bucket = new TokenBucket(50_000, burstCapacity: 10_000);
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < 6; i++)
        {
            await bucket.WaitAsync(10_000);
        }

        stopwatch.Stop();
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0.75, 4.0);
    }

    [Fact]
    public async Task TokenBucket_Unlimited_PassesThrough_AndRateChangeableLive()
    {
        var bucket = new TokenBucket(0);
        var stopwatch = Stopwatch.StartNew();
        await bucket.WaitAsync(100 * 1024 * 1024);
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromMilliseconds(500));

        bucket.SetRate(1_000_000, burstCapacity: 1_000_000);
        Assert.Equal(1_000_000, bucket.BytesPerSecond);
        bucket.SetRate(0);
        Assert.True(bucket.IsUnlimited);
        Assert.Contains(SpeedLimitPresets.All, p => p.BytesPerSecond == 0);
    }

    [Fact]
    public async Task ThrottlingHandler_LimitsResponseReads()
    {
        var payload = new byte[200 * 1024];
        new Random(7).NextBytes(payload);
        var inner = new StubHandler(payload);
        var bucket = new TokenBucket(100 * 1024, burstCapacity: 32 * 1024);
        using var client = new HttpClient(
            new ThrottlingHandler(globalBucket: bucket) { InnerHandler = inner });

        var stopwatch = Stopwatch.StartNew();
        var downloaded = await client.GetByteArrayAsync("http://limit.test/file.bin");
        stopwatch.Stop();

        Assert.Equal(payload, downloaded);
        // (200K - 32K burst) / 100K per second ≈ 1.7 s minimum.
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 1.2, 6.0);
    }

    [Fact]
    public async Task ThrottlingHandler_Unlimited_DoesNotSlowDown()
    {
        var payload = new byte[200 * 1024];
        using var client = new HttpClient(
            new ThrottlingHandler(new TokenBucket(0), new TokenBucket(0))
            {
                InnerHandler = new StubHandler(payload),
            });

        var stopwatch = Stopwatch.StartNew();
        var downloaded = await client.GetByteArrayAsync("http://limit.test/file.bin");
        stopwatch.Stop();

        Assert.Equal(payload.Length, downloaded.Length);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1));
    }

    private sealed class StubHandler(byte[] payload) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(payload),
            });
    }

    // -------------------------------------------------------------- scheduler

    [Fact]
    public void Scheduler_SameDayWindow_AndActions()
    {
        var task = new SchedulerTask
        {
            Name = "night downloads",
            Days = DaysOfWeek.Weekdays,
            StartTime = new TimeOnly(1, 0),
            EndTime = new TimeOnly(7, 0),
            Action = SchedulerActionType.StartDownloads,
            AfterCompletion = AfterCompletionAction.Sleep,
        };
        var monday = new DateTime(2026, 12, 21); // Monday
        Assert.Equal(DayOfWeek.Monday, monday.DayOfWeek);

        Assert.True(SchedulerEvaluator.IsActive(task, monday.AddHours(3)));
        Assert.True(SchedulerEvaluator.IsActive(task, monday.AddHours(1))); // start inclusive
        Assert.False(SchedulerEvaluator.IsActive(task, monday.AddHours(7))); // end exclusive
        Assert.False(SchedulerEvaluator.IsActive(task, monday.AddHours(12)));
        Assert.False(SchedulerEvaluator.IsActive(task, monday.AddDays(5).AddHours(3))); // Saturday

        var actions = SchedulerEvaluator.Evaluate(monday.AddHours(3), [task]);
        var action = Assert.Single(actions);
        Assert.Equal(SchedulerActionType.StartDownloads, action.Type);
        Assert.Equal(AfterCompletionAction.Sleep, action.AfterCompletion);
    }

    [Fact]
    public void Scheduler_OvernightWindow_BelongsToStartDay()
    {
        var task = new SchedulerTask
        {
            Name = "monday night limit",
            Days = DaysOfWeek.Monday,
            StartTime = new TimeOnly(22, 0),
            EndTime = new TimeOnly(2, 0),
            Action = SchedulerActionType.SetSpeedLimit,
            SpeedLimitBytesPerSecond = 100 * 1024,
        };
        var monday = new DateTime(2026, 12, 21);

        Assert.False(SchedulerEvaluator.IsActive(task, monday.AddHours(21)));
        Assert.True(SchedulerEvaluator.IsActive(task, monday.AddHours(23)));
        Assert.True(SchedulerEvaluator.IsActive(task, monday.AddDays(1).AddHours(1))); // Tue 01:00
        Assert.False(SchedulerEvaluator.IsActive(task, monday.AddDays(1).AddHours(3)));
        Assert.False(SchedulerEvaluator.IsActive(task, monday.AddDays(1).AddHours(23))); // Tue night

        var action = Assert.Single(
            SchedulerEvaluator.Evaluate(monday.AddDays(1).AddHours(1), [task]));
        Assert.Equal(100 * 1024, action.SpeedLimitBytesPerSecond);

        task.Enabled = false;
        Assert.False(SchedulerEvaluator.IsActive(task, monday.AddHours(23)));
    }

    // ----------------------------------------------------------- import/export

    [Fact]
    public void Import_TxtLinks_CommentsDupesInvalid()
    {
        var result = LinkListImporter.ParseText("""
            # my links
            https://example.test/a.zip

            ; another comment
            https://example.test/b.pdf
            https://example.test/a.zip
            not-a-url
            ftp://example.test/c.zip
            "https://example.test/d.iso"
            """);

        Assert.Equal(3, result.Urls.Count);
        Assert.Equal(1, result.DuplicatesSkipped);
        Assert.Equal(2, result.InvalidLinesSkipped);
        Assert.True(result.CommentOrBlankLinesSkipped >= 3);
    }

    [Fact]
    public void ImportExport_JsonRoundTrip_AndBareArray()
    {
        var entries = new[]
        {
            new DownloadListEntry("https://example.test/a.zip", "a.zip", @"C:\Downloads", "Compressed"),
            new DownloadListEntry("https://example.test/b.mp4", Priority: 3),
        };
        var json = DownloadListJson.Serialize(entries);
        var back = DownloadListJson.Deserialize(json);
        Assert.Equal(2, back.Count);
        Assert.Equal("a.zip", back[0].FileName);
        Assert.Equal(3, back[1].Priority);

        var bare = DownloadListJson.Deserialize(
            "[{\"url\":\"https://example.test/x.bin\"},{\"url\":\"file:///etc/passwd\"}]");
        Assert.Single(bare);

        Assert.Throws<FormatException>(() => DownloadListJson.Deserialize("{oops"));
    }

    [Fact]
    public void Export_CsvHistory_ProperQuoting()
    {
        var csv = HistoryCsvExporter.Export(
        [
            new HistoryEntry("a,b \"quoted\".zip", "https://example.test/a.zip",
                1234, "Completed", new DateTimeOffset(2026, 12, 21, 10, 0, 0, TimeSpan.Zero),
                @"C:\Downloads\a.zip"),
            new HistoryEntry("plain.bin", "https://example.test/plain.bin",
                null, "Failed", null, null),
        ]);

        Assert.Contains("\"a,b \"\"quoted\"\".zip\"", csv);
        Assert.Contains("plain.bin,https://example.test/plain.bin,,Failed,,", csv);
        Assert.StartsWith("FileName,Url,SizeBytes,Status,CompletedAt,SavePath\r\n", csv);
    }

    [Fact]
    public async Task Hashing_MultiAlgorithm_WithProgress()
    {
        var path = Path.Combine(Path.GetTempPath(), $"phantomdm-hash-{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllTextAsync(path, "abc");
            // Well-known test vectors for "abc".
            Assert.Equal(
                "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                await FileHashing.ComputeFileHashAsync(path, HashAlgorithmKind.Sha256));
            Assert.Equal(
                "a9993e364706816aba3e25717850c26c9cd0d89d",
                await FileHashing.ComputeFileHashAsync(path, HashAlgorithmKind.Sha1));
            Assert.Equal(
                "900150983cd24fb0d6963f7d28e17f72",
                await FileHashing.ComputeFileHashAsync(path, HashAlgorithmKind.Md5));

            var reports = new List<HashProgress>();
            await FileHashing.ComputeFileHashAsync(
                path, HashAlgorithmKind.Sha256,
                new SyncProgress<HashProgress>(p => { lock (reports) reports.Add(p); }));
            Assert.Contains(reports, r => r.BytesRead == 3 && r.TotalBytes == 3);

            Assert.True(await FileHashing.VerifyFileHashAsync(
                path, "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
