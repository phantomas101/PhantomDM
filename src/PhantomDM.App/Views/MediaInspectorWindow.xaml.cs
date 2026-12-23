using System.Windows;
using System.Windows.Controls;
using PhantomDM.App.Models;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Views;

public partial class MediaInspectorWindow : Window
{
    private readonly MediaInspectorViewModel _vm;

    public MediaInspectorWindow(MediaInspectorViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
    }

    private void OnFilterAll(object sender, RoutedEventArgs e) => _vm.FilterIndex = 0;
    private void OnFilterVideo(object sender, RoutedEventArgs e) => _vm.FilterIndex = 1;
    private void OnFilterAudio(object sender, RoutedEventArgs e) => _vm.FilterIndex = 2;

    private void OnSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        _vm.SelectedItem = e.NewValue as MediaItem;

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
