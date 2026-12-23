using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PhantomDM.App.Models;

namespace PhantomDM.App.Services;

/// <summary>
/// Named-pipe listener "PhantomDM.MediaInbox" for the browser-extension native
/// host. Protocol: newline-delimited UTF-8 JSON, one message per line:
///   {"type":"media-detected","pageUrl":"...","pageTitle":"...","items":[{...}]}
///   {"type":"download-request","url":"...","pageUrl":"...","referer":"...",
///    "userAgent":"...","filename":"..."}
/// See README.md in this project for the full contract. Multiple sequential
/// client connections are accepted; malformed lines are logged and skipped.
/// </summary>
public sealed class MediaInboxService
{
    public const string PipeName = "PhantomDM.MediaInbox";
    private const int MaxLineLength = 4 * 1024 * 1024;

    private readonly FileLogger _log;
    private CancellationTokenSource? _cts;

    public MediaInboxService(FileLogger log) => _log = log;

    public event EventHandler<MediaDetectedEventArgs>? MediaDetected;
    public event EventHandler<DownloadRequestEventArgs>? DownloadRequested;

    public void Start()
    {
        _cts = new CancellationTokenSource();
        ImportSpool();
        _ = Task.Run(() => ListenLoopAsync(_cts.Token));
    }

    /// <summary>
    /// Picks up messages the native host spooled while the app was not
    /// running (%LocalAppData%\PhantomDM\inbox\*.json), oldest first,
    /// deleting each after handling. Malformed files are logged and removed
    /// so one bad file cannot block the queue forever.
    /// </summary>
    private void ImportSpool()
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PhantomDM", "inbox");
            if (!Directory.Exists(dir)) return;
            var files = Directory.GetFiles(dir, "*.json");
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var file in files)
            {
                try
                {
                    HandleMessage(File.ReadAllText(file));
                }
                catch (Exception ex)
                {
                    _log.Error($"Media inbox: spool file {Path.GetFileName(file)} ignored.", ex);
                }
                try { File.Delete(file); } catch { /* best effort */ }
            }
        }
        catch (Exception ex)
        {
            _log.Error("Media inbox: spool import failed.", ex);
        }
    }

    public void Stop() => _cts?.Cancel();

    private async Task ListenLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    PipeName, PipeDirection.In, maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                await ReadClientAsync(server, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.Error("Media inbox pipe error; retrying.", ex);
                try { await Task.Delay(1000, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ReadClientAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
            bufferSize: 8192, leaveOpen: true);
        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null) return; // client disconnected
            if (line.Length == 0 || line.Length > MaxLineLength) continue;
            HandleMessage(line);
        }
    }

    private void HandleMessage(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var type = GetString(root, "type");
            switch (type)
            {
                case "media-detected":
                    HandleMediaDetected(root);
                    break;
                case "download-request":
                    HandleDownloadRequest(root);
                    break;
                case "link-grabber":
                    HandleLinkGrabber(root);
                    break;
                default:
                    _log.Info($"Media inbox: ignoring unknown message type '{type}'.");
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Error("Media inbox: malformed message ignored.", ex);
        }
    }

    private void HandleMediaDetected(JsonElement root)
    {
        var pageUrl = GetString(root, "pageUrl") ?? string.Empty;
        var pageTitle = GetString(root, "pageTitle") ?? string.Empty;
        var items = new List<MediaItem>();
        if (root.TryGetProperty("items", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in array.EnumerateArray())
            {
                var url = GetString(el, "url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                items.Add(new MediaItem
                {
                    Url = url!,
                    Kind = GetString(el, "kind") ?? string.Empty,
                    ContentType = GetString(el, "contentType"),
                    Size = GetLong(el, "size"),
                    Width = GetInt(el, "width"),
                    Height = GetInt(el, "height"),
                    Bitrate = GetLong(el, "bitrate"),
                    ThumbnailUrl = GetString(el, "thumbnailUrl"),
                    Referer = GetString(el, "referer"),
                    UserAgent = GetString(el, "userAgent"),
                    GroupId = GetString(el, "groupId"),
                    FileName = GetString(el, "filename") ?? GetString(el, "fileName"),
                    PageUrl = pageUrl,
                    PageTitle = pageTitle,
                    ReceivedAt = DateTimeOffset.Now,
                });
            }
        }
        if (items.Count > 0)
            MediaDetected?.Invoke(this, new MediaDetectedEventArgs(items));
    }

    private void HandleLinkGrabber(JsonElement root)
    {
        var pageUrl = GetString(root, "pageUrl") ?? string.Empty;
        var pageTitle = GetString(root, "pageTitle") ?? string.Empty;
        var items = new List<MediaItem>();
        if (root.TryGetProperty("links", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in array.EnumerateArray())
            {
                var url = el.ValueKind == JsonValueKind.String ? el.GetString() : GetString(el, "url");
                if (string.IsNullOrWhiteSpace(url)) continue;
                items.Add(new MediaItem
                {
                    Url = url!,
                    Kind = string.Empty,
                    FileName = el.ValueKind == JsonValueKind.Object ? GetString(el, "text") : null,
                    PageUrl = pageUrl,
                    PageTitle = pageTitle,
                    ReceivedAt = DateTimeOffset.Now,
                });
            }
        }
        if (items.Count > 0)
            MediaDetected?.Invoke(this, new MediaDetectedEventArgs(items));
    }

    private void HandleDownloadRequest(JsonElement root)
    {
        var url = GetString(root, "url");
        if (string.IsNullOrWhiteSpace(url)) return;
        DownloadRequested?.Invoke(this, new DownloadRequestEventArgs
        {
            Url = url!,
            PageUrl = GetString(root, "pageUrl"),
            Referer = GetString(root, "referer"),
            UserAgent = GetString(root, "userAgent"),
            FileName = GetString(root, "filename") ?? GetString(root, "fileName"),
        });
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? GetLong(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)
            ? n : null;

    private static int? GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n : null;
}
