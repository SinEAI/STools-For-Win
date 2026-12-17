using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

namespace STools.Platform.Windows;

public static class DesktopCapture
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;

    public static void ShowStartupError(string message) => MessageBox(0, message, "STools", 0x10);

    public static Rectangle VirtualBounds => new(
        GetSystemMetrics(SM_XVIRTUALSCREEN),
        GetSystemMetrics(SM_YVIRTUALSCREEN),
        Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)),
        Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN)));

    public static Rectangle ActiveBounds => GetMonitorRects(MonitorFromWindow(Foreground(), MONITOR_DEFAULTTONEAREST)).Bounds;

    public static Rectangle ActiveWorkArea => GetMonitorRects(MonitorFromWindow(Foreground(), MONITOR_DEFAULTTONEAREST)).Work;

    public static Rectangle BoundsForPoint(Point pt) => GetMonitorRects(MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST)).Bounds;

    public static Rectangle WorkAreaForPoint(Point pt) => GetMonitorRects(MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST)).Work;

    public static Rectangle BoundsForWindow(nint hwnd) => GetMonitorRects(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)).Bounds;

    public static Rectangle WorkAreaForWindow(nint hwnd) => GetMonitorRects(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)).Work;

    public static uint GetDpiForMonitorOfWindow(nint hwnd) => GetDpiForMonitorHandle(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST), hwnd);

    public static uint GetDpiForActiveMonitor() => GetDpiForMonitorOfWindow(Foreground());

    public static uint GetDpiForRect(Rectangle area)
    {
        var rc = new NativeRect { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom };
        return GetDpiForMonitorHandle(MonitorFromRect(ref rc, MONITOR_DEFAULTTONEAREST), 0);
    }

    public static bool IsCurrentProcessWindow(nint hwnd)
    {
        if (hwnd == 0) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static uint GetDpiForMonitorHandle(nint monitor, nint fallbackHwnd)
    {
        if (monitor != 0)
        {
            try
            {
                if (GetDpiForMonitor(monitor, 0 /* MDT_EFFECTIVE_DPI */, out uint dpiX, out _) == 0 && dpiX >= 72)
                    return dpiX;
            }
            catch { }
        }
        if (fallbackHwnd != 0)
        {
            uint d = GetDpiForWindow(fallbackHwnd);
            if (d >= 72) return d;
        }
        return 96;
    }

    public static Rectangle WorkArea(Rectangle area)
    {
        var rc = new NativeRect { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom };
        return GetMonitorRects(MonitorFromRect(ref rc, MONITOR_DEFAULTTONEAREST)).Work;
    }

    public static Point CursorPosition
    {
        get
        {
            GetCursorPos(out var point);
            return point;
        }
    }

    public static NativeBitmap Capture(Rectangle area)
    {
        int w = Math.Max(1, area.Width), h = Math.Max(1, area.Height);
        var image = new NativeBitmap(w, h);
        try
        {
            nint screenDc = GetDC(0);
            try
            {
                CopyScreenPixels(screenDc, image.MemoryDc, new Rectangle(area.Location, image.Size));
            }
            finally
            {
                if (screenDc != 0) ReleaseDC(0, screenDc);
            }
            image.ForceOpaqueAlpha();
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal static void CopyScreenPixels(nint screenDc, nint destination, Rectangle area)
    {
        if (screenDc == 0)
            throw new InvalidOperationException("当前桌面不可用，无法截取屏幕。");
        if (!BitBlt(destination, 0, 0, area.Width, area.Height, screenDc, area.Left, area.Top, SRCCOPY | CAPTUREBLT))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取屏幕像素，请确认桌面可用后重试。");
    }

    public static void RestoreForeground(nint window)
    {
        if (window != 0 && IsWindow(window)) SetForegroundWindow(window);
    }

    private static (Rectangle Bounds, Rectangle Work) GetMonitorRects(nint monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor != 0 && GetMonitorInfo(monitor, ref info))
        {
            return (info.Monitor.ToRectangle(), info.Work.ToRectangle());
        }
        var fallback = VirtualBounds;
        return (fallback, fallback);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int MessageBox(nint owner, string text, string title, uint flags);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point pt, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(nint destDc, int x, int y, int w, int h, nint srcDc, int sx, int sy, int rop);
    [DllImport("user32.dll", EntryPoint = "GetForegroundWindow")] public static extern nint Foreground();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
