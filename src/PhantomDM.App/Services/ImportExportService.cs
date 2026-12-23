using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PhantomDM.App.ViewModels;
using PhantomDM.Domain;

namespace PhantomDM.App.Services;

public sealed class ExportedDownload
{
    public string Url { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Folder { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public int Connections { get; set; } = 8;
    public string Status { get; set; } = string.Empty;
    public long? FileSize { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>TXT link import, JSON download-list import/export, CSV history export.</summary>
public sealed class ImportExportService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static async Task<List<string>> ReadTxtUrlsAsync(string path)
    {
        var urls = new List<string>();
        foreach (var line in await File.ReadAllLinesAsync(path).ConfigureAwait(false))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                urls.Add(trimmed);
        }
        return urls;
    }

    public static List<string> ParseUrlLines(string text)
    {
        var urls = new List<string>();
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                urls.Add(trimmed);
        }
        return urls;
    }

    public static async Task ExportJsonAsync(string path, IEnumerable<DownloadItemViewModel> items)
    {
        var data = items.Select(i => new ExportedDownload
        {
            Url = i.Url,
            FileName = i.FileName,
            Folder = Path.GetDirectoryName(i.Record.SavePath) ?? string.Empty,
            Category = i.CategoryName,
            Connections = i.Record.ConnectionCount,
            Status = i.Status.ToString(),
            FileSize = i.FileSize,
            CreatedAt = i.CreatedAt,
            CompletedAt = i.CompletedAt,
        }).ToList();
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(data, JsonOptions), Encoding.UTF8)
            .ConfigureAwait(false);
    }

    public static async Task<List<ExportedDownload>> ImportJsonAsync(string path)
    {
        var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
        return JsonSerializer.Deserialize<List<ExportedDownload>>(json) ?? new List<ExportedDownload>();
    }

    public static async Task ExportCsvAsync(string path, IEnumerable<DownloadItemViewModel> items)
    {
        var sb = new StringBuilder();
        sb.AppendLine("FileName,Url,Status,FileSize,DownloadedBytes,Category,SavePath,CreatedAt,CompletedAt");
        foreach (var i in items)
        {
            sb.AppendLine(string.Join(",", new[]
            {
                Csv(i.FileName), Csv(i.Url), Csv(i.Status.ToString()),
                i.FileSize?.ToString() ?? string.Empty,
                i.DownloadedBytes.ToString(),
                Csv(i.CategoryName), Csv(i.Record.SavePath),
                Csv(i.CreatedAt.ToString("o")),
                Csv(i.CompletedAt?.ToString("o") ?? string.Empty),
            }));
        }
        // UTF-8 BOM so Excel renders Arabic file names correctly.
        await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true))
            .ConfigureAwait(false);
    }

    private static string Csv(string value) =>
        "\"" + value.Replace("\"", "\"\"") + "\"";
}
