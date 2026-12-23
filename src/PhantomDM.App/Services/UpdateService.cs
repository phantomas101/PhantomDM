using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace PhantomDM.App.Services;

/// <summary>
/// Optional update checker. INACTIVE until the user configures a real update
/// feed URL in settings (AppSettings.UpdateFeedUrl) — PhantomDM ships with no
/// update server and no fake URLs. Feed format (JSON):
///   {"version":"0.2.0","url":"https://.../PhantomDM-Setup.exe",
///    "sha256":"&lt;hex&gt;","notes":"..."}
/// The package is downloaded to temp, its SHA-256 verified against the feed,
/// and the installer is launched only after explicit user approval.
/// Settings/database in %LocalAppData%\PhantomDM are untouched by updates.
/// </summary>
public sealed class UpdateService
{
    private readonly SettingsService _settings;
    private readonly LocalizationService _localization;
    private readonly FileLogger _log;

    public UpdateService(SettingsService settings, LocalizationService localization, FileLogger log)
    {
        _settings = settings;
        _localization = localization;
        _log = log;
    }

    public static Version CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);

    public async Task CheckAsync(Window? owner, CancellationToken cancellationToken = default)
    {
        var feedUrl = _settings.Current.UpdateFeedUrl?.Trim();
        if (string.IsNullOrWhiteSpace(feedUrl)
            || !Uri.TryCreate(feedUrl, UriKind.Absolute, out var feedUri)
            || feedUri.Scheme != Uri.UriSchemeHttps)
        {
            MessageBox.Show(owner, _localization.Get("Str_UpdateNotConfigured"),
                "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var json = await http.GetStringAsync(feedUri, cancellationToken).ConfigureAwait(true);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var versionText = root.GetProperty("version").GetString() ?? string.Empty;
            var packageUrl = root.GetProperty("url").GetString() ?? string.Empty;
            var expectedSha = root.TryGetProperty("sha256", out var s) ? s.GetString() : null;
            var notes = root.TryGetProperty("notes", out var n) ? n.GetString() : null;

            if (!Version.TryParse(versionText, out var latest) || latest <= CurrentVersion)
            {
                MessageBox.Show(owner,
                    string.Format(_localization.Get("Str_UpdateUpToDate"), CurrentVersion),
                    "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!Uri.TryCreate(packageUrl, UriKind.Absolute, out var packageUri)
                || packageUri.Scheme != Uri.UriSchemeHttps
                || string.IsNullOrWhiteSpace(expectedSha))
            {
                throw new InvalidOperationException(
                    "Update feed must provide an HTTPS package URL and its SHA-256.");
            }

            var prompt = string.Format(
                _localization.Get("Str_UpdateAvailable"), CurrentVersion, latest)
                + (string.IsNullOrWhiteSpace(notes) ? string.Empty : "\n\n" + notes);
            if (MessageBox.Show(owner, prompt, "PhantomDM",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            var tempPath = Path.Combine(Path.GetTempPath(),
                "PhantomDM-Setup-" + latest + ".exe");
            await using (var source = await http.GetStreamAsync(packageUri, cancellationToken)
                             .ConfigureAwait(true))
            await using (var target = File.Create(tempPath))
            {
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(true);
            }

            var actualSha = Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(tempPath, cancellationToken)
                    .ConfigureAwait(true)));
            if (!string.Equals(actualSha, expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(tempPath);
                throw new InvalidOperationException(
                    "Downloaded update failed SHA-256 verification and was deleted.");
            }

            _log.Info($"Update {latest} downloaded and verified; launching installer after user approval.");
            Process.Start(new ProcessStartInfo(tempPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _log.Error("Update check failed.", ex);
            MessageBox.Show(owner,
                _localization.Get("Str_UpdateFailed") + "\n" + ex.Message,
                "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
