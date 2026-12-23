using System.Windows;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Views;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;

    public SettingsWindow(SettingsViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        ProxyPasswordBox.Password = vm.ProxyPassword;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        _vm.ProxyPassword = ProxyPasswordBox.Password;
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
