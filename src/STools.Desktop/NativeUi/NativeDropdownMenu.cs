using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using STools.Platform.Windows;

namespace STools.Desktop.NativeUi;

internal sealed record DropdownItem(string Label, Action? OnClick, bool Enabled = true, bool Selected = false, bool Separator = false, string? Hint = null);

/// <summary>
/// Self-drawn monochrome layered popup menu shared by UiChoice dropdowns and right-click context menus.
/// Destroys its HWND and DIB immediately on close (0 MB retained).
/// </summary>
internal sealed class NativeDropdownMenu : IDisposable
{
    private const string ClassName = "SinE.STools.NativeMenu.v6";
    private const nuint AnimTimerId = 1;
    private static bool _registered;
    private static NativeDropdownMenu? _active;

    private readonly IReadOnlyList<DropdownItem> _items;
    private readonly Action? _onClosed;
    private readonly Win32.WndProc _wndProc;
    private nint _hwnd;
    private LayeredDib? _dib;
    private float _scale = 1f;
    private int _screenX, _screenY, _winW, _winH;
    private int _minWidthLogical;
    private int _hover = -1;
    private readonly SmoothScroll _scroll = new();
    private bool _animTimerRunning;
    private float[] _itemTops = [];
    private const float ContentInset = 5f;
    private bool _tracking;
    private bool _closed;
    private bool _activating;

    private const float Pad = 6f; // compact margin for sharp hard-edge contact shadow
    private const float RowH = 32f;
    private const float SepH = 9f;

    public static bool IsAnyOpen => _active is { _closed: false };
    internal static NativeDropdownMenu? ActiveMenu => _active;
    internal nint Handle => _hwnd;
    internal LayeredDib? Surface => _dib;

    internal RectangleF CardClientBoundsPx() => new(
        Pad * _scale,
        Pad * _scale,
        Math.Max(1f, _winW - Pad * 2f * _scale),
        Math.Max(1f, _winH - Pad * 2f * _scale));

    internal bool ContainsScreenPoint(Point screenPt)
    {
        if (_closed || _hwnd == 0 || !Win32.GetWindowRect(_hwnd, out var wr)) return false;
        return CardClientBoundsPx().Contains(screenPt.X - wr.Left, screenPt.Y - wr.Top);
    }

    public static void CloseActive()
    {
        _active?.Close();
    }

    public static NativeDropdownMenu Show(
        int screenX,
        int screenY,
        IReadOnlyList<DropdownItem> items,
        int minWidthLogical = 156,
        Action? onClosed = null)
    {
        CloseActive();
        var menu = new NativeDropdownMenu(items, onClosed);
        menu.OpenAt(screenX, screenY, minWidthLogical);
        return menu;
    }

    private NativeDropdownMenu(IReadOnlyList<DropdownItem> items, Action? onClosed)
    {
        _items = items;
        _onClosed = onClosed;
        _wndProc = WndProc;
    }

    private void OpenAt(int screenX, int screenY, int minWidthLogical)
    {
        EnsureClass();
        var work = DesktopCapture.WorkAreaForPoint(new Point(screenX, screenY));
        _scale = Math.Max(1f, DesktopCapture.GetDpiForRect(work) / 96f);

        _minWidthLogical = minWidthLogical;
        LayoutAt(screenX, screenY, work);

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_LAYERED | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW,
            ClassName, "", Win32.WS_POPUP,
            _screenX, _screenY, _winW, _winH,
            0, 0, Win32.GetModuleHandleW(null), 0);
        if (_hwnd == 0) { Close(); return; }

        _active = this;
        uint windowDpi = Win32.GetDpiForWindow(_hwnd);
        if (windowDpi > 0 && windowDpi / 96f != _scale)
        {
            _scale = windowDpi / 96f;
            LayoutAt(screenX, screenY, DesktopCapture.WorkAreaForWindow(_hwnd));
        }
        _hover = -1;
        for (int i = 0; i < _items.Count; i++)
            if (_items[i] is { Selected: true, Enabled: true, Separator: false }) { _hover = i; break; }

        _dib = new LayeredDib(_winW, _winH);
        EnsureVisible(_hover);
        Render();
        _activating = true;
        try
        {
            Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
            Win32.ForceForeground(_hwnd);
        }
        finally
        {
            _activating = false;
        }
    }

    private void LayoutAt(int screenX, int screenY, Rectangle work)
    {
        float maxWidth = Math.Max(1f, Math.Min(340f, work.Width / _scale - Pad * 2f));
        float minWidth = Math.Clamp(_minWidthLogical, 1f, maxWidth);
        float contentW = minWidth;
        _itemTops = new float[_items.Count + 1];
        {
            var g = NativeGraphics.MeasureOnly;
            for (int i = 0; i < _items.Count; i++)
            {
                var it = _items[i];
                _itemTops[i + 1] = _itemTops[i] + (it.Separator ? SepH : RowH);
                if (it.Separator) continue;
                var weight = it.Selected ? UiFontWeight.SemiBold : UiFontWeight.Regular;
                float lw = NativeDraw.MeasureText(g, it.Label, 12.5f * _scale, weight).Width / _scale;
                float hw = string.IsNullOrEmpty(it.Hint) ? 0f
                    : NativeDraw.MeasureText(g, it.Hint, 11.5f * _scale, mono: true).Width / _scale + 24f;
                contentW = Math.Max(contentW, lw + hw + 38f);
            }
        }
        contentW = Math.Clamp(contentW, minWidth, maxWidth);
        float maxHeight = Math.Max(1f, work.Height / _scale - Pad * 2f - 1f);
        float contentH = Math.Min(_itemTops[^1] + ContentInset * 2f, maxHeight);
        _scroll.Clamp(Math.Max(0f, _itemTops[^1] - (contentH - ContentInset * 2f)));

        float logW = contentW + Pad * 2f;
        float logH = contentH + Pad * 2f;
        _winW = (int)MathF.Ceiling(logW * _scale);
        _winH = (int)MathF.Ceiling(logH * _scale);

        int padPx = (int)MathF.Round(Pad * _scale);
        int marginPx = (int)MathF.Round(4f * _scale);
        int x = screenX - padPx;
        int y = screenY - padPx;
        if (x + _winW - padPx > work.Right - marginPx) x = work.Right - marginPx + padPx - _winW;
        if (y + _winH - padPx > work.Bottom - marginPx) y = Math.Min(screenY, work.Bottom - marginPx) + padPx - _winH;
        x = Math.Max(work.Left + marginPx - padPx, x);
        y = Math.Max(work.Top + marginPx - padPx, y);
        _screenX = x;
        _screenY = y;
    }

    private void Render()
    {
        if (_closed || _dib == null || _hwnd == 0) return;
        _dib.EnsureSize(_winW, _winH);
        var theme = NativeTheme.Current;
        _dib.ClearTransparent();
        using var g = Graphics.FromImage(_dib.Canvas);
        NativeDraw.ConfigureGraphics(g);

        float s = _scale;
        float px = MathF.Round(Pad * s);
        float py = MathF.Round(Pad * s);
        float bw = MathF.Round(_winW - px * 2f);
        float bh = MathF.Round(_winH - py * 2f);
        var frame = new RectangleF(px, py, bw, bh);

        // Sharp 0px card + SinE-Win hard-edge contact shadow
        NativeDraw.DrawContactShadow(g, theme, frame, s, offsetDip: 2.5f);
        _dib.PaintOpaqueCard(g, frame, 0f, theme.BgElevated, theme.BorderControl, cg =>
        {
            var viewport = new RectangleF(px + 1f, py + ContentInset * s, Math.Max(1f, bw - 2f), Math.Max(1f, bh - ContentInset * 2f * s));
            float scrollY = _scroll.Current;
            float maxScroll = _scroll.Max;
            NativeDraw.WithClip(cg, viewport, () =>
            {
                float listWidth = bw - 2f - (maxScroll > 0f ? 6f * s : 0f);
                for (int i = 0; i < _items.Count; i++)
                {
                    var it = _items[i];
                    float y = viewport.Y + (_itemTops[i] - scrollY) * s;
                    float rh = (_itemTops[i + 1] - _itemTops[i]) * s;
                    if (y + rh <= viewport.Top) continue;
                    if (y >= viewport.Bottom) break;
                    if (it.Separator)
                    {
                        float ly = MathF.Round(y + rh * 0.5f);
                        NativeDraw.DrawHairlineH(cg, px + 8f * s, ly, Math.Max(1f, listWidth - 16f * s), theme.BorderSubtle);
                        continue;
                    }
                    var rr = new RectangleF(px + 1f, MathF.Round(y), listWidth, MathF.Round(rh));
                    bool hov = i == _hover && it.Enabled;
                    if (it.Selected)
                    {
                        NativeDraw.FillRect(cg, rr, theme.HighContrast ? theme.BgSubtle : theme.AccentBg);
                        NativeDraw.FillRect(cg, new RectangleF(rr.X, rr.Y, MathF.Max(2f, MathF.Round(3f * s)), rr.Height), theme.AccentFill);
                    }
                    else if (hov)
                    {
                        NativeDraw.FillRect(cg, rr, theme.BgSubtle);
                    }

                    Color fg = !it.Enabled ? theme.InkDisabled : theme.InkPrimary;
                    float hintWidth = string.IsNullOrEmpty(it.Hint) ? 0f
                        : Math.Min(rr.Width * 0.58f, NativeDraw.MeasureRoleText(it.Hint, SinE.Typography.SineTextRole.Caption, s, dark: theme.Dark).Width * s + 10f * s);
                    NativeDraw.DrawRoleText(cg, it.Label, new RectangleF(rr.X + 12f * s, rr.Y, Math.Max(1f, rr.Width - hintWidth - 24f * s), rr.Height),
                        SinE.Typography.SineTextRole.Control, s, fg, strong: it.Selected, dark: theme.Dark);

                    if (hintWidth > 0f)
                    {
                        NativeDraw.DrawRoleText(cg, it.Hint!, new RectangleF(rr.Right - hintWidth - 10f * s, rr.Y, hintWidth, rr.Height),
                            SinE.Typography.SineTextRole.Caption, s, theme.InkSecondary, dark: theme.Dark, hAlign: StringAlignment.Far);
                    }
                }
                if (maxScroll > 0f && viewport.Height > 16f)
                {
                    float thumb = Math.Max(16f * s, viewport.Height * viewport.Height / (_itemTops[^1] * s));
                    float y = viewport.Y + (viewport.Height - thumb) * scrollY / maxScroll;
                    NativeDraw.FillRect(cg, new RectangleF(frame.Right - 4f * s, y, MathF.Max(2f, 2.5f * s), thumb), theme.BorderStrong);
                }
            });
        }, Color.Transparent, monitorHwnd: _hwnd);

        g.Flush();
        _dib.PresentLayered(_hwnd, _screenX, _screenY);
    }

    private void StartAnimTimer()
    {
        if (_animTimerRunning || _hwnd == 0 || _closed) return;
        _animTimerRunning = true;
        Win32.SetTimer(_hwnd, AnimTimerId, 8, 0);
    }

    private void StopAnimTimer()
    {
        if (!_animTimerRunning || _hwnd == 0) return;
        _animTimerRunning = false;
        Win32.KillTimer(_hwnd, AnimTimerId);
    }

    private int HitTest(int clientX, int clientY)
    {
        float pad = Pad * _scale;
        float top = (Pad + ContentInset) * _scale;
        float right = _winW - pad - (_scroll.Max > 0f ? 6f * _scale : 0f);
        if (clientX < pad || clientX >= right || clientY < top || clientY >= _winH - top) return -1;
        float y = (clientY - top) / _scale + _scroll.Current;
        for (int i = 0; i < _items.Count; i++)
            if (y >= _itemTops[i] && y < _itemTops[i + 1])
                return _items[i].Separator || !_items[i].Enabled ? -1 : i;
        return -1;
    }

    private void EnsureVisible(int index)
    {
        if (index < 0) return;
        float viewportHeight = _winH / _scale - (Pad + ContentInset) * 2f;
        float sy = _scroll.Current;
        if (_itemTops[index] < sy) sy = _itemTops[index];
        if (_itemTops[index + 1] > sy + viewportHeight)
            sy = _itemTops[index + 1] - viewportHeight;
        _scroll.JumpTo(sy);
    }

    private void TriggerIndex(int idx)
    {
        if (idx < 0 || idx >= _items.Count) return;
        var it = _items[idx];
        if (it.Separator || !it.Enabled) return;
        var cb = it.OnClick;
        Close();
        cb?.Invoke();
    }

    private void MoveSelection(int dir)
    {
        if (_items.Count == 0) return;
        int start = _hover < 0 ? (dir > 0 ? -1 : 0) : _hover;
        for (int step = 1; step <= _items.Count; step++)
        {
            int idx = (start + dir * step + _items.Count * 2) % _items.Count;
            if (!_items[idx].Separator && _items[idx].Enabled)
            {
                _hover = idx;
                EnsureVisible(idx);
                Render();
                return;
            }
        }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_DPICHANGED:
            {
                uint dpi = (uint)(wParam & 0xFFFF);
                if (dpi == 0) return 0;

                var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
                var bounds = Rectangle.FromLTRB(suggested.Left, suggested.Top, suggested.Right, suggested.Bottom);
                NativeDispatcher.CurrentDispatcher.BeginInvoke(() =>
                {
                    if (_closed || _hwnd != hwnd || dpi / 96f == _scale) return;
                    _scale = dpi / 96f;
                    int pad = (int)MathF.Round(Pad * _scale);
                    LayoutAt(bounds.Left + pad, bounds.Top + pad, DesktopCapture.WorkArea(bounds));
                    EnsureVisible(_hover);
                    Render();
                });
                return 0;
            }

            case Win32.WM_ACTIVATE:
                if (((int)wParam & 0xFFFF) == 0 && !_activating && !E2eCheckRunner.IsRunning)
                    Close();
                return 0;
            case Win32.WM_LBUTTONDOWN:
            case Win32.WM_RBUTTONDOWN:
            case Win32.WM_MBUTTONDOWN:
            {
                int bx = (short)(lParam & 0xFFFF);
                int by = (short)((lParam >> 16) & 0xFFFF);
                if (!CardClientBoundsPx().Contains(bx, by))
                    Close();
                return 0;
            }
            case Win32.WM_MOUSEMOVE:
                if (!_tracking)
                {
                    var tme = new Win32.TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(), dwFlags = 2, hwndTrack = hwnd };
                    Win32.TrackMouseEvent(ref tme);
                    _tracking = true;
                }
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                int hit = HitTest(mx, my);
                if (hit != _hover) { _hover = hit; Render(); }
                return 0;
            case Win32.WM_MOUSELEAVE:
                _tracking = false;
                if (_hover != -1) { _hover = -1; Render(); }
                return 0;
            case Win32.WM_LBUTTONUP:
                int cx = (short)(lParam & 0xFFFF);
                int cy = (short)((lParam >> 16) & 0xFFFF);
                int picked = HitTest(cx, cy);
                if (picked >= 0) TriggerIndex(picked);
                else Close();
                return 0;
            case Win32.WM_MOUSEWHEEL:
                if (_scroll.Max <= 0f) return 0;
                int delta = (short)((long)wParam >> 16);
                _hover = -1;
                if (_scroll.AddWheelDelta(delta, RowH * 2.5f))
                {
                    _scroll.Step(Stopwatch.GetTimestamp());
                    Render();
                    if (_scroll.IsAnimating) StartAnimTimer();
                }
                return 0;
            case Win32.WM_TIMER:
                if ((nuint)wParam == AnimTimerId)
                {
                    if (_scroll.Step(Stopwatch.GetTimestamp())) Render();
                    if (!_scroll.IsAnimating) StopAnimTimer();
                }
                return 0;
            case Win32.WM_KEYDOWN:
                int vk = (int)wParam;
                if (vk == 0x1B) { Close(); return 0; }
                if (vk == 0x26) { MoveSelection(-1); return 0; }
                if (vk == 0x28) { MoveSelection(1); return 0; }
                if (vk == 0x0D && _hover >= 0) { TriggerIndex(_hover); return 0; }
                return 0;
        }
        return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        if (ReferenceEquals(_active, this)) _active = null;
        if (_hwnd != 0)
        {
            StopAnimTimer();
            nint h = _hwnd;
            _hwnd = 0;
            Win32.DestroyWindow(h);
        }
        _dib?.Dispose();
        _dib = null;
        _onClosed?.Invoke();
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
            hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
            lpszClassName = ClassName
        };
        Win32.RegisterClassExW(ref wc);
    }

    private static readonly Win32.WndProc StaticProc = (h, m, w, l) =>
        _active != null && _active._hwnd == h ? _active.WndProc(h, m, w, l) : Win32.DefWindowProcW(h, m, w, l);
}
