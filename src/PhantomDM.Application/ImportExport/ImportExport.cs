using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhantomDM.Application.ImportExport;

// ---------------------------------------------------------------- TXT import

public sealed record LinkImportResult(
    IReadOnlyList<Uri> Urls,
    int DuplicatesSkipped,
    int InvalidLinesSkipped,
    int CommentOrBlankLinesSkipped);

/// <summary>
/// Parses a plain-text link list: one URL per line. Blank lines and comment
/// lines (starting with <c>#</c> or <c>;</c>) are skipped, duplicates are
/// removed (case-insensitive), and only http/https URLs are accepted.
/// </summary>
public static class LinkListImporter
{
    public static LinkImportResult ParseText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var urls = new List<Uri>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = 0;
        var invalid = 0;
        var comments = 0;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim().TrimEnd('\r').Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
            {
                comments++;
                continue;
            }

            // Allow "url <whitespace> anything" lines by taking the first token,
            // and strip surrounding quotes some tools add.
            var token = line.Split([' ', '\t'], 2)[0].Trim('"', '\'');
            if (!Uri.TryCreate(token, UriKind.Absolute, out var uri) ||
                uri.Scheme is not ("http" or "https"))
            {
                invalid++;
                continue;
            }

            if (!seen.Add(uri.AbsoluteUri))
            {
                duplicates++;
                continue;
            }

            urls.Add(uri);
        }

        return new LinkImportResult(urls, duplicates, invalid, comments);
    }

    public static async Task<LinkImportResult> ParseFileAsync(
        string path, CancellationToken cancellationToken = default)
    {
        var text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        return ParseText(text);
    }
}

// ---------------------------------------------------------------- JSON list

/// <summary>One entry of an exported/imported JSON download list.</summary>
public sealed record DownloadListEntry(
    string Url,
    string? FileName = null,
    string? OutputDirectory = null,
    string? Category = null,
    string? SourcePage = null,
    int Priority = 1);

public static class DownloadListJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Envelope(int Version, DateTimeOffset ExportedAt, IReadOnlyList<DownloadListEntry> Downloads);

    public static string Serialize(IEnumerable<DownloadListEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var envelope = new Envelope(1, DateTimeOffset.UtcNow, entries.ToList());
        return JsonSerializer.Serialize(envelope, Options);
    }

    /// <summary>
    /// Parses either the envelope format written by <see cref="Serialize"/> or
    /// a bare JSON array of entries. Entries with non-http/https URLs are
    /// dropped. Throws <see cref="FormatException"/> on malformed JSON.
    /// </summary>
    public static IReadOnlyList<DownloadListEntry> Deserialize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        try
        {
            var trimmed = json.TrimStart();
            List<DownloadListEntry>? entries;
            if (trimmed.StartsWith('['))
            {
                entries = JsonSerializer.Deserialize<List<DownloadListEntry>>(json, Options);
            }
            else
            {
                entries = JsonSerializer.Deserialize<Envelope>(json, Options)?.Downloads.ToList();
            }

            if (entries is null)
            {
                throw new FormatException("The download list JSON is empty.");
            }

            return entries
                .Where(e => Uri.TryCreate(e.Url, UriKind.Absolute, out var u) &&
                            u.Scheme is "http" or "https")
                .ToList();
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid download list JSON: {ex.Message}", ex);
        }
    }
}

// ---------------------------------------------------------------- CSV history

public sealed record HistoryEntry(
    string FileName,
    string Url,
    long? SizeBytes,
    string Status,
    DateTimeOffset? CompletedAt,
    string? SavePath);

public static class HistoryCsvExporter
{
    public static string Export(IEnumerable<HistoryEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var builder = new StringBuilder();
        builder.Append("FileName,Url,SizeBytes,Status,CompletedAt,SavePath\r\n");
        foreach (var entry in entries)
        {
            builder.Append(Quote(entry.FileName)).Append(',')
                .Append(Quote(entry.Url)).Append(',')
                .Append(entry.SizeBytes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(Quote(entry.Status)).Append(',')
                .Append(entry.CompletedAt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(Quote(entry.SavePath ?? string.Empty))
                .Append("\r\n");
        }

        return builder.ToString();
    }

    private static string Quote(string value)
    {
        if (!value.Contains(',') && !value.Contains('"') &&
            !value.Contains('\n') && !value.Contains('\r'))
        {
            return value;
        }

        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}

// ---------------------------------------------------------------- hashing

public enum HashAlgorithmKind
{
    Sha256,
    Sha1,
    Md5,
}

public sealed record HashProgress(long BytesRead, long TotalBytes)
{
    public double Percent => TotalBytes > 0 ? BytesRead * 100.0 / TotalBytes : 100;
}

/// <summary>
/// Multi-algorithm file hashing with progress. SHA-256 also exists in
/// PhantomDM.Shared.HashHelper; this adds SHA-1/MD5 (for verifying files
/// against checksums publishers still post in those formats) and progress
/// reporting for large files.
/// </summary>
public static class FileHashing
{
    public static async Task<string> ComputeFileHashAsync(
        string filePath,
        HashAlgorithmKind algorithm = HashAlgorithmKind.Sha256,
        IProgress<HashProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        var total = stream.Length;

        using HashAlgorithm hash = algorithm switch
        {
            HashAlgorithmKind.Sha256 => SHA256.Create(),
            HashAlgorithmKind.Sha1 => SHA1.Create(),
            HashAlgorithmKind.Md5 => MD5.Create(),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm)),
        };

        var buffer = new byte[81920];
        long read = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.TransformBlock(buffer, 0, count, null, 0);
            read += count;
            progress?.Report(new HashProgress(read, total));
        }

        hash.TransformFinalBlock([], 0, 0);
        progress?.Report(new HashProgress(total, total));
        return Convert.ToHexString(hash.Hash!).ToLowerInvariant();
    }

    public static async Task<bool> VerifyFileHashAsync(
        string filePath,
        string expectedHex,
        HashAlgorithmKind algorithm = HashAlgorithmKind.Sha256,
        CancellationToken cancellationToken = default)
    {
        var actual = await ComputeFileHashAsync(filePath, algorithm, null, cancellationToken)
            .ConfigureAwait(false);
        return string.Equals(actual, expectedHex.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
