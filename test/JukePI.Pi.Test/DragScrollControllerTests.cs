using JukePI.Pi.UI;
using Xunit;

namespace JukePI.Pi.Test;

public sealed class DragScrollControllerTests
{
    [Fact]
    public void UpdateMove_BelowThreshold_DoesNotStartDragAndEndPressReturnsFalse()
    {
        var controller = new DragScrollController();
        controller.BeginPress(pointerY: 200.0, currentOffsetY: 50.0);

        var move = controller.UpdateMove(pointerY: 189.0, currentOffsetY: 50.0, maxOffsetY: 400.0);

        Assert.False(move.IsDragging);
        Assert.False(move.StartedDragging);
        Assert.Equal(50.0, move.OffsetY);
        Assert.False(controller.EndPress());
        Assert.False(controller.IsPointerDown);
    }

    [Fact]
    public void UpdateMove_DragUpwardPastThreshold_ScrollsDownSmoothlyWithoutJump()
    {
        var controller = new DragScrollController();
        controller.BeginPress(pointerY: 300.0, currentOffsetY: 100.0);

        // Exactly at 12px threshold -> starts dragging at 0 extra delta (no jump)
        var start = controller.UpdateMove(pointerY: 288.0, currentOffsetY: 100.0, maxOffsetY: 400.0);
        Assert.True(start.IsDragging);
        Assert.True(start.StartedDragging);
        Assert.Equal(100.0, start.OffsetY);

        // Continue dragging upward by another 40px -> offset increases by 40px
        var cont = controller.UpdateMove(pointerY: 248.0, currentOffsetY: start.OffsetY, maxOffsetY: 400.0);
        Assert.True(cont.IsDragging);
        Assert.False(cont.StartedDragging);
        Assert.Equal(140.0, cont.OffsetY);

        Assert.True(controller.EndPress());
        Assert.False(controller.IsPointerDown);
        Assert.False(controller.IsDragging);
    }

    [Fact]
    public void UpdateMove_DragDownwardFastFirstMove_ScrollsByExcessPastThreshold()
    {
        var controller = new DragScrollController();
        controller.BeginPress(pointerY: 100.0, currentOffsetY: 200.0);

        // Moved +32px downward in one step; 12px consumed by threshold => 20px scroll up
        var move = controller.UpdateMove(pointerY: 132.0, currentOffsetY: 200.0, maxOffsetY: 400.0);

        Assert.True(move.IsDragging);
        Assert.True(move.StartedDragging);
        Assert.Equal(180.0, move.OffsetY);

        var cont = controller.UpdateMove(pointerY: 162.0, currentOffsetY: move.OffsetY, maxOffsetY: 400.0);
        Assert.True(cont.IsDragging);
        Assert.False(cont.StartedDragging);
        Assert.Equal(150.0, cont.OffsetY);
    }

    [Fact]
    public void UpdateMove_ClampsAtBoundariesAndReversesWithoutDeadzone()
    {
        var controller = new DragScrollController();
        controller.BeginPress(pointerY: 200.0, currentOffsetY: 10.0);

        // Drag downward past top (0.0) by a lot
        var hitTop = controller.UpdateMove(pointerY: 260.0, currentOffsetY: 10.0, maxOffsetY: 100.0);
        Assert.True(hitTop.IsDragging);
        Assert.Equal(0.0, hitTop.OffsetY);

        // Immediately reverse upward by 15px -> should scroll down by 15px with zero deadzone
        var reverseFromTop = controller.UpdateMove(pointerY: 245.0, currentOffsetY: hitTop.OffsetY, maxOffsetY: 100.0);
        Assert.Equal(15.0, reverseFromTop.OffsetY);

        // Drag upward past bottom (100.0)
        var hitBottom = controller.UpdateMove(pointerY: 50.0, currentOffsetY: reverseFromTop.OffsetY, maxOffsetY: 100.0);
        Assert.Equal(100.0, hitBottom.OffsetY);

        // Immediately reverse downward by 25px -> should scroll up by 25px with zero deadzone
        var reverseFromBottom = controller.UpdateMove(pointerY: 75.0, currentOffsetY: hitBottom.OffsetY, maxOffsetY: 100.0);
        Assert.Equal(75.0, reverseFromBottom.OffsetY);
    }

    [Fact]
    public void UpdateMove_NonScrollableList_NeverEntersDragMode()
    {
        var controller = new DragScrollController();
        controller.BeginPress(pointerY: 200.0, currentOffsetY: 0.0);

        var move = controller.UpdateMove(pointerY: 50.0, currentOffsetY: 0.0, maxOffsetY: 0.0);

        Assert.False(move.IsDragging);
        Assert.False(move.StartedDragging);
        Assert.Equal(0.0, move.OffsetY);
        Assert.False(controller.EndPress());
    }

    [Fact]
    public void Reset_ClearsActivePressAndDragState()
    {
        var controller = new DragScrollController();
        controller.BeginPress(pointerY: 200.0, currentOffsetY: 50.0);
        controller.UpdateMove(pointerY: 150.0, currentOffsetY: 50.0, maxOffsetY: 300.0);

        Assert.True(controller.IsPointerDown);
        Assert.True(controller.IsDragging);

        controller.Reset();

        Assert.False(controller.IsPointerDown);
        Assert.False(controller.IsDragging);
    }
}
