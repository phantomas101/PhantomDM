using System;
using System.Media;
using System.Windows;
using PhantomDM.App.Models;
using PhantomDM.App.ViewModels;
using PhantomDM.App.Views;

namespace PhantomDM.App.Services;

/// <summary>Opens all secondary windows; owns the long-lived Media Inspector state.</summary>
public sealed class DialogService
{
    private AppServices? _services;
    private MediaInspectorViewModel? _mediaVm;
    private MediaInspectorWindow? _mediaWindow;

    internal void Attach(AppServices services) => _services = services;
    private AppServices Services => _services ?? throw new InvalidOperationException("DialogService not attached.");

    private void Prepare(Window window, Window? owner)
    {
        window.FlowDirection = Services.Localization.FlowDirection;
        if (owner is not null && owner.IsVisible)
        {
            window.Owner = owner;
            window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    public void ShowAddDownload(Window? owner, Action<AddDownloadViewModel>? prefill = null)
    {
        var vm = new AddDownloadViewModel(Services);
        prefill?.Invoke(vm);
        var window = new AddDownloadWindow(vm, Services);
        Prepare(window, owner);
        window.ShowDialog();
    }

    public void ShowBulkAdd(Window? owner, string? initialText = null)
    {
        var vm = new BulkAddViewModel(Services, initialText);
        var window = new BulkAddWindow(vm, Services);
        Prepare(window, owner);
        window.ShowDialog();
    }

    public void ShowDetails(Window? owner, DownloadItemViewModel item)
    {
        var vm = new DetailsViewModel(Services, item);
        var window = new DownloadDetailsWindow(vm);
        Prepare(window, owner);
        window.Show();
    }

    public void ShowSettings(Window? owner)
    {
        var vm = new SettingsViewModel(Services);
        var window = new SettingsWindow(vm);
        vm.OwnerWindow = window;
        Prepare(window, owner);
        window.ShowDialog();
    }

    public void ShowScheduler(Window? owner)
    {
        var vm = new SchedulerViewModel(Services);
        var window = new SchedulerWindow(vm);
        Prepare(window, owner);
        window.ShowDialog();
    }

    public MediaInspectorViewModel MediaViewModel =>
        _mediaVm ??= new MediaInspectorViewModel(Services);

    public void ShowMediaInspector(Window? owner)
    {
        if (_mediaWindow is { IsVisible: true })
        {
            _mediaWindow.Activate();
            return;
        }
        _mediaWindow = new MediaInspectorWindow(MediaViewModel);
        MediaViewModel.OwnerWindow = _mediaWindow;
        Prepare(_mediaWindow, owner);
        _mediaWindow.Closed += (_, _) => _mediaWindow = null;
        _mediaWindow.Show();
    }

    public void ShowHash(Window? owner, DownloadItemViewModel? item)
    {
        var vm = new HashViewModel(Services,
            item is not null && System.IO.File.Exists(item.Record.SavePath) ? item.Record.SavePath : null);
        var window = new HashWindow(vm);
        Prepare(window, owner);
        window.ShowDialog();
    }

    public ConflictChoice ShowConflict(Window owner, string fileName, bool canResume)
    {
        var window = new ConflictWindow(Services, fileName, canResume);
        Prepare(window, owner);
        window.ShowDialog();
        return window.Choice;
    }

    public void ShowItemSpeedLimit(Window? owner, DownloadItemViewModel item)
    {
        var loc = Services.Localization;
        var currentKBps = item.Record.SpeedLimitBytesPerSecond.HasValue
            ? item.Record.SpeedLimitBytesPerSecond.Value / 1024 : 0;
        var window = new SpeedLimitWindow(
            loc.Format("Str_SpeedLimitFor", item.FileName), currentKBps);
        Prepare(window, owner);
        if (window.ShowDialog() == true)
        {
            long? limit = window.KiloBytesPerSecond > 0 ? window.KiloBytesPerSecond * 1024 : null;
            _ = Services.Queue.SetPerDownloadLimitAsync(item, limit);
        }
    }

    public void ShowGlobalSpeedLimit(Window? owner)
    {
        var loc = Services.Localization;
        var currentKBps = Services.Settings.Current.GlobalSpeedLimitBps.HasValue
            ? Services.Settings.Current.GlobalSpeedLimitBps.Value / 1024 : 0;
        var window = new SpeedLimitWindow(loc.Get("Str_GlobalSpeedLimitFor"), currentKBps);
        Prepare(window, owner);
        if (window.ShowDialog() == true)
        {
            long? limit = window.KiloBytesPerSecond > 0 ? window.KiloBytesPerSecond * 1024 : null;
            Services.Settings.Current.GlobalSpeedLimitBps = limit;
            Services.Limiter.SetGlobalLimit(limit);
            Services.Settings.SaveSoon();
        }
    }

    public void ShowAbout(Window? owner)
    {
        MessageBox.Show(owner!, Services.Localization.Get("Str_AboutBody"),
            Services.Localization.Get("Str_About"),
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>Scheduler after-completion actions; shutdown gets a cancellable countdown.</summary>
    public void HandleAfterCompletion(SchedulerTask task, Window? mainWindow, Action exitApp)
    {
        switch (task.AfterCompletion)
        {
            case AfterCompletionAction.Notify:
                Services.Notifications.Info("PhantomDM", task.Name);
                break;
            case AfterCompletionAction.Sound:
                SystemSounds.Asterisk.Play();
                break;
            case AfterCompletionAction.ExitApp:
                exitApp();
                break;
            case AfterCompletionAction.Sleep:
                PowerActions.Sleep();
                break;
            case AfterCompletionAction.Hibernate:
                PowerActions.Hibernate();
                break;
            case AfterCompletionAction.Shutdown:
                var window = new ShutdownCountdownWindow(Services);
                Prepare(window, mainWindow);
                window.Show();
                window.Activate();
                break;
        }
    }
}
