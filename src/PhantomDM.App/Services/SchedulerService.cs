using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using PhantomDM.App.Models;

namespace PhantomDM.App.Services;

/// <summary>
/// Checks scheduler rules every 30 s. Inside an enabled task's window the
/// queue runs (with that task's max-concurrent / speed overrides); outside
/// every window, if any enabled task exists, the queue is held and running
/// downloads are paused at the stop time. When the queue drains during a
/// window, the task's after-completion action fires once.
/// </summary>
public sealed class SchedulerService
{
    private readonly SettingsService _settings;
    private readonly DownloadQueueService _queue;
    private readonly SpeedLimiterService _limiter;
    private readonly FileLogger _log;
    private readonly DispatcherTimer _timer;
    private Guid? _activeTaskId;
    private bool _afterCompletionFired;
    private bool _wasInWindow;

    public SchedulerService(
        SettingsService settings, DownloadQueueService queue,
        SpeedLimiterService limiter, FileLogger log)
    {
        _settings = settings;
        _queue = queue;
        _limiter = limiter;
        _log = log;
        _timer = new DispatcherTimer(
            TimeSpan.FromSeconds(30), DispatcherPriority.Background,
            (_, _) => Evaluate(), Dispatcher.CurrentDispatcher);
    }

    /// <summary>Raised when an after-completion action needs UI (confirm/countdown/notify).</summary>
    public event EventHandler<SchedulerTask>? AfterCompletionDue;

    public void Start()
    {
        _timer.Start();
        Evaluate();
    }

    public void Evaluate()
    {
        var now = DateTime.Now;
        var enabled = _settings.Current.SchedulerTasks.Where(t => t.IsEnabled).ToList();
        if (enabled.Count == 0)
        {
            if (_wasInWindow || _activeTaskId is not null)
            {
                _activeTaskId = null;
                _wasInWindow = false;
                _queue.MaxSimultaneousOverride = null;
                _limiter.SetGlobalLimit(_settings.Current.GlobalSpeedLimitBps);
                _queue.SetSchedulerPaused(false);
            }
            return;
        }

        var active = enabled.FirstOrDefault(t => IsInWindow(t, now));
        if (active is not null)
        {
            if (_activeTaskId != active.Id)
            {
                _activeTaskId = active.Id;
                _afterCompletionFired = false;
                _log.Info($"Scheduler window started: {active.Name}");
            }
            _wasInWindow = true;
            _queue.MaxSimultaneousOverride = active.MaxSimultaneous;
            _limiter.SetGlobalLimit(active.SpeedLimitBps ?? _settings.Current.GlobalSpeedLimitBps);
            _queue.SetSchedulerPaused(false);
            _queue.Pump();

            if (!_afterCompletionFired
                && active.AfterCompletion != AfterCompletionAction.None
                && _queue.IsQueueDrained
                && _queue.Items.Count > 0)
            {
                _afterCompletionFired = true;
                AfterCompletionDue?.Invoke(this, active);
            }
        }
        else
        {
            if (_wasInWindow)
            {
                _log.Info("Scheduler window ended; pausing queue.");
                _ = _queue.PauseAllAsync();
            }
            _wasInWindow = false;
            _activeTaskId = null;
            _queue.MaxSimultaneousOverride = null;
            _limiter.SetGlobalLimit(_settings.Current.GlobalSpeedLimitBps);
            _queue.SetSchedulerPaused(true);
        }
    }

    public static bool IsInWindow(SchedulerTask task, DateTime now)
    {
        if (!TryParseTime(task.StartTime, out var start)) return false;
        var dayBit = 1 << (int)now.DayOfWeek;
        var hasStop = TryParseTime(task.StopTime, out var stop);

        if (!hasStop)
        {
            // Runs from start time until end of that day.
            return (task.DaysMask & dayBit) != 0 && now.TimeOfDay >= start;
        }

        if (stop > start)
        {
            return (task.DaysMask & dayBit) != 0
                && now.TimeOfDay >= start && now.TimeOfDay < stop;
        }

        // Overnight window, e.g. 23:00 -> 06:00. The day flag refers to the start day.
        if (now.TimeOfDay >= start)
            return (task.DaysMask & dayBit) != 0;
        if (now.TimeOfDay < stop)
        {
            var yesterdayBit = 1 << (int)now.AddDays(-1).DayOfWeek;
            return (task.DaysMask & yesterdayBit) != 0;
        }
        return false;
    }

    public static bool TryParseTime(string? text, out TimeSpan value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return TimeSpan.TryParseExact(text.Trim(), @"hh\:mm", null, out value)
            || TimeSpan.TryParse(text.Trim(), out value);
    }
}

/// <summary>Power actions for the scheduler. Shutdown always goes through a UI countdown first.</summary>
public static class PowerActions
{
    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    public static void Sleep() => SetSuspendState(false, false, false);
    public static void Hibernate() => SetSuspendState(true, false, false);

    public static void Shutdown()
    {
        Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        });
    }
}
