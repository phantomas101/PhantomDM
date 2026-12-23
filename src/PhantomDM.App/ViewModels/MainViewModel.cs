using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using PhantomDM.App.Services;
using PhantomDM.Domain;
using PhantomDM.Shared;

namespace PhantomDM.App.ViewModels;

public sealed class SidebarItem : ObservableObject
{
    private int _count;
    public required string Key { get; init; }          // "All", "Status:Downloading", "Category:Videos"
    public required string LabelKey { get; init; }     // localization key or literal category name key
    public string? CategoryName { get; init; }
    public DownloadStatus? Status { get; init; }
    public bool IsHeader { get; init; }

    public int Count
    {
        get => _count;
        set => SetProperty(ref _count, value);
    }
}

public sealed class MainViewModel : ObservableObject
{
    private readonly AppServices _services;
    private string _searchText = string.Empty;
    private SidebarItem? _selectedSidebar;
    private DownloadItemViewModel? _selectedItem;
    private string _statusBarText = string.Empty;

    public MainViewModel(AppServices services)
    {
        _services = services;
        DownloadsView = CollectionViewSource.GetDefaultView(services.Queue.Items);
        DownloadsView.Filter = FilterItem;

        BuildSidebar();
        _selectedSidebar = SidebarItems.FirstOrDefault(i => i.Key == "All");

        services.Queue.ItemsChanged += (_, _) => RefreshCounts();
        services.Queue.TotalsChanged += (_, _) => RefreshStatusBar();
        services.Localization.LanguageChanged += (_, _) =>
        {
            RefreshStatusBar();
            DownloadsView.Refresh();
        };

        AddUrlCommand = new RelayCommand(() => _services.Dialogs.ShowAddDownload(OwnerWindow));
        AddBulkCommand = new RelayCommand(() => _services.Dialogs.ShowBulkAdd(OwnerWindow));
        StartCommand = new AsyncRelayCommand(async () =>
        {
            foreach (var item in SelectedItems()) await _services.Queue.ResumeAsync(item);
        });
        StartNowCommand = new RelayCommand(() =>
        {
            foreach (var item in SelectedItems()) _services.Queue.StartItem(item, force: true);
        });
        PauseCommand = new AsyncRelayCommand(async () =>
        {
            foreach (var item in SelectedItems()) await _services.Queue.PauseAsync(item);
        });
        StopCommand = new AsyncRelayCommand(async () =>
        {
            foreach (var item in SelectedItems()) await _services.Queue.StopAsync(item);
        });
        ResumeCommand = StartCommand;
        RetryCommand = new AsyncRelayCommand(async () =>
        {
            foreach (var item in SelectedItems()) await _services.Queue.RetryAsync(item);
        });
        RestartCommand = new AsyncRelayCommand(RestartSelectedAsync, onError: ShowError);
        DeleteCommand = new AsyncRelayCommand(() => DeleteSelectedAsync(DeleteMode.Both), onError: ShowError);
        DeleteRecordCommand = new AsyncRelayCommand(() => DeleteSelectedAsync(DeleteMode.Record), onError: ShowError);
        DeleteFileCommand = new AsyncRelayCommand(() => DeleteSelectedAsync(DeleteMode.File), onError: ShowError);
        DeleteCompletedCommand = new AsyncRelayCommand(DeleteCompletedAsync, onError: ShowError);
        PauseAllCommand = new AsyncRelayCommand(() => _services.Queue.PauseAllAsync(), onError: ShowError);
        ResumeAllCommand = new AsyncRelayCommand(() => _services.Queue.ResumeAllAsync(), onError: ShowError);
        StopAllCommand = new AsyncRelayCommand(() => _services.Queue.StopAllAsync(), onError: ShowError);
        MoveUpCommand = new AsyncRelayCommand(async () =>
        {
            if (SelectedItem is not null) await _services.Queue.MoveAsync(SelectedItem, -1);
        }, onError: ShowError);
        MoveDownCommand = new AsyncRelayCommand(async () =>
        {
            if (SelectedItem is not null) await _services.Queue.MoveAsync(SelectedItem, 1);
        }, onError: ShowError);
        MoveTopCommand = new AsyncRelayCommand(async () =>
        {
            if (SelectedItem is not null) await _services.Queue.MoveToEdgeAsync(SelectedItem, top: true);
        }, onError: ShowError);
        MoveBottomCommand = new AsyncRelayCommand(async () =>
        {
            if (SelectedItem is not null) await _services.Queue.MoveToEdgeAsync(SelectedItem, top: false);
        }, onError: ShowError);
        OpenFileCommand = new RelayCommand(() =>
        {
            if (SelectedItem is not null) OpenFile(SelectedItem);
        });
        OpenFolderCommand = new RelayCommand(() =>
        {
            if (SelectedItem is not null) SystemIntegration.OpenFolder(SelectedItem.Record.SavePath);
        });
        CopyUrlCommand = new RelayCommand(() =>
        {
            if (SelectedItem is not null)
            {
                try { Clipboard.SetText(SelectedItem.Url); } catch { /* clipboard busy */ }
            }
        });
        DetailsCommand = new RelayCommand(() =>
        {
            if (SelectedItem is not null) _services.Dialogs.ShowDetails(OwnerWindow, SelectedItem);
        });
        ChangeSaveLocationCommand = new AsyncRelayCommand(ChangeSaveLocationAsync, onError: ShowError);
        SetItemSpeedLimitCommand = new RelayCommand(() =>
        {
            if (SelectedItem is not null)
                _services.Dialogs.ShowItemSpeedLimit(OwnerWindow, SelectedItem);
        });
        GlobalSpeedLimitCommand = new RelayCommand(
            () => _services.Dialogs.ShowGlobalSpeedLimit(OwnerWindow));
        SetGlobalLimitCommand = new RelayCommand(param =>
        {
            var value = param as long?;
            _services.Settings.Current.GlobalSpeedLimitBps = value;
            _services.Limiter.SetGlobalLimit(value);
            _services.Settings.SaveSoon();
            RefreshStatusBar();
        });
        SchedulerCommand = new RelayCommand(() => _services.Dialogs.ShowScheduler(OwnerWindow));
        OptionsCommand = new RelayCommand(() => _services.Dialogs.ShowSettings(OwnerWindow));
        MediaInspectorCommand = new RelayCommand(() => _services.Dialogs.ShowMediaInspector(OwnerWindow));
        HashCommand = new RelayCommand(() => _services.Dialogs.ShowHash(OwnerWindow, SelectedItem));
        AboutCommand = new RelayCommand(() => _services.Dialogs.ShowAbout(OwnerWindow));
        CheckForUpdatesCommand = new AsyncRelayCommand(() => _services.Updates.CheckAsync(OwnerWindow), onError: ShowError);
        OpenLogFolderCommand = new RelayCommand(() => SystemIntegration.OpenFolder(AppPaths.LogsDirectory));
        ImportTxtCommand = new AsyncRelayCommand(ImportTxtAsync, onError: ShowError);
        ImportJsonCommand = new AsyncRelayCommand(ImportJsonAsync, onError: ShowError);
        ExportJsonCommand = new AsyncRelayCommand(ExportJsonAsync, onError: ShowError);
        ExportCsvCommand = new AsyncRelayCommand(ExportCsvAsync, onError: ShowError);
        ExitCommand = new RelayCommand(() => ExitRequested?.Invoke(this, EventArgs.Empty));
    }

    public Window? OwnerWindow { get; set; }
    public event EventHandler? ExitRequested;

    /// <summary>Multi-selection from the grid, kept in sync by the window code-behind.</summary>
    public List<DownloadItemViewModel> SelectedItemsList { get; } = new();

    private List<DownloadItemViewModel> SelectedItems() =>
        SelectedItemsList.Count > 0
            ? SelectedItemsList.ToList()
            : SelectedItem is not null ? [SelectedItem] : [];

    public ICollectionView DownloadsView { get; }
    public ObservableCollection<SidebarItem> SidebarItems { get; } = new();

    public DownloadItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set => SetProperty(ref _selectedItem, value);
    }

    public SidebarItem? SelectedSidebar
    {
        get => _selectedSidebar;
        set
        {
            if (value is null || value.IsHeader) return;
            if (SetProperty(ref _selectedSidebar, value))
                DownloadsView.Refresh();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                DownloadsView.Refresh();
        }
    }

    public string StatusBarText
    {
        get => _statusBarText;
        private set => SetProperty(ref _statusBarText, value);
    }

    public RelayCommand AddUrlCommand { get; }
    public RelayCommand AddBulkCommand { get; }
    public AsyncRelayCommand StartCommand { get; }
    public RelayCommand StartNowCommand { get; }
    public AsyncRelayCommand PauseCommand { get; }
    public AsyncRelayCommand StopCommand { get; }
    public AsyncRelayCommand ResumeCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }
    public AsyncRelayCommand RestartCommand { get; }
    public AsyncRelayCommand DeleteCommand { get; }
    public AsyncRelayCommand DeleteRecordCommand { get; }
    public AsyncRelayCommand DeleteFileCommand { get; }
    public AsyncRelayCommand DeleteCompletedCommand { get; }
    public AsyncRelayCommand PauseAllCommand { get; }
    public AsyncRelayCommand ResumeAllCommand { get; }
    public AsyncRelayCommand StopAllCommand { get; }
    public AsyncRelayCommand MoveUpCommand { get; }
    public AsyncRelayCommand MoveDownCommand { get; }
    public AsyncRelayCommand MoveTopCommand { get; }
    public AsyncRelayCommand MoveBottomCommand { get; }
    public RelayCommand OpenFileCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand CopyUrlCommand { get; }
    public RelayCommand DetailsCommand { get; }
    public AsyncRelayCommand ChangeSaveLocationCommand { get; }
    public RelayCommand SetItemSpeedLimitCommand { get; }
    public RelayCommand GlobalSpeedLimitCommand { get; }
    public RelayCommand SetGlobalLimitCommand { get; }
    public RelayCommand SchedulerCommand { get; }
    public RelayCommand OptionsCommand { get; }
    public RelayCommand MediaInspectorCommand { get; }
    public RelayCommand HashCommand { get; }
    public RelayCommand AboutCommand { get; }
    public AsyncRelayCommand CheckForUpdatesCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }
    public AsyncRelayCommand ImportTxtCommand { get; }
    public AsyncRelayCommand ImportJsonCommand { get; }
    public AsyncRelayCommand ExportJsonCommand { get; }
    public AsyncRelayCommand ExportCsvCommand { get; }
    public RelayCommand ExitCommand { get; }

    // ------------------------------------------------------------------ Sidebar / filter

    private void BuildSidebar()
    {
        SidebarItems.Clear();
        SidebarItems.Add(new SidebarItem { Key = "All", LabelKey = "Str_AllDownloads" });
        foreach (var status in new[]
                 {
                     DownloadStatus.Downloading, DownloadStatus.Queued, DownloadStatus.Paused,
                     DownloadStatus.Completed, DownloadStatus.Failed,
                 })
        {
            SidebarItems.Add(new SidebarItem
            {
                Key = $"Status:{status}",
                LabelKey = $"Str_Status{status}",
                Status = status,
            });
        }
        SidebarItems.Add(new SidebarItem { Key = "Header", LabelKey = "Str_Categories", IsHeader = true });
        foreach (var category in _services.Queue.Categories)
        {
            SidebarItems.Add(new SidebarItem
            {
                Key = $"Category:{category.Name}",
                LabelKey = $"Str_Cat{category.Name}",
                CategoryName = category.Name,
            });
        }
        RefreshCounts();
    }

    public void RebuildSidebar() => BuildSidebar();

    private void RefreshCounts()
    {
        var items = _services.Queue.Items;
        foreach (var entry in SidebarItems)
        {
            entry.Count = entry.Key switch
            {
                "All" => items.Count,
                _ when entry.Status.HasValue => items.Count(i => i.Status == entry.Status.Value),
                _ when entry.CategoryName is not null => items.Count(i => i.CategoryName == entry.CategoryName),
                _ => 0,
            };
        }
        DownloadsView.Refresh();
        RefreshStatusBar();
    }

    private bool FilterItem(object obj)
    {
        if (obj is not DownloadItemViewModel item) return false;
        var sidebar = _selectedSidebar;
        if (sidebar is not null)
        {
            if (sidebar.Status.HasValue && item.Status != sidebar.Status.Value) return false;
            if (sidebar.CategoryName is not null && item.CategoryName != sidebar.CategoryName) return false;
        }
        if (!string.IsNullOrWhiteSpace(_searchText))
        {
            var q = _searchText.Trim();
            var loc = _services.Localization;
            var statusText = loc.Get($"Str_Status{item.Status}");
            if (!item.FileName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !item.SourceDomain.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !item.CategoryName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !statusText.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !item.Url.Contains(q, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    private void RefreshStatusBar()
    {
        var loc = _services.Localization;
        var queue = _services.Queue;
        var limit = _services.Settings.Current.GlobalSpeedLimitBps;
        StatusBarText =
            $"{loc.Get("Str_TotalSpeed")}: {ByteSizeFormatter.FormatSpeed(queue.TotalSpeedBps)}" +
            $"   |   {loc.Get("Str_Active")}: {queue.ActiveCount}" +
            $"   |   {loc.Get("Str_Queued")}: {queue.QueuedCount}" +
            $"   |   {loc.Get("Str_Session")}: {ByteSizeFormatter.Format(queue.SessionBytes)}" +
            $"   |   {loc.Get("Str_SpeedLimiter")}: {(limit.HasValue ? ByteSizeFormatter.FormatSpeed(limit.Value) : loc.Get("Str_Unlimited"))}";

        _services.Tray.UpdateTooltip(
            $"PhantomDM — {ByteSizeFormatter.FormatSpeed(queue.TotalSpeedBps)} • " +
            $"{loc.Get("Str_Active")} {queue.ActiveCount} • {loc.Get("Str_Queued")} {queue.QueuedCount}");
    }

    // ------------------------------------------------------------------ Actions

    private enum DeleteMode { Record, File, Both }

    private async Task DeleteSelectedAsync(DeleteMode mode)
    {
        var loc = _services.Localization;
        foreach (var item in SelectedItems())
        {
            var (key, deleteFile, deletePartial, removeRecord) = mode switch
            {
                DeleteMode.Record => ("Str_ConfirmDeleteRecord", false, false, true),
                DeleteMode.File => ("Str_ConfirmDeleteFile", true, true, false),
                _ => ("Str_ConfirmDeleteBoth", true, true, true),
            };
            var answer = MessageBox.Show(OwnerWindow!, loc.Format(key, item.FileName), "PhantomDM",
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) continue;

            if (removeRecord)
            {
                await _services.Queue.DeleteAsync(item, deleteFile, deletePartial);
            }
            else
            {
                if (item.Status == DownloadStatus.Downloading)
                    await _services.Queue.PauseAsync(item);
                DownloadQueueService.TryDeleteFile(item.Record.SavePath);
                DownloadQueueService.TryDeleteFile(item.Record.TemporaryPath);
            }
        }
    }

    private async Task DeleteCompletedAsync()
    {
        var loc = _services.Localization;
        var answer = MessageBox.Show(OwnerWindow!, loc.Get("Str_ConfirmDeleteCompleted"), "PhantomDM",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes)
            await _services.Queue.DeleteCompletedAsync(deleteFiles: false);
    }

    private async Task RestartSelectedAsync()
    {
        var loc = _services.Localization;
        foreach (var item in SelectedItems())
        {
            var answer = MessageBox.Show(OwnerWindow!, loc.Format("Str_ConfirmRestart", item.FileName),
                "PhantomDM", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer == MessageBoxResult.Yes)
                await _services.Queue.RestartAsync(item);
        }
    }

    private async Task ChangeSaveLocationAsync()
    {
        var item = SelectedItem;
        if (item is null) return;
        var loc = _services.Localization;
        if (item.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
        {
            MessageBox.Show(OwnerWindow!, loc.Get("Str_PauseBeforeMove"), "PhantomDM",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            InitialDirectory = Path.GetDirectoryName(item.Record.SavePath) ?? string.Empty,
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        var destination = Path.Combine(dialog.FolderName, item.FileName);
        if (File.Exists(destination) || File.Exists(destination + ".part"))
        {
            MessageBox.Show(OwnerWindow!, loc.Get("Str_DestinationExists"), "PhantomDM",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        await _services.Queue.ChangeSaveLocationAsync(item, dialog.FolderName);
    }

    public async Task ChangeCategoryAsync(DownloadItemViewModel item, Category category) =>
        await _services.Queue.SetCategoryAsync(item, category);

    private void OpenFile(DownloadItemViewModel item)
    {
        if (File.Exists(item.Record.SavePath))
            SystemIntegration.OpenFile(item.Record.SavePath);
        else
            MessageBox.Show(OwnerWindow!, _services.Localization.Get("Str_FileNotFound"), "PhantomDM",
                MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ------------------------------------------------------------------ Import / export

    private async Task ImportTxtAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*" };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        var urls = await ImportExportService.ReadTxtUrlsAsync(dialog.FileName);
        _services.Dialogs.ShowBulkAdd(OwnerWindow, string.Join(Environment.NewLine, urls));
    }

    private async Task ImportJsonAsync()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "JSON (*.json)|*.json|All files (*.*)|*.*" };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        var entries = await ImportExportService.ImportJsonAsync(dialog.FileName);
        var added = 0;
        foreach (var entry in entries)
        {
            if (!Uri.TryCreate(entry.Url, UriKind.Absolute, out _)) continue;
            if (_services.Queue.UrlAlreadyExists(entry.Url)) continue;
            var category = _services.Queue.Categories.FirstOrDefault(c => c.Name == entry.Category);
            var folder = !string.IsNullOrWhiteSpace(entry.Folder)
                ? entry.Folder
                : _services.Settings.Current.DefaultFolder;
            var fileName = string.IsNullOrWhiteSpace(entry.FileName)
                ? AddDownloadViewModel.GuessFileName(entry.Url)
                : FileNameSanitizer.Sanitize(entry.FileName);
            fileName = DownloadQueueService.UniqueFileName(folder, fileName);
            await _services.Queue.AddAsync(new NewDownloadSpec(
                entry.Url, fileName, folder, category?.Id,
                entry.Connections is 1 or 2 or 4 or 8 or 16 or 32 or 64 ? entry.Connections : 8,
                StartNow: false, FileSize: entry.FileSize));
            added++;
        }
        MessageBox.Show(OwnerWindow!, _services.Localization.Format("Str_ImportDone", added),
            "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task ExportJsonAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON (*.json)|*.json",
            FileName = "phantomdm-downloads.json",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        await ImportExportService.ExportJsonAsync(dialog.FileName, _services.Queue.Items);
        MessageBox.Show(OwnerWindow!, _services.Localization.Get("Str_ExportDone"), "PhantomDM",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task ExportCsvAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV (*.csv)|*.csv",
            FileName = "phantomdm-history.csv",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        await ImportExportService.ExportCsvAsync(dialog.FileName, _services.Queue.Items);
        MessageBox.Show(OwnerWindow!, _services.Localization.Get("Str_ExportDone"), "PhantomDM",
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void ShowError(Exception ex)
    {
        _services.Log.Error("UI action failed.", ex);
        MessageBox.Show(OwnerWindow!, _services.Localization.Get("Str_ErrorGeneric"), "PhantomDM",
            MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
