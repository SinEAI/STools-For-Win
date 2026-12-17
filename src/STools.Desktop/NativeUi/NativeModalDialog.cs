using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using STools.Platform.Windows;

namespace STools.Desktop.NativeUi;

/// <summary>
/// Self-drawn modal dialog with single-pass Direct2D rendering and 120Hz smooth scrolling.
/// Disables owner window while open, supports scrollable UiStack body, IME text inputs, and destroys completely on close.
/// </summary>
internal sealed class NativeModalDialog
{
    private const string ClassName = "SinE.STools.ModalDialog.v6";
    private const nuint CaretTimerId = 1;
    private const nuint AnimTimerId = 2;
    private static bool _registered;
    private static readonly Dictionary<nint, NativeModalDialog> Active = [];
    internal static NativeModalDialog? LatestOpen => Active.Values.LastOrDefault(d => !d._closed);

    /// <summary>Close dialogs owned by a window that is about to be destroyed.</summary>
    internal static void CloseOwnedBy(nint owner)
    {
        if (owner == 0) return;
        foreach (var dlg in Active.Values.ToArray())
        {
            if (dlg._ownerHwnd == owner && !dlg._closed)
                dlg.Close(false);
        }
    }
    internal LayeredDib? Surface => _dib;

    private readonly nint _ownerHwnd;
    private readonly string _title;
    private readonly UiStack _body;
    private readonly string? _primaryText;
    private readonly string _closeText;
    private readonly Func<bool>? _onPrimaryValidate;
    private readonly TaskCompletionSource<bool> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private nint _hwnd;
    private LayeredDib? _dib;
    private readonly UiContext _ctx = new();
    private float _scale = 1f;
    private int _clientW, _clientH;
    private readonly SmoothScroll _scroll = new();
    private bool _layoutDirty = true;
    private float _arrangedScrollY;
    private bool _animTimerRunning;
    private bool _tracking;
    private bool _closed;
    private bool _result;

    private readonly UiButton? _primaryBtn;
    private readonly UiButton _closeBtn;
    private RectangleF _viewportRect;

    private const float HeaderH = 56f;
    private const float FooterH = 58f;
    private const float PadX = 24f;

    public static Task<bool> ShowConfirmAsync(nint ownerHwnd, string title, string message, string primaryText = "确定", string closeText = "取消", bool isDanger = false)
    {
        var body = new UiStack { Spacing = 8f };
        body.Add(new UiText(message, 14f, muted: false) { Wrap = true });
        return ShowAsync(ownerHwnd, title, body, primaryText, closeText, widthLogical: 440f, isDanger: isDanger);
    }

    public static Task<bool> ShowAsync(
        nint ownerHwnd,
        string title,
        UiStack body,
        string? primaryText = "保存",
        string closeText = "取消",
        Func<bool>? onPrimaryValidate = null,
        float widthLogical = 500f,
        Action<NativeModalDialog>? onCreated = null,
        bool isDanger = false)
    {
        var dlg = new NativeModalDialog(ownerHwnd, title, body, primaryText, closeText, onPrimaryValidate, isDanger);
        onCreated?.Invoke(dlg);
        dlg.Open(widthLogical);
        return dlg._tcs.Task;
    }

    public nint Handle => _hwnd;
    public void RequestRepaint() { _layoutDirty = true; Repaint(); }

    private NativeModalDialog(nint ownerHwnd, string title, UiStack body, string? primaryText, string closeText, Func<bool>? onPrimaryValidate, bool isDanger)
    {
        _ownerHwnd = ownerHwnd;
        _title = title;
        _body = body;
        _primaryText = primaryText;
        _closeText = closeText;
        _onPrimaryValidate = onPrimaryValidate;

        if (!string.IsNullOrEmpty(primaryText))
        {
            _primaryBtn = new UiButton(primaryText, TryAccept, style: isDanger ? ButtonStyle.Danger : ButtonStyle.Primary) { MinWidth = 76f };
        }
        _closeBtn = new UiButton(closeText, () => Close(false)) { MinWidth = 76f };
        _ctx.Invalidate = () => { _layoutDirty = true; Repaint(); };
        _ctx.RequestAnimation = StartAnimTimer;
    }

    private void Open(float widthLogical)
    {
        EnsureClass();
        var work = _ownerHwnd != 0 && Win32.GetWindowRect(_ownerHwnd, out var or)
            ? DesktopCapture.WorkAreaForPoint(new Point((or.Left + or.Right) / 2, (or.Top + or.Bottom) / 2))
            : DesktopCapture.ActiveWorkArea;
        _scale = Math.Max(1f, (_ownerHwnd != 0 ? Win32.GetDpiForWindow(_ownerHwnd) : DesktopCapture.GetDpiForActiveMonitor()) / 96f);
        _ctx.Scale = _scale;

        float maxLogW = Math.Max(1f, (work.Width - 16f) / _scale);
        float logW = Math.Min(Math.Max(widthLogical, 380f), maxLogW);
        float bodyH = _body.Measure(NativeGraphics.MeasureOnly, logW - PadX * 2f, _scale).Height;
        float maxLogH = Math.Max(1f, (work.Height - 16f) / _scale);
        float logH = Math.Min(Math.Max(204f, HeaderH + Math.Max(48f, bodyH) + 34f + FooterH), maxLogH);

        _clientW = (int)MathF.Ceiling(logW * _scale);
        _clientH = (int)MathF.Ceiling(logH * _scale);

        int x, y;
        if (_ownerHwnd != 0 && Win32.GetWindowRect(_ownerHwnd, out var ownerRect))
        {
            x = ownerRect.Left + (ownerRect.Width - _clientW) / 2;
            y = ownerRect.Top + (ownerRect.Height - _clientH) / 2;
        }
        else
        {
            x = work.Left + (work.Width - _clientW) / 2;
            y = work.Top + (work.Height - _clientH) / 2;
        }
        x = Math.Clamp(x, work.Left + 8, Math.Max(work.Left + 8, work.Right - _clientW - 8));
        y = Math.Clamp(y, work.Top + 8, Math.Max(work.Top + 8, work.Bottom - _clientH - 8));

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_TOOLWINDOW,
            ClassName, _title,
            Win32.WS_POPUP,
            x, y, _clientW, _clientH,
            _ownerHwnd, 0, Win32.GetModuleHandleW(null), 0);
        if (_hwnd == 0)
        {
            _tcs.TrySetResult(false);
            return;
        }

        _ctx.Hwnd = _hwnd;
        Active[_hwnd] = this;
        _dib = new LayeredDib(_clientW, _clientH);

        // Sharp 0px Win11 DWM frame (SinE-Win DWMWCP_DONOTROUND)
        int dark = NativeTheme.IsDark ? 1 : 0;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int corner = 1; // DWMWCP_DONOTROUND
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        var bc = NativeTheme.Current.BorderControl;
        int colorRef = bc.R | (bc.G << 8) | (bc.B << 16);
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));

        if (_ownerHwnd != 0) Win32.EnableWindow(_ownerHwnd, false);
        Win32.SetTimer(_hwnd, 1, 520, 0);
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.ForceForeground(_hwnd);

        // Focus first textbox if present
        if (FindFirstTextBox(_body) is { } tb) _ctx.SetFocus(tb);
        Repaint();
    }

    private static UiTextBox? FindFirstTextBox(UiElement root)
    {
        if (root is UiTextBox tb && tb.Visible && tb.Enabled) return tb;
        if (root is UiStack st)
        {
            foreach (var ch in st.Children)
                if (FindFirstTextBox(ch) is { } found) return found;
        }
        else if (root is UiRow rw && rw.RightControl != null)
            return FindFirstTextBox(rw.RightControl);
        else if (root is UiInline inl)
        {
            foreach (var ch in inl.Children)
                if (FindFirstTextBox(ch) is { } found) return found;
        }
        return null;
    }

    private void TryAccept()
    {
        if (_onPrimaryValidate != null && !_onPrimaryValidate())
        {
            Repaint(layoutDirty: true);
            return;
        }
        Close(true);
    }

    public void Close(bool result)
    {
        if (_closed) return;
        _closed = true;
        _result = result;
        NativeDropdownMenu.CloseActive();
        if (_ownerHwnd != 0)
        {
            Win32.EnableWindow(_ownerHwnd, true);
            Win32.SetForegroundWindow(_ownerHwnd);
        }
        if (_hwnd != 0)
        {
            Win32.KillTimer(_hwnd, CaretTimerId);
            StopAnimTimer();
            nint h = _hwnd;
            _hwnd = 0;
            Active.Remove(h);
            Win32.DestroyWindow(h);
        }
        _dib?.Dispose();
        _dib = null;
        _tcs.TrySetResult(_result);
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

    private void Layout(Graphics g)
    {
        if (!_layoutDirty)
        {
            float dy = _arrangedScrollY - _scroll.Current;
            if (MathF.Abs(dy) > 0.001f)
            {
                _body.OffsetBounds(dy);
                _arrangedScrollY = _scroll.Current;
            }
            return;
        }
        float logW = _clientW / _scale;
        float logH = _clientH / _scale;
        const float bodyPadV = 14f;
        _viewportRect = new RectangleF(PadX, HeaderH + bodyPadV, Math.Max(1f, logW - PadX * 2f), Math.Max(1f, logH - HeaderH - FooterH - bodyPadV * 2f));
        var bodySz = _body.Measure(g, _viewportRect.Width, _scale);
        _scroll.Clamp(Math.Max(0f, bodySz.Height - _viewportRect.Height));
        _body.ArrangeWithGraphics(g, new RectangleF(_viewportRect.X, _viewportRect.Y - _scroll.Current, _viewportRect.Width, bodySz.Height), _scale);
        _arrangedScrollY = _scroll.Current;
        _layoutDirty = false;

        float fx = logW - PadX;
        var closeSz = _closeBtn.Measure(g, 140f, _scale);
        fx -= closeSz.Width;
        _closeBtn.Arrange(new RectangleF(fx, logH - FooterH + (FooterH - closeSz.Height) * 0.5f, closeSz.Width, closeSz.Height));
        if (_primaryBtn != null)
        {
            var priSz = _primaryBtn.Measure(g, 140f, _scale);
            fx -= priSz.Width + 10f;
            _primaryBtn.Arrange(new RectangleF(fx, logH - FooterH + (FooterH - priSz.Height) * 0.5f, priSz.Width, priSz.Height));
        }
    }

    private void Repaint(bool layoutDirty = false)
    {
        if (_closed || _dib == null || _hwnd == 0) return;
        if (layoutDirty) _layoutDirty = true;
        _ctx.FrameHasActiveAnimation = false;

        using var g = Graphics.FromImage(_dib.Canvas);
        NativeDraw.ConfigureGraphics(g);
        var t = NativeTheme.Current;
        float s = _scale;
        Layout(g);

        bool d2d = DirectWriteText.BeginFrame(_dib.MemoryDc, _clientW, _clientH, monitorHwnd: _hwnd);
        try
        {
            NativeDraw.Clear(g, t.BgElevated);

            // Header (Section 17 DIP / 575, 3 DIP left accent bar)
            float barW = MathF.Max(2f, MathF.Round(3f * s));
            float barH = MathF.Round(14f * s);
            NativeDraw.FillRect(g, new RectangleF(MathF.Round(PadX * s), MathF.Round((HeaderH * s - barH) * 0.5f), barW, barH), t.AccentFill);
            float titleX = MathF.Round(PadX * s) + barW + MathF.Round(8f * s);
            NativeDraw.DrawRoleText(g, _title, new RectangleF(titleX, 0, Math.Max(1f, _clientW - titleX - PadX * s), HeaderH * s),
                SinE.Typography.SineTextRole.Section, s, t.InkPrimary, strong: false, dark: t.Dark);
            NativeDraw.DrawHairlineH(g, 0, HeaderH * s - 1f, _clientW, t.BorderSubtle);

            // Scrollable Body clipped to viewport
            var vpPx = new RectangleF(0, HeaderH * s, _clientW, Math.Max(1f, (_clientH - (HeaderH + FooterH) * s)));
            NativeDraw.WithClip(g, vpPx, () =>
            {
                _ctx.ViewportClip = new RectangleF(0, HeaderH, _clientW / s, Math.Max(1f, (_clientH / s) - HeaderH - FooterH));
                try
                {
                    _body.Paint(g, _ctx);
                    if (_ctx.Focused != _primaryBtn && _ctx.Focused != _closeBtn) _ctx.PaintFocus(g);
                }
                finally
                {
                    _ctx.ViewportClip = RectangleF.Empty;
                }
            });

            // Sharp 0px scrollbar if scrollable
            if (_scroll.Max > 1f)
            {
                float ratio = _viewportRect.Height / (_viewportRect.Height + _scroll.Max);
                float thumbH = Math.Max(24f, _viewportRect.Height * ratio);
                float thumbY = HeaderH + (_scroll.Current / _scroll.Max) * (_viewportRect.Height - thumbH);
                NativeDraw.FillRect(g, new RectangleF(_clientW - MathF.Round(5f * s), thumbY * s, MathF.Max(2f, MathF.Round(3f * s)), thumbH * s), t.BorderStrong);
            }

            // Footer bar on calm canvas plane
            float fy = MathF.Round(_clientH - FooterH * s);
            NativeDraw.FillRect(g, new RectangleF(0, fy, _clientW, _clientH - fy), t.BgCanvas);
            NativeDraw.DrawHairlineH(g, 0, fy, _clientW, t.BorderSubtle);
            _primaryBtn?.Paint(g, _ctx);
            _closeBtn.Paint(g, _ctx);
            if (_ctx.Focused == _primaryBtn || _ctx.Focused == _closeBtn) _ctx.PaintFocus(g);

            // Outer crisp 1px border
            NativeDraw.StrokeInsetBox(g, new RectangleF(0f, 0f, _clientW, _clientH), 1, t.BorderControl);
        }
        finally
        {
            if (d2d) DirectWriteText.EndFrame();
        }

        if (d2d) _dib.ForceOpaqueAlpha();
        _dib.PresentImmediate(_hwnd);
        if (_ctx.FrameHasActiveAnimation || _scroll.IsAnimating) StartAnimTimer();
    }

    private UiElement? HitTestAll(PointF logPt)
    {
        if (_primaryBtn?.HitTest(logPt) is { } ph) return ph;
        if (_closeBtn.HitTest(logPt) is { } ch) return ch;
        if (_viewportRect.Contains(logPt)) return _body.HitTest(logPt);
        return null;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_NCDESTROY:
                // Owner DestroyWindow (capture evasion, tray close) destroys owned popups
                // without Close(). Finish here so the DIB is released and ShowAsync unblocks.
                Active.Remove(hwnd);
                if (_hwnd == hwnd) _hwnd = 0;
                if (!_closed)
                {
                    _closed = true;
                    _result = false;
                    NativeDropdownMenu.CloseActive();
                    if (_ownerHwnd != 0) Win32.EnableWindow(_ownerHwnd, true);
                }
                _dib?.Dispose();
                _dib = null;
                _tcs.TrySetResult(_result);
                return 0;
            case Win32.WM_ERASEBKGND:
                return 1;
            case Win32.WM_PAINT:
                nint hdc = Win32.BeginPaint(hwnd, out var ps);
                _dib?.BlitTo(hdc);
                Win32.EndPaint(hwnd, ref ps);
                return 0;
            case Win32.WM_TIMER:
                if ((nuint)wParam == CaretTimerId)
                {
                    if (_ctx.Focused is UiTextBox) { _ctx.CaretVisible = !_ctx.CaretVisible; Repaint(); }
                }
                else if ((nuint)wParam == AnimTimerId)
                {
                    bool moved = _scroll.Step(Stopwatch.GetTimestamp());
                    if (moved || _ctx.FrameHasActiveAnimation) Repaint();
                    if (!_scroll.IsAnimating && !_ctx.FrameHasActiveAnimation) StopAnimTimer();
                }
                return 0;
            case Win32.WM_MOUSEMOVE:
            {
                if (!_tracking)
                {
                    var tme = new Win32.TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(), dwFlags = 2, hwndTrack = hwnd };
                    Win32.TrackMouseEvent(ref tme);
                    _tracking = true;
                }
                var pt = new PointF((short)(lParam & 0xFFFF) / _scale, (short)((lParam >> 16) & 0xFFFF) / _scale);
                if (_ctx.Captured != null && _dib != null)
                {
                    using var g = Graphics.FromImage(_dib.Canvas);
                    _ctx.Captured.OnMouseMove(_ctx, g, pt);
                    Repaint();
                    return 0;
                }
                var hit = HitTestAll(pt);
                if (!ReferenceEquals(hit, _ctx.Hovered))
                {
                    _ctx.Hovered = hit;
                    Repaint();
                }
                return 0;
            }
            case Win32.WM_MOUSELEAVE:
                _tracking = false;
                if (_ctx.Hovered != null) { _ctx.Hovered = null; Repaint(); }
                return 0;
            case Win32.WM_SETCURSOR:
                int cid = _ctx.Hovered?.WantIBeamCursor == true ? Win32.IDC_IBEAM
                    : _ctx.Hovered?.WantHandCursor == true ? Win32.IDC_HAND : Win32.IDC_ARROW;
                Win32.SetCursor(Win32.LoadCursorW(0, cid));
                return 1;
            case Win32.WM_LBUTTONDOWN:
            case Win32.WM_LBUTTONDBLCLK:
            {
                var pt = new PointF((short)(lParam & 0xFFFF) / _scale, (short)((lParam >> 16) & 0xFFFF) / _scale);
                var hit = HitTestAll(pt);
                if (hit != null && _dib != null)
                {
                    _ctx.KeyboardFocus = false;
                    _ctx.SetFocus(hit.CanTakeFocus ? hit : null);
                    using var g = Graphics.FromImage(_dib.Canvas);
                    hit.OnMouseDown(_ctx, g, pt, msg == Win32.WM_LBUTTONDBLCLK);
                    if (_ctx.Captured != null) Win32.SetCapture(hwnd);
                    Repaint();
                }
                else
                {
                    _ctx.SetFocus(null);
                    // Allow dragging dialog by header area
                    if (pt.Y < HeaderH)
                    {
                        Win32.ReleaseCapture();
                        Win32.SendMessageW(hwnd, Win32.WM_SYSCOMMAND, 0xF012 /* SC_MOVE | HTCAPTION */, 0);
                    }
                }
                return 0;
            }
            case Win32.WM_DPICHANGED:
            {
                uint dpi = (uint)(wParam & 0xFFFF);
                if (dpi == 0) return 0;
                _scale = dpi / 96f;
                _ctx.Scale = _scale;
                var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
                var bounds = Rectangle.FromLTRB(suggested.Left, suggested.Top, suggested.Right, suggested.Bottom);
                bounds = Win32.FitToWorkArea(bounds, DesktopCapture.WorkArea(bounds));
                _clientW = bounds.Width;
                _clientH = bounds.Height;
                _dib?.EnsureSize(_clientW, _clientH);
                Win32.SetWindowPos(hwnd, 0, bounds.X, bounds.Y, _clientW, _clientH,
                    Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                Repaint(layoutDirty: true);
                return 0;
            }
            case Win32.WM_CAPTURECHANGED:
                _ctx.Pressed = null;
                _ctx.Captured?.OnMouseUp(_ctx, PointF.Empty);
                _ctx.Captured = null;
                Repaint();
                return 0;
            case Win32.WM_LBUTTONUP:
                if (_ctx.Captured != null || _ctx.Pressed != null)
                {
                    var pt = new PointF((short)(lParam & 0xFFFF) / _scale, (short)((lParam >> 16) & 0xFFFF) / _scale);
                    var cap = _ctx.Captured ?? _ctx.Pressed;
                    var wasPressed = _ctx.Pressed;
                    _ctx.Captured = null;
                    if (Win32.GetCapture() == hwnd) Win32.ReleaseCapture();
                    _ctx.Pressed = wasPressed;
                    cap?.OnMouseUp(_ctx, pt);
                    _ctx.Pressed = null;
                    Repaint();
                }
                return 0;
            case Win32.WM_RBUTTONUP:
            {
                var pt = new PointF((short)(lParam & 0xFFFF) / _scale, (short)((lParam >> 16) & 0xFFFF) / _scale);
                var hit = HitTestAll(pt);
                if (hit != null)
                {
                    var scr = new Win32.POINT { X = (short)(lParam & 0xFFFF), Y = (short)((lParam >> 16) & 0xFFFF) };
                    Win32.ClientToScreen(hwnd, ref scr);
                    if (hit.OnRightClick(_ctx, new Point(scr.X, scr.Y), pt))
                        Repaint();
                }
                return 0;
            }
            case Win32.WM_SYSCOMMAND:
                if (((int)wParam & 0xFFF0) == 0xF100) return 0;
                break;
            case Win32.WM_MOUSEWHEEL:
            {
                int delta = (short)((long)wParam >> 16);
                if (_ctx.Hovered?.OnMouseWheel(_ctx, delta) == true) return 0;
                if (_scroll.Max > 0f)
                {
                    _ctx.ActiveTooltip = null;
                    if (_scroll.AddWheelDelta(delta, 68f))
                    {
                        _scroll.Step(Stopwatch.GetTimestamp());
                        Repaint();
                        if (_scroll.IsAnimating) StartAnimTimer();
                    }
                }
                return 0;
            }
            case Win32.WM_KEYDOWN:
            {
                int vk = (int)wParam;
                bool ctrl = Win32.IsCtrlDown(), shift = Win32.IsShiftDown(), alt = Win32.IsAltDown();
                if (vk == 0x09 && !ctrl && !alt && _ctx.Focused is not UiTextBox { Editor.IsComposing: true })
                {
                    var focus = _ctx.MoveFocus(_body, shift, _primaryBtn, _closeBtn);
                    if (focus != null && focus != _primaryBtn && focus != _closeBtn)
                    {
                        float delta = focus.Bounds.Top < _viewportRect.Top ? focus.Bounds.Top - _viewportRect.Top
                            : Math.Max(0f, focus.Bounds.Bottom - _viewportRect.Bottom);
                        _scroll.JumpTo(_scroll.Current + delta);
                    }
                    Repaint();
                    return 0;
                }
                if (vk == 0x1B && _ctx.Focused is not UiTextBox { Editor.IsComposing: true })
                {
                    Close(false);
                    return 0;
                }
                if (ctrl && vk == 0x0D && _primaryBtn != null)
                {
                    TryAccept();
                    return 0;
                }
                if (_ctx.Focused != null && _dib != null)
                {
                    if (_ctx.Focused != _primaryBtn && _ctx.Focused != _closeBtn && !_body.FocusOrder().Contains(_ctx.Focused))
                        _ctx.SetFocus(null);
                    if (_ctx.HandleFocusedKey(vk, ctrl, shift, alt))
                    {
                        _ctx.CaretVisible = true;
                        Repaint();
                        return 0;
                    }
                }
                if (vk == 0x0D && _primaryBtn != null)
                {
                    TryAccept();
                    return 0;
                }
                return 0;
            }
            case Win32.WM_CHAR:
                if (_ctx.Focused?.OnChar(_ctx, (char)wParam) == true)
                {
                    _ctx.CaretVisible = true;
                    Repaint();
                }
                return 0;
            case Win32.WM_IME_STARTCOMPOSITION:
            case Win32.WM_IME_COMPOSITION:
            case Win32.WM_IME_ENDCOMPOSITION:
                if (_ctx.Focused?.OnImeMessage(_ctx, msg, wParam, lParam) == true)
                {
                    Repaint();
                    return 0;
                }
                break;
            case Win32.WM_CLOSE:
                Close(false);
                return 0;
        }
        return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void EnsureClass()
    {
        if (_registered) return;
        _registered = true;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            style = Win32.CS_HREDRAW | Win32.CS_VREDRAW | Win32.CS_DBLCLKS,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProc),
            hInstance = Win32.GetModuleHandleW(null),
            hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
            lpszClassName = ClassName
        };
        Win32.RegisterClassExW(ref wc);
    }

    private static readonly Win32.WndProc StaticProc = (h, m, w, l) =>
        Active.TryGetValue(h, out var dlg) ? dlg.WndProc(h, m, w, l) : Win32.DefWindowProcW(h, m, w, l);
}
