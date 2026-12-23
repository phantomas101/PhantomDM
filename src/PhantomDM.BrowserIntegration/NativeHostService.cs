using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhantomDM.BrowserIntegration;

/// <summary>Where validated extension messages go (app pipe or spool files).</summary>
public interface IInboxSink
{
    /// <summary>True when the message was delivered to this sink.</summary>
    Task<bool> TrySendAsync(string jsonLine, CancellationToken cancellationToken = default);
}

/// <summary>
/// Forwards messages to the running PhantomDM app over the named pipe
/// <c>PhantomDM.MediaInbox</c> as newline-delimited JSON (one message per
/// line). Returns false quickly when the app is not running so the caller
/// can spool instead.
/// </summary>
public sealed class NamedPipeInboxSink(
    string pipeName = NativeHostService.PipeName,
    int connectTimeoutMs = 750) : IInboxSink
{
    public async Task<bool> TrySendAsync(string jsonLine, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(connectTimeoutMs, cancellationToken).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(jsonLine + "\n");
            await pipe.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await pipe.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// Spools messages as <c>*.json</c> files (atomic temp-file + rename) for the
/// app to pick up on next start. Default location:
/// <c>%LocalAppData%\PhantomDM\inbox</c>.
/// </summary>
public sealed class SpoolInboxSink(string? directory = null) : IInboxSink
{
    public string DirectoryPath { get; } = directory ?? DefaultDirectory();

    public static string DefaultDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PhantomDM", "inbox");

    public async Task<bool> TrySendAsync(string jsonLine, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(DirectoryPath);
        var name = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.json";
        var tempPath = Path.Combine(DirectoryPath, name + ".tmp");
        var finalPath = Path.Combine(DirectoryPath, name);
        await File.WriteAllTextAsync(tempPath, jsonLine, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, finalPath);
        return true;
    }
}

/// <summary>
/// Validates extension messages and routes them to the app (named pipe) or
/// the spool directory. Always produces a reply JSON object
/// <c>{ok:true,...}</c> or <c>{ok:false,error:"..."}</c>; malformed input is
/// an error reply, never a crash.
///
/// Privacy rules: only http/https URLs are accepted; Cookie/Authorization
/// headers are stripped and never forwarded, stored, or logged; sizes and
/// list lengths are capped; nothing is logged with URLs or header values.
/// </summary>
public sealed class NativeHostService
{
    public const string PipeName = "PhantomDM.MediaInbox";
    public const string HostName = "com.phantomdm.nativehost";
    public const string Version = "0.1.0";

    private const int MaxStringLength = 8192;
    private const int MaxItems = 500;
    private const int MaxLinks = 1000;
    private const int MaxHeaders = 32;

    private static readonly HashSet<string> StrippedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "cookie", "authorization", "proxy-authorization", "set-cookie",
    };

    private readonly IInboxSink _pipeSink;
    private readonly IInboxSink _spoolSink;

    public NativeHostService(IInboxSink? pipeSink = null, IInboxSink? spoolSink = null)
    {
        _pipeSink = pipeSink ?? new NamedPipeInboxSink();
        _spoolSink = spoolSink ?? new SpoolInboxSink();
    }

    /// <summary>Processes one raw JSON message; returns the reply JSON.</summary>
    public async Task<string> ProcessMessageAsync(
        string json, CancellationToken cancellationToken = default)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return Error("Malformed JSON message.");
        }

        if (root is null)
        {
            return Error("Message must be a JSON object.");
        }

        var type = GetString(root, "type");
        try
        {
            switch (type)
            {
                case "ping":
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["type"] = "pong",
                        ["host"] = HostName,
                        ["version"] = Version,
                    }.ToJsonString();

                case "download-request":
                {
                    var url = GetString(root, "url");
                    if (!IsHttpUrl(url))
                    {
                        return Error("download-request requires an http/https url.");
                    }

                    var envelope = new JsonObject
                    {
                        ["type"] = "download-request",
                        ["receivedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                        ["url"] = Cap(url),
                        ["pageUrl"] = CapHttpUrl(GetString(root, "pageUrl")),
                        ["pageTitle"] = Cap(GetString(root, "pageTitle")),
                        ["referer"] = CapHttpUrl(GetString(root, "referer")),
                        ["userAgent"] = Cap(GetString(root, "userAgent")),
                        ["filename"] = Cap(GetString(root, "filename")),
                        ["headers"] = SanitizeHeaders(root["headers"] as JsonObject),
                    };
                    return await ForwardAsync(envelope, cancellationToken).ConfigureAwait(false);
                }

                case "media-detected":
                {
                    var items = SanitizeItems(root["items"] as JsonArray);
                    var envelope = new JsonObject
                    {
                        ["type"] = "media-detected",
                        ["receivedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                        ["pageUrl"] = CapHttpUrl(GetString(root, "pageUrl")),
                        ["pageTitle"] = Cap(GetString(root, "pageTitle")),
                        ["items"] = items,
                    };
                    return await ForwardAsync(envelope, cancellationToken).ConfigureAwait(false);
                }

                case "link-grabber":
                {
                    var links = SanitizeLinks(root["links"] as JsonArray);
                    var envelope = new JsonObject
                    {
                        ["type"] = "link-grabber",
                        ["receivedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
                        ["pageUrl"] = CapHttpUrl(GetString(root, "pageUrl")),
                        ["pageTitle"] = Cap(GetString(root, "pageTitle")),
                        ["links"] = links,
                    };
                    return await ForwardAsync(envelope, cancellationToken).ConfigureAwait(false);
                }

                default:
                    return Error($"Unknown message type '{Cap(type) ?? "(missing)"}'.");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Never leak internals (or message content) to the extension/log.
            return Error($"Host error ({ex.GetType().Name}).");
        }
    }

    private async Task<string> ForwardAsync(JsonObject envelope, CancellationToken cancellationToken)
    {
        var line = envelope.ToJsonString();
        if (await _pipeSink.TrySendAsync(line, cancellationToken).ConfigureAwait(false))
        {
            return new JsonObject { ["ok"] = true, ["queued"] = false, ["spooled"] = false }
                .ToJsonString();
        }

        await _spoolSink.TrySendAsync(line, cancellationToken).ConfigureAwait(false);
        return new JsonObject { ["ok"] = true, ["queued"] = true, ["spooled"] = true }
            .ToJsonString();
    }

    private static string Error(string message) =>
        new JsonObject { ["ok"] = false, ["error"] = message }.ToJsonString();

    private static JsonObject SanitizeHeaders(JsonObject? headers)
    {
        var result = new JsonObject();
        if (headers is null)
        {
            return result;
        }

        foreach (var (name, value) in headers)
        {
            if (result.Count >= MaxHeaders)
            {
                break;
            }

            if (StrippedHeaders.Contains(name))
            {
                continue; // credentials are never forwarded or stored
            }

            var text = value?.GetValue<string>();
            if (text is not null)
            {
                result[name] = Cap(text);
            }
        }

        return result;
    }

    private static JsonArray SanitizeItems(JsonArray? items)
    {
        var result = new JsonArray();
        if (items is null)
        {
            return result;
        }

        foreach (var node in items)
        {
            if (result.Count >= MaxItems)
            {
                break;
            }

            if (node is not JsonObject item)
            {
                continue;
            }

            var url = GetString(item, "url");
            if (!IsHttpUrl(url))
            {
                continue;
            }

            var clean = new JsonObject
            {
                ["url"] = Cap(url),
                ["kind"] = Cap(GetString(item, "kind")),
                ["contentType"] = Cap(GetString(item, "contentType")),
                ["label"] = Cap(GetString(item, "label")),
                ["width"] = GetNumber(item, "width"),
                ["height"] = GetNumber(item, "height"),
                ["bandwidth"] = GetNumber(item, "bandwidth"),
                ["contentLength"] = GetNumber(item, "contentLength"),
            };
            result.Add(clean);
        }

        return result;
    }

    private static JsonArray SanitizeLinks(JsonArray? links)
    {
        var result = new JsonArray();
        if (links is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in links)
        {
            if (result.Count >= MaxLinks)
            {
                break;
            }

            string? url = node switch
            {
                JsonObject obj => GetString(obj, "url") ?? GetString(obj, "href"),
                _ => node?.GetValue<string>(),
            };
            if (!IsHttpUrl(url) || !seen.Add(url!))
            {
                continue;
            }

            if (node is JsonObject linkObject)
            {
                result.Add(new JsonObject
                {
                    ["url"] = Cap(url),
                    ["text"] = Cap(GetString(linkObject, "text")),
                });
            }
            else
            {
                result.Add(Cap(url));
            }
        }

        return result;
    }

    private static string? GetString(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonNode? GetNumber(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<double>(out var number)
            ? JsonValue.Create(number)
            : null;

    private static bool IsHttpUrl(string? value) =>
        value is not null &&
        value.Length <= MaxStringLength &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https";

    private static string? Cap(string? value) =>
        value is null ? null : value.Length <= MaxStringLength ? value : value[..MaxStringLength];

    private static string? CapHttpUrl(string? value) =>
        IsHttpUrl(value) ? value : null;
}
