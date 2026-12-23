using PhantomDM.Application;

namespace PhantomDM.App.Services;

/// <summary>Hand-rolled composition root (no external DI package needed).</summary>
public sealed class AppServices
{
    public required FileLogger Log { get; init; }
    public required IDownloadRepository Repository { get; init; }
    public required SettingsService Settings { get; init; }
    public required LocalizationService Localization { get; init; }
    public required SpeedLimiterService Limiter { get; init; }
    public required HttpClientFactoryService HttpFactory { get; init; }
    public required DownloadQueueService Queue { get; init; }
    public required SchedulerService Scheduler { get; init; }
    public required TrayService Tray { get; init; }
    public required NotificationService Notifications { get; init; }
    public required MediaInboxService MediaInbox { get; init; }
    public required MediaDownloadService MediaDownloads { get; init; }
    public required DialogService Dialogs { get; init; }
    public required UpdateService Updates { get; init; }
}
