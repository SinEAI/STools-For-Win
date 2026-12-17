using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Icons;
using SinE.Typography;
using STools.Desktop.NativeUi;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// 0.8 秒极细纯色亮度微提示浮层（不抢焦点、点击穿透、淡出即彻底销毁释放 0 MB）。
/// </summary>
internal sealed class BrightnessOsd : IDisposable
{
    private const string ClassName = "SinE.STools.BrightnessOsd.v6";
    private const nuint TimerId = 1;
    private const long HoldMs = 620;
    private const long FadeMs = 180;
    private const float Pad = 14f;
    private const float BarW = 46f;
    private const float BarH = 184f;

    internal static (int Width, int Height) SurfaceSize(float scale) =>
        ((int)MathF.Ceiling((BarW + Pad * 2f) * scale), (int)MathF.Ceiling((BarH + Pad * 2f) * scale));

    private static bool _registered;
    private static BrightnessOsd? _active;

    private nint _hwnd;
    internal LayeredDib? _dib;
    private float _scale = 1f;
    private int _screenX, _screenY, _winW, _winH;
    private int _percent;
    private long _updatedTick;
    internal nint Handle => _hwnd;
    internal int CurrentPercent => _percent;

    public void ShowLevel(int percent)
    {
        EnsureClass();
        _percent = Math.Clamp(percent, 0, 100);
        _updatedTick = Environment.TickCount64;

        if (_hwnd == 0)
        {
            var work = DesktopCapture.ActiveWorkArea;
            _scale = Math.Max(1f, DesktopCapture.GetDpiForRect(work) / 96f);
            (_winW, _winH) = SurfaceSize(_scale);
            int padPx = (int)MathF.Round(Pad * _scale);
            int marginPx = (int)MathF.Round(20f * _scale);
            _screenX = work.Left + marginPx - padPx;
            _screenY = work.Top + marginPx - padPx;

            _hwnd = Win32.CreateWindowExW(
                Win32.WS_EX_LAYERED | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TRANSPARENT,
                ClassName, "", Win32.WS_POPUP,
                _screenX, _screenY, _winW, _winH,
                0, 0, Win32.GetModuleHandleW(null), 0);
            if (_hwnd == 0) return;

            _active = this;
            _dib = new LayeredDib(_winW, _winH);
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNOACTIVATE);
            Win32.SetTimer(_hwnd, TimerId, 8, 0);
        }

        Render(255);
    }

    internal void RenderToGraphics(Graphics g, float s, int percent, LayeredDib? dibTarget = null)
    {
        NativeDraw.ConfigureGraphics(g);
        var t = NativeTheme.Current;
        float bx = MathF.Round(Pad * s);
        float by = MathF.Round(Pad * s);
        float bw = MathF.Round(BarW * s);
        float bh = MathF.Round(BarH * s);
        var frame = new RectangleF(bx, by, bw, bh);

        void DrawInside(Graphics cg)
        {
            // Top: tabular SinE Sans brightness level (no % sign)
            float topH = MathF.Round(34f * s);
            float botH = MathF.Round(36f * s);
            NativeDraw.DrawRoleText(cg, $"{percent}", new RectangleF(bx, by + MathF.Round(4f * s), bw, topH - MathF.Round(4f * s)),
                SineTextRole.Caption, s, t.InkPrimary, strong: true, dark: t.Dark, hAlign: StringAlignment.Center);

            // Middle: crisp 0px vertical track growing bottom-to-top in Brand Yellow
            float trackW = MathF.Max(4f, MathF.Round(4f * s));
            float trackX = MathF.Round(bx + (bw - trackW) * 0.5f);
            float trackTop = by + topH + MathF.Round(4f * s);
            float trackBot = by + bh - botH - MathF.Round(4f * s);
            float trackH = MathF.Max(12f, trackBot - trackTop);
            NativeDraw.FillRect(cg, new RectangleF(trackX, trackTop, trackW, trackH), t.BgMuted);

            float fillH = MathF.Round(trackH * (Math.Clamp(percent, 0, 100) / 100f));
            if (fillH > 0f)
                NativeDraw.FillRect(cg, new RectangleF(trackX, trackBot - fillH, trackW, fillH), t.AccentFill);

            // Bottom: SinE-Icons Sun (16 DIP optical size)
            NativeDraw.DrawSineIcon(cg, SineIconId.Sun, new RectangleF(bx, by + bh - botH, bw, botH - MathF.Round(2f * s)), 16f, s, t.IconSelected);
        }

        if (dibTarget != null)
        {
            dibTarget.PaintPopupCard(g, frame, s, t, DrawInside, cornerRadius: 0f, shadowOffset: 2.5f, monitorHwnd: _hwnd);
        }
        else
        {
            NativeDraw.DrawContactShadow(g, t, frame, s, offsetDip: 2.5f);
            NativeDraw.FillRect(g, frame, t.BgElevated);
            NativeDraw.StrokeInsetBox(g, frame, 1, t.HighContrast ? t.BorderStrong : t.BorderControl);
            DrawInside(g);
        }
    }

    private void Render(byte alpha)
    {
        if (_hwnd == 0 || _dib == null) return;
        _dib.ClearTransparent();
        using var g = Graphics.FromImage(_dib.Canvas);
        RenderToGraphics(g, _scale, _percent, _dib);
        _dib.PresentLayered(_hwnd, _screenX, _screenY, alpha);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam)
    {
        if (msg == Win32.WM_TIMER)
        {
            long elapsed = Environment.TickCount64 - _updatedTick;
            if (elapsed >= HoldMs + FadeMs)
            {
                Close();
            }
            else if (elapsed > HoldMs)
            {
                float remain = 1f - (elapsed - HoldMs) / (float)FadeMs;
                Render((byte)Math.Clamp((int)(remain * 255f), 0, 255));
            }
            return 0;
        }
        return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Close()
    {
        if (_hwnd != 0)
        {
            Win32.KillTimer(_hwnd, TimerId);
            nint h = _hwnd;
            _hwnd = 0;
            if (ReferenceEquals(_active, this)) _active = null;
            Win32.DestroyWindow(h);
        }
        _dib?.Dispose();
        _dib = null;
    }

    public void Dispose() => Close();

    private static void EnsureClass()
    {
        if (_registered) return;
        _registered = true;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            style = Win32.CS_HREDRAW | Win32.CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProc),
            hInstance = Win32.GetModuleHandleW(null),
            lpszClassName = ClassName
        };
        Win32.RegisterClassExW(ref wc);
    }

    private static readonly Win32.WndProc StaticProc = (h, m, w, l) =>
        _active != null && _active._hwnd == h ? _active.WndProc(h, m, w, l) : Win32.DefWindowProcW(h, m, w, l);
}
