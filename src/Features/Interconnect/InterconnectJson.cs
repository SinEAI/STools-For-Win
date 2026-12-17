using System.Text.Json.Serialization;

namespace STools.Features.Interconnect;

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(InterconnectSettings))]
[JsonSerializable(typeof(HashSet<string>))]
[JsonSerializable(typeof(Dictionary<string, PeerAccess>))]
internal partial class InterconnectSettingsJson : JsonSerializerContext;

[JsonSerializable(typeof(EngineSnapshotDto))]
[JsonSerializable(typeof(PeerPolicyDto))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(ShellCommandMessage))]
internal partial class InterconnectWireJson : JsonSerializerContext;

internal sealed record CoreConfiguration(
    string DisplayName, string Platform, ushort ListenPort, string ReceiveDir, string ClipCacheDir,
    bool FileDropEnabled, ulong PublicDiscoverUntilUnix, bool ClipboardSyncEnabled, bool ClipboardSyncText,
    bool ClipboardSyncImages, bool ClipboardSyncFiles, uint ClipboardMaxMb, bool KvmEnabled,
    bool MaintainPeerConnections, PeerPolicyDto[] TrustedPeers);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(CoreConfiguration))]
internal partial class CoreConfigurationJson : JsonSerializerContext;
