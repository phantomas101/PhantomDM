using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using PhantomDM.App.Models;
using PhantomDM.App.Services;

namespace PhantomDM.App.ViewModels;

public sealed class SchedulerTaskRow : ObservableObject
{
    public SchedulerTaskRow(SchedulerTask task) => Task = task;
    public SchedulerTask Task { get; }

    public string Name
    {
        get => Task.Name;
        set { Task.Name = value; OnPropertyChanged(); }
    }

    public bool IsEnabled
    {
        get => Task.IsEnabled;
        set { Task.IsEnabled = value; OnPropertyChanged(); }
    }

    public string StartTime
    {
        get => Task.StartTime;
        set { Task.StartTime = value; OnPropertyChanged(); }
    }

    public string StopTime
    {
        get => Task.StopTime;
        set { Task.StopTime = value; OnPropertyChanged(); }
    }

    public int MaxSimultaneous
    {
        get => Task.MaxSimultaneous ?? 0;
        set { Task.MaxSimultaneous = value > 0 ? value : null; OnPropertyChanged(); }
    }

    public long SpeedLimitKBps
    {
        get => Task.SpeedLimitBps.HasValue ? Task.SpeedLimitBps.Value / 1024 : 0;
        set { Task.SpeedLimitBps = value > 0 ? value * 1024 : null; OnPropertyChanged(); }
    }

    public int AfterCompletionIndex
    {
        get => (int)Task.AfterCompletion;
        set { Task.AfterCompletion = (AfterCompletionAction)value; OnPropertyChanged(); }
    }

    public bool Day(int day) => (Task.DaysMask & (1 << day)) != 0;

    public void SetDay(int day, bool value)
    {
        if (value) Task.DaysMask |= 1 << day;
        else Task.DaysMask &= ~(1 << day);
        RaiseAllPropertiesChanged();
    }

    public bool Sun { get => Day(0); set => SetDay(0, value); }
    public bool Mon { get => Day(1); set => SetDay(1, value); }
    public bool Tue { get => Day(2); set => SetDay(2, value); }
    public bool Wed { get => Day(3); set => SetDay(3, value); }
    public bool Thu { get => Day(4); set => SetDay(4, value); }
    public bool Fri { get => Day(5); set => SetDay(5, value); }
    public bool Sat { get => Day(6); set => SetDay(6, value); }
}

public sealed class SchedulerViewModel : ObservableObject
{
    private readonly AppServices _services;
    private SchedulerTaskRow? _selected;

    public SchedulerViewModel(AppServices services)
    {
        _services = services;
        foreach (var task in services.Settings.Current.SchedulerTasks)
            Tasks.Add(new SchedulerTaskRow(task));
        _selected = Tasks.FirstOrDefault();

        AddTaskCommand = new RelayCommand(() =>
        {
            var task = new SchedulerTask
            {
                Name = $"Task {Tasks.Count + 1}",
                StartTime = "02:00",
                StopTime = "06:00",
            };
            var row = new SchedulerTaskRow(task);
            Tasks.Add(row);
            Selected = row;
        });
        DeleteTaskCommand = new RelayCommand(() =>
        {
            if (Selected is not null)
            {
                Tasks.Remove(Selected);
                Selected = Tasks.FirstOrDefault();
            }
        });
    }

    public ObservableCollection<SchedulerTaskRow> Tasks { get; } = new();

    public SchedulerTaskRow? Selected
    {
        get => _selected;
        set => SetProperty(ref _selected, value);
    }

    public RelayCommand AddTaskCommand { get; }
    public RelayCommand DeleteTaskCommand { get; }

    public async Task ApplyAsync()
    {
        _services.Settings.Current.SchedulerTasks = Tasks.Select(r => r.Task).ToList();
        await _services.Settings.SaveAsync();
        _services.Scheduler.Evaluate();
    }
}
