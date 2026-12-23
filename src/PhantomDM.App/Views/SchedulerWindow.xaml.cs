using System.Windows;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Views;

public partial class SchedulerWindow : Window
{
    private readonly SchedulerViewModel _vm;

    public SchedulerWindow(SchedulerViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        await _vm.ApplyAsync();
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
