using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using PhantomDM.BrowserIntegration;
using Xunit;

namespace PhantomDM.Tests;

public sealed class NativeMessagingTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "phantomdm-native-tests", Guid.NewGuid().ToString("N"));

    public NativeMessagingTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { /* best effort */ }
    }

    private sealed class FakeSink(bool result) : IInboxSink
    {
        public List<string> Messages { get; } = [];

        public Task<bool> TrySendAsync(string jsonLine, CancellationToken cancellationToken = default)
        {
            if (result)
            {
                Messages.Add(jsonLine);
            }

            return Task.FromResult(result);
        }
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement;

    // --------------------------------------------------------------- framing

    [Fact]
    public async Task Framing_RoundTrip_AndCleanEof()
    {
        await using var stream = new MemoryStream();
        await NativeMessagingProtocol.WriteMessageAsync(stream, "{\"type\":\"ping\"}");
        await NativeMessagingProtocol.WriteMessageAsync(stream, "{\"type\":\"download-request\",\"url\":\"http://x.test/a.mp4\"}");
        stream.Position = 0;

        Assert.Equal("{\"type\":\"ping\"}",
            await NativeMessagingProtocol.ReadMessageAsync(stream));
        Assert.Contains("download-request",
            await NativeMessagingProtocol.ReadMessageAsync(stream));
        // Clean EOF at a message boundary -> null (browser closed the port).
        Assert.Null(await NativeMessagingProtocol.ReadMessageAsync(stream));
    }

    [Fact]
    public async Task Framing_Truncated_AndOversize_Throw()
    {
        await using var truncated = new MemoryStream([10, 0, 0, 0, (byte)'{', (byte)'}']);
        await Assert.ThrowsAsync<NativeMessagingException>(() =>
            NativeMessagingProtocol.ReadMessageAsync(truncated));

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(
            header, NativeMessagingProtocol.MaxMessageBytes + 1);
        await using var oversize = new MemoryStream(header);
        await Assert.ThrowsAsync<NativeMessagingException>(() =>
            NativeMessagingProtocol.ReadMessageAsync(oversize));
    }

    // --------------------------------------------------------------- service

    [Fact]
    public async Task Service_Ping_AndMalformedInput()
    {
        var service = new NativeHostService(new FakeSink(true), new FakeSink(true));

        var pong = Parse(await service.ProcessMessageAsync("{\"type\":\"ping\"}"));
        Assert.True(pong.GetProperty("ok").GetBoolean());
        Assert.Equal("pong", pong.GetProperty("type").GetString());

        var malformed = Parse(await service.ProcessMessageAsync("not json {"));
        Assert.False(malformed.GetProperty("ok").GetBoolean());
        Assert.True(malformed.TryGetProperty("error", out _));

        var unknown = Parse(await service.ProcessMessageAsync("{\"type\":\"explode\"}"));
        Assert.False(unknown.GetProperty("ok").GetBoolean());

        var badUrl = Parse(await service.ProcessMessageAsync(
            "{\"type\":\"download-request\",\"url\":\"file:///etc/passwd\"}"));
        Assert.False(badUrl.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Service_DownloadRequest_ForwardsToPipe_StripsCredentials()
    {
        var pipe = new FakeSink(true);
        var spool = new FakeSink(true);
        var service = new NativeHostService(pipe, spool);

        var reply = Parse(await service.ProcessMessageAsync("""
            {
              "type": "download-request",
              "url": "https://cdn.test/movie.mp4",
              "pageUrl": "https://site.test/watch/1",
              "pageTitle": "Movie",
              "referer": "https://site.test/",
              "userAgent": "TestBrowser/1.0",
              "filename": "movie.mp4",
              "headers": { "Cookie": "session=secret", "Authorization": "Bearer secret", "X-Custom": "kept" }
            }
            """));

        Assert.True(reply.GetProperty("ok").GetBoolean());
        Assert.False(reply.GetProperty("queued").GetBoolean());
        var forwarded = Assert.Single(pipe.Messages);
        Assert.Empty(spool.Messages);
        Assert.DoesNotContain("secret", forwarded);
        Assert.DoesNotContain("Cookie", forwarded);
        var envelope = Parse(forwarded);
        Assert.Equal("https://cdn.test/movie.mp4", envelope.GetProperty("url").GetString());
        Assert.Equal("kept",
            envelope.GetProperty("headers").GetProperty("X-Custom").GetString());
    }

    [Fact]
    public async Task Service_AppNotRunning_SpoolsToDisk()
    {
        var spoolDirectory = Path.Combine(_root, "inbox");
        var service = new NativeHostService(
            new FakeSink(false), new SpoolInboxSink(spoolDirectory));

        var reply = Parse(await service.ProcessMessageAsync(
            "{\"type\":\"download-request\",\"url\":\"https://cdn.test/a.zip\"}"));

        Assert.True(reply.GetProperty("ok").GetBoolean());
        Assert.True(reply.GetProperty("queued").GetBoolean());
        Assert.True(reply.GetProperty("spooled").GetBoolean());

        var files = Directory.GetFiles(spoolDirectory, "*.json");
        var file = Assert.Single(files);
        var envelope = Parse(await File.ReadAllTextAsync(file));
        Assert.Equal("download-request", envelope.GetProperty("type").GetString());
        Assert.Equal("https://cdn.test/a.zip", envelope.GetProperty("url").GetString());
        // Atomic write: no .tmp leftovers.
        Assert.Empty(Directory.GetFiles(spoolDirectory, "*.tmp"));
    }

    [Fact]
    public async Task Service_MediaDetected_FiltersAndCaps()
    {
        var pipe = new FakeSink(true);
        var service = new NativeHostService(pipe, new FakeSink(true));

        var reply = Parse(await service.ProcessMessageAsync("""
            {
              "type": "media-detected",
              "pageUrl": "https://site.test/watch/9",
              "pageTitle": "Clip",
              "items": [
                { "url": "https://cdn.test/v.m3u8", "kind": "HlsPlaylist", "height": 720 },
                { "url": "javascript:alert(1)", "kind": "Video" },
                { "url": "https://cdn.test/v.mp4", "kind": "Video", "contentLength": 12345 }
              ]
            }
            """));

        Assert.True(reply.GetProperty("ok").GetBoolean());
        var envelope = Parse(Assert.Single(pipe.Messages));
        var items = envelope.GetProperty("items");
        Assert.Equal(2, items.GetArrayLength());
        Assert.Equal(720, items[0].GetProperty("height").GetDouble());
    }

    [Fact]
    public async Task Service_LinkGrabber_DedupesAndValidates()
    {
        var pipe = new FakeSink(true);
        var service = new NativeHostService(pipe, new FakeSink(true));

        await service.ProcessMessageAsync("""
            {
              "type": "link-grabber",
              "pageUrl": "https://site.test/files",
              "links": [
                "https://cdn.test/a.zip",
                "https://cdn.test/a.zip",
                { "url": "https://cdn.test/b.pdf", "text": "Report" },
                "ftp://cdn.test/c.zip",
                "not a url"
              ]
            }
            """);

        var envelope = Parse(Assert.Single(pipe.Messages));
        var links = envelope.GetProperty("links");
        Assert.Equal(2, links.GetArrayLength());
    }
}
