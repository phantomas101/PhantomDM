using System;
using System.Windows;
using System.Windows.Threading;
using PhantomDM.App.Services;

namespace PhantomDM.App.Views;

/// <summary>
/// Explicit, cancellable 60-second countdown before a scheduler-requested
/// shutdown. Closing the window cancels the shutdown.
/// </summary>
public partial class ShutdownCountdownWindow : Window
{
    private readonly AppServices _services;
    private readonly DispatcherTimer _timer;
    private int _secondsLeft = 60;
    private bool _confirmed;

    public ShutdownCountdownWindow(AppServices services)
    {
        InitializeComponent();
        _services = services;
        FlowDirection = services.Localization.FlowDirection;
        UpdateText();
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Normal,
            (_, _) => Tick(), Dispatcher);
        _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }

    private void UpdateText() =>
        BodyText.Text = _services.Localization.Format("Str_ShutdownConfirm", _secondsLeft);

    private void Tick()
    {
        _secondsLeft--;
        CountdownBar.Value = Math.Max(0, _secondsLeft);
        UpdateText();
        if (_secondsLeft <= 0)
            DoShutdown();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnNow(object sender, RoutedEventArgs e) => DoShutdown();

    private void DoShutdown()
    {
        if (_confirmed) return;
        _confirmed = true;
        _timer.Stop();
        _services.Log.Info("Scheduler shutdown confirmed after countdown.");
        PowerActions.Shutdown();
        Close();
    }
}
