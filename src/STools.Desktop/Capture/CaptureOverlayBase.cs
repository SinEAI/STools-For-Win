using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using STools.Ai;
using STools.Contracts;
using STools.Desktop.NativeUi;
using STools.Features.Translation;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>Zero-copy 32bpp DIB section surface for 1:1 physical-pixel flicker-free Win32 rendering.</summary>
internal sealed class DibSurface : IDisposable
{
    public int Width => Canvas.Width;
    public int Height => Canvas.Height;
    public nint MemoryDc => Canvas.MemoryDc;
    public Bitmap Canvas { get; }

    public DibSurface(int width, int height)
    {
        Canvas = new Bitmap(Math.Max(1, width), Math.Max(1, height));
    }

    public void BlitTo(nint targetDc, Rectangle clip)
    {
        int x = Math.Max(0, clip.X), y = Math.Max(0, clip.Y);
        int w = Math.Min(Width - x, clip.Width), h = Math.Min(Height - y, clip.Height);
        if (w > 0 && h > 0)
            BitBlt(targetDc, x, y, w, h, MemoryDc, x, y, 0x00CC0020);
    }

    public void Dispose() => Canvas.Dispose();

    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, int rop);
}

internal abstract class NativeOverlayWindowBase : IDisposable
{
    private const string WindowClassName = "SinE.STools.PixelOverlay.v5";
    protected const uint WS_POPUP = 0x80000000;
    protected const uint WS_EX_TOPMOST = 0x00000008;
    protected const uint WS_EX_TOOLWINDOW = 0x00000080;
    protected const uint WS_EX_NOACTIVATE = 0x08000000;

    protected const int WM_DESTROY = 0x0002;
    protected const int WM_KILLFOCUS = 0x0008;
    protected const int WM_PAINT = 0x000F;
    protected const int WM_ERASEBKGND = 0x0014;
    protected const int WM_CANCELMODE = 0x001F;
    protected const int WM_SETCURSOR = 0x0020;
    protected const int WM_MOUSEACTIVATE = 0x0021;
    protected const int WM_KEYDOWN = 0x0100;
    protected const int WM_KEYUP = 0x0101;
    protected const int WM_MOUSEMOVE = 0x0200;
    protected const int WM_LBUTTONDOWN = 0x0201;
    protected const int WM_LBUTTONUP = 0x0202;
    protected const int WM_RBUTTONDOWN = 0x0204;
    protected const int WM_RBUTTONUP = 0x0205;
    protected const int WM_CAPTURECHANGED = 0x0215;
    protected const int WM_MOUSELEAVE = 0x02A3;

    private static readonly ConcurrentDictionary<nint, NativeOverlayWindowBase> Windows = new();
    private static readonly WndProc SharedProc = StaticWndProc;
    private static readonly Lazy<ushort> RegisteredClass = new(() =>
    {
        var wc = new WndClassW
        {
            Style = 0,
            LpfnWndProc = SharedProc,
            HInstance = GetModuleHandle(null),
            LpszClassName = WindowClassName
        };
        ushort atom = RegisterClassW(ref wc);
        if (atom == 0 && Marshal.GetLastWin32Error() != 1410)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return atom;
    });

    public nint Handle { get; private set; }
    public bool IsClosed { get; private set; }
    protected DibSurface Surface { get; private set; }
    protected nint CursorHandle { get; set; }

    protected NativeOverlayWindowBase(Rectangle bounds, nint cursor, bool noActivate = false, nint ownerHwnd = 0)
    {
        _ = RegisteredClass.Value;
        CursorHandle = cursor;
        Surface = new DibSurface(bounds.Width, bounds.Height);
        uint exStyle = WS_EX_TOPMOST | WS_EX_TOOLWINDOW | (noActivate ? WS_EX_NOACTIVATE : 0u);
        Handle = CreateWindowExW(
            exStyle,
            WindowClassName,
            "STools Overlay",
            WS_POPUP,
            bounds.X,
            bounds.Y,
            bounds.Width,
            bounds.Height,
            ownerHwnd,
            0,
            GetModuleHandle(null),
            0);
        if (Handle == 0)
        {
            Surface.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        // Disable DWM pop/fade animation and Windows 11 rounded corner clipping for crisp 1:1 pixel alignment!
        int disableTransitions = 1;
        _ = DwmSetWindowAttribute(Handle, 3 /* DWMWA_TRANSITIONS_FORCEDISABLED */, ref disableTransitions, 4);
        int doNotRound = 1; // DWMWCP_DONOTROUND
        _ = DwmSetWindowAttribute(Handle, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref doNotRound, 4);

        Windows[Handle] = this;
    }

    protected void ResizeSurface(int width, int height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (Surface.Width == width && Surface.Height == height) return;
        var next = new DibSurface(width, height);
        var old = Surface;
        Surface = next;
        old.Dispose();
    }

    protected void ActivateForKeys()
    {
        if (IsClosed || Handle == 0) return;
        SetForegroundWindow(Handle);
        SetFocus(Handle);
    }

    protected void ShowAndActivate()
    {
        if (IsClosed || Handle == 0) return;
        ShowWindow(Handle, 5 /* SW_SHOW */);
        SetForegroundWindow(Handle);
        SetFocus(Handle);
    }

    protected void ShowWithoutActivate()
    {
        if (IsClosed || Handle == 0) return;
        ShowWindow(Handle, 4 /* SW_SHOWNOACTIVATE */);
    }

    protected void HideWindow()
    {
        if (IsClosed || Handle == 0) return;
        ShowWindow(Handle, 0 /* SW_HIDE */);
    }

    protected void Invalidate(Rectangle? dirty = null)
    {
        if (IsClosed || Handle == 0) return;
        if (dirty is { } r)
        {
            var nr = new NativeRect { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
            InvalidateRect(Handle, ref nr, false);
        }
        else
        {
            InvalidateRectPtr(Handle, 0, false);
        }
    }

    public void Close() => CloseCore(destroyWindow: true);

    private void CloseCore(bool destroyWindow)
    {
        if (IsClosed) return;
        IsClosed = true;
        var h = Handle;
        Handle = 0;
        if (h != 0)
        {
            Windows.TryRemove(h, out _);
            if (destroyWindow) DestroyWindow(h);
        }
        try { OnDisposed(); }
        finally { Surface.Dispose(); }
    }

    public void Dispose() => Close();

    protected virtual void OnDisposed() { }

    protected virtual void OnBeforePaint() { }

    protected virtual nint HandleMessage(nint hwnd, int msg, nint wp, nint lp)
    {
        switch (msg)
        {
            case Win32.WM_CLOSE:
                Close();
                return 0;
            case Win32.WM_NCDESTROY:
                // The HWND may be destroyed directly without a preceding WM_CLOSE.
                CloseCore(destroyWindow: false);
                break;
            case WM_ERASEBKGND:
                return 1; // Never erase background -> zero flicker!
            case WM_SETCURSOR:
                if (((int)lp & 0xFFFF) == 1 && CursorHandle != 0)
                {
                    SetCursor(CursorHandle);
                    return 1;
                }
                break;
            case WM_PAINT:
                OnBeforePaint();
                nint hdc = BeginPaint(hwnd, out var ps);
                try
                {
                    Surface.BlitTo(hdc, Rectangle.FromLTRB(ps.Paint.Left, ps.Paint.Top, ps.Paint.Right, ps.Paint.Bottom));
                }
                finally { EndPaint(hwnd, ref ps); }
                return 0;
        }
        return DefWindowProcW(hwnd, (uint)msg, wp, lp);
    }

    private static nint StaticWndProc(nint hwnd, uint msg, nint wp, nint lp)
    {
        try
        {
            return Windows.TryGetValue(hwnd, out var instance)
                ? instance.HandleMessage(hwnd, (int)msg, wp, lp)
                : DefWindowProcW(hwnd, msg, wp, lp);
        }
        catch (Exception ex)
        {
            Logger.For("Translation").Error("翻译浮窗消息处理异常", ex);
            return DefWindowProcW(hwnd, msg, wp, lp);
        }
    }

    protected static Point UnpackPoint(nint lp) =>
        new((short)(lp.ToInt64() & 0xFFFF), (short)((lp.ToInt64() >> 16) & 0xFFFF));

    private delegate nint WndProc(nint hwnd, uint msg, nint wp, nint lp);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassW
    {
        public uint Style;
        public WndProc LpfnWndProc;
        public int CbClsExtra, CbWndExtra;
        public nint HInstance, HIcon, HCursor, HbrBackground;
        public string? LpszMenuName;
        public string LpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    protected struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public nint Hdc;
        public int Erase;
        public NativeRect Paint;
        public int Restore, IncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Reserved;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(ref WndClassW wc);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")] protected static extern nint LoadCursorW(nint inst, nint name);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll")] private static extern nint BeginPaint(nint hwnd, out PaintStruct ps);
    [DllImport("user32.dll")] private static extern bool EndPaint(nint hwnd, ref PaintStruct ps);
    [DllImport("user32.dll")] private static extern bool InvalidateRect(nint hwnd, ref NativeRect rect, bool erase);
    [DllImport("user32.dll", EntryPoint = "InvalidateRect")] private static extern bool InvalidateRectPtr(nint hwnd, nint rect, bool erase);
    [DllImport("user32.dll")] protected static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] protected static extern bool ReleaseCapture();
    [DllImport("user32.dll")] protected static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] protected static extern short GetKeyState(int vKey);
    [DllImport("user32.dll")] protected static extern uint GetDoubleClickTime();
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int attrValue, int attrSize);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
}
