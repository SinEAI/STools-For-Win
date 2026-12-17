using System.Drawing;
using System.Runtime.InteropServices;
using STools.Ai;
using STools.Contracts;
using STools.Desktop.NativeUi;
using STools.Features.Translation;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// 1:1 physical-pixel in-place translation pin overlay:
/// - Canvas stays 100% pure translated pixels (zero buttons or badges ever drawn inside the screenshot rect!);
/// - Supports unlimited concurrent region pins + dragging to compare side-by-side;
/// - 0ms cached mode switching with Space / Left / Right;
/// - Paired with an external, DPI-scaled, SinE-styled floating action strip anchored outside the pin.
/// </summary>
internal sealed class NativeResultOverlay : NativeOverlayWindowBase
{
    private readonly TranslationSession _session;
    private readonly Bitmap _original;
    private readonly bool _fullScreen;
    private readonly nint _previousForeground;
    private readonly AiServices _aiServices;
    private readonly IHostSignals _hub;
    private readonly IUiDispatcher _ui;
    private readonly Action _onClosed;
    private readonly List<string> _modes;
    private readonly NativeActionStrip _strip;
    private readonly Action _onThemeChanged;

    private Rectangle _windowBounds;
    private Bitmap? _currentRendered;
    private int _modeIndex;
    private int _displayedModeIndex;
    private int _renderGeneration;
    private CancellationTokenSource? _renderCts;

    private string? _statusText = "识别中…";
    private string? _toastText;
    private int _copiedFeedbackKind; // 0 = none, 1 = translation copied, 2 = original copied
    private System.Threading.Timer? _toastTimer;
    private System.Threading.Timer? _hoverCheckTimer;

    private bool _hovered;
    private bool _trackingLeave;
    private bool _peekingByKey;
    private bool _peekingByStrip;
    private bool PeekingOriginal => _peekingByKey || _peekingByStrip;
    private Point? _dragStartCursor;
    private Point _dragStartWindow;
    private bool _dragMoved;
    private long _lastClickUpTick;
    private Point _lastClickUpPos;
    private Rectangle? _flashBlockRect;
    private System.Threading.Timer? _flashBlockTimer;

    public NativeResultOverlay(
        TranslationSession session,
        Bitmap original,
        Rectangle bounds,
        bool fullScreen,
        nint previousForeground,
        AiServices aiServices,
        IHostSignals hub,
        IUiDispatcher ui,
        Action onClosed)
        : base(bounds, LoadCursorW(0, (nint)32512 /* IDC_ARROW */))
    {
        _session = session;
        _original = original.Clone();
        _windowBounds = bounds;
        _fullScreen = fullScreen;
        _previousForeground = previousForeground;
        _aiServices = aiServices;
        _hub = hub;
        _ui = ui;
        _onClosed = onClosed;
        _modes = Modes.Cycle(aiServices);

        _strip = new NativeActionStrip(
            ownerHwnd: Handle,
            onStepMode: delta => { EnsureOverlayFocus(); StepMode(delta); },
            onCopyTranslation: () => { EnsureOverlayFocus(); CopyTranslation(); },
            onCopyOriginal: () => { EnsureOverlayFocus(); CopyOriginal(); },
            onClose: Close,
            onPointerEntered: () => SetHovered(true),
            onPointerLeft: ScheduleHoverCheck,
            onPeekOriginal: SetStripPeek);

        _onThemeChanged = () => _ui.BeginInvoke(() =>
        {
            if (IsClosed) return;
            RedrawAndInvalidate();
            SyncCompanionStrip();
        });
        _hub.ThemeChanged += _onThemeChanged;

        // Pre-paint the exact original bitmap BEFORE ShowWindow -> completely invisible transition!
        RedrawSurface();
        ShowAndActivate();
        SyncCompanionStrip();
        _ = SwitchOrRenderModeAsync(0, announceToast: false);
    }

    private string CurrentMode => _modes.Count == 0 ? "" : _modes[Math.Clamp(_modeIndex, 0, _modes.Count - 1)];
    private string DisplayedMode => _modes.Count == 0 ? "" : _modes[Math.Clamp(_displayedModeIndex, 0, _modes.Count - 1)];

    private double DpiScale => Handle != 0 ? Math.Max(1.0, DesktopCapture.GetDpiForWindow(Handle) / 96.0) : 1.0;

    private void EnsureOverlayFocus() => ActivateForKeys();

    private void SetStripPeek(bool peek)
    {
        if (IsClosed || _peekingByStrip == peek) return;
        bool before = PeekingOriginal;
        _peekingByStrip = peek;
        if (PeekingOriginal != before) RedrawAndInvalidate();
    }

    private async Task SwitchOrRenderModeAsync(int targetIndex, bool announceToast)
    {
        if (IsClosed) return;
        if (_modes.Count == 0)
        {
            _statusText = null;
            ShowToast("当前没有可用的翻译模式，请在「屏幕翻译」设置中开启对应开关或调整模式", 2600);
            return;
        }
        targetIndex = Math.Clamp(targetIndex, 0, _modes.Count - 1);
        string mode = _modes[targetIndex];
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _renderCts = new CancellationTokenSource();
        var token = _renderCts.Token;
        int gen = ++_renderGeneration;

        if (!Modes.Available(mode, _aiServices, out var why))
        {
            _statusText = null;
            _modeIndex = _displayedModeIndex;
            ShowToast(Modes.Label(mode) + "：" + why, 2200);
            return;
        }

        // Fast path: 0ms switch if already rendered in session memory cache!
        if (_session.TryGetCachedBitmap(mode, out var cached) && cached != null)
        {
            _displayedModeIndex = targetIndex;
            _modeIndex = targetIndex;
            _currentRendered = cached;
            _statusText = null;
            RedrawAndInvalidate();
            if (announceToast) ShowToast(Modes.IsParaphrase(mode) ? Modes.Label(mode) + " · 仅供理解" : Modes.Label(mode), Modes.IsParaphrase(mode) ? 2200 : 1100);
            else SyncCompanionStrip();
            return;
        }

        _statusText = Modes.Label(mode) + "…";
        SyncCompanionStrip();

        try
        {
            var rendered = await _session.RenderSharedAsync(mode, token);
            _ui.BeginInvoke(() =>
            {
                if (IsClosed || gen != _renderGeneration) return;
                _displayedModeIndex = targetIndex;
                _modeIndex = targetIndex;
                _currentRendered = rendered;
                _statusText = null;
                RedrawAndInvalidate();
                if (announceToast || _session.HasPartialWarning || _session.Message is "未识别到文字" or "无需翻译")
                    ShowToast(_session.Message, _session.HasPartialWarning ? 2400 : 1500);
                else
                    SyncCompanionStrip();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _ui.BeginInvoke(() =>
            {
                if (IsClosed || gen != _renderGeneration) return;
                _statusText = null;
                _modeIndex = _displayedModeIndex;
                ShowToast(Modes.Describe(ex), 2600);
            });
        }
    }

    private void StepMode(int delta)
    {
        if (IsClosed) return;
        if (_modes.Count == 0)
        {
            ShowToast("当前没有可用的翻译模式，请在「屏幕翻译」设置中调整", 2000);
            return;
        }
        if (_modes.Count < 2)
        {
            ShowToast(Modes.Label(DisplayedMode) + "（仅启用此模式）", 1200);
            return;
        }
        _modeIndex = ((_modeIndex + delta) % _modes.Count + _modes.Count) % _modes.Count;
        _ = SwitchOrRenderModeAsync(_modeIndex, announceToast: true);
    }

    private void CopyTranslation()
    {
        if (string.IsNullOrEmpty(DisplayedMode))
        {
            ShowToast("暂无可复制译文", 1200);
            return;
        }
        var text = _session.CopyText(DisplayedMode);
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowToast("暂无可复制译文", 1200);
            return;
        }
        try
        {
            WindowsClipboard.SetText(text);
            ShowCopyFeedback(1, "已复制译文");
        }
        catch (Exception ex) { ShowToast(ex.Message, 2000); }
    }

    private void CopyOriginal()
    {
        var text = _session.OriginalText;
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowToast("暂无原文", 1200);
            return;
        }
        try
        {
            WindowsClipboard.SetText(text);
            ShowCopyFeedback(2, "已复制原文");
        }
        catch (Exception ex) { ShowToast(ex.Message, 2000); }
    }

    private void CopyBlockAt(Point clientPt, bool copyOriginal)
    {
        if (!copyOriginal && string.IsNullOrEmpty(DisplayedMode))
            return;
        if (!_session.TryHitBlockText(clientPt.X, clientPt.Y, DisplayedMode, copyOriginal, out var text, out var hitRect))
            return;
        try
        {
            WindowsClipboard.SetText(text);
            FlashCopiedBlock(hitRect);
            ShowToast(copyOriginal ? "已复制该段原文" : "已复制该段译文", 1300);
        }
        catch (Exception ex) { ShowToast(ex.Message, 2000); }
    }

    private void FlashCopiedBlock(Rectangle rect)
    {
        rect.Inflate(3, 2);
        rect.Intersect(new Rectangle(0, 0, Math.Max(1, Surface.Width - 1), Math.Max(1, Surface.Height - 1)));
        _flashBlockRect = rect;
        RedrawAndInvalidate();
        _flashBlockTimer?.Dispose();
        _flashBlockTimer = new System.Threading.Timer(_ =>
        {
            _ui.BeginInvoke(() =>
            {
                if (IsClosed) return;
                _flashBlockRect = null;
                RedrawAndInvalidate();
            });
        }, null, 280, Timeout.Infinite);
    }

    private void ShowCopyFeedback(int kind, string fallbackToast)
    {
        _copiedFeedbackKind = kind;
        _toastText = _hovered ? null : fallbackToast;
        ArmClearFeedbackTimer(1100);
        SyncCompanionStrip();
    }

    private void ShowToast(string text, int durationMs)
    {
        _copiedFeedbackKind = 0;
        _toastText = text;
        ArmClearFeedbackTimer(durationMs);
        SyncCompanionStrip();
    }

    private void ArmClearFeedbackTimer(int durationMs)
    {
        _toastTimer?.Dispose();
        _toastTimer = new System.Threading.Timer(_ =>
        {
            _ui.BeginInvoke(() =>
            {
                if (IsClosed) return;
                _toastText = null;
                _copiedFeedbackKind = 0;
                SyncCompanionStrip();
            });
        }, null, durationMs, Timeout.Infinite);
    }

    private void SetHovered(bool hovered)
    {
        if (IsClosed) return;
        _hoverCheckTimer?.Dispose();
        _hoverCheckTimer = null;
        if (_hovered == hovered) return;
        _hovered = hovered;
        SyncCompanionStrip();
    }

    private void ScheduleHoverCheck()
    {
        if (IsClosed) return;
        _hoverCheckTimer?.Dispose();
        _hoverCheckTimer = new System.Threading.Timer(_ =>
        {
            _ui.BeginInvoke(() =>
            {
                if (IsClosed) return;
                if (_dragStartCursor != null) return;
                var cur = DesktopCapture.CursorPosition;
                bool insideStrip = _strip.IsVisible && _strip.Bounds.Contains(cur);
                bool insidePinOrBridge = false;
                if (_fullScreen)
                {
                    int hotZoneBottom = _windowBounds.Top + (int)Math.Round(68 * DpiScale);
                    var hotZone = new Rectangle(_windowBounds.Left, _windowBounds.Top, _windowBounds.Width, hotZoneBottom - _windowBounds.Top);
                    insidePinOrBridge = hotZone.Contains(cur);
                }
                else
                {
                    insidePinOrBridge = _windowBounds.Contains(cur);
                    if (!insidePinOrBridge && _strip.IsVisible)
                    {
                        var gapBridge = Rectangle.Union(_windowBounds, _strip.Bounds);
                        insidePinOrBridge = gapBridge.Contains(cur) &&
                            cur.X >= _strip.Bounds.Left - 8 && cur.X <= Math.Max(_windowBounds.Right, _strip.Bounds.Right) + 8;
                    }
                }
                if (!insideStrip && !insidePinOrBridge)
                    SetHovered(false);
            });
        }, null, 150, Timeout.Infinite);
    }

    private void SyncCompanionStrip()
    {
        if (IsClosed || _strip.IsClosed) return;
        string? notice = _statusText ?? _toastText;
        bool shouldShow = _hovered || !string.IsNullOrEmpty(notice);
        if (!shouldShow)
        {
            _strip.Hide();
            return;
        }
        _strip.Present(
            anchorBounds: _windowBounds,
            fullScreen: _fullScreen,
            dpiScale: DpiScale,
            interactive: _hovered,
            modeLabel: Modes.Label(DisplayedMode),
            isAiMode: Modes.UsesAi(DisplayedMode),
            noticeText: notice,
            copiedKind: _copiedFeedbackKind,
            darkTheme: NativeTheme.IsDark,
            canSwitchMode: _modes.Count > 1);
    }

    private void RedrawAndInvalidate()
    {
        if (IsClosed) return;
        RedrawSurface();
        Invalidate();
    }

    private void RedrawSurface()
    {
        var baseImg = PeekingOriginal ? _original : (_currentRendered ?? _original);
        Surface.Canvas.CopyPixelsFrom(baseImg, new Rectangle(0, 0, Math.Min(baseImg.Width, Surface.Width), Math.Min(baseImg.Height, Surface.Height)), 0, 0);

        bool needBorder = !_fullScreen;
        bool needFlash = _flashBlockRect is { Width: > 1, Height: > 1 };
        if (!needBorder && !needFlash) return;

        using var g = Graphics.FromImage(Surface.Canvas);
        if (needBorder)
        {
            var t = NativeTheme.Current;
            bool isAiMode = Modes.UsesAi(DisplayedMode);
            var borderColor = isAiMode
                ? Color.FromArgb(220, t.BrandYellow)
                : t.PopupBorder;
            g.DrawRectangle(borderColor, new RectangleF(0.5f, 0.5f, Math.Max(1, Surface.Width - 1), Math.Max(1, Surface.Height - 1)), 1f);
        }

        if (_flashBlockRect is { Width: > 1, Height: > 1 } flash)
        {
            var flashFill = NativeTheme.IsDark ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(28, 28, 28, 28);
            var flashEdge = NativeTheme.IsDark ? Color.FromArgb(225, 242, 242, 242) : Color.FromArgb(215, 28, 28, 28);
            g.FillRectangle(flashFill, flash);
            g.DrawRectangle(flashEdge, new RectangleF(flash.X + 0.5f, flash.Y + 0.5f, flash.Width, flash.Height), 1.5f);
        }
        g.Flush();
    }

    protected override nint HandleMessage(nint hwnd, int msg, nint wp, nint lp)
    {
        switch (msg)
        {
            case WM_MOUSEMOVE:
                if (!_trackingLeave)
                {
                    var tme = new TrackMouseEventData
                    {
                        CbSize = (uint)Marshal.SizeOf<TrackMouseEventData>(),
                        DwFlags = 0x00000002, // TME_LEAVE
                        HwndTrack = hwnd
                    };
                    _trackingLeave = TrackMouseEvent(ref tme);
                }
                if (_fullScreen)
                {
                    var pt = UnpackPoint(lp);
                    if (pt.Y <= (int)Math.Round(64 * DpiScale))
                        SetHovered(true);
                    else if (_hovered && !_strip.Bounds.Contains(DesktopCapture.CursorPosition))
                        ScheduleHoverCheck();
                }
                else
                {
                    SetHovered(true);
                }

                if (_dragStartCursor is { } startCur && !_fullScreen)
                {
                    var cur = DesktopCapture.CursorPosition;
                    int dx = cur.X - startCur.X;
                    int dy = cur.Y - startCur.Y;
                    // 超过 3px 移动才真正进入拖动，保证双击单块复制时贴图纹丝不动
                    if (!_dragMoved && (Math.Abs(dx) > 3 || Math.Abs(dy) > 3))
                        _dragMoved = true;
                    if (_dragMoved)
                    {
                        int nx = _dragStartWindow.X + dx;
                        int ny = _dragStartWindow.Y + dy;
                        _windowBounds.Location = new Point(nx, ny);
                        SetWindowPos(hwnd, 0, nx, ny, 0, 0, 0x0001 | 0x0004 | 0x0010); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
                        _strip.MoveAnchor(_windowBounds, _fullScreen, DpiScale);
                    }
                }
                return 0;

            case WM_MOUSELEAVE:
                _trackingLeave = false;
                ScheduleHoverCheck();
                return 0;

            case WM_LBUTTONDOWN:
                EnsureOverlayFocus();
                _dragMoved = false;
                if (!_fullScreen)
                {
                    _dragStartCursor = DesktopCapture.CursorPosition;
                    _dragStartWindow = _windowBounds.Location;
                    SetCapture(hwnd);
                }
                return 0;

            case WM_LBUTTONUP:
                var upPt = UnpackPoint(lp);
                bool wasDrag = _dragMoved;
                _dragMoved = false;
                if (_dragStartCursor != null)
                {
                    _dragStartCursor = null;
                    ReleaseCapture();
                    if (wasDrag) SyncCompanionStrip();
                }
                if (!wasDrag)
                {
                    long now = Environment.TickCount64;
                    long dblMs = Math.Clamp(GetDoubleClickTime(), 250u, 700u);
                    if (_lastClickUpTick != 0 &&
                        now - _lastClickUpTick <= dblMs &&
                        Math.Abs(upPt.X - _lastClickUpPos.X) <= 4 &&
                        Math.Abs(upPt.Y - _lastClickUpPos.Y) <= 4)
                    {
                        _lastClickUpTick = 0;
                        bool shift = (GetKeyState(0x10 /* VK_SHIFT */) & 0x8000) != 0;
                        CopyBlockAt(upPt, copyOriginal: shift);
                    }
                    else
                    {
                        _lastClickUpTick = now;
                        _lastClickUpPos = upPt;
                    }
                }
                else
                {
                    _lastClickUpTick = 0;
                }
                return 0;

            case WM_CAPTURECHANGED:
            case WM_CANCELMODE:
                if (_dragStartCursor != null)
                {
                    _dragStartCursor = null;
                    _dragMoved = false;
                    SyncCompanionStrip();
                }
                return 0;

            case WM_RBUTTONDOWN:
                return 0; // Swallow down so underlying window never gets orphan right-up

            case WM_RBUTTONUP:
                Close();
                return 0;

            case WM_KEYDOWN:
                int vk = wp.ToInt32();
                bool ctrl = (GetKeyState(0x11) & 0x8000) != 0;
                if (vk == 0x1B) { Close(); return 0; } // Escape
                if (vk == 0x09) // Hold Tab -> 0ms peek original image
                {
                    if (!_peekingByKey)
                    {
                        bool before = PeekingOriginal;
                        _peekingByKey = true;
                        if (PeekingOriginal != before) RedrawAndInvalidate();
                    }
                    return 0;
                }
                if (vk is 0x20 or 0x27) { StepMode(1); return 0; } // Space or Right
                if (vk == 0x25) { StepMode(-1); return 0; } // Left
                if (ctrl && vk == 'C') { CopyTranslation(); return 0; } // Ctrl+C copies translation!
                break;

            case WM_KEYUP:
                if (wp.ToInt32() == 0x09 && _peekingByKey)
                {
                    bool before = PeekingOriginal;
                    _peekingByKey = false;
                    if (PeekingOriginal != before) RedrawAndInvalidate();
                    return 0;
                }
                break;

            case WM_KILLFOCUS:
                if (_peekingByKey)
                {
                    bool before = PeekingOriginal;
                    _peekingByKey = false;
                    if (PeekingOriginal != before) RedrawAndInvalidate();
                }
                break;
        }
        return base.HandleMessage(hwnd, msg, wp, lp);
    }

    protected override void OnDisposed()
    {
        _hub.ThemeChanged -= _onThemeChanged;
        _hoverCheckTimer?.Dispose();
        _toastTimer?.Dispose();
        _flashBlockTimer?.Dispose();
        _renderCts?.Cancel();
        _renderCts?.Dispose();
        _strip.Close();
        _session.Dispose();
        _original.Dispose();
        _onClosed();
        if (_fullScreen)
            DesktopCapture.RestoreForeground(_previousForeground);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventData
    {
        public uint CbSize;
        public uint DwFlags;
        public nint HwndTrack;
        public uint DwHoverTime;
    }

    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TrackMouseEventData tme);
}
