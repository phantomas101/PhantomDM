using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PhantomDM.App.Models;
using PhantomDM.Application;

namespace PhantomDM.App.Services;

/// <summary>Loads/saves AppSettings as JSON in the SQLite Settings table (key app.settings.v1).</summary>
public sealed class SettingsService
{
    private const string SettingsKey = "app.settings.v1";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IDownloadRepository _repository;
    private readonly FileLogger _log;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private CancellationTokenSource? _debounce;

    public SettingsService(IDownloadRepository repository, FileLogger log)
    {
        _repository = repository;
        _log = log;
    }

    public AppSettings Current { get; private set; } = new();

    public event EventHandler? Changed;

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var json = await _repository.GetSettingAsync(SettingsKey, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                Current = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch (Exception ex)
        {
            _log.Error("Failed to load settings; using defaults.", ex);
            Current = new AppSettings();
        }

        if (string.IsNullOrWhiteSpace(Current.DefaultFolder))
            Current.DefaultFolder = AppPaths.DefaultDownloadFolder;
        if (Current.MaxSimultaneous < 1) Current.MaxSimultaneous = 3;
        if (Current.DefaultConnections is not (1 or 2 or 4 or 8 or 16 or 32 or 64))
            Current.DefaultConnections = 8;
    }

    /// <summary>Debounced save (500 ms) so slider/text edits do not hammer SQLite.</summary>
    public void SaveSoon()
    {
        _debounce?.Cancel();
        _debounce = new CancellationTokenSource();
        var token = _debounce.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500, token).ConfigureAwait(false);
                await SaveAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        }, token);
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        await _saveGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = JsonSerializer.Serialize(Current, JsonOptions);
            await _repository.SetSettingAsync(SettingsKey, json, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("Failed to save settings.", ex);
        }
        finally
        {
            _saveGate.Release();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public string ExportJson() => JsonSerializer.Serialize(Current, JsonOptions);

    public bool TryImportJson(string json)
    {
        try
        {
            var imported = JsonSerializer.Deserialize<AppSettings>(json);
            if (imported is null) return false;
            Current = imported;
            if (string.IsNullOrWhiteSpace(Current.DefaultFolder))
                Current.DefaultFolder = AppPaths.DefaultDownloadFolder;
            return true;
        }
        catch (Exception ex)
        {
            _log.Error("Settings import failed.", ex);
            return false;
        }
    }

    public void ResetToDefaults()
    {
        Current = new AppSettings { DefaultFolder = AppPaths.DefaultDownloadFolder };
    }

    // ---- Proxy password: DPAPI (CurrentUser) so it is never plain text in the DB ----

    public string GetProxyPassword()
    {
        if (string.IsNullOrEmpty(Current.ProxyPasswordProtected)) return string.Empty;
        try
        {
            var bytes = ProtectedData.Unprotect(
                Convert.FromBase64String(Current.ProxyPasswordProtected), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex)
        {
            _log.Error("Could not decrypt stored proxy password.", ex);
            return string.Empty;
        }
    }

    public void SetProxyPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            Current.ProxyPasswordProtected = string.Empty;
            return;
        }
        var bytes = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(password), null, DataProtectionScope.CurrentUser);
        Current.ProxyPasswordProtected = Convert.ToBase64String(bytes);
    }
}
