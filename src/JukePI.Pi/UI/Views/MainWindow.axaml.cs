using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using JukePI.Pi.UI.ViewModels;

namespace JukePI.Pi.UI.Views;

public partial class MainWindow : Window
{
    private readonly RfidSimulatorViewModel? _simulatorViewModel;
    private readonly Action<MainWindow>? _openSimulatorCallback;

    public MainWindow() : this(forceWindowed: false, simulatorViewModel: null, openSimulatorCallback: null)
    {
    }

    public MainWindow(
        bool forceWindowed,
        RfidSimulatorViewModel? simulatorViewModel = null,
        Action<MainWindow>? openSimulatorCallback = null)
    {
        _simulatorViewModel = simulatorViewModel;
        _openSimulatorCallback = openSimulatorCallback;

        InitializeComponent();

        if (!forceWindowed && RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            SystemDecorations = SystemDecorations.None;
            WindowState = WindowState.FullScreen;
            CanResize = false;
            Cursor = new Cursor(StandardCursorType.None);
        }
        else
        {
            Width = 800;
            Height = 480;
            CanResize = false;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Title = "JukePI (Desktop Preview)";
        }

        PointerPressed += (_, _) => (DataContext as MainViewModel)?.NotifyUserActivity();
        KeyDown += OnWindowKeyDown;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;

        vm.NotifyUserActivity();

        switch (e.Key)
        {
            case Key.Space:
                vm.TogglePlayPauseCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Right:
                vm.NextTrackCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Left:
                vm.PrevTrackCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Up:
                vm.VolumeUpCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Down:
                vm.VolumeDownCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F12 when _openSimulatorCallback is not null:
                _openSimulatorCallback(this);
                e.Handled = true;
                break;
            case Key.D0 or Key.NumPad0 or Key.Delete when _simulatorViewModel is not null:
                _simulatorViewModel.RemoveTagCommand.Execute(null);
                e.Handled = true;
                break;
            case >= Key.D1 and <= Key.D9 when _simulatorViewModel is not null:
                _simulatorViewModel.PlaceCardByOneBasedIndex((e.Key - Key.D1) + 1);
                e.Handled = true;
                break;
            case >= Key.NumPad1 and <= Key.NumPad9 when _simulatorViewModel is not null:
                _simulatorViewModel.PlaceCardByOneBasedIndex((e.Key - Key.NumPad1) + 1);
                e.Handled = true;
                break;
            case Key.Escape when vm.IsTrackListVisible:
                vm.CloseTrackListCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape when Program.ForceWindowed || !RuntimeInformation.IsOSPlatform(OSPlatform.Linux):
                Close();
                e.Handled = true;
                break;
        }
    }
}
