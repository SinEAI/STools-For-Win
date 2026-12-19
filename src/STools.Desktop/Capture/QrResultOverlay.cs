using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Icons;
using SinE.Typography;
using STools.Desktop.NativeUi;
using STools.Features.QrScan;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// Precision sharp-cornered floating QR result card ("一线" grammar).
/// Never auto-opens URLs: displays parsed payload & domain clearly, Enter runs the primary safe action,
/// C copies content, Esc or focus loss destroys HWND & DIB immediately (0 MB retained).
/// </summary>
internal sealed class QrResultOverlay : IDisposable
{
    private const string ClassName = "SinE.STools.QrResultCard.v1";
    private const float ShadowPad = 14f;
    private static bool _classRegistered;
    private static readonly Win32.WndProc SharedProc = StaticWndProc;
    private static readonly ConcurrentDictionary<nint, QrResultOverlay> Instances = new();

    private readonly QrPayload _payload;
    private readonly Action<string>? _onFeedback;
    private readonly Action _onClosed;
    private nint _hwnd;
    private LayeredDib? _dib;
    private float _scale = 1f;
    private int _padPx;
    private int _cardW, _cardH, _winW, _winH, _winX, _winY;
    private bool _closed;
    private bool _tracking;
    private int _hoverBtn = -1;
    private int _pressedBtn = -1;
    private readonly List<(RectangleF Rect, int Id, string Label, bool Primary)> _buttons = [];

    private QrResultOverlay(QrPayload payload, Rectangle anchorBounds, Action<string>? onFeedback, Action onClosed)
    {
        _payload = payload;
        _onFeedback = onFeedback;
        _onClosed = onClosed;

        EnsureClass();
        _scale = Math.Max(1f, DesktopCapture.GetDpiForRect(anchorBounds) / 96f);
        float s = _scale;
        _padPx = (int)MathF.Ceiling(ShadowPad * s);

        ComputeLayout(anchorBounds);

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_LAYERED | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW,
            ClassName, "", Win32.WS_POPUP,
            _winX, _winY, _winW, _winH,
            0, 0, Win32.GetModuleHandleW(null), 0);
        if (_hwnd == 0) return;

        Instances[_hwnd] = this;
        _dib = new LayeredDib(_winW, _winH);
        Render();
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
    }

    public static QrResultOverlay Show(QrPayload payload, Rectangle anchorBounds, Action<string>? onFeedback, Action onClosed) =>
        new(payload, anchorBounds, onFeedback, onClosed);

    private static void EnsureClass()
    {
        if (_classRegistered) return;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(SharedProc),
            hInstance = Win32.GetModuleHandleW(null),
            hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
            lpszClassName = ClassName
        };
        Win32.RegisterClassExW(ref wc);
        _classRegistered = true;
    }

    private void ComputeLayout(Rectangle anchorBounds)
    {
        float s = _scale;
        var work = DesktopCapture.WorkArea(anchorBounds);
        float maxCardDip = Math.Min(420f, Math.Max(280f, (work.Width - 32f) / s));
        float cardDipW = Math.Clamp(380f, 300f, maxCardDip);
        float innerDipW = cardDipW - 32f;

        var bodySz = NativeDraw.MeasureRoleText(
            _payload.PrimaryText,
            SineTextRole.Caption,
            s,
            dark: NativeTheme.IsDark,
            maxWidthDip: innerDipW,
            multiline: true);
        float bodyDipH = Math.Clamp(MathF.Ceiling(bodySz.Height) + 2f, 20f, 112f);

        // Header (36) + body + bottom action bar (46) + padding (20)
        float cardDipH = 36f + bodyDipH + 14f + 34f + 16f;
        _cardW = (int)MathF.Ceiling(cardDipW * s);
        _cardH = (int)MathF.Ceiling(cardDipH * s);
        _winW = _cardW + _padPx * 2;
        _winH = _cardH + _padPx * 2;

        int gap = (int)Math.Round(8 * s);
        int x = Math.Clamp(anchorBounds.Left, work.Left + 8, Math.Max(work.Left + 8, work.Right - _cardW - 8));
        int y = anchorBounds.Bottom + gap;
        if (y + _cardH > work.Bottom - 8)
            y = anchorBounds.Top - _cardH - gap;
        if (y < work.Top + 8)
            y = work.Top + Math.Max(8, (work.Height - _cardH) / 2);

        _winX = x - _padPx;
        _winY = y - _padPx;

        _buttons.Clear();
        float btnH = MathF.Round(30f * s);
        float btnY = _cardH - MathF.Round(14f * s) - btnH;
        float rightX = _cardW - MathF.Round(16f * s);
        float closeW = MathF.Round(30f * s);
        _buttons.Add((new RectangleF(rightX - closeW, MathF.Round(10f * s), closeW, MathF.Round(26f * s)), 3, "", false));

        if (_payload.Kind == QrPayloadKind.Url)
        {
            float openW = MathF.Round(104f * s);
            float copyW = MathF.Round(84f * s);
            float gapBtn = MathF.Round(8f * s);
            _buttons.Add((new RectangleF(rightX - openW, btnY, openW, btnH), 1, "↵ 打开链接", true));
            _buttons.Add((new RectangleF(rightX - openW - gapBtn - copyW, btnY, copyW, btnH), 2, "复制链接", false));
        }
        else if (_payload.Kind == QrPayloadKind.Wifi)
        {
            string primaryLabel = "↵ " + _payload.PrimaryActionLabel;
            float primW = MathF.Round(104f * s);
            float copyAllW = MathF.Round(84f * s);
            float gapBtn = MathF.Round(8f * s);
            _buttons.Add((new RectangleF(rightX - primW, btnY, primW, btnH), 1, primaryLabel, true));
            _buttons.Add((new RectangleF(rightX - primW - gapBtn - copyAllW, btnY, copyAllW, btnH), 2, "复制全部", false));
        }
        else
        {
            float copyW = MathF.Round(104f * s);
            _buttons.Add((new RectangleF(rightX - copyW, btnY, copyW, btnH), 1, "↵ 复制内容", true));
        }
    }

    private void Render()
    {
        if (_closed || _dib == null || _hwnd == 0) return;
        var t = NativeTheme.Current;
        float s = _scale;
        _dib.ClearTransparent();

        using var g = Graphics.FromImage(_dib.Canvas);
        NativeDraw.ConfigureGraphics(g);
        var frame = new RectangleF(_padPx, _padPx, _cardW, _cardH);

        _dib.PaintPopupCard(g, frame, s, t, cg =>
        {
            float px = frame.X;
            float py = frame.Y;
            float padX = MathF.Round(16f * s);

            // Top Brand Yellow accent bar (SinE-Win precision cue)
            NativeDraw.FillRect(cg, new RectangleF(px, py, _cardW, MathF.Max(2f, MathF.Round(2f * s))), t.AccentFill);

            // Kind badge + Title (domain / SSID / type)
            float badgeW = MathF.Ceiling(NativeDraw.MeasureRoleText(_payload.KindLabel, SineTextRole.Micro, s, dark: t.Dark).Width * s + 14f * s);
            float badgeH = MathF.Round(20f * s);
            var badgeRect = new RectangleF(px + padX, py + MathF.Round(13f * s), badgeW, badgeH);
            NativeDraw.DrawBadge(cg, t, badgeRect, _payload.KindLabel,
                _payload.Kind == QrPayloadKind.Url ? StatusTone.Info : StatusTone.Neutral, s);

            float titleX = badgeRect.Right + MathF.Round(8f * s);
            float titleW = Math.Max(40f * s, _cardW - (titleX - px) - MathF.Round(52f * s));
            NativeDraw.DrawRoleText(cg, _payload.DisplayTitle,
                new RectangleF(titleX, py + MathF.Round(10f * s), titleW, MathF.Round(26f * s)),
                SineTextRole.Control, s, t.InkPrimary, strong: true, dark: t.Dark);

            // Body preview
            float bodyY = py + MathF.Round(42f * s);
            float bodyH = Math.Max(20f * s, _cardH - MathF.Round(96f * s));
            NativeDraw.DrawRoleText(cg, _payload.PrimaryText,
                new RectangleF(px + padX, bodyY, _cardW - padX * 2f, bodyH),
                SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark,
                vAlign: StringAlignment.Near, multiline: true, ellipsis: true);

            // Bottom subtle hint on the left
            string footerHint = _payload.SecondaryText ?? "Esc 关闭";
            NativeDraw.DrawRoleText(cg, footerHint,
                new RectangleF(px + padX, py + _cardH - MathF.Round(42f * s), MathF.Round(140f * s), MathF.Round(28f * s)),
                SineTextRole.Micro, s, t.InkTertiary, dark: t.Dark);

            // Buttons
            for (int i = 0; i < _buttons.Count; i++)
            {
                var (rel, id, label, primary) = _buttons[i];
                var br = new RectangleF(px + rel.X, py + rel.Y, rel.Width, rel.Height);
                bool hov = i == _hoverBtn;
                bool prs = i == _pressedBtn;

                if (id == 3)
                {
                    if (hov || prs) NativeDraw.FillRect(cg, br, prs ? t.BgMuted : t.BgSubtle);
                    NativeDraw.DrawSineIcon(cg, SineIconId.Close, br, 12f, s, hov ? t.IconSelected : t.IconAction);
                    continue;
                }

                if (primary)
                {
                    Color fill = prs ? t.AccentHover : hov ? t.AccentHover : t.AccentFill;
                    NativeDraw.FillRect(cg, br, fill);
                    NativeDraw.DrawRoleText(cg, label, br, SineTextRole.Caption, s, t.AccentInk, strong: true, dark: false, hAlign: StringAlignment.Center);
                }
                else
                {
                    NativeDraw.FillRect(cg, br, prs ? t.BgMuted : hov ? t.BgSubtle : t.BgSurface);
                    NativeDraw.StrokeInsetBox(cg, br, 1, hov ? t.BorderStrong : t.BorderControl);
                    NativeDraw.DrawRoleText(cg, label, br, SineTextRole.Caption, s, t.InkPrimary, dark: t.Dark, hAlign: StringAlignment.Center);
                }
            }
        }, cornerRadius: 0f, shadowOffset: 3f);

        g.Flush();
        _dib.PresentLayered(_hwnd, _winX, _winY);
    }

    private void ExecutePrimary()
    {
        if (_payload.Kind == QrPayloadKind.Url && !string.IsNullOrEmpty(_payload.OpenUrl))
        {
            try
            {
                Process.Start(new ProcessStartInfo(_payload.OpenUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _onFeedback?.Invoke("无法打开链接：" + ex.Message);
            }
            Close();
            return;
        }

        CopyAndClose(_payload.CopyValue, _payload.Kind == QrPayloadKind.Wifi ? "已复制 Wi-Fi 信息" : "已复制二维码内容");
    }

    private void ExecuteSecondary()
    {
        string text = _payload.Kind == QrPayloadKind.Wifi ? _payload.RawText : _payload.CopyValue;
        CopyAndClose(text, _payload.Kind == QrPayloadKind.Url ? "已复制链接" : "已复制全部内容");
    }

    private void CopyAndClose(string text, string okMsg)
    {
        try
        {
            WindowsClipboard.SetText(text);
            _onFeedback?.Invoke(okMsg);
        }
        catch (Exception ex)
        {
            _onFeedback?.Invoke("复制失败：" + ex.Message);
        }
        Close();
    }

    private int HitButton(nint lp)
    {
        float x = (short)(lp.ToInt64() & 0xFFFF) - _padPx;
        float y = (short)((lp.ToInt64() >> 16) & 0xFFFF) - _padPx;
        for (int i = 0; i < _buttons.Count; i++)
            if (_buttons[i].Rect.Contains(x, y)) return i;
        return -1;
    }

    private nint WndProc(nint hwnd, int msg, nint wp, nint lp)
    {
        switch (msg)
        {
            case Win32.WM_ACTIVATE:
                if (((int)wp & 0xFFFF) == 0 && !_closed)
                    Close();
                return 0;

            case Win32.WM_KEYDOWN:
                int vk = (int)wp;
                if (vk == 0x1B /* Esc */) { Close(); return 0; }
                if (vk == 0x0D /* Enter */) { ExecutePrimary(); return 0; }
                if (vk == 'C')
                {
                    if (_payload.Kind == QrPayloadKind.Url) ExecuteSecondary();
                    else ExecutePrimary();
                    return 0;
                }
                return 0;

            case Win32.WM_MOUSEMOVE:
                if (!_tracking)
                {
                    var tme = new Win32.TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(), dwFlags = 0x00000002 /* TME_LEAVE */, hwndTrack = hwnd };
                    Win32.TrackMouseEvent(ref tme);
                    _tracking = true;
                }
                int hit = HitButton(lp);
                if (hit != _hoverBtn)
                {
                    _hoverBtn = hit;
                    Render();
                }
                return 0;

            case Win32.WM_MOUSELEAVE:
                _tracking = false;
                if (_hoverBtn != -1 || _pressedBtn != -1)
                {
                    _hoverBtn = _pressedBtn = -1;
                    Render();
                }
                return 0;

            case Win32.WM_LBUTTONDOWN:
                _pressedBtn = HitButton(lp);
                if (_pressedBtn >= 0) Render();
                return 0;

            case Win32.WM_LBUTTONUP:
                int up = HitButton(lp);
                int down = _pressedBtn;
                _pressedBtn = -1;
                if (up >= 0 && up == down)
                {
                    int id = _buttons[up].Id;
                    if (id == 1) ExecutePrimary();
                    else if (id == 2) ExecuteSecondary();
                    else if (id == 3) Close();
                }
                else
                {
                    Render();
                }
                return 0;
        }
        return Win32.DefWindowProcW(hwnd, msg, wp, lp);
    }

    private static nint StaticWndProc(nint hwnd, int msg, nint wp, nint lp) =>
        Instances.TryGetValue(hwnd, out var card) ? card.WndProc(hwnd, msg, wp, lp) : Win32.DefWindowProcW(hwnd, msg, wp, lp);

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        nint h = _hwnd;
        _hwnd = 0;
        if (h != 0)
        {
            Instances.TryRemove(h, out _);
            Win32.DestroyWindow(h);
        }
        _dib?.Dispose();
        _dib = null;
        _onClosed();
    }

    public void Dispose() => Close();
}
