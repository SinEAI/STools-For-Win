using System.ComponentModel;
using STools.Ai;
using STools.Desktop.NativeUi;
using STools.Features.Search;

namespace STools.Desktop.Ui;

internal sealed class SearchPage : ToolPage
{
    private static readonly string[] TranslateProviderIds = ["bing", "ai", "off"];
    private static readonly string[] TranslateProviderLabels = ["Bing", "AI", "关闭"];

    private readonly UiText _indexStatus = new("", 13f, muted: true) { Wrap = false };
    private readonly UiButton _refreshBtn;
    private readonly UiToggle _calcToggle;
    private readonly UiSegmented _translateSelect;
    private readonly UiToggle _fastToggle;
    private readonly UiToggle _detailsToggle;
    private readonly UiToggle _historyToggle;
    private readonly UiToggle _sysItemsToggle;
    private readonly UiText _fastIndexHint = new("", 12.5f, muted: true) { Wrap = false, Visible = false };
    private readonly UiText _excludedSummary = new("", 13f, muted: true) { Wrap = false };
    private readonly UiText _hiddenSummary = new("", 13f, muted: true) { Wrap = false };
    private IndexAuthState _lastAuthState = IndexAuthState.NotAuthorized;
    private bool _sync;
    private bool _togglingFast;

    public SearchPage(AppHost host, MainWindow window)
        : base(host, window, "搜索与启动", "查找应用、文件与系统设置，支持算式计算、输入翻译与随手搜。", "Search",
            backLabel: "工具", onBack: () => window.Navigate("Home"))
    {
        var service = host.Search;
        var settings = service.Settings;

        AddShortcutLink();

        Root.Add(new UiSection("内联工具"));
        _calcToggle = new UiToggle(settings.EnableInlineCalculator, on =>
        {
            if (_sync) return;
            Save(() => { settings.EnableInlineCalculator = on; service.SaveSettings(); });
        });
        Row("即时计算", "输入算式实时求值，Enter 复制，Tab 继续计算。", _calcToggle,
            cue: "Enter 复制", detail: "1920 * 1.25  →  2400");

        int trIdx = Math.Max(0, Array.IndexOf(TranslateProviderIds, settings.InlineTranslateProvider));
        _translateSelect = new UiSegmented(TranslateProviderLabels, trIdx, idx =>
        {
            if (_sync || idx < 0 || idx >= TranslateProviderIds.Length) return;
            Save(() => { settings.InlineTranslateProvider = TranslateProviderIds[idx]; service.SaveSettings(); });
        }) { FixedWidth = 208f };
        Row("输入翻译", "末尾输入「fy」自动译文，按 Enter 复制。", _translateSelect,
            cue: "末尾 fy");

        Root.Add(new UiSection("随手搜", ai: true));
        var aiRow = AiServiceRow("联网模型", "末尾输入「ai」或按 Alt+Enter 联网提问。", AiUse.Search);
        aiRow.Cue = "Alt+Enter";
        Root.Add(aiRow);
        _historyToggle = new UiToggle(settings.SaveAiHistory, v =>
        {
            if (!_sync) Save(() => { settings.SaveAiHistory = v; service.SaveSettings(); });
        });
        Row("保存问答历史", "在搜索框按 Ctrl+H 查看历史问答。", _historyToggle, cue: "Ctrl+H");
        var clearHistoryBtn = Command("清空", async () =>
        {
            if (await Window.Confirm("清空问答历史", "确定要清空本机保存的问答记录吗？", isDanger: true))
            {
                await Task.Run(Host.SearchHistory.Clear);
                Window.ShowMessage("随手搜", "问答记录已清空。", true);
            }
        });
        clearHistoryBtn.FixedWidth = 84f;
        Row("本机问答历史", "", clearHistoryBtn, showSubtext: false);

        Root.Add(new UiSection("本地索引"));
        _refreshBtn = Command("刷新", service.RefreshAsync, "\uE72C");
        _refreshBtn.FixedWidth = 84f;
        Row("文件索引", "已建立索引的本地项目数。", new UiInline(_indexStatus, _refreshBtn));

        _fastToggle = new UiToggle(false, OnFastIndexToggledAsync);
        Row("全盘快速索引", "授权后可毫秒级搜遍全盘文件（仅只读索引，首次可能为磁盘开启系统日志）。", new UiInline(_fastIndexHint, _fastToggle));

        _detailsToggle = new UiToggle(settings.DetailsVisible, on => { if (!_sync) Save(() => { settings.DetailsVisible = on; service.SaveSettings(); }); });
        Row("显示路径详情", "结果列表底部显示完整路径。", _detailsToggle, cue: "Ctrl+D");

        _sysItemsToggle = new UiToggle(settings.IncludeSystemItems, on =>
        {
            if (_sync) return;
            Save(() => { settings.IncludeSystemItems = on; service.SaveSettings(); });
        });
        Row("系统与缓存文件", "允许常规搜索匹配系统目录与编译缓存。", _sysItemsToggle);
        var editExcludedBtn = Command("编辑…", EditExcludedDirectoriesAsync);
        editExcludedBtn.FixedWidth = 84f;
        var manageHiddenBtn = Command("管理…", ManageHiddenAsync);
        manageHiddenBtn.FixedWidth = 84f;
        Row("排除目录", "不出现在搜索结果中的目录。", new UiInline(_excludedSummary, editExcludedBtn));
        Row("隐藏结果", "管理右键隐藏的项目，可随时恢复。", new UiInline(_hiddenSummary, manageHiddenBtn));

        service.Changed += OnServiceChanged;
        Cleanup.Add(() => service.Changed -= OnServiceChanged);
        Refresh();
    }

    private void OnServiceChanged() => Host.Dispatcher.BeginInvoke(Refresh);

    private async void OnFastIndexToggledAsync(bool on)
    {
        if (_sync || _togglingFast) return;
        _togglingFast = true;
        _fastToggle.Enabled = false;
        Window.Repaint();
        var service = Host.Search;
        var settings = service.Settings;

        try
        {
            if (on)
            {
                if (!service.IsEnabled && !Host.Tools.SetEnabled(service.Key, true))
                {
                    await CheckFastIndexAuthAsync();
                    return;
                }
                var currentAuth = await Task.Run(() => IndexAccess.CheckState(out _));
                if (currentAuth == IndexAuthState.Ready)
                {
                    settings.EnableNtfsFastIndex = true;
                    service.SaveSettings();
                    await service.ReloadIndexAsync();
                }
                else
                {
                    await service.AuthorizeIndexAsync();
                    Window.ShowMessage("全盘快速索引", "已启用全盘快速索引。", true);
                }
            }
            else
            {
                settings.EnableNtfsFastIndex = false;
                service.SaveSettings();
                service.SuspendWorker();
                await service.ReloadIndexAsync();
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
        catch (Exception ex) { Window.ShowMessage("全盘快速索引", ex.Message, false); }
        finally
        {
            _togglingFast = false;
            _fastToggle.Enabled = true;
            await CheckFastIndexAuthAsync();
            Refresh();
        }
    }

    public override void Activate()
    {
        base.Activate();
        _ = CheckFastIndexAuthAsync();
    }

    public override void Refresh()
    {
        var service = Host.Search;
        var s = service.Settings;
        _sync = true;
        _calcToggle.IsOn = s.EnableInlineCalculator;
        _translateSelect.SelectedIndex = Math.Max(0, Array.IndexOf(TranslateProviderIds, s.InlineTranslateProvider));
        _fastToggle.IsOn = s.EnableNtfsFastIndex && _lastAuthState == IndexAuthState.Ready;
        _detailsToggle.IsOn = s.DetailsVisible;
        _historyToggle.IsOn = s.SaveAiHistory;
        _sysItemsToggle.IsOn = s.IncludeSystemItems;
        _sync = false;

        bool needAuthHint = s.EnableNtfsFastIndex && _lastAuthState != IndexAuthState.Ready;
        _fastIndexHint.Text = _lastAuthState == IndexAuthState.PathChanged ? "程序路径已变更，请重新开启"
            : needAuthHint ? "待授权，请重新开启" : "";
        _fastIndexHint.Visible = needAuthHint;

        if (!service.IsEnabled)
        {
            _indexStatus.Text = "未开启";
        }
        else
        {
            string raw = (service.Status ?? "").TrimEnd('。', '…', ' ');
            string shortSt = raw.StartsWith("正在索引", StringComparison.Ordinal) || raw.StartsWith("正在扫描", StringComparison.Ordinal)
                ? "正在扫描" : raw.StartsWith("正在准备", StringComparison.Ordinal) ? "正在准备" : raw;
            _indexStatus.Text = string.IsNullOrEmpty(shortSt) ? $"{service.ItemCount:N0} 项" : $"{shortSt} · {service.ItemCount:N0} 项";
        }
        _refreshBtn.Visible = service.IsEnabled;
        _excludedSummary.Text = s.ExcludedDirectories.Count == 0 ? "未设置" : $"{s.ExcludedDirectories.Count} 项";
        _hiddenSummary.Text = s.HiddenResults.Count == 0 ? "无" : $"{s.HiddenResults.Count} 项";
        base.Refresh();
    }

    private async Task CheckFastIndexAuthAsync()
    {
        var token = LifetimeToken;
        IndexAuthState state = await Task.Run(() => IndexAccess.CheckState(out _));
        if (!token.IsCancellationRequested)
        {
            _lastAuthState = state;
            Host.Dispatcher.BeginInvoke(Refresh);
        }
    }

    private async Task EditExcludedDirectoriesAsync()
    {
        var settings = Host.Search.Settings;
        var body = new UiStack { Spacing = 8f };
        const string title = "排除目录";
        var box = new UiTextBox(string.Join("\n", settings.ExcludedDirectories), "每行一个绝对目录路径，例如 D:\\Archive", multiLine: true, height: 190f);
        var err = new UiText("", 12f) { Error = true, Visible = false };
        body.Add(box);
        body.Add(err);

        List<string>? parsed = null;
        bool ok = await NativeModalDialog.ShowAsync(Window.Handle, title, body, "保存", "取消", () =>
        {
            try
            {
                var list = new List<string>();
                foreach (var raw in box.Text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries))
                {
                    var line = raw.Trim().Trim('"');
                    if (line.Length == 0) continue;
                    if (!Path.IsPathFullyQualified(line)) throw new ArgumentException($"请输入完整路径：{line}");
                    var full = Path.GetFullPath(line);
                    if (!list.Contains(full, StringComparer.OrdinalIgnoreCase)) list.Add(full);
                }
                parsed = list;
                err.Visible = false;
                return true;
            }
            catch (Exception ex)
            {
                err.Text = ex.Message;
                err.Visible = true;
                return false;
            }
        });

        if (ok && parsed != null)
        {
            Save(() =>
            {
                settings.ExcludedDirectories = parsed;
                Host.Search.SaveSettings();
                if (Host.Search.IsEnabled) Host.Search.ReloadIndex();
                Refresh();
                Window.ShowMessage(title, "已保存。", true);
            });
        }
    }

    private async Task ManageHiddenAsync()
    {
        var settings = Host.Search.Settings;
        var body = new UiStack { Spacing = 4f };
        NativeModalDialog? dlgRef = null;

        void Render()
        {
            body.Clear();
            if (settings.HiddenResults.Count == 0)
            {
                body.Add(new UiText("暂无隐藏项。", 13.5f, muted: true));
                dlgRef?.RequestRepaint();
                return;
            }
            if (settings.HiddenResults.Count > 1)
            {
                body.Add(new UiRow($"共 {settings.HiddenResults.Count} 项", "", new UiButton("全部恢复", () => Save(() =>
                {
                    settings.HiddenResults.Clear();
                    Host.Search.SaveSettings();
                    Render();
                    Refresh();
                })), minHeight: 40f));
            }
            foreach (var hidden in settings.HiddenResults.ToArray())
            {
                var h = hidden;
                string sub = h.IncludeChildren ? $"{h.Path}（含子项）" : h.Path;
                body.Add(new UiRow(h.Name, sub, new UiButton("恢复", () => Save(() =>
                {
                    settings.HiddenResults.Remove(h);
                    Host.Search.SaveSettings();
                    Render();
                    Refresh();
                })), showSubtext: true));
            }
            dlgRef?.RequestRepaint();
        }
        Render();

        await NativeModalDialog.ShowAsync(Window.Handle, "隐藏结果", body, primaryText: null, closeText: "完成", onCreated: d => dlgRef = d);
    }
}
