using System.Windows;

namespace PhantomDM.App.Views;

public partial class SpeedLimitWindow : Window
{
    public long KiloBytesPerSecond { get; private set; }

    public SpeedLimitWindow(string prompt, long currentKBps)
    {
        InitializeComponent();
        PromptText.Text = prompt;
        ValueBox.Text = currentKBps.ToString();
        Loaded += (_, _) => { ValueBox.Focus(); ValueBox.SelectAll(); };
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (long.TryParse(ValueBox.Text.Trim(), out var value) && value >= 0)
        {
            KiloBytesPerSecond = value;
            DialogResult = true;
            Close();
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
