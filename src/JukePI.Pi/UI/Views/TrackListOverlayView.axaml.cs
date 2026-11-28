using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using JukePI.Pi.UI.ViewModels;

namespace JukePI.Pi.UI.Views;

public partial class TrackListOverlayView : UserControl
{
    private const double PageScrollDelta = 260.0;

    public TrackListOverlayView()
    {
        InitializeComponent();
    }

    private void OnPageUpClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as MainViewModel)?.NotifyUserActivity();
        var nextY = Math.Max(0.0, TrackScroller.Offset.Y - PageScrollDelta);
        TrackScroller.Offset = new Vector(TrackScroller.Offset.X, nextY);
    }

    private void OnPageDownClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as MainViewModel)?.NotifyUserActivity();
        var maxY = Math.Max(0.0, TrackScroller.Extent.Height - TrackScroller.Viewport.Height);
        var nextY = Math.Min(maxY, TrackScroller.Offset.Y + PageScrollDelta);
        TrackScroller.Offset = new Vector(TrackScroller.Offset.X, nextY);
    }
}
