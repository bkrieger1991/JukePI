using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using JukePI.Pi.UI.ViewModels;

namespace JukePI.Pi.UI.Views;

public partial class TrackListOverlayView : UserControl
{
    private const double PageScrollDelta = 260.0;

    private readonly DragScrollController _dragController = new();
    private int? _activePointerId;

    public TrackListOverlayView()
    {
        InitializeComponent();

        TrackScroller.TemplateApplied += OnScrollerTemplateApplied;
        TrackScroller.AddHandler(InputElement.PointerPressedEvent, OnScrollerPointerPressed, RoutingStrategies.Tunnel);
        TrackScroller.AddHandler(InputElement.PointerMovedEvent, OnScrollerPointerMoved, RoutingStrategies.Tunnel);
        TrackScroller.AddHandler(InputElement.PointerReleasedEvent, OnScrollerPointerReleased, RoutingStrategies.Tunnel);
        TrackScroller.AddHandler(InputElement.PointerCaptureLostEvent, OnScrollerPointerCaptureLost, RoutingStrategies.Direct);
        PropertyChanged += OnOverlayPropertyChanged;
    }

    private void OnScrollerTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        var presenter = e.NameScope.Find<ScrollContentPresenter>("PART_ContentPresenter");
        if (presenter is null)
            return;

        foreach (var recognizer in presenter.GestureRecognizers.OfType<ScrollGestureRecognizer>())
        {
            recognizer.SetValue(ScrollGestureRecognizer.CanVerticallyScrollProperty, false);
            recognizer.SetValue(ScrollGestureRecognizer.CanHorizontallyScrollProperty, false);
        }
    }

    private bool IsInsideScrollBar(Visual? visual)
    {
        var current = visual;
        while (current is not null && !ReferenceEquals(current, TrackScroller))
        {
            if (current is ScrollBar)
                return true;

            current = current.GetVisualParent();
        }

        return false;
    }

    private void OnScrollerPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_dragController.IsPointerDown)
            return;

        if (!e.GetCurrentPoint(TrackScroller).Properties.IsLeftButtonPressed)
            return;

        if (IsInsideScrollBar(e.Source as Visual))
            return;

        (DataContext as MainViewModel)?.NotifyUserActivity();
        _activePointerId = e.Pointer.Id;
        _dragController.BeginPress(e.GetPosition(TrackScroller).Y, TrackScroller.Offset.Y);
    }

    private void OnScrollerPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragController.IsPointerDown || _activePointerId != e.Pointer.Id)
            return;

        if (e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(TrackScroller).Properties.IsLeftButtonPressed)
        {
            CancelDrag(e.Pointer);
            return;
        }

        var maxY = Math.Max(0.0, TrackScroller.Extent.Height - TrackScroller.Viewport.Height);
        var result = _dragController.UpdateMove(e.GetPosition(TrackScroller).Y, TrackScroller.Offset.Y, maxY);
        if (!result.IsDragging)
            return;

        if (result.StartedDragging)
            e.Pointer.Capture(TrackScroller);

        (DataContext as MainViewModel)?.NotifyUserActivity();
        TrackScroller.Offset = new Vector(TrackScroller.Offset.X, result.OffsetY);
        e.Handled = true;
    }

    private void OnScrollerPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragController.IsPointerDown || _activePointerId != e.Pointer.Id)
            return;

        var wasDragging = _dragController.EndPress();
        _activePointerId = null;

        if (!wasDragging)
            return;

        if (ReferenceEquals(e.Pointer.Captured, TrackScroller))
            e.Pointer.Capture(null);

        e.Handled = true;
    }

    private void OnScrollerPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Source, TrackScroller) || _activePointerId != e.Pointer.Id)
            return;

        _dragController.Reset();
        _activePointerId = null;
    }

    private void CancelDrag(IPointer? pointer)
    {
        _dragController.Reset();
        _activePointerId = null;

        if (pointer is not null && ReferenceEquals(pointer.Captured, TrackScroller))
            pointer.Capture(null);
    }

    private void OnOverlayPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
        {
            _dragController.Reset();
            _activePointerId = null;
        }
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
