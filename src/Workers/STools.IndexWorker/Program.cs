using STools.Features.Search;
using STools.Features.ContextMenu;

namespace STools.IndexWorker;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // A scheduled copy accepts exclusively the read-only broker grammar. Other worker verbs
        // are available only through the ordinary installed executable and its separate UAC flows.
        if (Path.GetFileName(Environment.ProcessPath)?.StartsWith("index-", StringComparison.OrdinalIgnoreCase) == true)
            return args.Length == 6 && args[0] == "--ntfs-worker" && args[2] == "--parent-pid" &&
                args[4] == "--registered-owner" ? NtfsBroker.WorkerMain(args) : 2;
        if (args is ["--identify-installer-owner"]) return IndexAccess.StartOwnerWitness();
        if (args is ["--wait-installer-owner"]) return IndexAccess.WaitAsInstallerOwner();
        if (args.Contains("--setup-index-access")) return IndexAccess.SetupMain(args);
        if (args.Length == 6 && args[0] == "--module" && args[1] == "ContextMenu")
            return new ContextMenuModule().RunCommand(args.Skip(2).ToArray());
        if (args.Length == 3 && args[0] == "--menu-operation")
            return MenuOperations.RunElevated(args[1], args[2]);
        if (args.Length == 3 && args[0] == "--system-operation")
            return SystemOperations.RunElevated(args[1], args[2]);
        return 2;
    }
}
