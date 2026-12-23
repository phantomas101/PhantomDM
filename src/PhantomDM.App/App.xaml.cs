using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using PhantomDM.App.Services;
using PhantomDM.App.ViewModels;
using PhantomDM.App.Views;
using PhantomDM.Infrastructure;

namespace PhantomDM.App;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private AppServices? _services;
    private MainWindow? _mainWindow;
    private FileLogger _log = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppPaths.EnsureDirectories();

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            _log.Error("Unhandled domain exception.", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            _log.Error("Unobserved task exception.", args.Exception);
            args.SetObserved();
        };

        // Single instance: second launch just exits (first instance keeps running in tray).
        _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\PhantomDM.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("PhantomDM is already running.", "PhantomDM",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        try
        {
            await InitializeAsync(e.Args);
        }
        catch (Exception ex)
        {
            _log.Error("Startup failed.", ex);
            MessageBox.Show(
                "PhantomDM could not start. Details were written to the log file in:\n" + AppPaths.LogsDirectory,
                "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task InitializeAsync(string[] args)
    {
        var repository = new SqliteDownloadRepository(AppPaths.DatabasePath);
        await repository.InitializeAsync();

        var settings = new SettingsService(repository, _log);
        await settings.LoadAsync();

        var localization = new LocalizationService();
        localization.ApplyTheme(settings.Current.Theme);
        localization.ApplyLanguage(settings.Current.Language);

        var limiter = new SpeedLimiterService();
        limiter.SetGlobalLimit(settings.Current.GlobalSpeedLimitBps);

        var httpFactory = new HttpClientFactoryService(settings, limiter);
        var queue = new DownloadQueueService(repository, settings, httpFactory, _log);
        var scheduler = new SchedulerService(settings, queue, limiter, _log);
        var tray = new TrayService(localization);
        var notifications = new NotificationService(settings, localization, tray);
        var mediaInbox = new MediaInboxService(_log);
        var mediaDownloads = new MediaDownloadService(httpFactory, localization, _log);
        var dialogs = new DialogService();
        var updates = new UpdateService(settings, localization, _log);

        _services = new AppServices
        {
            Log = _log,
            Repository = repository,
            Settings = settings,
            Localization = localization,
            Limiter = limiter,
            HttpFactory = httpFactory,
            Queue = queue,
            Scheduler = scheduler,
            Tray = tray,
            Notifications = notifications,
            MediaInbox = mediaInbox,
            MediaDownloads = mediaDownloads,
            Dialogs = dialogs,
            Updates = updates,
        };
        dialogs.Attach(_services);

        await queue.LoadAsync();

        var mainVm = new MainViewModel(_services);
        mainVm.RebuildSidebar();
        _mainWindow = new MainWindow(_services, mainVm);
        MainWindow = _mainWindow;

        WireTray(tray);
        tray.Initialize();

        queue.ItemCompleted += (_, item) => notifications.DownloadCompleted(item);
        queue.ItemFailed += (_, item) => notifications.DownloadFailed(item);
        scheduler.AfterCompletionDue += (_, task) =>
            dialogs.HandleAfterCompletion(task, _mainWindow, () => _mainWindow?.RequestExit());
        scheduler.Start();

        mediaInbox.MediaDetected += (_, args) =>
            Dispatcher.Invoke(() => dialogs.MediaViewModel.AddItems(args.Items));
        mediaInbox.DownloadRequested += (_, args) => Dispatcher.Invoke(async () =>
        {
            try
            {
                await HandleExtensionDownloadAsync(args);
            }
            catch (Exception ex)
            {
                _log.Error("Extension download request failed.", ex);
            }
        });
        mediaInbox.Start();

        var startMinimized = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
            _mainWindow.Show();
        else
            _mainWindow.WindowState = WindowState.Minimized;

        queue.Pump();
        _log.Info("PhantomDM started.");
    }

    private async Task HandleExtensionDownloadAsync(Models.DownloadRequestEventArgs args)
    {
        var services = _services!;
        var fileName = !string.IsNullOrWhiteSpace(args.FileName)
            ? PhantomDM.Shared.FileNameSanitizer.Sanitize(args.FileName)
            : AddDownloadViewModel.GuessFileName(args.Url);
        if (MediaDownloadService.IsManifest(args.Url))
        {
            var mediaFolder = services.Queue.CategoryFolder("Videos");
            services.MediaDownloads.StartManifestDownload(
                args.Url, mediaFolder,
                System.IO.Path.GetFileNameWithoutExtension(fileName),
                new RequestHeaders(args.Referer, args.UserAgent));
            _mainWindow?.ShowAndActivate();
            return;
        }
        var categoryName = PhantomDM.Shared.CategoryClassifier.Classify(fileName);
        var category = services.Queue.Categories.FirstOrDefault(c => c.Name == categoryName);
        var folder = services.Queue.CategoryFolder(categoryName);
        Directory.CreateDirectory(folder);
        fileName = DownloadQueueService.UniqueFileName(folder, fileName);
        await services.Queue.AddAsync(new NewDownloadSpec(
            Url: args.Url,
            FileName: fileName,
            Folder: folder,
            CategoryId: category?.Id,
            Connections: services.Settings.Current.DefaultConnections,
            StartNow: true,
            SourcePage: args.PageUrl,
            Headers: new RequestHeaders(args.Referer, args.UserAgent)));
        _mainWindow?.ShowAndActivate();
    }

    private void WireTray(TrayService tray)
    {
        tray.OpenRequested += (_, _) => Dispatcher.Invoke(() => _mainWindow?.ShowAndActivate());
        tray.AddUrlRequested += (_, _) => Dispatcher.Invoke(() =>
        {
            _mainWindow?.ShowAndActivate();
            _services?.Dialogs.ShowAddDownload(_mainWindow);
        });
        tray.PauseAllRequested += (_, _) => Dispatcher.Invoke(async () =>
        {
            if (_services is not null) await _services.Queue.PauseAllAsync();
        });
        tray.ResumeAllRequested += (_, _) => Dispatcher.Invoke(async () =>
        {
            if (_services is not null) await _services.Queue.ResumeAllAsync();
        });
        tray.StopAllRequested += (_, _) => Dispatcher.Invoke(async () =>
        {
            if (_services is not null) await _services.Queue.StopAllAsync();
        });
        tray.SpeedLimitSelected += (_, value) => Dispatcher.Invoke(() =>
        {
            if (_services is null) return;
            _services.Settings.Current.GlobalSpeedLimitBps = value;
            _services.Limiter.SetGlobalLimit(value);
            _services.Settings.SaveSoon();
        });
        tray.ExitRequested += (_, _) => Dispatcher.Invoke(() => _mainWindow?.RequestExit());
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log.Error("Unhandled UI exception.", e.Exception);
        var message = _services?.Localization.Get("Str_ErrorGeneric")
            ?? "Something went wrong. Details were written to the log file.";
        MessageBox.Show(message, "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _mainWindow?.SaveLayout();
            _services?.MediaInbox.Stop();
            _services?.Tray.Dispose();
            // Pause running downloads so state is persisted cleanly.
            if (_services is not null && _services.Queue.ActiveCount > 0)
            {
                _services.Queue.PauseAllAsync().Wait(TimeSpan.FromSeconds(5));
            }
            _services?.Settings.SaveAsync().Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            _log.Error("Exit cleanup failed.", ex);
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
