using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Typography;
using STools.Desktop.NativeUi;
using STools.Features.Interconnect;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// 跨屏控制远端电脑时的非激活置顶状态贴条，统一基于 <see cref="LayeredDib"/> 与 <see cref="NativeTheme"/> 渲染。
/// </summary>
internal sealed class KvmStatusOverlay : IDisposable
{
    private const string ClassName = "SinE_STools_KvmStatusOverlay";
    private const float Pad = 11f;
    private static bool _classRegistered;
    private static readonly Win32.WndProc StaticProc = static (h, m, w, l) =>
        m == Win32.WM_ERASEBKGND ? 1 : Win32.DefWindowProcW(h, m, w, l);

    private nint _hwnd;
    private LayeredDib? _dib;
    private bool _visible;
    private bool _disposed;

    public void Update(KvmRemoteStatus? status)
    {
        if (status == null)
        {
            Hide();
            return;
        }
        Show(status.PeerName, status.Side, status.ReturnShortcut);
    }

    public void Show(string peerName, ScreenEdge side, string returnShortcut)
    {
        if (_disposed) return;
        EnsureWindow();
        if (_hwnd == 0) return;

        var monitor = PickEdgeMonitor(side);
        float s = Math.Max(1f, DesktopCapture.GetDpiForRect(monitor) / 96f);
        var t = NativeTheme.Current;
        string label = $"正在控制 {peerName}  ·  {returnShortcut} 返回本机";

        float textW = NativeDraw.MeasureText(null, label, 12.5f * s, UiFontWeight.Medium).Width / s;
        float cardWLogical = Math.Max(188f, MathF.Ceiling(textW) + 32f);
        const float cardHLogical = 32f;

        int winW = (int)MathF.Ceiling((cardWLogical + Pad * 2f) * s);
        int winH = (int)MathF.Ceiling((cardHLogical + Pad * 2f) * s);
        if (_dib == null || _dib.Width != winW || _dib.Height != winH)
        {
            _dib?.Dispose();
            _dib = new LayeredDib(winW, winH);
        }

        _dib.ClearTransparent();
        float px = Pad * s;
        float py = Pad * s;
        float cw = cardWLogical * s;
        float ch = cardHLogical * s;
        var frame = new RectangleF(px, py, cw, ch);

        using (var g = Graphics.FromImage(_dib.Canvas))
        {
            NativeDraw.ConfigureGraphics(g);
            _dib.PaintPopupCard(g, frame, s, t, cg =>
            {
                NativeDraw.DrawRoleText(cg, label, frame, SineTextRole.Caption, s, t.InkPrimary, strong: true, dark: t.Dark, hAlign: StringAlignment.Center);

                float bar = Math.Max(2f, MathF.Round(3f * s));
                RectangleF edgeBar = side switch
                {
                    ScreenEdge.Left => new RectangleF(frame.X, frame.Y, bar, ch),
                    ScreenEdge.Right => new RectangleF(frame.Right - bar, frame.Y, bar, ch),
                    ScreenEdge.Top => new RectangleF(frame.X, frame.Y, cw, bar),
                    _ => new RectangleF(frame.X, frame.Bottom - bar, cw, bar)
                };
                NativeDraw.FillRect(cg, edgeBar, t.AccentFill);
            }, cornerRadius: 0f, shadowOffset: 2.5f);
            g.Flush();
        }

        int margin = (int)MathF.Round(14f * s);
        int padPx = (int)MathF.Round(Pad * s);
        int cardWPx = (int)MathF.Round(cw);
        int cardHPx = (int)MathF.Round(ch);
        Point cardPos = side switch
        {
            ScreenEdge.Left => new Point(monitor.Left + margin, monitor.Top + (monitor.Height - cardHPx) / 2),
            ScreenEdge.Right => new Point(monitor.Right - cardWPx - margin, monitor.Top + (monitor.Height - cardHPx) / 2),
            ScreenEdge.Top => new Point(monitor.Left + (monitor.Width - cardWPx) / 2, monitor.Top + margin),
            _ => new Point(monitor.Left + (monitor.Width - cardWPx) / 2, monitor.Bottom - cardHPx - margin)
        };

        _dib.PresentLayered(_hwnd, cardPos.X - padPx, cardPos.Y - padPx);
        if (!_visible)
        {
            _visible = true;
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNOACTIVATE);
        }
        Win32.SetWindowPos(_hwnd, (nint)(-1), 0, 0, 0, 0,
            Win32.SWP_NOSIZE | Win32.SWP_NOMOVE | Win32.SWP_NOACTIVATE);
    }

    public void Hide()
    {
        if (!_visible || _hwnd == 0) return;
        _visible = false;
        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
    }

    private void EnsureWindow()
    {
        if (_hwnd != 0) return;
        if (!_classRegistered)
        {
            var wc = new Win32.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProc),
                hInstance = Win32.GetModuleHandleW(null),
                lpszClassName = ClassName
            };
            Win32.RegisterClassExW(ref wc);
            _classRegistered = true;
        }
        uint ex = Win32.WS_EX_LAYERED | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TRANSPARENT;
        _hwnd = Win32.CreateWindowExW(ex, ClassName, "", Win32.WS_POPUP, -32000, -32000, 64, 32, 0, 0, Win32.GetModuleHandleW(null), 0);
    }

    private static Rectangle PickEdgeMonitor(ScreenEdge side)
    {
        var list = new List<Rectangle>(4);
        EnumDisplayMonitors(0, 0, (nint _, nint _, ref Win32.RECT r, nint _) =>
        {
            if (r.Right > r.Left && r.Bottom > r.Top)
                list.Add(new Rectangle(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top));
            return true;
        }, 0);
        if (list.Count == 0) return DesktopCapture.ActiveWorkArea;
        return side switch
        {
            ScreenEdge.Left => list.OrderBy(m => m.Left).First(),
            ScreenEdge.Right => list.OrderByDescending(m => m.Right).First(),
            ScreenEdge.Top => list.OrderBy(m => m.Top).First(),
            _ => list.OrderByDescending(m => m.Bottom).First()
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _visible = false;
        if (_hwnd != 0)
        {
            Win32.DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        _dib?.Dispose();
        _dib = null;
    }

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdc, ref Win32.RECT rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc proc, nint data);
}
