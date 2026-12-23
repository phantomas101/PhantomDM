using System.Text;
using PhantomDM.Media;
using Xunit;

namespace PhantomDM.Tests;

/// <summary>
/// HLS/DASH engine tests over the in-process SimulatedHttpServer (no sockets).
/// Segment payloads are distinct byte strings so merge order is verifiable.
/// </summary>
public sealed class MediaEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "phantomdm-media-tests", Guid.NewGuid().ToString("N"));

    public MediaEngineTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    private sealed class SyncProgress(Action<MediaDownloadProgress> handler)
        : IProgress<MediaDownloadProgress>
    {
        public void Report(MediaDownloadProgress value) => handler(value);
    }

    private string OutDir => Path.Combine(_root, "out");

    private static MediaDownloadOptions FastOptions(string? ffmpegPath = "/nonexistent/ffmpeg") => new()
    {
        MaxRetries = 2,
        InitialRetryDelay = TimeSpan.FromMilliseconds(5),
        MaxRetryDelay = TimeSpan.FromMilliseconds(50),
        MaxParallelSegments = 2,
        FfmpegPath = ffmpegPath,
        LivePollInterval = TimeSpan.FromMilliseconds(10),
    };

    /// <summary>Route table: path -> (attemptNumber -> response). Counts requests per path.</summary>
    private sealed class Routes
    {
        public Dictionary<string, Func<int, TestResponse>> Map { get; } = new();
        public Dictionary<string, int> Counts { get; } = new();

        public SimulatedHttpServer Server() => new(request =>
        {
            var count = Counts.TryGetValue(request.Path, out var c) ? c + 1 : 1;
            Counts[request.Path] = count;
            return Map.TryGetValue(request.Path, out var handler)
                ? handler(count)
                : TestResponse.Status(404, "Not Found");
        });

        public void Text(string path, string body) =>
            Map[path] = _ => new TestResponse { Body = Encoding.UTF8.GetBytes(body) };

        public void Bytes(string path, string body) => Text(path, body);

        public int Count(string path) => Counts.TryGetValue(path, out var c) ? c : 0;
    }

    private static string MediaPlaylist(params string[] segmentNames)
    {
        var builder = new StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:0\n");
        foreach (var name in segmentNames)
        {
            builder.Append("#EXTINF:10.0,\n").Append(name).Append('\n');
        }

        builder.Append("#EXT-X-ENDLIST\n");
        return builder.ToString();
    }

    // ------------------------------------------------------------------ HLS

    [Fact]
    public async Task Hls_Master_SelectsVariantByMaxHeight_DownloadsAudioAndSubtitles()
    {
        var routes = new Routes();
        routes.Text("/master.m3u8", """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",LANGUAGE="en",DEFAULT=YES,URI="audio/en.m3u8"
            #EXT-X-MEDIA:TYPE=SUBTITLES,GROUP-ID="subs",NAME="English",LANGUAGE="en",DEFAULT=YES,URI="subs/en.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS="avc1.4d401e,mp4a.40.2",AUDIO="aud",SUBTITLES="subs"
            v360/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720,CODECS="avc1.640028,mp4a.40.2",AUDIO="aud",SUBTITLES="subs"
            v720/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080,CODECS="avc1.640032,mp4a.40.2",AUDIO="aud",SUBTITLES="subs"
            v1080/index.m3u8
            """);
        routes.Text("/v720/index.m3u8", MediaPlaylist("seg1.ts", "seg2.ts", "../shared/seg3.ts"));
        routes.Bytes("/v720/seg1.ts", "V1-");
        routes.Bytes("/v720/seg2.ts", "V2-");
        routes.Bytes("/shared/seg3.ts", "V3");
        routes.Text("/audio/en.m3u8", MediaPlaylist("a1.aac", "a2.aac"));
        routes.Bytes("/audio/a1.aac", "A1-");
        routes.Bytes("/audio/a2.aac", "A2");
        routes.Text("/subs/en.m3u8", MediaPlaylist("s1.vtt"));
        routes.Bytes("/subs/s1.vtt", "WEBVTT\n\n00:00.000 --> 00:01.000\nHello\n");

        using var server = routes.Server();
        var downloader = new HlsDownloader(server.CreateHttpClient(), FastOptions());
        var progress = new List<MediaDownloadProgress>();
        var result = await downloader.DownloadAsync(
            new HlsDownloadRequest(server.UriFor("master.m3u8"), OutDir, "movie", MaxHeight: 720),
            new SyncProgress(p => { lock (progress) progress.Add(p); }));

        Assert.Contains("1280x720", result.SelectedVariantDescription);
        Assert.Equal("V1-V2-V3", await File.ReadAllTextAsync(result.VideoPath!));
        Assert.Equal("A1-A2", await File.ReadAllTextAsync(result.AudioPath!));
        Assert.Single(result.SubtitlePaths);
        Assert.EndsWith(".en.vtt", result.SubtitlePaths[0]);
        Assert.Contains("Hello", await File.ReadAllTextAsync(result.SubtitlePaths[0]));
        // No ffmpeg at the configured path: separate tracks + explicit status.
        Assert.Equal(MuxStatus.FfmpegNotFound, result.MuxStatus);
        Assert.Null(result.MuxedPath);
        Assert.Equal(0, routes.Count("/v1080/index.m3u8"));
        Assert.Contains(progress, p => p.Track == "video" && p.SegmentsCompleted == 3 && p.SegmentsTotal == 3);
    }

    [Fact]
    public void Hls_ParseMaster_AndSelectVariant()
    {
        var master = HlsPlaylistParser.ParseMaster("""
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="Arabic",LANGUAGE="ar",DEFAULT=YES,URI="ar.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=854x480,CODECS="avc1.4d401f,mp4a.40.2",AUDIO="aud",FRAME-RATE=25.000
            low.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=4000000,RESOLUTION=1920x1080
            high.m3u8
            """, new Uri("http://example.test/hls/master.m3u8"));

        Assert.Equal(2, master.Variants.Count);
        Assert.Equal("http://example.test/hls/low.m3u8", master.Variants[0].Url.AbsoluteUri);
        Assert.Equal(480, master.Variants[0].Height);
        Assert.Equal("avc1.4d401f,mp4a.40.2", master.Variants[0].Codecs);
        Assert.Single(master.AudioRenditions("aud"));
        Assert.Equal("ar", master.AudioRenditions("aud")[0].Language);

        Assert.Equal(1080, HlsPlaylistParser.SelectVariant(master.Variants).Height);
        Assert.Equal(480, HlsPlaylistParser.SelectVariant(master.Variants, maxHeight: 720).Height);
        Assert.Equal(480, HlsPlaylistParser.SelectVariant(master.Variants, maxBandwidth: 2_000_000).Height);
        // Cap below everything: smallest available, never an invented quality.
        Assert.Equal(480, HlsPlaylistParser.SelectVariant(master.Variants, maxHeight: 144).Height);
    }

    [Fact]
    public async Task Hls_Encrypted_RefusedBeforeFetchingSegments()
    {
        var routes = new Routes();
        routes.Text("/enc.m3u8", """
            #EXTM3U
            #EXT-X-TARGETDURATION:10
            #EXT-X-KEY:METHOD=AES-128,URI="key.bin",IV=0x1234
            #EXTINF:10.0,
            seg1.ts
            #EXT-X-ENDLIST
            """);
        routes.Bytes("/seg1.ts", "secret");

        using var server = routes.Server();
        var downloader = new HlsDownloader(server.CreateHttpClient(), FastOptions());
        var ex = await Assert.ThrowsAsync<EncryptedMediaException>(() =>
            downloader.DownloadAsync(new HlsDownloadRequest(server.UriFor("enc.m3u8"), OutDir, "enc")));
        Assert.Equal("AES-128", ex.Method);
        Assert.Equal(0, routes.Count("/seg1.ts"));
    }

    [Fact]
    public async Task Hls_SegmentRetry_After503WithRetryAfter()
    {
        var routes = new Routes();
        routes.Text("/v.m3u8", MediaPlaylist("seg1.ts"));
        routes.Map["/seg1.ts"] = attempt => attempt == 1
            ? TestResponse.Status(503, "Service Unavailable", ("Retry-After", "0"))
            : new TestResponse { Body = Encoding.UTF8.GetBytes("data") };

        using var server = routes.Server();
        var downloader = new HlsDownloader(server.CreateHttpClient(), FastOptions());
        var result = await downloader.DownloadAsync(
            new HlsDownloadRequest(server.UriFor("v.m3u8"), OutDir, "retry"));

        Assert.Equal("data", await File.ReadAllTextAsync(result.VideoPath!));
        Assert.Equal(2, routes.Count("/seg1.ts"));
    }

    [Fact]
    public async Task Hls_Resume_SkipsCompletedSegments()
    {
        var routes = new Routes();
        routes.Text("/v.m3u8", MediaPlaylist("seg1.ts", "seg2.ts"));
        routes.Bytes("/seg1.ts", "one-");
        var seg2Broken = true;
        routes.Map["/seg2.ts"] = _ => seg2Broken
            ? TestResponse.Status(500, "Server Error")
            : new TestResponse { Body = Encoding.UTF8.GetBytes("two") };

        using var server = routes.Server();
        var downloader = new HlsDownloader(server.CreateHttpClient(),
            new MediaDownloadOptions
            {
                MaxRetries = 1,
                InitialRetryDelay = TimeSpan.FromMilliseconds(5),
                MaxRetryDelay = TimeSpan.FromMilliseconds(20),
                FfmpegPath = "/nonexistent/ffmpeg",
            });
        var request = new HlsDownloadRequest(server.UriFor("v.m3u8"), OutDir, "resume");

        await Assert.ThrowsAsync<MediaException>(() => downloader.DownloadAsync(request));
        var seg1RequestsAfterFailure = routes.Count("/seg1.ts");
        Assert.True(seg1RequestsAfterFailure >= 1);
        // Sidecar state persisted next to the .part file.
        Assert.True(File.Exists(Path.Combine(OutDir, "resume.ts.part.state.json")));

        seg2Broken = false;
        var result = await downloader.DownloadAsync(request);
        Assert.Equal("one-two", await File.ReadAllTextAsync(result.VideoPath!));
        // Completed segment was not re-fetched on resume.
        Assert.Equal(seg1RequestsAfterFailure, routes.Count("/seg1.ts"));
        // State cleaned up after successful merge.
        Assert.False(File.Exists(Path.Combine(OutDir, "resume.ts.part.state.json")));
    }

    [Fact]
    public async Task Hls_CorruptedSegmentFile_IsRefetchedNotMerged()
    {
        var routes = new Routes();
        routes.Text("/v.m3u8", MediaPlaylist("seg1.ts", "seg2.ts"));
        routes.Bytes("/seg1.ts", "good-");
        var seg2Broken = true;
        routes.Map["/seg2.ts"] = _ => seg2Broken
            ? TestResponse.Status(500, "Server Error")
            : new TestResponse { Body = Encoding.UTF8.GetBytes("tail") };

        using var server = routes.Server();
        var downloader = new HlsDownloader(server.CreateHttpClient(),
            new MediaDownloadOptions
            {
                MaxRetries = 0,
                FfmpegPath = "/nonexistent/ffmpeg",
            });
        var request = new HlsDownloadRequest(server.UriFor("v.m3u8"), OutDir, "corrupt");
        await Assert.ThrowsAsync<MediaException>(() => downloader.DownloadAsync(request));

        // Tamper with the completed segment: length no longer matches state.
        var segmentFile = Path.Combine(OutDir, "corrupt.ts.part.segments", "seg-000000.bin");
        await File.AppendAllTextAsync(segmentFile, "XXXX");

        seg2Broken = false;
        var result = await downloader.DownloadAsync(request);
        Assert.Equal("good-tail", await File.ReadAllTextAsync(result.VideoPath!));
        Assert.Equal(2, routes.Count("/seg1.ts")); // refetched once
    }

    [Fact]
    public async Task Hls_Fmp4_InitSegmentConcatenatedFirst()
    {
        var routes = new Routes();
        routes.Text("/v.m3u8", """
            #EXTM3U
            #EXT-X-TARGETDURATION:6
            #EXT-X-MAP:URI="init.mp4"
            #EXTINF:6.0,
            seg1.m4s
            #EXTINF:6.0,
            seg2.m4s
            #EXT-X-ENDLIST
            """);
        routes.Bytes("/init.mp4", "INIT|");
        routes.Bytes("/seg1.m4s", "S1|");
        routes.Bytes("/seg2.m4s", "S2");

        using var server = routes.Server();
        var downloader = new HlsDownloader(server.CreateHttpClient(), FastOptions());
        var result = await downloader.DownloadAsync(
            new HlsDownloadRequest(server.UriFor("v.m3u8"), OutDir, "fmp4"));

        Assert.EndsWith(".mp4", result.VideoPath);
        Assert.Equal("INIT|S1|S2", await File.ReadAllTextAsync(result.VideoPath!));
        Assert.Equal(MuxStatus.NotNeededSingleTrack, result.MuxStatus);
    }

    [Fact]
    public async Task Hls_Live_PollsUntilEndList()
    {
        var routes = new Routes();
        routes.Map["/live.m3u8"] = attempt => new TestResponse
        {
            Body = Encoding.UTF8.GetBytes(attempt < 3
                ? "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:2.0,\nseg1.ts\n#EXTINF:2.0,\nseg2.ts\n"
                : "#EXTM3U\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:2.0,\nseg1.ts\n#EXTINF:2.0,\nseg2.ts\n#EXTINF:2.0,\nseg3.ts\n#EXT-X-ENDLIST\n"),
        };
        routes.Bytes("/seg1.ts", "1");
        routes.Bytes("/seg2.ts", "2");
        routes.Bytes("/seg3.ts", "3");

        using var server = routes.Server();
        var downloader = new HlsDownloader(server.CreateHttpClient(), FastOptions());
        var result = await downloader.DownloadAsync(
            new HlsDownloadRequest(server.UriFor("live.m3u8"), OutDir, "live"));

        Assert.Equal("123", await File.ReadAllTextAsync(result.VideoPath!));
        Assert.True(routes.Count("/live.m3u8") >= 3);
        // Already-captured live segments are not re-downloaded while polling.
        Assert.Equal(1, routes.Count("/seg1.ts"));
    }

    // ----------------------------------------------------------------- DASH

    private const string DashTemplateMpd = """
        <?xml version="1.0" encoding="UTF-8"?>
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT30S">
          <BaseURL>cdn/</BaseURL>
          <Period duration="PT30S">
            <AdaptationSet mimeType="video/mp4" contentType="video">
              <SegmentTemplate timescale="1" duration="10" startNumber="1"
                  initialization="init-$RepresentationID$.mp4"
                  media="seg-$RepresentationID$-$Number%03d$.m4s"/>
              <Representation id="v360" bandwidth="800000" width="640" height="360" codecs="avc1.4d401e"/>
              <Representation id="v720" bandwidth="2500000" width="1280" height="720" codecs="avc1.640028"/>
            </AdaptationSet>
            <AdaptationSet mimeType="audio/mp4" contentType="audio" lang="en">
              <SegmentTemplate timescale="1" duration="10" startNumber="1"
                  initialization="init-$RepresentationID$.mp4"
                  media="seg-$RepresentationID$-$Number%03d$.m4s"/>
              <Representation id="a1" bandwidth="128000" codecs="mp4a.40.2"/>
            </AdaptationSet>
          </Period>
        </MPD>
        """;

    [Fact]
    public async Task Dash_Template_DownloadsSelectedVideoAndAudio()
    {
        var routes = new Routes();
        routes.Text("/manifest.mpd", DashTemplateMpd);
        foreach (var rep in new[] { "v720", "a1" })
        {
            routes.Bytes($"/cdn/init-{rep}.mp4", $"INIT-{rep}|");
            for (var i = 1; i <= 3; i++)
            {
                routes.Bytes($"/cdn/seg-{rep}-{i:D3}.m4s", $"{rep}-{i}|");
            }
        }

        using var server = routes.Server();
        var downloader = new DashDownloader(server.CreateHttpClient(), FastOptions());
        var result = await downloader.DownloadAsync(
            new DashDownloadRequest(server.UriFor("manifest.mpd"), OutDir, "dashmovie", MaxHeight: 720));

        Assert.Contains("1280x720", result.SelectedVariantDescription);
        Assert.Equal("INIT-v720|v720-1|v720-2|v720-3|",
            await File.ReadAllTextAsync(result.VideoPath!));
        Assert.Equal("INIT-a1|a1-1|a1-2|a1-3|",
            await File.ReadAllTextAsync(result.AudioPath!));
        Assert.Equal(MuxStatus.FfmpegNotFound, result.MuxStatus);
        Assert.Equal(0, routes.Count("/cdn/init-v360.mp4"));
    }

    [Fact]
    public void Dash_Timeline_AndTemplateExpansion()
    {
        var mpd = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT30S">
              <Period duration="PT30S">
                <AdaptationSet mimeType="video/mp4">
                  <SegmentTemplate timescale="1000" startNumber="5"
                      initialization="i-$RepresentationID$.mp4" media="s-$Time$.m4s">
                    <SegmentTimeline>
                      <S t="0" d="10000" r="1"/>
                      <S d="5000" r="1"/>
                    </SegmentTimeline>
                  </SegmentTemplate>
                  <Representation id="v1" bandwidth="1000000" width="1280" height="720"/>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        var manifest = DashManifestParser.Parse(mpd, new Uri("http://example.test/m.mpd"));
        var period = manifest.Periods[0];
        var set = period.AdaptationSets[0];
        var plan = DashManifestParser.BuildSegmentPlan(manifest, period, set, set.Representations[0]);

        Assert.Equal(
            ["i-v1.mp4", "s-0.m4s", "s-10000.m4s", "s-20000.m4s", "s-25000.m4s"],
            plan.Select(p => Path.GetFileName(p.Url.AbsolutePath)).ToArray());
        Assert.Equal("seg-00042.m4s",
            DashManifestParser.ExpandTemplate("seg-$Number%05d$.m4s", set.Representations[0], 42, 0));
    }

    [Fact]
    public void Dash_SegmentList_AndSegmentBase_Plans()
    {
        var listMpd = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT20S">
              <Period><AdaptationSet mimeType="video/mp4">
                <SegmentList>
                  <Initialization sourceURL="init.mp4"/>
                  <SegmentURL media="a.m4s"/><SegmentURL media="b.m4s"/>
                </SegmentList>
                <Representation id="v" bandwidth="500000"/>
              </AdaptationSet></Period>
            </MPD>
            """;
        var manifest = DashManifestParser.Parse(listMpd, new Uri("http://example.test/dir/m.mpd"));
        var period = manifest.Periods[0];
        var set = period.AdaptationSets[0];
        var plan = DashManifestParser.BuildSegmentPlan(manifest, period, set, set.Representations[0]);
        Assert.Equal(
            ["http://example.test/dir/init.mp4", "http://example.test/dir/a.m4s", "http://example.test/dir/b.m4s"],
            plan.Select(p => p.Url.AbsoluteUri).ToArray());

        var baseMpd = """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT20S">
              <Period><AdaptationSet mimeType="video/mp4">
                <SegmentBase indexRange="100-199"><Initialization range="0-99"/></SegmentBase>
                <Representation id="v" bandwidth="500000"><BaseURL>movie.mp4</BaseURL></Representation>
              </AdaptationSet></Period>
            </MPD>
            """;
        manifest = DashManifestParser.Parse(baseMpd, new Uri("http://example.test/dir/m.mpd"));
        period = manifest.Periods[0];
        set = period.AdaptationSets[0];
        plan = DashManifestParser.BuildSegmentPlan(manifest, period, set, set.Representations[0]);
        Assert.Equal(2, plan.Count);
        Assert.Equal((0L, 99L), (plan[0].RangeFrom!.Value, plan[0].RangeTo!.Value));
        Assert.Equal(100L, plan[1].RangeFrom);
        Assert.Null(plan[1].RangeTo);
        Assert.EndsWith("/dir/movie.mp4", plan[0].Url.AbsoluteUri);
    }

    [Fact]
    public async Task Dash_Drm_Refused()
    {
        var routes = new Routes();
        routes.Text("/drm.mpd", """
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT10S">
              <Period><AdaptationSet mimeType="video/mp4">
                <ContentProtection schemeIdUri="urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed"/>
                <SegmentTemplate duration="10" media="s-$Number$.m4s"/>
                <Representation id="v" bandwidth="500000"/>
              </AdaptationSet></Period>
            </MPD>
            """);

        using var server = routes.Server();
        var downloader = new DashDownloader(server.CreateHttpClient(), FastOptions());
        var ex = await Assert.ThrowsAsync<DrmProtectedException>(() =>
            downloader.DownloadAsync(new DashDownloadRequest(server.UriFor("drm.mpd"), OutDir, "drm")));
        Assert.Contains("edef8ba9", ex.SchemeId);
    }

    // ------------------------------------------------------------- detection

    [Theory]
    [InlineData("http://x.test/movie.mp4", null, MediaKind.Video)]
    [InlineData("http://x.test/movie.webm?token=1", null, MediaKind.Video)]
    [InlineData("http://x.test/clip.m4v", null, MediaKind.Video)]
    [InlineData("http://x.test/clip.mov", null, MediaKind.Video)]
    [InlineData("http://x.test/stream.m3u8", null, MediaKind.HlsPlaylist)]
    [InlineData("http://x.test/manifest.mpd", null, MediaKind.DashManifest)]
    [InlineData("http://x.test/song.mp3", null, MediaKind.Audio)]
    [InlineData("http://x.test/subs.vtt", null, MediaKind.Subtitle)]
    [InlineData("http://x.test/watch?v=1", "application/vnd.apple.mpegurl", MediaKind.HlsPlaylist)]
    [InlineData("http://x.test/watch?v=1", "application/dash+xml; charset=utf-8", MediaKind.DashManifest)]
    [InlineData("http://x.test/file.bin", "video/mp4", MediaKind.Video)]
    [InlineData("http://x.test/file.bin", "audio/mpeg", MediaKind.Audio)]
    [InlineData("http://x.test/page.html", "text/html", MediaKind.Unknown)]
    public void Detection_Classify(string url, string? contentType, MediaKind expected) =>
        Assert.Equal(expected, MediaDetection.Classify(new Uri(url), contentType));

    [Fact]
    public void Detection_ContentLength_AndGrouping()
    {
        Assert.Equal(12345, MediaDetection.ParseContentLength("12345"));
        Assert.Null(MediaDetection.ParseContentLength("chunked"));
        Assert.Null(MediaDetection.ParseContentLength(null));
        Assert.Null(MediaDetection.ParseContentLength("-5"));

        // Same video, different qualities/segments -> same group key.
        var key1080 = MediaDetection.ComputeGroupKey(new Uri("http://cdn.test/v/movie_1080p.mp4"));
        var key720 = MediaDetection.ComputeGroupKey(new Uri("http://cdn.test/v/movie_720p.mp4"));
        var keyOther = MediaDetection.ComputeGroupKey(new Uri("http://cdn.test/v/other_720p.mp4"));
        Assert.Equal(key1080, key720);
        Assert.NotEqual(key1080, keyOther);

        // Page URL dominates grouping.
        var page = new Uri("http://site.test/watch/42");
        Assert.Equal(
            MediaDetection.ComputeGroupKey(new Uri("http://a.test/x.m3u8"), page),
            MediaDetection.ComputeGroupKey(new Uri("http://b.test/y.mp4"), page));

        var groups = MediaDetection.GroupItems(
        [
            new DetectedMediaItem(new Uri("http://cdn.test/v/movie_360p.mp4"), MediaKind.Video, Height: 360),
            new DetectedMediaItem(new Uri("http://cdn.test/v/movie_1080p.mp4"), MediaKind.Video, Height: 1080),
            new DetectedMediaItem(new Uri("http://cdn.test/v/other_720p.mp4"), MediaKind.Video, Height: 720),
        ]);
        Assert.Equal(2, groups.Count);
        var movie = groups.Single(g => g.Items.Count == 2);
        Assert.Equal(1080, movie.Best!.Height);
    }

    [Fact]
    public void Ffmpeg_Lookup_AndArguments()
    {
        Assert.Null(FfmpegMuxer.FindFfmpeg("/nonexistent/ffmpeg"));
        var args = FfmpegMuxer.BuildArguments("my video.ts", "audio.m4a", "out.mp4");
        // Paths are single arguments (no shell), stream copy only.
        Assert.Contains("my video.ts", args);
        Assert.Contains("copy", args);
        Assert.DoesNotContain(args, a => a.Contains("&&") || a.Contains(';'));
    }
}
