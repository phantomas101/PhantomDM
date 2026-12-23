using System;
using System.Windows;
using System.Windows.Controls;
using PhantomDM.App.Services;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Views;

public partial class AddDownloadWindow : Window
{
    private readonly AddDownloadViewModel _vm;
    private readonly AppServices _services;
    private bool _categoryInitialized;

    public AddDownloadWindow(AddDownloadViewModel vm, AppServices services)
    {
        InitializeComponent();
        _vm = vm;
        _services = services;
        DataContext = vm;
        FlowDirection = services.Localization.FlowDirection;

        Loaded += (_, _) =>
        {
            _categoryInitialized = true;
            // Clipboard URL auto-detect when the dialog opens empty.
            if (string.IsNullOrWhiteSpace(_vm.Url))
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        var text = Clipboard.GetText().Trim();
                        if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
                            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                            && !text.Contains(' '))
                        {
                            _vm.Url = text;
                        }
                    }
                }
                catch
                {
                    // Clipboard may be locked by another process; ignore.
                }
            }
            UrlBox.Focus();
            UrlBox.SelectAll();
            if (!string.IsNullOrWhiteSpace(_vm.Url))
                _ = _vm.ProbeAsync();
        };
    }

    private void OnCategorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_categoryInitialized)
            _vm.MarkCategoryTouched();
    }

    private async void OnStartNow(object sender, RoutedEventArgs e) => await CommitAsync(startNow: true);
    private async void OnAddToQueue(object sender, RoutedEventArgs e) => await CommitAsync(startNow: false);

    private async System.Threading.Tasks.Task CommitAsync(bool startNow)
    {
        if (!_vm.TryValidate(out var error))
        {
            MessageBox.Show(this, error, "PhantomDM", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _vm.StartNow = startNow;
        try
        {
            if (await _vm.CommitAsync(this))
            {
                _vm.Accepted = true;
                DialogResult = true;
                Close();
            }
        }
        catch (Exception ex)
        {
            _services.Log.Error("Add download failed.", ex);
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
