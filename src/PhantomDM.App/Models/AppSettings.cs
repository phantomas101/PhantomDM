using System;
using System.Collections.Generic;

namespace PhantomDM.App.Models;

/// <summary>All user settings, persisted as one JSON document in the SQLite Settings table.</summary>
public sealed class AppSettings
{
    public string Language { get; set; } = "en";

    /// <summary>Optional HTTPS update feed URL. Empty = update checker inactive (no update server ships with PhantomDM).</summary>
    public string UpdateFeedUrl { get; set; } = string.Empty;          // "en" | "ar"
    public string Theme { get; set; } = "Dark";           // "Light" | "Dark"
    public string DefaultFolder { get; set; } = string.Empty;
    public string LastFolder { get; set; } = string.Empty;
    public int MaxSimultaneous { get; set; } = 3;
    public int DefaultConnections { get; set; } = 8;

    /// <summary>Global speed cap in bytes/sec; null = unlimited.</summary>
    public long? GlobalSpeedLimitBps { get; set; }

    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool ConfirmOnExit { get; set; }
    public bool StartWithWindows { get; set; }
    public bool NotifyOnComplete { get; set; } = true;
    public bool NotifyOnFail { get; set; } = true;
    public bool SoundOnComplete { get; set; }
    public bool SoundOnFail { get; set; }

    public bool ProxyEnabled { get; set; }
    public string ProxyHost { get; set; } = string.Empty;
    public int ProxyPort { get; set; } = 8080;
    public string ProxyUser { get; set; } = string.Empty;

    /// <summary>DPAPI-protected (CurrentUser) base64; never stored in plain text.</summary>
    public string ProxyPasswordProtected { get; set; } = string.Empty;

    /// <summary>Category name -> folder override (repository has no category update API).</summary>
    public Dictionary<string, string> CategoryFolders { get; set; } = new();

    public Dictionary<string, bool> ColumnVisibility { get; set; } = new();
    public List<ColumnLayout> Columns { get; set; } = new();
    public WindowLayout MainWindow { get; set; } = new();
    public List<SchedulerTask> SchedulerTasks { get; set; } = new();
}

public sealed class ColumnLayout
{
    public string Key { get; set; } = string.Empty;
    public double Width { get; set; }
    public int DisplayIndex { get; set; }
}

public sealed class WindowLayout
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 1180;
    public double Height { get; set; } = 680;
    public bool Maximized { get; set; }
    public double SidebarWidth { get; set; } = 210;
}

public enum AfterCompletionAction
{
    None = 0,
    Notify = 1,
    Sound = 2,
    ExitApp = 3,
    Sleep = 4,
    Hibernate = 5,
    Shutdown = 6,
}

/// <summary>
/// One scheduler rule. Stored as JSON inside AppSettings because the reserved
/// SchedulerTasks table has no columns for weekdays-as-flags + action detail
/// in the shape the UI needs; the table is left untouched.
/// </summary>
public sealed class SchedulerTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;

    /// <summary>Local time of day "HH:mm" when the queue may run.</summary>
    public string StartTime { get; set; } = "02:00";

    /// <summary>Local time of day "HH:mm" when running downloads are paused; empty = no stop.</summary>
    public string StopTime { get; set; } = string.Empty;

    /// <summary>Bit flags: bit0=Sunday .. bit6=Saturday.</summary>
    public int DaysMask { get; set; } = 0b1111111;

    public int? MaxSimultaneous { get; set; }
    public long? SpeedLimitBps { get; set; }
    public AfterCompletionAction AfterCompletion { get; set; } = AfterCompletionAction.None;
}
