using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using PhantomDM.App.Models;
using PhantomDM.App.Services;
using PhantomDM.Application;

namespace PhantomDM.App.ViewModels;

public sealed class CategoryFolderRow : ObservableObject
{
    private string _folder = string.Empty;
    public required string CategoryName { get; init; }
    public string LabelKey => $"Str_Cat{CategoryName}";
    public string Folder
    {
        get => _folder;
        set => SetProperty(ref _folder, value);
    }
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppServices _services;

    public SettingsViewModel(AppServices services)
    {
        _services = services;
        var s = services.Settings.Current;

        LanguageIndex = s.Language == "ar" ? 1 : 0;
        ThemeIndex = s.Theme == "Light" ? 0 : 1;
        DefaultFolder = s.DefaultFolder;
        MaxSimultaneous = s.MaxSimultaneous;
        DefaultConnections = s.DefaultConnections;
        GlobalSpeedLimitKBps = s.GlobalSpeedLimitBps.HasValue ? s.GlobalSpeedLimitBps.Value / 1024 : 0;
        MinimizeToTray = s.MinimizeToTray;
        CloseToTray = s.CloseToTray;
        ConfirmOnExit = s.ConfirmOnExit;
        StartWithWindows = SystemIntegration.IsStartWithWindowsEnabled();
        NotifyOnComplete = s.NotifyOnComplete;
        NotifyOnFail = s.NotifyOnFail;
        SoundOnComplete = s.SoundOnComplete;
        SoundOnFail = s.SoundOnFail;
        ProxyEnabled = s.ProxyEnabled;
        ProxyHost = s.ProxyHost;
        ProxyPort = s.ProxyPort;
        ProxyUser = s.ProxyUser;
        ProxyPassword = services.Settings.GetProxyPassword();

        foreach (var category in services.Queue.Categories)
        {
            CategoryFolders.Add(new CategoryFolderRow
            {
                CategoryName = category.Name,
                Folder = services.Queue.CategoryFolder(category.Name),
            });
        }

        BrowseDefaultFolderCommand = new RelayCommand(() =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = DefaultFolder };
            if (dialog.ShowDialog() == true) DefaultFolder = dialog.FolderName;
        });
        BrowseCategoryFolderCommand = new RelayCommand(param =>
        {
            if (param is CategoryFolderRow row)
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog { InitialDirectory = row.Folder };
                if (dialog.ShowDialog() == true) row.Folder = dialog.FolderName;
            }
        });
        OpenLogFolderCommand = new RelayCommand(() => SystemIntegration.OpenFolder(AppPaths.LogsDirectory));
        CleanTempCommand = new RelayCommand(CleanTemp);
        ExportSettingsCommand = new AsyncRelayCommand(ExportSettingsAsync);
        ImportSettingsCommand = new AsyncRelayCommand(ImportSettingsAsync);
        ResetSettingsCommand = new RelayCommand(ResetSettings);
    }

    public Window? OwnerWindow { get; set; }
    public int[] ConnectionOptions => DownloadEngineOptions.AllowedConnectionCounts;
    public ObservableCollection<CategoryFolderRow> CategoryFolders { get; } = new();

    public int LanguageIndex { get; set; }
    public int ThemeIndex { get; set; }
    public string DefaultFolder { get; set; } = string.Empty;
    public int MaxSimultaneous { get; set; }
    public int DefaultConnections { get; set; }
    public long GlobalSpeedLimitKBps { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool CloseToTray { get; set; }
    public bool ConfirmOnExit { get; set; }
    public bool StartWithWindows { get; set; }
    public bool NotifyOnComplete { get; set; }
    public bool NotifyOnFail { get; set; }
    public bool SoundOnComplete { get; set; }
    public bool SoundOnFail { get; set; }
    public bool ProxyEnabled { get; set; }
    public string ProxyHost { get; set; } = string.Empty;
    public int ProxyPort { get; set; }
    public string ProxyUser { get; set; } = string.Empty;
    public string ProxyPassword { get; set; } = string.Empty;

    public RelayCommand BrowseDefaultFolderCommand { get; }
    public RelayCommand BrowseCategoryFolderCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }
    public RelayCommand CleanTempCommand { get; }
    public AsyncRelayCommand ExportSettingsCommand { get; }
    public AsyncRelayCommand ImportSettingsCommand { get; }
    public RelayCommand ResetSettingsCommand { get; }

    /// <summary>Applies everything live where feasible and persists.</summary>
    public async Task ApplyAsync()
    {
        var s = _services.Settings.Current;
        s.Language = LanguageIndex == 1 ? "ar" : "en";
        s.Theme = ThemeIndex == 0 ? "Light" : "Dark";
        s.DefaultFolder = DefaultFolder;
        s.MaxSimultaneous = Math.Clamp(MaxSimultaneous, 1, 32);
        s.DefaultConnections = DefaultConnections;
        s.GlobalSpeedLimitBps = GlobalSpeedLimitKBps > 0 ? GlobalSpeedLimitKBps * 1024 : null;
        s.MinimizeToTray = MinimizeToTray;
        s.CloseToTray = CloseToTray;
        s.ConfirmOnExit = ConfirmOnExit;
        s.StartWithWindows = StartWithWindows;
        s.NotifyOnComplete = NotifyOnComplete;
        s.NotifyOnFail = NotifyOnFail;
        s.SoundOnComplete = SoundOnComplete;
        s.SoundOnFail = SoundOnFail;
        s.ProxyEnabled = ProxyEnabled;
        s.ProxyHost = ProxyHost.Trim();
        s.ProxyPort = Math.Clamp(ProxyPort, 1, 65535);
        s.ProxyUser = ProxyUser.Trim();
        _services.Settings.SetProxyPassword(ProxyPassword);
        foreach (var row in CategoryFolders)
            s.CategoryFolders[row.CategoryName] = row.Folder;

        SystemIntegration.SetStartWithWindows(StartWithWindows);
        _services.Localization.ApplyLanguage(s.Language);
        _services.Localization.ApplyTheme(s.Theme);
        _services.Limiter.SetGlobalLimit(s.GlobalSpeedLimitBps);
        _services.Queue.Pump();
        _services.Scheduler.Evaluate();
        await _services.Settings.SaveAsync();
    }

    private void CleanTemp()
    {
        var removed = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(AppPaths.TempDirectory))
            {
                try { File.Delete(file); removed++; } catch { /* in use */ }
            }
            // Stale .part files whose record no longer exists are NOT touched here:
            // they may belong to paused downloads. Only our temp folder is cleaned.
        }
        catch (Exception ex)
        {
            _services.Log.Error("Temp cleanup failed.", ex);
        }
        MessageBox.Show(OwnerWindow!,
            _services.Localization.Format("Str_TempCleaned", removed),
            "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task ExportSettingsAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON (*.json)|*.json",
            FileName = "phantomdm-settings.json",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        await ApplyAsync();
        await File.WriteAllTextAsync(dialog.FileName, _services.Settings.ExportJson());
    }

    private async Task ImportSettingsAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON (*.json)|*.json|All files (*.*)|*.*" };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        var json = await File.ReadAllTextAsync(dialog.FileName);
        if (_services.Settings.TryImportJson(json))
        {
            var s = _services.Settings.Current;
            _services.Localization.ApplyLanguage(s.Language);
            _services.Localization.ApplyTheme(s.Theme);
            _services.Limiter.SetGlobalLimit(s.GlobalSpeedLimitBps);
            await _services.Settings.SaveAsync();
            MessageBox.Show(OwnerWindow!, _services.Localization.Get("Str_SettingsImported"),
                "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            MessageBox.Show(OwnerWindow!, _services.Localization.Get("Str_ErrorGeneric"),
                "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ResetSettings()
    {
        var answer = MessageBox.Show(OwnerWindow!,
            _services.Localization.Get("Str_ConfirmResetSettings"),
            "PhantomDM", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        _services.Settings.ResetToDefaults();
        var s = _services.Settings.Current;
        _services.Localization.ApplyLanguage(s.Language);
        _services.Localization.ApplyTheme(s.Theme);
        _services.Limiter.SetGlobalLimit(s.GlobalSpeedLimitBps);
        _services.Settings.SaveSoon();
    }
}
