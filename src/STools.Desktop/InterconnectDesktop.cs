using STools.Application;
using STools.Contracts;
using STools.Desktop.Ui;
using STools.Features.Interconnect;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>Adapts the interconnect tools to Windows shell commands, notifications, pages and tray actions.</summary>
internal sealed class InterconnectDesktop : IDisposable
{
    private readonly AppHost _host;
    private readonly KvmStatusOverlay _kvmStatusOverlay = new();
    private FileDropCommandPipe? _commandPipe;
    internal InterconnectHub Hub { get; }

    internal event Action? StatusChanged
    {
        add => Hub.Changed += value;
        remove => Hub.Changed -= value;
    }

    internal InterconnectDesktop(AppHost host)
    {
        _host = host;
        var shellMenu = AppPaths.UsesDefaultDataRoot && Environment.ProcessPath is { Length: > 0 } exePath &&
                        exePath.EndsWith("STools.exe", StringComparison.OrdinalIgnoreCase)
            ? new FileDropShellMenu(exePath)
            : null;

        Hub = new InterconnectHub(
            _host.Tools.Paths,
            _host.Tools.Secrets,
            _host.Dispatcher,
            _host.Tools.Hub,
            (title, msg) => _host.NotifyUser(title, msg, true),
            isExcludedProcess: _host.Clipboard.IsProcessExcluded,
            shellMenu: shellMenu,
            enableToolCallback: key => _host.Tools.SetEnabled(key, true));
        Hub.PairPromptReceived += prompt =>
        {
            if (prompt.Incoming)
                _host.NotifyUser("设备连接请求", $"「{prompt.PeerName}」请求连接，配对码：{prompt.VerificationCode}（点击查看或右键托盘确认）",
                    true, () => _host.Dispatcher.BeginInvoke(() => _host.ShowMain("Devices")), forceSystemNotification: true);
        };
        Hub.RichNotification += (title, msg, ok, revealPath) =>
        {
            Action? click = !string.IsNullOrWhiteSpace(revealPath)
                ? () => RevealInExplorer(revealPath)
                : null;
            _host.NotifyUser(title, msg, ok, click, forceSystemNotification: true);
        };
        Hub.TransferTooltipChanged += _ => UpdateTrayTooltip();
        Hub.Changed += UpdateTrayTooltip;
        Hub.KvmRemoteStatusChanged += _kvmStatusOverlay.Update;
        _host.Tools.Hub.SystemResumed += Resume;
    }

    private void Resume()
    {
        Hub.SyncCoreLifecycle();
        Hub.RefreshNetwork();
    }

    internal void Register()
    {
        _host.RegisterPage("Devices", w => new InterconnectHubPage(_host, w));
        _host.RegisterTool(Hub.FileDrop, w => new InterconnectHubPage(_host, w));
        _host.RegisterTool(Hub.ClipboardSync, w => new InterconnectHubPage(_host, w));
        _host.RegisterTool(Hub.KeyMouse, w => new InterconnectHubPage(_host, w),
            new ToolAction("kvm.return-local", Hub.KeyMouse.Key, "键鼠回到本机", AppHost.Sync(Hub.ReturnLocalKvm),
                new(() => Hub.Settings.KvmReturnShortcut, value => UpdateKeyMouseShortcut(true, value)),
                InSearch: true),
            new ToolAction("kvm.switch-peer", Hub.KeyMouse.Key, "切换控制另一台电脑", AppHost.Sync(Hub.SwitchPeerKvm),
                new(() => Hub.Settings.KvmSwitchShortcut, value => UpdateKeyMouseShortcut(false, value)),
                InSearch: true));
        // Cross-module File Targets registered into HostHub CommandRegistry (including dynamic cascading peer targets)
        _host.Actions.RegisterFileTarget(new FileTargetCommand(
            "slink.send-files",
            Hub.FileDrop.Key,
            "STools 文件投送",
            "\uE898",
            () => Hub.Snapshot().Peers.Any(p => p.CanSendFilesNow),
            async (paths, _) =>
            {
                if (!Hub.FileDrop.IsEnabled && !_host.Tools.SetEnabled(Hub.FileDrop.Key, true)) return;
                var onlinePeers = Hub.Snapshot().Peers
                    .Where(p => p.CanSendFilesNow)
                    .ToArray();
                if (onlinePeers.Length == 0)
                {
                    _host.NotifyUser("文件投送", "当前没有在线且已开放接收的设备。", false, forceSystemNotification: true);
                    return;
                }
                await SendFilesBackgroundAsync(onlinePeers[0].DeviceId, onlinePeers[0].DisplayName, paths);
            },
            ResolveSubItems: () => Hub.Snapshot().Peers
                .Where(p => p.Online && (!p.Trusted || p.Policy?.AllowFileDrop == true))
                .OrderByDescending(p => p.Trusted)
                .ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(p => new FileTargetSubItem(
                    p.DeviceId,
                    p.Trusted ? p.DisplayName : $"{p.DisplayName}（附近临时）",
                    (paths, _) => SendFilesBackgroundAsync(p.DeviceId, p.DisplayName, paths)))
                .ToArray()));
    }

    internal void StartShellCommands()
    {
        // Start command pipe BEFORE _host.Tools.StartConfigured() so Explorer multi-select cold-start never misses secondary files
        _commandPipe = new FileDropCommandPipe(
            FileDropCommandPipe.PipeNameForSettings(_host.Tools.Paths.SettingsDirectory),
            (action, peerId, paths) => _host.Dispatcher.BeginInvoke(() => _ = HandleShellFileDropBatchAsync(action, peerId, paths)));
        if (Program.InitialShellCommand is { } initialCmd)
            _commandPipe.Enqueue(initialCmd);
    }

    internal void StopShellCommands()
    {
        _commandPipe?.Dispose();
        _commandPipe = null;
    }

    internal void AddTrayItems(List<TrayMenuEntry> items)
    {
        if (Hub.LatestPairPrompt is { Incoming: true } pair)
        {
            items.Add(new($"信任「{pair.PeerName}」（配对码 {pair.VerificationCode}）",
                () => _host.Dispatcher.BeginInvoke(() =>
                {
                    try { Hub.RespondPair(pair.SessionId, true); }
                    catch (Exception ex) { _host.NotifyUser("设备配对", ex.Message, false, forceSystemNotification: true); }
                })));
            items.Add(new($"拒绝「{pair.PeerName}」连接请求",
                () => _host.Dispatcher.BeginInvoke(() =>
                {
                    try { Hub.RespondPair(pair.SessionId, false); }
                    catch { }
                })));
            items.Add(new(null));
        }

        if (Hub.LatestCapabilityRequest is { } capReq)
        {
            string featLabel = CapabilityRequestPromptInfo.FeatureLabel(capReq.Feature);
            items.Add(new($"同意「{capReq.PeerName}」开启{featLabel}",
                () => _host.Dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        Hub.AcceptCapabilityRequest(capReq.PeerId, capReq.Feature);
                        _host.NotifyUser("设备互联", $"已对「{capReq.PeerName}」开启{featLabel}。", true, forceSystemNotification: true);
                    }
                    catch (Exception ex)
                    {
                        _host.NotifyUser("设备互联", ex.Message, false, forceSystemNotification: true);
                    }
                })));
            items.Add(new($"忽略「{capReq.PeerName}」的权限请求",
                () => _host.Dispatcher.BeginInvoke(() => Hub.DismissCapabilityRequest(capReq.PeerId, capReq.Feature))));
            items.Add(new(null));
        }

        if (Hub.LatestIncomingDropPrompt is { } drop)
        {
            int count = Math.Max(drop.TotalItems, drop.FileNames.Count);
            string preview = drop.FileNames.Count > 0 ? drop.FileNames[0] : "文件";
            if (count > 1) preview += $" 等 {count} 项";
            items.Add(new($"接收来自「{drop.PeerName}」：{preview} ({InterconnectHub.FormatBytes(drop.TotalBytes)})",
                () => _host.Dispatcher.BeginInvoke(() => _ = RespondFromTrayAsync(drop.TransferId, true))));
            items.Add(new($"拒绝来自「{drop.PeerName}」的投送",
                () => _host.Dispatcher.BeginInvoke(() => _ = RespondFromTrayAsync(drop.TransferId, false))));
            items.Add(new(null));
        }

        if (Hub.LatestRemoteFileOffer is { } offer)
        {
            items.Add(new($"拉取「{offer.PeerName}」的复制文件 ({InterconnectHub.FormatBytes(offer.TotalBytes)})",
                () => _host.Dispatcher.BeginInvoke(() => _ = PullRemoteClipboardFromTrayAsync(offer.OfferId))));
            items.Add(new(null));
        }

        if (Hub.FileDrop.IsEnabled)
        {
            if (Hub.PublicDiscoverActive)
            {
                items.Add(new($"关闭临时公开接收（剩 {Hub.PublicDiscoverRemainingMinutes} 分钟）",
                    () => _host.Dispatcher.BeginInvoke(() =>
                    {
                        Hub.EnablePublicDiscoverForMinutes(0);
                        _host.NotifyUser("文件投送", "已关闭临时公开接收。", true, forceSystemNotification: true);
                    })));
            }
            else
            {
                items.Add(new("临时公开接收 10 分钟",
                    () => _host.Dispatcher.BeginInvoke(() =>
                    {
                        Hub.EnablePublicDiscoverForMinutes(10);
                        _host.NotifyUser("文件投送", "已开启临时公开接收 10 分钟，收到文件后可在托盘右键确认。", true, forceSystemNotification: true);
                    })));
            }
            items.Add(new(null));
        }
    }

    private void UpdateTrayTooltip()
    {
        if (_host.Exiting) return;
        if (!string.IsNullOrEmpty(Hub.ActiveTransferTooltip))
        {
            _host.SetTrayTooltip(Hub.ActiveTransferTooltip);
            return;
        }
        var snap = Hub.Snapshot();
        int onlineCount = snap.Peers.Count(p => p.Trusted && p.Online);
        _host.SetTrayTooltip(onlineCount > 0 ? $"STools · {onlineCount} 台设备在线" : "STools · SinE");
    }

    private static void RevealInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(path))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    public async Task SendFilesBackgroundAsync(string peerId, string peerName, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        if (!Hub.FileDrop.IsEnabled && !_host.Tools.SetEnabled(Hub.FileDrop.Key, true))
        {
            _host.NotifyUser("文件投送", "未能启动文件投送服务。", false, forceSystemNotification: true);
            return;
        }
        try
        {
            await Hub.SendFilesAsync(peerId, paths);
        }
        catch (Exception ex)
        {
            _host.NotifyUser("文件投送失败", $"发给「{peerName}」未成功：{ex.Message}", false, forceSystemNotification: true);
        }
    }

    private void UpdateKeyMouseShortcut(bool isReturnLocal, string value)
    {
        var previous = isReturnLocal ? Hub.Settings.KvmReturnShortcut : Hub.Settings.KvmSwitchShortcut;
        if (isReturnLocal) Hub.Settings.KvmReturnShortcut = value;
        else Hub.Settings.KvmSwitchShortcut = value;
        try
        {
            Hub.KeyMouse.RebindHotkeys();
            Hub.SaveSettings();
        }
        catch
        {
            if (isReturnLocal) Hub.Settings.KvmReturnShortcut = previous;
            else Hub.Settings.KvmSwitchShortcut = previous;
            try { Hub.KeyMouse.RebindHotkeys(); } catch { }
            throw;
        }
    }

    private async Task RespondFromTrayAsync(string transferId, bool accepted)
    {
        try { await Hub.RespondFileDropAsync(transferId, accepted); }
        catch (Exception ex) { _host.NotifyUser("文件投送", ex.Message, false, forceSystemNotification: true); }
    }

    private async Task PullRemoteClipboardFromTrayAsync(string offerId)
    {
        try
        {
            await Hub.PullOfferedClipboardFilesAsync(offerId);
        }
        catch (Exception ex)
        {
            _host.NotifyUser("同步剪贴", ex.Message, false, forceSystemNotification: true);
        }
    }

    private async Task HandleShellFileDropBatchAsync(string action, string peerId, IReadOnlyList<string> paths)
    {
        if (_host.Exiting) return;
        var validPaths = paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (validPaths.Length == 0) return;

        if (action == FileDropCommandPipe.ActionPick || string.IsNullOrWhiteSpace(peerId))
        {
            _host.NotifyUser("文件投送", "当前暂无在线设备，请确认对方设备已启动 STools。", false, forceSystemNotification: true);
            return;
        }

        if (!Hub.FileDrop.IsEnabled && !_host.Tools.SetEnabled(Hub.FileDrop.Key, true))
        {
            _host.NotifyUser("文件投送失败", "未能启动文件投送服务，请检查设置或防火墙。", false, forceSystemNotification: true);
            return;
        }

        Hub.RefreshNetwork();
        PeerSnapshotDto? target = null;
        for (int attempt = 0; attempt < 50; attempt++)
        {
            var snap = Hub.Snapshot();
            target = snap.Peers.FirstOrDefault(p => p.DeviceId == peerId);
            if (target is { Online: true }) break;
            await Task.Delay(100);
        }

        string peerName = target?.DisplayName is { Length: > 0 } n ? n : "目标设备";
        if (target is not { Online: true })
        {
            _host.NotifyUser("文件投送失败", $"「{peerName}」当前离线或未在同一局域网。", false, forceSystemNotification: true);
            return;
        }
        await SendFilesBackgroundAsync(peerId, peerName, validPaths);
    }

    internal string DeviceSummary()
    {
        var peers = Hub.Snapshot().Peers;
        int trusted = peers.Count(p => p.Trusted);
        int online = peers.Count(p => p.Trusted && p.Online);
        return trusted == 0 ? "未配对" : online > 0 ? $"{online} 台在线" : $"{trusted} 台已信任";
    }

    internal bool HasAlert(string key) => key switch
    {
        "Devices" => Hub.LatestPairPrompt?.Incoming == true,
        "FileDrop" => Hub.LatestIncomingDropPrompt != null,
        _ => false
    };

    public void Dispose()
    {
        _host.Tools.Hub.SystemResumed -= Resume;
        StopShellCommands();
        Hub.Dispose();
        _kvmStatusOverlay.Dispose();
    }
}
