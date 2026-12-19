using STools.Contracts;
using STools.Desktop.NativeUi;
using SinE.Typography;

namespace STools.Desktop.Ui;

/// <summary>
/// First-principles Tools workbench: responsive multi-column precision card grid for daily utilities.
/// Clicking a card drills down into its settings; the top-right sharp toggle enables/disables directly.
/// </summary>
internal sealed class HomePage : ToolPage
{
    private readonly UiText _runningSummary = new("", 13f, muted: true) { Role = SineTextRole.Caption, Wrap = false };
    private readonly List<(ToolState State, UiModuleCard Card, UiToggle Toggle)> _cards = [];
    private readonly UiBanner _generalErrorBanner = new() { Visible = false, IsError = true, MarginBottom = 12f };
    private readonly UiBanner _linkAlertBanner = new() { Visible = false, MarginTop = 16f };
    private readonly UiText _linkAlertText = new("", 13f) { Role = SineTextRole.Caption };
    private bool _sync;

    public HomePage(AppHost host, MainWindow window)
        : base(host, window, "工具", helpTip: null)
    {
        Header.RightControl = _runningSummary;

        var retryGeneral = new UiButton("重试读取", () =>
        {
            if (Host.Tools.TryReloadGeneralSettings())
            {
                Window.ShowMessage("通用设置", "已重新读取 General.json。", true);
                Window.RebindAfterSettingsRecovery();
            }
            else
            {
                Window.ShowMessage("通用设置", "仍无法读取 General.json，请检查文件权限或选择备份并重置。");
            }
        });
        var resetGeneral = Command("备份并重置", async () =>
        {
            if (!await Window.Confirm("备份并重置通用设置", "将先备份原 General.json（.bak），再恢复默认通用设置并重新启用工具。是否继续？", isDanger: true)) return;
            if (Host.Tools.BackupAndResetGeneralSettings())
            {
                Window.ShowMessage("通用设置", "已备份原文件并恢复默认设置。", true);
                Window.RebindAfterSettingsRecovery();
            }
            else
            {
                Window.ShowMessage("通用设置", "无法写入 General.json，请检查设置目录权限。");
            }
        }, style: ButtonStyle.Primary);
        _generalErrorBanner.Body.Add(new UiRow(
            "通用设置 General.json 读取失败",
            "已暂停自动启用工具和保存偏好，原文件未被覆盖。",
            new UiInline(retryGeneral, resetGeneral),
            showSubtext: true,
            minHeight: 44f) { ShowDivider = false });
        Root.Add(_generalErrorBanner);

        var grid = new UiCardGrid { Columns = 0, MinCardWidth = 220f, Gap = 12f, MarginTop = 4f };
        foreach (var state in host.Tools.Tools.Where(x => x.Service.Category == ToolCategory.Daily))
            grid.Add(BuildModuleCard(state, window));
        Root.Add(grid);

        // Only surface an inline alert strip if an interconnect pairing/capability request needs attention
        _linkAlertBanner.Body.Add(new UiRow("设备互联有待处理请求", "", new UiButton("前往互联", () => window.Navigate("Devices"), style: ButtonStyle.Primary), showSubtext: false, minHeight: 36f)
        {
            ShowDivider = false
        });
        _linkAlertBanner.Body.Add(_linkAlertText);
        Root.Add(_linkAlertBanner);

        Action onOcrStateChanged = () => Host.Dispatcher.BeginInvoke(Refresh);
        STools.Features.Translation.PaddleOcrPackageManager.StateChanged += onOcrStateChanged;
        Cleanup.Add(() => STools.Features.Translation.PaddleOcrPackageManager.StateChanged -= onOcrStateChanged);

        Refresh();
    }

    private static string ShortCapability(ToolState state) => state.Service.Key switch
    {
        "Search" => "应用文件秒搜、算式与随手搜",
        "Translation" => "框选或全屏原位贴图翻译",
        "ClipboardHistory" => "文本图片文件历史与固定短语",
        "Brightness" => "统一或分别调节显示器亮度",
        "ThreeFingerDrag" => "精确触控板多指拖动与选区",
        "QrScan" => "框选屏幕识别网址、Wi-Fi 与文本",
        _ => state.Service.Description
    };

    private UiModuleCard BuildModuleCard(ToolState state, MainWindow window)
    {
        var tool = state.Service;
        var toggle = new UiToggle(state.Enabled, on =>
        {
            if (_sync) return;
            Save(() => Host.Tools.SetEnabled(tool.Key, on));
            Refresh();
        });
        var card = new UiModuleCard(tool.DisplayName, ShortCapability(state), () => window.Navigate(tool.Key), toggle);
        _cards.Add((state, card, toggle));
        return card;
    }

    public override void Refresh()
    {
        _sync = true;

        int enabledCount = _cards.Count(x => x.State.Enabled);
        _runningSummary.Text = $"{enabledCount} / {_cards.Count} 运行中";

        foreach (var (state, card, toggle) in _cards)
        {
            toggle.IsOn = state.Enabled;
            var shortcuts = Host.Actions.Commands
                .Where(c => c.ToolKey == state.Service.Key && c.Shortcut != null)
                .Select(c => c.Shortcut!.Read())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Take(2)
                .ToArray();
            card.ShortcutCue = FormatCompactShortcuts(shortcuts);

            if (state.Error != null)
            {
                card.StatusText = "需要处理";
                card.StatusToneValue = StatusTone.Danger;
            }
            else if (state.Enabled)
            {
                string live = LiveToolReadout(state.Service.Key);
                card.StatusText = string.IsNullOrEmpty(live) ? "运行中" : live;
                card.StatusToneValue = StatusTone.Success;
            }
            else
            {
                card.StatusText = "已停用";
                card.StatusToneValue = StatusTone.Neutral;
            }
        }

        _generalErrorBanner.Visible = Host.Tools.GeneralReadFailed;

        bool hasLinkAlert = Host.Links.HasAlert("Devices")
            || Host.Tools.Tools.Any(t => t.Service.Category == ToolCategory.Interconnect && Host.Links.HasAlert(t.Service.Key));
        _linkAlertBanner.Visible = hasLinkAlert;
        if (hasLinkAlert)
        {
            _linkAlertText.Text = Host.Interconnect.LatestPairPrompt is { Incoming: true } p
                ? $"「{p.PeerName}」请求连接（配对码 {p.VerificationCode}）"
                : "有新的跨端权限或文件接收请求等待确认。";
        }

        _sync = false;
        base.Refresh();
    }

    private string LiveToolReadout(string key) => key switch
    {
        "Search" => Host.Search.ItemCount > 0 ? $"{Host.Search.ItemCount:N0} 项索引" : "运行中",
        "ClipboardHistory" => $"{Host.Clipboard.GetStats().TotalCount} 条记录",
        "Translation" => STools.Features.Translation.PaddleOcrPackageManager.IsInstalled ? "高精度 OCR" : "系统 OCR",
        "Brightness" => Host.Brightness.Monitors.Count(m => m.IsSupported) is > 0 and var n ? $"{n} 块显示器" : "运行中",
        "ThreeFingerDrag" => Host.Touchpad.Settings.Fingers == 4 ? "四指拖动" : "三指拖动",
        _ => "运行中"
    };
}
