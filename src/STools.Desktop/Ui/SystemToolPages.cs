using System.Diagnostics;
using System.Drawing;
using STools.Desktop.NativeUi;
using STools.Features.Brightness;
using STools.Platform.Windows;

namespace STools.Desktop.Ui;

internal sealed class BrightnessPage : ToolPage
{
    private readonly UiStack _monitors = new();
    private readonly UiSection _monitorsHeader;
    private readonly Dictionary<BrightnessMonitor, (UiSlider Slider, UiText Label)> _sliders = new();
    private UiSlider? _allSlider;
    private UiText? _allLabel;
    private bool _syncBrightness;

    public BrightnessPage(AppHost h, MainWindow w)
        : base(h, w, "屏幕亮度", "统一或分别调节内屏与外接显示器亮度。", "Brightness",
            backLabel: "工具", onBack: () => w.Navigate("Home"))
    {
        AddShortcutLink();
        var settings = h.Brightness.Settings;

        // First-principles priority: live monitor sliders right at the top
        _monitorsHeader = new UiSection("显示器", Command("刷新", h.Brightness.RefreshAsync, "\uE72C"));
        Root.Add(_monitorsHeader);
        Root.Add(_monitors);

        Root.Add(new UiSection("调节选项"));
        Row("单次调节步长（%）", "快捷键每次增减的亮度幅度。",
            BoundNumber(() => settings.StepPercent, 1, 50, 1, v => { settings.StepPercent = v; h.Brightness.SaveSettings(); }));

        Action refreshMonitors = () => Host.Dispatcher.BeginInvoke(Render);
        Action updateVals = () => Host.Dispatcher.BeginInvoke(UpdateValues);
        h.Brightness.MonitorsChanged += refreshMonitors;
        h.Brightness.TargetsChanged += updateVals;
        Cleanup.Add(() => { h.Brightness.MonitorsChanged -= refreshMonitors; h.Brightness.TargetsChanged -= updateVals; });
        Render();
        Refresh();
    }

    public override void Activate()
    {
        base.Activate();
        if (Host.Brightness.IsEnabled && !Host.Brightness.IsRefreshing)
            _ = Host.Brightness.RefreshWmiValuesAsync();
    }

    private void Render()
    {
        _monitors.Clear();
        _sliders.Clear();
        _allSlider = null;
        _allLabel = null;
        var service = Host.Brightness;
        _monitors.Visible = _monitorsHeader.Visible = service.IsEnabled;
        if (!service.IsEnabled) { Window.Repaint(); return; }
        if (service.IsRefreshing) { _monitors.Add(new UiEmptyRow("正在读取显示器…")); Window.Repaint(); return; }

        var supported = service.Monitors.Where(x => x.IsSupported).ToArray();
        if (supported.Length == 0)
            _monitors.Add(new UiEmptyRow("未检测到支持软件调节的显示器（外接显示器需在显示器菜单中开启 DDC/CI）。"));

        if (supported.Length > 1)
        {
            double avg = supported.Average(x => x.TargetBrightness);
            var allLabel = new UiText($"{(int)Math.Round(avg)}%", 13f, muted: true) { FixedWidth = 40f, Wrap = false, Mono = true };
            var all = new UiSlider(avg, 0, 100, v =>
            {
                if (_syncBrightness) return;
                allLabel.Text = $"{(int)v}%";
                service.SetAll((int)v);
                UpdateValues();
            });
            _allSlider = all;
            _allLabel = allLabel;
            _monitors.Add(new UiRow("全部显示器", "同时调节所有受支持显示器的亮度。", new UiInline(all, allLabel)));
        }

        foreach (var monitor in service.Monitors)
        {
            if (!monitor.IsSupported)
            {
                _monitors.Add(new UiRow(monitor.Name, monitor.MethodText, new UiText("不支持", 13f, muted: true) { Wrap = false }));
                continue;
            }
            var m = monitor;
            var label = new UiText($"{m.TargetBrightness}%", 13f, muted: true) { FixedWidth = 40f, Wrap = false, Mono = true };
            var slider = new UiSlider(m.TargetBrightness, 0, 100, v =>
            {
                if (_syncBrightness) return;
                label.Text = $"{(int)v}%";
                m.RequestBrightness((int)v);
                UpdateValues();
            });
            _sliders[m] = (slider, label);
            _monitors.Add(new UiRow(m.Name, m.MethodText, new UiInline(slider, label)));
        }
        Window.Repaint();
    }

    private void UpdateValues()
    {
        _syncBrightness = true;
        try
        {
            foreach (var (m, c) in _sliders)
            {
                c.Slider.Value = m.TargetBrightness;
                c.Label.Text = $"{m.TargetBrightness}%";
            }
            if (_allSlider != null)
            {
                double avg = Host.Brightness.Monitors.Where(x => x.IsSupported).Select(x => x.TargetBrightness).DefaultIfEmpty(50).Average();
                _allSlider.Value = avg;
                if (_allLabel != null) _allLabel.Text = $"{(int)Math.Round(avg)}%";
            }
        }
        finally { _syncBrightness = false; }
        Window.Repaint();
    }
}

internal sealed class TouchpadPage : ToolPage
{
    private readonly UiText _device = new("检测中…", 13f, muted: true) { Wrap = false };
    private readonly UiText _tuningSummary = new("", 13f, muted: true) { Wrap = false };

    public TouchpadPage(AppHost h, MainWindow w)
        : base(h, w, "三指拖动", "在精确式触控板上使用多指滑动移动窗口与选择文本。", "ThreeFingerDrag",
            backLabel: "工具", onBack: () => w.Navigate("Home"))
    {
        var s = h.Touchpad.Settings;
        Row("触控板状态", "", _device, showSubtext: false);
        UiSegmented? fingers = null;
        fingers = new UiSegmented(["三指", "四指"], s.Fingers == 4 ? 1 : 0, i =>
        {
            Save(() => { s.Fingers = i == 0 ? 3 : 4; h.Touchpad.SaveSettings(); });
            fingers!.SelectedIndex = s.Fingers == 4 ? 1 : 0;
        }) { FixedWidth = 128f };
        Row("拖动手势", "触发窗口拖动与文本选区的手指数量。", fingers);
        var tuningBtn = Command("调节…", EditSensitivityAsync);
        tuningBtn.FixedWidth = 84f;
        Row("手势灵敏度", "启动距离、移动倍率与抬指续接时间。", new UiInline(_tuningSummary, tuningBtn));
        Row("系统手势冲突", "若误触发窗口切换，可在系统设置中将对应手势设为「无操作」。",
            new UiButton("系统设置", () => Save(() => Process.Start(new ProcessStartInfo("ms-settings:devices-touchpad") { UseShellExecute = true }))) { FixedWidth = 84f });

        Root.Add(new UiSection("手势测试"));
        Root.Add(new UiTextBox("可在此区域使用多指滑动选择文字，测试触发灵敏度与抬指续接效果。", multiLine: true, height: 64f));

        UpdateTuningSummary();
        Refresh();
    }

    public override void Activate()
    {
        base.Activate();
        _ = DetectAsync();
    }

    private void UpdateTuningSummary()
    {
        var s = Host.Touchpad.Settings;
        _tuningSummary.Text = $"{s.PixelsPerMm:0.#} px/mm · 宽限 {s.LiftGraceMs} ms";
        Window.Repaint();
    }

    private async Task EditSensitivityAsync()
    {
        var s = Host.Touchpad.Settings;
        double startMm = s.StartThresholdMm, pxMm = s.PixelsPerMm;
        int grace = s.LiftGraceMs;

        var body = new UiStack();
        body.Add(new UiRow("启动距离（毫米）", "移动超过此距离后进入拖动。", new UiNumber(startMm, 0.2, 5, 0.1, v => startMm = v)));
        body.Add(new UiRow("移动倍率（px/mm）", "每毫米手指滑动对应的光标像素。", new UiNumber(pxMm, 2, 40, 1, v => pxMm = v)));
        body.Add(new UiRow("抬指宽限（毫秒）", "短暂抬指后可续接拖动，0 表示立即释放。", new UiNumber(grace, 0, 1500, 50, v => grace = (int)v)));

        if (await NativeModalDialog.ShowAsync(Window.Handle, "手势灵敏度", body, "保存", "取消"))
        {
            Save(() =>
            {
                s.StartThresholdMm = startMm;
                s.PixelsPerMm = pxMm;
                s.LiftGraceMs = grace;
                Host.Touchpad.SaveSettings();
                UpdateTuningSummary();
            });
        }
    }

    private async Task DetectAsync()
    {
        var token = LifetimeToken;
        try
        {
            int count = await Task.Run(STools.Features.Touchpad.TouchpadNative.CountPrecisionTouchpads);
            if (!token.IsCancellationRequested)
                Host.Dispatcher.BeginInvoke(() => { _device.Text = count > 0 ? "已连接精确式触控板" : "未检测到精确式触控板"; Window.Repaint(); });
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                Host.Dispatcher.BeginInvoke(() => { _device.Text = ex.Message; Window.Repaint(); });
        }
    }
}

internal sealed class QrScanPage : ToolPage
{
    public QrScanPage(AppHost h, MainWindow w)
        : base(h, w, "二维码识别", "框选屏幕中的二维码并解析网址、Wi-Fi 与文本内容。", "QrScan",
            backLabel: "工具", onBack: () => w.Navigate("Home"))
    {
        AddShortcutLink();

        Root.Add(new UiSection("立即识别"));
        Root.Add(new UiRow(
            "框选屏幕二维码",
            "拖选屏幕任意区域解析二维码；结果先预览再由你确认打开或复制。",
            Command("开始框选", async () =>
            {
                if (!h.QrScan.IsEnabled && !h.Tools.SetEnabled("QrScan", true))
                    throw new InvalidOperationException("无法启用二维码识别模块。");
                await h.ScanQrAsync();
            }, style: ButtonStyle.Primary)));

        Root.Add(new UiRow(
            "识别剪贴板中的图片",
            "直接解析当前剪贴板里的截图或复制图片，无需重新框选。",
            Command("识别图片", async () =>
            {
                var decoded = await h.ScanQrClipboardAsync();
                if (decoded == null)
                {
                    w.ShowMessage("二维码识别", "当前剪贴板中没有图片，或未检测到可识别的二维码。");
                    return;
                }
                var anchor = Win32.GetWindowRect(w.Handle, out var rect)
                    ? new Rectangle(rect.Left + (rect.Right - rect.Left) / 2 - 190, rect.Top + 120, 380, 1)
                    : DesktopCapture.ActiveWorkArea;
                h.PresentQrResult(decoded.Payload, anchor);
            })));

        Root.Add(new UiSection("安全说明"));
        Root.Add(new UiRow(
            "确认后再打开",
            "扫出结果不会静默跳转：仅 http / https 网址支持按 Enter 打开，Wi-Fi 会自动拆分网络名与密码，其余内容仅安全展示供复制。",
            new UiText("本地纯原生解码", 13f, muted: true) { Wrap = false }));

        Refresh();
    }
}
