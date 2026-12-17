using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Icons;
using SinE.Typography;
using STools.Desktop.NativeUi;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// External DPI-scaled SinE Studio companion bar anchored outside the translation pin:
/// - Layered rounded card with soft shadow + single-pass Direct2D + geometric vector icons;
/// - Never covers a single pixel of cropped text, even on tiny 1-word crops;
/// - MA_NOACTIVATE keeps keyboard focus on the translation pin so Space/Tab/Esc keep working seamlessly.
/// </summary>
internal sealed class NativeActionStrip : IDisposable
{
    private const string StripClassName = "SinE.STools.ActionStrip.v6";
    private const float Pad = 11f;
    private static bool _classRegistered;
    private static readonly ConcurrentDictionary<nint, NativeActionStrip> Instances = new();
    private static readonly Win32.WndProc SharedProc = StaticStripWndProc;

    private readonly Action<int> _onStepMode;
    private readonly Action _onCopyTranslation;
    private readonly Action _onCopyOriginal;
    private readonly Action _onClose;
    private readonly Action _onPointerEntered;
    private readonly Action _onPointerLeft;
    private readonly Action<bool>? _onPeekOriginal;

    private nint _hwnd;
    private LayeredDib? _dib;
    private float _scale = 1f;
    private int _padPx;
    private int _winX, _winY, _winW, _winH;
    private int _cardW, _cardH;
    private readonly List<StripSegment> _segments = [];
    private int _hoverIndex = -1;
    private int _pressedIndex = -1;
    private bool _trackingLeave;
    private bool _peekingOriginal;

    public Rectangle Bounds { get; private set; }
    public bool IsVisible { get; private set; }
    public bool IsClosed { get; private set; }

    private sealed record StripSegment(RectangleF Rect, string Text, bool Clickable, bool IsAiAccent, bool IsMuted, int ActionId, bool ShowCheck = false);

    public NativeActionStrip(
        nint ownerHwnd,
        Action<int> onStepMode,
        Action onCopyTranslation,
        Action onCopyOriginal,
        Action onClose,
        Action onPointerEntered,
        Action onPointerLeft,
        Action<bool>? onPeekOriginal = null)
    {
        _onStepMode = onStepMode;
        _onCopyTranslation = onCopyTranslation;
        _onCopyOriginal = onCopyOriginal;
        _onClose = onClose;
        _onPointerEntered = onPointerEntered;
        _onPointerLeft = onPointerLeft;
        _onPeekOriginal = onPeekOriginal;

        EnsureStripClass();
        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_LAYERED | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
            StripClassName, "", Win32.WS_POPUP,
            -32000, -32000, 64, 36,
            ownerHwnd, 0, Win32.GetModuleHandleW(null), 0);
        if (_hwnd != 0)
            Instances[_hwnd] = this;
    }

    private static void EnsureStripClass()
    {
        if (_classRegistered) return;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(SharedProc),
            hInstance = Win32.GetModuleHandleW(null),
            hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
            lpszClassName = StripClassName
        };
        Win32.RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    private void EndPeekIfActive()
    {
        if (!_peekingOriginal) return;
        _peekingOriginal = false;
        _onPeekOriginal?.Invoke(false);
    }

    public void Hide()
    {
        EndPeekIfActive();
        if (!IsVisible || IsClosed) return;
        IsVisible = false;
        _hoverIndex = -1;
        _pressedIndex = -1;
        if (_hwnd != 0) Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
    }

    public void Close()
    {
        EndPeekIfActive();
        if (IsClosed) return;
        IsClosed = true;
        IsVisible = false;
        nint h = _hwnd;
        _hwnd = 0;
        if (h != 0)
        {
            Instances.TryRemove(h, out _);
            Win32.DestroyWindow(h);
        }
        _dib?.Dispose();
        _dib = null;
    }

    public void Dispose() => Close();

    /// <summary>拖动贴图时仅更新分层窗口屏幕坐标，零重绘、零 DIB 分配。</summary>
    public void MoveAnchor(Rectangle anchorBounds, bool fullScreen, double dpiScale)
    {
        if (IsClosed || !IsVisible || _hwnd == 0) return;
        var pos = ComputeAnchorPosition(anchorBounds, fullScreen, dpiScale, _cardW, _cardH);
        if (pos.X == Bounds.X && pos.Y == Bounds.Y) return;
        Bounds = new Rectangle(pos.X, pos.Y, _cardW, _cardH);
        _winX = pos.X - _padPx;
        _winY = pos.Y - _padPx;
        Win32.SetWindowPos(_hwnd, -1 /* HWND_TOPMOST */, _winX, _winY, 0, 0, 0x0001 | 0x0010 /* SWP_NOSIZE | SWP_NOACTIVATE */);
    }

    private static Point ComputeAnchorPosition(Rectangle anchorBounds, bool fullScreen, double dpiScale, int totalWidth, int height)
    {
        int gap = (int)Math.Round(6 * dpiScale);
        if (fullScreen)
        {
            return new Point(
                anchorBounds.Left + (anchorBounds.Width - totalWidth) / 2,
                anchorBounds.Top + (int)Math.Round(12 * dpiScale));
        }
        var work = DesktopCapture.WorkArea(anchorBounds);
        int y = anchorBounds.Bottom + gap;
        if (y + height > work.Bottom - 6)
            y = anchorBounds.Top - height - gap;
        if (y < work.Top + 6)
            y = work.Top + (int)Math.Round(10 * dpiScale);
        int x = Math.Clamp(anchorBounds.Left, work.Left + 6, Math.Max(work.Left + 6, work.Right - totalWidth - 6));
        return new Point(x, y);
    }

    public void Present(
        Rectangle anchorBounds,
        bool fullScreen,
        double dpiScale,
        bool interactive,
        string modeLabel,
        bool isAiMode,
        string? noticeText,
        int copiedKind,
        bool darkTheme,
        bool canSwitchMode = true)
    {
        if (IsClosed || _hwnd == 0) return;
        _scale = Math.Max(1f, (float)dpiScale);
        float s = _scale;
        _padPx = (int)MathF.Ceiling(Pad * s);

        int cardH = (int)MathF.Round((interactive ? 34f : 29f) * s);
        float fontPx = (interactive ? 12.5f : 12f) * s;
        float padH = 12f * s;
        int closeW = (int)MathF.Round(34f * s);

        _segments.Clear();
        {
            float MeasureCap(string text, bool strong) =>
                NativeDraw.MeasureRoleText(text, SineTextRole.Caption, s, strong: strong, dark: darkTheme).Width * s;

            if (!interactive)
            {
                string status = string.IsNullOrEmpty(noticeText) ? modeLabel : noticeText;
                float sw = MeasureCap(status, strong: true);
                float padTotal = isAiMode ? 34f * s : padH * 2f + 6f * s;
                int w = Math.Max((int)MathF.Round(80f * s), (int)MathF.Ceiling(sw + padTotal));
                _segments.Add(new StripSegment(new RectangleF(0, 0, w, cardH), status, false, isAiMode, false, -1));
            }
            else
            {
                float curX = 0f;
                bool busy = !string.IsNullOrEmpty(noticeText) && noticeText.EndsWith('…');
                bool modeInteractive = canSwitchMode && !busy;
                string modeDisplay = busy ? noticeText! : modeLabel;
                float mw = MathF.Ceiling(MeasureCap(modeDisplay, strong: true) + (modeInteractive ? 36f * s : padH * 2f + 6f * s));
                _segments.Add(new StripSegment(new RectangleF(curX, 0, mw, cardH), modeDisplay, modeInteractive, isAiMode, false, 0, ShowCheck: modeInteractive));
                curX += mw;

                bool c1 = copiedKind == 1;
                string copyTransLabel = c1 ? "已复制" : "复制译文";
                float cw1 = MathF.Ceiling(MeasureCap(copyTransLabel, strong: c1) + (c1 ? 35f * s : padH * 2f + 6f * s));
                _segments.Add(new StripSegment(new RectangleF(curX, 0, cw1, cardH), copyTransLabel, true, false, false, 1, ShowCheck: c1));
                curX += cw1;

                bool c2 = copiedKind == 2;
                string copyOrigLabel = c2 ? "已复制" : "复制原文";
                float cw2 = MathF.Ceiling(MeasureCap(copyOrigLabel, strong: c2) + (c2 ? 35f * s : padH * 2f + 6f * s));
                _segments.Add(new StripSegment(new RectangleF(curX, 0, cw2, cardH), copyOrigLabel, true, false, false, 2, ShowCheck: c2));
                curX += cw2;

                if (_onPeekOriginal != null)
                {
                    const string origPeekLabel = "原图";
                    float pw = MathF.Ceiling(MeasureCap(origPeekLabel, strong: true) + padH * 2f + 6f * s);
                    _segments.Add(new StripSegment(new RectangleF(curX, 0, pw, cardH), origPeekLabel, true, false, false, 4));
                    curX += pw;
                }

                if (!string.IsNullOrEmpty(noticeText) && !noticeText.EndsWith('…') && noticeText != modeLabel)
                {
                    float nw = MathF.Ceiling(MeasureCap(noticeText, strong: false) + padH * 2f + 6f * s);
                    _segments.Add(new StripSegment(new RectangleF(curX, 0, nw, cardH), noticeText, false, false, true, -1));
                    curX += nw;
                }

                _segments.Add(new StripSegment(new RectangleF(curX, 0, closeW, cardH), "", true, false, false, 3));
            }
        }

        _cardW = Math.Max(40, (int)MathF.Ceiling(_segments[^1].Rect.Right));
        _cardH = cardH;
        _winW = _cardW + _padPx * 2;
        _winH = _cardH + _padPx * 2;

        var pos = ComputeAnchorPosition(anchorBounds, fullScreen, dpiScale, _cardW, _cardH);
        Bounds = new Rectangle(pos.X, pos.Y, _cardW, _cardH);
        _winX = pos.X - _padPx;
        _winY = pos.Y - _padPx;

        if (_dib == null) _dib = new LayeredDib(_winW, _winH);
        else _dib.EnsureSize(_winW, _winH);

        RenderStrip(fontPx);
        if (!IsVisible)
        {
            IsVisible = true;
            Win32.ShowWindow(_hwnd, Win32.SW_SHOWNOACTIVATE);
        }
        Win32.SetWindowPos(_hwnd, -1 /* HWND_TOPMOST */, _winX, _winY, _winW, _winH, 0x0010 /* SWP_NOACTIVATE */);
    }

    private static void DrawCycleMicroIcon(Graphics g, float cx, float cy, float size, Color color, float sw)
    {
        float hw = size * 0.38f;
        float vy = size * 0.20f;
        float ah = size * 0.16f;
        NativeDraw.DrawLine(g, cx - hw, cy - vy, cx + hw, cy - vy, color, sw, true);
        NativeDraw.DrawLine(g, cx + hw - ah, cy - vy - ah, cx + hw, cy - vy, color, sw, true);
        NativeDraw.DrawLine(g, cx - hw, cy + vy, cx + hw, cy + vy, color, sw, true);
        NativeDraw.DrawLine(g, cx - hw + ah, cy + vy + ah, cx - hw, cy + vy, color, sw, true);
    }

    private void RenderStrip(float fontPx)
    {
        if (IsClosed || _dib == null || _hwnd == 0) return;
        var t = NativeTheme.Current;
        float s = _scale;
        _dib.ClearTransparent();

        using var g = Graphics.FromImage(_dib.Canvas);
        NativeDraw.ConfigureGraphics(g);
        var frame = new RectangleF(_padPx, _padPx, _cardW, _cardH);

        _dib.PaintPopupCard(g, frame, s, t, cg =>
        {
            for (int i = 0; i < _segments.Count; i++)
            {
                var seg = _segments[i];
                var sr = new RectangleF(frame.X + seg.Rect.X, frame.Y + seg.Rect.Y, seg.Rect.Width, seg.Rect.Height);

                bool peekActive = seg.ActionId == 4 && _peekingOriginal;
                if (peekActive)
                {
                    NativeDraw.FillRect(cg, sr, t.BgMuted);
                }
                else if (seg.Clickable && (i == _pressedIndex || i == _hoverIndex))
                {
                    NativeDraw.FillRect(cg, sr, i == _pressedIndex ? t.BgMuted : t.BgSubtle);
                }

                if (i > 0)
                {
                    float padV = MathF.Max(6f * s, _cardH * 0.22f);
                    NativeDraw.DrawHairlineV(cg, MathF.Round(sr.X), MathF.Round(frame.Y + padV), MathF.Round(_cardH - padV * 2f), t.BorderSubtle);
                }

                if (seg.ActionId == 3)
                {
                    Color closeCol = i == _hoverIndex ? t.IconSelected : t.IconAction;
                    NativeDraw.DrawSineIcon(cg, SineIconId.Close, sr, 12f, s, closeCol);
                    continue;
                }

                Color fg = seg.IsMuted ? t.InkSecondary : t.InkPrimary;
                bool strong = peekActive || seg.ActionId == 0 || (seg.ActionId == -1 && !seg.IsMuted);

                if (seg.ActionId == 0 && seg.ShowCheck)
                {
                    NativeDraw.DrawSineIcon(cg, SineIconId.Refresh, new RectangleF(sr.X + 8f * s, sr.Y, 16f * s, sr.Height), 12f, s, seg.IsAiAccent ? t.AccentFill : t.IconSupporting);
                    NativeDraw.DrawRoleText(cg, seg.Text, new RectangleF(sr.X + 24f * s, sr.Y, sr.Width - 32f * s, sr.Height),
                        SineTextRole.Caption, s, fg, strong: strong, dark: t.Dark, hAlign: StringAlignment.Center);
                }
                else if (seg.ActionId is 1 or 2 && seg.ShowCheck)
                {
                    NativeDraw.DrawSineIcon(cg, SineIconId.Check, new RectangleF(sr.X + 8f * s, sr.Y, 16f * s, sr.Height), 12f, s, t.SuccessFill);
                    NativeDraw.DrawRoleText(cg, seg.Text, new RectangleF(sr.X + 23f * s, sr.Y, sr.Width - 31f * s, sr.Height),
                        SineTextRole.Caption, s, fg, strong: true, dark: t.Dark, hAlign: StringAlignment.Center);
                }
                else if (seg.ActionId == -1 && seg.IsAiAccent)
                {
                    float dot = MathF.Max(4f, MathF.Round(5f * s));
                    NativeDraw.FillRect(cg, new RectangleF(MathF.Round(sr.X + 10f * s), MathF.Round(sr.Y + (sr.Height - dot) * 0.5f), dot, dot), t.AccentFill);
                    NativeDraw.DrawRoleText(cg, seg.Text, new RectangleF(sr.X + 20f * s, sr.Y, sr.Width - 28f * s, sr.Height),
                        SineTextRole.Caption, s, fg, strong: strong, dark: t.Dark, hAlign: StringAlignment.Center);
                }
                else
                {
                    NativeDraw.DrawRoleText(cg, seg.Text, sr, SineTextRole.Caption, s, fg, strong: strong, dark: t.Dark, hAlign: StringAlignment.Center);
                }
            }
        }, cornerRadius: 0f, shadowOffset: 2.5f);

        g.Flush();
        _dib.PresentLayered(_hwnd, _winX, _winY);
    }

    private static nint StaticStripWndProc(nint hwnd, int msg, nint wp, nint lp)
    {
        if (Instances.TryGetValue(hwnd, out var strip))
            return strip.WndProc(hwnd, msg, wp, lp);
        return Win32.DefWindowProcW(hwnd, msg, wp, lp);
    }

    private int HitSegment(nint lp)
    {
        float x = (short)(lp.ToInt64() & 0xFFFF) - _padPx;
        float y = (short)((lp.ToInt64() >> 16) & 0xFFFF) - _padPx;
        return _segments.FindIndex(seg => seg.Clickable && seg.Rect.Contains(x, y));
    }

    private nint WndProc(nint hwnd, int msg, nint wp, nint lp)
    {
        float fontPx = (_segments.Count > 1 ? 12.5f : 12f) * _scale;
        switch (msg)
        {
            case Win32.WM_NCDESTROY:
                // DestroyWindow on the translation pin also destroys its owned strip.
                Instances.TryRemove(hwnd, out _);
                _hwnd = 0;
                Close();
                break;
            case 0x0021 /* WM_MOUSEACTIVATE */:
                return 3; // MA_NOACTIVATE: never steal keyboard focus away from the translation pin!

            case Win32.WM_SETCURSOR:
                Win32.SetCursor(Win32.LoadCursorW(0, _hoverIndex >= 0 ? Win32.IDC_HAND : Win32.IDC_ARROW));
                return 1;

            case Win32.WM_MOUSEMOVE:
                if (!_trackingLeave)
                {
                    var tme = new Win32.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(),
                        dwFlags = 2,
                        hwndTrack = hwnd
                    };
                    _trackingLeave = Win32.TrackMouseEvent(ref tme);
                }
                _onPointerEntered();
                int hit = HitSegment(lp);
                if (hit != _hoverIndex)
                {
                    _hoverIndex = hit;
                    RenderStrip(fontPx);
                }
                return 0;

            case Win32.WM_MOUSELEAVE:
                _trackingLeave = false;
                EndPeekIfActive();
                if (_hoverIndex != -1 || _pressedIndex != -1)
                {
                    _hoverIndex = -1;
                    _pressedIndex = -1;
                    RenderStrip(fontPx);
                }
                _onPointerLeft();
                return 0;

            case Win32.WM_LBUTTONDOWN:
                _pressedIndex = HitSegment(lp);
                if (_pressedIndex >= 0)
                {
                    Win32.SetCapture(hwnd);
                    if (_segments[_pressedIndex].ActionId == 4)
                    {
                        _peekingOriginal = true;
                        _onPeekOriginal?.Invoke(true);
                    }
                    RenderStrip(fontPx);
                }
                return 0;

            case Win32.WM_LBUTTONUP:
                int pressed = _pressedIndex;
                _pressedIndex = -1;
                if (pressed >= 0) Win32.ReleaseCapture();
                EndPeekIfActive();
                int upIdx = HitSegment(lp);
                RenderStrip(fontPx);
                if (pressed >= 0 && upIdx == pressed)
                {
                    switch (_segments[upIdx].ActionId)
                    {
                        case 0: _onStepMode(1); break;
                        case 1: _onCopyTranslation(); break;
                        case 2: _onCopyOriginal(); break;
                        case 3: _onClose(); break;
                    }
                }
                return 0;

            case Win32.WM_CAPTURECHANGED:
                EndPeekIfActive();
                if (_pressedIndex != -1)
                {
                    _pressedIndex = -1;
                    RenderStrip(fontPx);
                }
                return 0;

            case 0x0204 /* WM_RBUTTONDOWN */:
                return 0;

            case Win32.WM_RBUTTONUP:
                int ridx = HitSegment(lp);
                if (ridx >= 0 && _segments[ridx].ActionId == 0)
                    _onStepMode(-1);
                else
                    _onClose();
                return 0;
        }
        return Win32.DefWindowProcW(hwnd, msg, wp, lp);
    }
}
