namespace PhantomDM.Application.Scheduling;

[Flags]
public enum DaysOfWeek
{
    None = 0,
    Sunday = 1 << 0,
    Monday = 1 << 1,
    Tuesday = 1 << 2,
    Wednesday = 1 << 3,
    Thursday = 1 << 4,
    Friday = 1 << 5,
    Saturday = 1 << 6,
    Weekdays = Monday | Tuesday | Wednesday | Thursday | Friday,
    Weekends = Saturday | Sunday,
    EveryDay = Weekdays | Weekends,
}

public enum SchedulerActionType
{
    StartDownloads,
    StopDownloads,
    SetSpeedLimit,
    SetMaxConcurrent,
}

/// <summary>
/// What to do when the queue drains. This is only the model: executing
/// sleep/hibernate/shutdown is the app/OS layer's job, never done implicitly
/// by the scheduler logic.
/// </summary>
public enum AfterCompletionAction
{
    None,
    ExitApplication,
    Sleep,
    Hibernate,
    ShutdownComputer,
}

/// <summary>
/// One scheduler rule: during a daily time window on the chosen weekdays,
/// apply an action (start/stop downloads, or set a limit/concurrency).
/// A window whose <see cref="EndTime"/> is earlier than <see cref="StartTime"/>
/// runs overnight into the next day; the early-morning part belongs to the
/// previous day's rule. A null <see cref="EndTime"/> means "from StartTime
/// until midnight". Start is inclusive, end is exclusive.
/// </summary>
public sealed class SchedulerTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public DaysOfWeek Days { get; set; } = DaysOfWeek.EveryDay;
    public TimeOnly StartTime { get; set; }
    public TimeOnly? EndTime { get; set; }
    public SchedulerActionType Action { get; set; } = SchedulerActionType.StartDownloads;

    /// <summary>For SetSpeedLimit; 0 = unlimited.</summary>
    public long? SpeedLimitBytesPerSecond { get; set; }

    /// <summary>For SetMaxConcurrent.</summary>
    public int? MaxConcurrent { get; set; }

    public AfterCompletionAction AfterCompletion { get; set; } = AfterCompletionAction.None;
}

/// <summary>An action the coordinator should apply now, from an active task.</summary>
public sealed record SchedulerAction(
    Guid TaskId,
    string TaskName,
    SchedulerActionType Type,
    long? SpeedLimitBytesPerSecond,
    int? MaxConcurrent,
    AfterCompletionAction AfterCompletion);

/// <summary>
/// Pure scheduler evaluation: given the current local time and the task list,
/// decide which actions are in force. The coordinator polls this (e.g. once
/// a minute and at startup) and applies changes; keeping it pure makes the
/// weekday/overnight window rules unit-testable without clocks or timers.
/// </summary>
public static class SchedulerEvaluator
{
    public static DaysOfWeek ToFlag(DayOfWeek day) => day switch
    {
        DayOfWeek.Sunday => DaysOfWeek.Sunday,
        DayOfWeek.Monday => DaysOfWeek.Monday,
        DayOfWeek.Tuesday => DaysOfWeek.Tuesday,
        DayOfWeek.Wednesday => DaysOfWeek.Wednesday,
        DayOfWeek.Thursday => DaysOfWeek.Thursday,
        DayOfWeek.Friday => DaysOfWeek.Friday,
        DayOfWeek.Saturday => DaysOfWeek.Saturday,
        _ => DaysOfWeek.None,
    };

    /// <summary>True when <paramref name="now"/> falls inside the task window.</summary>
    public static bool IsActive(SchedulerTask task, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (!task.Enabled || task.Days == DaysOfWeek.None)
        {
            return false;
        }

        var time = TimeOnly.FromDateTime(now);
        var end = task.EndTime ?? TimeOnly.MaxValue;

        if (end > task.StartTime)
        {
            // Same-day window.
            return task.Days.HasFlag(ToFlag(now.DayOfWeek)) &&
                   time >= task.StartTime && time < end;
        }

        // Overnight window (end <= start): evening part belongs to today,
        // early-morning part belongs to yesterday's rule.
        if (time >= task.StartTime)
        {
            return task.Days.HasFlag(ToFlag(now.DayOfWeek));
        }

        if (time < end)
        {
            var yesterday = now.AddDays(-1).DayOfWeek;
            return task.Days.HasFlag(ToFlag(yesterday));
        }

        return false;
    }

    public static IReadOnlyList<SchedulerTask> GetActiveTasks(DateTime now, IEnumerable<SchedulerTask> tasks) =>
        tasks.Where(t => IsActive(t, now)).ToList();

    /// <summary>Actions in force at <paramref name="now"/>, in task order.</summary>
    public static IReadOnlyList<SchedulerAction> Evaluate(DateTime now, IEnumerable<SchedulerTask> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);
        return GetActiveTasks(now, tasks)
            .Select(t => new SchedulerAction(
                t.Id, t.Name, t.Action,
                t.SpeedLimitBytesPerSecond, t.MaxConcurrent, t.AfterCompletion))
            .ToList();
    }
}
