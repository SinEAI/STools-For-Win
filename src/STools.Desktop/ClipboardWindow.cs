using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using SinE.Icons;
using SinE.Typography;
using STools.Desktop.NativeUi;
using STools.Features.ClipboardHistory;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// 「一线」剪贴板历史浮窗（Alt+V）—— 与 SearchWindow 同源的单面极简工具：
/// 单行顶栏（内联 0px 品牌黄范围胶囊）+ 开放式无框内容行 + 悬停/选中静默轻操作，
/// 缩略图后台限流降采样并经 Direct2D FrameDrawBitmap 安全绘制，关闭即彻底释放 0 MB。
/// </summary>
internal sealed class ClipboardWindow : IDisposable
{
    private const string ClassName = "SinE.STools.ClipboardLine.v8";
    private const nuint CaretTimerId = 1;
    private const nuint AnimTimerId = 2;
    private static bool _registered;
    private static ClipboardWindow? _active;

    private static readonly string[] TabLabels = ["全部", "图片", "固定"];

    private readonly AppHost _host;
    private readonly ImeTextInput _search = new() { Placeholder = "搜索剪贴板…" };
    private List<ClipboardEntry> _entries = [];

    private nint _hwnd;
    internal LayeredDib? _dib;

    // Zero-GDI background thumbnail cache (pure managed PBGRA byte[], disposed/cleared on HidePopup -> 0 MB idle)
    private sealed record ThumbData(int Width, int Height, byte[] Pixels);
    private readonly Dictionary<string, ThumbData> _thumbCache = [];
    private readonly HashSet<string> _thumbLoading = [];
    private readonly HashSet<string> _thumbFailed = [];
    private readonly List<ClipboardEntry> _pendingThumbRequests = [];
    private readonly SemaphoreSlim _thumbGate = new(2, 2);
    private int _thumbEpoch;
    private bool _thumbRepaintQueued;

    private RectangleF _editorRect;
    private RectangleF _scopeChipRect;
    private bool _scopeChipHovered;
    private float _contentWidth = WinLogW;
    private float _maxContentHeight = MaxWinLogH;
    private float _contentHeight = HeaderH + 60f;
    private float _scale = 1f;
    private int _screenX, _screenY, _winW, _winH;
    private Rectangle _lastWorkArea;
    private int _selected;
    private int _hover = -1;
    private int _hoverHit = -1;
    private readonly SmoothScroll _listScroll = new();
    private readonly SmoothValue _enterProgress = new(1f, 0.005f);
    private bool _animTimerRunning;
    private int _tabIdx;
    private bool _visible;
    private bool _activating;
    private bool _tracking;
    private bool _caretOn = true;
    private int _modalDepth;
    private nint _previousFg;
    private PopupOutsideClickMonitor? _outsideClickMonitor;

    private readonly List<(RectangleF Rect, Action OnClick)> _clickHits = [];
    private readonly List<(float TopDip, float HeightDip)> _rowLayout = [];
    private float _totalListHeightDip;
    private Action? _onClipboardChanged;

    private const float Pad = 22f;
    private const float WinLogW = 540f;
    private const float MaxWinLogH = 468f;
    private const float HeaderH = 50f;
    private const float ListPadY = 6f;
    private const float RowCompactH = 44f;
    private const float RowTwoLineH = 62f;
    private const float RowImageH = 68f;
    private const float EmptyBodyH = 48f;

    public bool IsVisible => _visible;
    internal nint Handle => _hwnd;
    internal int EntryCount => _entries.Count;
    internal int SelectedIndex => _selected;
    internal int CurrentTabIndex => _tabIdx;
    internal string? SelectedLabel => _selected >= 0 && _selected < _entries.Count ? _entries[_selected].Label : null;
    internal float LastScale => _scale;
    internal void EditCurrentViaDialogForE2e() { if (_selected >= 0 && _selected < _entries.Count) _ = EditEntryDialogAsync(_entries[_selected]); }
    internal void ShowMenuForSelectedForE2e()
    {
        if (_selected < 0 || _selected >= _entries.Count || _hwnd == 0) return;
        float yDip = _selected < _rowLayout.Count ? _rowLayout[_selected].TopDip - _listScroll.Current + 20f : 20f;
        var pt = new Win32.POINT { X = (int)((Pad + 160f) * _scale), Y = (int)((Pad + HeaderH + ListPadY + yDip) * _scale) };
        Win32.ClientToScreen(_hwnd, ref pt);
        ShowContextMenu(_entries[_selected], pt.X, pt.Y);
    }

    public ClipboardWindow(AppHost host)
    {
        _host = host;
        _search.TextChanged += () => { _listScroll.Reset(); ReloadList(0); };
    }

    public void TogglePopup()
    {
        if (_visible) { HidePopup(true); return; }

        EnsureClass();
        _previousFg = DesktopCapture.Foreground();
        _host.SyncThemeState();
        _visible = true;
        _tabIdx = 0;
        _selected = 0;
        _hover = -1;
        _hoverHit = -1;
        _scopeChipHovered = false;
        _listScroll.Reset();
        _modalDepth = 0;
        _search.SetTextSilent("");

        _scale = DesktopCapture.GetDpiForMonitorOfWindow(_previousFg) / 96f;
        _lastWorkArea = DesktopCapture.WorkAreaForWindow(_previousFg);
        LayoutForWorkArea(_lastWorkArea);

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_LAYERED | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW,
            ClassName, "STools 剪贴板",
            Win32.WS_POPUP,
            _screenX, _screenY, _winW, _winH,
            0, 0, Win32.GetModuleHandleW(null), 0);
        if (_hwnd == 0) { _visible = false; return; }

        _active = this;
        uint windowDpi = Win32.GetDpiForWindow(_hwnd);
        if (windowDpi > 0 && windowDpi / 96f != _scale)
        {
            _scale = windowDpi / 96f;
            _lastWorkArea = DesktopCapture.WorkAreaForWindow(_hwnd);
            LayoutForWorkArea(_lastWorkArea);
        }
        _enterProgress.JumpTo(0.05f);
        _enterProgress.AnimateTo(1f, stiffness: 34f);
        _dib = new LayeredDib(_winW, _winH);
        _caretOn = true;
        Win32.SetTimer(_hwnd, CaretTimerId, 520, 0);

        _onClipboardChanged = () => _host.Dispatcher.BeginInvoke(() =>
        {
            if (!_visible) return;
            string? id = _selected >= 0 && _selected < _entries.Count ? _entries[_selected].Id : null;
            ReloadList(_selected, id);
        });
        _host.Clipboard.Changed += _onClipboardChanged;

        ReloadList(0);
        StartAnimTimer();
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
        _search.UpdateImeWindowPosition(_hwnd);
        _outsideClickMonitor?.Dispose();
        _outsideClickMonitor = new PopupOutsideClickMonitor(_host.Dispatcher, HandleOutsideMouseDown);
    }

    internal RectangleF CardClientBoundsPx() => new(
        Pad * _scale,
        Pad * _scale,
        _contentWidth * _scale,
        _contentHeight * _scale);

    internal bool ContainsCardScreenPoint(Point screenPt)
    {
        if (!_visible || _hwnd == 0 || !Win32.GetWindowRect(_hwnd, out var wr)) return false;
        return CardClientBoundsPx().Contains(screenPt.X - wr.Left, screenPt.Y - wr.Top);
    }

    internal void HandleOutsideMouseDown(Point screenPt)
    {
        if (!_visible || _hwnd == 0) return;
        if (NativeDropdownMenu.ActiveMenu is { } menu)
        {
            if (menu.ContainsScreenPoint(screenPt)) return;
            if (ContainsCardScreenPoint(screenPt))
            {
                NativeDropdownMenu.CloseActive();
                return;
            }
            NativeDropdownMenu.CloseActive();
            if (_modalDepth == 0) HidePopup(false);
            return;
        }
        if (_modalDepth > 0) return;
        if (ContainsCardScreenPoint(screenPt)) return;
        if (_search.IsComposing && Win32.IsImeWindowAtPoint(screenPt)) return;
        HidePopup(false);
    }

    private void RefocusAfterModal()
    {
        if (!_visible || _hwnd == 0) return;
        _activating = true;
        try { Win32.ForceForeground(_hwnd); }
        finally { _activating = false; }
    }

    public bool HidePopup(bool restoreFocus)
    {
        if (!_visible) return false;
        _visible = false;
        _outsideClickMonitor?.Dispose();
        _outsideClickMonitor = null;
        _thumbEpoch++;
        _tracking = false;
        _hover = -1;
        _hoverHit = -1;
        _scopeChipHovered = false;
        _search.OnMouseUp();
        NativeDropdownMenu.CloseActive();

        if (_onClipboardChanged != null)
        {
            _host.Clipboard.Changed -= _onClipboardChanged;
            _onClipboardChanged = null;
        }
        DisposeThumbs();
        _entries.Clear();
        _rowLayout.Clear();

        if (_hwnd != 0)
        {
            Win32.KillTimer(_hwnd, CaretTimerId);
            StopAnimTimer();
            nint h = _hwnd;
            _hwnd = 0;
            if (ReferenceEquals(_active, this)) _active = null;
            NativeModalDialog.CloseOwnedBy(h);
            Win32.DestroyWindow(h);
        }
        _dib?.Dispose();
        _dib = null;

        _host.Tools.Hub.RecordPopupHidden();
        if (restoreFocus && _previousFg != 0 && !DesktopCapture.IsCurrentProcessWindow(_previousFg))
            DesktopCapture.RestoreForeground(_previousFg);

        _host.ScheduleIdleTrim();
        return true;
    }

    public void Close() => HidePopup(false);
    public void Dispose() => Close();

    private void DisposeThumbs()
    {
        _thumbCache.Clear();
        _thumbLoading.Clear();
        _thumbFailed.Clear();
        _pendingThumbRequests.Clear();
        _thumbRepaintQueued = false;
    }

    private void FlushPendingThumbnailLoads()
    {
        if (_pendingThumbRequests.Count == 0 || !_visible) return;
        for (int i = 0; i < _pendingThumbRequests.Count; i++)
            StartThumbnailLoad(_pendingThumbRequests[i]);
        _pendingThumbRequests.Clear();
    }

    private void StartThumbnailLoad(ClipboardEntry entry)
    {
        if (!entry.IsImage || _thumbCache.ContainsKey(entry.Id) || _thumbLoading.Contains(entry.Id) || _thumbFailed.Contains(entry.Id))
            return;
        _thumbLoading.Add(entry.Id);
        int epoch = _thumbEpoch;
        float sc = Math.Max(1f, _scale);
        int maxW = (int)MathF.Ceiling(88f * sc);
        int maxH = (int)MathF.Ceiling(56f * sc);

        _ = Task.Run(async () =>
        {
            bool entered = false;
            try
            {
                await _thumbGate.WaitAsync().ConfigureAwait(false);
                entered = true;
                if (epoch != _thumbEpoch) return;

                byte[]? png = _host.Clipboard.ReadImageBytes(entry);
                if (epoch != _thumbEpoch) return;
                if (png == null || png.Length == 0) throw new InvalidDataException("图片数据不可用。");

                var (tw, th, pixels) = Bitmap.DecodeThumbnailPbgra(png, maxW, maxH);
                var data = new ThumbData(tw, th, pixels);

                _host.Dispatcher.BeginInvoke(() =>
                {
                    _thumbLoading.Remove(entry.Id);
                    if (!_visible || epoch != _thumbEpoch) return;
                    if (_thumbCache.Count >= 48)
                    {
                        string? evict = _thumbCache.Keys.FirstOrDefault(k => k != entry.Id);
                        if (evict != null) _thumbCache.Remove(evict);
                    }
                    _thumbCache[entry.Id] = data;
                    ScheduleThumbRepaint();
                });
            }
            catch (Exception ex)
            {
                STools.Contracts.Logger.For("Clipboard").Warn($"图片缩略图解码失败 ({entry.Id}): {ex.Message}");
                _host.Dispatcher.BeginInvoke(() =>
                {
                    _thumbLoading.Remove(entry.Id);
                    if (epoch == _thumbEpoch) _thumbFailed.Add(entry.Id);
                    if (_visible) ScheduleThumbRepaint();
                });
            }
            finally
            {
                if (entered)
                    try { _thumbGate.Release(); } catch { }
            }
        });
    }

    private void ScheduleThumbRepaint()
    {
        if (_thumbRepaintQueued || !_visible) return;
        _thumbRepaintQueued = true;
        _host.Dispatcher.BeginInvoke(() =>
        {
            _thumbRepaintQueued = false;
            if (_visible) Render();
        });
    }

    private ClipboardFilterKind ActiveFilter => _tabIdx switch
    {
        1 => ClipboardFilterKind.Images,
        2 => ClipboardFilterKind.Pinned,
        _ => ClipboardFilterKind.All
    };

    private void ReloadList(int? preserveIdx = null, string? preserveId = null)
    {
        _entries = _host.Clipboard.Query(_search.Text, ActiveFilter).ToList();
        int match = preserveId == null ? -1 : _entries.FindIndex(entry => entry.Id == preserveId);
        _selected = match >= 0 ? match : _entries.Count == 0 ? -1 : Math.Clamp(preserveIdx ?? 0, 0, _entries.Count - 1);
        RebuildRowLayout();
        UpdateDynamicHeight();
        EnsureSelectionInView();
        Render();
    }

    private float ListViewportHeightLogical => Math.Max(RowCompactH, _contentHeight - HeaderH - ListPadY * 2f);

    private void RebuildRowLayout()
    {
        _rowLayout.Clear();
        float y = 0f;
        for (int i = 0; i < _entries.Count; i++)
        {
            float h = ComputeRowHeightDip(_entries[i]);
            _rowLayout.Add((y, h));
            y += h;
        }
        _totalListHeightDip = y;
    }

    private float ComputeRowHeightDip(ClipboardEntry e)
    {
        if (e.IsImage) return RowImageH;
        if (e.IsFiles) return RowCompactH;
        if (TryParseHexColor(e.Text.Trim(), out _)) return RowCompactH;

        // Fast, zero-jank 1-line vs 2-line classification (keeps 200+ entry reloads < 0.5ms)
        string body = NormalizeSnippet(e);
        if (body.Contains('\n')) return RowTwoLineH;
        int visualUnits = 0;
        for (int i = 0; i < body.Length && visualUnits < 60; i++)
            visualUnits += body[i] > 0x7F ? 2 : 1;
        return visualUnits > 44 ? RowTwoLineH : RowCompactH;
    }

    private static string NormalizeSnippet(ClipboardEntry e)
    {
        string raw = e.Text.Trim();
        if (raw.Length > 220) raw = raw[..220];
        var lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        string first = "";
        string second = "";
        foreach (string l in lines)
        {
            string t = l.Trim();
            if (t.Length == 0) continue;
            if (first.Length == 0) first = t;
            else { second = t; break; }
        }
        string body = second.Length > 0 ? $"{first}\n{second}" : first;
        return e.Label.Length > 0 ? $"{e.Label} · {body}" : body;
    }

    private void UpdateDynamicHeight()
    {
        float desired = _entries.Count == 0
            ? HeaderH + EmptyBodyH
            : HeaderH + ListPadY * 2f + _totalListHeightDip;
        _contentHeight = Math.Clamp(desired, HeaderH + EmptyBodyH, _maxContentHeight);
        if (_lastWorkArea.Width > 0 && _lastWorkArea.Height > 0)
        {
            _winW = Math.Min(_lastWorkArea.Width, (int)MathF.Ceiling((_contentWidth + Pad * 2f) * _scale));
            _winH = Math.Min(_lastWorkArea.Height, (int)MathF.Ceiling((_contentHeight + Pad * 2f) * _scale));
        }
        else
        {
            _winW = (int)MathF.Ceiling((_contentWidth + Pad * 2f) * _scale);
            _winH = (int)MathF.Ceiling((_contentHeight + Pad * 2f) * _scale);
        }
    }

    private void StartAnimTimer()
    {
        if (_animTimerRunning || _hwnd == 0 || !_visible) return;
        _animTimerRunning = true;
        Win32.SetTimer(_hwnd, AnimTimerId, 8, 0);
    }

    private void StopAnimTimer()
    {
        if (!_animTimerRunning || _hwnd == 0) return;
        _animTimerRunning = false;
        Win32.KillTimer(_hwnd, AnimTimerId);
    }

    private void EnsureSelectionInView(bool animate = false)
    {
        if (_entries.Count == 0 || _rowLayout.Count != _entries.Count)
        {
            _selected = -1;
            _listScroll.Reset();
            return;
        }
        float viewH = ListViewportHeightLogical;
        float maxScroll = Math.Max(0f, _totalListHeightDip - viewH);
        _listScroll.Clamp(maxScroll);
        var (top, h) = _rowLayout[_selected];
        float target = _listScroll.Target;
        if (top < target) target = top;
        else if (top + h > target + viewH) target = top + h - viewH;
        target = Math.Clamp(target, 0f, maxScroll);
        if (animate)
        {
            if (_listScroll.AnimateTo(target, stiffness: 30f)) StartAnimTimer();
        }
        else
        {
            _listScroll.JumpTo(target);
        }
    }

    private void LayoutForWorkArea(Rectangle work)
    {
        _lastWorkArea = work;
        _contentWidth = Math.Min(WinLogW, Math.Max(300f, work.Width / _scale - 2f * Pad));
        _maxContentHeight = Math.Min(MaxWinLogH, Math.Max(180f, work.Height / _scale - 2f * Pad));
        UpdateDynamicHeight();
        _screenX = work.Left + (work.Width - _winW) / 2;
        int maxH = Math.Min(work.Height, (int)MathF.Ceiling((_maxContentHeight + Pad * 2f) * _scale));
        _screenY = work.Top + Math.Max(0, (work.Height - maxH) / 4);
    }

    internal void Render()
    {
        if (!_visible || _dib == null || _hwnd == 0) return;
        _dib.EnsureSize(_winW, _winH);
        _dib.ClearTransparent();
        using (var g = Graphics.FromImage(_dib.Canvas))
            RenderToGraphics(g, _scale, _dib);
        byte alpha = (byte)Math.Clamp((int)MathF.Round(_enterProgress.Current * 255f), 20, 255);
        int yOff = (int)Math.Round((1f - _enterProgress.Current) * 6f * _scale);
        _dib.PresentLayered(_hwnd, _screenX, _screenY + yOff, alpha);
        FlushPendingThumbnailLoads();
    }

    internal (int Width, int Height) ConfigureForRenderCheck(List<ClipboardEntry> entries, int selected = 0, int tabIdx = 0, float scale = 1.5f, Size? workArea = null)
    {
        _scale = scale;
        _entries = entries;
        _selected = Math.Clamp(selected, 0, Math.Max(0, entries.Count - 1));
        _tabIdx = tabIdx;
        _hover = -1;
        _hoverHit = -1;
        _scopeChipHovered = false;
        _listScroll.Reset();

        if (workArea is { } area)
        {
            _lastWorkArea = new Rectangle(Point.Empty, area);
            _contentWidth = Math.Min(WinLogW, Math.Max(300f, area.Width / scale - 2f * Pad));
            _maxContentHeight = Math.Min(MaxWinLogH, Math.Max(180f, area.Height / scale - 2f * Pad));
        }
        else
        {
            _lastWorkArea = Rectangle.Empty;
            _contentWidth = WinLogW;
            _maxContentHeight = MaxWinLogH;
        }

        RebuildRowLayout();
        UpdateDynamicHeight();
        EnsureSelectionInView(animate: false);
        _enterProgress.JumpTo(1f);
        _caretOn = true;
        return (_winW, _winH);
    }

    internal void RenderToGraphics(Graphics g, float s, LayeredDib? dibTarget = null)
    {
        NativeDraw.ConfigureGraphics(g);
        var t = NativeTheme.Current;
        _clickHits.Clear();
        _pendingThumbRequests.Clear();
        if (_rowLayout.Count != _entries.Count)
            RebuildRowLayout();

        float bx = MathF.Round(Pad * s);
        float by = MathF.Round(Pad * s);
        float bw = MathF.Round(_contentWidth * s);
        float bh = MathF.Round(_contentHeight * s);
        var frame = new RectangleF(bx, by, bw, bh);

        if (dibTarget != null)
        {
            dibTarget.PaintPopupCard(g, frame, s, t, cg => PaintClipboardContent(cg, bx, by, bw, bh, s, t),
                cornerRadius: 0f, shadowOffset: 3.5f, monitorHwnd: _hwnd);
        }
        else
        {
            NativeDraw.DrawContactShadow(g, t, frame, s, offsetDip: 3.5f);
            NativeDraw.FillRect(g, frame, t.BgElevated);
            NativeDraw.WithClip(g, frame, () => PaintClipboardContent(g, bx, by, bw, bh, s, t));
            NativeDraw.StrokeInsetBox(g, frame, 1, t.HighContrast ? t.BorderStrong : t.BorderControl);
        }
    }

    private void PaintClipboardContent(Graphics g, float bx, float by, float bw, float bh, float s, NativeTheme t)
    {
        float hh = MathF.Round(HeaderH * s);
        bool paused = _host.Clipboard.IsPaused;

        // ─── 1. Single Quiet Search Line (Exact Twin of SearchWindow) ───
        NativeDraw.DrawSineIcon(g, SineIconId.Search, new RectangleF(bx + 12f * s, by, 22f * s, hh), 16f, s,
            _search.Text.Length > 0 || _tabIdx != 0 ? t.IconSelected : t.IconSupporting);

        _scopeChipRect = RectangleF.Empty;
        float inputLeft = bx + 42f * s;
        if (_tabIdx != 0)
        {
            string label = TabLabels[_tabIdx];
            float labelW = MathF.Ceiling(NativeDraw.MeasureRoleText(label, SineTextRole.Caption, s, strong: true, dark: t.Dark).Width * s);
            float chipH = MathF.Round(26f * s);
            float chipW = MathF.Round(labelW + 30f * s);
            _scopeChipRect = new RectangleF(MathF.Round(bx + 40f * s), MathF.Round(by + (hh - chipH) * 0.5f), chipW, chipH);
            int chipHit = _clickHits.Count;
            _clickHits.Add((_scopeChipRect, () => { _tabIdx = 0; ReloadList(0); }));
            bool hov = _scopeChipHovered || _hoverHit == chipHit;

            NativeDraw.FillRect(g, _scopeChipRect, hov ? t.BgMuted : t.BgSubtle);
            NativeDraw.StrokeInsetBox(g, _scopeChipRect, 1, hov ? t.BorderStrong : t.BorderControl);
            float barW = MathF.Max(2f, MathF.Round(3f * s));
            NativeDraw.FillRect(g, new RectangleF(_scopeChipRect.X, _scopeChipRect.Y, barW, chipH), t.AccentFill);
            NativeDraw.DrawRoleText(g, label, new RectangleF(_scopeChipRect.X + 9f * s, _scopeChipRect.Y, labelW + 4f * s, chipH),
                SineTextRole.Caption, s, t.InkPrimary, strong: true, dark: t.Dark);
            NativeDraw.DrawSineIcon(g, SineIconId.Close,
                new RectangleF(_scopeChipRect.Right - MathF.Round(20f * s), _scopeChipRect.Y, MathF.Round(20f * s), chipH),
                12f, s, hov ? t.IconSelected : t.IconSupporting);
            inputLeft = _scopeChipRect.Right + 10f * s;
        }

        // Right-side whisper-quiet inline controls on the same single line (zero extra tab row!)
        float rightCursor = bx + bw - MathF.Round(12f * s);
        float pillH = MathF.Round(24f * s);
        float pillY = MathF.Round(by + (hh - pillH) * 0.5f);

        if (paused)
        {
            float pw = MathF.Round(50f * s);
            var pr = new RectangleF(rightCursor - pw, pillY, pw, pillH);
            int pHit = _clickHits.Count;
            _clickHits.Add((pr, () => { _host.Clipboard.SetPaused(false); Render(); }));
            NativeDraw.FillRect(g, pr, t.WarningBg);
            NativeDraw.StrokeInsetBox(g, pr, 1, t.WarningBorder);
            NativeDraw.DrawRoleText(g, "已暂停", pr, SineTextRole.Micro, s, t.WarningText, strong: true, dark: t.Dark, hAlign: StringAlignment.Center);
            rightCursor = pr.Left - MathF.Round(8f * s);
        }

        // Quiet inline filter toggles (图片 / 固定) when not actively showing their chip
        for (int tab = 2; tab >= 1; tab--)
        {
            if (_tabIdx == tab) continue;
            int targetTab = tab;
            string lbl = TabLabels[tab];
            float tw = MathF.Ceiling(NativeDraw.MeasureRoleText(lbl, SineTextRole.Micro, s, dark: t.Dark).Width * s) + MathF.Round(14f * s);
            var tr = new RectangleF(rightCursor - tw, pillY, tw, pillH);
            int tHit = _clickHits.Count;
            _clickHits.Add((tr, () => { _tabIdx = targetTab; ReloadList(0); }));
            bool hovered = _hoverHit == tHit;
            if (hovered) NativeDraw.FillRect(g, tr, t.BgSubtle);
            NativeDraw.StrokeInsetBox(g, tr, 1, hovered ? t.BorderControl : t.BorderSubtle);
            NativeDraw.DrawRoleText(g, lbl, tr, SineTextRole.Micro, s,
                hovered ? t.InkPrimary : t.InkSecondary, dark: t.Dark, hAlign: StringAlignment.Center);
            rightCursor = tr.Left - MathF.Round(6f * s);
        }

        _editorRect = new RectangleF(inputLeft, by, Math.Max(40f * s, rightCursor - MathF.Round(8f * s) - inputLeft), hh);
        _search.Paint(g, _editorRect, 15.5f * s, t, focused: _modalDepth == 0, showCaret: _caretOn);

        // Inset 1px divider identical to SearchWindow
        NativeDraw.DrawHairlineH(g, bx + 16f * s, by + hh, bw - 32f * s, t.BorderSubtle);

        // ─── 2. Pure Open List Well Directly on BgElevated (Zero Box-in-Box Borders!) ───
        if (_entries.Count == 0)
        {
            string msg = _search.Text.Length > 0 ? "没有匹配的剪贴板记录"
                : _tabIdx == 1 ? "暂无图片记录，按 Tab 切换或退格返回"
                : _tabIdx == 2 ? "暂无固定短语，按 Tab 切换或退格返回"
                : paused ? "剪贴板记录已暂停，点击右上角「已暂停」恢复"
                : "复制文字、图片或文件后会显示在这里";
            NativeDraw.DrawRoleText(g, msg, new RectangleF(bx + 22f * s, by + hh, bw - 44f * s, MathF.Round(EmptyBodyH * s)),
                SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark);
            return;
        }

        float padY = MathF.Round(ListPadY * s);
        float startY = by + hh + padY;
        float listVpH = Math.Max(1f, bh - hh - padY * 2f);
        var listVp = new RectangleF(bx, startY, bw, listVpH);

        float maxScroll = Math.Max(0f, _totalListHeightDip - ListViewportHeightLogical);
        _listScroll.Clamp(maxScroll);
        float scrollDip = _listScroll.Current;
        float scrollReserve = maxScroll > 1f ? 6f * s : 0f;
        float rowX = bx + MathF.Round(6f * s);
        float rowW = Math.Max(60f * s, bw - MathF.Round(12f * s) - scrollReserve);

        NativeDraw.WithClip(g, listVp, () =>
        {
            for (int idx = 0; idx < _entries.Count; idx++)
            {
                var (topDip, hDip) = _rowLayout[idx];
                float ry = MathF.Round(startY + (topDip - scrollDip) * s);
                float rh = MathF.Round(hDip * s);
                if (ry + rh < startY - 2f || ry > startY + listVpH + 2f) continue;

                PaintEntryRow(g, _entries[idx], idx, new RectangleF(rowX, ry, rowW, rh), s, t);
            }
        });

        if (maxScroll > 1f && listVpH > 24f)
        {
            float ratio = Math.Clamp(ListViewportHeightLogical / Math.Max(1f, _totalListHeightDip), 0.1f, 1f);
            float thumbH = Math.Max(22f * s, listVpH * ratio);
            float thumbY = startY + (_listScroll.Current / maxScroll) * (listVpH - thumbH);
            NativeDraw.FillRect(g, new RectangleF(MathF.Round(bx + bw - 5f * s), MathF.Round(thumbY),
                MathF.Max(2f, MathF.Round(2.5f * s)), MathF.Round(thumbH)), t.BorderStrong);
        }
    }

    private void PaintEntryRow(Graphics g, ClipboardEntry e, int idx, RectangleF r, float s, NativeTheme t)
    {
        bool sel = idx == _selected;
        bool hov = idx == _hover;

        // Selection / hover wash: exact twin of SearchWindow (BgSubtle + 3 DIP Brand Yellow inset bar)
        if (sel || hov)
        {
            NativeDraw.FillRect(g, r, t.BgSubtle);
        }
        if (sel)
        {
            if (t.HighContrast) NativeDraw.StrokeInsetBox(g, r, 1, t.FocusRing);
            float barW = MathF.Max(2f, MathF.Round(3f * s));
            float barInset = MathF.Round(6f * s);
            NativeDraw.FillRect(g, new RectangleF(r.X, r.Y + barInset, barW, Math.Max(8f, r.Height - barInset * 2f)),
                t.HighContrast ? t.FocusRing : t.AccentFill);
        }

        // Right column: quiet source/time on idle rows; clean ghost icons (Pin / Edit / Trash) on selected/hovered
        bool showActions = sel || hov;
        float rightEdge = r.Right - MathF.Round(10f * s);
        float contentRight;

        if (showActions)
        {
            float btnSz = MathF.Round(26f * s);
            float btnGap = MathF.Round(2f * s);
            float btnY = MathF.Round(r.Y + (r.Height - btnSz) * 0.5f);
            float rx = rightEdge;

            var delR = new RectangleF(rx - btnSz, btnY, btnSz, btnSz);
            int delIdx = _clickHits.Count;
            _clickHits.Add((delR, () => { _host.Clipboard.Remove(e.Id); ReloadList(_selected); }));
            if (_hoverHit == delIdx) NativeDraw.FillRect(g, delR, t.DangerBg);
            NativeDraw.DrawSineIcon(g, SineIconId.Trash, delR, 14f, s, _hoverHit == delIdx ? t.DangerText : t.IconSupporting);
            rx = delR.Left - btnGap;

            var editR = new RectangleF(rx - btnSz, btnY, btnSz, btnSz);
            int editIdx = _clickHits.Count;
            _clickHits.Add((editR, () => _ = EditEntryDialogAsync(e)));
            if (_hoverHit == editIdx) NativeDraw.FillRect(g, editR, t.BgMuted);
            NativeDraw.DrawSineIcon(g, SineIconId.Edit, editR, 14f, s, _hoverHit == editIdx ? t.IconSelected : t.IconSupporting);
            rx = editR.Left - btnGap;

            var pinR = new RectangleF(rx - btnSz, btnY, btnSz, btnSz);
            int pinIdx = _clickHits.Count;
            _clickHits.Add((pinR, () => { _host.Clipboard.TogglePin(e.Id); ReloadList(_selected); }));
            if (_hoverHit == pinIdx) NativeDraw.FillRect(g, pinR, t.BgMuted);
            NativeDraw.DrawSineIcon(g, SineIconId.Pin, pinR, 14f, s,
                e.Pinned ? (t.Dark ? t.AccentFill : t.AccentText) : (_hoverHit == pinIdx ? t.IconSelected : t.IconSupporting));
            contentRight = pinR.Left - MathF.Round(10f * s);
        }
        else
        {
            string tag = BuildQuietTag(e);
            float tagW = MathF.Min(MathF.Round(124f * s), MathF.Ceiling(NativeDraw.MeasureRoleText(tag, SineTextRole.Micro, s, dark: t.Dark).Width * s) + MathF.Round(4f * s));
            var tagR = new RectangleF(rightEdge - tagW, r.Y, tagW, r.Height);
            NativeDraw.DrawRoleText(g, tag, tagR, SineTextRole.Micro, s, t.InkTertiary, dark: t.Dark, hAlign: StringAlignment.Far);
            contentRight = tagR.Left - MathF.Round(8f * s);

            if (e.Pinned)
            {
                float pinSz = MathF.Round(14f * s);
                NativeDraw.DrawSineIcon(g, SineIconId.Pin, new RectangleF(contentRight - pinSz, r.Y, pinSz, r.Height),
                    12f, s, t.Dark ? t.AccentFill : t.AccentText);
                contentRight -= pinSz + MathF.Round(6f * s);
            }
        }

        // Quiet 1–9 index column + single crisp content axis
        if (idx < 9)
        {
            var numR = new RectangleF(r.X + MathF.Round(6f * s), r.Y, MathF.Round(16f * s), r.Height);
            NativeDraw.DrawRoleText(g, (idx + 1).ToString(), numR, SineTextRole.Micro, s,
                sel ? t.InkSecondary : t.InkTertiary, dark: t.Dark, hAlign: StringAlignment.Center);
        }
        float leftX = r.X + MathF.Round(26f * s);
        float availW = Math.Max(40f * s, contentRight - leftX);

        if (e.IsImage)
        {
            if (!_thumbCache.ContainsKey(e.Id) && !_thumbLoading.Contains(e.Id) && !_thumbFailed.Contains(e.Id))
                _pendingThumbRequests.Add(e);
            float thumbW = MathF.Round(84f * s);
            float thumbH = MathF.Round(50f * s);
            var thumbBox = new RectangleF(leftX, MathF.Round(r.Y + (r.Height - thumbH) * 0.5f), thumbW, thumbH);
            NativeDraw.FillRect(g, thumbBox, t.BgRecessed);
            NativeDraw.StrokeInsetBox(g, thumbBox, 1, t.BorderSubtle);

            if (_thumbCache.TryGetValue(e.Id, out var thumb) && thumb.Width > 0 && thumb.Height > 0)
            {
                float pad = MathF.Round(2f * s);
                float maxW = Math.Max(6f, thumbBox.Width - pad * 2f);
                float maxH = MathF.Max(6f, thumbBox.Height - pad * 2f);
                float ratio = Math.Min(maxW / Math.Max(1, thumb.Width), maxH / Math.Max(1, thumb.Height));
                float dw = MathF.Round(thumb.Width * ratio);
                float dh = MathF.Round(thumb.Height * ratio);
                var dst = new RectangleF(MathF.Round(thumbBox.X + (thumbBox.Width - dw) * 0.5f),
                    MathF.Round(thumbBox.Y + (thumbBox.Height - dh) * 0.5f), dw, dh);
                DirectWriteText.FrameDrawPbgraPixels(thumb.Pixels, thumb.Width, thumb.Height, dst);
            }
            else
            {
                string ph = _thumbFailed.Contains(e.Id) ? "不可用" : "加载中";
                NativeDraw.DrawRoleText(g, ph, thumbBox, SineTextRole.Micro, s, t.InkTertiary, dark: t.Dark, hAlign: StringAlignment.Center);
            }

            float tx = thumbBox.Right + MathF.Round(12f * s);
            float tw = Math.Max(20f * s, contentRight - tx);
            string title = e.Label.Length > 0 ? e.Label : "图片";
            string dims = e.FormattedImageSize;
            float midY = r.Y + MathF.Round(13f * s);
            NativeDraw.DrawRoleText(g, title, new RectangleF(tx, midY, tw, MathF.Round(20f * s)),
                SineTextRole.Control, s, t.InkPrimary, strong: sel, dark: t.Dark);
            if (dims.Length > 0)
            {
                NativeDraw.DrawRoleText(g, dims, new RectangleF(tx, midY + MathF.Round(22f * s), tw, MathF.Round(18f * s)),
                    SineTextRole.Micro, s, t.InkTertiary, dark: t.Dark);
            }
        }
        else if (e.IsFiles)
        {
            var files = e.FilePaths ?? [];
            string firstFile = files.Count > 0 ? Path.GetFileName(files[0]) : e.Preview;
            if (string.IsNullOrEmpty(firstFile) && files.Count > 0) firstFile = files[0];
            string title = files.Count > 1 ? $"{firstFile} 等 {files.Count} 项" : firstFile;

            float iconW = MathF.Round(18f * s);
            NativeDraw.DrawSineIcon(g, SineIconId.Folder, new RectangleF(leftX, r.Y, iconW, r.Height), 16f, s, sel ? t.IconSelected : t.IconAction);
            NativeDraw.DrawRoleText(g, title, new RectangleF(leftX + iconW + MathF.Round(8f * s), r.Y, Math.Max(20f * s, availW - iconW - MathF.Round(8f * s)), r.Height),
                SineTextRole.Control, s, t.InkPrimary, strong: sel, dark: t.Dark);
        }
        else if (TryParseHexColor(e.Text.Trim(), out Color swCol))
        {
            float swSz = MathF.Round(18f * s);
            var swR = new RectangleF(leftX, MathF.Round(r.Y + (r.Height - swSz) * 0.5f), swSz, swSz);
            NativeDraw.FillRect(g, swR, swCol);
            NativeDraw.StrokeInsetBox(g, swR, 1, t.BorderStrong);

            float tx = swR.Right + MathF.Round(10f * s);
            string hex = e.Text.Trim().ToUpperInvariant();
            string primary = e.Label.Length > 0 ? $"{e.Label} · {hex}" : hex;
            float priW = MathF.Min(availW - swSz - MathF.Round(10f * s),
                MathF.Ceiling(NativeDraw.MeasureRoleText(primary, SineTextRole.Control, s, strong: sel, dark: t.Dark).Width * s) + MathF.Round(4f * s));
            NativeDraw.DrawRoleText(g, primary, new RectangleF(tx, r.Y, priW, r.Height),
                SineTextRole.Control, s, t.InkPrimary, strong: sel, dark: t.Dark);

            float rgbX = tx + priW + MathF.Round(10f * s);
            float rgbW = contentRight - rgbX;
            if (rgbW > 60f * s)
            {
                NativeDraw.DrawRoleText(g, $"RGB {swCol.R}, {swCol.G}, {swCol.B}", new RectangleF(rgbX, r.Y, rgbW, r.Height),
                    SineTextRole.Micro, s, t.InkTertiary, dark: t.Dark);
            }
        }
        else
        {
            string body = NormalizeSnippet(e);
            bool twoLine = r.Height > MathF.Round(50f * s);
            if (twoLine)
            {
                float padV = MathF.Round(10f * s);
                var textR = new RectangleF(leftX, r.Y + padV, availW, Math.Max(18f * s, r.Height - padV * 2f));
                NativeDraw.WithClip(g, textR, () =>
                {
                    NativeDraw.DrawRoleText(g, body, textR, SineTextRole.Control, s,
                        sel ? t.InkPrimary : t.InkPrimary, strong: false, dark: t.Dark,
                        vAlign: StringAlignment.Near, multiline: true, ellipsis: false);
                });
            }
            else
            {
                NativeDraw.DrawRoleText(g, body, new RectangleF(leftX, r.Y, availW, r.Height),
                    SineTextRole.Control, s, t.InkPrimary, strong: sel, dark: t.Dark);
            }
        }
    }

    private static string BuildQuietTag(ClipboardEntry e)
    {
        if (e.IsFiles) return "文件";
        if (e.IsImage) return e.Source.Length > 0 ? e.Source : e.UpdatedAt.ToLocalTime().ToString("HH:mm");
        return e.Source.Length > 0 ? e.Source : e.UpdatedAt.ToLocalTime().ToString("HH:mm");
    }

    private static bool TryParseHexColor(string s, out Color color)
    {
        color = default;
        if (s.Length != 7 || s[0] != '#') return false;
        if (byte.TryParse(s.AsSpan(1, 2), NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(s.AsSpan(3, 2), NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(s.AsSpan(5, 2), NumberStyles.HexNumber, null, out byte b))
        {
            color = Color.FromArgb(255, r, g, b);
            return true;
        }
        return false;
    }

    private int HitTestRow(int mx, int my)
    {
        float s = _scale;
        float bx = MathF.Round(Pad * s);
        float by = MathF.Round(Pad * s);
        float bw = MathF.Round(_contentWidth * s);
        float startY = by + MathF.Round((HeaderH + ListPadY) * s);
        float endY = by + MathF.Round((_contentHeight - ListPadY) * s);
        if (mx < bx || mx > bx + bw || my < startY || my > endY) return -1;

        float listYDip = (my - startY) / s + _listScroll.Current;
        for (int i = 0; i < _rowLayout.Count && i < _entries.Count; i++)
        {
            var (top, h) = _rowLayout[i];
            if (listYDip >= top && listYDip < top + h) return i;
        }
        return -1;
    }

    private void CopyOnly(ClipboardEntry entry)
    {
        try
        {
            _host.Clipboard.ActivateEntry(entry);
            HidePopup(true);
        }
        catch (Exception ex) { _host.Tools.Notify("剪贴板历史", "复制失败：" + ex.Message); }
    }

    private async Task PasteEntryAsync(ClipboardEntry entry)
    {
        uint sequence;
        nint target;
        try
        {
            sequence = _host.Clipboard.ActivateEntry(entry);
            target = _previousFg;
            HidePopup(true);
        }
        catch (Exception ex)
        {
            _host.Tools.Notify("剪贴板历史", "复制失败：" + ex.Message);
            return;
        }

        if (_host.Clipboard.Settings.AutoPasteOnSelect && target != 0 && !DesktopCapture.IsCurrentProcessWindow(target))
        {
            try
            {
                await Task.Delay(45);
                if (_host.Clipboard.IsEnabled && !_host.Exiting)
                    WindowsClipboard.SendCtrlV(target, sequence);
            }
            catch (Exception ex)
            {
                _host.Tools.Notify("剪贴板历史", ex.Message);
            }
        }
    }

    private async Task EditEntryDialogAsync(ClipboardEntry entry)
    {
        _modalDepth++;
        try
        {
            var body = new UiStack { Spacing = 10f };
            var labelBox = new UiTextBox(entry.Label, "备注（留空可清除）");
            body.Add(labelBox);
            UiTextBox? contentBox = null;
            if (entry.IsText)
            {
                contentBox = new UiTextBox(entry.Text, "短语正文", multiLine: true, height: 140f);
                body.Add(contentBox);
            }
            var errText = new UiText("", 12f) { Error = true, Visible = false };
            body.Add(errText);

            bool ok = await NativeModalDialog.ShowAsync(
                _hwnd,
                entry.IsText ? "编辑短语" : "编辑备注",
                body,
                entry.Pinned ? "保存" : "保存并固定",
                "取消",
                onPrimaryValidate: () =>
                {
                    try
                    {
                        _host.Clipboard.EditEntry(entry.Id, contentBox?.Text ?? entry.Text, labelBox.Text, pinned: true);
                        return true;
                    }
                    catch (Exception ex)
                    {
                        errText.Text = ex.Message;
                        errText.Visible = true;
                        return false;
                    }
                },
                widthLogical: 460f);

            if (ok && _visible) ReloadList(_selected);
        }
        finally
        {
            _modalDepth = Math.Max(0, _modalDepth - 1);
            RefocusAfterModal();
        }
    }

    private void ShowContextMenu(ClipboardEntry entry, int screenX, int screenY)
    {
        bool paused = _host.Clipboard.IsPaused;
        var items = new List<DropdownItem>
        {
            new(_host.Clipboard.Settings.AutoPasteOnSelect ? "粘贴" : "复制", () => _ = PasteEntryAsync(entry), Hint: "Enter")
        };
        if (_host.Clipboard.Settings.AutoPasteOnSelect)
            items.Add(new("仅复制到剪贴板", () => CopyOnly(entry), Hint: "Ctrl+C"));
        items.Add(new(entry.Pinned ? "取消固定" : "固定短语", () => { _host.Clipboard.TogglePin(entry.Id); ReloadList(_selected); }, Hint: "Ctrl+P"));
        items.Add(new(entry.IsText ? "编辑备注与正文…" : "编辑备注…", () => _ = EditEntryDialogAsync(entry), Hint: "F2"));
        items.Add(new("", null, Separator: true));
        items.Add(new(paused ? "恢复记录" : "暂停记录", () => { _host.Clipboard.SetPaused(!paused); Render(); }, Hint: "Ctrl+Shift+P"));
        items.Add(new("剪贴板设置…", () => { HidePopup(false); _host.ShowMain("ClipboardHistory"); }));
        items.Add(new("", null, Separator: true));
        items.Add(new("删除", () => { _host.Clipboard.Remove(entry.Id); ReloadList(_selected); }, Hint: "Shift+Del"));

        _modalDepth++;
        NativeDropdownMenu.Show(screenX, screenY, items, 196, onClosed: () =>
        {
            _modalDepth = Math.Max(0, _modalDepth - 1);
            RefocusAfterModal();
        });
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_SYSCOMMAND:
                if (((int)wParam & 0xFFF0) == 0xF100) return 0;
                break;

            case Win32.WM_DPICHANGED:
            {
                uint dpi = (uint)(wParam & 0xFFFF);
                if (dpi == 0) return 0;

                var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
                var bounds = Rectangle.FromLTRB(suggested.Left, suggested.Top, suggested.Right, suggested.Bottom);
                _host.Dispatcher.BeginInvoke(() =>
                {
                    if (!_visible || _hwnd != hwnd || dpi / 96f == _scale) return;
                    _scale = dpi / 96f;
                    LayoutForWorkArea(DesktopCapture.WorkArea(bounds));
                    _hover = -1;
                    _hoverHit = -1;
                    RebuildRowLayout();
                    UpdateDynamicHeight();
                    EnsureSelectionInView();
                    Render();
                    _search.UpdateImeWindowPosition(hwnd);
                });
                return 0;
            }

            case Win32.WM_ACTIVATE:
                if (((int)wParam & 0xFFFF) == 0 && !_activating && _modalDepth == 0 && !E2eCheckRunner.IsRunning)
                    HidePopup(false);
                return 0;

            case Win32.WM_TIMER:
                if ((nuint)wParam == CaretTimerId)
                {
                    if (_modalDepth > 0) return 0;
                    _caretOn = !_caretOn;
                    Render();
                }
                else if ((nuint)wParam == AnimTimerId)
                {
                    long now = Stopwatch.GetTimestamp();
                    bool moved = _enterProgress.Step(now) | _listScroll.Step(now);
                    if (moved) Render();
                    if (!_enterProgress.IsAnimating && !_listScroll.IsAnimating)
                        StopAnimTimer();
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
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (Win32.GetCapture() == hwnd && _dib != null)
                {
                    using var g = Graphics.FromImage(_dib.Canvas);
                    _search.OnMouseMove(g, new PointF(mx, my));
                    Render();
                    return 0;
                }
                int h = HitTestRow(mx, my);
                int hitBtn = -1;
                for (int i = 0; i < _clickHits.Count; i++)
                    if (_clickHits[i].Rect.Contains(mx, my)) { hitBtn = i; break; }
                bool chipHov = !_scopeChipRect.IsEmpty && _scopeChipRect.Contains(mx, my);
                if (h != _hover || hitBtn != _hoverHit || chipHov != _scopeChipHovered)
                {
                    _hover = h;
                    _hoverHit = hitBtn;
                    _scopeChipHovered = chipHov;
                    Render();
                }
                return 0;
            }

            case Win32.WM_MOUSELEAVE:
                _tracking = false;
                if (_hover != -1 || _hoverHit != -1 || _scopeChipHovered)
                {
                    _hover = -1;
                    _hoverHit = -1;
                    _scopeChipHovered = false;
                    Render();
                }
                return 0;

            case Win32.WM_SETCURSOR:
                if (((int)lParam & 0xFFFF) == Win32.HTCLIENT && Win32.GetCursorPos(out var sp))
                {
                    Win32.ScreenToClient(hwnd, ref sp);
                    int cid = _editorRect.Contains(sp.X, sp.Y) ? Win32.IDC_IBEAM : Win32.IDC_ARROW;
                    Win32.SetCursor(Win32.LoadCursorW(0, cid));
                    return 1;
                }
                break;

            case Win32.WM_LBUTTONDOWN:
            case Win32.WM_LBUTTONDBLCLK:
            {
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (!CardClientBoundsPx().Contains(mx, my))
                {
                    if (_modalDepth == 0) HidePopup(false);
                    return 0;
                }
                Action? clicked = null;
                for (int i = 0; i < _clickHits.Count; i++)
                {
                    if (_clickHits[i].Rect.Contains(mx, my))
                    {
                        clicked = _clickHits[i].OnClick;
                        break;
                    }
                }
                if (clicked != null)
                {
                    clicked();
                    return 0;
                }
                int h = HitTestRow(mx, my);
                if (h >= 0)
                {
                    if (msg == Win32.WM_LBUTTONDBLCLK || h == _selected)
                    {
                        _ = PasteEntryAsync(_entries[h]);
                        return 0;
                    }
                    _selected = h;
                    EnsureSelectionInView(animate: true);
                    Render();
                    return 0;
                }
                if (_dib != null && _editorRect.Contains(mx, my))
                {
                    using var g = Graphics.FromImage(_dib.Canvas);
                    _search.OnMouseDown(g, new PointF(mx, my), msg == Win32.WM_LBUTTONDBLCLK);
                    if (msg != Win32.WM_LBUTTONDBLCLK) Win32.SetCapture(hwnd);
                    Render();
                    _search.UpdateImeWindowPosition(hwnd);
                }
                return 0;
            }

            case Win32.WM_RBUTTONDOWN:
            case Win32.WM_MBUTTONDOWN:
            {
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (!CardClientBoundsPx().Contains(mx, my) && _modalDepth == 0)
                    HidePopup(false);
                return 0;
            }

            case Win32.WM_CAPTURECHANGED:
                _search.OnMouseUp();
                return 0;
            case Win32.WM_LBUTTONUP:
                _search.OnMouseUp();
                if (Win32.GetCapture() == hwnd) Win32.ReleaseCapture();
                return 0;

            case Win32.WM_RBUTTONUP:
            {
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (!CardClientBoundsPx().Contains(mx, my))
                {
                    if (_modalDepth == 0) HidePopup(false);
                    return 0;
                }
                if (_editorRect.Contains(mx, my))
                {
                    var pt = new Win32.POINT { X = mx, Y = my };
                    Win32.ClientToScreen(hwnd, ref pt);
                    _modalDepth++;
                    _search.ShowContextMenu(pt.X, pt.Y, onChanged: Render, onClosed: () =>
                    {
                        _modalDepth = Math.Max(0, _modalDepth - 1);
                        RefocusAfterModal();
                        Render();
                    });
                    return 0;
                }
                int h = HitTestRow(mx, my);
                if (h >= 0)
                {
                    _selected = h;
                    Render();
                    var pt = new Win32.POINT { X = mx, Y = my };
                    Win32.ClientToScreen(hwnd, ref pt);
                    ShowContextMenu(_entries[h], pt.X, pt.Y);
                }
                return 0;
            }

            case Win32.WM_MOUSEWHEEL:
            {
                int delta = (short)((long)wParam >> 16);
                var pt = new Win32.POINT { X = (short)(lParam & 0xFFFF), Y = (short)((lParam >> 16) & 0xFFFF) };
                Win32.ScreenToClient(hwnd, ref pt);
                if (pt.Y < (Pad + HeaderH) * _scale || pt.Y >= (Pad + _contentHeight) * _scale) return 0;
                if (_listScroll.Max > 0.5f && _listScroll.AddWheelDelta(delta, 92f))
                {
                    _listScroll.Step(Stopwatch.GetTimestamp());
                    _hover = HitTestRow(pt.X, pt.Y);
                    Render();
                    if (_listScroll.IsAnimating) StartAnimTimer();
                }
                return 0;
            }

            case Win32.WM_IME_STARTCOMPOSITION:
            case Win32.WM_IME_COMPOSITION:
            case Win32.WM_IME_ENDCOMPOSITION:
                if (_search.HandleImeMessage(hwnd, msg, wParam, lParam)) { Render(); return 0; }
                break;

            case Win32.WM_SYSCHAR when (int)wParam is >= '1' and <= '9':
                return 0;

            case Win32.WM_KEYDOWN:
            case Win32.WM_SYSKEYDOWN:
            {
                int vk = (int)wParam;
                bool ctrl = Win32.IsCtrlDown();
                bool shift = Win32.IsShiftDown();
                bool alt = Win32.IsAltDown() || (msg == Win32.WM_SYSKEYDOWN && (lParam & (1 << 29)) != 0);
                if (msg == Win32.WM_SYSKEYDOWN && (!alt || vk is < '1' or > '9')) break;
                if (_search.IsComposing || _modalDepth > 0) return 0;

                if (vk == 0x1B) { HidePopup(true); return 0; }

                // Backspace on empty search clears active scope chip (identical to SearchWindow)
                if (vk == 0x08 && _search.Text.Length == 0 && _tabIdx != 0)
                {
                    _tabIdx = 0;
                    ReloadList(0);
                    return 0;
                }

                // Alt+1~9 instant paste
                if (alt && vk >= '1' && vk <= '9')
                {
                    int idx = vk - '1';
                    if (idx < _entries.Count) _ = PasteEntryAsync(_entries[idx]);
                    return 0;
                }
                if (vk == 0x09 && !alt) // Tab
                {
                    _tabIdx = (_tabIdx + (shift ? TabLabels.Length - 1 : 1)) % TabLabels.Length;
                    ReloadList(0);
                    return 0;
                }
                if ((vk == 0x26 || vk == 0x28) && _entries.Count > 0)
                {
                    _selected = Math.Clamp(_selected + (vk == 0x28 ? 1 : -1), 0, _entries.Count - 1);
                    EnsureSelectionInView(animate: true);
                    Render();
                    return 0;
                }
                if (ctrl && shift && vk == 'P')
                {
                    _host.Clipboard.SetPaused(!_host.Clipboard.IsPaused);
                    Render();
                    return 0;
                }
                if (_selected >= 0 && _selected < _entries.Count)
                {
                    var cur = _entries[_selected];
                    if (vk == 0x0D) { _ = PasteEntryAsync(cur); return 0; }
                    if (ctrl && !shift && !alt && vk == 'C' && !_search.HasSelection) { CopyOnly(cur); return 0; }
                    if (ctrl && !shift && vk == 'P') { _host.Clipboard.TogglePin(cur.Id); ReloadList(_selected); return 0; }
                    if (vk == 0x71 /* F2 */) { _ = EditEntryDialogAsync(cur); return 0; }
                    if (vk == 0x2E && (shift || _search.Text.Length == 0)) { _host.Clipboard.Remove(cur.Id); ReloadList(_selected); return 0; }
                }
                string before = _search.Text;
                _caretOn = true;
                if (_search.HandleKeyDown(vk, ctrl, shift))
                {
                    if (_search.Text == before) Render();
                    _search.UpdateImeWindowPosition(hwnd);
                }
                return 0;
            }

            case Win32.WM_CHAR:
                _caretOn = true;
                if (_modalDepth == 0 && _search.HandleChar((char)wParam)) _search.UpdateImeWindowPosition(hwnd);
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
        _active != null && _active._hwnd == h ? _active.WndProc(h, m, w, l) : Win32.DefWindowProcW(h, m, w, l);
}
