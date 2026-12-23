using System.Windows;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Views;

public partial class DownloadDetailsWindow : Window
{
    private readonly DetailsViewModel _vm;

    public DownloadDetailsWindow(DetailsViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.GraphRefreshRequested += (_, _) => Graph.Refresh();
        Closed += (_, _) => _vm.Stop();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
