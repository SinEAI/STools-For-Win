using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Typography;
using STools.Desktop.NativeUi;
using STools.Features.ContextMenu;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// 实时桌面窗口瞄准浮层：
/// 鼠标划过任意窗口时以点击穿透的分层窗口实时高亮外框并随光标展示「进程名 · 窗口标题」，
/// 左键点击即吞掉点击事件并锁定目标（避免误触广告弹窗内部按钮），右键或 Esc 立即取消。
/// </summary>
internal static class WindowCrosshairOverlay
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_QUIT = 0x0012;
    private const uint WM_APP_CURSOR = 0x8001;

    public static Task<WindowOwnerInfo?> PickAsync(CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<WindowOwnerInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var picked = RunModalLoop(ct);
                tcs.TrySetResult(picked);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "STools.WindowCrosshair"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static WindowOwnerInfo? RunModalLoop(CancellationToken ct)
    {
        uint threadId = GetCurrentThreadId();
        using var reg = ct.Register(() => PostThreadMessageW(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero));

        string clsName = "STools.CrosshairOverlay." + Guid.NewGuid().ToString("N")[..8];
        Win32.WndProc wndProc = Win32.DefWindowProcW;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = Win32.GetModuleHandleW(null),
            lpszClassName = clsName
        };
        if (Win32.RegisterClassExW(ref wc) == 0) return null;

        nint borderHwnd = 0;
        nint hudHwnd = 0;
        nint mouseHook = 0;
        nint keyHook = 0;
        LayeredDib? borderDib = null;
        LayeredDib? hudDib = null;
        WindowOwnerInfo? hovered = null;
        WindowOwnerInfo? selected = null;
        nint lastHwnd = 0;
        int lastCursorX = int.MinValue, lastCursorY = int.MinValue;
        bool finished = false;
        int movePending = 0;

        try
        {
            const uint exStyle = Win32.WS_EX_LAYERED | Win32.WS_EX_TRANSPARENT | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE;
            borderHwnd = Win32.CreateWindowExW(exStyle, clsName, "", Win32.WS_POPUP, 0, 0, 1, 1, 0, 0, wc.hInstance, 0);
            hudHwnd = Win32.CreateWindowExW(exStyle, clsName, "", Win32.WS_POPUP, 0, 0, 1, 1, 0, 0, wc.hInstance, 0);
            if (borderHwnd == 0 || hudHwnd == 0) return null;

            Win32.ShowWindow(borderHwnd, Win32.SW_SHOWNOACTIVATE);
            Win32.ShowWindow(hudHwnd, Win32.SW_SHOWNOACTIVATE);

            HookProc mouseProc = (code, wParam, lParam) =>
            {
                if (code >= 0 && !finished)
                {
                    int msg = (int)wParam;
                    if (msg == Win32.WM_MOUSEMOVE)
                    {
                        if (Interlocked.CompareExchange(ref movePending, 1, 0) == 0)
                            PostThreadMessageW(threadId, WM_APP_CURSOR, IntPtr.Zero, IntPtr.Zero);
                    }
                    else if (msg == Win32.WM_LBUTTONDOWN)
                    {
                        var pt = DesktopCapture.CursorPosition;
                        selected = FileLocksmith.InspectWindowAtScreenPoint(pt.X, pt.Y) ?? hovered;
                        finished = true;
                        PostThreadMessageW(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                        return (nint)1;
                    }
                    else if (msg == Win32.WM_RBUTTONDOWN)
                    {
                        selected = null;
                        finished = true;
                        PostThreadMessageW(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                        return (nint)1;
                    }
                }
                return CallNextHookEx(mouseHook, code, wParam, lParam);
            };

            HookProc keyProc = (code, wParam, lParam) =>
            {
                if (code >= 0 && !finished && ((int)wParam is Win32.WM_KEYDOWN or Win32.WM_SYSKEYDOWN))
                {
                    int vk = Marshal.ReadInt32(lParam);
                    if (vk == 0x1B /* VK_ESCAPE */)
                    {
                        selected = null;
                        finished = true;
                        PostThreadMessageW(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                        return (nint)1;
                    }
                }
                return CallNextHookEx(keyHook, code, wParam, lParam);
            };

            mouseHook = SetWindowsHookExW(WH_MOUSE_LL, mouseProc, wc.hInstance, 0);
            keyHook = SetWindowsHookExW(WH_KEYBOARD_LL, keyProc, wc.hInstance, 0);
            if (mouseHook == 0 || keyHook == 0) return null;

            PostThreadMessageW(threadId, WM_APP_CURSOR, IntPtr.Zero, IntPtr.Zero);
            Win32.SetTimer(borderHwnd, 1, 16, 0);
            try
            {
                while (!finished && !ct.IsCancellationRequested && GetMessageW(out var msg, 0, 0, 0) > 0)
                {
                    if (msg.message is WM_APP_CURSOR or Win32.WM_TIMER)
                    {
                        Interlocked.Exchange(ref movePending, 0);
                        var pt = DesktopCapture.CursorPosition;
                        if (pt.X != lastCursorX || pt.Y != lastCursorY)
                        {
                            lastCursorX = pt.X;
                            lastCursorY = pt.Y;
                            var current = FileLocksmith.InspectWindowAtScreenPoint(pt.X, pt.Y);
                            hovered = current;
                            if (current != null && current.WindowHandle != lastHwnd)
                            {
                                lastHwnd = current.WindowHandle;
                                RenderBorder(borderHwnd, ref borderDib, current);
                            }
                            else if (current == null && lastHwnd != 0)
                            {
                                lastHwnd = 0;
                                Win32.ShowWindow(borderHwnd, Win32.SW_HIDE);
                            }
                            RenderHud(hudHwnd, ref hudDib, pt, current);
                        }
                    }
                    TranslateMessage(ref msg);
                    DispatchMessageW(ref msg);
                }
            }
            finally
            {
                Win32.KillTimer(borderHwnd, 1);
                GC.KeepAlive(mouseProc);
                GC.KeepAlive(keyProc);
            }

            return selected;
        }
        finally
        {
            if (mouseHook != 0) UnhookWindowsHookEx(mouseHook);
            if (keyHook != 0) UnhookWindowsHookEx(keyHook);
            if (borderHwnd != 0) Win32.DestroyWindow(borderHwnd);
            if (hudHwnd != 0) Win32.DestroyWindow(hudHwnd);
            borderDib?.Dispose();
            hudDib?.Dispose();
            UnregisterClassW(clsName, wc.hInstance);
            GC.KeepAlive(wndProc);
        }
    }

    private static void RenderBorder(nint hwnd, ref LayeredDib? dib, WindowOwnerInfo info)
    {
        int w = Math.Max(4, info.BoundsRight - info.BoundsLeft);
        int h = Math.Max(4, info.BoundsBottom - info.BoundsTop);
        if (w > 10000 || h > 10000) return;

        if (dib == null || dib.Width != w || dib.Height != h)
        {
            dib?.Dispose();
            dib = new LayeredDib(w, h);
        }
        dib.ClearTransparent();
        using (var g = Graphics.FromImage(dib.Canvas))
        {
            g.FillRectangle(Color.FromArgb(14, 0xFA, 0xC2, 0x32), new RectangleF(0, 0, w, h));
            g.DrawRectangle(Color.FromArgb(145, 0x14, 0x14, 0x12), new RectangleF(0.5f, 0.5f, Math.Max(1, w - 1), Math.Max(1, h - 1)), 1f);
            g.DrawRectangle(Color.FromArgb(245, 0xFA, 0xC2, 0x32), new RectangleF(2f, 2f, Math.Max(1, w - 4), Math.Max(1, h - 4)), 2f);
            g.Flush();
        }

        Win32.ShowWindow(hwnd, Win32.SW_SHOWNOACTIVATE);
        dib.PresentLayered(hwnd, info.BoundsLeft, info.BoundsTop);
        Win32.SetWindowPos(hwnd, (nint)(-1), 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    private static void RenderHud(nint hwnd, ref LayeredDib? dib, Point cursor, WindowOwnerInfo? info)
    {
        float scale = Math.Max(1f, DesktopCapture.GetDpiForRect(new Rectangle(cursor.X, cursor.Y, 1, 1)) / 96f);
        var t = NativeTheme.Current;
        string line1 = info == null
            ? "移动鼠标瞄准目标窗口"
            : $"{info.ProcessName}  ·  PID {info.ProcessId}";
        string title = info == null
            ? "左键锁定 · Esc 或右键取消"
            : (!string.IsNullOrWhiteSpace(info.WindowTitle) ? info.WindowTitle : info.ClassName);
        if (title.Length > 34) title = title[..34] + "…";
        string line2 = info == null ? title : $"{title}  ·  左键锁定";

        int padShadow = (int)MathF.Ceiling(9f * scale);
        int padX = (int)MathF.Round(13f * scale);
        int padY = (int)MathF.Round(9f * scale);

        var s1 = DirectWriteText.MeasureText(line1, 12f * scale, UiFontWeight.Bold);
        var s2 = DirectWriteText.MeasureText(line2, 11f * scale, UiFontWeight.Regular);
        int line1H = Math.Max(14, (int)Math.Ceiling(s1.Height));
        int line2H = Math.Max(13, (int)Math.Ceiling(s2.Height));
        int cardW = Math.Clamp((int)Math.Ceiling(Math.Max(s1.Width + 14f * scale, s2.Width)) + padX * 2, (int)(208 * scale), (int)(456 * scale));
        int cardH = line1H + line2H + padY * 2 + (int)(4 * scale);

        int winW = cardW + padShadow * 2;
        int winH = cardH + padShadow * 2;
        if (dib == null || dib.Width != winW || dib.Height != winH)
        {
            dib?.Dispose();
            dib = new LayeredDib(winW, winH);
        }
        dib.ClearTransparent();

        var frame = new RectangleF(padShadow, padShadow, cardW, cardH);
        using (var g = Graphics.FromImage(dib.Canvas))
        {
            dib.PaintPopupCard(g, frame, scale, t, cg =>
            {
                float barW = MathF.Max(2f, MathF.Round(3f * scale));
                NativeDraw.FillRect(cg, new RectangleF(frame.X, frame.Y, barW, frame.Height), t.AccentFill);
                NativeDraw.DrawRoleText(cg, line1, new RectangleF(frame.X + padX, frame.Y + padY, cardW - padX * 2, line1H),
                    SineTextRole.Caption, scale, t.InkPrimary, strong: true, dark: t.Dark);
                NativeDraw.DrawRoleText(cg, line2, new RectangleF(frame.X + padX, frame.Y + padY + line1H + 4f * scale, cardW - padX * 2, line2H),
                    SineTextRole.Micro, scale, t.InkSecondary, dark: t.Dark);
            }, cornerRadius: 0f, shadowOffset: 2.5f);
            g.Flush();
        }

        var work = DesktopCapture.WorkArea(new Rectangle(cursor.X, cursor.Y, 1, 1));
        int offset = (int)(16 * scale);
        int x = cursor.X + offset;
        int y = cursor.Y + offset;
        if (x + cardW > work.Right - 8) x = cursor.X - cardW - offset;
        if (y + cardH > work.Bottom - 8) y = cursor.Y - cardH - offset;
        x = Math.Clamp(x, work.Left + 8, Math.Max(work.Left + 8, work.Right - cardW - 8));
        y = Math.Clamp(y, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - cardH - 8));

        dib.PresentLayered(hwnd, x - padShadow, y - padShadow);
        Win32.SetWindowPos(hwnd, (nint)(-1), 0, 0, 0, 0, Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE);
    }

    private delegate nint HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public IntPtr wParam, lParam;
        public uint time;
        public Win32.POINT pt;
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClassW(string name, nint hInstance);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int id, HookProc proc, nint mod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, IntPtr wParam, IntPtr lParam);
}
