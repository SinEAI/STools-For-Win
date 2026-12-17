using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

namespace STools.Desktop.NativeUi;

/// <summary>Top-down 32bpp PARGB DIB backing store supporting both UpdateLayeredWindow and opaque BitBlt.</summary>
internal sealed class LayeredDib : IDisposable
{
    public int Width => Canvas?.Width ?? 0;
    public int Height => Canvas?.Height ?? 0;
    public nint MemoryDc => Canvas?.MemoryDc ?? 0;
    public Bitmap Canvas { get; private set; } = null!;
    public nint Bits => Canvas?.Bits ?? 0;
    private PopupShadow? _popupShadow;
    private LayeredDib? _cardDib;

    private sealed record PopupShadow(RectangleF Frame, float Radius, float Spread, float Offset, int Alpha, Rectangle Interior, uint[] Pixels);

    public LayeredDib(int width, int height)
    {
        Allocate(width, height);
    }

    public void EnsureSize(int width, int height)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        if (Canvas != null && !Canvas.IsDisposed && w == Width && h == Height && MemoryDc != 0) return;
        Free();
        Allocate(w, h);
    }

    private void Allocate(int width, int height)
    {
        Canvas = new Bitmap(Math.Max(1, width), Math.Max(1, height));
    }

    public void ClearTransparent() => Canvas?.ClearTransparent();

    public void ForceOpaqueAlpha() => Canvas?.ForceOpaqueAlpha();

    public void PaintPopupCard(Graphics graphics, RectangleF frame, float scale, NativeTheme theme, Action<Graphics> paintContent,
        float cornerRadius = 0f, float shadowSpread = 10f, float shadowOffset = 3.5f, nint monitorHwnd = 0)
    {
        if (cornerRadius <= 0.01f)
        {
            var snapped = new RectangleF(MathF.Round(frame.X), MathF.Round(frame.Y), MathF.Round(frame.Width), MathF.Round(frame.Height));
            NativeDraw.DrawContactShadow(graphics, theme, snapped, scale, offsetDip: shadowOffset);
            PaintOpaqueCard(graphics, snapped, 0f, theme.BgElevated, theme.HighContrast ? theme.BorderStrong : theme.BorderControl, paintContent, monitorHwnd: monitorHwnd);
            return;
        }
        float radius = cornerRadius * scale;
        float spread = shadowSpread * scale;
        float offset = shadowOffset * scale;
        if (_popupShadow is { } shadow && shadow.Frame == frame && shadow.Radius == radius &&
            shadow.Spread == spread && shadow.Offset == offset && shadow.Alpha == theme.ShadowAlpha)
        {
            CopyShadowBands(shadow, restore: true);
        }
        else
        {
            // This inset is fully covered by the opaque card, including at fractional DPI.
            int inset = (int)MathF.Ceiling(radius) + 2;
            var interior = Rectangle.Intersect(new Rectangle(0, 0, Width, Height),
                Rectangle.Inflate(Rectangle.FromLTRB((int)MathF.Ceiling(frame.Left), (int)MathF.Ceiling(frame.Top),
                    (int)MathF.Floor(frame.Right), (int)MathF.Floor(frame.Bottom)), -inset, -inset));
            if (interior.Width <= 0 || interior.Height <= 0) interior = Rectangle.Empty;

            var state = graphics.Save();
            if (!interior.IsEmpty) graphics.ExcludeClip(interior);
            NativeDraw.DrawSoftShadow(graphics, frame, radius, spread, offset, theme.ShadowAlpha);
            graphics.Restore(state);
            graphics.Flush();
            _popupShadow = new PopupShadow(frame, radius, spread, offset, theme.ShadowAlpha, interior,
                new uint[checked(Width * Height - interior.Width * interior.Height)]);
            CopyShadowBands(_popupShadow, restore: false);
        }
        PaintOpaqueCard(graphics, frame, radius, theme.Surface, theme.PopupBorder, paintContent, theme.InnerHighlight, monitorHwnd: monitorHwnd);
    }

    private unsafe void CopyShadowBands(PopupShadow shadow, bool restore)
    {
        var interior = shadow.Interior;
        int offset = 0;
        for (int y = 0; y < Height; y++)
        {
            if (y < interior.Top || y >= interior.Bottom)
            {
                CopySpan(y, 0, Width);
                continue;
            }
            CopySpan(y, 0, interior.Left);
            CopySpan(y, interior.Right, Width - interior.Right);
        }

        void CopySpan(int y, int x, int count)
        {
            var surface = new Span<uint>((uint*)Bits + y * Width + x, count);
            var cached = shadow.Pixels.AsSpan(offset, count);
            if (restore) cached.CopyTo(surface);
            else surface.CopyTo(cached);
            offset += count;
        }
    }

    /// <summary>
    /// Composites an opaque card onto a layered window using its rounded alpha mask.
    /// </summary>
    public unsafe void PaintOpaqueCard(
        Graphics layeredG,
        RectangleF frame,
        float radius,
        Color fillColor,
        Color borderColor,
        Action<Graphics> paintContent,
        Color? innerHighlight = null,
        bool useDirect2D = true,
        nint monitorHwnd = 0)
    {
        int x0 = Math.Clamp((int)MathF.Floor(frame.X), 0, Width);
        int y0 = Math.Clamp((int)MathF.Floor(frame.Y), 0, Height);
        int x1 = Math.Clamp((int)MathF.Ceiling(frame.Right), 0, Width);
        int y1 = Math.Clamp((int)MathF.Ceiling(frame.Bottom), 0, Height);
        int cw = x1 - x0;
        int ch = y1 - y0;
        if (cw <= 0 || ch <= 0 || Bits == 0) return;

        // 1. Paint smooth anti-aliased card silhouette mask onto layeredG first, then flush before binding _cardDib to D2D
        NativeDraw.FillRoundRect(layeredG, frame, radius, fillColor);
        layeredG.Flush();

        // Render the card interior against its solid background.
        if (_cardDib == null || _cardDib.Width != cw || _cardDib.Height != ch)
        {
            _cardDib?.Dispose();
            _cardDib = new LayeredDib(cw, ch);
        }
        using (var cg = Graphics.FromImage(_cardDib.Canvas))
        {
            bool d2d = useDirect2D && DirectWriteText.BeginFrame(_cardDib.MemoryDc, cw, ch, -x0, -y0, monitorHwnd: monitorHwnd);
            try
            {
                if (d2d)
                {
                    DirectWriteText.FrameClear(fillColor);
                    paintContent(cg);
                }
                else
                {
                    cg.Clear(fillColor);
                    NativeDraw.ConfigureGraphics(cg);
                    cg.TranslateTransform(-x0, -y0);
                    paintContent(cg);
                    cg.ResetTransform();
                }
            }
            finally
            {
                if (d2d) DirectWriteText.EndFrame();
            }
        }

        layeredG.Flush();

        // Copy pixels without resampling, preserving the card mask.
        byte* dstBase = (byte*)Bits;
        byte* srcBase = (byte*)_cardDib.Bits;
        int srcStride = cw * 4;
        for (int y = 0; y < ch; y++)
        {
            uint* dstRow = (uint*)(dstBase + (y0 + y) * Width * 4) + x0;
            uint* srcRow = (uint*)(srcBase + y * srcStride);
            for (int x = 0; x < cw; x++)
            {
                uint d = dstRow[x];
                uint a = d >> 24;
                if (a == 255)
                {
                    dstRow[x] = 0xFF000000u | (srcRow[x] & 0x00FFFFFFu);
                }
                else if (a > 128)
                {
                    uint s = srcRow[x];
                    uint sr = (((s >> 16) & 0xFF) * a + 127) / 255;
                    uint sg = (((s >> 8) & 0xFF) * a + 127) / 255;
                    uint sb = ((s & 0xFF) * a + 127) / 255;
                    dstRow[x] = (a << 24) | (sr << 16) | (sg << 8) | sb;
                }
            }
        }

        // 4. Crisp 1px outer border (plus subtle dark inner rim) on top
        if (innerHighlight is { A: > 0 } hi)
            NativeDraw.StrokeRoundRect(layeredG, RectangleF.Inflate(frame, -1f, -1f), Math.Max(0f, radius - 1f), hi, 1f);
        NativeDraw.StrokeRoundRect(layeredG, frame, radius, borderColor, 1f);
        layeredG.Flush();
    }

    public void PresentImmediate(nint hwnd)
    {
        if (hwnd == 0 || MemoryDc == 0) return;
        nint hdc = Win32.GetDC(hwnd);
        if (hdc == 0) return;
        try
        {
            BlitTo(hdc);
            Win32.ValidateRect(hwnd, 0);
        }
        finally { Win32.ReleaseDC(hwnd, hdc); }
    }

    public void PresentLayered(nint hwnd, int screenX, int screenY, byte masterAlpha = 255)
    {
        nint screenDc = Win32.GetDC(0);
        try
        {
            var ptDst = new Win32.POINT { X = screenX, Y = screenY };
            var ptSrc = new Win32.POINT { X = 0, Y = 0 };
            var sz = new Win32.SIZE { CX = Width, CY = Height };
            var blend = new Win32.BLENDFUNCTION
            {
                BlendOp = 0, // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = masterAlpha,
                AlphaFormat = 1 // AC_SRC_ALPHA
            };
            Win32.UpdateLayeredWindow(hwnd, screenDc, ref ptDst, ref sz, MemoryDc, ref ptSrc, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        finally
        {
            Win32.ReleaseDC(0, screenDc);
        }
    }

    public void BlitTo(nint targetDc, int x = 0, int y = 0, int w = -1, int h = -1)
    {
        int bw = w < 0 ? Width : Math.Min(w, Width - x);
        int bh = h < 0 ? Height : Math.Min(h, Height - y);
        if (bw > 0 && bh > 0)
            Win32.BitBlt(targetDc, x, y, bw, bh, MemoryDc, x, y, 0x00CC0020);
    }

    private void Free()
    {
        _popupShadow = null;
        _cardDib?.Dispose();
        _cardDib = null;
        try { Canvas?.Dispose(); } catch { }
        Canvas = null!;
    }

    public void Dispose() => Free();
}

internal static class Win32
{
    public const uint WS_POPUP = 0x80000000;
    public const uint WS_OVERLAPPED = 0x00000000;
    public const uint WS_CAPTION = 0x00C00000;
    public const uint WS_SYSMENU = 0x00080000;
    public const uint WS_THICKFRAME = 0x00040000;
    public const uint WS_MINIMIZEBOX = 0x00020000;
    public const uint WS_MAXIMIZEBOX = 0x00010000;
    public const uint WS_CLIPCHILDREN = 0x02000000;
    public const uint WS_OVERLAPPEDWINDOW = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX;

    public const uint WS_EX_TOPMOST = 0x00000008;
    public const uint WS_EX_ACCEPTFILES = 0x00000010;
    public const uint WS_EX_TRANSPARENT = 0x00000020;
    public const uint WS_EX_TOOLWINDOW = 0x00000080;
    public const uint WS_EX_APPWINDOW = 0x00040000;
    public const uint WS_EX_LAYERED = 0x00080000;
    public const uint WS_EX_NOACTIVATE = 0x08000000;

    public const uint CS_HREDRAW = 0x0002;
    public const uint CS_VREDRAW = 0x0001;
    public const uint CS_DBLCLKS = 0x0008;

    public const int WM_DESTROY = 0x0002;
    public const int WM_MOVE = 0x0003;
    public const int WM_SIZE = 0x0005;
    public const int WM_ACTIVATE = 0x0006;
    public const int WM_SETFOCUS = 0x0007;
    public const int WM_KILLFOCUS = 0x0008;
    public const int WM_PAINT = 0x000F;
    public const int WM_CLOSE = 0x0010;
    public const int WM_ERASEBKGND = 0x0014;
    public const int WM_SETTINGCHANGE = 0x001A;
    public const int WM_SETCURSOR = 0x0020;
    public const int WM_GETMINMAXINFO = 0x0024;
    public const int WM_NCCALCSIZE = 0x0083;
    public const int WM_NCHITTEST = 0x0084;
    public const int WM_NCDESTROY = 0x0082;
    public const int WM_KEYDOWN = 0x0100;
    public const int WM_KEYUP = 0x0101;
    public const int WM_CHAR = 0x0102;
    public const int WM_SYSKEYDOWN = 0x0104;
    public const int WM_SYSKEYUP = 0x0105;
    public const int WM_SYSCHAR = 0x0106;
    public const int WM_IME_STARTCOMPOSITION = 0x010D;
    public const int WM_IME_ENDCOMPOSITION = 0x010E;
    public const int WM_IME_COMPOSITION = 0x010F;
    public const int WM_SYSCOMMAND = 0x0112;
    public const int WM_TIMER = 0x0113;
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_LBUTTONDBLCLK = 0x0203;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int WM_RBUTTONUP = 0x0205;
    public const int WM_MBUTTONDOWN = 0x0207;
    public const int WM_MOUSEWHEEL = 0x020A;
    public const int WM_XBUTTONDOWN = 0x020B;
    public const int WM_CAPTURECHANGED = 0x0215;
    public const int WH_MOUSE_LL = 14;
    public const int WM_DROPFILES = 0x0233;
    public const int WM_MOUSELEAVE = 0x02A3;
    public const int WM_DPICHANGED = 0x02E0;

    public const int HTCLIENT = 1;
    public const int HTCAPTION = 2;
    public const int HTLEFT = 10;
    public const int HTRIGHT = 11;
    public const int HTTOP = 12;
    public const int HTTOPLEFT = 13;
    public const int HTTOPRIGHT = 14;
    public const int HTBOTTOM = 15;
    public const int HTBOTTOMLEFT = 16;
    public const int HTBOTTOMRIGHT = 17;

    public const int SW_HIDE = 0;
    public const int SW_SHOWNORMAL = 1;
    public const int SW_MINIMIZE = 6;
    public const int SW_MAXIMIZE = 3;
    public const int SW_SHOWNOACTIVATE = 4;
    public const int SW_SHOW = 5;
    public const int SW_RESTORE = 9;

    public const int IDC_ARROW = 32512;
    public const int IDC_IBEAM = 32513;
    public const int IDC_HAND = 32649;

    public const uint DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const uint DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const uint DWMWA_BORDER_COLOR = 34;
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    public const int GCS_COMPSTR = 0x0008;
    public const int GCS_CURSORPOS = 0x0080;
    public const int GCS_RESULTSTR = 0x0800;
    public const int CFS_POINT = 0x0002;
    public const int CFS_FORCE_POSITION = 0x0020;

    public delegate nint WndProc(nint hwnd, int msg, nint wParam, nint lParam);

    public static Rectangle FitToWorkArea(Rectangle bounds, Rectangle workArea)
    {
        int width = Math.Clamp(bounds.Width, 1, workArea.Width);
        int height = Math.Clamp(bounds.Height, 1, workArea.Height);
        return new Rectangle(Math.Clamp(bounds.Left, workArea.Left, workArea.Right - width),
            Math.Clamp(bounds.Top, workArea.Top, workArea.Bottom - height), width, height);
    }

    [StructLayout(LayoutKind.Sequential)] public struct MARGINS { public int Left, Right, Top, Bottom; }
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int CX, CY; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; public int Width => Right - Left; public int Height => Bottom - Top; }
    [StructLayout(LayoutKind.Sequential)] public struct MINMAXINFO { public POINT ptReserved, ptMaxSize, ptMaxPosition, ptMinTrackSize, ptMaxTrackSize; }

    [StructLayout(LayoutKind.Sequential)]
    public struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEXW
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PAINTSTRUCT
    {
        public nint hdc;
        public bool fErase;
        public RECT rcPaint;
        public bool fRestore, fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }

    [StructLayout(LayoutKind.Sequential)]
    public struct COMPOSITIONFORM { public uint dwStyle; public POINT ptCurrentPos; public RECT rcArea; }

    [StructLayout(LayoutKind.Sequential)]
    public struct CANDIDATEFORM { public uint dwIndex, dwStyle; public POINT ptCurrentPos; public RECT rcArea; }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public int length, flags, showCmd;
        public POINT ptMinPosition, ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern nint GetModuleHandleW(string? lpModuleName);
    [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateWindowExW(
        uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint DefWindowProcW(nint hwnd, int msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] public static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(nint hwnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] public static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] public static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] public static extern bool EnableWindow(nint hwnd, bool enable);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool GetClientRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(nint hwnd, ref POINT pt);
    [DllImport("user32.dll")] public static extern bool ScreenToClient(nint hwnd, ref POINT pt);
    [DllImport("user32.dll")] public static extern bool InvalidateRect(nint hwnd, nint rect, bool erase);
    [DllImport("user32.dll")] public static extern bool ValidateRect(nint hwnd, nint rect);
    [DllImport("user32.dll")] public static extern nint BeginPaint(nint hwnd, out PAINTSTRUCT ps);
    [DllImport("user32.dll")] public static extern bool EndPaint(nint hwnd, ref PAINTSTRUCT ps);
    [DllImport("user32.dll")] public static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref POINT pptDst, ref SIZE psize, nint hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    [DllImport("user32.dll")] public static extern nint LoadCursorW(nint instance, nint cursorName);
    [DllImport("user32.dll")] public static extern nint SetCursor(nint cursor);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll")] public static extern nint SendMessageW(nint hwnd, int msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] public static extern bool PostMessageW(nint hwnd, int msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")] public static extern nint SetFocus(nint hwnd);
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] public static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] public static extern nint GetCapture();
    [DllImport("user32.dll")] public static extern bool ReleaseCapture();
    [DllImport("user32.dll")] public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);
    [DllImport("user32.dll")] public static extern nuint SetTimer(nint hwnd, nuint idEvent, uint elapseMs, nint timerFunc);
    [DllImport("user32.dll")] public static extern bool KillTimer(nint hwnd, nuint idEvent);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] public static extern short GetKeyState(int nVirtKey);
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] public static extern nint WindowFromPoint(POINT point);
    [DllImport("user32.dll")] public static extern nint GetAncestor(nint hwnd, uint gaFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(nint hwnd, char[] lpClassName, int nMaxCount);
    [DllImport("user32.dll")] public static extern bool GetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT lpwndpl);

    public delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] public static extern nint SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll", SetLastError = true)] public static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] public static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("gdi32.dll")] public static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] public static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll", SetLastError = true)] public static extern nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] public static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] public static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] public static extern bool BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, int rop);

    [DllImport("dwmapi.dll")] public static extern int DwmSetWindowAttribute(nint hwnd, uint attr, ref int attrValue, int attrSize);
    [DllImport("dwmapi.dll")] public static extern int DwmExtendFrameIntoClientArea(nint hwnd, ref MARGINS margins);
    [DllImport("dwmapi.dll")] public static extern int DwmFlush();

    [DllImport("imm32.dll")] public static extern nint ImmGetContext(nint hwnd);
    [DllImport("imm32.dll")] public static extern bool ImmReleaseContext(nint hwnd, nint himc);
    [DllImport("imm32.dll", CharSet = CharSet.Unicode)] public static extern int ImmGetCompositionStringW(nint himc, int dwIndex, byte[]? lpBuf, int dwBufLen);
    [DllImport("imm32.dll")] public static extern bool ImmSetCompositionWindow(nint himc, ref COMPOSITIONFORM lpCompForm);
    [DllImport("imm32.dll")] public static extern bool ImmSetCandidateWindow(nint himc, ref CANDIDATEFORM lpCandidate);

    [DllImport("shell32.dll")] public static extern void DragAcceptFiles(nint hwnd, bool accept);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern uint DragQueryFileW(nint hDrop, uint iFile, char[]? lpszFile, uint cch);
    [DllImport("shell32.dll")] public static extern void DragFinish(nint hDrop);

    public static bool IsCtrlDown() => (GetKeyState(0x11) & 0x8000) != 0;
    public static bool IsShiftDown() => (GetKeyState(0x10) & 0x8000) != 0;
    public static bool IsAltDown() => (GetKeyState(0x12) & 0x8000) != 0;

    public static void ForceForeground(nint hwnd)
    {
        if (hwnd == 0) return;
        // Fast, deadlock-free path: hotkey/click activations already hold Windows foreground permission.
        // Avoid cross-process AttachThreadInput unless SetForegroundWindow actually fails.
        SetForegroundWindow(hwnd);
        BringWindowToTop(hwnd);
        if (GetForegroundWindow() == hwnd)
        {
            SetFocus(hwnd);
            return;
        }

        nint fg = GetForegroundWindow();
        uint curTid = GetCurrentThreadId();
        uint fgTid = fg != 0 && !IsHungAppWindow(fg) ? GetWindowThreadProcessId(fg, out _) : 0;
        bool attached = fgTid != 0 && fgTid != curTid && AttachThreadInput(fgTid, curTid, true);
        try
        {
            SetForegroundWindow(hwnd);
            BringWindowToTop(hwnd);
            SetFocus(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(fgTid, curTid, false);
        }
    }

    public static bool IsImeWindowAtPoint(Point screenPt)
    {
        nint hit = WindowFromPoint(new POINT { X = screenPt.X, Y = screenPt.Y });
        if (hit == 0) return false;
        nint root = GetAncestor(hit, 2 /* GA_ROOT */);
        if (IsImeClassName(hit) || (root != 0 && root != hit && IsImeClassName(root)))
            return true;

        nint target = root != 0 ? root : hit;
        GetWindowThreadProcessId(target, out uint pid);
        if (pid == 0) return false;
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            string name = proc.ProcessName;
            return name.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase)
                || name.Equals("chsime", StringComparison.OrdinalIgnoreCase)
                || name.Equals("ctfmon", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ime", StringComparison.OrdinalIgnoreCase)
                || name.Contains("pinyin", StringComparison.OrdinalIgnoreCase)
                || name.Contains("sogou", StringComparison.OrdinalIgnoreCase)
                || name.Contains("weasel", StringComparison.OrdinalIgnoreCase)
                || name.Contains("rime", StringComparison.OrdinalIgnoreCase)
                || name.Contains("wubi", StringComparison.OrdinalIgnoreCase)
                || name.Contains("baidu", StringComparison.OrdinalIgnoreCase)
                || name.Contains("ifly", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsImeClassName(nint hwnd)
    {
        if (hwnd == 0) return false;
        var buf = new char[128];
        int len = GetClassNameW(hwnd, buf, buf.Length);
        if (len <= 0) return false;
        var cls = new ReadOnlySpan<char>(buf, 0, len);
        return cls.Equals("IME", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("MSCTFIME", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("Candidate", StringComparison.OrdinalIgnoreCase);
    }

    public static string[] ReadDroppedFiles(nint hDrop)
    {
        try
        {
            uint count = DragQueryFileW(hDrop, 0xFFFFFFFF, null, 0);
            var list = new List<string>((int)count);
            for (uint i = 0; i < count; i++)
            {
                uint len = DragQueryFileW(hDrop, i, null, 0);
                if (len == 0) continue;
                var buf = new char[len + 1];
                uint got = DragQueryFileW(hDrop, i, buf, (uint)buf.Length);
                if (got > 0) list.Add(new string(buf, 0, (int)got));
            }
            return list.ToArray();
        }
        finally
        {
            DragFinish(hDrop);
        }
    }

    [DllImport("user32.dll")] public static extern bool DestroyIcon(nint icon);

    public static (nint Large, nint Small) SetWindowIconFromFile(nint hwnd, string icoPath)
    {
        if (hwnd == 0 || !File.Exists(icoPath)) return default;
        const uint IMAGE_ICON = 1;
        const uint LR_LOADFROMFILE = 0x0010;
        const int WM_SETICON = 0x0080;
        nint big = LoadImageW(0, icoPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
        nint small = LoadImageW(0, icoPath, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
        if (big != 0) SendMessageW(hwnd, WM_SETICON, 1, big);
        if (small != 0) SendMessageW(hwnd, WM_SETICON, 0, small);
        return (big, small);
    }

    public static string GetImeString(nint himc, int index)
    {
        int bytes = ImmGetCompositionStringW(himc, index, null, 0);
        if (bytes <= 0) return "";
        var buf = new byte[bytes];
        int got = ImmGetCompositionStringW(himc, index, buf, bytes);
        if (got <= 0) return "";
        return System.Text.Encoding.Unicode.GetString(buf, 0, got);
    }

    public static void PositionIme(nint hwnd, int clientX, int clientY)
    {
        if (hwnd == 0) return;
        nint himc = ImmGetContext(hwnd);
        if (himc == 0) return;
        try
        {
            var cf = new COMPOSITIONFORM
            {
                dwStyle = CFS_POINT | CFS_FORCE_POSITION,
                ptCurrentPos = new POINT { X = clientX, Y = clientY }
            };
            ImmSetCompositionWindow(himc, ref cf);
            var cand = new CANDIDATEFORM
            {
                dwIndex = 0,
                dwStyle = 0x0040 /* CFS_CANDIDATEPOS */,
                ptCurrentPos = new POINT { X = clientX, Y = clientY }
            };
            ImmSetCandidateWindow(himc, ref cand);
        }
        finally
        {
            ImmReleaseContext(hwnd, himc);
        }
    }
}

/// <summary>
/// Scoped low-level mouse-down watcher active strictly while a floating popup (SearchWindow / ClipboardWindow) is open.
/// Passes every click straight through to the OS (< 1us) while ensuring clicking anywhere outside the popup card
/// (including non-activating desktop layers or after admin-window UIPI foreground denial) reliably dismisses it.
/// </summary>
internal sealed class PopupOutsideClickMonitor : IDisposable
{
    private readonly STools.Contracts.IUiDispatcher _dispatcher;
    private readonly Action<Point> _onMouseDown;
    private readonly Win32.LowLevelMouseProc _proc;
    private nint _hook;
    private bool _disposed;

    public PopupOutsideClickMonitor(STools.Contracts.IUiDispatcher dispatcher, Action<Point> onMouseDown)
    {
        _dispatcher = dispatcher;
        _onMouseDown = onMouseDown;
        _proc = Callback;
        if (!E2eCheckRunner.IsRunning)
            _hook = Win32.SetWindowsHookExW(Win32.WH_MOUSE_LL, _proc, Win32.GetModuleHandleW(null), 0);
    }

    private nint Callback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && !_disposed && lParam != 0)
        {
            int msg = (int)wParam;
            if (msg is Win32.WM_LBUTTONDOWN or Win32.WM_RBUTTONDOWN or Win32.WM_MBUTTONDOWN or Win32.WM_XBUTTONDOWN)
            {
                var pt = new Point(Marshal.ReadInt32(lParam, 0), Marshal.ReadInt32(lParam, 4));
                _dispatcher.BeginInvoke(() =>
                {
                    if (!_disposed) _onMouseDown(pt);
                });
            }
        }
        return Win32.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        nint h = Interlocked.Exchange(ref _hook, 0);
        if (h != 0) Win32.UnhookWindowsHookEx(h);
        GC.KeepAlive(_proc);
    }
}
