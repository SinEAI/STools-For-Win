using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.Interconnect;

[Flags]
internal enum PeerAccess { None = 0, FileDrop = 1, AutoAccept = 2, Clipboard = 4, SendClipboard = 8, ClipboardFiles = 16, Kvm = 32 }

public sealed class PeerPolicyDto
{
    internal PeerPolicyDto Copy() => (PeerPolicyDto)MemberwiseClone();

    internal PeerAccess Access => (AllowFileDrop ? PeerAccess.FileDrop : 0) | (AutoAcceptFiles ? PeerAccess.AutoAccept : 0)
        | (AllowClipboard ? PeerAccess.Clipboard : 0) | (!ClipboardReceiveOnly ? PeerAccess.SendClipboard : 0)
        | (AllowClipboardFiles ? PeerAccess.ClipboardFiles : 0) | (AllowKvm ? PeerAccess.Kvm : 0);

    internal void Deny(PeerAccess access)
    {
        if (access.HasFlag(PeerAccess.FileDrop)) AllowFileDrop = false;
        if (access.HasFlag(PeerAccess.AutoAccept)) AutoAcceptFiles = false;
        if (access.HasFlag(PeerAccess.Clipboard)) AllowClipboard = false;
        if (access.HasFlag(PeerAccess.SendClipboard)) ClipboardReceiveOnly = true;
        if (access.HasFlag(PeerAccess.ClipboardFiles)) AllowClipboardFiles = false;
        if (access.HasFlag(PeerAccess.Kvm)) AllowKvm = false;
    }

    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("public_key_hex")] public string PublicKeyHex { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "windows";
    [JsonPropertyName("allow_file_drop")] public bool AllowFileDrop { get; set; } = true;
    [JsonPropertyName("auto_accept_files")] public bool AutoAcceptFiles { get; set; } = true;
    [JsonPropertyName("allow_clipboard")] public bool AllowClipboard { get; set; }
    [JsonPropertyName("clipboard_receive_only")] public bool ClipboardReceiveOnly { get; set; }
    [JsonPropertyName("allow_clipboard_files")] public bool AllowClipboardFiles { get; set; } = true;
    [JsonPropertyName("allow_kvm")] public bool AllowKvm { get; set; }
    [JsonPropertyName("kvm_side")] public byte KvmSide { get; set; } = (byte)ScreenEdge.Right;
    [JsonPropertyName("swap_ctrl_cmd")] public bool SwapCtrlCmd { get; set; } = true;
    [JsonPropertyName("invert_scroll")] public bool InvertScroll { get; set; }
    [JsonPropertyName("last_endpoint")] public string? LastEndpoint { get; set; }
}

public sealed class PeerCapabilitiesDto
{
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("trusts_us")] public bool TrustsUs { get; set; }
    [JsonPropertyName("file_drop_mode")] public string FileDropMode { get; set; } = "off"; // "off" | "ask" | "auto"
    [JsonPropertyName("clipboard_mode")] public string ClipboardMode { get; set; } = "off"; // "off" | "receive_only" | "bidirectional"
    [JsonPropertyName("clipboard_files")] public bool ClipboardFiles { get; set; }
    [JsonPropertyName("clipboard_max_mb")] public uint ClipboardMaxMb { get; set; } = 20;
    [JsonPropertyName("kvm_ready")] public bool KvmReady { get; set; }
    [JsonPropertyName("kvm_side_for_us")] public byte KvmSideForUs { get; set; } = (byte)ScreenEdge.Right;
}

public sealed class PeerSnapshotDto
{
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("platform")] public string Platform { get; set; } = "windows";
    [JsonPropertyName("endpoint")] public string? Endpoint { get; set; }
    [JsonPropertyName("online")] public bool Online { get; set; }
    [JsonPropertyName("connected")] public bool Connected { get; set; }
    [JsonPropertyName("trusted")] public bool Trusted { get; set; }
    [JsonPropertyName("public_file_drop")] public bool PublicFileDrop { get; set; }
    [JsonPropertyName("remote_revoked_trust")] public bool RemoteRevokedTrust { get; set; }
    [JsonPropertyName("rtt_ms")] public int? RttMs { get; set; }
    [JsonPropertyName("verification_code")] public string? VerificationCode { get; set; }
    [JsonPropertyName("pending_incoming_pair")] public string? PendingIncomingPair { get; set; }
    [JsonPropertyName("policy")] public PeerPolicyDto? Policy { get; set; }
    [JsonPropertyName("remote_caps")] public PeerCapabilitiesDto? RemoteCapabilities { get; set; }

    [JsonIgnore]
    public bool CanReceiveOurFileDrop => Trusted
        ? (!RemoteRevokedTrust && (RemoteCapabilities == null || (RemoteCapabilities.TrustsUs && RemoteCapabilities.FileDropMode != "off")))
        : PublicFileDrop;

    [JsonIgnore]
    public bool CanSendFilesNow => Online && (Trusted ? (Policy?.AllowFileDrop == true && CanReceiveOurFileDrop) : PublicFileDrop);

    [JsonIgnore]
    public bool IsKvmMutuallyReady => Connected && Trusted && !RemoteRevokedTrust &&
        Policy is { AllowKvm: true } &&
        RemoteCapabilities is { TrustsUs: true, KvmReady: true };

    [JsonIgnore]
    public bool IsClipboardDeadlockedReceiveOnly => Trusted &&
        Policy is { AllowClipboard: true, ClipboardReceiveOnly: true } &&
        RemoteCapabilities is { TrustsUs: true, ClipboardMode: "receive_only" };

    [JsonIgnore]
    public bool IsClipboardMutuallyActive => Connected && Trusted && !RemoteRevokedTrust &&
        Policy is { AllowClipboard: true } &&
        (RemoteCapabilities == null || (RemoteCapabilities.TrustsUs && RemoteCapabilities.ClipboardMode != "off")) &&
        !IsClipboardDeadlockedReceiveOnly;

    public static ScreenEdge OppositeEdge(ScreenEdge side) => side switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        _ => ScreenEdge.Top
    };
}

public sealed class EngineSnapshotDto
{
    [JsonPropertyName("running")] public bool Running { get; set; }
    [JsonPropertyName("device_id")] public string DeviceId { get; set; } = "";
    [JsonPropertyName("listen_port")] public ushort ListenPort { get; set; }
    [JsonPropertyName("local_addresses")] public List<string> LocalAddresses { get; set; } = [];
    [JsonPropertyName("peers")] public List<PeerSnapshotDto> Peers { get; set; } = [];
}

public sealed record PairPromptInfo(
    string SessionId,
    string PeerId,
    string PeerName,
    string Platform,
    string VerificationCode,
    bool Incoming);

public sealed record IncomingDropPromptInfo(
    string TransferId,
    string PeerId,
    string PeerName,
    IReadOnlyList<string> FileNames,
    long TotalBytes,
    bool Trusted,
    int TotalItems = 1);

public sealed record CapabilityRequestPromptInfo(
    string PeerId,
    string PeerName,
    string Feature,
    DateTimeOffset RequestedAt)
{
    public static string FeatureLabel(string feature) => feature switch
    {
        "file_drop" => "文件投送",
        "clipboard" => "同步剪贴",
        "kvm" => "键鼠共享",
        _ => feature
    };
}

public sealed record RemoteClipboardOfferInfo(
    string OfferId,
    string PeerId,
    string PeerName,
    IReadOnlyList<string> FileNames,
    long TotalBytes,
    int TotalItems);

public sealed record ActiveTransferInfo(
    string TransferId,
    string PeerId,
    string PeerName,
    string Title,
    int TotalItems,
    long TransferredBytes,
    long TotalBytes,
    double BytesPerSecond,
    bool Sending)
{
    public int Percent => TotalBytes > 0 ? (int)Math.Min(100L, TransferredBytes * 100L / TotalBytes) : 100;
}

public sealed record RecentTransferInfo(
    string TransferId,
    string PeerName,
    string Title,
    long TotalBytes,
    bool Sending,
    bool Succeeded,
    string StatusText,
    string? RevealPath,
    DateTimeOffset CompletedAt);

public sealed class InterconnectSettings
{
    public string DisplayName { get; set; } = Environment.MachineName;
    public ushort ListenPort { get; set; }
    public string ReceiveDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public bool ExplorerContextMenu { get; set; } = true;
    public int ClipboardMaxMb { get; set; } = 20;
    public bool ClipboardSyncText { get; set; } = true;
    public bool ClipboardSyncImages { get; set; } = true;
    public bool ClipboardSyncFiles { get; set; } = true;
    public bool ClipboardAutoPullSmallFiles { get; set; } = true;
    public bool KvmBlockWhileDragging { get; set; } = true;
    public bool KvmEdgeGuard { get; set; } = true;
    public string KvmReturnShortcut { get; set; } = "Ctrl+Alt+F1";
    public string KvmSwitchShortcut { get; set; } = "Ctrl+Alt+F2";
    public List<PeerPolicyDto> TrustedPeers { get; set; } = [];

    internal InterconnectSettings CopyOptions()
    {
        var copy = (InterconnectSettings)MemberwiseClone();
        copy.TrustedPeers = []; // Trust changes have their own persistence and revocation rules.
        return copy;
    }
}


public sealed record KvmRemoteStatus(string PeerName, ScreenEdge Side, string ReturnShortcut);
