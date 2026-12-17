using System.Security.Principal;
using STools.Features.Search;

// Run in a disposable standard-user logon against the single test NTFS volume.
if (args.Length != 2) return 2;
string root = args[0], data = args[1];
string log = Path.Combine(data, "probe.log");
void Report(string message) => File.AppendAllText(log, message + Environment.NewLine);
try
{
    using var identity = WindowsIdentity.GetCurrent();
    if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        throw new InvalidOperationException("Probe requires an ordinary user's token.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(100));
    using var index = new CompactNtfsIndex(Path.Combine(data, "index"));
    // Exercise the installer's original-user probe before the admin side registers the task.
    using (var origin = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
        Path.Combine(AppContext.BaseDirectory, "Workers", "STools.IndexWorker.exe"), "--identify-installer-owner")
        { UseShellExecute = false, CreateNoWindow = true })!)
    {
        await origin.WaitForExitAsync(timeout.Token);
        if (origin.ExitCode <= 0) throw new InvalidOperationException("Original installer identity was lost.");
        File.WriteAllText(Path.Combine(data, "owner.pid"), origin.ExitCode.ToString());
    }
    while (!File.Exists(Path.Combine(data, "registered"))) await Task.Delay(100, timeout.Token);
    if (!IndexAccess.TryReady(out _)) throw new InvalidOperationException("Registered task validation failed.");
    using var broker = new NtfsBroker(index, root);
    broker.StatusChanged += Report;
    broker.SetVisible(true);
    if (!await broker.StartAsync()) throw new InvalidOperationException("Broker authentication failed.");
    await broker.InitialLoad.WaitAsync(timeout.Token);
    async Task<bool> Found(string marker)
    {
        if (!broker.IsConnected || !broker.ActiveRoots.Contains(root, StringComparer.OrdinalIgnoreCase)) return false;
        var rows = await index.SearchAsync(marker, "items", 20, timeout.Token, true, [], [root]);
        return rows.Any(r => r.Name == marker + ".txt");
    }
    void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }
    Require(await Found("SlinkVisible"), "Allowed subtree absent");
    Require(!await Found("SlinkPrivate"), "Private subtree present");
    Require(await Found("SlinkRevoke"), "Revocation fixture absent");
    File.WriteAllText(Path.Combine(data, "snapshot.ok"), "filtered");
    while (!File.Exists(Path.Combine(data, "delta.changed"))) await Task.Delay(100, timeout.Token);
    while (!await Found("SlinkDelta"))
    {
        broker.RequestRefresh();
        await Task.Delay(100, timeout.Token);
    }
    Require(!await Found("SlinkSecretDelta"), "Private USN name present");
    File.WriteAllText(Path.Combine(data, "delta.ok"), "filtered");
    while (!File.Exists(Path.Combine(data, "acl.changed"))) await Task.Delay(100, timeout.Token);
    while (true)
    {
        broker.RequestRefresh();
        if (await Found("SlinkVisible") && !await Found("SlinkRevoke") && await Found("SlinkDelta") &&
            !await Found("SlinkPrivate")) break;
        await Task.Delay(250, timeout.Token);
    }
    Report("PASS standard token, SYSTEM broker, allowed and denied subtrees, ACL revocation and USN delivery");
    return 0;
}
catch (Exception e)
{
    Report(e.ToString());
    return 1;
}
