using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PhantomDM.App.Services;
using PhantomDM.Shared;

namespace PhantomDM.App.ViewModels;

public sealed class BulkAddViewModel : ObservableObject
{
    private readonly AppServices _services;
    private string _urlsText = string.Empty;
    private bool _startNow;

    public BulkAddViewModel(AppServices services, string? initialText = null)
    {
        _services = services;
        _urlsText = initialText ?? string.Empty;
    }

    public string UrlsText
    {
        get => _urlsText;
        set => SetProperty(ref _urlsText, value);
    }

    public bool StartNow
    {
        get => _startNow;
        set => SetProperty(ref _startNow, value);
    }

    public async Task<(int Added, int Skipped)> CommitAsync()
    {
        var urls = ImportExportService.ParseUrlLines(UrlsText);
        var totalLines = UrlsText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;
        var added = 0;
        foreach (var url in urls)
        {
            if (_services.Queue.UrlAlreadyExists(url)) continue;
            var fileName = AddDownloadViewModel.GuessFileName(url);
            var categoryName = CategoryClassifier.Classify(fileName);
            var category = _services.Queue.Categories.FirstOrDefault(c => c.Name == categoryName);
            var folder = _services.Queue.CategoryFolder(categoryName);
            Directory.CreateDirectory(folder);
            fileName = DownloadQueueService.UniqueFileName(folder, fileName);
            await _services.Queue.AddAsync(new NewDownloadSpec(
                url, fileName, folder, category?.Id,
                _services.Settings.Current.DefaultConnections,
                StartNow: false));
            added++;
        }
        if (StartNow)
            await _services.Queue.ResumeAllAsync();
        else
            _services.Queue.Pump();
        return (added, Math.Max(0, totalLines - added));
    }
}
