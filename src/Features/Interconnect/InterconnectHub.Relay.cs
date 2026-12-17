using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.Interconnect;

public sealed partial class InterconnectHub
{
    internal Action<KvmWindowsHook> StartKvmHook { get; init; } = static hook => hook.Start();
    internal Func<Action, WindowsClipboard.Listener> CreateClipboardListener { get; init; } = static changed => new(changed);

    private KvmWindowsHook CreateKvmHook()
    {
        var hook = new KvmWindowsHook(
            _sharedState,
            (peer, op, edge, ratio) => WithHandle(h => SLinkNative.slink_kvm_edge(h, peer, op, edge, ratio)),
            (peer, dx, dy) => WithHandle(h => SLinkNative.slink_kvm_pointer_move(h, peer, dx, dy)),
            (peer, btn, down) => WithHandle(h => SLinkNative.slink_kvm_pointer_button(h, peer, btn, down ? (byte)1 : (byte)0)),
            (peer, dx, dy) => WithHandle(h => SLinkNative.slink_kvm_scroll(h, peer, dx, dy, 0)),
            (peer, hid, down) => WithHandle(h => SLinkNative.slink_kvm_key(h, peer, hid, down ? (byte)1 : (byte)0)),
            onControlStateChanged: OnKvmControlStateChanged,
            resetSessions: () => WithHandle(SLinkNative.slink_reset_kvm));
        try { StartKvmHook(hook); return hook; }
        catch { hook.Dispose(); throw; }
    }

    private void SyncHooks()
    {
        if (!_enableOsHooks) return;
        // 1. Clipboard listener: mounted ONLY when ClipboardSync is enabled
        if (ClipboardSync.IsEnabled)
        {
            try { _clipboardListener ??= CreateClipboardListener(OnLocalClipboardUpdated); }
            catch
            {
                // Undo the clipboard capability already sent to the native core.
                ClipboardSync.Disable();
                throw;
            }
        }
        else
        {
            _clipboardListener?.Dispose();
            _clipboardListener = null;
        }

        // 2. Low-level KVM hooks: mounted ONLY when KeyMouse is enabled AND at least one trusted peer allows KVM
        bool needKvmHook = KeyMouse.IsEnabled && Settings.TrustedPeers.Any(p => p.AllowKvm);
        if (needKvmHook)
        {
            if (_kvmHook == null)
            {
                try { _kvmHook = CreateKvmHook(); }
                catch
                {
                    // The native config may already advertise KVM. Withdraw it before returning the failure.
                    KeyMouse.Disable();
                    throw;
                }
            }
            _kvmHook.BlockWhileDragging = Settings.KvmBlockWhileDragging;
            _kvmHook.EdgeCornerGuard = Settings.KvmEdgeGuard;
            try { _kvmHook.ReturnLocalChord = HotkeyChord.Parse(Settings.KvmReturnShortcut); }
            catch { /* keep default chord */ }
            try { _kvmHook.SwitchPeerChord = HotkeyChord.Parse(Settings.KvmSwitchShortcut); }
            catch { /* keep default chord */ }
            RefreshKvmTargets();
        }
        else
        {
            _kvmHook?.Dispose();
            _kvmHook = null;
            KvmRemoteStatusChanged?.Invoke(null);
        }
    }

    private long _kvmStatusVersion;

    private void OnKvmControlStateChanged(string? controllingPeerId, ScreenEdge side)
    {
        long version = Interlocked.Increment(ref _kvmStatusVersion);
        // The input callback may run inside Rust. Post from outside that stack even for
        // an inline dispatcher, and discard obsolete overlays during a rapid handoff.
        ThreadPool.QueueUserWorkItem(_ => _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || version != Interlocked.Read(ref _kvmStatusVersion)) return;
            if (string.IsNullOrEmpty(controllingPeerId) || !KeyMouse.IsEnabled)
            {
                KvmRemoteStatusChanged?.Invoke(null);
                return;
            }
            string peerName = Settings.TrustedPeers.FirstOrDefault(p => p.DeviceId == controllingPeerId)?.DisplayName
                ?? Snapshot().Peers.FirstOrDefault(p => p.DeviceId == controllingPeerId)?.DisplayName
                ?? "远端电脑";
            KvmRemoteStatusChanged?.Invoke(new KvmRemoteStatus(peerName, side, Settings.KvmReturnShortcut));
        }));
    }

    private void UpdateClipboardTargetCache(EngineSnapshotDto? snap = null)
    {
        if (!ClipboardSync.IsEnabled)
        {
            _hasClipboardSendTargets = false;
            return;
        }
        var current = snap ?? Snapshot();
        _hasClipboardSendTargets = current.Peers.Any(p =>
            p.Connected &&
            !p.RemoteRevokedTrust &&
            p.Policy is { AllowClipboard: true, ClipboardReceiveOnly: false } &&
            (p.RemoteCapabilities == null || (p.RemoteCapabilities.TrustsUs && p.RemoteCapabilities.ClipboardMode != "off")));
    }

    private void RefreshKvmTargets(EngineSnapshotDto? snap = null)
    {
        var hook = _kvmHook;
        if (hook == null) return;
        var current = snap ?? Snapshot();
        // STRICT BILATERAL GATE: Only arm screen-edge capture when the remote peer ALSO has KVM ready for us!
        // The hook maps one outbound target per edge while keeping all eligible inbound peers.
        var targets = new List<(string DeviceId, ScreenEdge Side)>();
        foreach (var peer in current.Peers)
        {
            if (!peer.IsKvmMutuallyReady || peer.Policy == null) continue;
            var side = (ScreenEdge)Math.Clamp((int)peer.Policy.KvmSide, 0, 3);
            targets.Add((peer.DeviceId, side));
        }
        hook.UpdateActiveTargets(targets);
    }

    private void OnLocalClipboardUpdated()
    {
        if (!ClipboardSync.IsEnabled || _disposed) return;
        uint seq = WindowsClipboard.SequenceNumber;
        if (seq == _lastClipboardSeq) return;
        _lastClipboardSeq = seq;

        if (!_hasClipboardSendTargets) return;

        try
        {
            var content = WindowsClipboard.Capture(seq, true, Settings.ClipboardSyncFiles, Settings.ClipboardSyncText,
                Settings.ClipboardSyncImages, 512 * 1024, Math.Clamp(Settings.ClipboardMaxMb, 1, 200) * 1024 * 1024,
                () =>
                {
                    if (_isExcludedProcess == null) return "";
                    var foreground = QueryForegroundProcessName();
                    var owner = QueryClipboardOwnerProcessName();
                    // The policy may deny all captures when its settings could not be read.
                    return _isExcludedProcess(foreground)
                        || (owner.Length > 0 && _isExcludedProcess(owner)) ? null : "";
                });
            if (content?.Files is { } files)
            {
                var fp = ComputeFingerprint("files:" + string.Join("|", files));
                if (_sharedState.TryConsumeRemoteClipboardOrigin(fp, out _)) return;
                var pathsJson = JsonSerializer.Serialize(files, InterconnectWireJson.Default.IReadOnlyListString);
                _ = Task.Run(() => WithHandle(h =>
                {
                    var res = SLinkNative.slink_offer_clipboard_files(h, pathsJson);
                    SLinkNative.slink_string_free(res);
                }));
            }
            else if (content?.Text is { } text)
            {
                var fp = ComputeFingerprint(text);
                if (!_sharedState.TryConsumeRemoteClipboardOrigin(fp, out _))
                    _ = Task.Run(() => WithHandle(h => SLinkNative.slink_push_clipboard_text(h, fp, text)));
            }
            else if (content?.Png is { } png)
            {
                _ = Task.Run(() =>
                {
                    var fp = Convert.ToHexString(SHA256.HashData(png));
                    if (!_sharedState.TryConsumeRemoteClipboardOrigin(fp, out _))
                        WithHandle(h => SLinkNative.slink_push_clipboard_png(h, fp, png, (uint)png.Length));
                });
            }
        }
        catch (Exception ex)
        {
            Logger.For("Interconnect").Warn("读取本机剪贴板同步失败：" + ex.Message);
        }
    }

    private void OnCoreInput(nint peerIdPtr, byte opcode, int a, int b, float ratio, byte flags, nint userData)
    {
        try
        {
            var peerId = Marshal.PtrToStringUTF8(peerIdPtr) ?? "";
            _kvmHook?.HandleIncoming(peerId, opcode, a, b, ratio, flags);
        }
        catch (Exception ex) { Logger.For("Interconnect").Error("处理键鼠输入失败", ex); }
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<(string Json, long Version)> _events = new();
    private int _drainScheduled;
    private const string StateChangedEvent = "{\"event\":\"state_changed\"}";
    private int _stateQueued;

    private void OnCoreEvent(nint jsonPtr, nint userData)
    {
        try
        {
            long version = Interlocked.Read(ref _clipboardPolicyVersion);
            if (Marshal.PtrToStringUTF8(jsonPtr) is not { Length: > 0 } json) return;
            if (json == StateChangedEvent && Interlocked.Exchange(ref _stateQueued, 1) != 0) return;
            _events.Enqueue((json, version));
            ScheduleEventDrain();
        }
        catch (Exception ex) { Logger.For("Interconnect").Error("接收互联事件失败", ex); }
    }

    private void ScheduleEventDrain()
    {
        if (Interlocked.Exchange(ref _drainScheduled, 1) != 0) return;
        // A dispatcher may run inline. Leave the native callback stack before invoking any host code.
        ThreadPool.QueueUserWorkItem(_ => _dispatcher.BeginInvoke(DrainEvents));
    }

    private void DrainEvents()
    {
        try
        {
            for (int i = 0; i < 64 && _events.TryDequeue(out var item); i++)
            {
                if (item.Json == StateChangedEvent) Volatile.Write(ref _stateQueued, 0);
                try { ProcessEventOnUi(item.Json, item.Version); }
                catch (Exception ex) { Logger.For("Interconnect").Error("处理互联事件失败", ex); }
            }
        }
        finally
        {
            Volatile.Write(ref _drainScheduled, 0);
            if (!_events.IsEmpty) ScheduleEventDrain();
        }
    }

    private void ProcessEventOnUi(string json, long clipboardVersion)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var kind = root.TryGetProperty("event", out var evProp) ? evProp.GetString() : null;
        if (_disposed)
        {
            if (kind == "clipboard_image_received" && root.TryGetProperty("png_path", out var path)
                && path.ValueKind == JsonValueKind.String)
                DeleteCachedImage(OwnedImagePath(path.GetString()));
            return;
        }
        switch (kind)
        {
            case "state_changed":
                var snap = Snapshot();
                SyncTrustedNamesFromSnapshot(snap);
                UpdateClipboardTargetCache(snap);
                if (!snap.Peers.Any(p => p.Connected))
                {
                    lock (_activeTransfers) _activeTransfers.Clear();
                    SetTransferTooltip(null);
                }
                RefreshKvmTargets(snap);
                SyncShellMenu();
                Changed?.Invoke();
                break;

            case "pair_prompt":
                var prompt = new PairPromptInfo(
                    root.GetProperty("session_id").GetString() ?? "",
                    root.GetProperty("peer_id").GetString() ?? "",
                    root.GetProperty("peer_name").GetString() ?? "",
                    root.GetProperty("platform").GetString() ?? "",
                    root.GetProperty("verification_code").GetString() ?? "",
                    root.GetProperty("incoming").GetBoolean());
                LatestPairPrompt = prompt;
                if (prompt.Incoming && PairPromptReceived == null)
                    _notify("设备连接请求", $"「{prompt.PeerName}」请求连接，核验码：{prompt.VerificationCode}");
                PairPromptReceived?.Invoke(prompt);
                Changed?.Invoke();
                break;

            case "pair_completed":
                string completedSession = root.GetProperty("session_id").GetString() ?? "";
                if (LatestPairPrompt?.SessionId == completedSession) LatestPairPrompt = null;
                bool accepted = root.GetProperty("accepted").GetBoolean();
                string peerName = root.GetProperty("peer_name").GetString() ?? "设备";
                if (accepted)
                {
                    string completedId = root.GetProperty("peer_id").GetString() ?? "";
                    if (PersistCompletedPair(completedId, completedSession))
                        _notify("设备已信任", $"已与「{peerName}」建立互信连接。");
                }
                else
                {
                    lock (_gate)
                    {
                        _approvedPairSessions.Remove(completedSession);
                    }
                }
                var pairSnap = Snapshot();
                UpdateClipboardTargetCache(pairSnap);
                RefreshKvmTargets(pairSnap);
                SyncShellMenu();
                Changed?.Invoke();
                break;

            case "capability_requested":
                var reqPeerId = root.GetProperty("peer_id").GetString() ?? "";
                var reqPeerName = root.GetProperty("peer_name").GetString() ?? "受信任设备";
                var reqFeature = root.GetProperty("feature").GetString() ?? "";
                if (reqPeerId.Length > 0 && reqFeature.Length > 0)
                {
                    var reqInfo = new CapabilityRequestPromptInfo(reqPeerId, reqPeerName, reqFeature, DateTimeOffset.Now);
                    lock (_capRequestQueue)
                    {
                        _capRequestQueue.RemoveAll(x => x.PeerId == reqPeerId && x.Feature == reqFeature);
                        _capRequestQueue.Insert(0, reqInfo);
                        if (_capRequestQueue.Count > 8) _capRequestQueue.RemoveAt(_capRequestQueue.Count - 1);
                    }
                    string featLabel = CapabilityRequestPromptInfo.FeatureLabel(reqFeature);
                    EmitNotification("互联权限请求",
                        $"「{reqPeerName}」希望与本机开启「{featLabel}」，右键托盘或在设置中即可一键同意。",
                        true, null);
                    CapabilityRequestReceived?.Invoke(reqInfo);
                    Changed?.Invoke();
                }
                break;

            case "trust_revoked":
                var revName = root.GetProperty("peer_name").GetString() ?? "对端设备";
                EmitNotification("设备互联", $"「{revName}」已取消对本机的信任连接。", false, null);
                var revSnap = Snapshot();
                UpdateClipboardTargetCache(revSnap);
                RefreshKvmTargets(revSnap);
                SyncShellMenu();
                Changed?.Invoke();
                break;

            case "incoming_drop_prompt":
                var fileNames = root.GetProperty("file_names").EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
                int totalItems = root.TryGetProperty("total_items", out var itemsProp) && itemsProp.TryGetInt32(out var ti) && ti > 0
                    ? ti
                    : Math.Max(1, fileNames.Length);
                var dropPrompt = new IncomingDropPromptInfo(
                    root.GetProperty("transfer_id").GetString() ?? "",
                    root.GetProperty("peer_id").GetString() ?? "",
                    root.GetProperty("peer_name").GetString() ?? "未知设备",
                    fileNames,
                    (long)root.GetProperty("total_bytes").GetUInt64(),
                    root.TryGetProperty("trusted", out var trProp) && trProp.GetBoolean(),
                    totalItems);
                lock (_incomingDropQueue)
                {
                    _incomingDropQueue.RemoveAll(x => x.TransferId == dropPrompt.TransferId);
                    _incomingDropQueue.Add(dropPrompt);
                }
                EmitNotification("文件投送请求",
                    $"「{dropPrompt.PeerName}」想发送 {totalItems} 个项目（{FormatBytes(dropPrompt.TotalBytes)}），右键托盘即可接收或拒绝。",
                    true, null);
                IncomingDropPromptReceived?.Invoke(dropPrompt);
                Changed?.Invoke();
                break;

            case "incoming_drop_closed":
                var closedId = root.GetProperty("transfer_id").GetString() ?? "";
                RemoveIncomingDropPrompt(closedId);
                RemoveActiveTransfer(closedId);
                if (ActiveTransfers.Count == 0) SetTransferTooltip(null);
                Changed?.Invoke();
                break;

            case "transfer_progress":
                var progTid = root.GetProperty("transfer_id").GetString() ?? "";
                var progPeerId = root.GetProperty("peer_id").GetString() ?? "";
                var progPeerName = root.TryGetProperty("peer_name", out var pnProp) ? pnProp.GetString() ?? "设备" : "设备";
                var progTitle = root.TryGetProperty("title", out var ptProp) ? ptProp.GetString() ?? "文件" : "文件";
                int progItems = root.TryGetProperty("total_items", out var piProp) && piProp.TryGetInt32(out var piv) ? piv : 1;
                ulong sent = root.GetProperty("sent_bytes").GetUInt64();
                ulong total = Math.Max(1UL, root.GetProperty("total_bytes").GetUInt64());
                bool sending = root.GetProperty("sending").GetBoolean();
                int pct = (int)Math.Min(100UL, sent * 100 / total);

                double speedBps;
                lock (_activeTransfers)
                {
                    if (!_activeTransfers.TryGetValue(progTid, out var tracker))
                    {
                        tracker = new TransferSpeedTracker(progTid, progPeerId, progPeerName, progTitle, progItems, (long)total, sending);
                        _activeTransfers[progTid] = tracker;
                    }
                    tracker.Update((long)sent, (long)total);
                    speedBps = tracker.BytesPerSecond;
                }

                string speedSuffix = speedBps >= 64 * 1024 ? $" · {FormatBytes((long)speedBps)}/s" : "";
                LastTransferStatus = $"{(sending ? "正在发送" : "正在接收")} · {pct}%{speedSuffix}";
                SetTransferTooltip(pct >= 100 ? null : $"STools · {LastTransferStatus}");

                long nowTick = Environment.TickCount64;
                if (nowTick - _lastProgressUiNotifyTick >= 220 || sent == 0 || pct >= 100)
                {
                    _lastProgressUiNotifyTick = nowTick;
                    Changed?.Invoke();
                }
                break;

            case "delivery_result":
                var deliveryId = root.GetProperty("transfer_id").GetString() ?? "";
                var deliveryPeer = root.GetProperty("peer_name").GetString() ?? "对端设备";
                bool published = root.GetProperty("published").GetBoolean();
                bool sendingResult = !root.TryGetProperty("sending", out var sentFlag) || sentFlag.GetBoolean();
                if (!sendingResult) RemoveIncomingDropPrompt(deliveryId);
                string deliveryStatus = root.GetProperty("message").GetString() ?? "尚未确认";
                RemoveActiveTransfer(deliveryId);
                AddRecentTransfer(new RecentTransferInfo(
                    deliveryId, deliveryPeer, root.GetProperty("title").GetString() ?? "文件",
                    root.GetProperty("total_bytes").GetInt64(), Sending: sendingResult, Succeeded: published,
                    StatusText: deliveryStatus, RevealPath: null, DateTimeOffset.Now));
                LastTransferStatus = deliveryStatus;
                if (ActiveTransfers.Count == 0) SetTransferTooltip(null);
                EmitNotification("文件投送", $"「{deliveryPeer}」 · {deliveryStatus}", published, null);
                Changed?.Invoke();
                break;

            case "files_received":
                var tid = root.TryGetProperty("transfer_id", out var tidProp) ? tidProp.GetString() : null;
                if (tid != null) RemoveIncomingDropPrompt(tid);
                var finishedRx = tid != null ? RemoveActiveTransfer(tid) : null;
                var paths = root.GetProperty("saved_paths").EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
                string sender = root.GetProperty("peer_name").GetString() ?? "设备";
                bool isClipPull = root.GetProperty("is_clipboard_pull").GetBoolean();
                if (ActiveTransfers.Count == 0) SetTransferTooltip(null);
                if (isClipPull && paths.Length > 0)
                {
                    lock (_gate)
                    {
                        if (!CanReceiveFiles(root.GetProperty("peer_id").GetString(), clipboardVersion, root.GetProperty("consent_id").GetUInt64())) break;
                        var fp = ComputeFingerprint("files:" + string.Join("|", paths));
                        _sharedState.MarkRemoteClipboardWrite(fp, sender);
                        WindowsClipboard.SetFileDropPaths(paths);
                        _lastClipboardSeq = WindowsClipboard.SequenceNumber;
                    }
                    LastTransferStatus = $"已同步来自「{sender}」的 {paths.Length} 个复制文件，可直接 Ctrl+V 粘贴";
                    EmitNotification("同步剪贴", LastTransferStatus, true, null);
                }
                else if (paths.Length > 0)
                {
                    string rxTitle = finishedRx?.Title ?? (paths.Length == 1
                        ? Path.GetFileName(paths[0].TrimEnd('\\', '/'))
                        : $"{Path.GetFileName(paths[0].TrimEnd('\\', '/'))} 等 {paths.Length} 项");
                    AddRecentTransfer(new RecentTransferInfo(
                        tid ?? Guid.NewGuid().ToString("N"),
                        sender,
                        rxTitle,
                        finishedRx?.TotalBytes ?? 0,
                        Sending: false,
                        Succeeded: true,
                        StatusText: "已接收",
                        RevealPath: paths[0],
                        DateTimeOffset.Now));
                    LastTransferStatus = $"已接收来自「{sender}」的 {paths.Length} 个文件";
                    EmitNotification("文件投送", $"{LastTransferStatus}（点击通知打开位置）", true, paths[0]);
                }
                Changed?.Invoke();
                break;

            case "clipboard_text_received":
                if (!CanReceiveClipboard(root.GetProperty("peer_id").GetString(), clipboardVersion) || !Settings.ClipboardSyncText) break;
                var text = root.GetProperty("text").GetString() ?? "";
                var fromPeer = root.GetProperty("peer_name").GetString() ?? "";
                if (text.Length > 0)
                {
                    var fp = ComputeFingerprint(text);
                    _sharedState.MarkRemoteClipboardWrite(fp, fromPeer);
                    WindowsClipboard.SetText(text);
                    _lastClipboardSeq = WindowsClipboard.SequenceNumber;
                }
                break;

            case "clipboard_image_received":
                var pngPath = root.TryGetProperty("png_path", out var pathProp) && pathProp.ValueKind == JsonValueKind.String
                    ? pathProp.GetString()
                    : null;
                string? imagePeerId = root.GetProperty("peer_id").GetString();
                pngPath = OwnedImagePath(pngPath);
                if (!CanReceiveClipboard(imagePeerId, clipboardVersion) || !Settings.ClipboardSyncImages)
                {
                    DeleteCachedImage(pngPath);
                    break;
                }
                var b64 = root.TryGetProperty("png_base64", out var b64Prop) && b64Prop.ValueKind == JsonValueKind.String
                    ? b64Prop.GetString() ?? ""
                    : "";
                var imgPeer = root.GetProperty("peer_name").GetString() ?? "";
                if (!string.IsNullOrEmpty(pngPath) || b64.Length > 0)
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            byte[] pngBytes;
                            if (!string.IsNullOrEmpty(pngPath) && File.Exists(pngPath))
                            {
                                pngBytes = File.ReadAllBytes(pngPath);
                            }
                            else if (b64.Length > 0)
                            {
                                pngBytes = Convert.FromBase64String(b64);
                            }
                            else return;

                            var fp = Convert.ToHexString(SHA256.HashData(pngBytes));
                            _dispatcher.BeginInvoke(() =>
                            {
                                if (!CanReceiveClipboard(imagePeerId, clipboardVersion) || !Settings.ClipboardSyncImages) return;
                                try
                                {
                                    _sharedState.MarkRemoteClipboardWrite(fp, imgPeer);
                                    WindowsClipboard.SetImagePngBytes(pngBytes);
                                    _lastClipboardSeq = WindowsClipboard.SequenceNumber;
                                }
                                catch (Exception ex) { Logger.For("Interconnect").Warn("写入接收剪贴板图片失败：" + ex.Message); }
                            });
                        }
                        catch (Exception ex) { Logger.For("Interconnect").Warn("解码接收剪贴板图片失败：" + ex.Message); }
                        finally { DeleteCachedImage(pngPath); }
                    });
                }
                break;

            case "clipboard_files_offered":
                var offerId = root.GetProperty("offer_id").GetString() ?? "";
                var offerPeerId = root.GetProperty("peer_id").GetString() ?? "";
                var offerConsent = root.GetProperty("consent_id").GetUInt64();
                if (!CanReceiveFiles(offerPeerId, clipboardVersion, offerConsent)) break;
                var offerPeer = root.GetProperty("peer_name").GetString() ?? "对端设备";
                var names = root.GetProperty("file_names").EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray();
                long totalOfferBytes = (long)root.GetProperty("total_bytes").GetUInt64();
                int offerItems = root.TryGetProperty("total_items", out var oiProp) && oiProp.TryGetInt32(out var oi) && oi > 0
                    ? oi
                    : Math.Max(1, names.Length);
                bool ShouldAutoPull() => Settings.ClipboardAutoPullSmallFiles && totalOfferBytes >= 0 &&
                    totalOfferBytes <= Math.Clamp(Settings.ClipboardMaxMb, 1, 200) * 1024L * 1024L;
                if (ShouldAutoPull())
                {
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            if (CanReceiveFiles(offerPeerId, clipboardVersion, offerConsent) && ShouldAutoPull())
                                PullClipboardOfferById(offerId);
                        }
                        catch (Exception ex) { Logger.For("Interconnect").Warn("自动同步剪贴板小文件失败：" + ex.Message); }
                    });
                }
                else
                {
                    var offerInfo = new RemoteClipboardOfferInfo(offerId, offerPeerId, offerPeer, names, totalOfferBytes, offerItems);
                    lock (_remoteOfferQueue)
                    {
                        _remoteOfferQueue.RemoveAll(x => x.OfferId == offerId);
                        _remoteOfferQueue.Insert(0, offerInfo);
                        if (_remoteOfferQueue.Count > 6) _remoteOfferQueue.RemoveAt(_remoteOfferQueue.Count - 1);
                    }
                    EmitNotification("同步剪贴",
                        $"「{offerPeer}」复制了 {offerItems} 个文件（{FormatBytes(totalOfferBytes)}），右键托盘或在设置页即可拉取粘贴。",
                        true, null);
                }
                Changed?.Invoke();
                break;

            case "error":
                if (ActiveTransfers.Count == 0) SetTransferTooltip(null);
                var errMsg = root.GetProperty("message").GetString() ?? "互联操作失败";
                EmitNotification("设备互联", errMsg, false, null);
                break;
        }
    }

    private ActiveTransferInfo? RemoveActiveTransfer(string transferId)
    {
        lock (_activeTransfers)
        {
            return _activeTransfers.Remove(transferId, out var tr) ? tr.Snapshot() : null;
        }
    }

    private bool CanReceiveFiles(string? peerId, long version, ulong consentId) =>
        CanReceiveClipboard(peerId, version, files: true)
        && WithHandle(h => SLinkNative.slink_current_file_consent(h, peerId!, consentId) == 1, false);

    private bool CanReceiveClipboard(string? peerId, long version, bool files = false)
    {
        lock (_gate) return version == Interlocked.Read(ref _clipboardPolicyVersion) && !_disposed && ClipboardSync.IsEnabled && !string.IsNullOrEmpty(peerId)
            && !_revoked.Contains(peerId) && (!files || Settings.ClipboardSyncFiles)
            && Settings.TrustedPeers.Any(p => p.DeviceId == peerId && p.AllowClipboard && (!files || p.AllowClipboardFiles));
    }

    private string? OwnedImagePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var cache = Path.GetFullPath(Path.Combine(_paths.LocalDataDirectory, "Interconnect", "ClipCache"));
        var full = Path.GetFullPath(path);
        var name = Path.GetFileName(full);
        return string.Equals(Path.GetDirectoryName(full), cache, StringComparison.OrdinalIgnoreCase)
            && name.StartsWith("_img_", StringComparison.Ordinal)
            && name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static void DeleteCachedImage(string? path)
    {
        if (path == null) return;
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Logger.For("Interconnect").Warn("接收剪贴板缓存暂时无法清理。"); }
    }

    private bool AddRecentTransfer(RecentTransferInfo item, bool onlyIfMissing = false)
    {
        lock (_recentTransfers)
        {
            int idx = _recentTransfers.FindIndex(x => x.TransferId == item.TransferId);
            if (idx >= 0)
            {
                var prior = _recentTransfers[idx];
                if (onlyIfMissing)
                {
                    if (prior.RevealPath == null && prior.Succeeded && item.RevealPath != null)
                        _recentTransfers[idx] = prior with { RevealPath = item.RevealPath };
                    return false;
                }
                if (item.Succeeded && item.RevealPath == null)
                    item = item with { RevealPath = prior.RevealPath };
                _recentTransfers.RemoveAt(idx);
            }
            _recentTransfers.Insert(0, item);
            if (_recentTransfers.Count > 10)
                _recentTransfers.RemoveRange(10, _recentTransfers.Count - 10);
            return true;
        }
    }

    private void SyncTrustedNamesFromSnapshot(EngineSnapshotDto snap)
    {
        bool dirty = false;
        lock (_gate)
        {
            foreach (var p in snap.Peers)
            {
                if (!p.Trusted || string.IsNullOrWhiteSpace(p.DisplayName)) continue;
                var saved = Settings.TrustedPeers.FirstOrDefault(x => x.DeviceId == p.DeviceId);
                if (saved != null && saved.DisplayName != p.DisplayName)
                {
                    saved.DisplayName = p.DisplayName;
                    dirty = true;
                }
            }
            if (dirty) _store.TrySave(Settings, InterconnectSettingsJson.Default.InterconnectSettings);
        }
    }

    private bool PersistCompletedPair(string peerId, string sessionId)
    {
        lock (_gate)
        {
            var policy = Snapshot().Peers.FirstOrDefault(p => p.DeviceId == peerId && p.Trusted)?.Policy;
            if (policy == null || _revocationsUnreadable) return false;
            bool revoked = _revoked.Contains(peerId);
            bool approved = _approvedPairSessions.TryGetValue(sessionId, out var owner) && owner == peerId;
            if (approved) _approvedPairSessions.Remove(sessionId);
            if (revoked && !approved)
            {
                if (_requestedPairPeers.ContainsKey(peerId) || _approvedPairSessions.ContainsValue(peerId)) return false;
                WithHandle(h => SLinkNative.slink_remove_peer(h, peerId));
                return false;
            }
            Settings.TrustedPeers.RemoveAll(p => p.DeviceId == peerId);
            policy.Deny(_deniedPermissions.GetValueOrDefault(peerId));
            Settings.TrustedPeers.Add(policy);
            if (_store.TrySave(Settings, InterconnectSettingsJson.Default.InterconnectSettings))
            {
                _appliedPolicies[peerId] = policy.Copy();
                if (!revoked) return true;
                var remaining = _revoked.Where(id => id != peerId).ToHashSet(StringComparer.Ordinal);
                if (_revocationStore.TrySave(remaining, InterconnectSettingsJson.Default.HashSetString))
                {
                    _revoked = remaining;
                    return true;
                }
            }
            _revoked.Add(peerId);
            Settings.TrustedPeers.RemoveAll(p => p.DeviceId == peerId);
            WithHandle(h => SLinkNative.slink_remove_peer(h, peerId));
            TrustSavePending = !(_revocationStore.TrySave(_revoked, InterconnectSettingsJson.Default.HashSetString) & _store.TrySave(Settings, InterconnectSettingsJson.Default.InterconnectSettings));
            _notify("配对未保存", "请检查设置目录后重新配对。");
            return false;
        }
    }

    private void PersistTrustedPeersFromCore()
    {
        var snap = Snapshot();
        bool modified = false;
        lock (_gate)
        {
            foreach (var peer in snap.Peers)
            {
                if (!_revocationsUnreadable && !_revoked.Contains(peer.DeviceId) && peer.Trusted && peer.Policy != null && Settings.TrustedPeers.All(x => x.DeviceId != peer.DeviceId))
                {
                    Settings.TrustedPeers.Add(peer.Policy);
                    modified = true;
                }
            }
            if (modified) _store.TrySave(Settings, InterconnectSettingsJson.Default.InterconnectSettings);
        }
    }

    private static string ParseResultField(string json, string field)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("互联核心未返回结果。");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("ok", out var ok) && ok.GetBoolean())
            return root.TryGetProperty(field, out var val) ? val.GetString() ?? "" : "";
        var err = root.TryGetProperty("error", out var e) ? e.GetString() : "连接失败";
        throw new InvalidOperationException(err ?? "连接失败");
    }

    private void SetTransferTooltip(string? text)
    {
        if (ActiveTransferTooltip == text) return;
        ActiveTransferTooltip = text;
        TransferTooltipChanged?.Invoke(text);
    }

    private void EmitNotification(string title, string message, bool success, string? revealPath)
    {
        if (RichNotification != null) RichNotification.Invoke(title, message, success, revealPath);
        else _notify(title, message);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024d:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.#} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
    }

    private static string ComputeFingerprint(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))));

    private static string QueryForegroundProcessName() => QueryWindowProcessName(DesktopCapture.Foreground());
    private static string QueryClipboardOwnerProcessName() => QueryWindowProcessName(GetClipboardOwner());

    private static string QueryWindowProcessName(nint hwnd)
    {
        try
        {
            if (hwnd == 0) return "";
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName ?? "";
        }
        catch { return ""; }
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardOwner();

    public void ReturnLocalKvm() => _kvmHook?.ReturnLocal();
    public void SwitchPeerKvm() => _kvmHook?.SwitchToActivePeer();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cacheCleanupTimer?.Dispose();
        _cacheCleanupTimer = null;
        _clipboardListener?.Dispose();
        _clipboardListener = null;
        _kvmHook?.Dispose();
        _kvmHook = null;
        KvmRemoteStatusChanged?.Invoke(null);

        nint toStop;
        lock (_gate) toStop = _handle;
        if (toStop != 0)
        {
            try { SLinkNative.slink_stop(toStop); } catch { }
        }

        _handleLock.EnterWriteLock();
        try
        {
            nint toDestroy;
            lock (_gate)
            {
                toDestroy = _handle;
                _handle = 0;
            }
            if (toDestroy != 0)
                SLinkNative.slink_destroy(toDestroy);
        }
        finally
        {
            _handleLock.ExitWriteLock();
            _handleLock.Dispose();
        }
    }

    private sealed class TransferSpeedTracker(
        string transferId,
        string peerId,
        string peerName,
        string title,
        int totalItems,
        long totalBytes,
        bool sending)
    {
        private readonly Stopwatch _watch = Stopwatch.StartNew();
        private long _lastBytes;
        private double _lastElapsedSec;

        public string TransferId { get; } = transferId;
        public string PeerId { get; } = peerId;
        public string PeerName { get; } = peerName;
        public string Title { get; } = title;
        public int TotalItems { get; } = totalItems;
        public long TransferredBytes { get; private set; }
        public long TotalBytes { get; private set; } = totalBytes;
        public double BytesPerSecond { get; private set; }
        public bool Sending { get; } = sending;

        public void Update(long transferred, long total)
        {
            TransferredBytes = transferred;
            if (total > 0) TotalBytes = total;
            double nowSec = _watch.Elapsed.TotalSeconds;
            double dt = nowSec - _lastElapsedSec;
            if (dt >= 0.15 && transferred > _lastBytes)
            {
                double inst = (transferred - _lastBytes) / dt;
                BytesPerSecond = BytesPerSecond <= 1 ? inst : (BytesPerSecond * 0.6 + inst * 0.4);
                _lastBytes = transferred;
                _lastElapsedSec = nowSec;
            }
        }

        public ActiveTransferInfo Snapshot() => new(
            TransferId, PeerId, PeerName, Title, TotalItems, TransferredBytes, TotalBytes, BytesPerSecond, Sending);
    }
}

