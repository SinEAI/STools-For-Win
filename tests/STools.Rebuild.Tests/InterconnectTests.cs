using System.Drawing;
using System.Text;
using Microsoft.Win32;
using STools.Contracts;
using STools.Features.Interconnect;
using STools.Platform.Windows;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class InterconnectTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "STools.InterconnectTests", Guid.NewGuid().ToString("N"));

    private (DataPaths Paths, SecretVault Vault) CreateNodeEnv(string name)
    {
        var baseDir = Path.Combine(_root, name);
        var paths = new DataPaths(Path.Combine(baseDir, "Settings"), Path.Combine(baseDir, "Local"), Path.Combine(baseDir, "Logs"));
        var vault = new SecretVault(Path.Combine(paths.SettingsDirectory, "Vault"));
        return (paths, vault);
    }

    [Fact]
    public void ListenerRegistrationFailureWithdrawsNativeClipboardCapability()
    {
        var (paths, vault) = CreateNodeEnv("listener-unavailable");
        using var hub = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false) { CreateClipboardListener = _ => throw new InvalidOperationException("denied") };
        Assert.Equal("denied", Assert.Throws<InvalidOperationException>(hub.ClipboardSync.Enable).Message);
        Assert.False(hub.ClipboardSync.IsEnabled);
        Assert.False(hub.Snapshot().Running);
        hub.FileDrop.Enable();
        Assert.Equal("denied", Assert.Throws<InvalidOperationException>(hub.ClipboardSync.Enable).Message);
        Assert.False(hub.ClipboardSync.IsEnabled);
        Assert.True(hub.Snapshot().Running);
        Assert.True(hub.FileDrop.IsEnabled);
    }

    [Fact]
    public void FailedSettingsSaveCannotExpandAutomaticClipboardTransfers()
    {
        var (paths, vault) = CreateNodeEnv("locked-clip-options");
        using var hub = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        var settings = hub.Settings;
        settings.ClipboardAutoPullSmallFiles = false;
        settings.ClipboardMaxMb = 2;
        settings.ClipboardSyncImages = false;
        settings.DisplayName = "test-device";
        settings.ReceiveDirectory = paths.LocalDataDirectory;
        hub.SaveSettings();
        using (File.Open(Path.Combine(paths.SettingsDirectory, "Interconnect.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            settings.ClipboardAutoPullSmallFiles = true;
            settings.ClipboardMaxMb = 200;
            settings.ClipboardSyncImages = true;
            settings.ClipboardSyncText = false;
            settings.DisplayName = "unsaved";
            settings.ReceiveDirectory = "unsaved";
            Assert.Throws<IOException>(hub.SaveSettings);
            Assert.Equal("test-device", settings.DisplayName);
            Assert.Equal(paths.LocalDataDirectory, settings.ReceiveDirectory);
            Assert.False(settings.ClipboardAutoPullSmallFiles);
            Assert.Equal(2, settings.ClipboardMaxMb);
            Assert.False(settings.ClipboardSyncImages);
            Assert.False(settings.ClipboardSyncText);
            settings.ClipboardSyncText = true;
            Assert.Throws<IOException>(hub.SaveSettings);
            Assert.False(settings.ClipboardSyncText);
        }
        hub.SaveSettings();
        using var reopened = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        Assert.False(reopened.Settings.ClipboardAutoPullSmallFiles);
        Assert.Equal(2, reopened.Settings.ClipboardMaxMb);
    }

    [Fact]
    public void PermissionDialogCannotSaveAnEditAfterFeatureEnableFails()
    {
        var (paths, vault) = CreateNodeEnv("failed-dialog");
        using var hub = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableToolCallback: _ => false, enableOsHooks: false);
        hub.Settings.TrustedPeers.Add(new PeerPolicyDto { DeviceId = "fixture", AllowFileDrop = false });
        hub.SaveSettings();
        var draft = hub.Snapshot().Peers.Single().Policy!;
        draft.AllowClipboard = true;
        Assert.False(hub.Settings.TrustedPeers.Single().AllowClipboard);
        Assert.Throws<InvalidOperationException>(() => hub.EditPeerPolicy("fixture", hub.FileDrop, p => p.AllowFileDrop = true));
        Assert.Throws<InvalidOperationException>(() => hub.EditPeerPolicy("fixture", hub.ClipboardSync, p => p.AllowClipboard = true));
        Assert.Throws<InvalidOperationException>(() => hub.EditPeerPolicy("fixture", hub.KeyMouse, p => p.AllowKvm = true));
        hub.SaveSettings();
        using var reopened = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        var peer = reopened.Settings.TrustedPeers.Single();
        Assert.False(peer.AllowFileDrop || peer.AllowClipboard || peer.AllowKvm);
    }

    [Fact]
    public void FailedFirstKvmHookCannotGrantAccessViaPromptOrSettingsAfterRestart()
    {
        var (paths, vault) = CreateNodeEnv("failed-first-grant");
        using (var hub = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false) { StartKvmHook = _ => throw new InvalidOperationException("hook failure") })
        {
            string publicKey = "58" + new string('6', 62); // Ed25519 base point, no private material
            string peerId = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Convert.FromHexString(publicKey)));
            hub.Settings.TrustedPeers.Add(new PeerPolicyDto { DeviceId = peerId, DisplayName = "Fixture", PublicKeyHex = publicKey, AllowClipboard = true });
            hub.SaveSettings();
            void AssertNoSavedGrant()
            {
                // The engine may independently refresh display names in the same file.
                using var reader = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
                    enableLanDiscovery: false, enableOsHooks: false);
                var peer = Assert.Single(reader.Settings.TrustedPeers);
                Assert.Equal(peerId, peer.DeviceId);
                Assert.False(peer.AllowKvm);
                Assert.True(peer.AllowClipboard);
            }
            Assert.Equal("hook failure", Assert.Throws<InvalidOperationException>(() =>
                hub.AcceptCapabilityRequest(peerId, "kvm")).Message);
            Assert.False(hub.Settings.TrustedPeers.Single().AllowKvm);
            AssertNoSavedGrant();
            var live = hub.Settings.TrustedPeers.Single();
            live.AllowKvm = true;
            Assert.Equal("hook failure", Assert.Throws<InvalidOperationException>(() => hub.UpdatePeerPolicy(live)).Message);
            Assert.False(hub.Settings.TrustedPeers.Single().AllowKvm);
            AssertNoSavedGrant();
            hub.SaveSettings();
        }
        using var reopened = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        Assert.False(reopened.Settings.TrustedPeers.Single().AllowKvm);
        Assert.True(reopened.Settings.TrustedPeers.Single().AllowClipboard);
    }

    [Fact]
    public async Task UnavailableInboxDoesNotBlockOtherFeaturesOrTheirShutdown()
    {
        var (paths, vault) = CreateNodeEnv("offline-inbox");
        Directory.CreateDirectory(_root);
        var unavailable = Path.Combine(_root, "not-a-directory");
        File.WriteAllText(unavailable, "fixture");
        using var hub = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        hub.Settings.ReceiveDirectory = Path.Combine(unavailable, "inbox");
        hub.KeyMouse.Enable();
        hub.ClipboardSync.Enable();
        Assert.True(hub.Snapshot().Running);
        hub.KeyMouse.Disable();
        Assert.False(hub.KeyMouse.IsEnabled);
        Assert.True(hub.Snapshot().Running);
        await Assert.ThrowsAsync<IOException>(() => hub.RespondFileDropAsync("expired", true));
        hub.ClipboardSync.Disable();
        Assert.False(hub.Snapshot().Running);
        Assert.Equal("fixture", File.ReadAllText(unavailable));
    }

    [Fact]
    public void EngineLifecycleStartsOnlyWhenNeededAndStopsWhenAllScenariosClose()
    {
        var (paths, vault) = CreateNodeEnv("lifecycle");
        var hub = new HostHub();
        using var ic = new InterconnectHub(paths, vault, new SyncDispatch(), hub, (_, _) => { }, enableLanDiscovery: false);

        // Initially L1 zero-cost: Rust engine is not running
        Assert.False(ic.Snapshot().Running);

        // Opening Devices view starts engine on ephemeral port
        ic.SetDevicesViewOpen(true);
        var snap1 = ic.Snapshot();
        Assert.True(snap1.Running);
        Assert.True(snap1.ListenPort > 0);
        Assert.NotEmpty(snap1.DeviceId);

        // Enabling FileDrop keeps engine running even after leaving Devices view
        ic.FileDrop.Enable();
        ic.SetDevicesViewOpen(false);
        Assert.True(ic.Snapshot().Running);

        // Disabling last scenario stops the Rust listener cleanly
        ic.FileDrop.Disable();
        Assert.False(ic.Snapshot().Running);

        // Identity key is persisted via DPAPI so DeviceId remains stable across restarts
        using var reopened = new InterconnectHub(paths, vault, new SyncDispatch(), hub, (_, _) => { }, enableLanDiscovery: false);
        reopened.SetDevicesViewOpen(true);
        Assert.Equal(snap1.DeviceId, reopened.Snapshot().DeviceId);
    }

    [Fact]
    public void IdentityMustBeDurableBeforeStartingAndSurviveReadFailure()
    {
        var (paths, vault) = CreateNodeEnv("identity");
        var vaultDir = Directory.CreateDirectory(Path.Combine(paths.SettingsDirectory, "Vault"));
        var file = Path.Combine(vaultDir.FullName, "Secrets.json");
        File.WriteAllText(file, "{}");
        InterconnectHub Open() => new(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        string deviceId;
        using (var hub = Open())
        {
            using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                hub.SetDevicesViewOpen(true);
                Assert.Contains("未能保存", hub.DevicesViewError);
                Assert.False(hub.Snapshot().Running);
                Assert.Equal("{}", File.ReadAllText(file));
            }
            hub.SetDevicesViewOpen(true);
            Assert.True(hub.Snapshot().Running);
            deviceId = hub.Snapshot().DeviceId;
        }

        var original = File.ReadAllBytes(file);
        using var reopened = Open();
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            reopened.SetDevicesViewOpen(true);
            Assert.NotNull(reopened.DevicesViewError);
            Assert.False(reopened.Snapshot().Running);
        }
        reopened.SetDevicesViewOpen(true);
        Assert.True(reopened.Snapshot().Running);
        Assert.Equal(deviceId, reopened.Snapshot().DeviceId);
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"TrustedPeers":null}""")]
    [InlineData("""{"TrustedPeers":[null]}""")]
    [InlineData("""{"TrustedPeers":[{"device_id":null}]}""")]
    [InlineData("""{"TrustedPeers":[{"device_id":"a","platform":null}]}""")]
    [InlineData("""{"TrustedPeers":[{"device_id":"a"},{"device_id":"a"}]}""")]
    public void InvalidPeerSettingsAllowHubConstructionButBlockStartupAndWrites(string invalid)
    {
        var (paths, vault) = CreateNodeEnv("invalid-settings");
        Directory.CreateDirectory(paths.SettingsDirectory);
        var file = Path.Combine(paths.SettingsDirectory, "Interconnect.json");
        File.WriteAllText(file, invalid);
        using var hub = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        Assert.Empty(hub.Snapshot().Peers);
        hub.SetDevicesViewOpen(true);
        Assert.Contains("Interconnect.json", hub.DevicesViewError);
        Assert.Contains("重启", hub.DevicesViewError);
        Assert.False(hub.Snapshot().Running);
        Assert.Throws<IOException>(hub.ClipboardSync.Enable);
        Assert.Throws<IOException>(hub.SaveSettings);
        Assert.Throws<IOException>(hub.RetryTrustSave);
        Assert.Throws<IOException>(() => hub.RemoveTrustedPeer("a"));
        Assert.Throws<IOException>(() => hub.UpdatePeerPolicy(new PeerPolicyDto { DeviceId = "a" }));
        Assert.Equal(invalid, File.ReadAllText(file));
        Assert.Single(Directory.EnumerateFiles(paths.SettingsDirectory));
    }

    [Fact]
    public void LockedInterconnectSettingsCannotBeOverwrittenByDefaultsAfterUnlock()
    {
        var (paths, vault) = CreateNodeEnv("locked-settings");
        Directory.CreateDirectory(paths.SettingsDirectory);
        var file = Path.Combine(paths.SettingsDirectory, "Interconnect.json");
        File.WriteAllText(file, """{"DisplayName":"original"}""");
        InterconnectHub Open() => new(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        InterconnectHub locked;
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            locked = Open();
        using (locked)
            Assert.Throws<IOException>(locked.SaveSettings);
        using var restarted = Open();
        Assert.Null(restarted.DevicesViewError);
        Assert.Equal("original", restarted.Settings.DisplayName);
    }

    [Fact]
    public void InterconnectSettingsCanReloadAfterUnlockAndBackupResetWhenCorrupt()
    {
        var (paths, vault) = CreateNodeEnv("recover-settings");
        Directory.CreateDirectory(paths.SettingsDirectory);
        var file = Path.Combine(paths.SettingsDirectory, "Interconnect.json");
        File.WriteAllText(file, """{"DisplayName":"original"}""");
        InterconnectHub Open() => new(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);

        InterconnectHub blocked;
        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            blocked = Open();
        using (blocked)
        {
            Assert.True(blocked.SettingsReadFailed);
            Assert.True(blocked.TryReloadSettings());
            Assert.False(blocked.SettingsReadFailed);
            Assert.Equal("original", blocked.Settings.DisplayName);
        }

        File.WriteAllText(file, "{broken");
        using var corrupt = Open();
        Assert.True(corrupt.SettingsReadFailed);
        Assert.False(corrupt.TryReloadSettings());
        Assert.True(corrupt.BackupAndResetSettings());
        Assert.False(corrupt.SettingsReadFailed);
        corrupt.SaveSettings();
        Assert.NotEmpty(Directory.GetFiles(paths.SettingsDirectory, "Interconnect.json.corrupt.*.bak"));
    }

    [Theory]
    [InlineData("bad-json")]
    [InlineData("wrong-purpose")]
    [InlineData("wrong-length")]
    [InlineData("empty")]
    public void InvalidIdentityNeverGetsReplaced(string failure)
    {
        var (paths, vault) = CreateNodeEnv("invalid-identity");
        const string key = "slink.identity.ed25519.v1", purpose = "STools.SLink.Identity.v1";
        var vaultDir = Directory.CreateDirectory(Path.Combine(paths.SettingsDirectory, "Vault"));
        var file = Path.Combine(vaultDir.FullName, "Secrets.json");
        if (failure == "bad-json") File.WriteAllText(file, "{");
        else if (failure == "empty") File.WriteAllText(file, """{"slink.identity.ed25519.v1":""}""");
        else Assert.True(vault.WriteBytes(key, new byte[failure == "wrong-length" ? 31 : 32],
            failure == "wrong-purpose" ? "other-purpose" : purpose));
        var original = File.ReadAllBytes(file);
        Assert.False(vault.TryAddBytes(key, new byte[32], purpose));
        using var hub = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false);
        Assert.Throws<IOException>(hub.FileDrop.Enable);
        Assert.False(hub.FileDrop.IsEnabled);
        Assert.False(hub.Snapshot().Running);
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task LoopbackZeroTypingNumericPairAndFileDropRoundTrip()
    {
        var (pathsA, vaultA) = CreateNodeEnv("nodeA");
        var (pathsB, vaultB) = CreateNodeEnv("nodeB");
        var recvB = Path.Combine(_root, "ReceivedOnB");

        PairPromptInfo? incomingPromptOnB = null;
        var pairCompletedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileReceivedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var hubA = new InterconnectHub(pathsA, vaultA, new SyncDispatch(), new HostHub(), (_, _) => { }, enableLanDiscovery: false);
        using var hubB = new InterconnectHub(pathsB, vaultB, new SyncDispatch(), new HostHub(), (title, _) =>
        {
            if (title == "文件投送") fileReceivedTcs.TrySetResult();
        }, enableLanDiscovery: false);

        hubA.Settings.DisplayName = "Studio-Win";
        hubB.Settings.DisplayName = "MacBook-Pro";
        hubB.Settings.ReceiveDirectory = recvB;
        hubA.SaveSettings();
        hubB.SaveSettings();

        hubB.PairPromptReceived += prompt =>
        {
            if (prompt.Incoming) incomingPromptOnB = prompt;
        };
        hubA.Changed += () =>
        {
            if (hubA.Snapshot().Peers.Any(p => p.Trusted))
                pairCompletedTcs.TrySetResult();
        };

        hubA.FileDrop.Enable();
        hubB.FileDrop.Enable();

        ushort portB = hubB.Snapshot().ListenPort;
        Assert.True(portB > 0);

        // Manual loopback probe + zero-typing 4-digit numeric SAS pairing
        string peerBId = await hubA.ProbeManualAsync($"127.0.0.1:{portB}");
        Assert.Equal(hubB.Snapshot().DeviceId, peerBId);

        var (sessionOnA, codeOnA) = await hubA.BeginPairAsync(peerBId);
        Assert.Equal(4, codeOnA.Length);
        Assert.All(codeOnA, ch => Assert.InRange(ch, '0', '9'));

        for (int i = 0; i < 40 && incomingPromptOnB == null; i++)
            await Task.Delay(50);

        Assert.NotNull(incomingPromptOnB);
        Assert.Equal(codeOnA, incomingPromptOnB!.VerificationCode);

        hubB.RespondPair(incomingPromptOnB.SessionId, accepted: true);
        Assert.DoesNotContain(hubA.Snapshot().Peers, p => p.Trusted);
        hubA.RespondPair(sessionOnA, true);
        await pairCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains(hubA.Settings.TrustedPeers, p => p.DeviceId == peerBId);
        Assert.Contains(hubB.Settings.TrustedPeers, p => p.DeviceId == hubA.Snapshot().DeviceId);

        var grantA = hubA.Settings.TrustedPeers.Single(p => p.DeviceId == peerBId);
        var grantB = hubB.Settings.TrustedPeers.Single(p => p.DeviceId == hubA.Snapshot().DeviceId);
        Assert.False(grantA.AllowFileDrop);
        Assert.False(grantB.AutoAcceptFiles);
        grantA.AllowFileDrop = grantB.AllowFileDrop = grantB.AutoAcceptFiles = true;
        hubA.UpdatePeerPolicy(grantA);
        hubB.UpdatePeerPolicy(grantB);
        await WaitForPeerAsync(() => hubA.Snapshot().Peers.Any(p => p.Connected && p.RemoteCapabilities?.FileDropMode == "auto"));

        // Send a real file from A to B and verify byte-exact SHA-256 arrival
        var srcFile = Path.Combine(_root, "design-spec.txt");
        var payload = "SinE STools v0.5 NextGen Cross-Platform Payload 🚀\nLine 2";
        File.WriteAllText(srcFile, payload, Encoding.UTF8);

        await hubA.SendFilesAsync(peerBId, [srcFile]);
        await fileReceivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var landed = Path.Combine(recvB, "design-spec.txt");
        Assert.True(File.Exists(landed));
        Assert.Equal(payload, File.ReadAllText(landed, Encoding.UTF8));

        // A regular file on the receiving disk prevents this ordinary subdirectory from being created.
        var sourceFolder = Directory.CreateDirectory(Path.Combine(_root, "handoff")).FullName;
        Directory.CreateDirectory(Path.Combine(sourceFolder, "notes"));
        File.WriteAllText(Path.Combine(sourceFolder, "notes", "index.txt"), "fixture");
        var targetFolder = Directory.CreateDirectory(Path.Combine(recvB, "handoff")).FullName;
        var existing = Path.Combine(targetFolder, "notes");
        File.WriteAllText(existing, "keep");

        await hubA.SendFilesAsync(peerBId, [sourceFolder]);
        const string failedRelative = "handoff/notes";
        for (int i = 0; i < 100; i++)
        {
            if (hubA.RecentTransfers.Any(r => r.StatusText.Contains(failedRelative)) &&
                hubB.RecentTransfers.Any(r => r.StatusText.Contains(failedRelative))) break;
            await Task.Delay(50);
        }
        var sendFailure = Assert.Single(hubA.RecentTransfers, r => r.StatusText.Contains(failedRelative));
        var receiveFailure = Assert.Single(hubB.RecentTransfers, r => r.StatusText.Contains(failedRelative));
        Assert.True(sendFailure.Sending);
        Assert.False(receiveFailure.Sending);
        Assert.False(sendFailure.Succeeded);
        Assert.False(receiveFailure.Succeeded);
        Assert.Equal(sendFailure.TransferId, receiveFailure.TransferId);
        Assert.Equal(sendFailure.StatusText, receiveFailure.StatusText);
        Assert.Contains("清单索引 1", sendFailure.StatusText);
        Assert.Contains("尚有 2 项未完成", sendFailure.StatusText);
        Assert.DoesNotContain(recvB, sendFailure.StatusText);
        Assert.Equal("keep", File.ReadAllText(existing));
    }

    [Theory]
    [InlineData(0x41, 0x04)] // A
    [InlineData(0x5A, 0x1D)] // Z
    [InlineData(0x31, 0x1E)] // 1
    [InlineData(0x0D, 0x28)] // Enter
    [InlineData(0x25, 0x50)] // Left Arrow
    [InlineData(0x70, 0x3A)] // F1
    [InlineData(0xA2, 0xE0)] // Left Ctrl
    [InlineData(0x5B, 0xE3)] // Left Win / Super
    [InlineData(0x90, 0x53)] // NumLock
    [InlineData(0x6F, 0x54)] // Keypad /
    [InlineData(0x61, 0x59)] // Keypad 1
    [InlineData(0x60, 0x62)] // Keypad 0
    [InlineData(0x5D, 0x65)] // Context Menu / Apps
    public void HidKeyMapRoundTripsStandardKeys(ushort vk, ushort expectedHid)
    {
        ushort hid = HidKeyMap.VkToHid(vk);
        Assert.Equal(expectedHid, hid);
        Assert.Equal(vk, HidKeyMap.HidToVk(hid));
    }

    [Fact]
    public void HidKeyMapDistinguishesKeypadEnterAndKvmChecksWinModifier()
    {
        Assert.Equal((ushort)0x28, HidKeyMap.VkToHid(0x0D, extended: false));
        Assert.Equal((ushort)0x58, HidKeyMap.VkToHid(0x0D, extended: true));
        Assert.Equal((ushort)0x0D, HidKeyMap.HidToVk(0x58, out bool isKeypadEnterExtended));
        Assert.True(isKeypadEnterExtended);

        uint winCtrl = HotkeyChord.ModCtrl | HotkeyChord.ModWin;
        Assert.True(KvmWindowsHook.MatchesModifierMask(winCtrl, ctrl: true, alt: false, shift: false, win: true));
        Assert.False(KvmWindowsHook.MatchesModifierMask(winCtrl, ctrl: true, alt: false, shift: false, win: false));
        Assert.False(KvmWindowsHook.MatchesModifierMask(HotkeyChord.ModCtrl, ctrl: true, alt: false, shift: false, win: true));
    }

    [Fact]
    public async Task UntrustedPublicDropPromptsAndRequiresExplicitAcceptance()
    {
        var (pathsA, vaultA) = CreateNodeEnv("pubA");
        var (pathsB, vaultB) = CreateNodeEnv("pubB");
        var recvB = Path.Combine(_root, "PubRecvB");
        Directory.CreateDirectory(recvB);

        var prompt1Tcs = new TaskCompletionSource<IncomingDropPromptInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompt2Tcs = new TaskCompletionSource<IncomingDropPromptInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int promptCount = 0;

        using var hubA = new InterconnectHub(pathsA, vaultA, new SyncDispatch(), new HostHub(), (_, _) => { }, enableLanDiscovery: false);
        using var hubB = new InterconnectHub(pathsB, vaultB, new SyncDispatch(), new HostHub(), (title, _) =>
        {
            if (title == "文件投送") receivedTcs.TrySetResult();
        }, enableLanDiscovery: false);

        hubA.Settings.DisplayName = "Guest-Sender";
        hubB.Settings.DisplayName = "Host-Receiver";
        hubB.Settings.ReceiveDirectory = recvB;
        hubA.SaveSettings();
        hubB.SaveSettings();

        hubB.IncomingDropPromptReceived += prompt =>
        {
            if (Interlocked.Increment(ref promptCount) == 1) prompt1Tcs.TrySetResult(prompt);
            else prompt2Tcs.TrySetResult(prompt);
        };

        hubA.FileDrop.Enable();
        hubB.FileDrop.Enable();
        hubB.EnablePublicDiscoverForMinutes(10);

        ushort portB = hubB.Snapshot().ListenPort;
        string peerBId = await hubA.ProbeManualAsync($"127.0.0.1:{portB}");

        // 1. Send while untrusted -> must pause for confirmation; rejecting must NOT land file
        var rejectedFile = Path.Combine(_root, "rejected.txt");
        File.WriteAllText(rejectedFile, "should-not-land");
        await hubA.SendFilesAsync(peerBId, [rejectedFile]);

        var prompt1 = await prompt1Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(prompt1.Trusted);
        Assert.False(File.Exists(Path.Combine(recvB, "rejected.txt")));

        hubB.RespondFileDrop(prompt1.TransferId, accepted: false);
        await Task.Delay(120);
        Assert.False(File.Exists(Path.Combine(recvB, "rejected.txt")));

        // 2. Send second file and accept -> must land with exact content
        var acceptedFile = Path.Combine(_root, "accepted.txt");
        File.WriteAllText(acceptedFile, "approved-public-payload");
        await hubA.SendFilesAsync(peerBId, [acceptedFile]);

        var prompt2 = await prompt2Tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        hubB.RespondFileDrop(prompt2.TransferId, accepted: true);
        await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("approved-public-payload", File.ReadAllText(Path.Combine(recvB, "accepted.txt")));
    }

    [Fact]
    public void HostHubSharedStateSuppressesEchoAndTracksOrigin()
    {
        var hub = new HostHub();
        hub.MarkRemoteClipboardWrite("FP-123", "MacBook Air");
        Assert.True(hub.TryConsumeRemoteClipboardOrigin("FP-123", out var origin));
        Assert.Equal("MacBook Air", origin);
        Assert.False(hub.TryConsumeRemoteClipboardOrigin("FP-999", out _));
    }

    [Fact]
    public void FileDropShellMenuSyncsCascadingDevicesAndRemovesCleanly()
    {
        string testRoot = @"Software\STools_UnitTest_ShellMenu_" + Guid.NewGuid().ToString("N");
        try
        {
            var menu = new FileDropShellMenu(@"C:\Program Files\STools\STools.exe", classesSubKey: testRoot);
            var peers = new List<PeerSnapshotDto>
            {
                new()
                {
                    DeviceId = "mac01",
                    DisplayName = "MacBook Pro",
                    Platform = "macos",
                    Trusted = true,
                    Online = true,
                    Policy = new PeerPolicyDto { DeviceId = "mac01", AllowFileDrop = true }
                },
                new()
                {
                    DeviceId = "offline02",
                    DisplayName = "Offline-PC",
                    Platform = "windows",
                    Trusted = true,
                    Online = false,
                    Policy = new PeerPolicyDto { DeviceId = "offline02", AllowFileDrop = true }
                },
                new()
                {
                    DeviceId = "blocked03",
                    DisplayName = "Blocked-PC",
                    Platform = "windows",
                    Trusted = true,
                    Online = true,
                    Policy = new PeerPolicyDto { DeviceId = "blocked03", AllowFileDrop = false }
                },
                new()
                {
                    DeviceId = "remoteOff06",
                    DisplayName = "RemoteOff-Mac",
                    Platform = "macos",
                    Trusted = true,
                    Online = true,
                    Connected = true,
                    Policy = new PeerPolicyDto { DeviceId = "remoteOff06", AllowFileDrop = true },
                    RemoteCapabilities = new PeerCapabilitiesDto { TrustsUs = true, FileDropMode = "off" }
                },
                new()
                {
                    DeviceId = "nearby04",
                    DisplayName = "R&D-Laptop",
                    Platform = "windows",
                    Trusted = false,
                    Online = true,
                    PublicFileDrop = true
                },
                new()
                {
                    DeviceId = "nearbyPrivate05",
                    DisplayName = "Private-Colleague-PC",
                    Platform = "windows",
                    Trusted = false,
                    Online = true,
                    PublicFileDrop = false
                }
            };

            // Seed legacy keys to verify upgrade cleanup removes them
            using (var legacyFile = Registry.CurrentUser.CreateSubKey($@"{testRoot}\*\shell\{FileDropShellMenu.VerbKeyName}", writable: true))
                legacyFile?.SetValue("MUIVerb", "legacy");

            menu.Sync(enabled: true, peers);

            // Legacy key must be cleaned up automatically
            Assert.Null(Registry.CurrentUser.OpenSubKey($@"{testRoot}\*\shell\{FileDropShellMenu.VerbKeyName}"));

            foreach (var target in new[] { @"AllFilesystemObjects\shell" })
            {
                using var parent = Registry.CurrentUser.OpenSubKey($@"{testRoot}\{target}\{FileDropShellMenu.VerbKeyName}");
                Assert.NotNull(parent);
                Assert.Equal("STools 文件投送", parent!.GetValue("MUIVerb"));
                Assert.Equal("", parent.GetValue("SubCommands"));
                Assert.Equal("Document", parent.GetValue("MultiSelectModel"));

                using var subShell = parent.OpenSubKey("shell");
                Assert.NotNull(subShell);
                var subNames = subShell!.GetSubKeyNames().OrderBy(x => x).ToArray();
                Assert.Equal(["00_mac01", "01_nearby04"], subNames);

                using var macKey = subShell.OpenSubKey("00_mac01");
                Assert.Equal("MacBook Pro", macKey!.GetValue("MUIVerb"));
                using var macCmd = macKey.OpenSubKey("command");
                Assert.Contains("--filedrop-send \"mac01\" \"%1\"", macCmd!.GetValue("")?.ToString());

                using var nearbyKey = subShell.OpenSubKey("01_nearby04");
                Assert.Equal("R&&D-Laptop（附近临时）", nearbyKey!.GetValue("MUIVerb"));
            }

            // When nearby device goes offline, stale subkey must disappear immediately
            menu.Sync(enabled: true, [peers[0]]);
            using (var subShell = Registry.CurrentUser.OpenSubKey($@"{testRoot}\AllFilesystemObjects\shell\{FileDropShellMenu.VerbKeyName}\shell"))
            {
                Assert.Equal(["00_mac01"], subShell!.GetSubKeyNames().OrderBy(x => x).ToArray());
            }

            // When 0 devices are online, show clean status item without extra clutter
            menu.Sync(enabled: true, []);
            using (var subShell = Registry.CurrentUser.OpenSubKey($@"{testRoot}\AllFilesystemObjects\shell\{FileDropShellMenu.VerbKeyName}\shell"))
            {
                Assert.Equal(["99_none"], subShell!.GetSubKeyNames().OrderBy(x => x).ToArray());
                using var noneKey = subShell.OpenSubKey("99_none");
                Assert.Equal("暂无在线设备", noneKey!.GetValue("MUIVerb"));
            }

            var otherCopy = new FileDropShellMenu(@"C:\Other\STools.exe", classesSubKey: testRoot);
            otherCopy.Remove();
            using (var parent = Registry.CurrentUser.OpenSubKey($@"{testRoot}\AllFilesystemObjects\shell\{FileDropShellMenu.VerbKeyName}"))
                Assert.NotNull(parent);

            // Disabling FileDrop / context menu removes its own HKCU trees completely
            menu.Sync(enabled: false, []);
            Assert.Null(Registry.CurrentUser.OpenSubKey($@"{testRoot}\AllFilesystemObjects\shell\{FileDropShellMenu.VerbKeyName}"));
            Assert.Null(Registry.CurrentUser.OpenSubKey($@"{testRoot}\*\shell\{FileDropShellMenu.VerbKeyName}"));
            Assert.Null(Registry.CurrentUser.OpenSubKey($@"{testRoot}\Directory\shell\{FileDropShellMenu.VerbKeyName}"));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testRoot, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void ClipboardImagePngAndDibConversionRoundTripsFaithfully()
    {
        byte[] srcPng;
        using (var bmp = new NativeBitmap(48, 32))
        {
            using (var g = new NativeSurfacePainter(bmp))
            {
                g.Clear(Color.White);
                g.FillRect(new RectangleF(2, 2, 16, 12), Color.FromArgb(255, 220, 40, 50));
                g.FillRect(new RectangleF(24, 14, 18, 12), Color.FromArgb(255, 30, 90, 210));
            }
            srcPng = bmp.ToPngBytes();
        }

        var dib = WindowsClipboard.EncodePngToDib(srcPng);
        Assert.True(dib.Length >= 40 + 48 * 32 * 4);
        Assert.Equal(40, BitConverter.ToInt32(dib, 0));
        Assert.Equal(48, BitConverter.ToInt32(dib, 4));
        Assert.Equal(32, BitConverter.ToInt32(dib, 8));

        var roundTrippedPng = WindowsClipboard.DecodeDibToPng(dib);
        Assert.NotNull(roundTrippedPng);
        using var decoded = WicImaging.Decode(roundTrippedPng!);
        Assert.Equal(48, decoded.Width);
        Assert.Equal(32, decoded.Height);
        var pRed = decoded.GetPixel(8, 6);
        var pBlue = decoded.GetPixel(30, 18);
        Assert.True(pRed.R > 200 && pRed.G < 60 && pRed.B < 70);
        Assert.True(pBlue.B > 190 && pBlue.R < 60);
    }

    [Fact]
    public void ClipCacheCleanupDeletesExpiredEntriesAndPreservesRecentOnes()
    {
        var (paths, vault) = CreateNodeEnv("clipcache");
        var cacheRoot = Path.Combine(paths.LocalDataDirectory, "Interconnect", "ClipCache");
        var oldDir = Path.Combine(cacheRoot, "expired-transfer");
        var freshDir = Path.Combine(cacheRoot, "fresh-transfer");
        Directory.CreateDirectory(oldDir);
        Directory.CreateDirectory(freshDir);
        File.WriteAllText(Path.Combine(oldDir, "old.txt"), "old");
        File.WriteAllText(Path.Combine(freshDir, "new.txt"), "new");
        Directory.SetLastWriteTimeUtc(oldDir, DateTime.UtcNow.AddHours(-36));

        using var hub = new InterconnectHub(paths, vault, new SyncDispatch(), new HostHub(), (_, _) => { }, enableLanDiscovery: false);
        hub.CleanupExpiredClipCache();

        Assert.False(Directory.Exists(oldDir));
        Assert.True(Directory.Exists(freshDir));
    }

    [Fact]
    public async Task FileDropCommandPipeCoalescesConcurrentMultiSelectIntoSingleBatch()
    {
        var pipeName = "SinE.STools.UnitTest.Pipe." + Guid.NewGuid().ToString("N")[..12];
        var batchTcs = new TaskCompletionSource<(string Action, string PeerId, IReadOnlyList<string> Paths)>(TaskCreationOptions.RunContinuationsAsynchronously);
        int batchCount = 0;

        using var server = new FileDropCommandPipe(pipeName, (action, peerId, paths) =>
        {
            Interlocked.Increment(ref batchCount);
            batchTcs.TrySetResult((action, peerId, paths));
        }, debounceMs: 140, maxBatchWaitMs: 600);

        await Task.Delay(50);

        // Simulate Windows Explorer launching 4 parallel processes for a multi-file selection + 1 duplicate
        var files = new[]
        {
            Path.Combine(_root, "a.txt"),
            Path.Combine(_root, "b.txt"),
            Path.Combine(_root, "c.txt"),
            Path.Combine(_root, "d.txt"),
            Path.Combine(_root, "b.txt")
        };

        var sends = files.Select(f => Task.Run(() =>
            FileDropCommandPipe.TrySendToRunningHost(pipeName, new ShellCommandMessage(FileDropCommandPipe.ActionSend, "peer-mac", f)))).ToArray();
        var results = await Task.WhenAll(sends);
        Assert.All(results, Assert.True);

        var batch = await batchTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, batchCount);
        Assert.Equal(FileDropCommandPipe.ActionSend, batch.Action);
        Assert.Equal("peer-mac", batch.PeerId);
        Assert.Equal(4, batch.Paths.Count);
        Assert.Contains(Path.GetFullPath(files[0]), batch.Paths);
        Assert.Contains(Path.GetFullPath(files[3]), batch.Paths);
    }

    [Fact]
    public void KvmCornerDeadZoneBlocksWindowCornersAndAllowsMidEdgePush()
    {
        var monitors = new[]
        {
            new Rectangle(0, 0, 2560, 1440),
            new Rectangle(2560, 0, 1920, 1080)
        };

        // 1. Shared inner seam between Monitor 0 right edge (2559) and Monitor 1 left edge (2560) must NEVER trigger outer KVM
        Assert.False(KvmWindowsHook.CrossesOuterEdge(monitors, ScreenEdge.Right, 2559, 500, guardCorners: true, out _, out _));

        // 2. Outer right edge on Monitor 1 (x = 4479): top-right 'X' close button & bottom-right tray corner are protected when guardCorners=true
        Assert.False(KvmWindowsHook.CrossesOuterEdge(monitors, ScreenEdge.Right, 4479, 8, guardCorners: true, out _, out _));
        Assert.False(KvmWindowsHook.CrossesOuterEdge(monitors, ScreenEdge.Right, 4479, 1072, guardCorners: true, out _, out _));

        // 3. Outer left edge on Monitor 0 (x = 0): top-left & bottom-left Start corners are protected when guardCorners=true
        Assert.False(KvmWindowsHook.CrossesOuterEdge(monitors, ScreenEdge.Left, 0, 6, guardCorners: true, out _, out _));
        Assert.False(KvmWindowsHook.CrossesOuterEdge(monitors, ScreenEdge.Left, 0, 1434, guardCorners: true, out _, out _));

        // 4. Disabling guardCorners allows corner crossing
        Assert.True(KvmWindowsHook.CrossesOuterEdge(monitors, ScreenEdge.Right, 4479, 8, guardCorners: false, out _, out _));

        // 5. Deliberate mid-edge push beyond outer right boundary reports exact overshoot and vertical ratio
        Assert.True(KvmWindowsHook.CrossesOuterEdge(monitors, ScreenEdge.Right, 4492, 540, guardCorners: true, out float ratio, out int overshoot));
        Assert.Equal(13, overshoot);
        Assert.InRange(ratio, 0.49f, 0.51f);
    }

    [Fact]
    public async Task BilateralCapabilitiesGateKvmRequestPermissionAndPropagateTrustRevocation()
    {
        var (pathsA, vaultA) = CreateNodeEnv("bilatA");
        var (pathsB, vaultB) = CreateNodeEnv("bilatB");

        PairPromptInfo? incomingPairOnB = null;
        var capReqOnB = new TaskCompletionSource<CapabilityRequestPromptInfo>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var hubA = new InterconnectHub(pathsA, vaultA, new SyncDispatch(), new HostHub(), (_, _) => { }, enableLanDiscovery: false, enableOsHooks: false);
        bool allowEnable = false;
        KeyMouseTool? keyMouse = null;
        using var hubB = new InterconnectHub(pathsB, vaultB, new SyncDispatch(), new HostHub(), (_, _) => { },
            enableLanDiscovery: false, enableOsHooks: false, enableToolCallback: key =>
            {
                if (!allowEnable || key != "KeyMouse") return false;
                keyMouse!.Enable();
                return true;
            });
        keyMouse = hubB.KeyMouse;

        hubA.Settings.DisplayName = "Desk-Win";
        hubB.Settings.DisplayName = "Studio-Mac";
        hubA.SaveSettings();
        hubB.SaveSettings();

        hubB.PairPromptReceived += p => { if (p.Incoming) incomingPairOnB = p; };
        hubB.CapabilityRequestReceived += req => capReqOnB.TrySetResult(req);

        // Opening Devices view alone (all 3 scenario tools disabled!) starts core and maintains trusted session
        hubA.SetDevicesViewOpen(true);
        hubB.SetDevicesViewOpen(true);

        ushort portB = hubB.Snapshot().ListenPort;
        string peerBId = await hubA.ProbeManualAsync($"127.0.0.1:{portB}");
        string peerAId = hubA.Snapshot().DeviceId;

        hubA.RespondPair((await hubA.BeginPairAsync(peerBId)).SessionId, true);
        for (int i = 0; i < 40 && incomingPairOnB == null; i++) await Task.Delay(50);
        Assert.NotNull(incomingPairOnB);
        hubB.RespondPair(incomingPairOnB!.SessionId, accepted: true);

        PeerSnapshotDto? bOnA = null;
        for (int i = 0; i < 50; i++)
        {
            bOnA = hubA.Snapshot().Peers.FirstOrDefault(p => p.DeviceId == peerBId);
            if (bOnA is { Connected: true, RemoteCapabilities: not null }) break;
            await Task.Delay(50);
        }
        Assert.NotNull(bOnA);
        Assert.True(bOnA!.Connected);
        Assert.NotNull(bOnA.RemoteCapabilities);

        // 1. Unilateral KVM enable on A: B has NOT enabled KeyMouse -> IsKvmMutuallyReady MUST stay false (no mouse trap!)
        hubA.KeyMouse.Enable();
        var polBOnA = hubA.Settings.TrustedPeers.Single(p => p.DeviceId == peerBId);
        polBOnA.AllowKvm = true;
        hubA.UpdatePeerPolicy(polBOnA);

        await Task.Delay(120);
        bOnA = hubA.Snapshot().Peers.Single(p => p.DeviceId == peerBId);
        Assert.False(bOnA.IsKvmMutuallyReady);
        Assert.Contains("待对端开启", hubA.DescribeKvmPeerStatus(bOnA, hasSameSideConflict: false));

        // 2. A sends 1-click capability request ("kvm") -> B receives prompt and accepts -> both sides become mutually ready!
        await hubA.RequestPeerCapabilityAsync(peerBId, "kvm");
        var req = await capReqOnB.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(peerAId, req.PeerId);
        Assert.Equal("kvm", req.Feature);

        Assert.Throws<InvalidOperationException>(() => hubB.AcceptCapabilityRequest(peerAId, "kvm"));
        Assert.False(hubB.KeyMouse.IsEnabled);
        Assert.False(hubB.Settings.TrustedPeers.Single(p => p.DeviceId == peerAId).AllowKvm);
        Assert.Equal(req, hubB.LatestCapabilityRequest);
        allowEnable = true;
        hubB.AcceptCapabilityRequest(peerAId, "kvm");
        Assert.True(hubB.KeyMouse.IsEnabled);
        Assert.Null(hubB.LatestCapabilityRequest);

        for (int i = 0; i < 40; i++)
        {
            bOnA = hubA.Snapshot().Peers.Single(p => p.DeviceId == peerBId);
            if (bOnA.IsKvmMutuallyReady) break;
            await Task.Delay(50);
        }
        Assert.True(bOnA!.IsKvmMutuallyReady);
        Assert.Contains("已就绪", hubA.DescribeKvmPeerStatus(bOnA, hasSameSideConflict: false));

        // 3. Live DisplayName update on B propagates to A's snapshot & persisted TrustedPeers without re-pairing
        hubB.Settings.DisplayName = "Studio-Mac-Renamed";
        hubB.SaveSettings();
        for (int i = 0; i < 40; i++)
        {
            bOnA = hubA.Snapshot().Peers.Single(p => p.DeviceId == peerBId);
            if (bOnA.DisplayName == "Studio-Mac-Renamed") break;
            await Task.Delay(50);
        }
        Assert.Equal("Studio-Mac-Renamed", bOnA!.DisplayName);

        // 4. B revokes trust -> A immediately learns RemoteRevokedTrust == true and shuts down mutual capabilities
        hubB.RemoveTrustedPeer(peerAId);
        for (int i = 0; i < 40; i++)
        {
            bOnA = hubA.Snapshot().Peers.Single(p => p.DeviceId == peerBId);
            if (bOnA.RemoteRevokedTrust) break;
            await Task.Delay(50);
        }
        Assert.True(bOnA!.RemoteRevokedTrust);
        Assert.False(bOnA.IsKvmMutuallyReady);
        Assert.False(bOnA.CanSendFilesNow);

        // RespondPair records only the local decision. The remote decision and pair_completed
        // can arrive later. Wait for both native trust and the durable removal of the revocation.
        bool TrustRestoredOnB()
        {
            if (!hubB.Snapshot().Peers.Any(p => p.DeviceId == peerAId && p.Trusted)) return false;
            using var file = new FileStream(Path.Combine(pathsB.SettingsDirectory, "Interconnect.Revocations.json"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var revoked = System.Text.Json.JsonSerializer.Deserialize(file, InterconnectSettingsJson.Default.HashSetString);
            return revoked != null && !revoked.Contains(peerAId);
        }

        // A fresh, explicitly confirmed pairing restores trust to the peer that revoked it.
        incomingPairOnB = null;
        Assert.Equal(peerBId, await hubA.ProbeManualAsync($"127.0.0.1:{portB}"));
        hubA.RespondPair((await hubA.BeginPairAsync(peerBId)).SessionId, true);
        for (int i = 0; i < 40 && incomingPairOnB == null; i++) await Task.Delay(50);
        Assert.NotNull(incomingPairOnB);
        hubB.RespondPair(incomingPairOnB!.SessionId, true);
        await WaitForPeerAsync(TrustRestoredOnB);
        Assert.Contains(hubB.Settings.TrustedPeers, peer => peer.DeviceId == peerAId);
        Assert.False(hubB.Settings.TrustedPeers.Single(peer => peer.DeviceId == peerAId).AllowKvm);

        // The revoked side can also initiate a new pairing. Only its new session can lift its marker.
        hubB.RemoveTrustedPeer(peerAId);
        var incomingOnA = new TaskCompletionSource<PairPromptInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        hubA.PairPromptReceived += p => { if (p.Incoming) incomingOnA.TrySetResult(p); };
        Assert.Equal(peerAId, await hubB.ProbeManualAsync($"127.0.0.1:{hubA.Snapshot().ListenPort}"));
        hubB.RespondPair((await hubB.BeginPairAsync(peerAId)).SessionId, true);
        hubA.RespondPair((await incomingOnA.Task.WaitAsync(TimeSpan.FromSeconds(5))).SessionId, true);
        await WaitForPeerAsync(TrustRestoredOnB);
        Assert.Contains(hubB.Settings.TrustedPeers, p => p.DeviceId == peerAId);
        Assert.False(hubB.Settings.TrustedPeers.Single(peer => peer.DeviceId == peerAId).AllowKvm);
    }

    [Fact]
    public async Task ClipboardManualPullModeQueuesMultipleOffersAndDetectsDeadlock()
    {
        var (pathsA, vaultA) = CreateNodeEnv("clipA");
        var (pathsB, vaultB) = CreateNodeEnv("clipB");

        PairPromptInfo? incomingPairOnB = null;
        using var hubA = new InterconnectHub(pathsA, vaultA, new SyncDispatch(), new HostHub(), (_, _) => { }, enableLanDiscovery: false, enableOsHooks: false);
        var dispatchB = new PausableDispatch();
        using var hubB = new InterconnectHub(pathsB, vaultB, dispatchB, new HostHub(), (_, _) => { }, enableLanDiscovery: false, enableOsHooks: false);

        // Turn OFF auto-pull on B so small copied files queue as explicit non-destructive offers
        hubB.Settings.ClipboardAutoPullSmallFiles = false;
        hubB.SaveSettings();

        hubB.PairPromptReceived += p => { if (p.Incoming) incomingPairOnB = p; };
        hubA.ClipboardSync.Enable();
        hubB.ClipboardSync.Enable();

        string peerBId = await hubA.ProbeManualAsync($"127.0.0.1:{hubB.Snapshot().ListenPort}");
        string peerAId = hubA.Snapshot().DeviceId;
        hubA.RespondPair((await hubA.BeginPairAsync(peerBId)).SessionId, true);
        for (int i = 0; i < 40 && incomingPairOnB == null; i++) await Task.Delay(50);
        hubB.RespondPair(incomingPairOnB!.SessionId, accepted: true);

        await WaitForPeerAsync(() => hubA.Settings.TrustedPeers.Count == 1 && hubB.Settings.TrustedPeers.Count == 1);

        var polBOnA = hubA.Settings.TrustedPeers.Single(p => p.DeviceId == peerBId);
        polBOnA.AllowClipboardFiles = true;
        polBOnA.AllowClipboard = true;
        hubA.UpdatePeerPolicy(polBOnA);

        var polAOnB = hubB.Settings.TrustedPeers.Single(p => p.DeviceId == peerAId);
        polAOnB.AllowClipboardFiles = true;
        polAOnB.AllowClipboard = true;
        hubB.UpdatePeerPolicy(polAOnB);
        await WaitForPeerAsync(() => hubA.Snapshot().Peers.Any(p => p.DeviceId == peerBId && p.RemoteCapabilities?.ClipboardFiles == true));

        // Offer two separate small files from A -> B queues BOTH offers in PendingRemoteFileOffers without overwriting
        var f1 = Path.Combine(_root, "clip-one.txt");
        var f2 = Path.Combine(_root, "clip-two.txt");
        File.WriteAllText(f1, "first offer");
        File.WriteAllText(f2, "second offer");

        hubA.OfferClipboardFilesDirect([f1]);
        await WaitForPeerAsync(() => hubB.PendingRemoteFileOffers.Count == 1);
        hubA.OfferClipboardFilesDirect([f2]);
        await WaitForPeerAsync(() => hubB.PendingRemoteFileOffers.Count == 2);
        // Keep the native transfer active but never write to the test machine's system clipboard.
        dispatchB.Pause();
        var ignored = Assert.IsType<RemoteClipboardOfferInfo>(hubB.LatestRemoteFileOffer);
        Assert.Contains("clip-two.txt", ignored.FileNames);
        hubB.DismissRemoteFileOffer(ignored.OfferId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => hubB.PullOfferedClipboardFilesAsync(ignored.OfferId));
        Assert.Single(hubB.PendingRemoteFileOffers);
        var displayed = Assert.IsType<RemoteClipboardOfferInfo>(hubB.LatestRemoteFileOffer);
        Assert.Contains("clip-one.txt", displayed.FileNames);
        await hubB.PullOfferedClipboardFilesAsync(displayed.OfferId);
        Assert.Empty(hubB.PendingRemoteFileOffers);
        var cache = Path.Combine(pathsB.LocalDataDirectory, "Interconnect", "ClipCache");
        await WaitForPeerAsync(() => Directory.Exists(cache) &&
            Directory.EnumerateFiles(cache, "*.txt", SearchOption.AllDirectories).Any());
        var received = Assert.Single(Directory.EnumerateFiles(cache, "*.txt", SearchOption.AllDirectories));
        Assert.Equal("clip-one.txt", Path.GetFileName(received));
        Assert.Equal("first offer", File.ReadAllText(received));

        // Verify receive-only deadlock detection when both sides set ClipboardReceiveOnly = true
        polBOnA.ClipboardReceiveOnly = true;
        hubA.UpdatePeerPolicy(polBOnA);
        polAOnB.ClipboardReceiveOnly = true;
        hubB.UpdatePeerPolicy(polAOnB);

        PeerSnapshotDto? aOnB = null;
        for (int i = 0; i < 40; i++)
        {
            aOnB = hubB.Snapshot().Peers.Single(p => p.DeviceId == peerAId);
            if (aOnB.IsClipboardDeadlockedReceiveOnly) break;
            await Task.Delay(50);
        }
        Assert.True(aOnB!.IsClipboardDeadlockedReceiveOnly);
        Assert.False(aOnB.IsClipboardMutuallyActive);
        Assert.Contains("仅接收", hubB.DescribeClipboardPeerStatus(aOnB));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static async Task WaitForPeerAsync(Func<bool> ready)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!ready()) await Task.Delay(25, timeout.Token);
    }

    private sealed class PausableDispatch : IUiDispatcher
    {
        private readonly object _gate = new();
        private bool _paused;
        public bool HasShutdownStarted => false;
        public void Pause() { lock (_gate) _paused = true; }
        public void BeginInvoke(Action action, DispatchPriority priority = DispatchPriority.Background)
        {
            lock (_gate) if (!_paused) action();
        }
        public void Invoke(Action action) => BeginInvoke(action);
    }

    private sealed class SyncDispatch : IUiDispatcher
    {
        public bool HasShutdownStarted => false;
        public void BeginInvoke(Action action, DispatchPriority priority = DispatchPriority.Background) => action();
        public void Invoke(Action action) => action();
    }
}
