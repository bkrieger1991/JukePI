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

public partial class LibraryBrowserView : UserControl
{
    private const double PageScrollDelta = 240.0;

    private readonly DragScrollController _dragController = new();
    private int? _activePointerId;

    public LibraryBrowserView()
    {
        InitializeComponent();

        BrowserScroller.TemplateApplied += OnScrollerTemplateApplied;
        BrowserScroller.AddHandler(InputElement.PointerPressedEvent, OnScrollerPointerPressed, RoutingStrategies.Tunnel);
        BrowserScroller.AddHandler(InputElement.PointerMovedEvent, OnScrollerPointerMoved, RoutingStrategies.Tunnel);
        BrowserScroller.AddHandler(InputElement.PointerReleasedEvent, OnScrollerPointerReleased, RoutingStrategies.Tunnel);
        BrowserScroller.AddHandler(InputElement.PointerCaptureLostEvent, OnScrollerPointerCaptureLost, RoutingStrategies.Direct);
        PropertyChanged += OnBrowserPropertyChanged;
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
        while (current is not null && !ReferenceEquals(current, BrowserScroller))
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

        if (!e.GetCurrentPoint(BrowserScroller).Properties.IsLeftButtonPressed)
            return;

        if (IsInsideScrollBar(e.Source as Visual))
            return;

        (DataContext as LibraryBrowserViewModel)?.NotifyUserActivity();
        _activePointerId = e.Pointer.Id;
        _dragController.BeginPress(e.GetPosition(BrowserScroller).Y, BrowserScroller.Offset.Y);
    }

    private void OnScrollerPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragController.IsPointerDown || _activePointerId != e.Pointer.Id)
            return;

        if (e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(BrowserScroller).Properties.IsLeftButtonPressed)
        {
            CancelDrag(e.Pointer);
            return;
        }

        var maxY = Math.Max(0.0, BrowserScroller.Extent.Height - BrowserScroller.Viewport.Height);
        var result = _dragController.UpdateMove(e.GetPosition(BrowserScroller).Y, BrowserScroller.Offset.Y, maxY);
        if (!result.IsDragging)
            return;

        if (result.StartedDragging)
            e.Pointer.Capture(BrowserScroller);

        BrowserScroller.Offset = new Vector(BrowserScroller.Offset.X, result.OffsetY);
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

        if (ReferenceEquals(e.Pointer.Captured, BrowserScroller))
            e.Pointer.Capture(null);

        e.Handled = true;
    }

    private void OnScrollerPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Source, BrowserScroller) || _activePointerId != e.Pointer.Id)
            return;

        _dragController.Reset();
        _activePointerId = null;
    }

    private void CancelDrag(IPointer? pointer)
    {
        _dragController.Reset();
        _activePointerId = null;

        if (pointer is not null && ReferenceEquals(pointer.Captured, BrowserScroller))
            pointer.Capture(null);
    }

    private void OnBrowserPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty)
        {
            _dragController.Reset();
            _activePointerId = null;
        }
    }

    private void OnPageUpClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as LibraryBrowserViewModel)?.NotifyUserActivity();
        var nextY = Math.Max(0.0, BrowserScroller.Offset.Y - PageScrollDelta);
        BrowserScroller.Offset = new Vector(BrowserScroller.Offset.X, nextY);
    }

    private void OnPageDownClick(object? sender, RoutedEventArgs e)
    {
        (DataContext as LibraryBrowserViewModel)?.NotifyUserActivity();
        var maxY = Math.Max(0.0, BrowserScroller.Extent.Height - BrowserScroller.Viewport.Height);
        var nextY = Math.Min(maxY, BrowserScroller.Offset.Y + PageScrollDelta);
        BrowserScroller.Offset = new Vector(BrowserScroller.Offset.X, nextY);
    }
}
