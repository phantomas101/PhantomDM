using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using PhantomDM.App.Models;
using PhantomDM.App.Services;
using PhantomDM.Shared;

namespace PhantomDM.App.ViewModels;

public sealed class MediaGroupRow : ObservableObject
{
    public required string Header { get; init; }
    public ObservableCollection<MediaItem> Items { get; } = new();
}

/// <summary>
/// Holds media reported by the extension (via MediaInboxService) plus manually
/// pasted URLs. Grouped by page; filter video/audio/all. Only confirmed
/// size/quality values are displayed — unknowns stay blank.
/// </summary>
public sealed class MediaInspectorViewModel : ObservableObject
{
    private readonly AppServices _services;
    private int _filterIndex; // 0 all, 1 video, 2 audio
    private string _pasteUrl = string.Empty;
    private MediaItem? _selectedItem;

    public MediaInspectorViewModel(AppServices services)
    {
        _services = services;
        GroupsView = CollectionViewSource.GetDefaultView(Groups);

        DownloadSelectedCommand = new AsyncRelayCommand(DownloadSelectedAsync);
        AddWithOptionsCommand = new RelayCommand(AddWithOptions);
        ClearCommand = new RelayCommand(() => { AllItems.Clear(); RebuildGroups(); });
        AddPastedCommand = new RelayCommand(AddPasted);
    }

    public List<MediaItem> AllItems { get; } = new();
    public ObservableCollection<MediaGroupRow> Groups { get; } = new();
    public ICollectionView GroupsView { get; }

    public Window? OwnerWindow { get; set; }

    public int FilterIndex
    {
        get => _filterIndex;
        set { if (SetProperty(ref _filterIndex, value)) RebuildGroups(); }
    }

    public string PasteUrl
    {
        get => _pasteUrl;
        set => SetProperty(ref _pasteUrl, value);
    }

    public MediaItem? SelectedItem
    {
        get => _selectedItem;
        set => SetProperty(ref _selectedItem, value);
    }

    public bool IsEmpty => AllItems.Count == 0;

    public AsyncRelayCommand DownloadSelectedCommand { get; }
    public RelayCommand AddWithOptionsCommand { get; }
    public RelayCommand ClearCommand { get; }
    public RelayCommand AddPastedCommand { get; }

    public void AddItems(IEnumerable<MediaItem> items)
    {
        foreach (var item in items)
        {
            // De-duplicate by URL+group; newest report wins.
            AllItems.RemoveAll(i => i.Url == item.Url && i.GroupId == item.GroupId);
            AllItems.Insert(0, item);
        }
        RebuildGroups();
    }

    private void RebuildGroups()
    {
        var filtered = AllItems.Where(i => FilterIndex switch
        {
            1 => i.IsVideo,
            2 => i.IsAudio,
            _ => true,
        }).ToList();

        Groups.Clear();
        foreach (var group in filtered.GroupBy(i =>
                     !string.IsNullOrWhiteSpace(i.PageTitle) ? i.PageTitle
                     : !string.IsNullOrWhiteSpace(i.PageUrl) ? i.PageUrl
                     : i.GroupId ?? string.Empty))
        {
            var row = new MediaGroupRow { Header = group.Key };
            foreach (var item in group) row.Items.Add(item);
            Groups.Add(row);
        }
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void AddPasted()
    {
        var url = PasteUrl.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show(OwnerWindow!, _services.Localization.Get("Str_InvalidUrl"),
                "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
        var kind = ext switch
        {
            "mp4" or "mkv" or "webm" or "mov" or "avi" or "m3u8" or "mpd" => "video",
            "mp3" or "m4a" or "aac" or "ogg" or "wav" or "flac" => "audio",
            _ => string.Empty,
        };
        AddItems([new MediaItem { Url = url, Kind = kind, PageTitle = string.Empty }]);
        PasteUrl = string.Empty;
    }

    private async Task DownloadSelectedAsync()
    {
        var item = SelectedItem;
        if (item is null) return;
        var fileName = FileNameSanitizer.Sanitize(item.DisplayName);
        if (!Path.HasExtension(fileName))
        {
            fileName += item.IsAudio ? ".m4a" : ".mp4";
        }
        if (MediaDownloadService.IsManifest(item.Url, item.ContentType))
        {
            var mediaFolder = _services.Queue.CategoryFolder("Videos");
            _services.MediaDownloads.StartManifestDownload(
                item.Url, mediaFolder,
                System.IO.Path.GetFileNameWithoutExtension(fileName),
                new RequestHeaders(item.Referer, item.UserAgent),
                maxHeight: item.Height);
            return;
        }
        var categoryName = item.IsAudio ? "Music" : "Videos";
        var category = _services.Queue.Categories.FirstOrDefault(c => c.Name == categoryName);
        var folder = _services.Queue.CategoryFolder(categoryName);
        Directory.CreateDirectory(folder);
        fileName = DownloadQueueService.UniqueFileName(folder, fileName);

        await _services.Queue.AddAsync(new NewDownloadSpec(
            Url: item.Url,
            FileName: fileName,
            Folder: folder,
            CategoryId: category?.Id,
            Connections: _services.Settings.Current.DefaultConnections,
            StartNow: true,
            SourcePage: string.IsNullOrWhiteSpace(item.PageUrl) ? null : item.PageUrl,
            FileSize: item.Size,
            Headers: new RequestHeaders(item.Referer, item.UserAgent)));
    }

    private void AddWithOptions()
    {
        var item = SelectedItem;
        if (item is null) return;
        _services.Dialogs.ShowAddDownload(OwnerWindow, vm =>
            vm.Prefill(item.Url, item.DisplayName,
                string.IsNullOrWhiteSpace(item.PageUrl) ? null : item.PageUrl,
                new RequestHeaders(item.Referer, item.UserAgent)));
    }
}
