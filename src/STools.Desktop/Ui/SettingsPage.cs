using System.Diagnostics;
using SinE.Typography;
using STools.Ai;
using STools.Application;
using STools.Contracts;
using STools.Desktop.NativeUi;
using STools.Features.Search;
using STools.Platform.Windows;

namespace STools.Desktop.Ui;

/// <summary>
/// Unified Settings Hub (3 Pivot Tabs: 常规 / 快捷键 / AI 服务).
/// </summary>
internal sealed class SettingsPage : ToolPage
{
    private static readonly string[] ThemeIds = ["Light", "Dark", "System"];
    private static readonly string[] ProviderLabels = ["DeepSeek", "阿里云百炼", "OpenAI 兼容"];

    private readonly UiTabs _tabs;
    private readonly UiStack _generalTab = new() { Spacing = 0f };
    private readonly UiStack _shortcutsTab = new() { Spacing = 0f, Visible = false };
    private readonly UiStack _aiTab = new() { Spacing = 0f, Visible = false };

    // General tab
    private readonly UiSegmented _themeSeg;
    private readonly UiText _versionText;
    private readonly UiButton _checkUpdateBtn;
    private readonly UiButton _installUpdateBtn;
    private bool _updateDownloadBusy;

    // Shortcuts tab
    private UiToggle? _brightnessHotkeysToggle;
    private bool _syncBrightnessToggle;

    // AI tab
    private readonly UiStack _aiConnections = new();
    private readonly UiStack _aiSlots = new();
    private readonly UiToggle _aiOfflineToggle;
    private readonly UiEmptyRow _aiReadFailedRow;
    private bool _syncAi;

    public SettingsPage(AppHost h, MainWindow w)
        : base(h, w, "设置", helpTip: null)
    {
        _tabs = new UiTabs(["常规", "快捷键", "AI 服务"], 0, SwitchTab);
        Root.Add(_tabs);

        // ===== Tab 0: 常规 =====
        var settings = h.Tools.Settings;
        _themeSeg = new UiSegmented(["浅色", "深色", "跟随系统"], Math.Max(0, Array.IndexOf(ThemeIds, settings.Theme)),
            i => Save(() =>
            {
                string previous = settings.Theme;
                settings.Theme = ThemeIds[i];
                if (h.Tools.SaveSettings()) w.ApplyTheme();
                else
                {
                    settings.Theme = previous;
                    Refresh();
                }
            }), equalWidths: false) { FixedWidth = 208f };
        _generalTab.Add(new UiRow("外观", "", _themeSeg, showSubtext: false));
        _generalTab.Add(new UiRow("开机自启", StartupRegistration.CanManage ? "登录 Windows 后后台托盘运行，资源占用极低，可放心开启。" : "独立数据目录模式下由默认实例管理。",
            new UiToggle(StartupRegistration.IsEnabled,
                on => Save(() => { StartupRegistration.Set(on); settings.StartAtLogin = on; h.Tools.SaveSettings(); }))
            { Enabled = StartupRegistration.CanManage }));
        _generalTab.Add(new UiRow("关闭后留在托盘", "关闭窗口释放界面资源，保持已开启功能运行。",
            SettingToggle(() => settings.CloseToTray, value => settings.CloseToTray = value)));

        _generalTab.Add(new UiSection("数据与维护"));
        var cfgRow = new UiRow("设置目录", AppPaths.SettingsDirectory, Command("打开", () => Open(AppPaths.SettingsDirectory)), showSubtext: true);
        _generalTab.Add(cfgRow);
        var dataRow = new UiRow("本地数据目录", AppPaths.LocalDataDirectory, Command("打开", () => Open(AppPaths.LocalDataDirectory)), showSubtext: true);
        _generalTab.Add(dataRow);
        _generalTab.Add(new UiRow("诊断日志", "仅记录运行状态与错误，不含剪贴板正文或密钥。", Command("打开", () => Open(AppPaths.LogDirectory))));
        _generalTab.Add(new UiRow("清理文件索引", "搜索关闭时清除可重建索引，保留排除与隐藏规则。", Command("清理", async () =>
        {
            if (h.Search.IsEnabled) throw new InvalidOperationException("请先关闭搜索与启动，再清理索引。");
            if (!await w.Confirm("清理文件索引", "确定要清理本地文件索引缓存吗？下次开启搜索时将自动重建，个人设置与记录不受影响。", isDanger: true)) return;
            await SearchCacheCleaner.ClearAsync(h.Search.DataDirectory);
            w.ShowMessage("搜索与启动", "文件索引已清理。", true);
        })));

        _generalTab.Add(new UiSection("关于"));
        _versionText = new UiText($"STools {UpdateChecker.CurrentVersionText}", 13f, muted: true) { Wrap = false };
        _generalTab.Add(new UiRow("版本", "", _versionText, showSubtext: false));
        _generalTab.Add(new UiRow("自动检查更新", "每天最多检查一次新版本，发现更新后需手动点击下载。", SettingToggle(() => settings.CheckUpdates, value => settings.CheckUpdates = value)));
        _checkUpdateBtn = Command("检查更新", CheckForUpdatesAsync);
        _installUpdateBtn = Command("下载并更新", InstallLatestUpdateAsync, style: ButtonStyle.Primary);
        _installUpdateBtn.Visible = false;
        _generalTab.Add(new UiRow("更新与链接", "", new UiInline(
            _installUpdateBtn,
            _checkUpdateBtn,
            Command("项目主页", () => Open(UpdateChecker.RepoUrl), style: ButtonStyle.Ghost),
            Command("第三方许可", () => Open(Path.Combine(AppContext.BaseDirectory, "third_party", "licenses")), style: ButtonStyle.Ghost)), showSubtext: false));
        SyncUpdateUi();
        Root.Add(_generalTab);

        // ===== Tab 1: 快捷键 =====
        BuildShortcutsTab(h);
        Root.Add(_shortcutsTab);

        // ===== Tab 2: AI 服务 =====
        _aiOfflineToggle = new UiToggle(h.AiServices.OfflineMode, on =>
        {
            if (_syncAi) return;
            Save(() => h.AiServices.SetOfflineMode(on));
            RefreshAiTab();
        });
        _aiTab.Add(new UiRow("纯离线模式", "暂停所有 AI 请求与在线翻译；本地搜索、剪贴板与离线 OCR 不受影响。", _aiOfflineToggle));
        var retryAi = new UiButton("重试读取", () =>
        {
            if (h.AiServices.TryReload())
            {
                Window.ShowMessage("AI 服务", "已重新读取 AiServices.json。", true);
                RefreshAiTab();
                Window.Repaint();
            }
            else Window.ShowMessage("AI 服务", "仍无法读取 AiServices.json，请检查文件或选择备份并重置。");
        });
        var resetAi = Command("备份并重置", async () =>
        {
            if (!await Window.Confirm("备份并重置 AI 设置", "将备份原 AiServices.json（.bak）并恢复默认设置（需重新填写 AI 连接）。是否继续？", isDanger: true)) return;
            if (h.AiServices.BackupAndReset())
            {
                Window.ShowMessage("AI 服务", "已备份原文件并重置 AI 设置。", true);
                RefreshAiTab();
                Window.Repaint();
            }
            else Window.ShowMessage("AI 服务", "无法写入 AiServices.json，请检查设置目录权限。");
        });
        _aiReadFailedRow = new UiEmptyRow("无法读取 AiServices.json，已暂停联网（原文件未覆盖）。", new UiInline(retryAi, resetAi))
        {
            Visible = h.AiServices.SettingsReadFailed
        };
        _aiTab.Add(_aiReadFailedRow);
        _aiTab.Add(new UiSection("服务连接", Command("添加连接", () => EditAiAsync(null), "\uE710", ButtonStyle.Primary), ai: true));
        _aiTab.Add(_aiConnections);
        _aiTab.Add(new UiSection("功能模型分配", ai: true));
        _aiTab.Add(_aiSlots);
        Root.Add(_aiTab);

        Action onAiChanged = () => Host.Dispatcher.BeginInvoke(() => { RefreshAiTab(); Window.Repaint(); });
        h.AiServices.Changed += onAiChanged;
        Cleanup.Add(() => h.AiServices.Changed -= onAiChanged);

        Refresh();
    }

    public override void SelectSubTab(int index)
    {
        int clamped = Math.Clamp(index, 0, 2);
        _tabs.SelectedIndex = clamped;
        SwitchTab(clamped);
    }

    private void SwitchTab(int index)
    {
        _generalTab.Visible = index == 0;
        _shortcutsTab.Visible = index == 1;
        _aiTab.Visible = index == 2;
        Refresh();
    }

    private void BuildShortcutsTab(AppHost host)
    {
        _shortcutsTab.Add(new UiText("点击输入框直接按下组合键即可录制，按 Esc 取消，保存时自动检查冲突。", 13f, muted: true)
        {
            Role = SineTextRole.Caption,
            MarginTop = 6f,
            MarginBottom = 4f
        });

        foreach (var tool in host.Tools.Tools)
        {
            var actions = host.Actions.Commands.Where(a => a.ToolKey == tool.Service.Key && a.Shortcut != null).ToArray();
            if (actions.Length == 0) continue;
            _shortcutsTab.Add(new UiSection(tool.Service.DisplayName));
            if (tool.Service.Key == host.Brightness.Key)
            {
                _brightnessHotkeysToggle = new UiToggle(host.Brightness.Settings.HotkeysEnabled, value =>
                {
                    if (_syncBrightnessToggle) return;
                    Save(() =>
                    {
                        try
                        {
                            host.Brightness.Settings.HotkeysEnabled = value;
                            host.Brightness.SaveSettings();
                        }
                        finally { SyncBrightnessToggle(); }
                    });
                });
                _shortcutsTab.Add(new UiRow("启用亮度快捷键", "", _brightnessHotkeysToggle, showSubtext: false, minHeight: 44f));
            }
            foreach (var action in actions)
            {
                var sc = action.Shortcut!;
                if (sc.Write is { } set)
                {
                    var row = ShortcutRow(action.Id, action.Label, sc.Read(), set, "");
                    row.ShowSubtext = false;
                    row.MinHeight = 46f;
                    _shortcutsTab.Add(row);
                }
                else
                {
                    _shortcutsTab.Add(new UiRow(action.Label, "", new UiText(sc.Read(), 13f, muted: true) { Mono = true, Wrap = false }, showSubtext: false, minHeight: 44f));
                }
            }
        }
    }

    public override void Refresh()
    {
        _themeSeg.SelectedIndex = Math.Max(0, Array.IndexOf(ThemeIds, Host.Tools.Settings.Theme));
        SyncUpdateUi();
        SyncBrightnessToggle();
        RefreshAiTab();
        base.Refresh();
    }

    private void SyncUpdateUi(string? progressText = null)
    {
        var available = UpdateChecker.LatestAvailable;
        if (!string.IsNullOrWhiteSpace(progressText))
            _versionText.Text = progressText;
        else if (available != null)
            _versionText.Text = $"STools {UpdateChecker.CurrentVersionText} · 发现新版本 {available.Tag}";
        else
            _versionText.Text = $"STools {UpdateChecker.CurrentVersionText}";

        _installUpdateBtn.Visible = available != null;
        _installUpdateBtn.Label = _updateDownloadBusy
            ? "下载中…"
            : available != null ? $"更新到 {available.Tag}" : "下载并更新";
        _installUpdateBtn.Enabled = !_updateDownloadBusy;
        _checkUpdateBtn.Enabled = !_updateDownloadBusy;
    }

    private async Task CheckForUpdatesAsync()
    {
        if (Host.AiServices.OfflineMode)
        {
            Window.ShowMessage("检查更新", "已开启纯离线模式，无法检查更新。");
            return;
        }
        var result = await UpdateChecker.CheckAsync(LifetimeToken);
        if (LifetimeToken.IsCancellationRequested) return;
        Host.Tools.Settings.LastUpdateCheck = DateTime.UtcNow;
        Host.Tools.SaveSettings();
        SyncUpdateUi();
        Window.Repaint();
        string toast = result.HasUpdate && result.Release is { CanDownloadInApp: true } r
            ? $"发现新版本 {r.Tag}，可点击「更新到 {r.Tag}」直接下载安装。"
            : result.Message;
        Window.ShowMessage("检查更新", toast, true);
    }

    private async Task InstallLatestUpdateAsync()
    {
        if (_updateDownloadBusy) return;
        var release = UpdateChecker.LatestAvailable;
        if (release == null) return;
        if (Host.AiServices.OfflineMode)
        {
            Window.ShowMessage("应用更新", "已开启纯离线模式，无法下载更新。");
            return;
        }
        if (!release.CanDownloadInApp)
        {
            await Open(release.ReleasePageUrl);
            return;
        }

        _updateDownloadBusy = true;
        SyncUpdateUi($"正在准备下载 {release.Tag}…");
        Window.Repaint();
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(p =>
            {
                if (LifetimeToken.IsCancellationRequested) return;
                Host.Dispatcher.BeginInvoke(() =>
                {
                    if (LifetimeToken.IsCancellationRequested || !_updateDownloadBusy) return;
                    SyncUpdateUi(p.StatusText);
                    Window.Repaint();
                });
            });
            string installerPath = await UpdateChecker.DownloadVerifiedInstallerAsync(release, progress, LifetimeToken);
            if (LifetimeToken.IsCancellationRequested) return;

            SyncUpdateUi($"校验通过，正在启动 {release.Tag} 安装程序…");
            Window.Repaint();

            bool launched = UpdateChecker.LaunchInstaller(installerPath);
            if (!launched)
            {
                _updateDownloadBusy = false;
                SyncUpdateUi();
                Window.Repaint();
                Window.ShowMessage("应用更新", "已取消安装更新。");
                return;
            }

            Host.Tools.SaveSettings();
            Host.Exit();
        }
        catch (OperationCanceledException) when (LifetimeToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _updateDownloadBusy = false;
            SyncUpdateUi();
            Window.Repaint();
            Window.ShowMessage("应用更新", $"下载或校验失败：{ex.Message} 可点击「项目主页」手动下载。");
        }
    }

    private void SyncBrightnessToggle()
    {
        if (_brightnessHotkeysToggle == null) return;
        _syncBrightnessToggle = true;
        _brightnessHotkeysToggle.IsOn = Host.Brightness.Settings.HotkeysEnabled;
        _syncBrightnessToggle = false;
    }

    private void RefreshAiTab()
    {
        _aiReadFailedRow.Visible = Host.AiServices.SettingsReadFailed;
        _syncAi = true;
        _aiOfflineToggle.IsOn = Host.AiServices.OfflineMode;
        _syncAi = false;

        _aiConnections.Clear();
        var profiles = Host.AiServices.Profiles;
        if (profiles.Count == 0)
        {
            _aiConnections.Add(new UiEmptyRow("尚未添加 AI 连接"));
        }
        else
        {
            foreach (var profile in profiles)
            {
                var p = profile;
                var models = Enum.GetValues<AiCapability>()
                    .Select(cap => (Cap: cap, Model: p.ModelForCapability(cap)))
                    .Where(x => x.Model.Length > 0)
                    .Select(x => $"{CapabilityLabel(x.Cap)} · {x.Model}");

                var edit = Command("编辑", () => EditAiAsync(p));
                var remove = Command("移除", async () =>
                {
                    var affected = Host.AiServices.AffectedSlots(p.Id);
                    string extra = affected.Count > 0
                        ? $"\n\n注意：「{string.Join("、", affected.Select(x => x.Label))}」正绑定在此连接上，移除后需重新指定模型。"
                        : "";
                    if (await Window.Confirm("移除连接", $"要移除「{p.Name}」和本机保存的密钥吗？{extra}", isDanger: true))
                        Host.AiServices.Remove(p.Id);
                }, style: ButtonStyle.Ghost);
                _aiConnections.Add(new UiRow(p.Name, string.Join("   ", models), new UiInline(edit, remove), showSubtext: true));
            }
        }

        _aiSlots.Clear();
        foreach (var slot in Host.AiServices.RegisteredSlots)
            _aiSlots.Add(BuildAiSlotRow(slot));
    }

    private UiRow BuildAiSlotRow(AiSlot slot)
    {
        var catalog = Host.AiServices;
        var profiles = catalog.Profiles.Where(x => x.ModelForCapability(slot.Capability).Length != 0).ToArray();
        var activeSelection = catalog.SelectionForSlot(slot.Id);
        string autoLabel = catalog.OfflineMode ? "已暂停（离线）"
            : profiles.Length switch { 0 => "未配置连接", 1 => $"自动 · {profiles[0].Name}", _ => "自动 · 请指定连接" };

        var labels = new List<string> { autoLabel, "停用" };
        var selections = new List<Guid?> { null, Guid.Empty };
        foreach (var p in profiles)
        {
            selections.Add(p.Id);
            labels.Add($"{p.Name} · {p.ModelForCapability(slot.Capability)}");
        }
        if (activeSelection is { } id && !selections.Contains(id))
        {
            selections.Add(id);
            labels.Add("原连接已移除");
        }

        var choice = new UiChoice(labels, selections.IndexOf(activeSelection), idx =>
        {
            if (idx < 0 || idx >= selections.Count) return;
            var chosen = selections[idx];
            if (chosen == activeSelection) return;
            Save(() =>
            {
                try { catalog.SelectSlot(slot, chosen); }
                catch { Refresh(); throw; }
            });
        }, width: 208f);

        string slotTip = slot.Id switch
        {
            "search.web" => "搜索框联网问答与总结使用的模型。",
            "translation.text" => "屏幕文字翻译、意译及输入翻译使用的模型。",
            "translation.vision" => "屏幕截图识别与视觉翻译使用的模型。",
            _ => "指定此功能使用的模型连接。"
        };
        return new UiRow(slot.Label, slotTip, choice);
    }

    private async Task EditAiAsync(AiProfile? existing)
    {
        var profile = existing ?? AiProfile.Preset(AiProvider.DeepSeek);
        var name = new UiTextBox(profile.Name, width: 280f);
        var address = new UiTextBox(profile.Address, "https://…", width: 280f);
        var key = new UiTextBox("", existing == null ? "API Key" : "留空沿用已保存的密钥", width: 280f, password: true);
        var text = new UiTextBox(profile.TextModel, "留空停用", width: 280f);
        var image = new UiTextBox(profile.ImageModel, "留空停用", width: 280f);
        var search = new UiTextBox(profile.SearchModel, "留空停用", width: 280f);
        var statusText = new UiText("", 12.5f) { Visible = false };
        NativeModalDialog? dlgRef = null;

        int providerIdx = (int)profile.Provider;
        var provider = new UiSegmented(ProviderLabels, providerIdx, idx =>
        {
            providerIdx = idx;
            var preset = AiProfile.Preset((AiProvider)idx);
            name.Text = preset.Name;
            address.Text = preset.Address;
            text.Text = preset.TextModel;
            image.Text = preset.ImageModel;
            search.Text = preset.SearchModel;
            statusText.Visible = false;
            dlgRef?.RequestRepaint();
        }, equalWidths: false) { FixedWidth = 280f };

        AiProfile Draft() => new(profile.Id, name.Text, (AiProvider)providerIdx, address.Text, text.Text, image.Text, search.Text);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        var testToken = lifetime.Token;
        var testBtn = UiButton.Async("测试连接", async () =>
        {
            statusText.Text = "正在测试…";
            statusText.Error = false;
            statusText.Visible = true;
            dlgRef?.RequestRepaint();
            var verified = await Host.Ai.TestCapabilitiesAsync(Draft(), key.Text, testToken);
            if (!testToken.IsCancellationRequested)
            {
                Host.Dispatcher.BeginInvoke(() =>
                {
                    statusText.Text = "验证通过：" + string.Join("、", verified);
                    statusText.Error = false;
                    statusText.Visible = true;
                    dlgRef?.RequestRepaint();
                });
            }
        }, ex =>
        {
            if (!testToken.IsCancellationRequested)
            {
                Host.Dispatcher.BeginInvoke(() =>
                {
                    statusText.Text = "验证未通过：" + AiClient.Describe(ex);
                    statusText.Error = true;
                    statusText.Visible = true;
                    dlgRef?.RequestRepaint();
                });
            }
        });

        var body = new UiStack { Spacing = 2f };
        body.Add(new UiRow("服务类型", "", provider, showSubtext: false, minHeight: 44f));
        body.Add(new UiRow("连接名称", "", name, showSubtext: false, minHeight: 44f));
        body.Add(new UiRow("接口地址", "", address, showSubtext: false, minHeight: 44f));
        body.Add(new UiRow("API Key", "", key, showSubtext: false, minHeight: 44f));
        body.Add(new UiRow("文字模型", "", text, showSubtext: false, minHeight: 44f));
        body.Add(new UiRow("视觉模型", "", image, showSubtext: false, minHeight: 44f));
        body.Add(new UiRow("随手搜模型", "", search, showSubtext: false, minHeight: 44f));
        body.Add(new UiInline(testBtn) { MarginTop = 10f });
        body.Add(statusText);

        await NativeModalDialog.ShowAsync(
            Window.Handle,
            existing == null ? "添加 AI 连接" : "编辑 AI 连接",
            body,
            "保存",
            "取消",
            onPrimaryValidate: () =>
            {
                try
                {
                    Host.AiServices.Save(Draft(), key.Text);
                    return true;
                }
                catch (Exception ex)
                {
                    statusText.Text = "连接未保存：" + AiClient.Describe(ex);
                    statusText.Error = true;
                    statusText.Visible = true;
                    return false;
                }
            },
            widthLogical: 500f,
            onCreated: d => dlgRef = d);

        lifetime.Cancel();
        key.Text = "";
    }

    private static string CapabilityLabel(AiCapability cap) => cap switch
    {
        AiCapability.FastText => "文字",
        AiCapability.Vision => "视觉",
        _ => "随手搜"
    };

    private UiToggle SettingToggle(Func<bool> read, Action<bool> write)
    {
        UiToggle toggle = null!;
        toggle = new UiToggle(read(), value =>
        {
            bool previous = read();
            write(value);
            if (Host.Tools.SaveSettings()) return;
            write(previous);
            toggle.IsOn = previous;
        });
        return toggle;
    }

    private static Task Open(string path)
    {
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        return Task.CompletedTask;
    }
}
