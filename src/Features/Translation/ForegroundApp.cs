using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace STools.Features.Translation;

public static class ForegroundApp
{
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    public static string Name()
    {
        try
        {
            uint pid;
            GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            if (pid == 0 || pid == Process.GetCurrentProcess().Id) return null;
            using var p = Process.GetProcessById((int)pid);
            try
            {
                var vi = p.MainModule.FileVersionInfo;
                if (!string.IsNullOrEmpty(vi.FileDescription)) return vi.FileDescription.Trim();
                if (!string.IsNullOrEmpty(vi.ProductName)) return vi.ProductName.Trim();
            }
            catch { } // 商店应用、管理员进程可能读不到模块信息
            return p.ProcessName;
        }
        catch { return null; }
    }
}

// ---------------- 翻译模式 ----------------
// 基础：Bing / AI 文字翻译（只发文字，按原意翻译）
// 增强（设置里的两个开关）：
//   截图开关 → DeepSeek 截图（文字 + 截图）
//   意译开关 → DeepSeek 文字意译（只发文字，用简单的中文意译）
//   两个都开 → 再加 DeepSeek 截图意译（文字 + 截图，意译）
