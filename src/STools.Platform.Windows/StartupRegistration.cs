using Microsoft.Win32;
using STools.Contracts;

namespace STools.Platform.Windows;

public static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    public static bool CanManage => AppPaths.UsesDefaultDataRoot && Environment.ProcessPath != null;
    private static string CommandLine => $"\"{Environment.ProcessPath}\" --tray";

    public static bool IsEnabled
    {
        get
        {
            if (!CanManage) return false;
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            if (!string.Equals(key?.GetValue("STools") as string, CommandLine, StringComparison.OrdinalIgnoreCase))
                return false;
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            if (approved?.GetValue("STools") is byte[] bytes && bytes.Length >= 1 && (bytes[0] & 0x01) != 0)
                return false; // Disabled via Windows Task Manager StartupApproved override
            return true;
        }
    }

    public static void Set(bool enabled)
    {
        if (!CanManage) throw new InvalidOperationException("开机自启由使用默认数据目录的实例管理。");
        if (enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            key.SetValue("STools", CommandLine);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (!string.Equals(key?.GetValue("STools") as string, CommandLine, StringComparison.OrdinalIgnoreCase))
                return;
            key!.DeleteValue("STools", false);
        }
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        approved?.DeleteValue("STools", false);
    }
}
