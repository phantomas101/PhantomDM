using System;
using System.Windows;
using PhantomDM.App.Services;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Views;

public partial class BulkAddWindow : Window
{
    private readonly BulkAddViewModel _vm;
    private readonly AppServices _services;

    public BulkAddWindow(BulkAddViewModel vm, AppServices services)
    {
        InitializeComponent();
        _vm = vm;
        _services = services;
        DataContext = vm;
        FlowDirection = services.Localization.FlowDirection;
    }

    private async void OnAddAll(object sender, RoutedEventArgs e)
    {
        try
        {
            var (added, skipped) = await _vm.CommitAsync();
            MessageBox.Show(this, _services.Localization.Format("Str_BulkResult", added, skipped),
                "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Information);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            _services.Log.Error("Bulk add failed.", ex);
            MessageBox.Show(this, _services.Localization.Get("Str_ErrorGeneric"), "PhantomDM",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
