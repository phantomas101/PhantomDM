using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using PhantomDM.Media;

namespace PhantomDM.App.Services;

/// <summary>
/// Downloads HLS/DASH manifests through PhantomDM.Media (segment engine with
/// retry/resume/order verification, separate audio/subtitle tracks, FFmpeg
/// mux when present). Encrypted/DRM streams are refused by the engine and
/// surfaced as a friendly message. Runs in the background; completion and
/// failure are reported to the user and written to the log.
/// </summary>
public sealed class MediaDownloadService
{
    private readonly HttpClientFactoryService _httpFactory;
    private readonly LocalizationService _localization;
    private readonly FileLogger _log;

    public MediaDownloadService(
        HttpClientFactoryService httpFactory, LocalizationService localization, FileLogger log)
    {
        _httpFactory = httpFactory;
        _localization = localization;
        _log = log;
    }

    public static bool IsManifest(string url, string? contentType = null) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && MediaDetection.Classify(uri, contentType) is MediaKind.HlsPlaylist or MediaKind.DashManifest;

    /// <summary>Starts a manifest download in the background. Returns immediately.</summary>
    public void StartManifestDownload(
        string url, string outputFolder, string? fileName,
        RequestHeaders? headers, int? maxHeight = null)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(outputFolder);
                using var http = _httpFactory.Create(perDownloadBucket: null, headers);
                var uri = new Uri(url);
                var kind = MediaDetection.Classify(uri);
                var progress = new Progress<MediaDownloadProgress>(p =>
                    _log.Info($"Media {p.Track}: {p.SegmentsCompleted}/{p.SegmentsTotal} segments, {p.BytesDownloaded} bytes."));
                MediaDownloadResult result = kind switch
                {
                    MediaKind.HlsPlaylist => await new HlsDownloader(http).DownloadAsync(
                        new HlsDownloadRequest(uri, outputFolder, fileName, MaxHeight: maxHeight),
                        progress, CancellationToken.None).ConfigureAwait(false),
                    MediaKind.DashManifest => await new DashDownloader(http).DownloadAsync(
                        new DashDownloadRequest(uri, outputFolder, fileName, MaxHeight: maxHeight),
                        progress, CancellationToken.None).ConfigureAwait(false),
                    _ => throw new InvalidOperationException("Not an HLS/DASH manifest URL."),
                };

                var mainPath = result.MuxedPath ?? result.VideoPath ?? result.AudioPath ?? outputFolder;
                _log.Info($"Media download complete: {result.SelectedVariantDescription}; " +
                          $"mux={result.MuxStatus}; file={Path.GetFileName(mainPath)}; " +
                          $"warnings={string.Join(" | ", result.Warnings)}");
                ShowMessage(
                    _localization.Get("Str_MediaDownloadComplete") + "\n" + mainPath
                    + (result.Warnings.Count > 0 ? "\n" + string.Join("\n", result.Warnings) : string.Empty),
                    MessageBoxImage.Information);
            }
            catch (Exception ex) when (ex is EncryptedMediaException or DrmProtectedException)
            {
                _log.Error("Media download refused (protected stream).", ex);
                ShowMessage(_localization.Get("Str_MediaProtectedRefused"), MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                _log.Error("Media download failed.", ex);
                ShowMessage(
                    _localization.Get("Str_MediaDownloadFailed") + "\n" + ex.Message,
                    MessageBoxImage.Error);
            }
        });
    }

    private static void ShowMessage(string text, MessageBoxImage icon)
    {
        var app = System.Windows.Application.Current;
        if (app is null) return;
        app.Dispatcher.Invoke(() =>
            MessageBox.Show(text, "PhantomDM", MessageBoxButton.OK, icon));
    }
}
