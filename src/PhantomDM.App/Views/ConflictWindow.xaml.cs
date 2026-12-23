using System.Windows;
using PhantomDM.App.Services;
using PhantomDM.App.ViewModels;

namespace PhantomDM.App.Views;

public partial class ConflictWindow : Window
{
    public ConflictChoice Choice { get; private set; } = ConflictChoice.Cancel;

    public ConflictWindow(AppServices services, string fileName, bool canResume)
    {
        InitializeComponent();
        FlowDirection = services.Localization.FlowDirection;
        BodyText.Text = services.Localization.Format("Str_ConflictBody", fileName);
        ResumeButton.Visibility = canResume ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnResume(object sender, RoutedEventArgs e) => Finish(ConflictChoice.ResumeExisting);
    private void OnRename(object sender, RoutedEventArgs e) => Finish(ConflictChoice.Rename);
    private void OnReplace(object sender, RoutedEventArgs e) => Finish(ConflictChoice.Replace);
    private void OnCancel(object sender, RoutedEventArgs e) => Finish(ConflictChoice.Cancel);

    private void Finish(ConflictChoice choice)
    {
        Choice = choice;
        DialogResult = choice != ConflictChoice.Cancel;
        Close();
    }
}
