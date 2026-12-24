using System.ComponentModel;
using System.Windows;
using Countinghouse.Desktop.Services;
using Countinghouse.Domain;

namespace Countinghouse.Desktop;

public partial class MainWindow : Window
{
    public MainWindow(IServiceProvider services)
    {
        Services = services;
        InitializeComponent();
    }

    /// <summary>
    /// Bound by <c>MainWindow.xaml</c> to hand the BlazorWebView the app's service provider.
    /// Hybrid resolves components from this one provider for the life of the process.
    /// </summary>
    public IServiceProvider Services { get; }

    // The handle exists here and nothing is on screen yet, so the window opens in place rather
    // than jumping there.
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (WindowPlacement.Load(AppPaths.WindowPlacementPath) is { } saved)
            WindowPlacementInterop.Apply(this, saved);
    }

    // Raised by Application.Shutdown too, which is how "Restart to update" closes the app.
    protected override void OnClosing(CancelEventArgs e)
    {
        WindowPlacementInterop.Capture(this)?.Save(AppPaths.WindowPlacementPath);
        base.OnClosing(e);
    }
}
