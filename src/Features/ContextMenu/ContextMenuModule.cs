using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using STools.Contracts;

namespace STools.Features.ContextMenu;

/// <summary>
/// 本机管理核心（无常驻开关，按需进入即扫描，离开即释放）：
/// 收纳「右键菜单」「启动与后台」「占用与定位」三类系统治理能力，所有修改均默认只读且具备可逆备份。
/// </summary>
public sealed class ContextMenuModule : IToolService
{
    public int RunCommand(string[] args) =>
        args.Length == 4 && args[0] == "probe" ? MenuProbe.RunInChild(args[1], args[2], args[3]) : 2;

    private IToolContext? _host;
    private BackupStore? _store;
    private StartupInspector? _startup;

    public string Key => "ContextMenu";
    public string DisplayName => "本机管理";
    public string Description => "管理右键菜单、启动项与后台服务，并提供文件占用解除与窗口进程定位。";
    public string IconGlyph => "\uE90F";
    public ToolCategory Category => ToolCategory.Management;

    // Management tools are stateless on-demand utilities without an on/off daemon switch.
    public bool IsEnabled => true;

    public event Action? StateChanged;

    internal IToolContext? Host => _host;
    internal BackupStore Store => _store ??= new BackupStore(
        _host != null ? System.IO.Path.Combine(_host.Paths.LocalDataDirectory, "ContextMenu", "Backups") : null);
    internal MenuWriter Writer => new(Store);
    public StartupInspector Startup => _startup ??= new StartupInspector(_host?.Paths.LocalDataDirectory);

    public void Initialize(IToolContext host)
    {
        _host = host;
        _store = new BackupStore(System.IO.Path.Combine(host.Paths.LocalDataDirectory, "ContextMenu", "Backups"));
        _startup = new StartupInspector(host.Paths.LocalDataDirectory);
    }

    public void Enable() => StateChanged?.Invoke();

    public void Disable() => StateChanged?.Invoke();

    internal Task<(List<MenuItem> Items, List<MenuRecord> Records)> ScanAsync(bool allClasses) => Task.Run(() =>
    {
        var records = Store.LoadAll();
        return (MenuScanner.Scan(allClasses, records), records);
    });

    public void Dispose() { }

    internal static string? ResolveWorkerExecutable()
    {
        var worker = System.IO.Path.Combine(AppContext.BaseDirectory, "Workers", "STools.IndexWorker.exe");
        if (System.IO.File.Exists(worker)) return worker;
        var current = Environment.ProcessPath;
        if (current != null && current.EndsWith("STools.IndexWorker.exe", StringComparison.OrdinalIgnoreCase))
            return current;
        return null;
    }
}
