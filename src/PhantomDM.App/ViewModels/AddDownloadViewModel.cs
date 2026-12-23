using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using PhantomDM.App.Services;
using PhantomDM.Application;
using PhantomDM.Domain;
using PhantomDM.DownloadEngine;
using PhantomDM.Shared;

namespace PhantomDM.App.ViewModels;

public sealed class AddDownloadViewModel : ObservableObject
{
    private readonly AppServices _services;
    private CancellationTokenSource? _probeCts;
    private string _url = string.Empty;
    private string _fileName = string.Empty;
    private string _folder = string.Empty;
    private Category? _selectedCategory;
    private int _connections;
    private string _probeInfo = string.Empty;
    private bool _isProbing;
    private long? _probedSize;

    public AddDownloadViewModel(AppServices services)
    {
        _services = services;
        _connections = services.Settings.Current.DefaultConnections;
        _folder = !string.IsNullOrWhiteSpace(services.Settings.Current.LastFolder)
            ? services.Settings.Current.LastFolder
            : services.Settings.Current.DefaultFolder;
        Categories = services.Queue.Categories;
        _selectedCategory = Categories.FirstOrDefault(c => c.Name == "Others") ?? Categories.FirstOrDefault();

        ProbeCommand = new AsyncRelayCommand(ProbeAsync, () => !IsProbing);
        BrowseFolderCommand = new RelayCommand(BrowseFolder);
    }

    public IReadOnlyList<Category> Categories { get; }
    public int[] ConnectionOptions => DownloadEngineOptions.AllowedConnectionCounts;

    /// <summary>Set by the window when the user picks Start Now / Add to Queue.</summary>
    public bool StartNow { get; set; }
    public bool Accepted { get; set; }

    public string? SourcePage { get; set; }
    public RequestHeaders? Headers { get; set; }

    public string Url
    {
        get => _url;
        set
        {
            if (SetProperty(ref _url, value))
            {
                if (string.IsNullOrWhiteSpace(_fileName))
                    FileName = GuessFileName(value);
            }
        }
    }

    public string FileName
    {
        get => _fileName;
        set
        {
            if (SetProperty(ref _fileName, value) && _selectedCategory is not null)
            {
                // Auto-classify until the user overrides the category manually.
                var classified = CategoryClassifier.Classify(value);
                var match = Categories.FirstOrDefault(c => c.Name == classified);
                if (match is not null && !_categoryTouched)
                    SelectedCategory = match;
            }
        }
    }

    private bool _categoryTouched;

    public string Folder
    {
        get => _folder;
        set => SetProperty(ref _folder, value);
    }

    public Category? SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (SetProperty(ref _selectedCategory, value) && value is not null)
            {
                Folder = _services.Queue.CategoryFolder(value.Name);
            }
        }
    }

    public void MarkCategoryTouched() => _categoryTouched = true;

    public int Connections
    {
        get => _connections;
        set => SetProperty(ref _connections, value);
    }

    public string ProbeInfo
    {
        get => _probeInfo;
        private set => SetProperty(ref _probeInfo, value);
    }

    public bool IsProbing
    {
        get => _isProbing;
        private set { if (SetProperty(ref _isProbing, value)) ProbeCommand.RaiseCanExecuteChanged(); }
    }

    public AsyncRelayCommand ProbeCommand { get; }
    public RelayCommand BrowseFolderCommand { get; }

    public void Prefill(string url, string? fileName = null, string? sourcePage = null, RequestHeaders? headers = null)
    {
        SourcePage = sourcePage;
        Headers = headers;
        Url = url;
        if (!string.IsNullOrWhiteSpace(fileName)) FileName = FileNameSanitizer.Sanitize(fileName);
    }

    public bool TryValidate(out string error)
    {
        error = string.Empty;
        if (!Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            error = _services.Localization.Get("Str_InvalidUrl");
            return false;
        }
        if (string.IsNullOrWhiteSpace(FileName))
            FileName = GuessFileName(Url);
        if (string.IsNullOrWhiteSpace(Folder))
            Folder = _services.Settings.Current.DefaultFolder;
        return true;
    }

    public async Task ProbeAsync()
    {
        if (!Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var uri)) return;
        _probeCts?.Cancel();
        _probeCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        IsProbing = true;
        ProbeInfo = _services.Localization.Get("Str_Probing");
        try
        {
            using var client = _services.HttpFactory.Create(null, Headers);
            var engine = new SegmentedDownloadEngine(client, _services.Repository, null, _services.Log);
            var probe = await engine.ProbeAsync(uri, _probeCts.Token);
            _probedSize = probe.FileSize;
            if (!string.IsNullOrWhiteSpace(probe.SuggestedFileName))
                FileName = probe.SuggestedFileName;
            var loc = _services.Localization;
            ProbeInfo = string.Join("  •  ",
                loc.Format("Str_ProbeSize", ByteSizeFormatter.Format(probe.FileSize)),
                loc.Get(probe.SupportsRange ? "Str_ProbeRangeYes" : "Str_ProbeRangeNo"));
        }
        catch (Exception ex)
        {
            ProbeInfo = _services.Localization.Format("Str_ProbeFailed", ex.Message);
        }
        finally
        {
            IsProbing = false;
        }
    }

    /// <summary>
    /// Creates the download, handling duplicate-URL warning and the
    /// filename-conflict dialog. Returns false if the user cancelled.
    /// </summary>
    public async Task<bool> CommitAsync(Window owner)
    {
        var loc = _services.Localization;
        var url = Url.Trim();
        var fileName = FileNameSanitizer.Sanitize(FileName);
        FileName = fileName;

        if (_services.Queue.UrlAlreadyExists(url))
        {
            var answer = MessageBox.Show(owner, loc.Get("Str_DuplicateUrl"), "PhantomDM",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return false;
        }

        var overwrite = false;
        var finalPath = Path.Combine(Folder, fileName);
        if (File.Exists(finalPath) || File.Exists(finalPath + ".part"))
        {
            var existing = _services.Queue.Items.FirstOrDefault(i =>
                string.Equals(i.Record.SavePath, finalPath, StringComparison.OrdinalIgnoreCase)
                && i.Status != DownloadStatus.Completed);
            var choice = _services.Dialogs.ShowConflict(owner, fileName, canResume: existing is not null);
            switch (choice)
            {
                case ConflictChoice.Cancel:
                    return false;
                case ConflictChoice.Rename:
                    fileName = DownloadQueueService.UniqueFileName(Folder, fileName);
                    FileName = fileName;
                    break;
                case ConflictChoice.Replace:
                    overwrite = true;
                    if (existing is not null)
                        await _services.Queue.DeleteAsync(existing, deleteFile: false, deletePartial: true);
                    DownloadQueueService.TryDeleteFile(finalPath + ".part");
                    break;
                case ConflictChoice.ResumeExisting:
                    if (existing is not null)
                    {
                        await _services.Queue.ResumeAsync(existing);
                        return true;
                    }
                    return false;
            }
        }

        _services.Settings.Current.LastFolder = Folder;
        _services.Settings.SaveSoon();

        await _services.Queue.AddAsync(new NewDownloadSpec(
            Url: url,
            FileName: fileName,
            Folder: Folder,
            CategoryId: SelectedCategory?.Id,
            Connections: Connections,
            StartNow: StartNow,
            OverwriteExisting: overwrite,
            SourcePage: SourcePage,
            FileSize: _probedSize,
            Headers: Headers));
        return true;
    }

    private void BrowseFolder()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            InitialDirectory = Directory.Exists(Folder) ? Folder : _services.Settings.Current.DefaultFolder,
        };
        if (dialog.ShowDialog() == true)
            Folder = dialog.FolderName;
    }

    public static string GuessFileName(string url)
    {
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            var name = Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/'));
            var slash = name.LastIndexOf('/');
            if (slash >= 0) name = name[(slash + 1)..];
            if (name.Length > 0) return FileNameSanitizer.Sanitize(name);
        }
        return "download";
    }
}

public enum ConflictChoice
{
    Cancel,
    Rename,
    Replace,
    ResumeExisting,
}
