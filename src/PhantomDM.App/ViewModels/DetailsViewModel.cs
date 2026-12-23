using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using PhantomDM.App.Services;
using PhantomDM.Domain;
using PhantomDM.Shared;

namespace PhantomDM.App.ViewModels;

public sealed class DetailsViewModel : ObservableObject
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _timer;
    private IReadOnlyList<DownloadSegment> _segments = Array.Empty<DownloadSegment>();

    public DetailsViewModel(AppServices services, DownloadItemViewModel item)
    {
        _services = services;
        Item = item;

        PauseCommand = new AsyncRelayCommand(() => _services.Queue.PauseAsync(Item));
        ResumeCommand = new AsyncRelayCommand(() => _services.Queue.ResumeAsync(Item));
        CancelCommand = new AsyncRelayCommand(() => _services.Queue.StopAsync(Item));
        RetryCommand = new AsyncRelayCommand(() => _services.Queue.RetryAsync(Item));
        OpenFileCommand = new RelayCommand(() => SystemIntegration.OpenFile(Item.Record.SavePath));
        OpenFolderCommand = new RelayCommand(() => SystemIntegration.OpenFolder(Item.Record.SavePath));
        CopyUrlCommand = new RelayCommand(() =>
        {
            try { Clipboard.SetText(Item.Url); } catch { /* clipboard busy */ }
        });

        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            async (_, _) => await RefreshAsync(), Dispatcher.CurrentDispatcher);
        _timer.Start();
        _ = RefreshAsync();
    }

    public DownloadItemViewModel Item { get; }

    public IReadOnlyList<DownloadSegment> Segments
    {
        get => _segments;
        private set => SetProperty(ref _segments, value);
    }

    public string Title => Item.FileName;
    public string SizeText => ByteSizeFormatter.Format(Item.FileSize);
    public string DownloadedText =>
        $"{ByteSizeFormatter.Format(Item.DownloadedBytes)}  ({Item.PercentText})";
    public string CurrentSpeedText => ByteSizeFormatter.FormatSpeed(Item.SpeedBps);
    public string AverageSpeedText => ByteSizeFormatter.FormatSpeed(Item.AverageSpeedBps);
    public string MaxSpeedText => ByteSizeFormatter.FormatSpeed(Item.MaxSpeedBps);
    public string RemainingText => Item.EtaText;
    public string ElapsedText => DownloadItemViewModel.FormatDuration(Item.Elapsed);
    public string ConnectionsText => $"{Item.ActiveConnections} / {Item.ConnectionCount}";
    public string ServerText => Item.SourceDomain;
    public string SaveLocationText => Item.Record.SavePath;
    public string StatusText => _services.Localization.Get($"Str_Status{Item.Status}");
    public IEnumerable<double> SpeedSamples => Item.SpeedSamples;

    public event EventHandler? GraphRefreshRequested;

    public AsyncRelayCommand PauseCommand { get; }
    public AsyncRelayCommand ResumeCommand { get; }
    public AsyncRelayCommand CancelCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }
    public RelayCommand OpenFileCommand { get; }
    public RelayCommand OpenFolderCommand { get; }
    public RelayCommand CopyUrlCommand { get; }

    private async Task RefreshAsync()
    {
        try
        {
            Segments = await _services.Repository.GetSegmentsAsync(Item.Id);
        }
        catch (Exception ex)
        {
            _services.Log.Error("Details: could not load segments.", ex);
        }
        RaiseAllPropertiesChanged();
        GraphRefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Stop() => _timer.Stop();
}
