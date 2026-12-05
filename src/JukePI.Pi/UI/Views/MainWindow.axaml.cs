using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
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
            // Keep CanResize = true and Width/Height unset (NaN) in Linux fullscreen kiosk mode:
            // on X11/XWayland (labwc, wayfire, openbox), CanResize = false sets fixed WM_NORMAL_HINTS
            // (PMinSize == PMaxSize) which can prevent the window manager from expanding the window
            // to the exact full screen bounds (leaving a narrow uncovered strip at the bottom).
            CanResize = true;
            Width = double.NaN;
            Height = double.NaN;
            SystemDecorations = SystemDecorations.None;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(0, 0);
            WindowState = WindowState.FullScreen;
            Cursor = new Cursor(StandardCursorType.None);

            Opened += OnLinuxFullscreenOpened;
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

    private void OnLinuxFullscreenOpened(object? sender, EventArgs e)
    {
        EnsureLinuxFullscreenBounds(applySizeFallback: false);

        // Re-verify once after the initial X11/XWayland map/configure cycle completes,
        // because compositors like labwc/wayfire process _NET_WM_STATE_FULLSCREEN
        // asynchronously after XMapWindow.
        Dispatcher.UIThread.Post(
            () => EnsureLinuxFullscreenBounds(applySizeFallback: true),
            DispatcherPriority.Background);
    }

    private void EnsureLinuxFullscreenBounds(bool applySizeFallback)
    {
        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (screen is not null && Position != screen.Bounds.Position)
        {
            Position = screen.Bounds.Position;
        }

        if (WindowState != WindowState.FullScreen)
        {
            WindowState = WindowState.FullScreen;
        }

        if (!applySizeFallback || screen is null)
            return;

        var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var expectedWidth = screen.Bounds.Width / scaling;
        var expectedHeight = screen.Bounds.Height / scaling;

        // Fallback if the WM/compositor still left the window short of the full screen bounds
        // (e.g. a narrow uncovered strip at the bottom due to XWayland/WM geometry rounding).
        if (ClientSize.Width < expectedWidth - 0.5 || ClientSize.Height < expectedHeight - 0.5)
        {
            Width = Math.Ceiling(expectedWidth);
            Height = Math.Ceiling(expectedHeight);
        }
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
