using System;
using System.Media;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Services;

/// <summary>Tray balloons + optional sounds on completion/failure, per settings.</summary>
public sealed class NotificationService
{
    private readonly SettingsService _settings;
    private readonly LocalizationService _loc;
    private readonly TrayService _tray;

    public NotificationService(SettingsService settings, LocalizationService loc, TrayService tray)
    {
        _settings = settings;
        _loc = loc;
        _tray = tray;
    }

    public void DownloadCompleted(DownloadItemViewModel item)
    {
        if (_settings.Current.NotifyOnComplete)
            _tray.ShowBalloon(_loc.Get("Str_NotifyCompleteTitle"), item.FileName, isError: false);
        if (_settings.Current.SoundOnComplete)
            SystemSounds.Asterisk.Play();
    }

    public void DownloadFailed(DownloadItemViewModel item)
    {
        if (_settings.Current.NotifyOnFail)
            _tray.ShowBalloon(_loc.Get("Str_NotifyFailTitle"),
                $"{item.FileName}\n{item.ErrorMessage}", isError: true);
        if (_settings.Current.SoundOnFail)
            SystemSounds.Hand.Play();
    }

    public void Info(string title, string text) => _tray.ShowBalloon(title, text, isError: false);
}
