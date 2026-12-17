using System;
using System.Runtime.InteropServices;
using System.Threading;
using STools.Platform.Windows;

namespace STools.Features.Search
{
    public static class IndexMaintenance
    {
        public static volatile bool SearchVisible;
        public static bool CanMaintain
        {
            get
            {
                if (SearchVisible || WindowsPower.IsOnBattery) return false;
                var info = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
                return GetLastInputInfo(ref info) && unchecked((uint)Environment.TickCount - info.Time) >= 60000;
            }
        }
        public static void WaitForIdle(CancellationToken token)
        {
            while (!CanMaintain) { if (token.WaitHandle.WaitOne(2000)) token.ThrowIfCancellationRequested(); }
        }
        public static void SetWorkerBackground() { SetPriorityClass(GetCurrentProcess(), 0x00100000); }
        public sealed class BackgroundThread : IDisposable
        {
            private readonly bool entered;
            public BackgroundThread() { entered = SetThreadPriority(GetCurrentThread(), 0x00010000); }
            public void Dispose() { if (entered) SetThreadPriority(GetCurrentThread(), 0x00020000); }
        }
        [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Time; }
        [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] private static extern bool SetThreadPriority(IntPtr thread, int priority);
        [DllImport("kernel32.dll")] private static extern bool SetPriorityClass(IntPtr process, uint priority);
    }

    // The timer is an adaptive fallback, not a directory traversal schedule.
    public sealed class NtfsUpdateSchedule
    {
        private int quietRounds;
        public int DelayMilliseconds(bool visible)
        {
            if (visible) return 2000;
            return quietRounds >= 4 ? 30000 : quietRounds >= 2 ? 10000 : 5000;
        }
        public void Observe(bool nameChanges) { quietRounds = nameChanges ? 0 : Math.Min(quietRounds + 1, 10); }
        public void Wake() { quietRounds = 0; }
    }
}

