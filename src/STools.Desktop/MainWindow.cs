using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Icons;
using SinE.Tokens;
using SinE.Typography;
using STools.Contracts;
using STools.Desktop.NativeUi;
using STools.Desktop.Ui;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// SinE-Win v2.0.0 two-column sidebar shell (C# NativeAOT + Win32 / Direct2D / DirectWrite):
/// - 0px architectural geometry (DWMWCP_DONOTROUND)
/// - Collapsible left navigation rail (220 / 48 DIP, Ctrl+B, +/-12 DIP hysteresis, grouped Micro headers)
/// - Open fluid work plane (bg.surface, 36/24/16 DIP symmetrical margins, zero top/bottom divider chrome)
/// - 46x36 DIP 1 Physical px geometric caption controls
/// - Non-blocking bottom-left Toast anchored inside workspace
/// </summary>
internal sealed class MainWindow : IDisposable
{
    private const string ClassName = "SinE.STools.MainWindow.v7";
    private const nuint CaretTimerId = 1;
    private const nuint AnimTimerId = 2;
    private static bool _registered;
    private static readonly Dictionary<nint, MainWindow> Instances = [];

    private readonly AppHost _host;
    private readonly Dictionary<string, ToolPage> _pages = new(StringComparer.Ordinal);
    private readonly List<NavItem> _navItems = [];
    private ToolPage? _currentPage;
    private string _selected;
    private string _activeNavKey = "Home";
    private nint _hwnd;
    private (nint Large, nint Small) _ownedIcons;
    private LayeredDib? _dib;
    private readonly UiContext _ctx = new();
    private float _scale = 1f;
    private int _clientW = 1040, _clientH = 680;
    private readonly SmoothScroll _bodyScroll = new();
    private readonly SmoothScroll _navScroll = new();
    private bool _layoutDirty = true;
    private bool _changingDpi;
    private ToolPage? _cachedPage;
    private float _cachedInnerW = -1f, _cachedScale = -1f, _cachedContentTop = -1f, _cachedScrollVpH, _arrangedScrollY;
    private bool _animTimerRunning;
    private RectangleF _navViewport;
    private RectangleF _bodyViewport;
    private RectangleF _sidebarToggleRect;
    private bool _sidebarAutoCollapsed;
    private bool _sidebarUserCollapsed;
    private bool _userToggledSidebar;
    private bool _sidebarCompact;
    private bool _hoverSidebarToggle;
    private bool _pressedSidebarToggle;
    private bool _draggingScrollbar;
    private float _scrollDragStartY, _scrollDragStartOffset;
    private int _hoverNav = -1;
    private int _pressedNav = -1;
    private int _hoverCaption = -1; // 0=min, 1=max, 2=close
    private int _pressedCaption = -1;
    private bool _tracking;
    private bool _visible;
    private bool _closed;

    // Non-blocking bottom-left Toast (SinE-Win ToastState)
    private string _toastText = "";
    private StatusTone _toastTone = StatusTone.Info;
    private bool _toastVisible;
    private RectangleF _toastCloseRect;
    private CancellationTokenSource? _toastTimer;

    private const float TopBarH = SineMetrics.TitleBarHeightDip;
    private const float CaptionBtnW = SineMetrics.CaptionButtonWidthDip;

    public nint Handle => _hwnd;
    public bool Visible => _visible && !_closed;
    internal string CurrentPageKey => _selected;
    internal ToolPage? CurrentPage => _currentPage;
    internal int ClientWidth => _clientW;
    internal int ClientHeight => _clientH;
    internal float Scale => _scale;
    internal LayeredDib? Surface => _dib;
    internal void FocusForRenderCheck(UiElement field) => _ctx.SetFocus(field);

    internal void SelectRowForRenderCheck(int index)
    {
        if (_currentPage == null) return;
        var rows = _currentPage.Root.SelectableRows().ToList();
        _ctx.SelectedRow = index >= 0 && index < rows.Count ? rows[index] : null;
    }

    internal void ClickNavForE2e(string key)
    {
        var item = _navItems.FirstOrDefault(n => n.Key == key);
        if (item == null || _hwnd == 0) throw new InvalidOperationException($"Nav item {key} not found");
        int x = (int)((item.Rect.X + item.Rect.Width * 0.5f) * _scale);
        int y = (int)((item.Rect.Y + item.Rect.Height * 0.5f) * _scale);
        nint lp = (nint)((y << 16) | (x & 0xFFFF));
        Win32.SendMessageW(_hwnd, Win32.WM_LBUTTONDOWN, 1, lp);
        Win32.SendMessageW(_hwnd, Win32.WM_LBUTTONUP, 0, lp);
    }

    public event Action? Closed;
    public bool IsShowingTool(string key) => Visible && _selected == key;

    private sealed class NavItem
    {
        public string Key = "";
        public string Title = "";
        public string Group = "";
        public SineIconId Icon = SineIconId.Home;
        public bool Bottom;
        public RectangleF Rect;
    }

    public MainWindow(AppHost host, string initialPage = "Home")
    {
        _host = host;
        _selected = initialPage;
        _ctx.Invalidate = Repaint;
        _ctx.RequestAnimation = StartAnimTimer;
        NativeTheme.RefreshSystemHighContrast();
        BuildNavModel();
        EnsureClass();
        CreateWindow();

        host.Tools.Changed += OnHostStateChanged;
        host.Links.StatusChanged += OnHostStateChanged;
        NativeTheme.ThemeChanged += OnThemeChanged;

        NavigateCore(initialPage);
    }

    private void BuildNavModel()
    {
        _navItems.Clear();
        // First-principles 4-destination rail (100% upstream SinE-Icons v2.0.0)
        _navItems.Add(new NavItem { Key = "Home", Title = "工具", Icon = SineIconId.Layers });
        _navItems.Add(new NavItem { Key = "Devices", Title = "互联", Icon = SineIconId.Monitor });
        _navItems.Add(new NavItem { Key = "ContextMenu", Title = "管理", Icon = SineIconId.Shield });
        _navItems.Add(new NavItem { Key = "Settings", Title = "设置", Icon = SineIconId.Settings, Bottom = true });
    }

    private static (string PageKey, string NavKey, int? SubTab) ResolveRoute(string key) => key switch
    {
        "Home" or "Tools" => ("Home", "Home", null),
        "Search" or "Translation" or "ClipboardHistory" or "Brightness" or "ThreeFingerDrag" or "QrScan" => (key, "Home", null),
        "Interconnect" or "Devices" => ("Devices", "Devices", 0),
        "FileDrop" => ("Devices", "Devices", 1),
        "ClipboardSync" => ("Devices", "Devices", 2),
        "KeyMouse" => ("Devices", "Devices", 3),
        "ContextMenu" => ("ContextMenu", "ContextMenu", null),
        "Settings" => ("Settings", "Settings", 0),
        "Shortcuts" => ("Settings", "Settings", 1),
        "AiServices" => ("Settings", "Settings", 2),
        _ => (key, "Home", null)
    };

    private void CreateWindow()
    {
        var work = DesktopCapture.ActiveWorkArea;
        _scale = Math.Max(1f, DesktopCapture.GetDpiForRect(work) / 96f);
        _ctx.Scale = _scale;
        var initialBounds = InitialBounds(work, _scale,
            (float)_host.Tools.Settings.WindowWidth, (float)_host.Tools.Settings.WindowHeight);
        _clientW = initialBounds.Width;
        _clientH = initialBounds.Height;

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_APPWINDOW | Win32.WS_EX_ACCEPTFILES,
            ClassName, "STools",
            Win32.WS_OVERLAPPEDWINDOW | Win32.WS_CLIPCHILDREN,
            initialBounds.X, initialBounds.Y, _clientW, _clientH,
            0, 0, Win32.GetModuleHandleW(null), 0);
        if (_hwnd == 0) return;

        uint windowDpi = Win32.GetDpiForWindow(_hwnd);
        float windowScale = windowDpi > 0 ? windowDpi / 96f : _scale;
        if (windowScale != _scale)
        {
            var actualWorkArea = DesktopCapture.WorkAreaForWindow(_hwnd);
            _scale = windowScale;
            _ctx.Scale = windowScale;
            var actualBounds = InitialBounds(actualWorkArea, windowScale,
                (float)_host.Tools.Settings.WindowWidth, (float)_host.Tools.Settings.WindowHeight);
            Win32.SetWindowPos(_hwnd, 0, actualBounds.X, actualBounds.Y, actualBounds.Width, actualBounds.Height,
                Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
        }

        _ctx.Hwnd = _hwnd;
        Instances[_hwnd] = this;
        ApplyBorderlessFrame();
        Win32.DragAcceptFiles(_hwnd, true);
        _ownedIcons = Win32.SetWindowIconFromFile(_hwnd, Path.Combine(AppContext.BaseDirectory, "STools.ico"));

        ApplyWindowDwmTheme();
        ReadClientSize();
        _dib = new LayeredDib(_clientW, _clientH);
        Win32.SetTimer(_hwnd, CaretTimerId, 520, 0);
    }

    internal static Rectangle InitialBounds(Rectangle work, float scale, float width, float height)
    {
        int margin = (int)MathF.Round(16f * scale);
        int availableWidth = Math.Max(1, work.Width - 2 * margin);
        int availableHeight = Math.Max(1, work.Height - 2 * margin);
        int pixelWidth = Math.Clamp((int)MathF.Round(width * scale), 1, availableWidth);
        int pixelHeight = Math.Clamp((int)MathF.Round(height * scale), 1, availableHeight);
        return new Rectangle(work.X + (work.Width - pixelWidth) / 2, work.Y + (work.Height - pixelHeight) / 2,
            pixelWidth, pixelHeight);
    }

    private void ReadClientSize()
    {
        if (Win32.GetClientRect(_hwnd, out var client) && client.Width > 0 && client.Height > 0)
        {
            _clientW = client.Width;
            _clientH = client.Height;
        }
    }

    private void ApplyBorderlessFrame()
    {
        if (_hwnd == 0) return;
        var margins = new Win32.MARGINS { Left = 1, Right = 1, Top = 1, Bottom = 1 };
        Win32.DwmExtendFrameIntoClientArea(_hwnd, ref margins);
        Win32.SetWindowPos(_hwnd, 0, 0, 0, 0, 0,
            Win32.SWP_FRAMECHANGED | Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
    }

    private void ApplyWindowDwmTheme()
    {
        if (_hwnd == 0) return;
        int dark = NativeTheme.Current.Dark ? 1 : 0;
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int corner = 1; // SinE-Win SPEC §2.4.3: DWMWCP_DONOTROUND (strict 0px corners)
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        var bc = NativeTheme.Current.BorderControl;
        int colorRef = bc.R | (bc.G << 8) | (bc.B << 16);
        Win32.DwmSetWindowAttribute(_hwnd, Win32.DWMWA_BORDER_COLOR, ref colorRef, sizeof(int));
    }

    private void OnThemeChanged()
    {
        if (_closed) return;
        ApplyWindowDwmTheme();
        Repaint();
    }

    public void ApplyTheme()
    {
        NativeTheme.RefreshSystemHighContrast();
        _host.SyncThemeState();
        ApplyWindowDwmTheme();
        Repaint();
    }

    private void OnHostStateChanged()
    {
        if (_closed) return;
        _host.Dispatcher.BeginInvoke(() =>
        {
            if (_closed) return;
            _currentPage?.Refresh();
            Repaint();
        });
    }

    public void Show()
    {
        if (_closed || _hwnd == 0) return;
        _visible = true;
        if (Win32.IsIconic(_hwnd)) Win32.ShowWindow(_hwnd, Win32.SW_RESTORE);
        else Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        // A hidden launcher can override the first ShowWindow. After tray startup this
        // call is already an explicit request to open the window.
        if (Program.StartedInTray && !Win32.IsWindowVisible(_hwnd))
            Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.ForceForeground(_hwnd);
        _currentPage?.Activate();
        Repaint();
    }

    public void Hide()
    {
        if (_closed || _hwnd == 0) return;
        _visible = false;
        StopAnimTimer();
        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _visible = false;
        NativeDropdownMenu.CloseActive();
        _toastTimer?.Cancel();
        _toastTimer?.Dispose();
        _host.Tools.Changed -= OnHostStateChanged;
        _host.Links.StatusChanged -= OnHostStateChanged;
        NativeTheme.ThemeChanged -= OnThemeChanged;

        foreach (var page in _pages.Values)
        {
            try { page.Deactivate(); page.Dispose(); } catch { }
        }
        _pages.Clear();
        _currentPage = null;

        if (_hwnd != 0)
        {
            Win32.KillTimer(_hwnd, CaretTimerId);
            StopAnimTimer();
            nint h = _hwnd;
            _hwnd = 0;
            Instances.Remove(h);
            NativeModalDialog.CloseOwnedBy(h);
            Win32.DestroyWindow(h);
            if (_ownedIcons.Large != 0) Win32.DestroyIcon(_ownedIcons.Large);
            if (_ownedIcons.Small != 0 && _ownedIcons.Small != _ownedIcons.Large) Win32.DestroyIcon(_ownedIcons.Small);
            _ownedIcons = default;
        }
        _dib?.Dispose();
        _dib = null;
        Closed?.Invoke();
        _host.ScheduleIdleTrim();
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

    public void Dispose() => Close();

    public void Navigate(string key)
    {
        if (_closed) return;
        var (pageKey, navKey, subTab) = ResolveRoute(key);
        if (_selected == key && _currentPage != null)
        {
            if (subTab is int tab) _currentPage.SelectSubTab(tab);
            _currentPage.Refresh();
            Repaint();
            return;
        }
        NavigateCore(key);
        Repaint();
    }

    internal void RebindAfterSettingsRecovery()
    {
        if (_closed) return;
        // Controls capture the settings object when a page is created. Recovery replaces
        // that object. The cached shortcuts page also holds the previous key bindings.
        foreach (var key in new[] { ResolveRoute(_selected).PageKey, "Settings" })
        {
            if (!_pages.Remove(key, out var page)) continue;
            if (page == _currentPage)
            {
                page.Deactivate();
                _currentPage = null;
            }
            page.Dispose();
        }
        NavigateCore(_selected);
        ApplyTheme();
    }

    private void NavigateCore(string key)
    {
        var (pageKey, navKey, subTab) = ResolveRoute(key);
        _ctx.SetFocus(null);
        _ctx.Hovered = null;
        _ctx.HoveredRow = null;
        _ctx.SelectedRow = null;
        _ctx.ActiveTooltip = null;
        ReleasePointerCapture();

        if (!_pages.TryGetValue(pageKey, out var page))
        {
            page = _host.CreatePage(pageKey, this);
            _pages[pageKey] = page;
        }
        bool samePage = ReferenceEquals(_currentPage, page);
        if (!samePage) _currentPage?.Deactivate();

        _selected = key;
        _activeNavKey = navKey;
        _currentPage = page;
        _bodyScroll.Reset();
        _layoutDirty = true;

        if (!samePage) page.Activate();
        if (subTab is int tab) page.SelectSubTab(tab);
        else if (samePage) page.Refresh();
    }

    public void ShowMessage(string title, string message, bool success = false)
    {
        if (_closed) return;
        _host.Dispatcher.BeginInvoke(() =>
        {
            if (_closed) return;
            _toastText = string.IsNullOrWhiteSpace(title) ? message : $"{title} · {message}";
            _toastTone = success ? StatusTone.Success : StatusTone.Danger;
            _toastVisible = true;
            _toastTimer?.Cancel();
            _toastTimer?.Dispose();
            var cts = new CancellationTokenSource();
            _toastTimer = cts;
            int ms = success ? 2800 : 6000;
            _ = Task.Delay(ms, cts.Token).ContinueWith(_ =>
            {
                if (!cts.IsCancellationRequested && !_closed)
                    _host.Dispatcher.BeginInvoke(() => { _toastVisible = false; RepaintCore(false); });
            }, TaskScheduler.Default);
            RepaintCore(false);
        });
    }

    public Task<bool> Confirm(string title, string message, bool isDanger = false) =>
        NativeModalDialog.ShowConfirmAsync(_hwnd, title, message, isDanger: isDanger);

    public void Safe(Action action)
    {
        try { action(); }
        catch (Exception ex) { ShowMessage("操作未完成", ex.Message); }
    }

    public async Task Run(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { ShowMessage("操作未完成", ex.Message); }
    }

    public void ToggleSidebar()
    {
        _userToggledSidebar = true;
        _sidebarUserCollapsed = !_sidebarCompact;
        _layoutDirty = true;
        Repaint();
    }

    private float ResolveSidebarWidth(float logW, SineMetrics m)
    {
        float collapseW = m.SidebarCollapseThreshold;
        float hyst = m.Hysteresis;
        if (_sidebarAutoCollapsed)
        {
            if (logW >= collapseW + hyst) _sidebarAutoCollapsed = false;
        }
        else if (logW < collapseW - hyst)
        {
            _sidebarAutoCollapsed = true;
        }

        _sidebarCompact = _userToggledSidebar ? _sidebarUserCollapsed : _sidebarAutoCollapsed;
        return _sidebarCompact ? m.SidebarCompactW : m.SidebarExpandedW;
    }

    internal void Repaint() => RepaintCore(layoutDirty: true);

    private void RepaintCore(bool layoutDirty)
    {
        if (_closed || _dib == null || _hwnd == 0 || _clientW <= 0 || _clientH <= 0) return;
        if (layoutDirty) _layoutDirty = true;
        _dib.EnsureSize(_clientW, _clientH);
        RenderToDib(_dib, _clientW, _clientH, _scale, monitorHwnd: _hwnd);
        _dib.PresentImmediate(_hwnd);
        if (_ctx.FrameHasActiveAnimation || _bodyScroll.IsAnimating || _navScroll.IsAnimating)
            StartAnimTimer();
    }

    internal void RenderToDib(LayeredDib dib, int pxW, int pxH, float s, nint monitorHwnd = 0)
    {
        _ctx.FrameHasActiveAnimation = false;
        using var g = Graphics.FromImage(dib.Canvas);
        bool d2d = DirectWriteText.BeginFrame(dib.MemoryDc, pxW, pxH, monitorHwnd: monitorHwnd);
        try
        {
            RenderToGraphics(g, pxW, pxH, s);
        }
        finally
        {
            if (d2d) DirectWriteText.EndFrame();
        }
        if (d2d) dib.ForceOpaqueAlpha();
    }

    internal void RenderToGraphics(Graphics g, int pxW, int pxH, float s)
    {
        _ctx.Scale = s;
        var m = _ctx.Metrics;
        var t = NativeTheme.Current;
        float logW = pxW / s;
        float logH = pxH / s;

        float sideW = ResolveSidebarWidth(logW, m);
        bool compact = _sidebarCompact;
        float contentX = sideW;
        float contentW = Math.Max(200f, logW - sideW);

        float topBarPx = MathF.Round(TopBarH * s);
        float sidePx = MathF.Round(sideW * s);

        // 1. Two-Column Full-Height Structural Planes (Zero Top-Bar Divider, Zero Bottom Strip)
        NativeDraw.Clear(g, t.BgSurface);
        NativeDraw.FillRect(g, new RectangleF(0, 0, sidePx, pxH), t.BgCanvas);

        // 2. Left Sidebar Rail (Collapse Toggle + Grouped Nav + Pinned Footer)
        _sidebarToggleRect = new RectangleF(0f, 0f, m.SidebarCompactW, TopBarH);
        {
            var trPx = _ctx.ScaleRect(_sidebarToggleRect);
            if (_hoverSidebarToggle)
            {
                NativeDraw.FillRect(g, trPx, _pressedSidebarToggle ? t.BgMuted : t.BgSubtle);
                if (t.HighContrast) NativeDraw.StrokeInsetBox(g, trPx, 1, t.BorderStrong);
            }
            NativeDraw.DrawSineIcon(g, SineIconId.Menu, trPx, 20f, s, _hoverSidebarToggle ? t.IconSelected : t.IconAction);
        }

        const float navRowH = SineTokens.Control.HeightStandardDip; // 32 DIP
        const float navGap = 4f;
        const float groupHeaderH = 24f;
        float padX = 4f;
        float navItemW = Math.Max(20f, sideW - padX * 2f);

        int pinnedCount = _navItems.Count(item => item.Bottom);
        float pinnedBlockH = pinnedCount * (navRowH + navGap) + 12f;
        float navTop = TopBarH + 8f;
        float pinnedTop = Math.Max(navTop + 40f, logH - pinnedBlockH);
        _navViewport = RectangleF.FromLTRB(0, navTop, sideW, Math.Max(navTop, pinnedTop - 8f));

        // Measure scrollable top nav height (accounting for Micro group headers in expanded mode)
        float navTotalH = 0f;
        string measureGrp = "";
        foreach (var item in _navItems)
        {
            if (item.Bottom) continue;
            if (!string.IsNullOrEmpty(item.Group) && item.Group != measureGrp)
            {
                navTotalH += compact ? 10f : groupHeaderH + 4f;
                measureGrp = item.Group;
            }
            navTotalH += navRowH + navGap;
        }
        _navScroll.Clamp(Math.Max(0f, navTotalH - _navViewport.Height));

        float navY = navTop - _navScroll.Current;
        string lastGroup = "";
        NativeDraw.WithClip(g, _ctx.ScaleRect(_navViewport), () =>
        {
            for (int i = 0; i < _navItems.Count; i++)
            {
                var item = _navItems[i];
                if (item.Bottom) continue;
                if (!string.IsNullOrEmpty(item.Group) && item.Group != lastGroup)
                {
                    if (compact)
                    {
                        float sepY = MathF.Round((navY + 5f) * s);
                        NativeDraw.DrawHairlineH(g, MathF.Round(10f * s), sepY, Math.Max(4f, sidePx - MathF.Round(20f * s)), t.BorderSubtle);
                        navY += 10f;
                    }
                    else
                    {
                        navY += 6f;
                        var grpRect = new RectangleF(14f * s, MathF.Round(navY * s), Math.Max(1f, sidePx - 24f * s), MathF.Round((groupHeaderH - 4f) * s));
                        NativeDraw.DrawRoleText(g, item.Group, grpRect, SineTextRole.Micro, s, t.InkSecondary, strong: true, dark: t.Dark);
                        navY += groupHeaderH - 2f;
                    }
                    lastGroup = item.Group;
                }

                var row = new RectangleF(padX, navY, navItemW, navRowH);
                item.Rect = RectangleF.Intersect(row, _navViewport);
                if (!item.Rect.IsEmpty)
                    PaintNavItem(g, item, _ctx.ScaleRect(row), compact, i == _hoverNav, i == _pressedNav, s, t);
                navY += navRowH + navGap;
            }
        });

        // 1px hairline above bottom pinned section (SinE-Win SPEC §4.1.5)
        NativeDraw.DrawHairlineH(g, MathF.Round(8f * s), MathF.Round((pinnedTop - 4f) * s), Math.Max(8f, sidePx - MathF.Round(16f * s)), t.BorderSubtle);

        float pinnedY = pinnedTop + 2f;
        var pinnedClip = new RectangleF(0, pinnedTop, sideW, Math.Max(0f, logH - pinnedTop));
        NativeDraw.WithClip(g, _ctx.ScaleRect(pinnedClip), () =>
        {
            for (int i = 0; i < _navItems.Count; i++)
            {
                var item = _navItems[i];
                if (!item.Bottom) continue;
                var row = new RectangleF(padX, pinnedY, navItemW, navRowH);
                item.Rect = RectangleF.Intersect(row, pinnedClip);
                if (!item.Rect.IsEmpty)
                    PaintNavItem(g, item, _ctx.ScaleRect(row), compact, i == _hoverNav, i == _pressedNav, s, t);
                pinnedY += navRowH + navGap;
            }
        });

        if (_navScroll.Max > 0f && _navViewport.Height > 18f)
        {
            float thumbH = Math.Max(16f, _navViewport.Height * _navViewport.Height / Math.Max(1f, navTotalH));
            float thumbY = navTop + (_navViewport.Height - thumbH) * _navScroll.Current / _navScroll.Max;
            NativeDraw.FillRect(g, _ctx.ScaleRect(new RectangleF(sideW - 3.5f, thumbY, 2.5f, thumbH)), t.BorderStrong);
        }

        // 3. Open Fluid Workspace (Starts cleanly below 36 DIP drag band; 36/24/16 DIP symmetrical margins)
        float bodyTop = TopBarH;
        float vpH = Math.Max(0f, logH - bodyTop);
        _bodyViewport = new RectangleF(contentX, bodyTop, contentW, vpH);

        if (_currentPage != null)
        {
            float targetEdgeInset = m.PagePadding(contentW);
            float topPad = vpH < 500f ? SineTokens.Space.MdDip : SineTokens.Space.XlDip;
            float contentTop = bodyTop + topPad;

            bool needLayout = _layoutDirty
                || !ReferenceEquals(_cachedPage, _currentPage)
                || MathF.Abs(_cachedInnerW - contentW) > 0.1f
                || MathF.Abs(_cachedScale - s) > 0.001f
                || MathF.Abs(_cachedContentTop - contentTop) > 0.1f
                || MathF.Abs(_currentPage.Root.EdgeInsetH - targetEdgeInset) > 0.5f;

            if (needLayout)
            {
                _currentPage.Root.EdgeInsetH = targetEdgeInset;
                var pageSz = _currentPage.Root.Measure(g, contentW, s);
                _cachedScrollVpH = Math.Max(0f, vpH);
                float totalContentH = topPad + pageSz.Height + SineTokens.Space.XlDip;
                _bodyScroll.Clamp(Math.Max(0f, totalContentH - vpH));
                _currentPage.Root.ArrangeWithGraphics(g, new RectangleF(contentX, contentTop - _bodyScroll.Current, contentW, pageSz.Height), s);
                _cachedPage = _currentPage;
                _cachedInnerW = contentW;
                _cachedScale = s;
                _cachedContentTop = contentTop;
                _arrangedScrollY = _bodyScroll.Current;
                _layoutDirty = false;
            }
            else
            {
                float dy = _arrangedScrollY - _bodyScroll.Current;
                if (MathF.Abs(dy) > 0.001f)
                {
                    _currentPage.Root.OffsetBounds(dy);
                    _arrangedScrollY = _bodyScroll.Current;
                }
            }

            NativeDraw.WithClip(g, _ctx.ScaleRect(_bodyViewport), () =>
            {
                _ctx.ViewportClip = _bodyViewport;
                try
                {
                    _currentPage.Root.Paint(g, _ctx);
                    _ctx.PaintFocus(g);
                }
                finally
                {
                    _ctx.ViewportClip = RectangleF.Empty;
                }
            });

            if (_bodyScroll.Max > 1f && vpH > 28f)
            {
                float ratio = vpH / (vpH + _bodyScroll.Max);
                float thumbH = Math.Max(28f, vpH * ratio);
                float thumbY = bodyTop + (_bodyScroll.Current / _bodyScroll.Max) * (vpH - thumbH);
                NativeDraw.FillRect(g, new RectangleF(MathF.Round((contentX + contentW - 5.5f) * s), MathF.Round(thumbY * s), MathF.Max(2f, MathF.Round(3f * s)), MathF.Round(thumbH * s)),
                    _draggingScrollbar ? t.InkSecondary : t.BorderStrong);
            }
        }
        else
        {
            _bodyScroll.Reset();
        }

        // 4. Unbroken Full-Height Sidebar Hairline (1 Physical px)
        NativeDraw.DrawHairlineV(g, sidePx - 1f, 0f, pxH, t.BorderSubtle);

        // 5. Window-Level 46x36 DIP 1 Physical px Caption Controls (SinE-Win SPEC §4.1.2)
        bool zoomed = Win32.IsZoomed(_hwnd);
        for (int i = 0; i < 3; i++)
        {
            float cx = logW - (3 - i) * CaptionBtnW;
            var cr = new RectangleF(MathF.Round(cx * s), 0f, MathF.Round(CaptionBtnW * s), topBarPx);
            bool hov = _hoverCaption == i;
            bool prs = _pressedCaption == i && hov;
            if (hov)
            {
                Color bg = i == 2 ? (prs ? t.DangerPressed : t.DangerFill) : (prs ? t.BgMuted : t.BgSubtle);
                NativeDraw.FillRect(g, cr, bg);
            }
            Color fg = hov && i == 2 ? t.DangerInk : (hov ? t.IconSelected : t.IconAction);
            if (i == 0) NativeDraw.DrawCaptionMinimize1Px(g, cr, s, fg);
            else if (i == 1) NativeDraw.DrawCaptionMaximize1Px(g, cr, s, zoomed, fg);
            else NativeDraw.DrawCaptionClose1Px(g, cr, s, fg);
        }

        // 6. Non-Blocking Bottom-Left Toast (SinE-Win ToastState)
        _toastCloseRect = RectangleF.Empty;
        if (_toastVisible && !string.IsNullOrWhiteSpace(_toastText))
        {
            var (toneFill, _, _, toneBorder, _) = t.ToneColors(_toastTone);
            float maxToastW = Math.Min(460f, contentW - 40f);
            var textSz = NativeDraw.MeasureRoleText(_toastText, SineTextRole.Caption, s, dark: t.Dark, maxWidthDip: Math.Max(80f, maxToastW - 56f), multiline: true);
            float tw = Math.Clamp(textSz.Width + 56f, 160f, maxToastW);
            float th = Math.Max(36f, MathF.Ceiling(textSz.Height) + 18f);
            float tx = contentX + 20f;
            float ty = logH - 20f - th;
            var trPx = _ctx.ScaleRect(new RectangleF(tx, ty, tw, th));

            NativeDraw.DrawContactShadow(g, t, trPx, s, offsetDip: 2.5f);
            NativeDraw.FillRect(g, trPx, t.BgElevated);
            NativeDraw.StrokeInsetBox(g, trPx, 1, t.HighContrast ? t.BorderStrong : toneBorder);
            NativeDraw.FillRect(g, new RectangleF(trPx.X, trPx.Y, MathF.Max(2f, MathF.Round(3f * s)), trPx.Height), toneFill);

            NativeDraw.DrawRoleText(g, _toastText, new RectangleF(trPx.X + 14f * s, trPx.Y + 6f * s, Math.Max(1f, trPx.Width - 44f * s), Math.Max(1f, trPx.Height - 12f * s)),
                SineTextRole.Caption, s, t.InkPrimary, dark: t.Dark, vAlign: StringAlignment.Center, multiline: true, ellipsis: false);

            _toastCloseRect = new RectangleF(tx + tw - 30f, ty + (th - 24f) * 0.5f, 24f, 24f);
            NativeDraw.DrawSineIcon(g, SineIconId.Close, _ctx.ScaleRect(_toastCloseRect), 12f, s, t.IconSupporting);
        }

        // 7. Sharp 0px Tooltip (compact sidebar icons, collapse button, caption buttons, explicit icon buttons)
        if (!string.IsNullOrWhiteSpace(_ctx.ActiveTooltip))
        {
            float tipMaxW = Math.Min(300f, logW - 32f);
            var tipSz = NativeDraw.MeasureRoleText(_ctx.ActiveTooltip, SineTextRole.Micro, s, dark: t.Dark, maxWidthDip: tipMaxW, multiline: true);
            float tw = Math.Min(tipMaxW, MathF.Ceiling(tipSz.Width) + 16f);
            float th = MathF.Ceiling(tipSz.Height) + 10f;
            float tx = Math.Clamp(_ctx.TooltipAnchor.X + 12f, 8f, logW - tw - 8f);
            float ty = _ctx.TooltipAnchor.Y + 18f;
            if (ty + th > logH - 8f) ty = Math.Max(8f, _ctx.TooltipAnchor.Y - th - 8f);
            var trPx = _ctx.ScaleRect(new RectangleF(tx, ty, tw, th));

            NativeDraw.DrawContactShadow(g, t, trPx, s, offsetDip: 2f);
            NativeDraw.FillRect(g, trPx, t.BgElevated);
            NativeDraw.StrokeInsetBox(g, trPx, 1, t.BorderControl);
            NativeDraw.DrawRoleText(g, _ctx.ActiveTooltip, new RectangleF(trPx.X + 8f * s, trPx.Y + 4f * s, Math.Max(1f, trPx.Width - 16f * s), Math.Max(1f, trPx.Height - 8f * s)),
                SineTextRole.Micro, s, t.InkPrimary, dark: t.Dark, vAlign: StringAlignment.Center, multiline: true, ellipsis: false);
        }

        // Crisp 1px outer frame
        NativeDraw.StrokeInsetBox(g, new RectangleF(0f, 0f, pxW, pxH), 1, t.BorderControl);
    }

    private void PaintNavItem(Graphics g, NavItem item, RectangleF rectPx, bool compact, bool hovered, bool pressed, float scale, NativeTheme theme)
    {
        bool active = item.Key == _activeNavKey;

        // Navigation-location language (SinE-Win SPEC §2.1.3): neutral surface ladder + 3 DIP Brand Yellow bar
        if (pressed || (active && hovered))
            NativeDraw.FillRect(g, rectPx, theme.BgMuted);
        else if (active || hovered)
            NativeDraw.FillRect(g, rectPx, theme.BgSubtle);

        if (theme.HighContrast && (active || hovered))
            NativeDraw.StrokeInsetBox(g, rectPx, 1, active ? theme.FocusRing : theme.BorderStrong);

        if (active)
        {
            float bw = MathF.Max(2f, MathF.Round(3f * scale));
            float bh = MathF.Round(16f * scale);
            NativeDraw.FillRect(g, new RectangleF(rectPx.X, MathF.Round(rectPx.Y + (rectPx.Height - bh) * 0.5f), bw, bh), theme.AccentFill);
        }

        float iconColW = MathF.Round(40f * scale);
        Color iconFg = (active || hovered) ? theme.IconSelected : theme.IconAction;
        var iconBox = compact ? rectPx : new RectangleF(rectPx.X, rectPx.Y, iconColW, rectPx.Height);
        NativeDraw.DrawSineIcon(g, item.Icon, iconBox, 20f, scale, iconFg);

        if (compact) return;

        float tx = rectPx.X + iconColW + MathF.Round(2f * scale);
        var (showDot, alertDot) = GetNavDotState(item.Key);
        float rightPad = showDot && alertDot ? 22f * scale : 10f * scale;
        NativeDraw.DrawRoleText(g, item.Title, new RectangleF(tx, rectPx.Y, Math.Max(1f, rectPx.Right - rightPad - tx), rectPx.Height),
            SineTextRole.Control, scale, theme.InkPrimary, strong: active, dark: theme.Dark);

        if (showDot && alertDot)
        {
            float dot = MathF.Max(5f, MathF.Round(6f * scale));
            NativeDraw.FillRect(g, new RectangleF(MathF.Round(rectPx.Right - 10f * scale - dot), MathF.Round(rectPx.Y + (rectPx.Height - dot) * 0.5f), dot, dot), theme.DangerFill);
        }
    }

    private UiElement? HitTestPageRow(PointF point) => _bodyViewport.Contains(point) ? _currentPage?.Root.HitTestRow(point) : null;
    private UiElement? HitTestPage(PointF point) => _bodyViewport.Contains(point) ? _currentPage?.Root.HitTest(point) : null;

    private void ReleasePointerCapture()
    {
        _draggingScrollbar = false;
        _pressedNav = -1;
        _pressedCaption = -1;
        _pressedSidebarToggle = false;
        _ctx.Pressed = null;
        _ctx.Captured?.OnMouseUp(_ctx, PointF.Empty);
        _ctx.Captured = null;
        if (_hwnd != 0 && Win32.GetCapture() == _hwnd) Win32.ReleaseCapture();
    }

    private (bool Show, bool Alert) GetNavDotState(string key)
    {
        if (key == "Home")
        {
            bool err = _host.Tools.Tools.Any(t => t.Service.Category == ToolCategory.Daily && t.Error != null);
            return (err, err);
        }
        if (key == "Devices")
        {
            bool alert = _host.Links.HasAlert("Devices")
                || _host.Tools.Tools.Any(t => t.Service.Category == ToolCategory.Interconnect && (_host.Links.HasAlert(t.Service.Key) || t.Error != null));
            return (alert, alert);
        }
        return (false, false);
    }

    private int HitTestCaption(PointF logPt)
    {
        float logW = _clientW / _scale;
        if (logPt.Y < 0 || logPt.Y > TopBarH || logPt.X < logW - CaptionBtnW * 3f) return -1;
        return Math.Clamp((int)((logPt.X - (logW - CaptionBtnW * 3f)) / CaptionBtnW), 0, 2);
    }

    private int HitTestNav(PointF logPt)
    {
        for (int i = 0; i < _navItems.Count; i++)
            if (_navItems[i].Rect.Contains(logPt)) return i;
        return -1;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_SYSCOMMAND:
                if (((int)wParam & 0xFFF0) == 0xF100) return 0;
                break;

            case Win32.WM_KILLFOCUS:
                // Recording suspends all global hotkeys. Cancel it when another window takes focus.
                if (_ctx.Focused is UiShortcutBox) _ctx.SetFocus(null);
                break;

            case Win32.WM_NCCALCSIZE:
                if (wParam != 0)
                {
                    if (Win32.IsZoomed(hwnd))
                    {
                        var rc = Marshal.PtrToStructure<Win32.RECT>(lParam);
                        var work = DesktopCapture.WorkAreaForWindow(hwnd);
                        rc.Left = work.Left; rc.Top = work.Top; rc.Right = work.Right; rc.Bottom = work.Bottom;
                        Marshal.StructureToPtr(rc, lParam, false);
                    }
                    return 0;
                }
                break;

            case Win32.WM_GETMINMAXINFO:
            {
                var mmi = Marshal.PtrToStructure<Win32.MINMAXINFO>(lParam);
                var work = DesktopCapture.WorkAreaForWindow(hwnd);
                mmi.ptMinTrackSize = new Win32.POINT
                {
                    X = Math.Min(work.Width, (int)(560 * _scale)),
                    Y = Math.Min(work.Height, (int)(400 * _scale))
                };
                Marshal.StructureToPtr(mmi, lParam, false);
                return 0;
            }

            case Win32.WM_NCHITTEST:
            {
                int sx = (short)(lParam & 0xFFFF);
                int sy = (short)((lParam >> 16) & 0xFFFF);
                var pt = new Win32.POINT { X = sx, Y = sy };
                Win32.ScreenToClient(hwnd, ref pt);
                int edge = (int)(6 * _scale);
                if (!Win32.IsZoomed(hwnd))
                {
                    bool l = pt.X < edge, r = pt.X >= _clientW - edge, t = pt.Y < edge, b = pt.Y >= _clientH - edge;
                    if (t && l) return Win32.HTTOPLEFT;
                    if (t && r) return Win32.HTTOPRIGHT;
                    if (b && l) return Win32.HTBOTTOMLEFT;
                    if (b && r) return Win32.HTBOTTOMRIGHT;
                    if (l) return Win32.HTLEFT;
                    if (r) return Win32.HTRIGHT;
                    if (t) return Win32.HTTOP;
                    if (b) return Win32.HTBOTTOM;
                }
                var logPt = new PointF(pt.X / _scale, pt.Y / _scale);
                if (logPt.Y <= TopBarH && !_sidebarToggleRect.Contains(logPt) && HitTestCaption(logPt) < 0)
                    return Win32.HTCAPTION;
                return Win32.HTCLIENT;
            }

            case Win32.WM_DPICHANGED:
            {
                uint dpi = (uint)(wParam & 0xFFFF);
                if (dpi == 0) return 0;

                _scale = dpi / 96f;
                _ctx.Scale = _scale;
                var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
                var bounds = Rectangle.FromLTRB(suggested.Left, suggested.Top, suggested.Right, suggested.Bottom);
                if (!Win32.IsZoomed(hwnd))
                    bounds = Win32.FitToWorkArea(bounds, DesktopCapture.WorkArea(bounds));

                _changingDpi = true;
                try
                {
                    Win32.SetWindowPos(hwnd, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height,
                        Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                }
                finally { _changingDpi = false; }
                ReadClientSize();
                Repaint();
                return 0;
            }

            case Win32.WM_SETTINGCHANGE:
                _host.Dispatcher.BeginInvoke(ApplyTheme);
                break;

            case Win32.WM_SIZE:
            {
                if (_changingDpi) return 0;
                int nw = (int)(lParam & 0xFFFF);
                int nh = (int)((lParam >> 16) & 0xFFFF);
                if (nw > 0 && nh > 0)
                {
                    _clientW = nw;
                    _clientH = nh;
                    if (_visible && !Win32.IsZoomed(hwnd) && !Win32.IsIconic(hwnd))
                    {
                        _host.Tools.Settings.WindowWidth = Math.Clamp(nw / _scale, 560, 1600);
                        _host.Tools.Settings.WindowHeight = Math.Clamp(nh / _scale, 400, 1200);
                    }
                    Repaint();
                }
                return 0;
            }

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
                    if (_visible && !Win32.IsIconic(hwnd) && _ctx.Focused is UiTextBox) { _ctx.CaretVisible = !_ctx.CaretVisible; RepaintCore(false); }
                }
                else if ((nuint)wParam == AnimTimerId)
                {
                    if (!_visible || Win32.IsIconic(hwnd)) { StopAnimTimer(); return 0; }
                    long now = Stopwatch.GetTimestamp();
                    bool moved = _bodyScroll.Step(now) | _navScroll.Step(now);
                    if (moved || _ctx.FrameHasActiveAnimation) RepaintCore(false);
                    if (!_bodyScroll.IsAnimating && !_navScroll.IsAnimating && !_ctx.FrameHasActiveAnimation)
                        StopAnimTimer();
                }
                return 0;

            case Win32.WM_DROPFILES:
            {
                var files = Win32.ReadDroppedFiles(wParam);
                if (files.Length > 0 && _currentPage != null)
                {
                    Win32.GetCursorPos(out var pt);
                    Win32.ScreenToClient(hwnd, ref pt);
                    var logPt = new PointF(pt.X / _scale, pt.Y / _scale);
                    if (_bodyViewport.Contains(logPt) && !_currentPage.Root.DispatchFilesDropped(logPt, files))
                        _currentPage.OnFilesDropped(files);
                }
                return 0;
            }

            case Win32.WM_MOUSEMOVE:
            {
                if (!_tracking)
                {
                    var tme = new Win32.TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(), dwFlags = 2, hwndTrack = hwnd };
                    Win32.TrackMouseEvent(ref tme);
                    _tracking = true;
                }
                var logPt = new PointF((short)(lParam & 0xFFFF) / _scale, (short)((lParam >> 16) & 0xFFFF) / _scale);
                _ctx.MouseLogical = logPt;

                if (_draggingScrollbar && _bodyScroll.Max > 0f)
                {
                    float vpH = _cachedScrollVpH > 1f ? _cachedScrollVpH : _bodyViewport.Height;
                    float ratio = vpH / (vpH + _bodyScroll.Max);
                    float trackRange = Math.Max(10f, vpH - Math.Max(28f, vpH * ratio));
                    _bodyScroll.JumpTo(_scrollDragStartOffset + ((logPt.Y - _scrollDragStartY) / trackRange) * _bodyScroll.Max);
                    RepaintCore(false);
                    return 0;
                }

                if (_ctx.Captured != null && _dib != null)
                {
                    using var g = Graphics.FromImage(_dib.Canvas);
                    _ctx.Captured.OnMouseMove(_ctx, g, logPt);
                    RepaintCore(false);
                    return 0;
                }

                bool sideToggle = _sidebarToggleRect.Contains(logPt);
                int cap = !sideToggle ? HitTestCaption(logPt) : -1;
                int nav = !sideToggle && cap < 0 ? HitTestNav(logPt) : -1;
                UiElement? hit = !sideToggle && cap < 0 && nav < 0 ? HitTestPage(logPt) : null;
                UiElement? row = !sideToggle && cap < 0 && nav < 0 ? HitTestPageRow(logPt) : null;

                string? tip = sideToggle
                    ? (_sidebarCompact ? "展开侧栏 (Ctrl+B)" : "收起侧栏 (Ctrl+B)")
                    : cap == 0 ? "最小化"
                    : cap == 1 ? (Win32.IsZoomed(hwnd) ? "向下还原" : "最大化")
                    : cap == 2 ? "关闭"
                    : nav >= 0 && _sidebarCompact ? _navItems[nav].Title
                    : (hit != null && hit is not UiRow && hit is not UiNavLinkRow && hit is not UiToolCard && hit is not UiModuleCard ? hit.Tooltip : null);

                bool dirty = sideToggle != _hoverSidebarToggle || cap != _hoverCaption || nav != _hoverNav
                    || !ReferenceEquals(hit, _ctx.Hovered) || !ReferenceEquals(row, _ctx.HoveredRow) || tip != _ctx.ActiveTooltip
                    || hit is UiTabs or UiSegmented;
                _hoverSidebarToggle = sideToggle;
                _hoverCaption = cap;
                _hoverNav = nav;
                _ctx.Hovered = hit;
                _ctx.HoveredRow = row;
                _ctx.ActiveTooltip = tip;
                if (tip != null) _ctx.TooltipAnchor = logPt;
                if (dirty) RepaintCore(false);
                return 0;
            }

            case Win32.WM_MOUSELEAVE:
                _tracking = false;
                if (_hoverSidebarToggle || _hoverCaption != -1 || _hoverNav != -1 || _ctx.Hovered != null || _ctx.HoveredRow != null || _ctx.ActiveTooltip != null)
                {
                    _hoverSidebarToggle = false;
                    _hoverCaption = -1;
                    _hoverNav = -1;
                    _ctx.Hovered = null;
                    _ctx.HoveredRow = null;
                    _ctx.ActiveTooltip = null;
                    RepaintCore(false);
                }
                return 0;

            case Win32.WM_SETCURSOR:
                if (((int)lParam & 0xFFFF) == Win32.HTCLIENT)
                {
                    // SinE-Win SPEC §3.3: regular buttons, nav, toggles, rows stay IDC_ARROW
                    int cid = _ctx.Hovered?.WantIBeamCursor == true ? Win32.IDC_IBEAM
                        : _ctx.Hovered?.WantHandCursor == true ? Win32.IDC_HAND
                        : Win32.IDC_ARROW;
                    Win32.SetCursor(Win32.LoadCursorW(0, cid));
                    return 1;
                }
                break;

            case Win32.WM_LBUTTONDOWN:
            case Win32.WM_LBUTTONDBLCLK:
            {
                var logPt = new PointF((short)(lParam & 0xFFFF) / _scale, (short)((lParam >> 16) & 0xFFFF) / _scale);
                _ctx.MouseLogical = logPt;
                if (_sidebarToggleRect.Contains(logPt))
                {
                    _pressedSidebarToggle = true;
                    Win32.SetCapture(hwnd);
                    RepaintCore(false);
                    return 0;
                }

                int cap = HitTestCaption(logPt);
                if (cap >= 0)
                {
                    _pressedCaption = cap;
                    Win32.SetCapture(hwnd);
                    RepaintCore(false);
                    return 0;
                }

                if (_toastVisible && _toastCloseRect.Contains(logPt))
                {
                    _toastVisible = false;
                    RepaintCore(false);
                    return 0;
                }

                if (_bodyScroll.Max > 1f && logPt.X >= _bodyViewport.Right - 14f && logPt.X <= _bodyViewport.Right && _bodyViewport.Contains(logPt))
                {
                    _draggingScrollbar = true;
                    _scrollDragStartY = logPt.Y;
                    _scrollDragStartOffset = _bodyScroll.Current;
                    Win32.SetCapture(hwnd);
                    RepaintCore(false);
                    return 0;
                }

                int nav = HitTestNav(logPt);
                if (nav >= 0)
                {
                    _pressedNav = nav;
                    Win32.SetCapture(hwnd);
                    RepaintCore(false);
                    return 0;
                }

                var hit = HitTestPage(logPt);
                if (hit != null && _dib != null)
                {
                    _ctx.KeyboardFocus = false;
                    _ctx.SetFocus(hit.CanTakeFocus ? hit : null);
                    using var g = Graphics.FromImage(_dib.Canvas);
                    hit.OnMouseDown(_ctx, g, logPt, msg == Win32.WM_LBUTTONDBLCLK);
                    if (_ctx.Captured != null) Win32.SetCapture(hwnd);
                    Repaint();
                }
                else
                {
                    _ctx.SetFocus(null);
                    if (_ctx.SelectedRow != null) { _ctx.SelectedRow = null; RepaintCore(false); }
                }
                return 0;
            }

            case Win32.WM_CAPTURECHANGED:
                ReleasePointerCapture();
                Repaint();
                return 0;

            case Win32.WM_LBUTTONUP:
            {
                var logPt = new PointF((short)(lParam & 0xFFFF) / _scale, (short)((lParam >> 16) & 0xFFFF) / _scale);
                _ctx.MouseLogical = logPt;
                if (_draggingScrollbar)
                {
                    _draggingScrollbar = false;
                    Win32.ReleaseCapture();
                    RepaintCore(false);
                    return 0;
                }
                if (_pressedSidebarToggle)
                {
                    _pressedSidebarToggle = false;
                    if (Win32.GetCapture() == hwnd) Win32.ReleaseCapture();
                    if (_sidebarToggleRect.Contains(logPt)) ToggleSidebar();
                    else RepaintCore(false);
                    return 0;
                }
                if (_pressedCaption >= 0)
                {
                    int pCap = _pressedCaption;
                    _pressedCaption = -1;
                    if (Win32.GetCapture() == hwnd) Win32.ReleaseCapture();
                    if (HitTestCaption(logPt) == pCap)
                    {
                        if (pCap == 0) Win32.ShowWindow(hwnd, Win32.SW_MINIMIZE);
                        else if (pCap == 1) Win32.ShowWindow(hwnd, Win32.IsZoomed(hwnd) ? Win32.SW_RESTORE : Win32.SW_MAXIMIZE);
                        else if (pCap == 2) HandleCloseRequested();
                    }
                    else RepaintCore(false);
                    return 0;
                }
                if (_pressedNav >= 0)
                {
                    int pNav = _pressedNav;
                    _pressedNav = -1;
                    if (Win32.GetCapture() == hwnd) Win32.ReleaseCapture();
                    if (HitTestNav(logPt) == pNav) Navigate(_navItems[pNav].Key);
                    else RepaintCore(false);
                    return 0;
                }
                if (_ctx.Captured != null || _ctx.Pressed != null)
                {
                    var cap = _ctx.Captured ?? _ctx.Pressed;
                    var wasPressed = _ctx.Pressed;
                    _ctx.Captured = null;
                    if (Win32.GetCapture() == hwnd) Win32.ReleaseCapture();
                    _ctx.Pressed = wasPressed;
                    cap?.OnMouseUp(_ctx, logPt);
                    _ctx.Pressed = null;
                    Repaint();
                }
                return 0;
            }

            case Win32.WM_RBUTTONUP:
            {
                var logPt = new PointF((short)(lParam & 0xFFFF) / _scale, (short)((lParam >> 16) & 0xFFFF) / _scale);
                _ctx.MouseLogical = logPt;
                var hit = HitTestPage(logPt);
                if (hit != null)
                {
                    var scr = new Win32.POINT { X = (short)(lParam & 0xFFFF), Y = (short)((lParam >> 16) & 0xFFFF) };
                    Win32.ClientToScreen(hwnd, ref scr);
                    if (hit.OnRightClick(_ctx, new Point(scr.X, scr.Y), logPt)) Repaint();
                }
                return 0;
            }

            case Win32.WM_MOUSEWHEEL:
            {
                int delta = (short)((long)wParam >> 16);
                var point = new Win32.POINT { X = (short)(lParam & 0xFFFF), Y = (short)((lParam >> 16) & 0xFFFF) };
                Win32.ScreenToClient(hwnd, ref point);
                var logPt = new PointF(point.X / _scale, point.Y / _scale);
                if (_navViewport.Contains(logPt))
                {
                    _hoverNav = -1;
                    _ctx.ActiveTooltip = null;
                    if (_navScroll.AddWheelDelta(delta, 56f))
                    {
                        _navScroll.Step(Stopwatch.GetTimestamp());
                        RepaintCore(false);
                        if (_navScroll.IsAnimating) StartAnimTimer();
                    }
                    return 0;
                }
                if (!_bodyViewport.Contains(logPt)) return 0;
                if (ReferenceEquals(HitTestPage(logPt), _ctx.Focused) && _ctx.Focused?.OnMouseWheel(_ctx, delta) == true)
                    return 0;
                _ctx.ActiveTooltip = null;
                _ctx.Hovered = null;
                _ctx.HoveredRow = null;
                if (_bodyScroll.AddWheelDelta(delta, 76f))
                {
                    _bodyScroll.Step(Stopwatch.GetTimestamp());
                    RepaintCore(false);
                    if (_bodyScroll.IsAnimating) StartAnimTimer();
                }
                return 0;
            }

            case Win32.WM_KEYDOWN:
            case Win32.WM_SYSKEYDOWN:
            {
                int vk = (int)wParam;
                bool ctrl = Win32.IsCtrlDown(), shift = Win32.IsShiftDown(), alt = Win32.IsAltDown();

                // Ctrl+B toggles left sidebar collapse (SinE-Win SPEC §4.1.5)
                if (ctrl && !alt && !shift && vk == 'B' && _ctx.Focused is not UiTextBox)
                {
                    ToggleSidebar();
                    return 0;
                }

                // Alt+Left navigates back from a daily tool drill-down to Tools workbench
                if (alt && !ctrl && !shift && vk == 0x25 && _activeNavKey == "Home" && _selected != "Home" && _ctx.Focused is not UiTextBox)
                {
                    Navigate("Home");
                    return 0;
                }

                if (vk == 0x09 && !ctrl && !alt && _currentPage != null &&
                    _ctx.Focused is not UiTextBox { Editor.IsComposing: true })
                {
                    if (_ctx.MoveFocus(_currentPage.Root, shift) is { } target)
                    {
                        float delta = target.Bounds.Top < _bodyViewport.Top ? target.Bounds.Top - _bodyViewport.Top
                            : Math.Max(0f, target.Bounds.Bottom - _bodyViewport.Bottom);
                        if (MathF.Abs(delta) > 0.5f) _bodyScroll.JumpTo(_bodyScroll.Current + delta);
                        RepaintCore(false);
                    }
                    return 0;
                }
                if (_ctx.Focused != null && _dib != null)
                {
                    if (_currentPage == null || !_currentPage.Root.FocusOrder().Contains(_ctx.Focused)) _ctx.SetFocus(null);
                    if (_ctx.HandleFocusedKey(vk, ctrl, shift, alt))
                    {
                        _ctx.CaretVisible = true;
                        Repaint();
                        return 0;
                    }
                }
                if (vk == 0x1B && !ctrl && !alt && _ctx.SelectedRow != null)
                {
                    _ctx.SelectedRow = null;
                    RepaintCore(false);
                    return 0;
                }
                break;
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
                HandleCloseRequested();
                return 0;
        }
        return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void HandleCloseRequested()
    {
        if (_host.Exiting) { Close(); return; }
        _host.Tools.SaveSettings();
        if (!_host.Tools.Settings.CloseToTray)
        {
            _host.Dispatcher.BeginInvoke(_host.Exit);
            return;
        }
        bool showTrayHint = _visible && !_host.Tools.GeneralReadFailed && !_host.Tools.Settings.TrayHintShown;
        if (showTrayHint)
        {
            _host.Tools.Settings.TrayHintShown = true;
            _host.Tools.SaveSettings();
        }
        Close();
        if (showTrayHint)
            _host.NotifyUser("STools 已在后台运行", "点击右下角托盘图标可随时打开设置。", success: true, forceSystemNotification: true);
    }

    private static void EnsureClass()
    {
        if (_registered) return;
        _registered = true;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            style = Win32.CS_HREDRAW | Win32.CS_VREDRAW | Win32.CS_DBLCLKS,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(ClassProc),
            hInstance = Win32.GetModuleHandleW(null),
            hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
            lpszClassName = ClassName
        };
        Win32.RegisterClassExW(ref wc);
    }

    private static readonly Win32.WndProc ClassProc = StaticProc;

    private static nint StaticProc(nint h, int m, nint w, nint l)
    {
        if (m == Win32.WM_NCCALCSIZE && w != 0 && !Instances.ContainsKey(h))
            return 0;
        return Instances.TryGetValue(h, out var win) ? win.WndProc(h, m, w, l) : Win32.DefWindowProcW(h, m, w, l);
    }
}
