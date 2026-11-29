namespace JukePI.Pi.UI;

/// <summary>
/// Result of processing a pointer move update in <see cref="DragScrollController"/>.
/// </summary>
public readonly record struct DragScrollMoveResult(bool IsDragging, bool StartedDragging, double OffsetY);

/// <summary>
/// Tracks pointer press/drag/release state for vertical drag-to-scroll with a tap threshold
/// and zero-jump boundary re-anchoring.
/// </summary>
public sealed class DragScrollController
{
    public const double DefaultDragThresholdPx = 12.0;

    private readonly double _dragThresholdPx;
    private bool _isPointerDown;
    private bool _isDragging;
    private double _pressStartY;
    private double _dragOriginY;
    private double _startOffsetY;

    public DragScrollController(double dragThresholdPx = DefaultDragThresholdPx)
    {
        if (!double.IsFinite(dragThresholdPx) || dragThresholdPx < 0.0)
            throw new ArgumentOutOfRangeException(nameof(dragThresholdPx), "Drag threshold must be a finite non-negative number.");

        _dragThresholdPx = dragThresholdPx;
    }

    public bool IsPointerDown => _isPointerDown;
    public bool IsDragging => _isDragging;

    public void BeginPress(double pointerY, double currentOffsetY)
    {
        _isPointerDown = true;
        _isDragging = false;
        _pressStartY = pointerY;
        _dragOriginY = pointerY;
        _startOffsetY = Math.Max(0.0, currentOffsetY);
    }

    public DragScrollMoveResult UpdateMove(double pointerY, double currentOffsetY, double maxOffsetY)
    {
        if (!_isPointerDown)
            return new DragScrollMoveResult(false, false, currentOffsetY);

        var clampedMax = Math.Max(0.0, maxOffsetY);
        if (clampedMax <= 0.5)
            return new DragScrollMoveResult(false, false, 0.0);

        var startedDragging = false;
        if (!_isDragging)
        {
            var rawDelta = pointerY - _pressStartY;
            if (Math.Abs(rawDelta) < _dragThresholdPx)
                return new DragScrollMoveResult(false, false, Math.Clamp(currentOffsetY, 0.0, clampedMax));

            var direction = Math.Sign(rawDelta);
            _dragOriginY = _pressStartY + (direction * _dragThresholdPx);
            _startOffsetY = Math.Clamp(currentOffsetY, 0.0, clampedMax);
            _isDragging = true;
            startedDragging = true;
        }

        var unclamped = _startOffsetY - (pointerY - _dragOriginY);
        var nextOffset = Math.Clamp(unclamped, 0.0, clampedMax);

        if (unclamped != nextOffset)
        {
            _startOffsetY = nextOffset;
            _dragOriginY = pointerY;
        }

        return new DragScrollMoveResult(true, startedDragging, nextOffset);
    }

    public bool EndPress()
    {
        var wasDragging = _isDragging;
        Reset();
        return wasDragging;
    }

    public void Reset()
    {
        _isPointerDown = false;
        _isDragging = false;
        _pressStartY = 0.0;
        _dragOriginY = 0.0;
        _startOffsetY = 0.0;
    }
}
