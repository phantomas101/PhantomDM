using Microsoft.Extensions.Logging;
using PhantomDM.Application;
using PhantomDM.Domain;
using PhantomDM.DownloadEngine;
using PhantomDM.Infrastructure;
using PhantomDM.Shared;

namespace PhantomDM.Cli;

/// <summary>
/// Manual test harness for the Phase 1 engine. The WPF UI arrives in Phase 2;
/// this CLI exists so the engine can be exercised end-to-end today.
/// </summary>
internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return args.Length == 0 ? 1 : 0;
        }

        try
        {
            return args[0].ToLowerInvariant() switch
            {
                "probe" => await ProbeCommandAsync(args[1..]).ConfigureAwait(false),
                "download" => await DownloadCommandAsync(args[1..]).ConfigureAwait(false),
                "resume" => await ResumeCommandAsync(args[1..]).ConfigureAwait(false),
                "list" => await ListCommandAsync(args[1..]).ConfigureAwait(false),
                _ => UnknownCommand(args[0]),
            };
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine();
            Console.WriteLine("Paused. State was saved; resume it later with: PhantomDM.Cli resume <id>");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> ProbeCommandAsync(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: PhantomDM.Cli probe <url>");
            return 1;
        }

        var (engine, _) = CreateEngine(GetOption(args, "--db"));
        var probe = await engine.ProbeAsync(new Uri(args[0])).ConfigureAwait(false);
        Console.WriteLine($"File name:     {probe.SuggestedFileName}");
        Console.WriteLine($"Size:          {ByteSizeFormatter.Format(probe.FileSize)}");
        Console.WriteLine($"Range support: {(probe.SupportsRange ? "yes (segmented + resume)" : "no (single stream)")}");
        Console.WriteLine($"Final URL:     {probe.FinalUrl}");
        Console.WriteLine($"ETag:          {probe.ETag ?? "-"}");
        Console.WriteLine($"Last-Modified: {probe.LastModified?.ToString("u") ?? "-"}");
        Console.WriteLine($"Content-Type:  {probe.ContentType ?? "-"}");
        return 0;
    }

    private static async Task<int> DownloadCommandAsync(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: PhantomDM.Cli download <url> [--out <dir>] [--connections <n>] [--name <file>] [--sha256 <hex>] [--overwrite] [--db <path>]");
            return 1;
        }

        var url = new Uri(args[0]);
        var outputDirectory = GetOption(args, "--out") ?? Directory.GetCurrentDirectory();
        var connections = int.TryParse(GetOption(args, "--connections"), out var parsed) ? parsed : 8;

        var (engine, _) = CreateEngine(GetOption(args, "--db"));
        using var cancellation = CreateCancellation();

        var request = new DownloadRequest(
            url,
            outputDirectory,
            FileName: GetOption(args, "--name"),
            ConnectionCount: connections,
            ExpectedSha256: GetOption(args, "--sha256"),
            OverwriteExisting: HasFlag(args, "--overwrite"));

        var record = await engine
            .DownloadAsync(request, new ConsoleProgress(), cancellation.Token)
            .ConfigureAwait(false);

        Console.WriteLine();
        Console.WriteLine($"Completed: {record.SavePath} ({ByteSizeFormatter.Format(record.FileSize)})");
        Console.WriteLine($"Download id: {record.Id}");
        return 0;
    }

    private static async Task<int> ResumeCommandAsync(string[] args)
    {
        if (args.Length < 1 || !Guid.TryParse(args[0], out var id))
        {
            Console.Error.WriteLine("Usage: PhantomDM.Cli resume <download-id> [--db <path>]");
            return 1;
        }

        var (engine, _) = CreateEngine(GetOption(args, "--db"));
        using var cancellation = CreateCancellation();
        var record = await engine.ResumeAsync(id, new ConsoleProgress(), cancellation.Token).ConfigureAwait(false);
        Console.WriteLine();
        Console.WriteLine($"Completed: {record.SavePath} ({ByteSizeFormatter.Format(record.FileSize)})");
        return 0;
    }

    private static async Task<int> ListCommandAsync(string[] args)
    {
        var (_, repository) = CreateEngine(GetOption(args, "--db"));
        await repository.InitializeAsync().ConfigureAwait(false);
        var downloads = await repository.GetAllDownloadsAsync().ConfigureAwait(false);
        if (downloads.Count == 0)
        {
            Console.WriteLine("No downloads recorded yet.");
            return 0;
        }

        foreach (var download in downloads)
        {
            Console.WriteLine(
                $"{download.Id}  {download.Status,-11} {ByteSizeFormatter.Format(download.DownloadedBytes),12} / " +
                $"{ByteSizeFormatter.Format(download.FileSize),12}  {download.FileName}");
        }

        return 0;
    }

    private static (SegmentedDownloadEngine Engine, SqliteDownloadRepository Repository) CreateEngine(string? databasePath)
    {
        var path = databasePath ?? DefaultDatabasePath();
        var repository = new SqliteDownloadRepository(path);
        var engine = new SegmentedDownloadEngine(
            SegmentedDownloadEngine.CreateHttpClient(),
            repository,
            logger: new ConsoleLogger());
        return (engine, repository);
    }

    private static string DefaultDatabasePath()
    {
        var baseDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(baseDirectory))
        {
            baseDirectory = Directory.GetCurrentDirectory();
        }

        return Path.Combine(baseDirectory, "PhantomDM", "phantomdm.db");
    }

    private static CancellationTokenSource CreateCancellation()
    {
        var source = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            // First Ctrl+C pauses cleanly instead of killing mid-write.
            eventArgs.Cancel = true;
            source.Cancel();
        };
        return source;
    }

    private static string? GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }

        return null;
    }

    private static bool HasFlag(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    private static int UnknownCommand(string command)
    {
        Console.Error.WriteLine($"Unknown command '{command}'.");
        PrintHelp();
        return 1;
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
            PhantomDM CLI (Phase 1 engine test harness)

            Usage:
              PhantomDM.Cli probe <url>
              PhantomDM.Cli download <url> [--out <dir>] [--connections 1|2|4|8|16|32|64]
                                           [--name <file>] [--sha256 <hex>] [--overwrite] [--db <path>]
              PhantomDM.Cli resume <download-id> [--db <path>]
              PhantomDM.Cli list [--db <path>]

            Ctrl+C during a download pauses it; state is saved for resume.
            """);
    }

    private sealed class ConsoleProgress : IProgress<DownloadProgress>
    {
        private readonly object _gate = new();

        public void Report(DownloadProgress value)
        {
            lock (_gate)
            {
                var percent = value.PercentComplete.HasValue ? $"{value.PercentComplete.Value:0.0}%" : "--%";
                var eta = value.EstimatedTimeRemaining.HasValue
                    ? value.EstimatedTimeRemaining.Value.ToString(@"hh\:mm\:ss")
                    : "--:--:--";
                Console.Write(
                    $"\r[{value.Status}] {percent}  {ByteSizeFormatter.Format(value.DownloadedBytes)} / " +
                    $"{ByteSizeFormatter.Format(value.TotalBytes)}  {ByteSizeFormatter.FormatSpeed(value.BytesPerSecond)}  " +
                    $"ETA {eta}  connections {value.ActiveConnections}   ");
            }
        }
    }

    private sealed class ConsoleLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            Console.Error.WriteLine($"[{logLevel}] {formatter(state, exception)}");
        }
    }
}
