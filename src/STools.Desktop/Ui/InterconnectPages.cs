using System.Diagnostics;
using SinE.Icons;
using SinE.Typography;
using STools.Desktop.NativeUi;
using STools.Features.Interconnect;
using STools.Platform.Windows;

namespace STools.Desktop.Ui;

internal static class InterconnectUi
{
    public static readonly string[] EdgeLabels = ["左侧", "右侧", "上方", "下方"];

    public static void AppendCapabilityRequests(UiStack container, AppHost host, MainWindow window, string? filterFeature = null)
    {
        foreach (var req in host.Interconnect.PendingCapabilityRequests)
        {
            if (filterFeature != null && !string.Equals(req.Feature, filterFeature, StringComparison.Ordinal)) continue;
            var cap = req;
            string featLabel = CapabilityRequestPromptInfo.FeatureLabel(cap.Feature);
            var accept = new UiButton("同意开启", () =>
            {
                try
                {
                    host.Interconnect.AcceptCapabilityRequest(cap.PeerId, cap.Feature);
                    window.ShowMessage("互联", $"已对「{cap.PeerName}」开启{featLabel}。", true);
                }
                catch (Exception ex) { window.ShowMessage("互联", ex.Message, false); }
            }, style: ButtonStyle.Primary);
            var dismiss = new UiButton("忽略", () => host.Interconnect.DismissCapabilityRequest(cap.PeerId, cap.Feature));

            var banner = new UiBanner();
            banner.Body.Add(new UiRow($"「{cap.PeerName}」请求开启{featLabel}", "同意后将自动启用对应模块并向该设备开放权限。",
                new UiInline(accept, dismiss), showSubtext: true) { ShowDivider = false });
            container.Add(banner);
        }
    }

    public static UiButton NudgeButton(AppHost host, MainWindow window, string peerId, string peerName, string feature)
    {
        string featLabel = CapabilityRequestPromptInfo.FeatureLabel(feature);
        return UiButton.Async("提醒开启", async () =>
        {
            await host.Interconnect.RequestPeerCapabilityAsync(peerId, feature);
            window.ShowMessage("已发送提醒", $"已提醒「{peerName}」开启{featLabel}。", true);
        }, ex => window.ShowMessage("提醒未送达", ex.Message, false));
    }

    public static void RevealPath(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(path)) Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    public static string PlatformLabel(string platform) => platform.ToLowerInvariant() switch
    {
        "macos" => "macOS", "ios" => "iOS / iPadOS", "android" => "Android", "windows" => "Windows", _ => platform
    };
}

/// <summary>
/// Unified Interconnect Hub (4 Pivot Tabs: 设备 / 文件投送 / 同步剪贴 / 键鼠共享)
/// with top local identity readout + copy action.
/// </summary>
internal sealed class InterconnectHubPage : ToolPage
{
    private readonly UiTabs _tabs;
    private readonly UiStack _devicesTab = new() { Spacing = 0f };
    private readonly UiStack _fileDropTab = new() { Spacing = 0f, Visible = false };
    private readonly UiStack _clipboardTab = new() { Spacing = 0f, Visible = false };
    private readonly UiStack _kvmTab = new() { Spacing = 0f, Visible = false };

    // Shared header local identity readout (SinE Sans native tnum tabular digits)
    private readonly UiText _localAddressText = new("", 12.5f, muted: true) { Role = SineTextRole.Caption, Wrap = false };
    private readonly UiButton _copyAddressBtn;

    // Tab 0: Devices
    private readonly UiStack _devicesPrompts = new() { Spacing = 8f };
    private readonly UiStack _trustedList = new();
    private readonly UiStack _discoveredList = new();

    // Tab 1: FileDrop
    private readonly UiToggle _fileDropToggle;
    private readonly UiBanner _fileDropErr = new() { Visible = false, IsError = true };
    private readonly UiText _fileDropErrText = new("", 13f) { Error = true };
    private readonly UiStack _fileDropPrompts = new() { Spacing = 8f };
    private readonly UiSection _transfersHeader;
    private readonly UiButton _clearHistoryBtn;
    private readonly UiStack _transfersList = new();
    private readonly UiStack _fileDropDevices = new();
    private readonly UiSection _nearbyPublicHeader = new("附近临时公开设备") { Visible = false };
    private readonly UiStack _nearbyPublicDevices = new();
    private readonly UiText _receiveDirText = new("", 12.5f, muted: true) { Wrap = false, MaxWidth = 220f };
    private readonly UiButton _tempPublicBtn;

    // Tab 2: ClipboardSync
    private readonly UiToggle _clipSyncToggle;
    private readonly UiBanner _clipSyncErr = new() { Visible = false, IsError = true };
    private readonly UiText _clipSyncErrText = new("", 13f) { Error = true };
    private readonly UiStack _clipOffers = new() { Spacing = 6f };
    private readonly UiStack _clipDevices = new();

    // Tab 3: KeyMouse
    private readonly UiToggle _kvmToggle;
    private readonly UiBanner _kvmErr = new() { Visible = false, IsError = true };
    private readonly UiText _kvmErrText = new("", 13f) { Error = true };
    private readonly UiButton _kvmShortcutBtn;
    private readonly UiStack _kvmPrompts = new() { Spacing = 8f };
    private readonly UiTopology _topology = new();
    private readonly UiStack _kvmDevices = new();

    private bool _syncingToggles;

    public InterconnectHubPage(AppHost host, MainWindow window)
        : base(host, window, "互联", "局域网端到端加密设备发现、文件投送、同步剪贴与键鼠共享。", showToggle: false)
    {
        _copyAddressBtn = new UiButton("", () => Save(() =>
        {
            var snap = host.Interconnect.Snapshot();
            if (snap.ListenPort > 0 && snap.LocalAddresses.Count > 0)
            {
                var addr = $"{snap.LocalAddresses[0]}:{snap.ListenPort}";
                WindowsClipboard.SetText(addr);
                Window.ShowMessage("本机地址", $"已复制 {addr}", true);
            }
        }), style: ButtonStyle.Icon, icon: SineIconId.Copy)
        {
            FixedWidth = 28f,
            FixedHeight = 28f,
            Tooltip = "复制本机局域网地址"
        };
        Header.RightControl = new UiInline(_localAddressText, _copyAddressBtn) { Spacing = 6f };

        _tabs = new UiTabs(["设备", "文件投送", "同步剪贴", "键鼠共享"], 0, SwitchTab);
        Root.Add(_tabs);

        // ===== Tab 0: 设备 =====
        var nameField = new UiTextBox(host.Interconnect.Settings.DisplayName, "本机显示名称", width: 146f);
        var saveName = new UiButton("保存", () => Save(() =>
        {
            var next = nameField.Text.Trim();
            if (string.IsNullOrEmpty(next)) throw new ArgumentException("设备名称不能为空。");
            host.Interconnect.Settings.DisplayName = next;
            host.Interconnect.SaveSettings();
            Window.ShowMessage("互联", "本机名称已更新并同步至在线设备。", true);
        })) { FixedWidth = 64f };
        _devicesTab.Add(_devicesPrompts);
        _devicesTab.Add(new UiRow("本机名称", "局域网其他设备看到的名称。", new UiInline(nameField, saveName)));
        var manualConnectBtn = Command("手动输入 IP…", OpenManualConnectDialogAsync);
        manualConnectBtn.FixedWidth = 112f;
        var firewallBtn = new UiButton("防火墙设置", () => Save(() => Process.Start(new ProcessStartInfo("ms-settings:windowsdefender-firewall") { UseShellExecute = true })), style: ButtonStyle.Ghost) { FixedWidth = 98f };
        _devicesTab.Add(new UiRow("连接工具", "跨网段手动连接或检查专用网络防火墙。",
            new UiInline(manualConnectBtn, firewallBtn)));
        _devicesTab.Add(new UiSection("已信任设备"));
        _devicesTab.Add(_trustedList);
        _devicesTab.Add(new UiSection("附近设备"));
        _devicesTab.Add(_discoveredList);
        Root.Add(_devicesTab);

        // ===== Tab 1: 文件投送 =====
        _fileDropToggle = new UiToggle(host.FileDrop.IsEnabled, on =>
        {
            if (_syncingToggles) return;
            Save(() => Host.Tools.SetEnabled("FileDrop", on));
            Refresh();
        });
        _fileDropTab.Add(new UiRow("启用文件投送", "在局域网设备间直接收发文件与文件夹。", _fileDropToggle));
        _fileDropErr.Body.Add(_fileDropErrText);
        _fileDropTab.Add(_fileDropErr);
        _fileDropTab.Add(_fileDropPrompts);

        var s = host.Interconnect.Settings;
        var explorerMenu = BoundToggle(() => host.Interconnect.CanManageExplorerMenu && s.ExplorerContextMenu,
            on => { s.ExplorerContextMenu = on; host.Interconnect.SaveSettings(); });
        explorerMenu.Enabled = host.Interconnect.CanManageExplorerMenu;
        _fileDropTab.Add(new UiRow("右键菜单投送", host.Interconnect.CanManageExplorerMenu
            ? "在资源管理器右键菜单显示「STools 文件投送」。" : "当前为独立数据目录运行，右键菜单由默认实例管理。",
            explorerMenu));

        var openDir = new UiButton("打开", () => Save(() =>
        {
            Directory.CreateDirectory(host.Interconnect.Settings.ReceiveDirectory);
            Process.Start(new ProcessStartInfo(host.Interconnect.Settings.ReceiveDirectory) { UseShellExecute = true });
        }), style: ButtonStyle.Ghost) { FixedWidth = 56f };
        var pickDir = new UiButton("更改", () => Save(() =>
        {
            string? dir = NativeFileDialogs.PickSingleFolder(Window.Handle, "选择文件接收目录");
            if (string.IsNullOrEmpty(dir)) return;
            host.Interconnect.Settings.ReceiveDirectory = dir;
            host.Interconnect.SaveSettings();
            Refresh();
        })) { FixedWidth = 64f };
        _fileDropTab.Add(new UiRow("接收目录", "接收文件的默认保存位置。", new UiInline(_receiveDirText, openDir, pickDir)));

        _tempPublicBtn = new UiButton("开启 10 分钟", () => Save(() =>
        {
            if (host.Interconnect.PublicDiscoverActive)
            {
                host.Interconnect.EnablePublicDiscoverForMinutes(0);
                Window.ShowMessage("文件投送", "已关闭临时公开接收。", true);
            }
            else
            {
                if (!host.FileDrop.IsEnabled) host.Tools.SetEnabled("FileDrop", true);
                host.Interconnect.EnablePublicDiscoverForMinutes(10);
                Window.ShowMessage("文件投送", "已开启临时公开接收 10 分钟。", true);
            }
            Refresh();
        })) { MinWidth = 128f };
        _fileDropTab.Add(new UiRow("临时公开接收", "10 分钟内允许未配对的附近设备发文件，每次需确认。", _tempPublicBtn));

        _clearHistoryBtn = new UiButton("清空记录", () => host.Interconnect.ClearRecentTransfers(), style: ButtonStyle.Ghost);
        _transfersHeader = new UiSection("传输记录", _clearHistoryBtn) { Visible = false };
        _fileDropTab.Add(_transfersHeader);
        _fileDropTab.Add(_transfersList);
        _fileDropTab.Add(new UiSection("已信任设备"));
        _fileDropTab.Add(_fileDropDevices);
        _fileDropTab.Add(_nearbyPublicHeader);
        _fileDropTab.Add(_nearbyPublicDevices);
        Root.Add(_fileDropTab);

        // ===== Tab 2: 同步剪贴 =====
        _clipSyncToggle = new UiToggle(host.ClipboardSync.IsEnabled, on =>
        {
            if (_syncingToggles) return;
            Save(() => Host.Tools.SetEnabled("ClipboardSync", on));
            Refresh();
        });
        _clipboardTab.Add(new UiRow("启用同步剪贴", "在已信任设备间同步复制的文本、图片与文件。", _clipSyncToggle));
        _clipSyncErr.Body.Add(_clipSyncErrText);
        _clipboardTab.Add(_clipSyncErr);
        _clipboardTab.Add(_clipOffers);

        _clipboardTab.Add(new UiSection("同步内容"));
        _clipboardTab.Add(new UiRow("纯文本", "", BoundToggle(() => s.ClipboardSyncText, on => { s.ClipboardSyncText = on; host.Interconnect.SaveSettings(); }), showSubtext: false));
        _clipboardTab.Add(new UiRow("图片与截图", "", BoundToggle(() => s.ClipboardSyncImages, on => { s.ClipboardSyncImages = on; host.Interconnect.SaveSettings(); }), showSubtext: false));
        _clipboardTab.Add(new UiRow("复制的文件", "跨设备直接粘贴复制的文件或文件夹。", BoundToggle(() => s.ClipboardSyncFiles, on => { s.ClipboardSyncFiles = on; host.Interconnect.SaveSettings(); })));
        _clipboardTab.Add(new UiRow("小文件自动写入剪贴板", "关闭后仅提示可用文件，按需手动拉取。", BoundToggle(() => s.ClipboardAutoPullSmallFiles, on => { s.ClipboardAutoPullSmallFiles = on; host.Interconnect.SaveSettings(); })));
        _clipboardTab.Add(new UiRow("自动同步上限（MB）", "超过此大小的图片或文件不再自动传输。", BoundNumber(() => s.ClipboardMaxMb, 1, 200, 5, v => { s.ClipboardMaxMb = v; host.Interconnect.SaveSettings(); })));
        _clipboardTab.Add(new UiSection("同步设备"));
        _clipboardTab.Add(_clipDevices);
        Root.Add(_clipboardTab);

        // ===== Tab 3: 键鼠共享 =====
        _kvmToggle = new UiToggle(host.KeyMouse.IsEnabled, on =>
        {
            if (_syncingToggles) return;
            Save(() => Host.Tools.SetEnabled("KeyMouse", on));
            Refresh();
        });
        _kvmShortcutBtn = new UiButton("", () => Window.Navigate("Shortcuts"), style: ButtonStyle.Chip) { FixedHeight = 26f, Tooltip = "前往修改键鼠共享快捷键" };
        _kvmTab.Add(new UiRow("启用键鼠共享", "鼠标移出屏幕边缘无缝控制另一台电脑。", new UiInline(_kvmShortcutBtn, _kvmToggle)));
        _kvmErr.Body.Add(_kvmErrText);
        _kvmTab.Add(_kvmErr);
        _kvmTab.Add(_kvmPrompts);
        _kvmTab.Add(new UiSection("屏幕排列"));
        _kvmTab.Add(_topology);
        _kvmTab.Add(new UiSection("防误触"));
        _kvmTab.Add(new UiRow("拖动时防误切", "拖动窗口或框选时锁定在当前屏幕。", BoundToggle(() => s.KvmBlockWhileDragging, on => { s.KvmBlockWhileDragging = on; host.Interconnect.SaveSettings(); })));
        _kvmTab.Add(new UiRow("边缘与四角防误触", "保留四角用于本机窗口操作与关闭按钮。", BoundToggle(() => s.KvmEdgeGuard, on => { s.KvmEdgeGuard = on; host.Interconnect.SaveSettings(); })));
        _kvmTab.Add(new UiSection("桌面设备"));
        _kvmTab.Add(_kvmDevices);
        Root.Add(_kvmTab);

        Action onChanged = () => Host.Dispatcher.BeginInvoke(() => { if (IsActive) Refresh(); });
        host.Interconnect.Changed += onChanged;
        Cleanup.Add(() =>
        {
            host.Interconnect.Changed -= onChanged;
            host.Interconnect.SetDevicesViewOpen(false);
        });
    }

    public override void SelectSubTab(int index)
    {
        int clamped = Math.Clamp(index, 0, 3);
        _tabs.SelectedIndex = clamped;
        SwitchTab(clamped);
    }

    private void SwitchTab(int index)
    {
        _devicesTab.Visible = index == 0;
        _fileDropTab.Visible = index == 1;
        _clipboardTab.Visible = index == 2;
        _kvmTab.Visible = index == 3;
        if (IsActive) Host.Interconnect.SetDevicesViewOpen(index == 0);
        Refresh();
    }

    public override void Activate()
    {
        base.Activate();
        Host.Interconnect.SetDevicesViewOpen(_tabs.SelectedIndex == 0);
        Refresh();
    }

    public override void Deactivate()
    {
        base.Deactivate();
        Host.Interconnect.SetDevicesViewOpen(false);
    }

    public override void Refresh()
    {
        var hub = Host.Interconnect;
        var snap = hub.Snapshot();

        bool hasAddr = snap.ListenPort > 0 && snap.LocalAddresses.Count > 0;
        _localAddressText.Text = hub.DevicesViewError
            ?? (hasAddr ? $"{snap.LocalAddresses[0]}:{snap.ListenPort}" : snap.ListenPort > 0 ? $"端口 {snap.ListenPort}" : "");
        _copyAddressBtn.Visible = hasAddr;

        _syncingToggles = true;
        _fileDropToggle.IsOn = Host.FileDrop.IsEnabled;
        _clipSyncToggle.IsOn = Host.ClipboardSync.IsEnabled;
        _kvmToggle.IsOn = Host.KeyMouse.IsEnabled;
        _syncingToggles = false;

        SyncToolError("FileDrop", _fileDropErr, _fileDropErrText);
        SyncToolError("ClipboardSync", _clipSyncErr, _clipSyncErrText);
        SyncToolError("KeyMouse", _kvmErr, _kvmErrText);

        var kvmChords = Host.Actions.Commands
            .Where(c => c.ToolKey == "KeyMouse" && c.Shortcut != null)
            .Select(c => c.Shortcut!.Read())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Take(2)
            .ToArray();
        string kvmSc = FormatCompactShortcuts(kvmChords);
        _kvmShortcutBtn.Label = kvmSc;
        _kvmShortcutBtn.Visible = !string.IsNullOrEmpty(kvmSc);

        RenderDevicesTab(snap);
        RenderFileDropTab(hub, snap);
        RenderClipboardTab(hub, snap);
        RenderKvmTab(hub, snap);

        base.Refresh();
    }

    private void SyncToolError(string key, UiBanner banner, UiText text)
    {
        string? err = Host.Tools.TryGet(key)?.Error;
        text.Text = err ?? "";
        banner.Visible = !string.IsNullOrEmpty(err);
    }

    private void RenderDevicesTab(EngineSnapshotDto snap)
    {
        _devicesPrompts.Clear();
        _trustedList.Clear();
        _discoveredList.Clear();

        if (Host.Interconnect.SettingsReadFailed)
        {
            var retry = new UiButton("重试读取", () =>
            {
                if (Host.Interconnect.TryReloadSettings())
                {
                    Window.ShowMessage("互联", "已重新读取 Interconnect.json。", true);
                    Window.RebindAfterSettingsRecovery();
                }
                else Window.ShowMessage("互联", "仍无法读取 Interconnect.json，请检查文件或选择备份并重置。");
            });
            var reset = Command("备份并重置", async () =>
            {
                if (!await Window.Confirm("备份并重置互联设置", "将备份原 Interconnect.json（.bak）并清空信任设备列表以恢复使用。是否继续？", isDanger: true)) return;
                if (Host.Interconnect.BackupAndResetSettings())
                {
                    Window.ShowMessage("互联", "已备份原文件并重置互联设置。", true);
                    Window.RebindAfterSettingsRecovery();
                }
                else Window.ShowMessage("互联", "无法写入 Interconnect.json，请检查设置目录权限。");
            }, style: ButtonStyle.Primary);
            var banner = new UiBanner { IsError = true };
            banner.Body.Add(new UiRow("互联配置读取失败", Host.Interconnect.DevicesViewError ?? "无法读取 Interconnect.json，原文件未被覆盖。",
                new UiInline(retry, reset), showSubtext: true) { ShowDivider = false });
            _devicesPrompts.Add(banner);
        }

        if (Host.Interconnect.LatestPairPrompt is { } prompt)
        {
            var banner = new UiBanner();
            if (prompt.Incoming)
            {
                banner.Body.Add(new UiRow($"「{prompt.PeerName}」请求连接", $"配对码：{prompt.VerificationCode}",
                    new UiInline(
                        new UiButton("信任", () => Save(() => Host.Interconnect.RespondPair(prompt.SessionId, true)), style: ButtonStyle.Primary),
                        new UiButton("拒绝", () => Save(() => Host.Interconnect.RespondPair(prompt.SessionId, false)))),
                    showSubtext: true) { ShowDivider = false });
            }
            else
            {
                banner.Body.Add(new UiRow($"等待「{prompt.PeerName}」确认", $"配对码：{prompt.VerificationCode}",
                    new UiButton("取消", () => Save(() => Host.Interconnect.RespondPair(prompt.SessionId, false))),
                    showSubtext: true) { ShowDivider = false });
            }
            _devicesPrompts.Add(banner);
        }

        InterconnectUi.AppendCapabilityRequests(_devicesPrompts, Host, Window);

        if (Host.Interconnect.TrustSavePending)
            _trustedList.Add(new UiRow("撤权记录待保存", "恢复设置目录访问后重试。",
                Command("重试保存", () => { Host.Interconnect.RetryTrustSave(); return Task.CompletedTask; }), showSubtext: true));

        var trusted = snap.Peers.Where(x => x.Trusted).ToArray();
        if (trusted.Length == 0)
            _trustedList.Add(new UiEmptyRow("暂无已信任设备"));
        else
        {
            foreach (var peer in trusted)
            {
                var p = peer;
                string stateText = p.Connected ? (p.RttMs is int ms ? $"已连接 ({ms} ms)" : "已连接") : p.Online ? "在线" : "离线";
                string overview = Host.Interconnect.DescribePeerCapabilitiesOverview(p);
                string sub = string.IsNullOrEmpty(overview) ? $"{InterconnectUi.PlatformLabel(p.Platform)} · {stateText}" : $"{InterconnectUi.PlatformLabel(p.Platform)} · {stateText} · {overview}";
                var remove = Command("取消信任", async () =>
                {
                    if (await Window.Confirm("取消信任", $"确定要取消对「{p.DisplayName}」的信任吗？若对方当前在线，将同步解除配对状态。", isDanger: true))
                        Host.Interconnect.RemoveTrustedPeer(p.DeviceId);
                }, style: ButtonStyle.Ghost);

                UiElement actions;
                if (p.RemoteRevokedTrust)
                {
                    actions = p.Online
                        ? new UiInline(Command("重新配对", async () =>
                        {
                            await ConfirmPairAsync(p.DeviceId);
                            Refresh();
                        }, style: ButtonStyle.Primary), remove)
                        : remove;
                }
                else
                {
                    actions = new UiInline(Command("权限…", () => OpenPeerPermissionsDialogAsync(p.DeviceId, p.DisplayName)), remove);
                }
                _trustedList.Add(new UiRow(p.DisplayName, sub, actions, showSubtext: true));
            }
        }

        var nearby = snap.Peers.Where(x => !x.Trusted && x.Online).ToArray();
        if (nearby.Length == 0)
            _discoveredList.Add(new UiEmptyRow("正在搜索同一局域网内已打开 STools 的设备…"));
        else
        {
            foreach (var peer in nearby)
            {
                var p = peer;
                string sub = p.PublicFileDrop ? $"{InterconnectUi.PlatformLabel(p.Platform)} · 已开启临时公开接收" : InterconnectUi.PlatformLabel(p.Platform);
                _discoveredList.Add(new UiRow(p.DisplayName, sub, Command("连接", async () =>
                {
                    await ConfirmPairAsync(p.DeviceId);
                    Refresh();
                }, style: ButtonStyle.Primary), showSubtext: true));
            }
        }
    }

    private void RenderFileDropTab(InterconnectHub hub, EngineSnapshotDto snap)
    {
        _receiveDirText.Text = hub.Settings.ReceiveDirectory;
        _receiveDirText.Tooltip = hub.Settings.ReceiveDirectory;
        _tempPublicBtn.Label = hub.PublicDiscoverActive ? $"关闭（剩 {hub.PublicDiscoverRemainingMinutes} 分钟）" : "开启 10 分钟";

        _fileDropPrompts.Clear();
        InterconnectUi.AppendCapabilityRequests(_fileDropPrompts, Host, Window, "file_drop");

        foreach (var incoming in hub.PendingIncomingDropPrompts)
        {
            var cap = incoming;
            int totalCount = Math.Max(cap.TotalItems, cap.FileNames.Count);
            string preview = cap.FileNames.Count > 0 ? string.Join("、", cap.FileNames.Take(3)) : "文件";
            if (totalCount > 3) preview += $" 等 {totalCount} 项";
            var banner = new UiBanner();
            banner.Body.Add(new UiRow($"来自「{cap.PeerName}」的文件投送", $"{preview} · {InterconnectHub.FormatBytes(cap.TotalBytes)}",
                new UiInline(
                    Command("接收", () => hub.RespondFileDropAsync(cap.TransferId, true), style: ButtonStyle.Primary),
                    Command("拒绝", () => hub.RespondFileDropAsync(cap.TransferId, false))),
                showSubtext: true) { ShowDivider = false });
            _fileDropPrompts.Add(banner);
        }

        _transfersList.Clear();
        var active = hub.ActiveTransfers;
        var recent = hub.RecentTransfers;
        _transfersHeader.Visible = active.Count > 0 || recent.Count > 0;
        _clearHistoryBtn.Visible = recent.Count > 0;

        foreach (var tr in active)
        {
            var id = tr.TransferId;
            string verb = tr.Sending ? "发送至" : "接收自";
            string note = tr.Sending && tr.TransferredBytes == 0 && tr.TotalBytes > 16 * 1024 * 1024
                ? $"等待对方确认接收 · {InterconnectHub.FormatBytes(tr.TotalBytes)}"
                : $"{tr.Percent}%（{InterconnectHub.FormatBytes(tr.TransferredBytes)} / {InterconnectHub.FormatBytes(tr.TotalBytes)}）" +
                  (tr.BytesPerSecond >= 64 * 1024 ? $" · {InterconnectHub.FormatBytes((long)tr.BytesPerSecond)}/s" : "");
            _transfersList.Add(new UiRow($"{verb} {tr.PeerName} · {tr.Title}", note, new UiButton("取消", () => hub.CancelTransfer(id)), showSubtext: true));
        }
        foreach (var rec in recent.Take(5))
        {
            var r = rec;
            string meta = $"{r.StatusText} · {(r.Sending ? "发往" : "来自")} {r.PeerName} · {r.CompletedAt.ToLocalTime():HH:mm}";
            UiElement? right = r.Succeeded && !string.IsNullOrWhiteSpace(r.RevealPath)
                ? new UiButton("打开位置", () => InterconnectUi.RevealPath(r.RevealPath!)) : null;
            _transfersList.Add(new UiRow(r.Title, meta, right, showSubtext: true));
        }

        var trustedPeers = snap.Peers.Where(x => x.Trusted && x.Policy != null).ToArray();
        var nearbyPublic = snap.Peers.Where(x => !x.Trusted && x.Online && x.PublicFileDrop).ToArray();

        _fileDropDevices.Clear();
        if (trustedPeers.Length == 0)
            _fileDropDevices.Add(new UiEmptyRow("暂无已信任设备", new UiButton("前往设备列表", () => SelectSubTab(0))));
        else
        {
            foreach (var peer in trustedPeers)
            {
                var p = peer;
                var policy = p.Policy!;
                int modeIdx = !policy.AllowFileDrop ? 2 : policy.AutoAcceptFiles ? 0 : 1;
                var modeChoice = new UiChoice(["自动接收", "接收前确认", "禁止"], modeIdx, idx => Save(() =>
                {
                    policy.AllowFileDrop = idx != 2;
                    if (idx != 2) policy.AutoAcceptFiles = idx == 0;
                    hub.UpdatePeerPolicy(policy);
                }), width: 120f);

                bool canSend = p.CanSendFilesNow;
                bool waitingPeer = p.Connected && policy.AllowFileDrop && !p.RemoteRevokedTrust &&
                    p.RemoteCapabilities is { TrustsUs: true, FileDropMode: "off" };
                UiElement right = canSend
                    ? new UiInline(Command("发文件", () => PickAndSendFilesAsync(p)), Command("发文件夹", () => PickAndSendFolderAsync(p)), modeChoice)
                    : waitingPeer
                        ? new UiInline(InterconnectUi.NudgeButton(Host, Window, p.DeviceId, p.DisplayName, "file_drop"), modeChoice)
                        : modeChoice;

                var row = new UiRow(p.DisplayName, hub.DescribeFileDropPeerStatus(p), right, showSubtext: true);
                if (canSend) row.OnFilesDropped = paths => _ = Host.Links.SendFilesBackgroundAsync(p.DeviceId, p.DisplayName, paths);
                _fileDropDevices.Add(row);
            }
        }

        _nearbyPublicDevices.Clear();
        _nearbyPublicHeader.Visible = nearbyPublic.Length > 0;
        foreach (var peer in nearbyPublic)
        {
            var p = peer;
            var row = new UiRow(p.DisplayName, $"{InterconnectUi.PlatformLabel(p.Platform)} · 临时公开接收中",
                new UiInline(Command("发文件", () => PickAndSendFilesAsync(p)), Command("发文件夹", () => PickAndSendFolderAsync(p))), showSubtext: true)
            {
                OnFilesDropped = paths => _ = Host.Links.SendFilesBackgroundAsync(p.DeviceId, p.DisplayName, paths)
            };
            _nearbyPublicDevices.Add(row);
        }
    }

    private void RenderClipboardTab(InterconnectHub hub, EngineSnapshotDto snap)
    {
        _clipOffers.Clear();
        InterconnectUi.AppendCapabilityRequests(_clipOffers, Host, Window, "clipboard");

        foreach (var offer in hub.PendingRemoteFileOffers)
        {
            var cap = offer;
            string preview = string.Join("、", cap.FileNames.Take(3));
            if (cap.TotalItems > 3) preview += $" 等 {cap.TotalItems} 项";
            var banner = new UiBanner();
            banner.Body.Add(new UiRow($"来自「{cap.PeerName}」的复制文件（{InterconnectHub.FormatBytes(cap.TotalBytes)}）", preview,
                new UiInline(
                    Command("拉取到剪贴板", async () => { await hub.PullOfferedClipboardFilesAsync(cap.OfferId); Window.ShowMessage("同步剪贴", "已发起拉取请求。", true); }, style: ButtonStyle.Primary),
                    new UiButton("忽略", () => hub.DismissRemoteFileOffer(cap.OfferId))),
                showSubtext: true) { ShowDivider = false });
            _clipOffers.Add(banner);
        }

        _clipDevices.Clear();
        var peers = snap.Peers.Where(x => x.Trusted && x.Policy != null).ToArray();
        if (peers.Length == 0)
            _clipDevices.Add(new UiEmptyRow("暂无已信任设备", new UiButton("前往设备列表", () => SelectSubTab(0))));
        else
        {
            foreach (var peer in peers)
            {
                var p = peer;
                var policy = p.Policy!;
                var dirSeg = new UiSegmented(["双向", "仅接收"], policy.ClipboardReceiveOnly ? 1 : 0, idx => Save(() =>
                {
                    policy.ClipboardReceiveOnly = idx == 1;
                    hub.UpdatePeerPolicy(policy);
                }), compact: true) { Enabled = policy.AllowClipboard };
                var toggle = new UiToggle(policy.AllowClipboard, on => Save(() => { policy.AllowClipboard = on; hub.UpdatePeerPolicy(policy); }));
                bool waiting = p.Connected && policy.AllowClipboard && !p.RemoteRevokedTrust && p.RemoteCapabilities is { TrustsUs: true, ClipboardMode: "off" };
                UiElement right = waiting
                    ? new UiInline(InterconnectUi.NudgeButton(Host, Window, p.DeviceId, p.DisplayName, "clipboard"), dirSeg, toggle)
                    : new UiInline(dirSeg, toggle);
                _clipDevices.Add(new UiRow(p.DisplayName, hub.DescribeClipboardPeerStatus(p), right, showSubtext: true));

                if (policy.AllowClipboard)
                {
                    _clipDevices.Add(new UiSubRow("允许与该设备同步复制的文件", new UiToggle(policy.AllowClipboardFiles, on => Save(() =>
                    {
                        policy.AllowClipboardFiles = on;
                        hub.UpdatePeerPolicy(policy);
                    }))));
                }
            }
        }
    }

    private void RenderKvmTab(InterconnectHub hub, EngineSnapshotDto snap)
    {
        _kvmPrompts.Clear();
        InterconnectUi.AppendCapabilityRequests(_kvmPrompts, Host, Window, "kvm");

        var desktopPeers = snap.Peers
            .Where(x => x.Trusted && x.Policy != null && x.Platform.ToLowerInvariant() is not ("ios" or "android"))
            .ToArray();

        UpdateTopology(desktopPeers);

        _kvmDevices.Clear();
        if (desktopPeers.Length == 0)
            _kvmDevices.Add(new UiEmptyRow("暂无已信任的桌面设备", new UiButton("前往设备列表", () => SelectSubTab(0))));
        else
        {
            foreach (var peer in desktopPeers)
            {
                var p = peer;
                var policy = p.Policy!;
                byte curSide = (byte)Math.Clamp((int)policy.KvmSide, 0, 3);
                bool conflict = policy.AllowKvm && desktopPeers.Any(o => o.DeviceId != p.DeviceId && o.Policy is { AllowKvm: true } && Math.Clamp((int)o.Policy.KvmSide, 0, 3) == curSide);

                var edgeBox = new UiChoice(InterconnectUi.EdgeLabels, curSide, idx => Save(() => { policy.KvmSide = (byte)idx; hub.UpdatePeerPolicy(policy); }), width: 92f) { Enabled = policy.AllowKvm };
                var toggle = new UiToggle(policy.AllowKvm, on => Save(() => { policy.AllowKvm = on; hub.UpdatePeerPolicy(policy); }));
                var rightItems = new List<UiElement>();

                if (policy.AllowKvm && p.RemoteCapabilities is { TrustsUs: true, KvmReady: true } rc)
                {
                    var expected = PeerSnapshotDto.OppositeEdge((ScreenEdge)Math.Clamp((int)rc.KvmSideForUs, 0, 3));
                    if ((ScreenEdge)curSide != expected)
                        rightItems.Add(new UiButton($"对齐{InterconnectUi.EdgeLabels[(int)expected]}", () => Save(() => { policy.KvmSide = (byte)expected; hub.UpdatePeerPolicy(policy); })));
                }
                else if (policy.AllowKvm && p.Connected && !p.RemoteRevokedTrust && p.RemoteCapabilities is { TrustsUs: true, KvmReady: false })
                {
                    rightItems.Add(InterconnectUi.NudgeButton(Host, Window, p.DeviceId, p.DisplayName, "kvm"));
                }
                rightItems.Add(edgeBox);
                rightItems.Add(toggle);

                _kvmDevices.Add(new UiRow(p.DisplayName, hub.DescribeKvmPeerStatus(p, conflict), new UiInline(rightItems.ToArray()), showSubtext: true));
                if (policy.AllowKvm)
                {
                    if (p.Platform.Equals("macos", StringComparison.OrdinalIgnoreCase))
                        _kvmDevices.Add(new UiSubRow("互换 Ctrl 与 Cmd", new UiToggle(policy.SwapCtrlCmd, on => Save(() => { policy.SwapCtrlCmd = on; hub.UpdatePeerPolicy(policy); }))));
                    _kvmDevices.Add(new UiSubRow("反转滚轮方向", new UiToggle(policy.InvertScroll, on => Save(() => { policy.InvertScroll = on; hub.UpdatePeerPolicy(policy); }))));
                }
            }
        }
    }

    private void UpdateTopology(PeerSnapshotDto[] desktopPeers)
    {
        var active = desktopPeers.Where(p => p.Policy is { AllowKvm: true }).ToArray();
        (string, bool, bool) Edge(ScreenEdge side, string fallback)
        {
            var bound = active.Where(p => Math.Clamp((int)p.Policy!.KvmSide, 0, 3) == (int)side).ToArray();
            if (bound.Length == 0) return (fallback, false, false);
            bool ready = Host.KeyMouse.IsEnabled && bound.Any(p => p.IsKvmMutuallyReady);
            string names = string.Join(" / ", bound.Select(p =>
                Host.KeyMouse.IsEnabled && p.IsKvmMutuallyReady ? p.DisplayName :
                !p.Online ? $"{p.DisplayName}(离线)" : $"{p.DisplayName}(待对方开启)"));
            return (names, true, ready);
        }
        _topology.Center = (Host.Interconnect.Settings.DisplayName, true, true);
        _topology.Left = Edge(ScreenEdge.Left, "左侧");
        _topology.Right = Edge(ScreenEdge.Right, "右侧");
        _topology.Top = Edge(ScreenEdge.Top, "上方");
        _topology.Bottom = Edge(ScreenEdge.Bottom, "下方");
    }

    private async Task OpenManualConnectDialogAsync()
    {
        var snap = Host.Interconnect.Snapshot();
        var body = new UiStack { Spacing = 10f };
        if (snap.ListenPort > 0 && snap.LocalAddresses.Count > 0)
            body.Add(new UiText("本机地址：" + string.Join(" / ", snap.LocalAddresses.Select(ip => $"{ip}:{snap.ListenPort}")), 12.5f, muted: true));
        var ipBox = new UiTextBox("", "例如 192.168.1.25 或 192.168.1.25:53319");
        body.Add(ipBox);

        if (await NativeModalDialog.ShowAsync(Window.Handle, "手动输入 IP 连接", body, "连接", "取消", widthLogical: 440f))
        {
            await Window.Run(async () =>
            {
                var peerId = await Host.Interconnect.ProbeManualAsync(ipBox.Text);
                var existing = Host.Interconnect.Snapshot().Peers.FirstOrDefault(p => p.DeviceId == peerId);
                if (existing is { Trusted: true, RemoteRevokedTrust: false })
                    Window.ShowMessage("已重新连接", $"已连接到受信任设备「{existing.DisplayName}」。", true);
                else
                    await ConfirmPairAsync(peerId);
                Refresh();
            });
        }
    }

    private async Task OpenPeerPermissionsDialogAsync(string deviceId, string initialName)
    {
        var body = new UiStack { Spacing = 4f };
        NativeModalDialog? dlgRef = null;

        void Rebuild()
        {
            body.Clear();
            var snap = Host.Interconnect.Snapshot();
            var peer = snap.Peers.FirstOrDefault(p => p.DeviceId == deviceId);
            if (peer?.Policy == null)
            {
                body.Add(new UiText("该设备已不在信任列表中。", 13.5f, muted: true));
                dlgRef?.RequestRepaint();
                return;
            }
            var policy = peer.Policy;
            void Apply(STools.Contracts.IToolService? requiredTool, Action<PeerPolicyDto> edit)
            {
                try { Host.Interconnect.EditPeerPolicy(deviceId, requiredTool, edit); }
                catch { Rebuild(); throw; }
            }
            string connLabel = peer.Connected ? (peer.RttMs is int rtt ? $"已连接 ({rtt} ms)" : "已连接") : peer.Online ? "局域网在线" : "离线";
            string addrPart = !string.IsNullOrWhiteSpace(peer.Endpoint) ? $" · {peer.Endpoint}" : "";
            var metaBanner = new UiBanner { ToneOverride = peer.Connected ? StatusTone.Success : StatusTone.Info };
            metaBanner.Body.Add(new UiText($"{InterconnectUi.PlatformLabel(peer.Platform)} · {connLabel}{addrPart}", 12.5f, muted: true));
            body.Add(metaBanner);

            int fdSel = !policy.AllowFileDrop ? 2 : policy.AutoAcceptFiles ? 0 : 1;
            var fdChoice = new UiChoice(["自动接收", "接收前确认", "禁止"], fdSel, idx => Save(() =>
            {
                Apply(idx == 2 ? null : Host.FileDrop, next =>
                {
                    next.AllowFileDrop = idx != 2;
                    if (idx != 2) next.AutoAcceptFiles = idx == 0;
                });
            }), width: 124f);
            string fdDesc = peer.RemoteCapabilities is { } rcFd
                ? (!rcFd.TrustsUs ? "对方已取消信任" : rcFd.FileDropMode switch { "auto" => "对方：自动接收", "ask" => "对方：接收前确认", _ => "对方：未开启" })
                : (peer.Connected ? "对方：已兼容" : "对方状态将在连接后显示");
            bool needFdNudge = peer.Connected && policy.AllowFileDrop && peer.RemoteCapabilities is { TrustsUs: true, FileDropMode: "off" };
            UiElement fdRight = needFdNudge ? new UiInline(InterconnectUi.NudgeButton(Host, Window, peer.DeviceId, peer.DisplayName, "file_drop"), fdChoice) : fdChoice;
            body.Add(new UiRow("文件投送", fdDesc, fdRight, showSubtext: true));

            int clipSel = !policy.AllowClipboard ? 2 : policy.ClipboardReceiveOnly ? 1 : 0;
            var clipChoice = new UiChoice(["双向同步", "仅接收", "禁止"], clipSel, idx => Save(() =>
            {
                Apply(idx == 2 ? null : Host.ClipboardSync, next =>
                {
                    next.AllowClipboard = idx != 2;
                    if (idx != 2) next.ClipboardReceiveOnly = idx == 1;
                });
            }), width: 124f);
            string clipDesc = peer.IsClipboardDeadlockedReceiveOnly ? "冲突：双方均设为仅接收"
                : peer.RemoteCapabilities is { } rcClip
                    ? (!rcClip.TrustsUs ? "对方已取消信任" : rcClip.ClipboardMode switch { "bidirectional" => "对方：双向同步", "receive_only" => "对方：仅接收", _ => "对方：未开启" })
                    : (peer.Connected ? "对方：已兼容" : "对方状态将在连接后显示");
            bool needClipNudge = peer.Connected && policy.AllowClipboard && peer.RemoteCapabilities is { TrustsUs: true, ClipboardMode: "off" };
            UiElement clipRight = needClipNudge ? new UiInline(InterconnectUi.NudgeButton(Host, Window, peer.DeviceId, peer.DisplayName, "clipboard"), clipChoice) : clipChoice;
            body.Add(new UiRow("同步剪贴", clipDesc, clipRight, showSubtext: true));

            if (policy.AllowClipboard)
            {
                body.Add(new UiSubRow("允许同步复制的文件", new UiToggle(policy.AllowClipboardFiles, on => Save(() =>
                {
                    Apply(null, next => next.AllowClipboardFiles = on);
                }))));
            }

            bool isMobile = peer.Platform.ToLowerInvariant() is "ios" or "android";
            if (!isMobile)
            {
                var sideChoice = new UiChoice(InterconnectUi.EdgeLabels, Math.Clamp((int)policy.KvmSide, 0, 3), idx => Save(() =>
                {
                    Apply(null, next => next.KvmSide = (byte)idx);
                }), width: 80f) { Enabled = policy.AllowKvm };
                var kvmToggle = new UiToggle(policy.AllowKvm, on => Save(() =>
                {
                    Apply(on ? Host.KeyMouse : null, next => next.AllowKvm = on);
                }));
                string kvmDesc = peer.RemoteCapabilities is { } rcKvm
                    ? (!rcKvm.TrustsUs ? "对方已取消信任" : rcKvm.KvmReady ? $"对方：已就绪（本机在其{InterconnectUi.EdgeLabels[Math.Clamp((int)rcKvm.KvmSideForUs, 0, 3)]}）" : "对方：未开启")
                    : (peer.Connected ? "对方：已兼容" : "对方状态将在连接后显示");
                bool needKvmNudge = peer.Connected && policy.AllowKvm && peer.RemoteCapabilities is { TrustsUs: true, KvmReady: false };
                UiElement kvmRight = needKvmNudge
                    ? new UiInline(InterconnectUi.NudgeButton(Host, Window, peer.DeviceId, peer.DisplayName, "kvm"), sideChoice, kvmToggle)
                    : new UiInline(sideChoice, kvmToggle);
                body.Add(new UiRow("键鼠共享", kvmDesc, kvmRight, showSubtext: true));
            }
            dlgRef?.RequestRepaint();
        }

        Rebuild();
        Action liveHandler = () => Host.Dispatcher.BeginInvoke(Rebuild);
        Host.Interconnect.Changed += liveHandler;
        try
        {
            await NativeModalDialog.ShowAsync(Window.Handle, $"设备权限 · {initialName}", body, primaryText: null, closeText: "完成", widthLogical: 500f, onCreated: d => dlgRef = d);
        }
        finally { Host.Interconnect.Changed -= liveHandler; }
    }

    private async Task ConfirmPairAsync(string peerId)
    {
        var (session, code) = await Host.Interconnect.BeginPairAsync(peerId);
        bool accepted = await Window.Confirm("设备配对", $"请比对两台设备的配对码：{code}。两端一致后确认信任。");
        Host.Interconnect.RespondPair(session, accepted);
    }

    private async Task PickAndSendFilesAsync(PeerSnapshotDto peer)
    {
        if (!Host.FileDrop.IsEnabled && !Host.Tools.SetEnabled("FileDrop", true)) return;
        var files = NativeFileDialogs.PickMultipleFiles(Window.Handle, $"选择文件发送给 {peer.DisplayName}");
        if (files.Length == 0) return;
        await Host.Links.SendFilesBackgroundAsync(peer.DeviceId, peer.DisplayName, files);
    }

    private async Task PickAndSendFolderAsync(PeerSnapshotDto peer)
    {
        if (!Host.FileDrop.IsEnabled && !Host.Tools.SetEnabled("FileDrop", true)) return;
        string? folder = NativeFileDialogs.PickSingleFolder(Window.Handle, $"选择文件夹发送给 {peer.DisplayName}");
        if (string.IsNullOrEmpty(folder)) return;
        await Host.Links.SendFilesBackgroundAsync(peer.DeviceId, peer.DisplayName, [folder]);
    }
}
