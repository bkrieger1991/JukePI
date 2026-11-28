using Avalonia.Controls;
using JukePI.Pi.UI.ViewModels;

namespace JukePI.Pi.UI.Views;

public partial class RfidSimulatorWindow : Window
{
    public RfidSimulatorWindow()
    {
        InitializeComponent();
        WindowStartupLocation = WindowStartupLocation.Manual;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable)
            disposable.Dispose();
        base.OnClosed(e);
    }
}
