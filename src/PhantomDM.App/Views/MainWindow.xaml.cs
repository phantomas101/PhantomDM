using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PhantomDM.App.Models;
using PhantomDM.App.Services;
using PhantomDM.App.ViewModels;
using PhantomDM.Domain;

namespace PhantomDM.App.Views;

public partial class MainWindow : Window
{
    private static readonly string[] ColumnKeys =
    [
        "FileName", "Size", "Downloaded", "Progress", "Status", "Speed", "Eta",
        "Connections", "Category", "DateAdded", "DateCompleted", "SaveLocation", "Domain",
    ];

    private string ColumnKey(DataGridColumn column) =>
        ColumnKeys[Math.Min(DownloadsGrid.Columns.IndexOf(column), ColumnKeys.Length - 1)];

    private readonly AppServices _services;
    private readonly MainViewModel _vm;
    private bool _reallyExit;

    public MainWindow(AppServices services, MainViewModel vm)
    {
        InitializeComponent();
        _services = services;
        _vm = vm;
        DataContext = vm;
        vm.OwnerWindow = this;
        FlowDirection = services.Localization.FlowDirection;

        RestoreLayout();
        BuildColumnsMenu();
        BuildSpeedMenu();
        BuildContextMenu();
        services.Localization.LanguageChanged += (_, _) =>
        {
            FlowDirection = services.Localization.FlowDirection;
            BuildColumnsMenu();
            BuildSpeedMenu();
            BuildContextMenu();
        };

        KeyDown += OnKeyDown;
        vm.ExitRequested += (_, _) => RequestExit();
    }

    // ------------------------------------------------------------- Layout persistence

    private void RestoreLayout()
    {
        var layout = _services.Settings.Current.MainWindow;
        Width = Math.Max(MinWidth, layout.Width);
        Height = Math.Max(MinHeight, layout.Height);
        if (layout.Left.HasValue && layout.Top.HasValue)
        {
            Left = layout.Left.Value;
            Top = layout.Top.Value;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        SidebarColumn.Width = new GridLength(Math.Max(140, layout.SidebarWidth));
        if (layout.Maximized) WindowState = WindowState.Maximized;

        var visibility = _services.Settings.Current.ColumnVisibility;
        foreach (var column in DownloadsGrid.Columns)
        {
            var key = ColumnKey(column);
            if (visibility.TryGetValue(key, out var visible))
                column.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            var saved = _services.Settings.Current.Columns.FirstOrDefault(c => c.Key == key);
            if (saved is not null)
            {
                if (saved.Width > 20) column.Width = new DataGridLength(saved.Width);
                if (saved.DisplayIndex >= 0 && saved.DisplayIndex < DownloadsGrid.Columns.Count)
                    column.DisplayIndex = saved.DisplayIndex;
            }
        }
    }

    public void SaveLayout()
    {
        var layout = _services.Settings.Current.MainWindow;
        if (WindowState == WindowState.Normal)
        {
            layout.Left = Left;
            layout.Top = Top;
            layout.Width = Width;
            layout.Height = Height;
        }
        layout.Maximized = WindowState == WindowState.Maximized;
        layout.SidebarWidth = SidebarColumn.ActualWidth;
        _services.Settings.Current.Columns = DownloadsGrid.Columns.Select(c => new ColumnLayout
        {
            Key = ColumnKey(c),
            Width = c.ActualWidth,
            DisplayIndex = c.DisplayIndex,
        }).ToList();
        foreach (var column in DownloadsGrid.Columns)
            _services.Settings.Current.ColumnVisibility[ColumnKey(column)] =
                column.Visibility == Visibility.Visible;
        _services.Settings.SaveSoon();
    }

    // ------------------------------------------------------------- Menus built in code

    private void BuildColumnsMenu()
    {
        ColumnsMenu.Items.Clear();
        foreach (var column in DownloadsGrid.Columns)
        {
            var captured = column;
            var item = new MenuItem
            {
                Header = column.Header,
                IsCheckable = true,
                IsChecked = column.Visibility == Visibility.Visible,
            };
            item.Click += (_, _) =>
            {
                captured.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
                SaveLayout();
            };
            ColumnsMenu.Items.Add(item);
        }
    }

    private void BuildSpeedMenu()
    {
        SpeedMenu.Items.Clear();
        var loc = _services.Localization;
        foreach (var (labelKey, value) in SpeedLimiterService.Presets)
        {
            var captured = value;
            var item = new MenuItem
            {
                Header = loc.Get(labelKey),
                IsCheckable = true,
                IsChecked = _services.Settings.Current.GlobalSpeedLimitBps == value,
            };
            item.Click += (_, _) =>
            {
                _vm.SetGlobalLimitCommand.Execute(captured);
                BuildSpeedMenu();
            };
            SpeedMenu.Items.Add(item);
        }
        SpeedMenu.Items.Add(new Separator());
        var custom = new MenuItem { Header = loc.Get("Str_SpeedCustom") };
        custom.Click += (_, _) => _vm.GlobalSpeedLimitCommand.Execute(null);
        SpeedMenu.Items.Add(custom);
    }

    private void BuildContextMenu()
    {
        var loc = _services.Localization;
        var menu = new ContextMenu();

        MenuItem Item(string key, ICommand command)
        {
            var item = new MenuItem { Header = loc.Get(key), Command = command };
            menu.Items.Add(item);
            return item;
        }

        Item("Str_OpenFile", _vm.OpenFileCommand);
        Item("Str_OpenFolder", _vm.OpenFolderCommand);
        Item("Str_CopyUrl", _vm.CopyUrlCommand);
        Item("Str_Properties", _vm.DetailsCommand);
        menu.Items.Add(new Separator());
        Item("Str_Pause", _vm.PauseCommand);
        Item("Str_Resume", _vm.ResumeCommand);
        Item("Str_StartNow", _vm.StartNowCommand);
        Item("Str_Retry", _vm.RetryCommand);
        Item("Str_Restart", _vm.RestartCommand);
        Item("Str_Stop", _vm.StopCommand);
        menu.Items.Add(new Separator());

        var categoryMenu = new MenuItem { Header = loc.Get("Str_ChangeCategory") };
        foreach (var category in _services.Queue.Categories)
        {
            var captured = category;
            var entry = new MenuItem { Header = loc.Get($"Str_Cat{category.Name}") };
            entry.Click += async (_, _) =>
            {
                if (_vm.SelectedItem is not null)
                    await _vm.ChangeCategoryAsync(_vm.SelectedItem, captured);
            };
            categoryMenu.Items.Add(entry);
        }
        menu.Items.Add(categoryMenu);
        Item("Str_ChangeSaveLocation", _vm.ChangeSaveLocationCommand);
        Item("Str_SetSpeedLimit", _vm.SetItemSpeedLimitCommand);
        menu.Items.Add(new Separator());
        Item("Str_MoveUp", _vm.MoveUpCommand);
        Item("Str_MoveDown", _vm.MoveDownCommand);
        Item("Str_MoveTop", _vm.MoveTopCommand);
        Item("Str_MoveBottom", _vm.MoveBottomCommand);
        menu.Items.Add(new Separator());
        Item("Str_DeleteRecord", _vm.DeleteRecordCommand);
        Item("Str_DeleteFileOnly", _vm.DeleteFileCommand);
        Item("Str_DeleteBoth", _vm.DeleteCommand);

        DownloadsGrid.ContextMenu = menu;
    }

    // ------------------------------------------------------------- Events

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _vm.SelectedItemsList.Clear();
        foreach (var item in DownloadsGrid.SelectedItems.OfType<DownloadItemViewModel>())
            _vm.SelectedItemsList.Add(item);
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm.SelectedItem is { Status: DownloadStatus.Completed })
            _vm.OpenFileCommand.Execute(null);
        else if (_vm.SelectedItem is not null)
            _vm.DetailsCommand.Execute(null);
    }

    private void OnContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        // Right-click selects the row under the cursor first.
        if (e.OriginalSource is DependencyObject source)
        {
            var row = FindAncestor<DataGridRow>(source);
            if (row is not null && !row.IsSelected)
            {
                DownloadsGrid.SelectedItems.Clear();
                row.IsSelected = true;
                _vm.SelectedItem = row.Item as DownloadItemViewModel;
            }
        }
    }

    private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.N)
        {
            _vm.AddUrlCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && _vm.SelectedItem is not null
                 && Keyboard.FocusedElement is not TextBox)
        {
            _vm.DeleteCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.Text) || e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.Text))
        {
            var text = (string)e.Data.GetData(DataFormats.Text);
            var urls = ImportExportService.ParseUrlLines(text);
            if (urls.Count == 1)
                _services.Dialogs.ShowAddDownload(this, vm => vm.Prefill(urls[0]));
            else if (urls.Count > 1)
                _services.Dialogs.ShowBulkAdd(this, text);
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            var txt = files.FirstOrDefault(f => f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
            if (txt is not null)
            {
                _ = ImportExportService.ReadTxtUrlsAsync(txt).ContinueWith(task =>
                {
                    if (task.IsCompletedSuccessfully)
                        Dispatcher.Invoke(() =>
                            _services.Dialogs.ShowBulkAdd(this, string.Join(Environment.NewLine, task.Result)));
                });
            }
        }
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && _services.Settings.Current.MinimizeToTray)
            Hide();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        SaveLayout();
        if (_reallyExit) return;
        if (_services.Settings.Current.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        if (!ConfirmExitIfNeeded())
            e.Cancel = true;
    }

    private bool ConfirmExitIfNeeded()
    {
        if (!_services.Settings.Current.ConfirmOnExit) return true;
        if (_services.Queue.ActiveCount == 0) return true;
        var answer = MessageBox.Show(this,
            _services.Localization.Get("Str_ConfirmExit"), "PhantomDM",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        return answer == MessageBoxResult.Yes;
    }

    public void RequestExit()
    {
        if (!ConfirmExitIfNeeded()) return;
        _reallyExit = true;
        SaveLayout();
        System.Windows.Application.Current.Shutdown();
    }

    public void ShowAndActivate()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Focus();
    }
}
