using System.Windows;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Views;

public partial class HashWindow : Window
{
    public HashWindow(HashViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
