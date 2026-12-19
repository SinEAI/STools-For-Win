using STools.Application;
using STools.Ai;
using STools.Contracts;
using STools.Desktop.NativeUi;
using STools.Desktop.Ui;
using STools.Features.ClipboardHistory;
using STools.Features.Interconnect;
using STools.Features.QrScan;
using STools.Features.Search;
using STools.Features.Translation;
using STools.Features.Brightness;
using STools.Features.ContextMenu;
using STools.Features.Touchpad;
using STools.Platform.Windows;

namespace STools.Desktop;

internal sealed class NativeSynchronizationContext(IUiDispatcher dispatcher) : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) => dispatcher.BeginInvoke(() => d(state));
    public override void Send(SendOrPostCallback d, object? state) => dispatcher.Invoke(() => d(state));
    public override SynchronizationContext CreateCopy() => this;
}

internal sealed class AppHost : IDisposable
{
    private readonly int _uiThreadId = Environment.CurrentManagedThreadId;

    public NativeDispatcher Dispatcher { get; }
    public HotkeyRegistry Hotkeys { get; }
    public ToolController Tools { get; }
    public ActionCatalog Actions { get; }
    public AiServices AiServices { get; }
    public AiClient Ai { get; }
    public TextTranslator TextTranslator { get; }
    public AiSearchHistory SearchHistory { get; }

    private readonly Dictionary<string, Func<MainWindow, ToolPage>> _pages = new(StringComparer.Ordinal);
    public SearchService Search { get; } = new();
    public TranslationService Translation { get; }
    public ClipboardHistoryService Clipboard { get; } = new();
    public BrightnessModule Brightness { get; } = new();
    public ThreeFingerDragModule Touchpad { get; } = new();
    public QrScanModule QrScan { get; } = new();
    internal InterconnectDesktop Links { get; }
    public InterconnectHub Interconnect => Links.Hub;
    public FileDropTool FileDrop => Interconnect.FileDrop;
    public ClipboardSyncTool ClipboardSync => Interconnect.ClipboardSync;
    public KeyMouseTool KeyMouse => Interconnect.KeyMouse;
    public ContextMenuModule ContextMenu { get; } = new();

    public string? PendingLocksmithPath { get; set; }
    public int? PendingManageTab { get; set; }
    public bool Exiting { get; private set; }

    private MainWindow? _main;
    private SearchWindow? _searchWindow;
    private ClipboardWindow? _clipboardWindow;
    private readonly BrightnessOsd _brightnessOsd = new();

    internal SearchWindow? ActiveSearchWindow => _searchWindow;
    internal ClipboardWindow? ActiveClipboardWindow => _clipboardWindow;
    internal BrightnessOsd ActiveBrightnessOsd => _brightnessOsd;
    private CaptureController? _capture;
    private QrScanController? _qrScanner;
    private TrayService? _tray;
    internal void SetTrayTooltip(string text) => _tray?.SetTooltip(text);
    private System.Threading.Timer? _idleTrimTimer;
    private CancellationTokenSource? _ocrAutoCts;

    public bool IsMainWindowVisible => _main is { Visible: true };
    public MainWindow? ActiveMainWindow => _main;

    public AppHost(HttpClient? textTransport = null, HotkeyRegistry? hotkeys = null)
    {
        Hotkeys = hotkeys ?? new HotkeyRegistry();
        Dispatcher = NativeDispatcher.CurrentDispatcher;
        var hub = new HostHub();
        InputCoordination.AttachHub(hub);
        Tools = new ToolController(Dispatcher, Hotkeys, hub: hub);
        Actions = new ActionCatalog(Tools);

        AiServices = new AiServices(Tools.Paths.SettingsDirectory);
        Ai = new AiClient(AiServices, textTransport);
        TextTranslator = new TextTranslator(AiServices, Ai, textTransport);
        Translation = new TranslationService(AiServices, Ai);
        SearchHistory = new AiSearchHistory(Tools.Paths.SubLocal("Search"));

        Links = new InterconnectDesktop(this);

        _pages["Home"] = w => new HomePage(this, w);
        _pages["Settings"] = w => new SettingsPage(this, w);
        _pages["AiServices"] = w => new SettingsPage(this, w);
        _pages["Shortcuts"] = w => new SettingsPage(this, w);

        // 1. Daily Enhancement Tools (with switches)
        RegisterTool(Search, w => Search.SettingsReadFailed
            ? ToolPage.SettingsRecovery(this, w, Search, Search.ReloadSettings) : new SearchPage(this, w),
            new ToolAction("search.open", Search.Key, "打开搜索", Sync(ShowSearch),
                new(() => Search.Settings.Hotkey, Search.SetShortcut)));

        RegisterTool(Translation, w => Translation.SettingsReadFailed
            ? ToolPage.SettingsRecovery(this, w, Translation, Settings.Reload) : new TranslationPage(this, w),
            new ToolAction("translation.capture-region", Translation.Key, "框选翻译", () => CaptureAsync(false),
                new(() => Translation.Settings.RegionHotkey, Translation.SetRegionShortcut), InSearch: true, AllowAutoEnable: true, Keywords: ["翻译", "截图翻译", "ocr"]),
            new ToolAction("translation.capture-full", Translation.Key, "全屏翻译", () => CaptureAsync(true),
                new(() => Translation.Settings.FullScreenHotkey, Translation.SetFullScreenShortcut), InSearch: true, AllowAutoEnable: true, Keywords: ["翻译", "整屏翻译"]));

        RegisterTool(Clipboard, w => new ClipboardPage(this, w),
            new ToolAction("clipboard.open", Clipboard.Key, "剪贴板历史", Sync(ShowClipboardPopup),
                new(() => Clipboard.Settings.Hotkey, Clipboard.SetShortcut), InSearch: true, AllowAutoEnable: true, Keywords: ["粘贴", "固定短语", "复制", "剪切板"]));

        RegisterTool(Brightness, w => Brightness.SettingsReadFailed
            ? ToolPage.SettingsRecovery(this, w, Brightness, Brightness.ReloadSettings) : new BrightnessPage(this, w),
            new ToolAction("brightness.increase", Brightness.Key, "提高屏幕亮度", () => AdjustBrightnessWithOsdAsync(true),
                new(() => Brightness.Settings.IncreaseShortcut, value => { Brightness.Settings.IncreaseShortcut = value; Brightness.SaveSettings(); }),
                InSearch: true, AllowAutoEnable: true, Keywords: ["调亮", "调亮屏幕", "提高亮度"]),
            new ToolAction("brightness.decrease", Brightness.Key, "降低屏幕亮度", () => AdjustBrightnessWithOsdAsync(false),
                new(() => Brightness.Settings.DecreaseShortcut, value => { Brightness.Settings.DecreaseShortcut = value; Brightness.SaveSettings(); }),
                InSearch: true, AllowAutoEnable: true, Keywords: ["调暗", "调暗屏幕", "降低亮度"]));

        RegisterTool(Touchpad, w => Touchpad.SettingsReadFailed
            ? ToolPage.SettingsRecovery(this, w, Touchpad, Touchpad.ReloadSettings) : new TouchpadPage(this, w));

        RegisterTool(QrScan, w => QrScan.SettingsReadFailed
            ? ToolPage.SettingsRecovery(this, w, QrScan, QrScan.ReloadSettings) : new QrScanPage(this, w),
            new ToolAction("qr.scan", QrScan.Key, "扫描二维码", ScanQrAsync,
                new(() => QrScan.Settings.Hotkey, QrScan.SetShortcut), InSearch: true, AllowAutoEnable: true, Keywords: ["扫码", "二维码", "qr", "qrcode", "扫一扫"]));

        Links.Register();

        // 3. Stateless System Management (no switch, scan on open, release on leave)
        RegisterTool(ContextMenu, w => new ContextMenuPage(this, w),
            new ToolAction("sys.context-menu", ContextMenu.Key, "右键菜单管理", Sync(() => OpenManageTab(0)), InSearch: true, Keywords: ["shell", "扩展", "右键"]),
            new ToolAction("sys.startup", ContextMenu.Key, "启动与后台管理", Sync(() => OpenManageTab(1)), InSearch: true, Keywords: ["自启", "开机启动", "计划任务"]),
            new ToolAction("sys.locksmith", ContextMenu.Key, "占用解锁与窗口定位", Sync(() => OpenManageTab(2)), InSearch: true, Keywords: ["无法删除", "文件占用", "弹窗", "进程"]));

        Actions.RegisterFileTarget(new FileTargetCommand(
            "sys.unlock-file",
            ContextMenu.Key,
            "检查谁占用了此路径",
            "\uE90F",
            () => true,
            (paths, _) =>
            {
                if (paths.Count > 0)
                {
                    PendingLocksmithPath = paths[0];
                    ShowMain(ContextMenu.Key);
                }
                return Task.CompletedTask;
            }));

        // Screen-capture popup auto-evasion via HostSignals
        Tools.Hub.OnBeforeScreenCapture(() =>
        {
            bool hidAny = false;
            if (_searchWindow is { IsVisible: true }) { _searchWindow.HideSearch(false); hidAny = true; }
            if (_clipboardWindow is { IsVisible: true }) { hidAny |= _clipboardWindow.HidePopup(false); }
            if (_main is { Visible: true }) { _main.Hide(); hidAny = true; }
            _brightnessOsd.Close();
            _qrScanner?.CloseResultOverlay();
            return hidAny;
        });

        Tools.Hub.SystemResumed += () =>
        {
            if (Brightness.IsEnabled) _ = RefreshBrightnessDelayedAsync(1500);
        };
        Tools.Hub.DisplayChanged += () =>
        {
            if (Brightness.IsEnabled) _ = Brightness.RefreshAsync();
        };

        Hotkeys.ActionRequested += id => _ = Actions.ExecuteAsync(id);
        Translation.Disabled += () =>
        {
            _ocrAutoCts?.Cancel();
            _capture?.CloseAll();
        };
        Search.Changed += () =>
        {
            if (!Search.IsEnabled && _searchWindow != null)
            {
                _searchWindow.Close();
                _searchWindow = null;
            }
        };
        Clipboard.Changed += () =>
        {
            if (!Clipboard.IsEnabled && _clipboardWindow != null)
            {
                _clipboardWindow.Close();
                _clipboardWindow = null;
            }
        };
        QrScan.StateChanged += () =>
        {
            if (!QrScan.IsEnabled) _qrScanner?.CloseAll();
        };

        Tools.Notification += (title, message) => NotifyUser(title, message, false);
    }

    private async Task AdjustBrightnessWithOsdAsync(bool increase)
    {
        await Brightness.AdjustByStepAsync(increase);
        if (Exiting) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (Exiting) return;
            var supported = Brightness.Monitors.Where(m => m.IsSupported).ToArray();
            if (supported.Length == 0) return;
            int avg = (int)Math.Round(supported.Average(m => m.TargetBrightness));
            SyncThemeState();
            _brightnessOsd.ShowLevel(avg);
        });
    }

    internal void NotifyUser(string title, string message, bool success, Action? onBalloonClick = null, bool forceSystemNotification = false)
    {
        if (Environment.CurrentManagedThreadId != _uiThreadId)
        {
            Dispatcher.BeginInvoke(() => NotifyUser(title, message, success, onBalloonClick, forceSystemNotification));
            return;
        }
        bool mainInForeground = false;
        if (_main is { Visible: true })
        {
            nint hwnd = _main.Handle;
            mainInForeground = hwnd != 0 && DesktopCapture.Foreground() == hwnd;
        }
        if (mainInForeground && !forceSystemNotification)
            _main!.ShowMessage(title, message, success);
        else
            _tray?.Notify(title, message, success ? TrayNotificationKind.Info : TrayNotificationKind.Error, onBalloonClick);
    }

    internal void RegisterPage(string key, Func<MainWindow, ToolPage> page) => _pages.Add(key, page);

    internal void RegisterTool(IToolService service, Func<MainWindow, ToolPage> page, params ToolAction[] actions)
    {
        Tools.Register(service);
        _pages.Add(service.Key, page);
        foreach (var action in actions) Actions.Add(action);
    }

    private async Task RefreshBrightnessDelayedAsync(int delayMs)
    {
        try
        {
            await Task.Delay(delayMs);
            if (!Exiting && Brightness.IsEnabled)
                await Brightness.RefreshAsync();
        }
        catch { }
    }

    internal static Func<Task> Sync(Action action) => () =>
    {
        action();
        return Task.CompletedTask;
    };

    public ToolPage CreatePage(string key, MainWindow window) => _pages[key](window);

    public void ShowMain(string? navigateKey = null)
    {
        if (Exiting) return;
        SyncThemeState();
        if (_main == null)
        {
            _main = new MainWindow(this, navigateKey ?? "Home");
            _main.Closed += () => _main = null;
        }
        else if (navigateKey != null)
        {
            _main.Navigate(navigateKey);
        }
        _main.Show();
    }

    public void OpenAiSettings() => ShowMain("AiServices");

    public void OpenManageTab(int tabIndex)
    {
        PendingManageTab = tabIndex;
        ShowMain(ContextMenu.Key);
    }

    public void ScheduleIdleTrim()
    {
        if (Exiting) return;
        var next = new System.Threading.Timer(_ =>
        {
            if (Exiting) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (Exiting || IsMainWindowVisible || _searchWindow is { IsVisible: true } || _clipboardWindow is { IsVisible: true })
                    return;
                NativeDraw.TrimWorkingSet();
            });
        }, null, 1500, Timeout.Infinite);
        Interlocked.Exchange(ref _idleTrimTimer, next)?.Dispose();
    }

    public void Start()
    {
        SyncThemeState();
        _capture = new CaptureController(this);
        _qrScanner = new QrScanController(this);
        _tray = new TrayService(
            showMain: () => Dispatcher.BeginInvoke(() => ShowMain()),
            buildMenu: BuildTrayMenu,
            onSystemResume: () => Dispatcher.BeginInvoke(() => Tools.Hub.RaiseSystemResumed()),
            onRestartManagerExit: () =>
            {
                if (Exiting) return;
                Tools.SaveSettings();
                Exit();
            },
            onDisplayChanged: () => Dispatcher.BeginInvoke(() => Tools.Hub.RaiseDisplayChanged()),
            customMenuPresenter: ShowNativeTrayMenu);

        Links.StartShellCommands();
        Tools.StartConfigured();
        Links.Hub.SyncShellMenu();
        RegisterSinEAppContract();

        // Only open MainWindow on interactive startup; --tray autostart or shell right-click commands stay windowless
        if (!Program.StartedInTray)
            ShowMain();
        else
            ScheduleIdleTrim();

        _ = Task.Run(() => UpdateChecker.CleanupOldInstallers());

        if (Tools.Settings.CheckUpdates && !AiServices.OfflineMode && DateTime.UtcNow - Tools.Settings.LastUpdateCheck > TimeSpan.FromDays(1))
            _ = CheckUpdatesAsync();

        ScheduleAutoOcrProvisionIfNeeded();

        int imageIndex = Array.IndexOf(Program.Arguments, "--translation-image");
        if (imageIndex >= 0 && imageIndex + 1 < Program.Arguments.Length)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STOOLS_DATA_DIR")))
                throw new ArgumentException("图片回归入口需要 --data-dir 指定独立测试目录。");
            Translation.UpdateSettings(s => { s.Modes = ["bing"]; s.VisionEnabled = false; s.ParaphraseEnabled = false; });
            if (Tools.SetEnabled("Translation", true))
                _capture.OpenImageForTest(Program.Arguments[imageIndex + 1]);
        }
    }

    internal IReadOnlyList<TrayMenuEntry> BuildTrayMenu()
    {
        var items = new List<TrayMenuEntry>();

        Links.AddTrayItems(items);

        int quickCount = 0;
        if (Tools.Get("Search").Enabled)
        {
            items.Add(new("搜索与启动", () => Dispatcher.BeginInvoke(() => _ = StartToolActionAsync("Search", "search.open")), Search.Settings.Hotkey));
            quickCount++;
        }
        if (Tools.Get("Translation").Enabled)
        {
            items.Add(new("框选翻译", () => Dispatcher.BeginInvoke(() => _ = StartToolActionAsync("Translation", "translation.capture-region")), Translation.Settings.RegionHotkey));
            quickCount++;
        }
        if (Tools.Get("ClipboardHistory").Enabled)
        {
            items.Add(new("剪贴板历史", () => Dispatcher.BeginInvoke(() => _ = StartToolActionAsync("ClipboardHistory", "clipboard.open")), Clipboard.Settings.Hotkey));
            quickCount++;
        }
        if (Tools.Get("QrScan").Enabled)
        {
            items.Add(new("扫描二维码", () => Dispatcher.BeginInvoke(() => _ = StartToolActionAsync("QrScan", "qr.scan")), QrScan.Settings.Hotkey));
            quickCount++;
        }
        if (quickCount > 0) items.Add(new(null));
        items.Add(new("打开 STools 设置", () => Dispatcher.BeginInvoke(() => ShowMain())));
        items.Add(new("本机管理", () => Dispatcher.BeginInvoke(() => ShowMain("ContextMenu"))));
        items.Add(new(null));
        items.Add(new("退出", () => Dispatcher.BeginInvoke(() =>
        {
            Tools.SaveSettings();
            Exit();
        })));
        return items;
    }

    internal void ShowNativeTrayMenu(int screenX, int screenY, IReadOnlyList<TrayMenuEntry> entries)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Exiting || entries.Count == 0) return;
            SyncThemeState();
            var dd = new List<DropdownItem>(entries.Count);
            foreach (var e in entries)
            {
                if (e.Label == null) dd.Add(new DropdownItem("", null, Separator: true));
                else dd.Add(new DropdownItem(e.Label, e.Execute, Enabled: e.Execute != null, Hint: e.Hint));
            }
            NativeDropdownMenu.Show(screenX, screenY, dd, minWidthLogical: 204, onClosed: ScheduleIdleTrim);
        });
    }

    public void SyncThemeState()
    {
        var theme = Tools.Settings.Theme;
        bool dark = theme == "Dark";
        if (theme == "System")
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            dark = key?.GetValue("AppsUseLightTheme") is int value && value == 0;
        }
        bool changed = NativeTheme.IsDark != dark;
        NativeTheme.IsDark = dark;
        if (changed) Tools.Hub.RaiseThemeChanged();
    }

    private static void RegisterSinEAppContract()
    {
        if (!AppPaths.UsesDefaultDataRoot) return;
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\SinE\Apps\STools");
            key?.SetValue("Exe", exe, Microsoft.Win32.RegistryValueKind.String);
            key?.SetValue("Version", UpdateChecker.CurrentVersionText, Microsoft.Win32.RegistryValueKind.String);
        }
        catch { }
    }

    private void ScheduleAutoOcrProvisionIfNeeded()
    {
        if (Exiting || !AppPaths.UsesDefaultDataRoot || !Translation.IsEnabled || AiServices.OfflineMode)
            return;
        if (string.Equals(Translation.Settings.OcrEngine, "windows", StringComparison.OrdinalIgnoreCase))
            return;
        if (PaddleOcrPackageManager.IsInstalled || PaddleOcrPackageManager.IsDownloading)
            return;

        var cts = AiServices.LinkOnlineRequest(default);
        Interlocked.Exchange(ref _ocrAutoCts, cts)?.Dispose();
        var token = cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, token).ConfigureAwait(false);
                if (Exiting || !Translation.IsEnabled || AiServices.OfflineMode || PaddleOcrPackageManager.IsInstalled ||
                    string.Equals(Translation.Settings.OcrEngine, "windows", StringComparison.OrdinalIgnoreCase))
                    return;
                bool ready = await PaddleOcrPackageManager.TryEnsureInstalledInBackgroundAsync(token).ConfigureAwait(false);
                if (ready)
                    Logger.For("Translation").Info("离线高精度 OCR 自动就绪（SinE 共享目录）。");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Logger.For("Translation").Warn("自动下载离线高精度 OCR 未完成：" + ex.Message);
            }
        }, token);
    }

    private async Task CheckUpdatesAsync()
    {
        try
        {
            if (AiServices.OfflineMode) return;
            var result = await UpdateChecker.CheckAsync();
            if (Exiting) return;
            Tools.Settings.LastUpdateCheck = DateTime.UtcNow;
            Tools.SaveSettings();
            if (result.HasUpdate)
                Tools.Notify("STools 更新", result.Message);
        }
        catch (Exception ex) { Logger.For("Update").Error("检查更新失败", ex); }
    }

    public async Task StartToolActionAsync(string key, string action)
    {
        if (!Tools.Get(key).Enabled)
        {
            ShowMain(key);
            return;
        }
        await Actions.ExecuteAsync(action);
    }

    private void ShowSearch()
    {
        _searchWindow ??= new SearchWindow(this);
        _searchWindow.ShowSearch();
    }

    private void ShowClipboardPopup()
    {
        _clipboardWindow ??= new ClipboardWindow(this);
        _clipboardWindow.TogglePopup();
    }

    private Task CaptureAsync(bool full) => _capture!.StartAsync(full);

    internal Task ScanQrAsync()
    {
        _qrScanner ??= new QrScanController(this);
        return _qrScanner.StartRegionScanAsync();
    }

    internal Task<QrDecodeResult?> ScanQrClipboardAsync()
    {
        _qrScanner ??= new QrScanController(this);
        return _qrScanner.ScanClipboardImageAsync();
    }

    internal void PresentQrResult(QrPayload payload, System.Drawing.Rectangle anchor)
    {
        _qrScanner ??= new QrScanController(this);
        _qrScanner.PresentResult(payload, anchor);
    }

    public void Exit()
    {
        if (Exiting) return;
        Exiting = true;
        _main?.Close();
        _main = null;
        Dispose();
        NativeDraw.DisposeCachedFonts();
        Dispatcher.InvokeShutdown();
    }

    private int _disposed;
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Interlocked.Exchange(ref _idleTrimTimer, null)?.Dispose();
        var ocrCts = Interlocked.Exchange(ref _ocrAutoCts, null);
        if (ocrCts != null) { try { ocrCts.Cancel(); } catch { } ocrCts.Dispose(); }
        _brightnessOsd.Dispose();
        Links.StopShellCommands();
        _capture?.Dispose();
        _qrScanner?.Dispose();
        _searchWindow?.Close();
        _searchWindow = null;
        _clipboardWindow?.Close();
        _clipboardWindow = null;
        Tools.Dispose();
        Links.Dispose();
        _tray?.Dispose();
        Hotkeys.Dispose();
    }
}
