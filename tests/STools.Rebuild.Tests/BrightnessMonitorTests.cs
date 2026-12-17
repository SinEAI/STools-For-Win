using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using STools.Features.Brightness;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class BrightnessMonitorTests
{
    [Fact]
    public async Task FailedOrThrowingWriteRollsBackTargetBrightnessAndNotifies()
    {
        var failedFalse = new TaskCompletionSource<BrightnessMonitor>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var monitor1 = new BrightnessMonitor("m1", "Built-in", @"\\.\DISPLAY1")
        {
            WriteOverride = _ => false
        };
        monitor1.UseWmi("inst-1", 50);
        monitor1.WriteFailed += m => failedFalse.TrySetResult(m);

        monitor1.RequestBrightness(80);
        var notified1 = await failedFalse.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(monitor1, notified1);
        Assert.Equal(50, monitor1.Brightness);
        Assert.Equal(50, monitor1.TargetBrightness);

        var failedThrow = new TaskCompletionSource<BrightnessMonitor>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var monitor2 = new BrightnessMonitor("m2", "External", @"\\.\DISPLAY2")
        {
            WriteOverride = _ => throw new IOException("ddcci fail")
        };
        monitor2.UseWmi("inst-2", 50);
        monitor2.WriteFailed += m => failedThrow.TrySetResult(m);

        monitor2.RequestBrightness(75);
        var notified2 = await failedThrow.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Same(monitor2, notified2);
        Assert.Equal(50, monitor2.Brightness);
        Assert.Equal(50, monitor2.TargetBrightness);
    }

    [Fact]
    public async Task NewerQueuedRequestIsNotClobberedByEarlierWriteFailure()
    {
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int writeFailedCount = 0;

        using var monitor = new BrightnessMonitor("m3", "External", @"\\.\DISPLAY3")
        {
            WriteOverride = value =>
            {
                if (value == 80)
                {
                    firstStarted.TrySetResult();
                    releaseFirst.Task.GetAwaiter().GetResult();
                    return false;
                }
                return value == 90;
            }
        };
        monitor.UseWmi("inst-3", 50);
        monitor.WriteFailed += _ => Interlocked.Increment(ref writeFailedCount);
        monitor.BrightnessChanged += m => changed.TrySetResult(m.Brightness);

        monitor.RequestBrightness(80);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        monitor.RequestBrightness(90);
        Assert.Equal(90, monitor.TargetBrightness);
        releaseFirst.TrySetResult();

        int finalBrightness = await changed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(90, finalBrightness);
        Assert.Equal(90, monitor.Brightness);
        Assert.Equal(90, monitor.TargetBrightness);
        Assert.Equal(0, Volatile.Read(ref writeFailedCount));
    }
}
