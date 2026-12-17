using System.Diagnostics;
using STools.Ai;
using STools.Desktop.NativeUi;
using STools.Features.Translation;

namespace STools.Desktop.Ui;

internal sealed class TranslationPage : ToolPage
{
    private List<string> _order = Modes.RawConfigured().Concat(Modes.All).Distinct().ToList();
    private HashSet<string> _active = Modes.RawConfigured().ToHashSet();
    private readonly UiText _modesSummary = new("", 13f, muted: true) { Wrap = false };
    private readonly UiText _promptSummary = new("", 13f, muted: true) { Wrap = false };
    private readonly UiText _ocrStatus = new("", 13f, muted: true) { Wrap = false };
    private readonly UiText _ocrPackageSummary = new("", 13f, muted: true) { Wrap = false };
    private readonly UiButton _downloadOcrBtn;
    private readonly UiButton _importOcrBtn;
    private readonly UiButton _openOcrDirBtn;
    private int _ocrCheck;
    private long _lastInstalledBytes;

    public TranslationPage(AppHost host, MainWindow window)
        : base(host, window, "屏幕翻译", "框选或全屏原位贴图翻译；空格切换模式，按住 Tab 对比原图。", "Translation",
            backLabel: "工具", onBack: () => window.Navigate("Home"))
    {
        AddShortcutLink();

        Root.Add(new UiSection("翻译模式"));
        var editModesBtn = Command("调整…", EditModesAsync);
        editModesBtn.FixedWidth = 84f;
        Row("模式与顺序", "贴图显示时按空格键依次切换。", new UiInline(_modesSummary, editModesBtn));
        Root.Add(AiServiceRow("文字翻译模型", "用于文字翻译与意译。", AiUse.Text));
        Root.Add(AiServiceRow("截图翻译模型", "将框选画面直接发送至视觉模型。", AiUse.Image));
        Row("允许发送截图", "启用视觉截图翻译模式。",
            SettingsToggle(s => s.VisionEnabled, (s, on) => s.VisionEnabled = on));
        Row("允许意译", "结合上下文输出更自然的中文译文。",
            SettingsToggle(s => s.ParaphraseEnabled, (s, on) => s.ParaphraseEnabled = on));
        var editPromptBtn = Command("编辑…", EditPromptAsync);
        editPromptBtn.FixedWidth = 84f;
        Row("翻译要求", "附加提示词、前台应用上下文与灵活度。", new UiInline(_promptSummary, editPromptBtn));

        Root.Add(new UiSection("文字识别"));
        var ids = new[] { "auto", "windows", "paddle" };
        int CurrentEngineIndex() => Math.Max(0, Array.IndexOf(ids, Host.Translation.Settings.OcrEngine));
        UiSegmented? engineSeg = null;
        engineSeg = new UiSegmented(["自动", "系统", "高精度"], CurrentEngineIndex(), i =>
        {
            Save(() => { Host.Translation.UpdateSettings(s => s.OcrEngine = ids[i]); _ = RefreshOcrStatusAsync(); });
            engineSeg!.SelectedIndex = CurrentEngineIndex();
        }) { FixedWidth = 208f };
        Row("识别引擎", "自动：全屏优先系统识别，框选优先高精度识别。", new UiInline(_ocrStatus, engineSeg));

        _downloadOcrBtn = Command("下载安装", DownloadOcrPackageAsync);
        _downloadOcrBtn.FixedWidth = 96f;
        _importOcrBtn = Command("导入离线包…", ImportOcrPackageAsync);
        _importOcrBtn.FixedWidth = 104f;
        _openOcrDirBtn = Command("打开目录", () =>
        {
            var dir = PaddleOcr.ActiveDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            return Task.CompletedTask;
        });
        _openOcrDirBtn.FixedWidth = 84f;

        Row("离线高精度识别",
            "下载离线识别包（约 33 MB），提升复杂背景与小字识别率，同系列应用可共享。",
            new UiInline(_ocrPackageSummary, _downloadOcrBtn, _importOcrBtn, _openOcrDirBtn));

        ApplyOcrState();
        RefreshSummaries();

        Action<OcrDownloadProgress> onOcrProgress = p =>
        {
            if (LifetimeToken.IsCancellationRequested) return;
            Host.Dispatcher.BeginInvoke(() =>
            {
                if (LifetimeToken.IsCancellationRequested || !PaddleOcrPackageManager.IsDownloading) return;
                _ocrPackageSummary.Text = p.StatusText;
                Window.Repaint();
            });
        };
        Action onOcrState = () =>
        {
            if (LifetimeToken.IsCancellationRequested) return;
            Host.Dispatcher.BeginInvoke(() =>
            {
                if (LifetimeToken.IsCancellationRequested) return;
                _ = RefreshOcrStatusAsync();
            });
        };
        PaddleOcrPackageManager.ProgressChanged += onOcrProgress;
        PaddleOcrPackageManager.StateChanged += onOcrState;
        Cleanup.Add(() =>
        {
            PaddleOcrPackageManager.ProgressChanged -= onOcrProgress;
            PaddleOcrPackageManager.StateChanged -= onOcrState;
        });

        Refresh();
    }

    private void ApplyOcrState(bool? verified = null, long bytes = 0)
    {
        bool busy = PaddleOcrPackageManager.IsDownloading;
        bool present = PaddleOcrPackageManager.IsInstalled;
        bool models = PaddleOcrPackageManager.HasModels;
        bool repair = present && verified == false;
        if (verified == true && bytes > 0) _lastInstalledBytes = bytes;
        else if (!present) _lastInstalledBytes = 0;

        long displayBytes = bytes > 0 ? bytes : _lastInstalledBytes;
        string busyText = string.IsNullOrWhiteSpace(PaddleOcrPackageManager.CurrentStatusText)
            ? "正在下载离线识别包…"
            : PaddleOcrPackageManager.CurrentStatusText;

        _ocrStatus.Text = busy ? "正在准备"
            : repair ? "需要修复"
            : present ? "高精度就绪" : "仅系统 OCR";
        _ocrPackageSummary.Text = busy ? busyText
            : repair ? "校验失败，可重新安装"
            : !present ? (models ? "缺少运行组件" : "未安装")
            : displayBytes > 0 ? $"已安装 ({Math.Max(0.1, displayBytes / 1048576.0):0.0} MB)" : "已安装";
        _downloadOcrBtn.Visible = _importOcrBtn.Visible = !present || repair;
        _downloadOcrBtn.Enabled = _importOcrBtn.Enabled = !busy;
        _openOcrDirBtn.Visible = present || models;
    }

    public override void Activate()
    {
        RefreshSummaries();
        _ = RefreshOcrStatusAsync();
        base.Activate();
    }

    private UiToggle SettingsToggle(Func<TranslationSettings, bool> read, Action<TranslationSettings, bool> mutate)
    {
        UiToggle? toggle = null;
        toggle = new UiToggle(read(Host.Translation.Settings), on =>
        {
            Save(() => Host.Translation.UpdateSettings(s => mutate(s, on)));
            toggle!.IsOn = read(Host.Translation.Settings);
            RefreshSummaries();
        });
        return toggle;
    }

    private void RefreshSummaries()
    {
        var activeNames = _order
            .Where(id => _active.Contains(id) && Modes.Unlocked(id, Modes.ScreenshotEnabled, Modes.ParaphraseEnabled))
            .Select(Modes.Label)
            .ToArray();
        _modesSummary.Text = Host.AiServices.OfflineMode ? "联网翻译已暂停"
            : activeNames.Length > 0 ? string.Join(" → ", activeNames) : "未启用";
        _promptSummary.Text = !string.IsNullOrWhiteSpace(Host.Translation.Settings.ExtraPrompt) ? "已自定义" : "默认";
        Window.Repaint();
    }

    private async Task RefreshOcrStatusAsync()
    {
        int check = ++_ocrCheck;
        ApplyOcrState();
        Window.Repaint();
        if (PaddleOcrPackageManager.IsDownloading) return;

        // Presence is sufficient for fast startup, but only verified files can run.
        // Keep repair actions available when the worker would reject an installed package.
        var (description, valid, bytes) = await Task.Run(() => (
            Ocr.Describe(),
            PaddleOcrPackageManager.VerifyDirectoryHashes(PaddleOcr.ActiveDirectory),
            PaddleOcrPackageManager.GetInstalledBytes()));
        if (LifetimeToken.IsCancellationRequested || check != _ocrCheck) return;
        ApplyOcrState(valid, bytes);
        _ocrStatus.Tooltip = !valid && PaddleOcrPackageManager.IsInstalled
            ? "离线包校验失败，请重新下载或导入离线包。" : description;
        Window.Repaint();
    }

    private async Task DownloadOcrPackageAsync()
    {
        await PaddleOcrPackageManager.DownloadAndInstallAsync(cancellationToken: LifetimeToken);
        Window.ShowMessage("离线高精度识别", "下载校验完成。", true);
    }

    private async Task ImportOcrPackageAsync()
    {
        string? zipPath = NativeFileDialogs.PickSingleFile(Window.Handle, "选择 STools 离线 OCR 压缩包", ".zip");
        if (string.IsNullOrWhiteSpace(zipPath)) return;
        await PaddleOcrPackageManager.InstallFromZipAsync(zipPath, cancellationToken: LifetimeToken);
        Window.ShowMessage("离线高精度识别", "离线包校验通过。", true);
    }

    private void SaveModes(List<string> order, HashSet<string> active)
    {
        Host.Translation.UpdateSettings(s => s.Modes = order.Where(active.Contains).ToList());
        _order = order;
        _active = active;
        RefreshSummaries();
    }

    private async Task EditModesAsync()
    {
        var body = new UiStack { Spacing = 2f };
        NativeModalDialog? dlgRef = null;

        void Render()
        {
            body.Clear();
            foreach (var id in _order)
            {
                var cur = id;
                bool unlocked = Modes.Unlocked(cur, Modes.ScreenshotEnabled, Modes.ParaphraseEnabled);
                var toggle = new UiToggle(_active.Contains(cur), on =>
                {
                    var active = new HashSet<string>(_active);
                    if (on) active.Add(cur);
                    else if (active.Count(m => Modes.Unlocked(m, Modes.ScreenshotEnabled, Modes.ParaphraseEnabled)) > 1)
                    {
                        active.Remove(cur);
                    }
                    if (!active.SetEquals(_active)) Save(() => SaveModes(_order, active));
                    Render();
                }) { Enabled = unlocked };

                var up = new UiButton("", () => Move(cur, -1, Render), "\uE70E", ButtonStyle.Icon) { Enabled = _order.IndexOf(cur) > 0, Tooltip = "上移" };
                var down = new UiButton("", () => Move(cur, 1, Render), "\uE70D", ButtonStyle.Icon) { Enabled = _order.IndexOf(cur) < _order.Count - 1, Tooltip = "下移" };
                body.Add(new UiRow(Modes.Label(cur), Modes.Description(cur), new UiInline(up, down, toggle), showSubtext: true) { Dimmed = !unlocked });
            }
            dlgRef?.RequestRepaint();
        }
        Render();

        await NativeModalDialog.ShowAsync(Window.Handle, "模式与切换顺序", body, primaryText: null, closeText: "完成", onCreated: d => dlgRef = d);
        RefreshSummaries();
    }

    private void Move(string id, int delta, Action rerender)
    {
        int pos = _order.IndexOf(id), next = pos + delta;
        if (next < 0 || next >= _order.Count) return;
        var order = new List<string>(_order);
        order.RemoveAt(pos);
        order.Insert(next, id);
        Save(() => SaveModes(order, _active));
        rerender();
    }

    private async Task EditPromptAsync()
    {
        var cfg = Host.Translation.Settings;
        var body = new UiStack { Spacing = 8f };
        var prompt = new UiTextBox(cfg.ExtraPrompt, "例如：保留专有名词，使用简洁技术用语", multiLine: true, height: 110f);
        bool sendApp = cfg.SendAppName;
        double temp = cfg.Temperature;

        body.Add(new UiText("附加提示词", 13f, muted: true));
        body.Add(prompt);
        body.Add(new UiRow("附带当前应用名称", "将当前前台应用名称提供给模型，辅助判断专业术语语境。", new UiToggle(sendApp, v => sendApp = v)));
        body.Add(new UiRow("译文灵活度", "数值越低，译文越固定严谨；数值越高，措辞变化越多。", new UiNumber(temp, 0, 1.5, 0.1, v => temp = v)));

        if (await NativeModalDialog.ShowAsync(Window.Handle, "翻译要求", body, "保存", "取消"))
        {
            Save(() =>
            {
                Host.Translation.UpdateSettings(s =>
                {
                    s.ExtraPrompt = prompt.Text;
                    s.SendAppName = sendApp;
                    s.Temperature = Math.Round(temp, 1);
                });
                RefreshSummaries();
                Window.ShowMessage("翻译要求", "已保存。", true);
            });
        }
    }
}
