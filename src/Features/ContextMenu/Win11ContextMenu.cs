using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using static STools.Features.ContextMenu.RegistryNative;

namespace STools.Features.ContextMenu;

/// <summary>
/// Windows 11 经典右键菜单一键切换（纯 HKCU 键，免管理员权限，可随时无损切回 Win11 默认精简菜单）。
/// </summary>
public static class Win11ContextMenu
{
    private const string ClsidKeyPath = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
    private const string InprocSubKeyPath = ClsidKeyPath + @"\InprocServer32";

    public static bool IsWindows11 => Environment.OSVersion.Version.Build >= 22000;

    public static bool IsClassicEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InprocSubKeyPath, writable: false);
            return key != null && key.GetValue(null) is string s && s.Length == 0;
        }
        catch
        {
            return false;
        }
    }

    public static void SetClassicEnabled(bool classic)
    {
        if (classic)
        {
            using var key = Registry.CurrentUser.CreateSubKey(InprocSubKeyPath, writable: true)
                ?? throw new IOException("无法写入当前用户右键菜单样式注册表项。");
            key.SetValue(null, "", RegistryValueKind.String);
        }
        else
        {
            Registry.CurrentUser.DeleteSubKeyTree(ClsidKeyPath, throwOnMissingSubKey: false);
        }
        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>优雅重启资源管理器（仅在用户主动确认时调用），使 Win11 菜单样式立即生效而无需注销。</summary>
    public static Task RestartExplorerAsync() => Task.Run(() =>
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("explorer"))
            {
                using (p)
                {
                    try { p.Kill(); p.WaitForExit(3000); } catch { }
                }
            }
            for (int i = 0; i < 8; i++)
            {
                Thread.Sleep(100);
                if (Process.GetProcessesByName("explorer").Length > 0)
                    return;
            }
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var explorerExe = Path.Combine(winDir, "explorer.exe");
            Process.Start(new ProcessStartInfo(explorerExe) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            throw new IOException("重启资源管理器失败：" + ex.Message, ex);
        }
    });
}
