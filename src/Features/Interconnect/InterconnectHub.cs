using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.Interconnect;

/// <summary>
/// 唯一统一互联核心控制器：内部持有一颗 Rust slink_core 实例，
/// 支持双端能力实时同步、分段授权请求闭环、传输进度与取消控制、按场景精准挂载/卸载剪贴板与键鼠钩子。
/// </summary>
public sealed partial class InterconnectHub : IDisposable
{
    private const string IdentitySecretKey = "slink.identity.ed25519.v1";
    private const string IdentitySecretPurpose = "STools.SLink.Identity.v1";

    private readonly DataPaths _paths;
    private readonly SecretVault _secrets;
    private readonly ModuleSettingsStore _store;
    private string? _settingsLoadError;
    public bool SettingsReadFailed => _settingsLoadError != null;
    private readonly ModuleSettingsStore _revocationStore;
    private readonly ModuleSettingsStore _permissionStore;
    private readonly Dictionary<string, PeerPolicyDto> _appliedPolicies = [];
    private Dictionary<string, PeerAccess> _deniedPermissions = [];
    private InterconnectSettings _savedOptions;
    private HashSet<string> _revoked = [];
    private readonly Dictionary<string, object> _requestedPairPeers = [];
    private readonly Dictionary<string, string> _approvedPairSessions = [];
    private bool _revocationsUnreadable;
    public bool TrustSavePending { get; private set; }
    private readonly IUiDispatcher _dispatcher;
    private readonly ISharedState _sharedState;
    private readonly Action<string, string> _notify;
    private readonly Func<string, bool>? _isExcludedProcess;
    private readonly FileDropShellMenu? _shellMenu;
    private readonly Func<string, bool>? _enableToolCallback;
    private readonly bool _enableOsHooks;
    private readonly object _gate = new();
    private readonly object _coreLifecycle = new();
    private bool _coreRunning;
    private readonly ReaderWriterLockSlim _handleLock = new(LockRecursionPolicy.SupportsRecursion);
    private readonly List<IncomingDropPromptInfo> _incomingDropQueue = [];
    private readonly List<CapabilityRequestPromptInfo> _capRequestQueue = [];
    private readonly List<RemoteClipboardOfferInfo> _remoteOfferQueue = [];
    private readonly Dictionary<string, TransferSpeedTracker> _activeTransfers = new(StringComparer.Ordinal);
    private readonly List<RecentTransferInfo> _recentTransfers = [];
    private Timer? _cacheCleanupTimer;
    private long _lastProgressUiNotifyTick;

    private nint _handle;
    private SLinkNative.EventCallback? _eventCallbackDelegate;
    private SLinkNative.InputCallback? _inputCallbackDelegate;

    private WindowsClipboard.Listener? _clipboardListener;
    private KvmWindowsHook? _kvmHook;
    private uint _lastClipboardSeq;
    private volatile bool _hasClipboardSendTargets;
    private int _clipboardTypes;
    private long _clipboardPolicyVersion;

    public event Action<KvmRemoteStatus?>? KvmRemoteStatusChanged;

    private bool _devicesViewOpen;
    private long _publicDiscoverUntilUnix;
    private volatile bool _disposed;

    public InterconnectSettings Settings { get; private set; }
    public FileDropTool FileDrop { get; }
    public ClipboardSyncTool ClipboardSync { get; }
    public KeyMouseTool KeyMouse { get; }

    public PairPromptInfo? LatestPairPrompt { get; private set; }
    public IncomingDropPromptInfo? LatestIncomingDropPrompt
    {
        get { lock (_incomingDropQueue) return _incomingDropQueue.Count > 0 ? _incomingDropQueue[0] : null; }
    }
    public IReadOnlyList<IncomingDropPromptInfo> PendingIncomingDropPrompts
    {
        get { lock (_incomingDropQueue) return _incomingDropQueue.ToArray(); }
    }
    public CapabilityRequestPromptInfo? LatestCapabilityRequest
    {
        get { lock (_capRequestQueue) return _capRequestQueue.Count > 0 ? _capRequestQueue[0] : null; }
    }
    public IReadOnlyList<CapabilityRequestPromptInfo> PendingCapabilityRequests
    {
        get { lock (_capRequestQueue) return _capRequestQueue.ToArray(); }
    }
    public IReadOnlyList<RemoteClipboardOfferInfo> PendingRemoteFileOffers
    {
        get { lock (_remoteOfferQueue) return _remoteOfferQueue.ToArray(); }
    }
    public RemoteClipboardOfferInfo? LatestRemoteFileOffer
    {
        get { lock (_remoteOfferQueue) return _remoteOfferQueue.FirstOrDefault(); }
    }
    public IReadOnlyList<ActiveTransferInfo> ActiveTransfers
    {
        get { lock (_activeTransfers) return _activeTransfers.Values.Select(x => x.Snapshot()).ToArray(); }
    }
    public IReadOnlyList<RecentTransferInfo> RecentTransfers
    {
        get { lock (_recentTransfers) return _recentTransfers.ToArray(); }
    }

    public IReadOnlyList<string>? PendingSendPaths { get; set; }
    public string LastTransferStatus { get; private set; } = "";
    public string? ActiveTransferTooltip { get; private set; }

    public event Action? Changed;
    public event Action<PairPromptInfo>? PairPromptReceived;
    public event Action<IncomingDropPromptInfo>? IncomingDropPromptReceived;
    public event Action<CapabilityRequestPromptInfo>? CapabilityRequestReceived;
    public event Action<string?>? TransferTooltipChanged;
    /// <summary>向宿主发送分级通知（title, message, success, optionalRevealPath）。</summary>
    public event Action<string, string, bool, string?>? RichNotification;

    public InterconnectHub(
        DataPaths paths,
        SecretVault secrets,
        IUiDispatcher dispatcher,
        ISharedState sharedState,
        Action<string, string> notify,
        bool enableLanDiscovery = true,
        Func<string, bool>? isExcludedProcess = null,
        FileDropShellMenu? shellMenu = null,
        Func<string, bool>? enableToolCallback = null,
        bool enableOsHooks = true)
    {
        _paths = paths;
        _secrets = secrets;
        _dispatcher = dispatcher;
        _sharedState = sharedState;
        _notify = notify;
        _isExcludedProcess = isExcludedProcess;
        _shellMenu = shellMenu;
        _enableToolCallback = enableToolCallback;
        _enableOsHooks = enableOsHooks;
        EnableLanDiscovery = enableLanDiscovery;

        _store = new ModuleSettingsStore("Interconnect", paths.SettingsDirectory);
        var status = _store.Read(out var settings, InterconnectSettingsJson.Default.InterconnectSettings, copyCorruptFile: false);
        if (status == SettingsReadStatus.Failed)
            _settingsLoadError = "无法读取 Interconnect.json，请恢复文件或访问权限后重启 STools。";
        else if (!HasValidPeerList(settings))
            _settingsLoadError = "Interconnect.json 中的信任设备列表无效，请恢复配置后重启 STools。";
        // Keep the rest of the desktop usable, but never publish or persist these fallback settings.
        Settings = _settingsLoadError == null ? settings : new InterconnectSettings();
        DevicesViewError = _settingsLoadError;
        _revocationStore = new ModuleSettingsStore("Interconnect.Revocations", paths.SettingsDirectory);
        _permissionStore = new ModuleSettingsStore("Interconnect.DeniedPermissions", paths.SettingsDirectory);
        if (_settingsLoadError == null) LoadRevocationsLocked();
        if (string.IsNullOrWhiteSpace(Settings.DisplayName))
            Settings.DisplayName = Environment.MachineName;
        if (string.IsNullOrWhiteSpace(Settings.ReceiveDirectory))
            Settings.ReceiveDirectory = Path.Combine(paths.LocalDataDirectory, "Received");
        _savedOptions = Settings.CopyOptions();

        FileDrop = new FileDropTool(this);
        ClipboardSync = new ClipboardSyncTool(this);
        KeyMouse = new KeyMouseTool(this);
        _cacheCleanupTimer = new Timer(_ => CleanupExpiredClipCache(), null, TimeSpan.FromHours(6), TimeSpan.FromHours(6));
    }

    public bool TryReloadSettings()
    {
        lock (_gate)
        {
            var status = _store.Read(out var settings, InterconnectSettingsJson.Default.InterconnectSettings, copyCorruptFile: false);
            if (status == SettingsReadStatus.Failed || !HasValidPeerList(settings)) return false;
            Settings = settings;
            if (string.IsNullOrWhiteSpace(Settings.DisplayName))
                Settings.DisplayName = Environment.MachineName;
            if (string.IsNullOrWhiteSpace(Settings.ReceiveDirectory))
                Settings.ReceiveDirectory = Path.Combine(_paths.LocalDataDirectory, "Received");
            _settingsLoadError = null;
            DevicesViewError = null;
            _savedOptions = Settings.CopyOptions();
            LoadRevocationsLocked();
        }
        Changed?.Invoke();
        return true;
    }

    public bool BackupAndResetSettings()
    {
        lock (_gate)
        {
            var fresh = new InterconnectSettings
            {
                DisplayName = Environment.MachineName,
                ReceiveDirectory = Path.Combine(_paths.LocalDataDirectory, "Received")
            };
            if (!_store.TrySaveWithBackup(fresh, InterconnectSettingsJson.Default.InterconnectSettings)) return false;
            Settings = fresh;
            _settingsLoadError = null;
            DevicesViewError = null;
            _savedOptions = Settings.CopyOptions();
            LoadRevocationsLocked();
        }
        Changed?.Invoke();
        return true;
    }

    private static bool HasValidPeerList(InterconnectSettings settings)
    {
        if (settings.TrustedPeers == null) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var peer in settings.TrustedPeers)
            if (peer == null || string.IsNullOrWhiteSpace(peer.DeviceId) || !ids.Add(peer.DeviceId) ||
                peer.Platform == null || peer.DisplayName == null || peer.PublicKeyHex == null)
                return false;
        return true;
    }

    private void RequireLoadedSettings()
    {
        if (_settingsLoadError != null) throw new IOException(_settingsLoadError);
    }

    private T WithHandle<T>(Func<nint, T> action, T fallback)
    {
        if (_disposed) return fallback;
        try { _handleLock.EnterReadLock(); }
        catch (ObjectDisposedException) { return fallback; }
        try
        {
            if (_disposed || _handle == 0) return fallback;
            return action(_handle);
        }
        finally
        {
            try { _handleLock.ExitReadLock(); } catch { }
        }
    }

    private void WithHandle(Action<nint> action)
    {
        if (_disposed) return;
        try { _handleLock.EnterReadLock(); }
        catch (ObjectDisposedException) { return; }
        try
        {
            if (_disposed || _handle == 0) return;
            action(_handle);
        }
        finally
        {
            try { _handleLock.ExitReadLock(); } catch { }
        }
    }

    public void RefreshNetwork() => WithHandle(h => SLinkNative.slink_refresh_network(h));

    public bool EnableLanDiscovery { get; }
    public bool CanManageExplorerMenu => _shellMenu != null;
    public string? DevicesViewError { get; private set; }

    public bool PublicDiscoverActive =>
        _publicDiscoverUntilUnix > DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public int PublicDiscoverRemainingMinutes
    {
        get
        {
            long rem = _publicDiscoverUntilUnix - DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return rem <= 0 ? 0 : (int)Math.Ceiling(rem / 60.0);
        }
    }

    public void EnablePublicDiscoverForMinutes(int minutes)
    {
        _publicDiscoverUntilUnix = minutes <= 0
            ? 0
            : DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeSeconds();
        SyncCoreLifecycle();
        Changed?.Invoke();
    }

    public void SetDevicesViewOpen(bool open)
    {
        lock (_gate)
        {
            if (_devicesViewOpen == open) return;
            _devicesViewOpen = open;
        }
        try
        {
            SyncCoreLifecycle();
            DevicesViewError = null;
        }
        catch (Exception ex) when (open && (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
            or IOException or InvalidOperationException or UnauthorizedAccessException))
        {
            lock (_gate) _devicesViewOpen = false;
            DevicesViewError = ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException
                ? "无法加载互联组件，请检查 STools 安装包是否完整。"
                : ex.Message;
            Logger.For("Interconnect").Warn("设备页未能启动互联：" + DevicesViewError, ex);
        }
    }

    public void SaveSettings()
    {
        RequireLoadedSettings();
        lock (_gate)
        {
            bool revocationsReady = !_revocationsUnreadable || LoadRevocationsLocked();
            if (!revocationsReady || !_store.TrySave(Settings, InterconnectSettingsJson.Default.InterconnectSettings))
            {
                Settings.DisplayName = _savedOptions.DisplayName;
                Settings.ListenPort = _savedOptions.ListenPort;
                Settings.ReceiveDirectory = _savedOptions.ReceiveDirectory;
                Settings.ExplorerContextMenu = _savedOptions.ExplorerContextMenu;
                Settings.KvmBlockWhileDragging = _savedOptions.KvmBlockWhileDragging;
                Settings.KvmEdgeGuard = _savedOptions.KvmEdgeGuard;
                Settings.KvmReturnShortcut = _savedOptions.KvmReturnShortcut;
                Settings.KvmSwitchShortcut = _savedOptions.KvmSwitchShortcut;
                // Keep tighter clipboard restrictions for this session, never expand them on a failed write.
                Settings.ClipboardSyncText &= _savedOptions.ClipboardSyncText;
                Settings.ClipboardSyncImages &= _savedOptions.ClipboardSyncImages;
                Settings.ClipboardSyncFiles &= _savedOptions.ClipboardSyncFiles;
                Settings.ClipboardAutoPullSmallFiles &= _savedOptions.ClipboardAutoPullSmallFiles;
                Settings.ClipboardMaxMb = Math.Min(Settings.ClipboardMaxMb, _savedOptions.ClipboardMaxMb);
                _savedOptions = Settings.CopyOptions();
                RefreshClipboardPolicyVersion();
                WithHandle(h => SLinkNative.slink_restrict_clipboard_types(h, (uint)EnabledClipboardTypes()));
                if (!revocationsReady) throw new IOException("无法读取设备撤权记录，请恢复设置目录访问后重试。");
                throw new IOException("互联设置未能保存。收紧的剪贴板限制在本次运行中生效。");
            }
            _savedOptions = Settings.CopyOptions();
            foreach (var peer in Settings.TrustedPeers)
                if (!_appliedPolicies.ContainsKey(peer.DeviceId)) _appliedPolicies[peer.DeviceId] = peer.Copy();
        }
        SyncCoreLifecycle();
        Changed?.Invoke();
    }

    public EngineSnapshotDto Snapshot()
    {
        var snap = WithHandle(h =>
        {
            var json = SLinkNative.ReadOwnedUtf8(SLinkNative.slink_snapshot_json(h));
            if (string.IsNullOrWhiteSpace(json)) return new EngineSnapshotDto();
            return JsonSerializer.Deserialize(json, InterconnectWireJson.Default.EngineSnapshotDto) ?? new EngineSnapshotDto();
        }, fallback: null!);
        if (snap != null) return snap;

        lock (_gate)
        {
            return new EngineSnapshotDto
            {
                Running = false,
                Peers = Settings.TrustedPeers.Where(p => !_revocationsUnreadable && !_revoked.Contains(p.DeviceId)).Select(p => new PeerSnapshotDto
                {
                    DeviceId = p.DeviceId,
                    DisplayName = p.DisplayName,
                    Platform = p.Platform,
                    Trusted = true,
                    Policy = p.Copy()
                }).ToList()
            };
        }
    }

    public async Task<string> ProbeManualAsync(string address)
    {
        EnsureCoreStarted();
        return await Task.Run(() => WithHandle(h =>
        {
            var json = SLinkNative.ReadOwnedUtf8(SLinkNative.slink_probe_manual(h, address.Trim()));
            return ParseResultField(json, "peer_id");
        }, fallback: "") is { Length: > 0 } id ? id : throw new InvalidOperationException("互联核心已停止。"));
    }

    public async Task<string> RequestPairAsync(string peerId) => (await BeginPairAsync(peerId)).Code;

    public async Task<(string SessionId, string Code)> BeginPairAsync(string peerId)
    {
        EnsureCoreStarted();
        var intent = new object();
        lock (_gate) if (_revoked.Contains(peerId)) _requestedPairPeers[peerId] = intent;
        try
        {
            var json = await Task.Run(() => WithHandle(h =>
                SLinkNative.ReadOwnedUtf8(SLinkNative.slink_request_pair(h, peerId)), fallback: ""));
            var code = ParseResultField(json, "code");
            var sessionId = ParseResultField(json, "session_id");
            bool track;
            lock (_gate)
            {
                track = _requestedPairPeers.GetValueOrDefault(peerId) == intent;
                if (track) _approvedPairSessions[sessionId] = peerId;
            }
            if (track && PersistCompletedPair(peerId, sessionId))
                _notify("设备已信任", "重新配对已保存。");
            return (sessionId, code);
        }
        finally
        {
            lock (_gate)
            {
                if (_requestedPairPeers.GetValueOrDefault(peerId) == intent) _requestedPairPeers.Remove(peerId);
            }
        }
    }

    public void RespondPair(string sessionId, bool accepted)
    {
        lock (_gate)
        {
            if (accepted)
            {
                var peerId = LatestPairPrompt is { } prompt && prompt.SessionId == sessionId ? prompt.PeerId
                    : Snapshot().Peers.FirstOrDefault(p => p.PendingIncomingPair == sessionId)?.DeviceId;
                if (peerId != null && _revoked.Contains(peerId)) _approvedPairSessions[sessionId] = peerId;
            }
        }
        int rc = WithHandle(h => SLinkNative.slink_respond_pair(h, sessionId, accepted ? 1 : 0), -100);
        lock (_gate)
        {
            if (rc != 0 || !accepted) _approvedPairSessions.Remove(sessionId);
            if (LatestPairPrompt?.SessionId == sessionId) LatestPairPrompt = null;
        }
        if (rc != 0 && accepted)
            throw new InvalidOperationException("对端已断开或配对已过期，请重新发起连接。");
        PersistTrustedPeersFromCore();
        RefreshKvmTargets();
        SyncShellMenu();
        Changed?.Invoke();
    }

    public void RespondFileDrop(string transferId, bool accepted)
    {
        int result = WithHandle(h => SLinkNative.slink_respond_file_drop(h, transferId, accepted ? 1 : 0), fallback: -1);
        ApplyDropDecision(transferId, accepted, result);
    }

    public async Task RespondFileDropAsync(string transferId, bool accepted)
    {
        int result = await Task.Run(() => WithHandle(h => SLinkNative.slink_respond_file_drop(h, transferId, accepted ? 1 : 0), fallback: -1));
        ApplyDropDecision(transferId, accepted, result);
    }

    private void ApplyDropDecision(string transferId, bool accepted, int result)
    {
        RemoveIncomingDropPrompt(transferId);
        if (!accepted || result < 0)
        {
            RemoveActiveTransfer(transferId);
            LastTransferStatus = result < 0 ? "接收请求已结束" : "已拒绝传入的文件投送";
            if (ActiveTransfers.Count == 0) SetTransferTooltip(null);
        }
        Changed?.Invoke();
        if (accepted && result < 0)
            throw new IOException("无法接收此文件投送，请确认接收请求仍有效。");
    }

    public void CancelTransfer(string transferId)
    {
        if (string.IsNullOrWhiteSpace(transferId)) return;
        WithHandle(h => SLinkNative.slink_cancel_transfer(h, transferId));
        RemoveIncomingDropPrompt(transferId);
        if (RemoveActiveTransfer(transferId) is { } cancelled)
        {
            AddRecentTransfer(new RecentTransferInfo(
                cancelled.TransferId,
                cancelled.PeerName,
                cancelled.Title,
                cancelled.TotalBytes,
                cancelled.Sending,
                Succeeded: false,
                StatusText: "已取消",
                RevealPath: null,
                DateTimeOffset.Now));
        }
        LastTransferStatus = "已取消传输";
        if (ActiveTransfers.Count == 0) SetTransferTooltip(null);
        Changed?.Invoke();
    }

    public void ClearRecentTransfers()
    {
        lock (_recentTransfers) _recentTransfers.Clear();
        Changed?.Invoke();
    }

    public async Task RequestPeerCapabilityAsync(string peerId, string feature)
    {
        EnsureCoreStarted();
        await Task.Run(() =>
        {
            int rc = WithHandle(h => SLinkNative.slink_request_capability(h, peerId, feature), -100);
            if (rc != 0)
                throw new InvalidOperationException("对端当前离线或无法送达提醒。");
        });
    }

    public void AcceptCapabilityRequest(string peerId, string feature)
    {
        IToolService tool = feature switch
        {
            "file_drop" => FileDrop,
            "clipboard" => ClipboardSync,
            "kvm" => KeyMouse,
            _ => throw new InvalidOperationException("不支持此互联权限。")
        };
        EditPeerPolicy(peerId, tool, target =>
        {
            switch (feature)
            {
                case "file_drop": target.AllowFileDrop = true; break;
                case "clipboard": target.AllowClipboard = true; break;
                case "kvm": target.AllowKvm = true; break;
            }
        });
        DismissCapabilityRequest(peerId, feature);
    }

    internal void EditPeerPolicy(string peerId, IToolService? requiredTool, Action<PeerPolicyDto> edit)
    {
        PeerPolicyDto target;
        lock (_gate)
        {
            target = Settings.TrustedPeers.FirstOrDefault(x => x.DeviceId == peerId)?.Copy()
                ?? throw new InvalidOperationException("设备信任已失效，请重新配对。");
        }
        if (requiredTool is { IsEnabled: false })
        {
            if (_enableToolCallback == null) requiredTool.Enable();
            else if (!_enableToolCallback(requiredTool.Key))
                throw new InvalidOperationException("互联工具未能启用，请检查工具设置后重试。");
        }
        edit(target);
        UpdatePeerPolicy(target);
    }

    public void DismissCapabilityRequest(string peerId, string feature)
    {
        lock (_capRequestQueue)
        {
            _capRequestQueue.RemoveAll(x => x.PeerId == peerId && x.Feature == feature);
        }
        Changed?.Invoke();
    }

    public void DismissRemoteFileOffer(string offerId)
    {
        lock (_remoteOfferQueue)
        {
            _remoteOfferQueue.RemoveAll(x => x.OfferId == offerId);
        }
        Changed?.Invoke();
    }

    private void RemoveIncomingDropPrompt(string transferId)
    {
        lock (_incomingDropQueue)
            _incomingDropQueue.RemoveAll(x => x.TransferId == transferId);
    }

    public void UpdatePeerPolicy(PeerPolicyDto policy)
    {
        RequireLoadedSettings();
        string? error = null;
        lock (_gate)
        {
            int index = Settings.TrustedPeers.FindIndex(p => p.DeviceId == policy.DeviceId);
            if (_revocationsUnreadable || _revoked.Contains(policy.DeviceId) || index < 0)
                throw new InvalidOperationException("设备信任已失效，请重新配对。");
            var previous = _appliedPolicies.GetValueOrDefault(policy.DeviceId)
                ?? Snapshot().Peers.FirstOrDefault(p => p.DeviceId == policy.DeviceId)?.Policy ?? Settings.TrustedPeers[index];
            var effective = policy.Copy();
            if (_enableOsHooks && KeyMouse.IsEnabled && effective.AllowKvm && !previous.AllowKvm && _kvmHook == null)
            {
                // The settings page may have edited the live object. Restore the applied policy
                // until both input hooks are ready, before saving or announcing a first grant.
                Settings.TrustedPeers[index] = previous.Copy();
                _kvmHook = CreateKvmHook();
            }
            Settings.TrustedPeers[index] = effective;
            if (_store.TrySave(Settings, InterconnectSettingsJson.Default.InterconnectSettings))
            {
                if (_deniedPermissions.Remove(policy.DeviceId, out var denied) && !_permissionStore.TrySave(_deniedPermissions, InterconnectSettingsJson.Default.DictionaryStringPeerAccess))
                {
                    _deniedPermissions[policy.DeviceId] = denied;
                    effective.Deny(denied);
                    error = "设备权限限制记录尚未更新，原有限制继续生效。";
                }
            }
            else
            {
                var removed = previous.Access & ~effective.Access;
                effective = previous.Copy();
                effective.Deny(removed);
                Settings.TrustedPeers[index] = effective;
                error = "设备策略未能保存，继续使用已保存的权限。";
                if (removed != PeerAccess.None)
                {
                    _deniedPermissions[policy.DeviceId] = _deniedPermissions.GetValueOrDefault(policy.DeviceId) | removed;
                    bool durable = _permissionStore.TrySave(_deniedPermissions, InterconnectSettingsJson.Default.DictionaryStringPeerAccess);
                    TrustSavePending = true;
                    error = durable ? "新限制已持久保存。主设置尚未写入，可在设备页重试。"
                        : "本次运行已限制设备权限。重启前须在设备页重试保存。";
                }
            }
            _appliedPolicies[policy.DeviceId] = effective.Copy();
            Interlocked.Increment(ref _clipboardPolicyVersion);
            WithHandle(h => SLinkNative.slink_update_peer_policy(h, JsonSerializer.Serialize(effective, InterconnectWireJson.Default.PeerPolicyDto)));
            if (!effective.AllowClipboard || !effective.AllowClipboardFiles)
                lock (_remoteOfferQueue) _remoteOfferQueue.RemoveAll(x => x.PeerId == effective.DeviceId);
        }
        UpdateClipboardTargetCache();
        SyncHooks();
        SyncShellMenu();
        Changed?.Invoke();
        if (error != null) throw new IOException(error);
    }

    public void RemoveTrustedPeer(string deviceId)
    {
        RequireLoadedSettings();
        if (string.IsNullOrWhiteSpace(deviceId)) return;
        bool journalSaved;
        bool settingsSaved;
        lock (_gate)
        {
            _revoked.Add(deviceId);
            _appliedPolicies.Remove(deviceId);
            Interlocked.Increment(ref _clipboardPolicyVersion);
            _requestedPairPeers.Remove(deviceId);
            foreach (var sid in _approvedPairSessions.Where(p => p.Value == deviceId).Select(p => p.Key).ToArray())
                _approvedPairSessions.Remove(sid);
            if (LatestPairPrompt?.PeerId == deviceId)
            {
                LatestPairPrompt = null;
            }
            Settings.TrustedPeers.RemoveAll(x => x.DeviceId == deviceId);
            WithHandle(h => SLinkNative.slink_remove_peer(h, deviceId));
            journalSaved = !_revocationsUnreadable && _revocationStore.TrySave(_revoked, InterconnectSettingsJson.Default.HashSetString);
            settingsSaved = !_revocationsUnreadable && _store.TrySave(Settings, InterconnectSettingsJson.Default.InterconnectSettings);
            TrustSavePending = !(journalSaved && settingsSaved);
        }
        lock (_capRequestQueue) _capRequestQueue.RemoveAll(x => x.PeerId == deviceId);
        lock (_remoteOfferQueue) _remoteOfferQueue.RemoveAll(x => x.PeerId == deviceId);
        UpdateClipboardTargetCache();
        SyncHooks();
        SyncShellMenu();
        Changed?.Invoke();
        if (TrustSavePending)
            throw new IOException(journalSaved || settingsSaved
                ? "设备已持久撤权。部分设置尚未写入，可在设备页重试保存。"
                : "已断开设备并撤销本次运行的权限。重启前须在设备页重试保存撤权。");
    }

    public void RetryTrustSave()
    {
        RequireLoadedSettings();
        lock (_gate)
        {
            if (_revocationsUnreadable && !LoadRevocationsLocked())
                throw new IOException("撤权记录仍不可读，请恢复设置目录访问后重试。");
            bool journalSaved = _revocationStore.TrySave(_revoked, InterconnectSettingsJson.Default.HashSetString);
            bool settingsSaved = _store.TrySave(Settings, InterconnectSettingsJson.Default.InterconnectSettings);
            bool permissionsSaved = _permissionStore.TrySave(_deniedPermissions, InterconnectSettingsJson.Default.DictionaryStringPeerAccess);
            TrustSavePending = !(journalSaved && settingsSaved && permissionsSaved);
        }
        Changed?.Invoke();
        if (TrustSavePending) throw new IOException("撤权记录尚未全部保存，请检查设置目录后重试。");
    }

    private bool LoadRevocationsLocked()
    {
        try
        {
            var saved = JsonSerializer.Deserialize(File.ReadAllText(_revocationStore.FilePath), InterconnectSettingsJson.Default.HashSetString);
            if (saved == null || saved.Any(string.IsNullOrWhiteSpace)) throw new JsonException("撤权记录无效。");
            _revoked.UnionWith(saved);
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _revocationsUnreadable = true;
            return false;
        }
        if (_permissionStore.Read(out var pending, InterconnectSettingsJson.Default.DictionaryStringPeerAccess) == SettingsReadStatus.Failed)
        {
            _revocationsUnreadable = true;
            return false;
        }
        foreach (var (id, denied) in pending) _deniedPermissions[id] = _deniedPermissions.GetValueOrDefault(id) | denied;
        _revocationsUnreadable = false;
        Settings.TrustedPeers.RemoveAll(p => _revoked.Contains(p.DeviceId));
        foreach (var peer in Settings.TrustedPeers)
        {
            var denied = _deniedPermissions.GetValueOrDefault(peer.DeviceId);
            if ((peer.Access & denied) != PeerAccess.None) TrustSavePending = true;
            peer.Deny(denied);
            _appliedPolicies[peer.DeviceId] = peer.Copy();
        }
        return true;
    }

    public async Task SendFilesAsync(string peerId, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        EnsureCoreStarted();
        var snap = Snapshot();
        var peer = snap.Peers.FirstOrDefault(p => p.DeviceId == peerId);
        string peerName = peer?.DisplayName is { Length: > 0 } n ? n : "对端设备";
        string summaryTitle = paths.Count == 1
            ? Path.GetFileName(paths[0].TrimEnd('\\', '/'))
            : $"{Path.GetFileName(paths[0].TrimEnd('\\', '/'))} 等 {paths.Count} 项";

        var pathsJson = JsonSerializer.Serialize(paths, InterconnectWireJson.Default.IReadOnlyListString);
        string? completedTid = null;
        try
        {
            await Task.Run(() =>
            {
                bool sent = WithHandle(h =>
                {
                    var res = SLinkNative.ReadOwnedUtf8(SLinkNative.slink_send_files(h, peerId, pathsJson));
                    using var result = JsonDocument.Parse(res);
                    if (result.RootElement.TryGetProperty("transfer_id", out var tid))
                        completedTid = tid.GetString();
                    ParseResultField(res, "transfer_id");
                    return true;
                }, false);
                if (!sent) throw new InvalidOperationException("互联核心已停止。");
            });
            if (completedTid != null)
            {
                var finished = RemoveActiveTransfer(completedTid);
                const string pending = "已发出，对端尚未确认保存";
                if (AddRecentTransfer(new RecentTransferInfo(
                    completedTid, finished?.PeerName ?? peerName, finished?.Title ?? summaryTitle,
                    finished?.TotalBytes ?? 0, Sending: true, Succeeded: false,
                    StatusText: pending, RevealPath: paths[0], DateTimeOffset.Now), onlyIfMissing: true))
                    LastTransferStatus = pending;
            }
        }
        catch (Exception ex)
        {
            if (completedTid != null) RemoveActiveTransfer(completedTid);
            AddRecentTransfer(new RecentTransferInfo(
                completedTid ?? Guid.NewGuid().ToString("N"),
                peerName,
                summaryTitle,
                0,
                Sending: true,
                Succeeded: false,
                StatusText: ex.Message,
                RevealPath: null,
                DateTimeOffset.Now));
            throw;
        }
        finally
        {
            if (ActiveTransfers.Count == 0) SetTransferTooltip(null);
        }
        Changed?.Invoke();
    }

    public async Task PullOfferedClipboardFilesAsync(string offerId)
    {
        // A dismissed offer may still be the newest one inside the native engine.
        lock (_remoteOfferQueue)
            if (!_remoteOfferQueue.Any(x => x.OfferId == offerId))
                throw new InvalidOperationException("该文件邀约已失效或已忽略。");
        await Task.Run(() => PullClipboardOfferById(offerId));
        DismissRemoteFileOffer(offerId);
    }

    private void PullClipboardOfferById(string offerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(offerId);
        if (WithHandle(h => SLinkNative.slink_pull_clipboard_offer_by_id(h, offerId), -1) != 0)
            throw new InvalidOperationException("当前没有可拉取的跨端复制文件。");
    }

    private int EnabledClipboardTypes() => (Settings.ClipboardSyncText ? 1 : 0)
        | (Settings.ClipboardSyncImages ? 2 : 0) | (Settings.ClipboardSyncFiles ? 4 : 0);

    private void RefreshClipboardPolicyVersion()
    {
        int types = ClipboardSync.IsEnabled ? EnabledClipboardTypes() : 0;
        int previous = Interlocked.Exchange(ref _clipboardTypes, types);
        if (previous == types) return;
        Interlocked.Increment(ref _clipboardPolicyVersion);
        if (((previous ^ types) & 4) != 0)
            lock (_remoteOfferQueue) _remoteOfferQueue.Clear();
    }

    public void SyncCoreLifecycle()
    {
        if (_disposed) return;
        RefreshClipboardPolicyVersion();
        bool needNetwork = _devicesViewOpen || FileDrop.IsEnabled || ClipboardSync.IsEnabled || KeyMouse.IsEnabled;
        if (needNetwork)
        {
            EnsureCoreStarted(refreshSettings: true);
        }
        else
        {
            StopCore();
        }
        SyncHooks();
        UpdateClipboardTargetCache();
        SyncShellMenu();
    }

    public void SyncShellMenu()
    {
        if (_shellMenu == null || _disposed) return;
        bool active = FileDrop.IsEnabled && Settings.ExplorerContextMenu;
        _shellMenu.Sync(active, active ? Snapshot().Peers : []);
    }

    // ────────── Bilateral Human-Readable Status Helpers ──────────

    public string DescribePeerCapabilitiesOverview(PeerSnapshotDto peer)
    {
        if (peer.RemoteRevokedTrust)
            return "对方已取消信任 · 需重新连接";

        var policy = peer.Policy;
        if (policy == null) return "";

        string fd = DescribeShortCapability(
            localEnabled: FileDrop.IsEnabled && policy.AllowFileDrop,
            peerKnown: peer.RemoteCapabilities != null,
            peerEnabled: peer.RemoteCapabilities is { TrustsUs: true } rc1 && rc1.FileDropMode != "off",
            connected: peer.Connected);

        string clip = DescribeShortCapability(
            localEnabled: ClipboardSync.IsEnabled && policy.AllowClipboard,
            peerKnown: peer.RemoteCapabilities != null,
            peerEnabled: peer.RemoteCapabilities is { TrustsUs: true } rc2 && rc2.ClipboardMode != "off",
            connected: peer.Connected,
            deadlocked: peer.IsClipboardDeadlockedReceiveOnly);

        bool isMobile = peer.Platform.ToLowerInvariant() is "ios" or "android";
        if (isMobile)
            return $"文件:{fd} · 剪贴:{clip}";

        string kvm = DescribeShortCapability(
            localEnabled: KeyMouse.IsEnabled && policy.AllowKvm,
            peerKnown: peer.RemoteCapabilities != null,
            peerEnabled: peer.RemoteCapabilities is { TrustsUs: true, KvmReady: true },
            connected: peer.Connected);

        return $"文件:{fd} · 剪贴:{clip} · 键鼠:{kvm}";
    }

    private static string DescribeShortCapability(bool localEnabled, bool peerKnown, bool peerEnabled, bool connected, bool deadlocked = false)
    {
        if (deadlocked) return "方向冲突";
        if (localEnabled)
        {
            if (!connected || !peerKnown) return "已授权";
            return peerEnabled ? "互通" : "待对端";
        }
        if (connected && peerKnown && peerEnabled)
            return "对方已开";
        return "关";
    }

    public string DescribeFileDropPeerStatus(PeerSnapshotDto peer)
    {
        if (peer.RemoteRevokedTrust) return "对方已取消信任";
        string net = peer.Connected ? "已连接" : peer.Online ? "在线" : "离线";
        var policy = peer.Policy;
        if (policy == null) return net;
        if (!FileDrop.IsEnabled) return $"{net} · 本机文件投送未开启";
        if (!policy.AllowFileDrop)
        {
            if (peer.RemoteCapabilities is { TrustsUs: true } rcOpen && rcOpen.FileDropMode != "off")
                return $"{net} · 对方已开放，本机已禁止";
            return $"{net} · 已禁止";
        }
        string localMode = policy.AutoAcceptFiles ? "本机自动接收" : "本机需确认";
        if (!peer.Online) return $"离线 · {localMode}";
        if (peer.RemoteCapabilities is { } rc)
        {
            if (!rc.TrustsUs) return "对方已取消信任";
            return rc.FileDropMode switch
            {
                "auto" => $"{net} · 互通（对方自动接收 · {localMode}）",
                "ask" => $"{net} · 互通（发给对方需确认 · {localMode}）",
                _ => $"{net} · 待对端开启文件投送"
            };
        }
        return $"{net} · {localMode}";
    }

    public string DescribeClipboardPeerStatus(PeerSnapshotDto peer)
    {
        if (peer.RemoteRevokedTrust) return "对方已取消信任";
        string net = peer.Connected ? "已连接" : peer.Online ? "在线" : "离线";
        var policy = peer.Policy;
        if (policy == null) return net;
        if (!ClipboardSync.IsEnabled) return $"{net} · 本机同步剪贴未开启";
        if (!policy.AllowClipboard)
        {
            if (peer.RemoteCapabilities is { TrustsUs: true } rcOpen && rcOpen.ClipboardMode != "off")
                return $"{net} · 对方已开放，本机未开启";
            return $"{net} · 未开启";
        }
        if (peer.IsClipboardDeadlockedReceiveOnly)
            return $"{net} · 双方均设为仅接收，当前不会同步";
        if (!peer.Connected)
            return $"{net} · {(policy.ClipboardReceiveOnly ? "仅接收" : "双向同步")}";
        if (peer.RemoteCapabilities is { } rc)
        {
            if (!rc.TrustsUs || rc.ClipboardMode == "off")
                return $"{net} · 待对端开启同步剪贴";
            if (policy.ClipboardReceiveOnly)
                return $"{net} · 互通（仅接收来自对端）";
            if (rc.ClipboardMode == "receive_only")
                return $"{net} · 互通（对方仅接收本机）";
            return $"{net} · 双向互通";
        }
        return $"{net} · {(policy.ClipboardReceiveOnly ? "仅接收" : "双向同步")}";
    }

    public string DescribeKvmPeerStatus(PeerSnapshotDto peer, bool hasSameSideConflict)
    {
        if (peer.RemoteRevokedTrust) return "对方已取消信任";
        string net = peer.Connected ? "已连接" : peer.Online ? "在线" : "离线";
        var policy = peer.Policy;
        if (policy == null) return net;
        if (!KeyMouse.IsEnabled) return $"{net} · 本机键鼠共享未开启";
        if (!policy.AllowKvm)
        {
            if (peer.RemoteCapabilities is { TrustsUs: true, KvmReady: true })
                return $"{net} · 对方已就绪，开启即可跨屏";
            return $"{net} · 未开启";
        }
        if (hasSameSideConflict)
            return $"{net} · 屏幕边缘与其他设备重叠";
        if (!peer.Connected)
            return $"{net} · 已授权";
        if (peer.RemoteCapabilities is { } rc)
        {
            if (!rc.TrustsUs || !rc.KvmReady)
                return $"{net} · 待对端开启键鼠共享";
            return "已就绪 · 移出屏幕边缘即可跨屏";
        }
        return $"{net} · 等待对端确认键鼠共享";
    }

    private void EnsureCoreStarted(bool refreshSettings = false)
    {
        RequireLoadedSettings();
        lock (_coreLifecycle)
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_revocationsUnreadable && !LoadRevocationsLocked())
                throw new IOException("无法读取设备撤权记录，互联已暂停。恢复设置目录访问后可重试。");
            if (_coreRunning)
            {
                if (refreshSettings) PushCoreConfigLocked();
                return;
            }
            if (_handle == 0)
            {
                var savedSecret = _secrets.ReadBytes(IdentitySecretKey, IdentitySecretPurpose);
                var outSecret = new byte[32];
                try
                {
                    if (savedSecret is { Length: not 32 })
                        throw new IOException("已保存的互联身份密钥长度无效，请恢复凭据库后重试。");
                    if (SLinkNative.slink_abi_version() != 1)
                        throw new InvalidOperationException("互联核心 ABI 版本不匹配。");
                    var handle = SLinkNative.slink_create_in_domain(
                        SLinkNative.Domain,
                        savedSecret,
                        savedSecret == null ? 0u : 32u,
                        outSecret);
                    if (handle == 0)
                        throw new InvalidOperationException("无法初始化跨端互联核心 (slink_native.dll)。");
                    try
                    {
                        if (savedSecret == null && !_secrets.TryAddBytes(IdentitySecretKey, outSecret, IdentitySecretPurpose))
                            throw new IOException("互联身份密钥未能保存，请检查凭据库后重试。");
                        _eventCallbackDelegate = OnCoreEvent;
                        _inputCallbackDelegate = OnCoreInput;
                        if (SLinkNative.slink_set_callbacks(handle, _eventCallbackDelegate, _inputCallbackDelegate, 0) != 0)
                            throw new InvalidOperationException("无法注册互联事件回调。");
                        _handle = handle;
                    }
                    catch
                    {
                        SLinkNative.slink_destroy(handle);
                        throw;
                    }
                }
                catch (CryptographicException ex)
                {
                    throw new IOException("无法保护互联身份密钥，请检查当前 Windows 帐户。", ex);
                }
                finally
                {
                    if (savedSecret != null) CryptographicOperations.ZeroMemory(savedSecret);
                    CryptographicOperations.ZeroMemory(outSecret);
                }

            }
            PushCoreConfigLocked();
            int port = SLinkNative.slink_start(_handle, EnableLanDiscovery ? 1 : 0);
            if (port < 0)
                throw new IOException("互联网络监听启动失败，请检查防火墙或端口设置。");
            _coreRunning = true;
        }
        _ = Task.Run(CleanupExpiredClipCache);
    }

    internal void CleanupExpiredClipCache()
    {
        try
        {
            var cacheDir = Path.Combine(_paths.LocalDataDirectory, "Interconnect", "ClipCache");
            if (!Directory.Exists(cacheDir)) return;
            var cutoff = DateTime.UtcNow.AddHours(-24);
            foreach (var dir in Directory.EnumerateDirectories(cacheDir))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                        Directory.Delete(dir, recursive: true);
                }
                catch { /* Skip in-use cache items */ }
            }
            var imgCutoff = DateTime.UtcNow.AddHours(-2);
            foreach (var file in Directory.EnumerateFiles(cacheDir, "_img_*.png"))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < imgCutoff)
                        File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }

    private void PushCoreConfigLocked()
    {
        if (_handle == 0 || _disposed) return;
        RefreshClipboardPolicyVersion();
        // SLink creates the staging tree when receiving data. An offline destination must not
        // block configuration changes (including withdrawals of clipboard and KVM access).
        var cacheDir = Path.Combine(_paths.LocalDataDirectory, "Interconnect", "ClipCache");

        var cfg = new CoreConfiguration(
            DisplayName: Settings.DisplayName,
            Platform: "windows",
            ListenPort: Settings.ListenPort,
            ReceiveDir: Settings.ReceiveDirectory,
            ClipCacheDir: cacheDir,
            FileDropEnabled: FileDrop.IsEnabled,
            PublicDiscoverUntilUnix: (ulong)Math.Max(0, _publicDiscoverUntilUnix),
            ClipboardSyncEnabled: ClipboardSync.IsEnabled,
            ClipboardSyncText: Settings.ClipboardSyncText,
            ClipboardSyncImages: Settings.ClipboardSyncImages,
            ClipboardSyncFiles: Settings.ClipboardSyncFiles,
            ClipboardMaxMb: (uint)Math.Clamp(Settings.ClipboardMaxMb, 1, 200),
            KvmEnabled: KeyMouse.IsEnabled,
            MaintainPeerConnections: _devicesViewOpen,
            TrustedPeers: Settings.TrustedPeers.Where(p => !_revoked.Contains(p.DeviceId)).ToArray());
        var json = JsonSerializer.Serialize(cfg, CoreConfigurationJson.Default.CoreConfiguration);
        if (WithHandle(h => SLinkNative.slink_configure_json(h, json), -1) != 0)
            throw new InvalidOperationException("互联核心拒绝当前配置。");
    }

    private void StopCore()
    {
        lock (_coreLifecycle)
        {
            if (!_coreRunning) return;
            WithHandle(h => SLinkNative.slink_stop(h));
            _coreRunning = false;
        }
        lock (_activeTransfers) _activeTransfers.Clear();
        lock (_incomingDropQueue) _incomingDropQueue.Clear();
        SetTransferTooltip(null);
    }

    internal void OfferClipboardFilesDirect(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        EnsureCoreStarted();
        var pathsJson = JsonSerializer.Serialize(paths, InterconnectWireJson.Default.IReadOnlyListString);
        WithHandle(h =>
        {
            var res = SLinkNative.slink_offer_clipboard_files(h, pathsJson);
            SLinkNative.slink_string_free(res);
        });
    }

}
