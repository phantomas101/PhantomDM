using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using PhantomDM.App.ViewModels;
using PhantomDM.Application;
using PhantomDM.Domain;
using PhantomDM.DownloadEngine;
using PhantomDM.Shared;

namespace PhantomDM.App.Services;

public sealed record NewDownloadSpec(
    string Url,
    string FileName,
    string Folder,
    long? CategoryId,
    int Connections,
    bool StartNow,
    bool OverwriteExisting = false,
    string? SourcePage = null,
    string? ExpectedSha256 = null,
    long? FileSize = null,
    RequestHeaders? Headers = null);

/// <summary>
/// Queue orchestration: owns the item list, runs up to MaxSimultaneous
/// downloads through per-download SegmentedDownloadEngine instances (each with
/// its own throttled HttpClient), pause = cancel token (engine persists state
/// first), auto-starts the next queued item, tracks session bytes/totals.
/// All collection/VM mutation happens on the UI dispatcher.
/// </summary>
public sealed class DownloadQueueService
{
    private readonly IDownloadRepository _repository;
    private readonly SettingsService _settings;
    private readonly HttpClientFactoryService _httpFactory;
    private readonly FileLogger _log;
    private readonly Dispatcher _dispatcher;

    private readonly Dictionary<Guid, CancellationTokenSource> _running = new();
    private readonly Dictionary<Guid, TokenBucket> _buckets = new();
    private readonly Dictionary<Guid, RequestHeaders> _headers = new();
    private readonly HashSet<Guid> _stopRequested = new();
    private readonly DispatcherTimer _sampleTimer;
    private bool _queuePausedByScheduler;

    public DownloadQueueService(
        IDownloadRepository repository,
        SettingsService settings,
        HttpClientFactoryService httpFactory,
        FileLogger log)
    {
        _repository = repository;
        _settings = settings;
        _httpFactory = httpFactory;
        _log = log;
        _dispatcher = System.Windows.Application.Current.Dispatcher;

        _sampleTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            (_, _) => OnSampleTick(), _dispatcher);
        _sampleTimer.Start();
    }

    public ObservableCollection<DownloadItemViewModel> Items { get; } = new();
    public IReadOnlyList<Category> Categories { get; private set; } = Array.Empty<Category>();

    public long SessionBytes { get; private set; }
    public int ActiveCount => _running.Count;
    public int QueuedCount => Items.Count(i => i.Status == DownloadStatus.Queued);
    public double TotalSpeedBps => Items.Where(i => i.Status == DownloadStatus.Downloading).Sum(i => i.SpeedBps);

    /// <summary>Scheduler override for max simultaneous; null = use settings.</summary>
    public int? MaxSimultaneousOverride { get; set; }
    public int EffectiveMaxSimultaneous =>
        Math.Max(1, MaxSimultaneousOverride ?? _settings.Current.MaxSimultaneous);

    public event EventHandler<DownloadItemViewModel>? ItemCompleted;
    public event EventHandler<DownloadItemViewModel>? ItemFailed;
    public event EventHandler? TotalsChanged;
    public event EventHandler? ItemsChanged;

    // ------------------------------------------------------------------ Load

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _repository.InitializeAsync(cancellationToken).ConfigureAwait(true);
        Categories = await _repository.GetCategoriesAsync(cancellationToken).ConfigureAwait(true);
        var records = await _repository.GetAllDownloadsAsync(cancellationToken).ConfigureAwait(true);

        Items.Clear();
        foreach (var record in records.OrderBy(r => r.Priority).ThenBy(r => r.CreatedAt))
        {
            // A download left "Downloading" by a previous process was interrupted.
            if (record.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
            {
                record.Status = DownloadStatus.Paused;
                await _repository.UpdateDownloadAsync(record, cancellationToken).ConfigureAwait(true);
            }
            Items.Add(CreateItem(record));
        }
        RaiseTotals();
    }

    public async Task RefreshCategoriesAsync()
    {
        Categories = await _repository.GetCategoriesAsync().ConfigureAwait(true);
    }

    private DownloadItemViewModel CreateItem(DownloadRecord record)
    {
        var item = new DownloadItemViewModel(record)
        {
            CategoryName = Categories.FirstOrDefault(c => c.Id == record.CategoryId)?.Name ?? string.Empty,
        };
        return item;
    }

    public DownloadItemViewModel? Find(Guid id) => Items.FirstOrDefault(i => i.Id == id);

    public string CategoryFolder(string categoryName)
    {
        if (_settings.Current.CategoryFolders.TryGetValue(categoryName, out var folder)
            && !string.IsNullOrWhiteSpace(folder))
            return folder;
        var category = Categories.FirstOrDefault(c => c.Name == categoryName);
        if (!string.IsNullOrWhiteSpace(category?.FolderPath)) return category!.FolderPath!;
        return Path.Combine(_settings.Current.DefaultFolder, categoryName);
    }

    // ------------------------------------------------------------------- Add

    public async Task<DownloadItemViewModel> AddAsync(NewDownloadSpec spec)
    {
        var fileName = FileNameSanitizer.Sanitize(spec.FileName);
        Directory.CreateDirectory(spec.Folder);
        var savePath = Path.Combine(spec.Folder, fileName);
        var priority = Items.Count == 0 ? 0 : Items.Max(i => i.Record.Priority) + 1;

        var record = new DownloadRecord
        {
            FileName = fileName,
            OriginalUrl = spec.Url,
            SourcePage = spec.SourcePage,
            FileSize = spec.FileSize,
            SavePath = savePath,
            TemporaryPath = savePath + ".part",
            Status = DownloadStatus.Queued,
            CategoryId = spec.CategoryId,
            ConnectionCount = spec.Connections,
            Priority = priority,
            ExpectedSha256 = string.IsNullOrWhiteSpace(spec.ExpectedSha256)
                ? null : spec.ExpectedSha256.Trim().ToLowerInvariant(),
            OverwriteExisting = spec.OverwriteExisting,
        };

        // Segments are planned by the engine on first ResumeAsync (empty list).
        await _repository.AddDownloadAsync(record, Array.Empty<DownloadSegment>()).ConfigureAwait(true);

        var item = CreateItem(record);
        Items.Add(item);
        if (spec.Headers is not null) _headers[record.Id] = spec.Headers;
        ItemsChanged?.Invoke(this, EventArgs.Empty);
        RaiseTotals();

        if (spec.StartNow)
            StartItem(item, force: true);
        else
            Pump();
        return item;
    }

    public bool UrlAlreadyExists(string url) =>
        Items.Any(i => string.Equals(i.Url, url, StringComparison.OrdinalIgnoreCase)
            && i.Status != DownloadStatus.Canceled);

    // ------------------------------------------------------------- Run / pump

    public void Pump()
    {
        if (_queuePausedByScheduler) return;
        foreach (var item in Items
                     .Where(i => i.Status == DownloadStatus.Queued)
                     .OrderBy(i => i.Record.Priority)
                     .ThenBy(i => i.Record.CreatedAt)
                     .ToList())
        {
            if (_running.Count >= EffectiveMaxSimultaneous) break;
            StartItem(item, force: false);
        }
        RaiseTotals();
    }

    /// <summary>Start (or resume) one item now; force ignores the simultaneous limit.</summary>
    public void StartItem(DownloadItemViewModel item, bool force)
    {
        if (_running.ContainsKey(item.Id)) return;
        if (item.Status == DownloadStatus.Completed) return;
        if (!force && _running.Count >= EffectiveMaxSimultaneous)
        {
            _ = SetStatusAsync(item, DownloadStatus.Queued);
            return;
        }
        _ = RunItemAsync(item);
    }

    private async Task RunItemAsync(DownloadItemViewModel item)
    {
        var cts = new CancellationTokenSource();
        _running[item.Id] = cts;
        _stopRequested.Remove(item.Id);
        item.MarkRunStarted();
        item.Record.Status = DownloadStatus.Probing;
        item.RefreshFromRecord();
        RaiseTotals();

        var bucket = GetOrCreateBucket(item);
        _headers.TryGetValue(item.Id, out var headers);
        using var httpClient = _httpFactory.Create(bucket, headers);
        var engine = new SegmentedDownloadEngine(
            httpClient, _repository,
            new DownloadEngineOptions { DefaultConnectionCount = item.Record.ConnectionCount },
            _log);

        // Progress<T> created on the UI thread marshals callbacks to the dispatcher.
        var progress = new Progress<DownloadProgress>(p =>
        {
            SessionBytes += item.ApplyProgress(p);
            RaiseTotals();
        });

        try
        {
            var result = await engine.ResumeAsync(item.Id, progress, cts.Token).ConfigureAwait(true);
            CopyRecord(result, item.Record);
            item.ApplyProgress(new DownloadProgress(
                item.Id, item.Record.DownloadedBytes, item.Record.FileSize, 0, null, 0,
                item.Record.Status), force: true);
            item.RefreshFromRecord();
            if (item.Record.Status == DownloadStatus.Completed)
                ItemCompleted?.Invoke(this, item);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Engine persisted Paused state before throwing.
            var fresh = await _repository.GetDownloadAsync(item.Id).ConfigureAwait(true);
            if (fresh is not null) CopyRecord(fresh, item.Record);
            if (_stopRequested.Contains(item.Id))
            {
                item.Record.Status = DownloadStatus.Canceled;
                await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true);
            }
            item.RefreshFromRecord();
        }
        catch (Exception ex)
        {
            _log.Error($"Download {item.Id} failed.", ex);
            var fresh = await _repository.GetDownloadAsync(item.Id).ConfigureAwait(true);
            if (fresh is not null) CopyRecord(fresh, item.Record);
            item.Record.Status = DownloadStatus.Failed;
            item.Record.ErrorMessage = ex.Message;
            try { await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true); }
            catch (Exception saveEx) { _log.Error("Could not persist failure state.", saveEx); }
            item.RefreshFromRecord();
            ItemFailed?.Invoke(this, item);
        }
        finally
        {
            _running.Remove(item.Id);
            _stopRequested.Remove(item.Id);
            cts.Dispose();
            ItemsChanged?.Invoke(this, EventArgs.Empty);
            RaiseTotals();
            Pump();
        }
    }

    private static void CopyRecord(DownloadRecord from, DownloadRecord to)
    {
        to.FileName = from.FileName;
        to.FinalUrl = from.FinalUrl;
        to.FileSize = from.FileSize;
        to.DownloadedBytes = from.DownloadedBytes;
        to.SavePath = from.SavePath;
        to.TemporaryPath = from.TemporaryPath;
        to.Status = from.Status;
        to.CategoryId = from.CategoryId;
        to.ConnectionCount = from.ConnectionCount;
        to.StartedAt = from.StartedAt;
        to.CompletedAt = from.CompletedAt;
        to.ETag = from.ETag;
        to.LastModified = from.LastModified;
        to.SupportsResume = from.SupportsResume;
        to.ErrorMessage = from.ErrorMessage;
        to.RetryCount = from.RetryCount;
    }

    private TokenBucket GetOrCreateBucket(DownloadItemViewModel item)
    {
        if (!_buckets.TryGetValue(item.Id, out var bucket))
        {
            bucket = new TokenBucket(item.Record.SpeedLimitBytesPerSecond ?? 0);
            _buckets[item.Id] = bucket;
        }
        return bucket;
    }

    // ------------------------------------------------------------ Item actions

    public async Task PauseAsync(DownloadItemViewModel item)
    {
        if (_running.TryGetValue(item.Id, out var cts))
        {
            cts.Cancel(); // engine persists Paused state, RunItemAsync refreshes UI
        }
        else if (item.Status is DownloadStatus.Queued or DownloadStatus.Probing)
        {
            await SetStatusAsync(item, DownloadStatus.Paused).ConfigureAwait(true);
        }
    }

    public async Task ResumeAsync(DownloadItemViewModel item)
    {
        if (_running.ContainsKey(item.Id) || item.Status == DownloadStatus.Completed) return;
        item.Record.ErrorMessage = null;
        await SetStatusAsync(item, DownloadStatus.Queued).ConfigureAwait(true);
        Pump();
    }

    public async Task StopAsync(DownloadItemViewModel item)
    {
        if (_running.TryGetValue(item.Id, out var cts))
        {
            _stopRequested.Add(item.Id);
            cts.Cancel();
        }
        else
        {
            await SetStatusAsync(item, DownloadStatus.Canceled).ConfigureAwait(true);
        }
    }

    public async Task RetryAsync(DownloadItemViewModel item)
    {
        item.Record.ErrorMessage = null;
        item.Record.RetryCount++;
        await SetStatusAsync(item, DownloadStatus.Queued).ConfigureAwait(true);
        Pump();
    }

    /// <summary>Restart from zero: deletes the .part file and all segment state.</summary>
    public async Task RestartAsync(DownloadItemViewModel item)
    {
        if (_running.ContainsKey(item.Id))
        {
            await StopAsync(item).ConfigureAwait(true);
            await WaitUntilStoppedAsync(item.Id).ConfigureAwait(true);
        }
        TryDeleteFile(item.Record.TemporaryPath);
        item.Record.DownloadedBytes = 0;
        item.Record.CompletedAt = null;
        item.Record.ErrorMessage = null;
        item.Record.ETag = null;
        item.Record.LastModified = null;
        item.Record.Status = DownloadStatus.Queued;
        await _repository.SaveStateAsync(item.Record, Array.Empty<DownloadSegment>()).ConfigureAwait(true);
        item.RefreshFromRecord();
        Pump();
    }

    public async Task DeleteAsync(DownloadItemViewModel item, bool deleteFile, bool deletePartial)
    {
        if (_running.ContainsKey(item.Id))
        {
            await StopAsync(item).ConfigureAwait(true);
            await WaitUntilStoppedAsync(item.Id).ConfigureAwait(true);
        }
        if (deleteFile) TryDeleteFile(item.Record.SavePath);
        if (deletePartial) TryDeleteFile(item.Record.TemporaryPath);
        await _repository.DeleteDownloadAsync(item.Id).ConfigureAwait(true);
        Items.Remove(item);
        _buckets.Remove(item.Id);
        _headers.Remove(item.Id);
        ItemsChanged?.Invoke(this, EventArgs.Empty);
        RaiseTotals();
        Pump();
    }

    public async Task SetCategoryAsync(DownloadItemViewModel item, Category category)
    {
        item.Record.CategoryId = category.Id;
        item.CategoryName = category.Name;
        await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true);
        item.RefreshFromRecord();
        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves save location; moves the .part/final file too when present. Caller confirms conflicts.</summary>
    public async Task ChangeSaveLocationAsync(DownloadItemViewModel item, string newFolder)
    {
        if (_running.ContainsKey(item.Id))
            throw new InvalidOperationException("Pause the download before changing its save location.");
        Directory.CreateDirectory(newFolder);
        var newSave = Path.Combine(newFolder, item.Record.FileName);
        var newTemp = newSave + ".part";
        if (File.Exists(item.Record.TemporaryPath))
            File.Move(item.Record.TemporaryPath, newTemp, overwrite: false);
        if (File.Exists(item.Record.SavePath)
            && !string.Equals(item.Record.SavePath, newSave, StringComparison.OrdinalIgnoreCase))
            File.Move(item.Record.SavePath, newSave, overwrite: false);
        item.Record.SavePath = newSave;
        item.Record.TemporaryPath = newTemp;
        await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true);
        item.RefreshFromRecord();
    }

    public async Task SetPerDownloadLimitAsync(DownloadItemViewModel item, long? bytesPerSecond)
    {
        item.Record.SpeedLimitBytesPerSecond = bytesPerSecond;
        GetOrCreateBucket(item).RateBytesPerSecond = bytesPerSecond ?? 0;
        await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true);
    }

    public async Task SetConnectionsAsync(DownloadItemViewModel item, int connections)
    {
        item.Record.ConnectionCount = connections;
        await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true);
        item.RefreshFromRecord();
    }

    // ------------------------------------------------------------- Bulk actions

    public async Task PauseAllAsync()
    {
        foreach (var item in Items.Where(i => i.Status is DownloadStatus.Downloading
                     or DownloadStatus.Probing or DownloadStatus.Queued).ToList())
            await PauseAsync(item).ConfigureAwait(true);
    }

    public async Task ResumeAllAsync()
    {
        foreach (var item in Items.Where(i => i.Status is DownloadStatus.Paused
                     or DownloadStatus.Failed).ToList())
        {
            item.Record.ErrorMessage = null;
            await SetStatusAsync(item, DownloadStatus.Queued).ConfigureAwait(true);
        }
        Pump();
    }

    public async Task StopAllAsync()
    {
        foreach (var item in Items.Where(i => i.Status is DownloadStatus.Downloading
                     or DownloadStatus.Probing or DownloadStatus.Queued).ToList())
            await StopAsync(item).ConfigureAwait(true);
    }

    public async Task DeleteCompletedAsync(bool deleteFiles)
    {
        foreach (var item in Items.Where(i => i.Status == DownloadStatus.Completed).ToList())
            await DeleteAsync(item, deleteFiles, deletePartial: true).ConfigureAwait(true);
    }

    // ---------------------------------------------------------------- Priority

    public async Task MoveAsync(DownloadItemViewModel item, int direction)
    {
        var ordered = Items.OrderBy(i => i.Record.Priority).ThenBy(i => i.Record.CreatedAt).ToList();
        var index = ordered.IndexOf(item);
        var swapIndex = index + direction;
        if (index < 0 || swapIndex < 0 || swapIndex >= ordered.Count) return;
        var other = ordered[swapIndex];
        (item.Record.Priority, other.Record.Priority) = (other.Record.Priority, item.Record.Priority);
        if (item.Record.Priority == other.Record.Priority) item.Record.Priority += direction;
        await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true);
        await _repository.UpdateDownloadAsync(other.Record).ConfigureAwait(true);
        ReorderCollection();
    }

    public async Task MoveToEdgeAsync(DownloadItemViewModel item, bool top)
    {
        item.Record.Priority = top
            ? Items.Min(i => i.Record.Priority) - 1
            : Items.Max(i => i.Record.Priority) + 1;
        await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true);
        ReorderCollection();
        Pump();
    }

    private void ReorderCollection()
    {
        var ordered = Items.OrderBy(i => i.Record.Priority).ThenBy(i => i.Record.CreatedAt).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var current = Items.IndexOf(ordered[i]);
            if (current != i) Items.Move(current, i);
        }
        ItemsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------------------------------------------------------------- Scheduler hooks

    public void SetSchedulerPaused(bool paused)
    {
        _queuePausedByScheduler = paused;
        if (!paused) Pump();
    }

    public bool IsQueueDrained => _running.Count == 0
        && Items.All(i => i.Status != DownloadStatus.Queued);

    // ------------------------------------------------------------------ Helpers

    private async Task SetStatusAsync(DownloadItemViewModel item, DownloadStatus status)
    {
        item.Record.Status = status;
        await _repository.UpdateDownloadAsync(item.Record).ConfigureAwait(true);
        item.RefreshFromRecord();
        ItemsChanged?.Invoke(this, EventArgs.Empty);
        RaiseTotals();
    }

    private async Task WaitUntilStoppedAsync(Guid id)
    {
        for (var i = 0; i < 100 && _running.ContainsKey(id); i++)
            await Task.Delay(100).ConfigureAwait(true);
    }

    private void OnSampleTick()
    {
        var any = false;
        foreach (var item in Items.Where(i => i.Status == DownloadStatus.Downloading))
        {
            item.SampleSpeed();
            any = true;
        }
        if (any) RaiseTotals();
    }

    private void RaiseTotals() => TotalsChanged?.Invoke(this, EventArgs.Empty);

    public static void TryDeleteFile(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Best effort; the record delete still proceeds.
        }
    }

    /// <summary>Unique "name (1).ext" variant that does not exist in the folder.</summary>
    public static string UniqueFileName(string folder, string fileName)
    {
        if (!File.Exists(Path.Combine(folder, fileName))
            && !File.Exists(Path.Combine(folder, fileName + ".part")))
            return fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var n = 1; ; n++)
        {
            var candidate = $"{stem} ({n}){ext}";
            if (!File.Exists(Path.Combine(folder, candidate))
                && !File.Exists(Path.Combine(folder, candidate + ".part")))
                return candidate;
        }
    }
}
