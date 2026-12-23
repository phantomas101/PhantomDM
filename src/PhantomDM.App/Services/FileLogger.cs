using System;
using System.IO;
using Microsoft.Extensions.Logging;

namespace PhantomDM.App.Services;

/// <summary>
/// Minimal thread-safe file logger (one file per day under LocalAppData\PhantomDM\logs).
/// Never log full URLs with query strings, cookies, or credentials — callers pass
/// host/status only, matching the engine's own logging rule.
/// </summary>
public sealed class FileLogger : ILogger
{
    private static readonly object Gate = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(
        LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        try
        {
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} [{logLevel}] {formatter(state, exception)}";
            if (exception is not null)
                line += Environment.NewLine + exception;
            lock (Gate)
            {
                Directory.CreateDirectory(AppPaths.LogsDirectory);
                var path = Path.Combine(AppPaths.LogsDirectory, $"phantomdm-{DateTime.Now:yyyyMMdd}.log");
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch
        {
            // Logging must never crash the app.
        }
    }

    public void Error(string message, Exception? exception = null) =>
        Log(LogLevel.Error, default, message, exception, (s, _) => s);

    public void Info(string message) =>
        Log(LogLevel.Information, default, message, null, (s, _) => s);
}
