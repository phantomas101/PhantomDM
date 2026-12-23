using System;
using System.Collections.Generic;
using PhantomDM.Application;
using PhantomDM.Domain;
using PhantomDM.Shared;

namespace PhantomDM.App.ViewModels;

/// <summary>One row in the downloads grid: persisted record + live progress state.</summary>
public sealed class DownloadItemViewModel : ObservableObject
{
    private double _speedBps;
    private TimeSpan? _eta;
    private int _activeConnections;
    private DateTimeOffset _lastUiUpdate = DateTimeOffset.MinValue;
    private long _lastReportedBytes;
    private DateTimeOffset? _runStartedAt;
    private long _runStartBytes;

    public DownloadItemViewModel(DownloadRecord record)
    {
        Record = record;
        _lastReportedBytes = record.DownloadedBytes;
    }

    public DownloadRecord Record { get; }
    public Guid Id => Record.Id;

    /// <summary>Last 60 one-second speed samples for the details graph.</summary>
    public Queue<double> SpeedSamples { get; } = new();
    public double MaxSpeedBps { get; private set; }
    public double AverageSpeedBps { get; private set; }

    public string FileName => Record.FileName;
    public long? FileSize => Record.FileSize;
    public long DownloadedBytes => Record.DownloadedBytes;
    public DownloadStatus Status => Record.Status;
    public int ConnectionCount => Record.ConnectionCount;
    public DateTimeOffset CreatedAt => Record.CreatedAt;
    public DateTimeOffset? CompletedAt => Record.CompletedAt;
    public string SaveLocation => Record.SavePath;
    public string Url => Record.OriginalUrl;
    public string? ErrorMessage => Record.ErrorMessage;

    public string SourceDomain =>
        Uri.TryCreate(Record.FinalUrl ?? Record.OriginalUrl, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    public double Percent => Record.FileSize is > 0
        ? Math.Clamp(Record.DownloadedBytes * 100.0 / Record.FileSize.Value, 0, 100)
        : Record.Status == DownloadStatus.Completed ? 100 : 0;

    public bool IsIndeterminate => Record.FileSize is null or 0
        && Record.Status is DownloadStatus.Downloading or DownloadStatus.Probing;

    public double SpeedBps
    {
        get => _speedBps;
        private set => SetProperty(ref _speedBps, value);
    }

    public TimeSpan? Eta
    {
        get => _eta;
        private set => SetProperty(ref _eta, value);
    }

    public int ActiveConnections
    {
        get => _activeConnections;
        private set => SetProperty(ref _activeConnections, value);
    }

    public TimeSpan Elapsed => _runStartedAt.HasValue
        ? DateTimeOffset.Now - _runStartedAt.Value
        : TimeSpan.Zero;

    public string SizeText => ByteSizeFormatter.Format(Record.FileSize);
    public string DownloadedText => ByteSizeFormatter.Format(Record.DownloadedBytes);
    public string SpeedText => Record.Status == DownloadStatus.Downloading
        ? ByteSizeFormatter.FormatSpeed(_speedBps) : string.Empty;
    public string EtaText => _eta.HasValue && Record.Status == DownloadStatus.Downloading
        ? FormatDuration(_eta.Value) : string.Empty;
    public string PercentText => Record.FileSize is > 0 || Record.Status == DownloadStatus.Completed
        ? $"{Percent:0.0}%" : string.Empty;

    public string CategoryName { get; set; } = string.Empty;

    public void MarkRunStarted()
    {
        _runStartedAt = DateTimeOffset.Now;
        _runStartBytes = Record.DownloadedBytes;
        MaxSpeedBps = 0;
        AverageSpeedBps = 0;
        SpeedSamples.Clear();
    }

    /// <summary>
    /// Applies an engine progress report. Returns bytes gained since the last
    /// report (for session totals). UI notifications are throttled to ~4/sec
    /// unless forced (status change / completion).
    /// </summary>
    public long ApplyProgress(DownloadProgress progress, bool force = false)
    {
        var gained = Math.Max(0, progress.DownloadedBytes - _lastReportedBytes);
        _lastReportedBytes = progress.DownloadedBytes;

        Record.DownloadedBytes = progress.DownloadedBytes;
        if (progress.TotalBytes.HasValue) Record.FileSize = progress.TotalBytes;
        Record.Status = progress.Status;

        var now = DateTimeOffset.Now;
        if (!force && now - _lastUiUpdate < TimeSpan.FromMilliseconds(250))
            return gained;
        _lastUiUpdate = now;

        SpeedBps = progress.BytesPerSecond;
        Eta = progress.EstimatedTimeRemaining;
        ActiveConnections = progress.ActiveConnections;
        if (progress.BytesPerSecond > MaxSpeedBps) MaxSpeedBps = progress.BytesPerSecond;
        if (_runStartedAt.HasValue)
        {
            var seconds = Math.Max(1, (now - _runStartedAt.Value).TotalSeconds);
            AverageSpeedBps = Math.Max(0, Record.DownloadedBytes - _runStartBytes) / seconds;
        }
        RaiseLiveProperties();
        return gained;
    }

    /// <summary>Called once per second by the queue service while downloading.</summary>
    public void SampleSpeed()
    {
        SpeedSamples.Enqueue(_speedBps);
        while (SpeedSamples.Count > 60) SpeedSamples.Dequeue();
        OnPropertyChanged(nameof(Elapsed));
    }

    public void RefreshFromRecord()
    {
        _lastReportedBytes = Record.DownloadedBytes;
        if (Record.Status != DownloadStatus.Downloading)
        {
            SpeedBps = 0;
            Eta = null;
            ActiveConnections = 0;
        }
        RaiseAllPropertiesChanged();
    }

    private void RaiseLiveProperties()
    {
        OnPropertyChanged(nameof(DownloadedBytes));
        OnPropertyChanged(nameof(DownloadedText));
        OnPropertyChanged(nameof(FileSize));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(PercentText));
        OnPropertyChanged(nameof(IsIndeterminate));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(SpeedText));
        OnPropertyChanged(nameof(EtaText));
        OnPropertyChanged(nameof(Elapsed));
    }

    public static string FormatDuration(TimeSpan value)
    {
        if (value.TotalDays >= 1) return $"{(int)value.TotalDays}d {value.Hours:00}:{value.Minutes:00}:{value.Seconds:00}";
        if (value.TotalHours >= 1) return $"{(int)value.TotalHours}:{value.Minutes:00}:{value.Seconds:00}";
        return $"{value.Minutes:00}:{value.Seconds:00}";
    }
}
