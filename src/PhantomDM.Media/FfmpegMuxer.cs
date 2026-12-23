using System.Diagnostics;

namespace PhantomDM.Media;

public sealed record MuxResult(bool Success, string? OutputPath, string? Error);

/// <summary>
/// Optional muxing of separate video+audio tracks into one container with
/// ffmpeg (stream copy, no re-encode). PhantomDM works fully without ffmpeg:
/// callers deliver the separate tracks and report
/// <see cref="MuxStatus.FfmpegNotFound"/> explicitly.
/// Arguments are passed via <see cref="ProcessStartInfo.ArgumentList"/> —
/// never through a shell — so file names cannot inject commands.
/// </summary>
public static class FfmpegMuxer
{
    /// <summary>Finds ffmpeg: explicit path first, then PATH.</summary>
    public static string? FindFfmpeg(string? explicitPath = null)
    {
        if (!string.IsNullOrEmpty(explicitPath))
        {
            return File.Exists(explicitPath) ? explicitPath : null;
        }

        var pathVariable = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var names = OperatingSystem.IsWindows() ? new[] { "ffmpeg.exe", "ffmpeg" } : ["ffmpeg"];
        foreach (var directory in pathVariable.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            foreach (var name in names)
            {
                var candidate = Path.Combine(directory.Trim(), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    public static IReadOnlyList<string> BuildArguments(
        string videoPath, string audioPath, string outputPath, bool overwrite = true)
    {
        var args = new List<string> { "-hide_banner", "-loglevel", "error" };
        if (overwrite)
        {
            args.Add("-y");
        }

        args.AddRange([
            "-i", videoPath,
            "-i", audioPath,
            "-map", "0:v:0",
            "-map", "1:a:0",
            "-c", "copy",
            outputPath,
        ]);
        return args;
    }

    public static async Task<MuxResult> MuxAsync(
        string ffmpegPath,
        string videoPath,
        string audioPath,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildArguments(videoPath, audioPath, outputPath))
        {
            startInfo.ArgumentList.Add(arg);
        }

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("ffmpeg process did not start.");
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stderr = await stderrTask.ConfigureAwait(false);
            _ = await stdoutTask.ConfigureAwait(false);

            if (process.ExitCode == 0 && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0)
            {
                return new MuxResult(true, outputPath, null);
            }

            var tail = stderr.Length > 500 ? stderr[^500..] : stderr;
            return new MuxResult(false, null,
                $"ffmpeg exited with code {process.ExitCode}. {tail.Trim()}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new MuxResult(false, null, $"Could not run ffmpeg: {ex.Message}");
        }
    }
}
