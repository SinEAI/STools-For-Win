using System.Drawing;
using STools.Contracts;
using STools.Features.Interconnect;
using STools.Platform.Windows;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class InterconnectPolicyTests
{
    [Fact]
    public void ConnectedKvmPeerRequiresCurrentExplicitCapabilities()
    {
        var peer = new PeerSnapshotDto
        {
            Connected = true,
            Trusted = true,
            Policy = new PeerPolicyDto { AllowKvm = true }
        };
        Assert.False(peer.IsKvmMutuallyReady);
        peer.RemoteCapabilities = new() { KvmReady = true };
        Assert.False(peer.IsKvmMutuallyReady);
        peer.RemoteCapabilities.TrustsUs = true;
        Assert.True(peer.IsKvmMutuallyReady);
        peer.RemoteCapabilities = null;
        Assert.False(peer.IsKvmMutuallyReady);
    }

    [Fact]
    public void KvmHooksStartTogetherAndRollBackPartialInstallation()
    {
        var removed = new List<nint>();
        bool pumped = false;
        void Pump() => pumped = true;
        Assert.Throws<InvalidOperationException>(() => KvmWindowsHook.RunWithHooks(
            () => 0, () => throw new Exception("Unexpected keyboard hook"), removed.Add, Pump));
        Assert.Empty(removed);
        Assert.False(pumped);
        Assert.Throws<InvalidOperationException>(() => KvmWindowsHook.RunWithHooks(
            () => 11, () => 0, removed.Add, Pump));
        Assert.Equal(new nint[] { 11 }, removed);
        Assert.False(pumped);
        removed.Clear();
        KvmWindowsHook.RunWithHooks(() => 11, () => 22, removed.Add, Pump);
        Assert.True(pumped);
        Assert.Equal(new nint[] { 22, 11 }, removed);
    }

    [Fact]
    public void ClipboardCaptureRejectsChangedAndExcludedVersions()
    {
        uint sequence = 5;
        Assert.Null(WindowsClipboard.ReadConsistent<string>(4, () => sequence, () => false,
            () => throw new Exception("Stale clipboard was read")));
        Assert.Null(WindowsClipboard.ReadConsistent<string>(5, () => sequence, () => true,
            () => throw new Exception("Excluded clipboard was read")));
        Assert.Null(WindowsClipboard.ReadConsistent(5, () => sequence, () => false,
            () => { sequence++; return "new content"; }));
        Assert.Equal("stable", WindowsClipboard.ReadConsistent(6, () => sequence, () => false, () => "stable"));
        Assert.False(WindowsClipboard.BlocksCapture(false, false, () => true, () => throw new Exception("Local history read upload policy")));
        Assert.True(WindowsClipboard.BlocksCapture(true, false, () => true, () => false));
        Assert.True(WindowsClipboard.BlocksCapture(true, false, () => false, () => true));
        Assert.False(WindowsClipboard.BlocksCapture(true, false, () => true, () => true));
    }

    [Fact]
    public void IncomingKvmRequiresCurrentOwnerAndReleasesOnlyAcceptedInput()
    {
        var recorder = new RecordedInput();
        using var hook = new KvmWindowsHook(new HostHub(), (_, _, _, _) => { }, (_, _, _) => { },
            (_, _, _) => { }, (_, _, _) => { }, (_, _, _) => { }, receiverInput: recorder);
        hook.UpdateActiveTargets([("a", ScreenEdge.Left), ("b", ScreenEdge.Left)]);
        void Frame(string peer, byte op, int a = 0, int b = 0, byte flags = 0) =>
            hook.HandleIncoming(peer, op, a, b, 0.5f, flags);
        Frame("b", KvmWindowsHook.OpKey, 4, 1);
        Frame("unknown", KvmWindowsHook.OpEnter);
        Assert.Empty(recorder.Events);
        Frame("b", KvmWindowsHook.OpEnter);
        Frame("b", KvmWindowsHook.OpKey, 4, 1);
        Frame("b", KvmWindowsHook.OpPointerButton, 1, 1);
        var active = recorder.Events.ToArray();
        Assert.Equal(new[] { "move", "key:65:True", "button:1:True" }, active);
        Frame("a", KvmWindowsHook.OpEnter);
        Frame("a", KvmWindowsHook.OpPointerMove, 1, 1);
        Frame("a", KvmWindowsHook.OpKey, 4, 0);
        Frame("a", KvmWindowsHook.OpPointerButton, 1, 0);
        Frame("a", KvmWindowsHook.OpScroll, 0, 120);
        Frame("a", KvmWindowsHook.OpScroll, 40, 0, 1);
        Frame("a", KvmWindowsHook.OpTakeBack);
        Frame("a", KvmWindowsHook.OpRelease);
        Assert.Equal(active, recorder.Events);
        Frame("b", KvmWindowsHook.OpScroll, 0, 120);
        hook.UpdateActiveTargets([("a", ScreenEdge.Left)]);
        Assert.Equal(new[] { "wheel:True:120", "button:1:False", "key:65:False" }, recorder.Events.Skip(active.Length));
        int count = recorder.Events.Count;
        Frame("b", KvmWindowsHook.OpKey, 4, 1);
        Frame("b", KvmWindowsHook.OpRelease);
        hook.ReturnLocal();
        Assert.Equal(count, recorder.Events.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RevocationSurvivesLockedSettingsOrReportsRetry(bool lockBoth)
    {
        var root = Directory.CreateTempSubdirectory("STools-revocation-");
        try
        {
            var paths = new DataPaths(root.FullName, Path.Combine(root.FullName, "local"), Path.Combine(root.FullName, "log"));
            InterconnectHub OpenHub() => new(paths, new SecretVault(Path.Combine(root.FullName, "vault")),
                new InlineDispatcher(), new HostHub(), (_, _) => { }, enableLanDiscovery: false, enableOsHooks: false);
            using var hub = OpenHub();
            hub.Settings.TrustedPeers.Add(new PeerPolicyDto { DeviceId = "synthetic-peer", AllowClipboard = true });
            hub.SaveSettings();
            var primary = Path.Combine(root.FullName, "Interconnect.json");
            var journal = Path.Combine(root.FullName, "Interconnect.Revocations.json");
            File.WriteAllText(journal, "[]");
            using (var blocked = File.Open(primary, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var blockedJournal = lockBoth ? File.Open(journal, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null)
            {
                var error = Assert.Throws<IOException>(() => hub.RemoveTrustedPeer("synthetic-peer"));
                Assert.Contains(lockBoth ? "重启前" : "持久撤权", error.Message);
                Assert.True(hub.TrustSavePending);
                Assert.Empty(hub.Snapshot().Peers);
            }
            if (!lockBoth)
            {
                using var reopened = OpenHub();
                Assert.Empty(reopened.Settings.TrustedPeers);
            }
            hub.RetryTrustSave();
            Assert.False(hub.TrustSavePending);
            using var restarted = OpenHub();
            Assert.Empty(restarted.Settings.TrustedPeers);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void LockedPolicySavePreservesRestrictionsAndRejectsUnsavedGrant()
    {
        var root = Directory.CreateTempSubdirectory("STools-policy-");
        try
        {
            var paths = new DataPaths(root.FullName, Path.Combine(root.FullName, "local"), Path.Combine(root.FullName, "logs"));
            InterconnectHub Open() => new(paths, new SecretVault(Path.Combine(root.FullName, "vault")), new InlineDispatcher(),
                new HostHub(), (_, _) => { }, enableLanDiscovery: false, enableOsHooks: false);
            using var hub = Open();
            hub.Settings.TrustedPeers.Add(new PeerPolicyDto { DeviceId = "fixture", AllowClipboard = true, AllowKvm = true });
            hub.Settings.ClipboardSyncImages = false;
            hub.SaveSettings();
            using (File.Open(Path.Combine(root.FullName, "Interconnect.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var policy = hub.Settings.TrustedPeers.Single();
                policy.AllowKvm = false;
                Assert.Contains("持久保存", Assert.Throws<IOException>(() => hub.UpdatePeerPolicy(policy)).Message);
                Assert.True(hub.Settings.TrustedPeers.Single().AllowClipboard);
                Assert.False(hub.Settings.TrustedPeers.Single().AllowKvm);
                hub.Settings.ClipboardSyncImages = true;
                Assert.Throws<IOException>(() => hub.SaveSettings());
                Assert.False(hub.Settings.ClipboardSyncImages);
            }
            using (var restarted = Open())
            {
                Assert.False(restarted.Settings.TrustedPeers.Single().AllowKvm);
                Assert.True(restarted.Settings.TrustedPeers.Single().AllowClipboard);
                Assert.True(restarted.TrustSavePending);
                restarted.RetryTrustSave();
            }
            using var reopened = Open();
            var fresh = reopened.Settings.TrustedPeers.Single();
            fresh.AllowKvm = true;
            reopened.UpdatePeerPolicy(fresh);
            using var allowed = Open();
            Assert.True(allowed.Settings.TrustedPeers.Single().AllowKvm);
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void StalledKvmOutboxIsBoundedAndReleasesTheActiveSession()
    {
        using var entered = new ManualResetEventSlim();
        using var unblock = new ManualResetEventSlim();
        using var reset = new ManualResetEventSlim();
        var input = new RecordedInput();
        using var hook = new KvmWindowsHook(new HostHub(), (_, _, _, _) =>
            { entered.Set(); unblock.Wait(TimeSpan.FromSeconds(5)); }, (_, _, _) => { }, (_, _, _) => { },
            (_, _, _) => { }, (_, _, _) => { }, receiverInput: input, resetSessions: () => reset.Set());
        hook.UpdateActiveTargets([("owner", ScreenEdge.Left), ("other", ScreenEdge.Right)]);
        hook.StartOutbound();
        hook.HandleIncoming("owner", KvmWindowsHook.OpEnter, 0, 0, 0.5f, 0);
        hook.HandleIncoming("owner", KvmWindowsHook.OpKey, 4, 1, 0, 0);
        hook.HandleIncoming("other", KvmWindowsHook.OpEnter, 0, 0, 0.5f, 0);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));
        try
        {
            for (int i = 0; i < 2048; i++)
                hook.HandleIncoming("other", KvmWindowsHook.OpEnter, 0, 0, 0.5f, 0);
            Assert.InRange(hook.PendingOutboundCount, 1, 512);
            Assert.True(SpinWait.SpinUntil(() => input.Events.Contains("key:65:False"), TimeSpan.FromSeconds(2)));
        }
        finally { unblock.Set(); }
        Assert.True(reset.Wait(TimeSpan.FromSeconds(2)));
    }

    private sealed class RecordedInput : KvmWindowsHook.IReceiverInput
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> Events { get; } = new();
        public Point Move(Point target) { Events.Enqueue("move"); return target; }
        public void Button(byte button, bool down) => Events.Enqueue($"button:{button}:{down}");
        public void Wheel(bool vertical, int delta) => Events.Enqueue($"wheel:{vertical}:{delta}");
        public void Key(ushort vk, bool down, bool extended) => Events.Enqueue($"key:{vk}:{down}");
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool HasShutdownStarted => false;
        public void BeginInvoke(Action action, DispatchPriority priority = DispatchPriority.Background) => action();
        public void Invoke(Action action) => action();
    }
}
