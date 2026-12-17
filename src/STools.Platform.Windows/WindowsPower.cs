using System.Runtime.InteropServices;

namespace STools.Platform.Windows;

public static class WindowsPower
{
    public static bool IsOnBattery => GetSystemPowerStatus(out var status) && status.ACLineStatus == 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
