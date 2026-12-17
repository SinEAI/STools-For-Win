using System.Collections.Generic;
using STools.Features.Touchpad;
using Xunit;

namespace STools.Rebuild.Tests;

/// <summary>三指拖动状态机：不需要真实触控板。</summary>
public class DragGestureTests
{
    private sealed class Recorder : IDragOutput
    {
        public List<string> Events { get; } = new();

        public bool AllowPress { get; set; } = true;

        public int X { get; private set; }

        public int Y { get; private set; }

        public bool Press()
        {
            if (!AllowPress) return false;
            Events.Add("down");
            return true;
        }

        public void Release() => Events.Add("up");

        public void Move(int dx, int dy)
        {
            X += dx;
            Y += dy;
        }
    }

    private static Contact[] Three(double x, double y) => new[]
    {
        new Contact(1, x, y), new Contact(2, x + 10, y), new Contact(3, x + 20, y),
    };

    [Fact]
    public void TapDoesNotClick()
    {
        var r = new Recorder();
        var g = new DragGesture(r);
        g.OnFrame(Three(10, 10), 0);
        g.OnFrame(Three(10.3, 10), 10); // 移动不足 1 mm
        g.OnFrame(new[] { new Contact(1, 10, 10) }, 20);
        Assert.Empty(r.Events);
    }

    [Fact]
    public void DragsWithCentroidAndReleases()
    {
        var r = new Recorder { };
        var g = new DragGesture(r) { PixelsPerMm = 10, LiftGraceMs = 0 };
        g.OnFrame(Three(10, 10), 0);
        g.OnFrame(Three(12, 10), 10);   // 超过阈值：按下并移动 20px
        g.OnFrame(Three(12, 13), 20);   // 再向下 30px
        g.OnFrame(new[] { new Contact(1, 0, 0) }, 30);
        Assert.Equal(new[] { "down", "up" }, r.Events);
        Assert.Equal(20, r.X);
        Assert.Equal(30, r.Y);
    }

    [Fact]
    public void FingerChangeReanchorsWithoutJump()
    {
        var r = new Recorder();
        var g = new DragGesture(r) { PixelsPerMm = 10 };
        g.OnFrame(Three(10, 10), 0);
        g.OnFrame(Three(12, 10), 10);
        var four = new List<Contact>(Three(12, 10)) { new Contact(4, 80, 80) }; // 第四根手指落下，质心大跳
        g.OnFrame(four, 20);
        Assert.Equal(20, r.X);
    }

    [Fact]
    public void LiftGraceContinuesDrag()
    {
        var r = new Recorder();
        var g = new DragGesture(r) { PixelsPerMm = 10, LiftGraceMs = 350 };
        g.OnFrame(Three(10, 10), 0);
        g.OnFrame(Three(12, 10), 10);
        g.OnFrame(System.Array.Empty<Contact>(), 20); // 抬起
        g.OnTick(200);                                 // 宽限期内
        g.OnFrame(Three(50, 50), 250);                 // 放回：重新锚定，不跳
        g.OnFrame(Three(51, 50), 260);
        g.OnFrame(System.Array.Empty<Contact>(), 270);
        g.OnTick(700);                                 // 宽限期过了才松开
        Assert.Equal(new[] { "down", "up" }, r.Events);
        Assert.Equal(30, r.X);
    }

    [Fact]
    public void FourFingersNeverStartsThreeFingerDrag()
    {
        var r = new Recorder();
        var g = new DragGesture(r) { Fingers = 3, PixelsPerMm = 10 };
        Contact[] four1 = [new(1, 10, 10), new(2, 20, 10), new(3, 30, 10), new(4, 40, 10)];
        Contact[] four2 = [new(1, 15, 10), new(2, 25, 10), new(3, 35, 10), new(4, 45, 10)];
        g.OnFrame(four1, 0);
        g.OnFrame(four2, 10);
        Assert.Empty(r.Events);
        Assert.False(g.IsDragging);
    }

    [Fact]
    public void OneFingerMoveDuringLiftGraceReleasesImmediately()
    {
        var r = new Recorder();
        var g = new DragGesture(r) { PixelsPerMm = 10, LiftGraceMs = 350, StartThresholdMm = 1.0 };
        g.OnFrame(Three(10, 10), 0);
        g.OnFrame(Three(12, 10), 10);
        g.OnFrame(System.Array.Empty<Contact>(), 20);
        Assert.True(g.IsLifted);
        g.OnFrame(new[] { new Contact(9, 10, 10) }, 30);
        Assert.True(g.IsLifted); // 刚放下单指不立即误断（兼容抬指交错帧）
        g.OnFrame(new[] { new Contact(9, 12.5, 10) }, 40); // 单指移动超过阈值：立刻释放左键
        Assert.False(g.IsDragging);
        Assert.Equal(new[] { "down", "up" }, r.Events);
    }

    [Fact]
    public void BlockedPressDoesNotEnterDraggingOrSendRelease()
    {
        var r = new Recorder { AllowPress = false };
        var g = new DragGesture(r) { PixelsPerMm = 10, LiftGraceMs = 0 };
        g.OnFrame(Three(10, 10), 0);
        g.OnFrame(Three(12, 10), 10);
        g.OnFrame(Three(14, 12), 20);
        g.OnFrame(System.Array.Empty<Contact>(), 30);
        Assert.Empty(r.Events);
        Assert.False(g.IsDragging);
        Assert.Equal(0, r.X);
        Assert.Equal(0, r.Y);
    }
}
