using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;
using STools.Contracts;

namespace STools.Features.ContextMenu;

public enum StartupSourceKind
{
    RegistryCurrentUser,
    RegistryLocalMachine,
    StartupFolderUser,
    StartupFolderCommon,
    PackagedStartupTask,
    ScheduledTask,
    WindowsService
}

public sealed record StartupEntry(
    string Id,
    string Name,
    string Command,
    string PublisherOrHint,
    StartupSourceKind Source,
    string Location,
    bool Enabled,
    bool CanToggleWithoutAdmin,
    string ResolvedExecutablePath = "",
    bool CanToggle = true,
    string TriggerOrMode = "",
    bool IsMissingTarget = false,
    string ApprovedSubKey = "",
    string ApprovedValueName = "",
    string SystemTarget = "")
{
    // Only rows built from the legacy journal may restore a removed value or shortcut.
    internal StartupBackupRecord? LegacyBackup { get; init; }

    public bool HasExecutableFile => !string.IsNullOrEmpty(ResolvedExecutablePath) && File.Exists(ResolvedExecutablePath);

    public bool RequiresAdmin => CanToggle && !CanToggleWithoutAdmin;

    public string SourceLabel => Source switch
    {
        StartupSourceKind.RegistryCurrentUser => "当前用户自启",
        StartupSourceKind.RegistryLocalMachine => "系统级自启",
        StartupSourceKind.StartupFolderUser => "个人启动目录",
        StartupSourceKind.StartupFolderCommon => "公共启动目录",
        StartupSourceKind.PackagedStartupTask => "现代应用自启",
        StartupSourceKind.ScheduledTask => "计划任务",
        StartupSourceKind.WindowsService => "后台服务",
        _ => "启动项"
    };
}

public sealed record StartupBackupRecord(
    string Id,
    string Name,
    StartupSourceKind Source,
    string KeyOrPath,
    string OriginalCommandOrFile,
    DateTimeOffset DisabledAt);

public sealed record DisabledServiceRecord(
    string ServiceName,
    string DisplayName,
    DateTimeOffset DisabledAt);

/// <summary>
/// 透视并可控管理本机注册表自启（HKCU/HKLM）、启动文件夹（含 .lnk 目标解析）、第三方计划任务与第三方开机服务：
/// - 注册表与启动文件夹采用 Windows 原生 StartupApproved 标记（与任务管理器 100% 同步且抵御软件自愈重写 Run 键）；
/// - 需要管理员权限的项目通过 SystemOperations 单次 UAC 提权执行。
/// </summary>
public sealed class StartupInspector
{
    internal const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string RunWowSubKey = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    internal const string ApprovedRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    internal const string ApprovedRun32SubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    internal const string ApprovedStartupFolderSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    internal const string DefaultSystemAppDataSubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";
    internal const string DefaultPackageRepositorySubKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private readonly ModuleSettingsStore _backupStore;
    private readonly ModuleSettingsStore _serviceBackupStore;
    private readonly string _disabledFolderDir;
    private readonly object _lock = new();
    private static readonly SemaphoreSlim ServiceChanges = new(1, 1);

    internal string SystemAppDataSubKey { get; init; } = DefaultSystemAppDataSubKey;
    internal string PackageRepositorySubKey { get; init; } = DefaultPackageRepositorySubKey;

    public StartupInspector(string? localDataDir = null)
    {
        var root = Path.Combine(localDataDir ?? AppPaths.LocalDataDirectory, "SystemManage");
        Directory.CreateDirectory(root);
        _disabledFolderDir = Path.Combine(root, "DisabledStartupShortcuts");
        Directory.CreateDirectory(_disabledFolderDir);
        _backupStore = new ModuleSettingsStore("startup-backups", root);
        _serviceBackupStore = new ModuleSettingsStore("service-backups", root);
    }

    public Task<IReadOnlyList<StartupEntry>> ScanAsync(bool includeMicrosoftTasks = false) =>
        Task.Run(() => Scan(includeMicrosoftTasks));

    public IReadOnlyList<StartupEntry> Scan(bool includeMicrosoftTasks = false)
    {
        var list = new List<StartupEntry>();
        var backups = LoadBackups();
        var disabledServices = LoadDisabledServices();

        // 1. HKCU Run (64-bit & WOW6432Node) + any legacy deleted backups
        ScanRegistryRun(Registry.CurrentUser, RunSubKey, ApprovedRunSubKey, StartupSourceKind.RegistryCurrentUser, canToggleWithoutAdmin: true, list);
        ScanRegistryRun(Registry.CurrentUser, RunWowSubKey, ApprovedRun32SubKey, StartupSourceKind.RegistryCurrentUser, canToggleWithoutAdmin: true, list);
        foreach (var b in backups.Where(x => x.Source == StartupSourceKind.RegistryCurrentUser))
        {
            if (list.All(x => !x.Id.Equals(b.Id, StringComparison.OrdinalIgnoreCase)))
            {
                var (resolved, missing) = InspectCommandBinary(b.OriginalCommandOrFile);
                list.Add(new StartupEntry(
                    b.Id,
                    b.Name,
                    b.OriginalCommandOrFile,
                    InferSoftwareHint(resolved.Length > 0 ? resolved : b.OriginalCommandOrFile),
                    b.Source,
                    @"HKCU\" + b.KeyOrPath,
                    Enabled: false,
                    CanToggleWithoutAdmin: true,
                    ResolvedExecutablePath: resolved,
                    CanToggle: true,
                    TriggerOrMode: "登录自启",
                    IsMissingTarget: missing,
                    ApprovedSubKey: ApprovedRunSubKey,
                    ApprovedValueName: b.Name) { LegacyBackup = b });
            }
        }

        // 2. HKLM Run (64-bit & WOW6432Node) — controllable via single-shot UAC StartupApproved!
        ScanRegistryRun(Registry.LocalMachine, RunSubKey, ApprovedRunSubKey, StartupSourceKind.RegistryLocalMachine, canToggleWithoutAdmin: false, list);
        ScanRegistryRun(Registry.LocalMachine, RunWowSubKey, ApprovedRun32SubKey, StartupSourceKind.RegistryLocalMachine, canToggleWithoutAdmin: false, list);

        // 3. User & Common Startup Folders (resolves .lnk targets!)
        var userStartup = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        ScanStartupFolder(userStartup, Registry.CurrentUser, StartupSourceKind.StartupFolderUser, canToggleWithoutAdmin: true, list);
        foreach (var b in backups.Where(x => x.Source == StartupSourceKind.StartupFolderUser))
        {
            if (File.Exists(b.OriginalCommandOrFile) && list.All(x => !x.Id.Equals(b.Id, StringComparison.OrdinalIgnoreCase)))
            {
                string target = ResolveShortcutTarget(b.OriginalCommandOrFile);
                string resolved = target.Length > 0 && File.Exists(target) ? target : b.OriginalCommandOrFile;
                bool missing = target.Length > 0 && !File.Exists(target);
                list.Add(new StartupEntry(
                    b.Id,
                    b.Name,
                    b.KeyOrPath,
                    InferSoftwareHint(resolved),
                    b.Source,
                    userStartup,
                    Enabled: false,
                    CanToggleWithoutAdmin: true,
                    ResolvedExecutablePath: resolved,
                    CanToggle: true,
                    TriggerOrMode: "登录自启",
                    IsMissingTarget: missing,
                    ApprovedSubKey: ApprovedStartupFolderSubKey,
                    ApprovedValueName: Path.GetFileName(b.KeyOrPath)) { LegacyBackup = b });
            }
        }

        var commonStartup = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        ScanStartupFolder(commonStartup, Registry.LocalMachine, StartupSourceKind.StartupFolderCommon, canToggleWithoutAdmin: false, list);

        // 4. Modern Packaged / MSIX / Sparse-Package StartupTasks (HKCU AppModel\SystemAppData, zero UAC & 100% synced with Task Manager)
        ScanPackagedStartupTasks(Registry.CurrentUser, SystemAppDataSubKey, PackageRepositorySubKey, list);

        // 5. Windows Task Scheduler (non-Microsoft tasks are controllable; Microsoft OS tasks stay read-only even when revealed)
        ScanScheduledTasks(includeMicrosoftTasks, list);

        // 6. Third-party Auto-Start Windows Services (strictly non-Microsoft, non-driver user-mode app services)
        ScanThirdPartyServices(disabledServices, list);

        return list
            .OrderByDescending(x => x.Enabled)
            .ThenBy(x => x.Source)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>同步切换无需管理员权限的当前用户级启动项（保留给单测及快速调用）。</summary>
    public void SetEnabled(StartupEntry entry, bool enable) =>
        SetEnabledAsync(entry, enable, allowElevation: false).GetAwaiter().GetResult();

    /// <summary>统一启停入口：HKCU 本地秒切，HKLM/公共启动/计划任务/第三方服务按需走单次 UAC 提权。</summary>
    public async Task SetEnabledAsync(StartupEntry entry, bool enable, bool allowElevation = true, CancellationToken ct = default)
    {
        if (!entry.CanToggle)
            throw new InvalidOperationException("系统核心项保持只读，不支持在此修改。");

        switch (entry.Source)
        {
            case StartupSourceKind.RegistryCurrentUser:
                lock (_lock)
                {
                    RestoreLegacyBackupIfPresent(entry, enable);
                    WriteStartupApproved(Registry.CurrentUser, entry.ApprovedSubKey.Length > 0 ? entry.ApprovedSubKey : ApprovedRunSubKey,
                        entry.ApprovedValueName.Length > 0 ? entry.ApprovedValueName : entry.Name, enable);
                }
                return;

            case StartupSourceKind.StartupFolderUser:
                lock (_lock)
                {
                    RestoreLegacyBackupIfPresent(entry, enable);
                    string fileName = entry.ApprovedValueName.Length > 0 ? entry.ApprovedValueName : Path.GetFileName(entry.Command);
                    WriteStartupApproved(Registry.CurrentUser, ApprovedStartupFolderSubKey, fileName, enable);
                }
                return;

            case StartupSourceKind.PackagedStartupTask:
                lock (_lock)
                {
                    if (string.IsNullOrWhiteSpace(entry.ApprovedSubKey) ||
                        !entry.ApprovedSubKey.StartsWith(SystemAppDataSubKey + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("现代应用自启项注册表路径无效。");
                    }
                    using var taskKey = Registry.CurrentUser.OpenSubKey(entry.ApprovedSubKey, writable: true)
                        ?? throw new IOException("无法打开现代应用自启项状态键。");
                    if (taskKey.GetValue("State") is int curState && curState is 3 or 4)
                        throw new InvalidOperationException("该应用自启状态已被系统策略锁定，无法修改。");

                    // Windows StartupTaskState: 2 = Enabled, 1 = DisabledByUser
                    taskKey.SetValue("State", enable ? 2 : 1, RegistryValueKind.DWord);
                    if (enable)
                        taskKey.SetValue("UserEnabledStartupOnce", 1, RegistryValueKind.DWord);
                }
                return;

            case StartupSourceKind.RegistryLocalMachine:
            case StartupSourceKind.StartupFolderCommon:
            {
                string subKey = entry.ApprovedSubKey.Length > 0
                    ? entry.ApprovedSubKey
                    : (entry.Source == StartupSourceKind.StartupFolderCommon ? ApprovedStartupFolderSubKey : ApprovedRunSubKey);
                string valueName = entry.ApprovedValueName.Length > 0
                    ? entry.ApprovedValueName
                    : (entry.Source == StartupSourceKind.StartupFolderCommon ? Path.GetFileName(entry.Command) : entry.Name);

                if (Environment.IsPrivilegedProcess)
                {
                    WriteStartupApproved(Registry.LocalMachine, subKey, valueName, enable);
                    return;
                }
                if (!allowElevation)
                    throw new UnauthorizedAccessException("修改系统级启动项需要管理员权限。");

                await SystemOperations.ExecuteElevatedAsync(
                    new SystemOpRequest(SystemOpKind.ToggleStartupApproved, subKey, valueName, enable), ct).ConfigureAwait(false);
                return;
            }

            case StartupSourceKind.ScheduledTask:
            {
                string taskPath = entry.SystemTarget.Length > 0 ? entry.SystemTarget : entry.Name;
                try
                {
                    await Task.Run(() => SetScheduledTaskEnabledCore(taskPath, enable), ct).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex) when (allowElevation && (ex is UnauthorizedAccessException || ex is COMException))
                {
                    await SystemOperations.ExecuteElevatedAsync(
                        new SystemOpRequest(SystemOpKind.ToggleScheduledTask, taskPath, Enable: enable), ct).ConfigureAwait(false);
                }
                return;
            }

            case StartupSourceKind.WindowsService:
            {
                string svcName = entry.SystemTarget.Length > 0 ? entry.SystemTarget : entry.Name;
                bool privileged = Environment.IsPrivilegedProcess;
                if (!privileged && !allowElevation)
                    throw new UnauthorizedAccessException("修改后台服务启动方式需要管理员权限。");
                // Once SCM or the elevated helper starts, observe its result before releasing the journal.
                await ChangeServiceWithRecoveryAsync(svcName, entry.Name, enable, () => privileged
                    ? Task.Run(() => SetServiceAutoStartCore(svcName, enable))
                    : SystemOperations.ExecuteElevatedAsync(
                        new SystemOpRequest(SystemOpKind.ToggleServiceStartType, svcName, Enable: enable)), ct).ConfigureAwait(false);
                return;
            }

            default:
                throw new InvalidOperationException("不支持的启动项类型。");
        }
    }

    public IReadOnlyList<StartupBackupRecord> LoadBackups()
    {
        lock (_lock) return _backupStore.Load(StartupJson.Default.ListStartupBackupRecord)
            .Where(IsLegacyBackup).ToArray();
    }

    private bool IsLegacyBackup(StartupBackupRecord? backup)
    {
        if (backup == null || string.IsNullOrWhiteSpace(backup.Name) || string.IsNullOrWhiteSpace(backup.Id) ||
            string.IsNullOrWhiteSpace(backup.OriginalCommandOrFile) || string.IsNullOrWhiteSpace(backup.KeyOrPath))
            return false;
        if (backup.Source == StartupSourceKind.RegistryCurrentUser)
            return backup.KeyOrPath.Equals(RunSubKey, StringComparison.OrdinalIgnoreCase) &&
                backup.Id.Equals($@"{backup.Source}:HKCU\{RunSubKey}\{backup.Name}", StringComparison.OrdinalIgnoreCase);

        return backup.Source == StartupSourceKind.StartupFolderUser &&
            backup.Id.Equals($"{backup.Source}:{backup.KeyOrPath}", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetDirectoryName(backup.OriginalCommandOrFile), _disabledFolderDir, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetDirectoryName(backup.KeyOrPath), Environment.GetFolderPath(Environment.SpecialFolder.Startup),
                StringComparison.OrdinalIgnoreCase);
    }

    private List<DisabledServiceRecord> LoadDisabledServices()
    {
        lock (_lock) return _serviceBackupStore.Load(StartupJson.Default.ListDisabledServiceRecord) ?? [];
    }

    internal async Task ChangeServiceWithRecoveryAsync(string serviceName, string displayName, bool enable,
        Func<Task> changeStartType, CancellationToken ct = default)
    {
        await ServiceChanges.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another Windows session can open the same data directory. Keep its read/modify/write
            // out until both the SCM change and its recovery record have been handled.
            using var journalLock = new FileStream(_serviceBackupStore.FilePath + ".lock", FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            var status = _serviceBackupStore.Read(out List<DisabledServiceRecord> records, StartupJson.Default.ListDisabledServiceRecord);
            if (status == SettingsReadStatus.Failed || records.Any(x => x is null || string.IsNullOrWhiteSpace(x.ServiceName)))
                throw new IOException("无法读取后台服务恢复记录，已停止修改服务。请检查数据目录。");
            bool tracked = records.Any(x => string.Equals(x.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase));
            ct.ThrowIfCancellationRequested();
            if (!enable && !tracked)
            {
                records.Add(new DisabledServiceRecord(serviceName, displayName, DateTimeOffset.Now));
                if (!_serviceBackupStore.TrySave(records, StartupJson.Default.ListDisabledServiceRecord))
                    throw new IOException("无法保存恢复记录，已停止修改服务。请检查数据目录的剩余空间和写入权限。");
            }

            // If an elevated request is interrupted, SCM may already have applied it. Keep the
            // record so a subsequent scan can still find the service by its actual start type.
            await changeStartType().ConfigureAwait(false);
            if (enable && tracked)
            {
                records.RemoveAll(x => string.Equals(x.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase));
                if (!_serviceBackupStore.TrySave(records, StartupJson.Default.ListDisabledServiceRecord))
                    throw new IOException("服务已恢复为自动启动，但恢复记录清理失败。请检查数据目录的写入权限后重试。");
            }
        }
        finally { ServiceChanges.Release(); }
    }

    /// <summary>如果用户之前用旧版停用过 HKCU 项（曾删值/移走快捷方式），重新启用时自动从旧备份无损还原。</summary>
    private void RestoreLegacyBackupIfPresent(StartupEntry entry, bool enable)
    {
        if (!enable || entry.LegacyBackup is not { } backup) return;
        var list = _backupStore.Load(StartupJson.Default.ListStartupBackupRecord);
        if (entry.Source != backup.Source || !IsLegacyBackup(backup) || !list.Remove(backup))
            throw new IOException("启动项备份已变动，请刷新后重试。");

        if (entry.Source == StartupSourceKind.RegistryCurrentUser)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunSubKey);
            if (key.GetValueNames().Contains(backup.Name, StringComparer.OrdinalIgnoreCase))
                throw new IOException("同名启动项已存在，已保留当前命令。请刷新后重试。");
            key.SetValue(backup.Name, backup.OriginalCommandOrFile, RegistryValueKind.String);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(backup.KeyOrPath)!);
            File.Move(backup.OriginalCommandOrFile, backup.KeyOrPath);
        }

        if (!_backupStore.TrySave(list, StartupJson.Default.ListStartupBackupRecord))
            throw new IOException("启动项已还原，但备份记录未能更新。请刷新后检查启动状态。");
    }

    /// <summary>写入 Windows 官方 StartupApproved 二进制标记（0x02 启用 / 0x03 禁用 + 禁用时间戳），与任务管理器完全一致。</summary>
    public static void WriteStartupApproved(RegistryKey hiveRoot, string approvedSubKey, string valueName, bool enable)
    {
        using var key = hiveRoot.CreateSubKey(approvedSubKey, writable: true)
            ?? throw new IOException("无法写入系统启动项状态标记。");
        var data = new byte[12];
        if (enable)
        {
            data[0] = 0x02;
        }
        else
        {
            data[0] = 0x03;
            long ft = DateTime.UtcNow.ToFileTimeUtc();
            BitConverter.GetBytes(ft).CopyTo(data, 4);
        }
        key.SetValue(valueName, data, RegistryValueKind.Binary);
    }

    internal static void SetScheduledTaskEnabledCore(string taskPath, bool enable)
    {
        if (taskPath.StartsWith("\\Microsoft\\Windows\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不允许修改 Windows 系统核心计划任务。");

        using var apartment = ComApartment.Enter();
        using var service = ComDispatch.Create(ComDispatch.TaskScheduler);
        service.Call("Connect");
        using var folder = service.Object("GetFolder", "\\");
        using var task = folder.Object("GetTask", taskPath);
        task.Set("Enabled", enable);
    }

    internal static void SetServiceAutoStartCore(string serviceName, bool autoStart)
    {
        nint scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法连接系统服务管理器。");
        try
        {
            nint svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG | SERVICE_CHANGE_CONFIG);
            if (svc == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"无法打开服务「{serviceName}」。");
            try
            {
                var cfg = QueryServiceConfig(svc)
                    ?? throw new InvalidOperationException($"无法读取服务「{serviceName}」配置。");

                // Safety guardrail inside elevated worker: never alter drivers or Microsoft system services!
                bool isWin32App = (cfg.ServiceType & (SERVICE_WIN32_OWN_PROCESS | SERVICE_WIN32_SHARE_PROCESS)) != 0;
                if (!isWin32App || !IsSafeThirdPartyServiceBinary(cfg.BinaryPathName, out _, out _, out _))
                    throw new InvalidOperationException($"「{serviceName}」属于系统或驱动核心服务，拒绝修改。");

                uint targetStart = autoStart ? SERVICE_AUTO_START : SERVICE_DEMAND_START;
                if (!ChangeServiceConfigW(svc, SERVICE_NO_CHANGE, targetStart, SERVICE_NO_CHANGE,
                        null, null, IntPtr.Zero, null, null, null, null))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"修改服务「{serviceName}」启动方式失败。");
                }
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static void ScanRegistryRun(
        RegistryKey root,
        string subKeyPath,
        string approvedPath,
        StartupSourceKind kind,
        bool canToggleWithoutAdmin,
        List<StartupEntry> output)
    {
        try
        {
            using var key = root.OpenSubKey(subKeyPath, writable: false);
            if (key == null) return;
            using var approved = root.OpenSubKey(approvedPath, writable: false);

            string hivePrefix = root == Registry.CurrentUser ? "HKCU" : "HKLM";
            foreach (var name in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var cmd = key.GetValue(name)?.ToString() ?? "";
                if (cmd.Length == 0) continue;

                bool enabled = true;
                if (approved?.GetValue(name) is byte[] bytes && bytes.Length >= 1)
                {
                    // Windows StartupApproved: even (0x02/0x06) = enabled, odd (0x03/0x01) = disabled
                    enabled = (bytes[0] & 1) == 0;
                }

                var (resolved, missing) = InspectCommandBinary(cmd);
                output.Add(new StartupEntry(
                    Id: $"{kind}:{hivePrefix}\\{subKeyPath}\\{name}",
                    Name: name,
                    Command: cmd,
                    PublisherOrHint: InferSoftwareHint(resolved.Length > 0 ? resolved : cmd),
                    Source: kind,
                    Location: $"{hivePrefix}\\{subKeyPath}",
                    Enabled: enabled,
                    CanToggleWithoutAdmin: canToggleWithoutAdmin,
                    ResolvedExecutablePath: resolved,
                    CanToggle: true,
                    TriggerOrMode: "登录自启",
                    IsMissingTarget: missing,
                    ApprovedSubKey: approvedPath,
                    ApprovedValueName: name));
            }
        }
        catch { /* Ignore inaccessible registry branches */ }
    }

    private static void ScanStartupFolder(string folder, RegistryKey approvedRoot, StartupSourceKind kind, bool canToggleWithoutAdmin, List<StartupEntry> output)
    {
        try
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
            using var approved = approvedRoot.OpenSubKey(ApprovedStartupFolderSubKey, writable: false);
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var fileName = Path.GetFileName(file);
                if (fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                bool enabled = true;
                if (approved?.GetValue(fileName) is byte[] bytes && bytes.Length >= 1)
                {
                    enabled = (bytes[0] & 1) == 0;
                }

                string target = file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    ? ResolveShortcutTarget(file)
                    : file;
                bool missing = target.Length > 0 && Path.IsPathRooted(target) && !Directory.Exists(target) && IsFileDefinitelyMissing(target);
                string resolved = !missing && target.Length > 0 && File.Exists(target) ? target : file;

                output.Add(new StartupEntry(
                    Id: $"{kind}:{file}",
                    Name: Path.GetFileNameWithoutExtension(file),
                    Command: target.Length > 0 ? target : file,
                    PublisherOrHint: InferSoftwareHint(resolved),
                    Source: kind,
                    Location: folder,
                    Enabled: enabled,
                    CanToggleWithoutAdmin: canToggleWithoutAdmin,
                    ResolvedExecutablePath: resolved,
                    CanToggle: true,
                    TriggerOrMode: "登录自启",
                    IsMissingTarget: missing,
                    ApprovedSubKey: ApprovedStartupFolderSubKey,
                    ApprovedValueName: fileName));
            }
        }
        catch { }
    }

    private static void ScanPackagedStartupTasks(
        RegistryKey hiveRoot,
        string systemAppDataSubKey,
        string packageRepoSubKey,
        List<StartupEntry> output)
    {
        try
        {
            using var sysAppRoot = hiveRoot.OpenSubKey(systemAppDataSubKey, writable: false);
            if (sysAppRoot == null) return;

            var tasksByPfn = new Dictionary<string, List<(string TaskId, int State, string SubKeyPath)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var pfn in sysAppRoot.GetSubKeyNames())
            {
                if (string.IsNullOrWhiteSpace(pfn) || pfn.IndexOf('_') <= 0) continue;
                using var pfnKey = sysAppRoot.OpenSubKey(pfn, writable: false);
                if (pfnKey == null) continue;

                foreach (var childName in pfnKey.GetSubKeyNames())
                {
                    if (string.IsNullOrWhiteSpace(childName)) continue;
                    using var taskKey = pfnKey.OpenSubKey(childName, writable: false);
                    if (taskKey == null) continue;
                    if (taskKey.GetValue("State") is not int state) continue;

                    if (!tasksByPfn.TryGetValue(pfn, out var list))
                    {
                        list = new List<(string, int, string)>(1);
                        tasksByPfn[pfn] = list;
                    }
                    list.Add((childName, state, $"{systemAppDataSubKey}\\{pfn}\\{childName}"));
                }
            }

            if (tasksByPfn.Count == 0) return;

            // Match only active PFNs against installed packages in Repository\Packages (filters out uninstalled ghost keys)
            using var repoRoot = hiveRoot.OpenSubKey(packageRepoSubKey, writable: false);
            if (repoRoot == null) return;

            var pkgByPfn = new Dictionary<string, (string FullName, string RegDisplayName, string RootFolder, string ExternalLocation)>(StringComparer.OrdinalIgnoreCase);
            foreach (var fullName in repoRoot.GetSubKeyNames())
            {
                string pfn = PackageFamilyNameFromFullName(fullName);
                if (pfn.Length == 0 || !tasksByPfn.ContainsKey(pfn))
                    continue;

                using var pkgKey = repoRoot.OpenSubKey(fullName, writable: false);
                if (pkgKey == null) continue;
                string regDisp = pkgKey.GetValue("DisplayName")?.ToString() ?? "";
                string rootFolder = pkgKey.GetValue("PackageRootFolder")?.ToString() ?? "";
                string extLoc = pkgKey.GetValue("ExternalLocation")?.ToString() ?? "";

                if (!pkgByPfn.TryGetValue(pfn, out var prev) || (prev.RootFolder.Length == 0 && rootFolder.Length > 0) || Directory.Exists(rootFolder))
                    pkgByPfn[pfn] = (fullName, regDisp, rootFolder, extLoc);
            }

            foreach (var (pfn, tasks) in tasksByPfn)
            {
                if (!pkgByPfn.TryGetValue(pfn, out var pkg))
                    continue; // Uninstalled package residue

                ParseAppxStartupMetadata(
                    pkg.FullName,
                    pkg.RootFolder,
                    pkg.ExternalLocation,
                    out string manifestAppDisplay,
                    out string publisherDisplay,
                    out string fallbackAppExe,
                    out var manifestTasks);

                string baseAppName = ResolvePackageDisplayString(pkg.FullName, pkg.RegDisplayName);
                if (IsUnresolvedResourceToken(baseAppName))
                    baseAppName = manifestAppDisplay;
                if (IsUnresolvedResourceToken(baseAppName) || string.IsNullOrWhiteSpace(baseAppName))
                    baseAppName = CleanPackageShortName(pfn);

                foreach (var t in tasks)
                {
                    manifestTasks.TryGetValue(t.TaskId, out var taskMeta);
                    string entryName = baseAppName;
                    if (!string.IsNullOrWhiteSpace(taskMeta.TaskDisplayName) && !IsUnresolvedResourceToken(taskMeta.TaskDisplayName))
                    {
                        if (tasks.Count > 1 && !taskMeta.TaskDisplayName.Equals(baseAppName, StringComparison.OrdinalIgnoreCase))
                            entryName = $"{baseAppName} ({taskMeta.TaskDisplayName})";
                        else if (string.IsNullOrWhiteSpace(baseAppName))
                            entryName = taskMeta.TaskDisplayName;
                    }

                    string rawExe = !string.IsNullOrWhiteSpace(taskMeta.Executable) ? taskMeta.Executable : fallbackAppExe;
                    string resolvedExe = ResolvePackagedExecutable(rawExe, pkg.ExternalLocation, pkg.RootFolder);
                    string publisher = !string.IsNullOrWhiteSpace(publisherDisplay) && !IsUnresolvedResourceToken(publisherDisplay)
                        ? publisherDisplay
                        : InferSoftwareHint(resolvedExe);

                    bool enabled = t.State is 2 or 4;
                    bool policyLocked = t.State is 3 or 4;
                    string commandDisplay = resolvedExe.Length > 0 ? resolvedExe : (pkg.RootFolder.Length > 0 ? pkg.RootFolder : pkg.FullName);

                    output.Add(new StartupEntry(
                        Id: $"{StartupSourceKind.PackagedStartupTask}:{pfn}!{t.TaskId}",
                        Name: entryName,
                        Command: commandDisplay,
                        PublisherOrHint: publisher,
                        Source: StartupSourceKind.PackagedStartupTask,
                        Location: $"HKCU\\{t.SubKeyPath}",
                        Enabled: enabled,
                        CanToggleWithoutAdmin: true,
                        ResolvedExecutablePath: resolvedExe,
                        CanToggle: !policyLocked,
                        TriggerOrMode: policyLocked ? "策略锁定" : "登录自启",
                        IsMissingTarget: false,
                        ApprovedSubKey: t.SubKeyPath,
                        ApprovedValueName: "State",
                        SystemTarget: $"{pfn}!{t.TaskId}"));
                }
            }
        }
        catch
        {
            // Ignore malformed AppModel hive keys
        }
    }

    internal static string PackageFamilyNameFromFullName(string packageFullName)
    {
        if (string.IsNullOrWhiteSpace(packageFullName)) return "";
        int first = packageFullName.IndexOf('_');
        int last = packageFullName.LastIndexOf('_');
        if (first <= 0 || last <= first || last + 1 >= packageFullName.Length)
            return "";
        return string.Concat(packageFullName.AsSpan(0, first), "_", packageFullName.AsSpan(last + 1));
    }

    private static string CleanPackageShortName(string pfn)
    {
        int us = pfn.IndexOf('_');
        string head = us > 0 ? pfn[..us] : pfn;
        int dot = head.LastIndexOf('.');
        return dot >= 0 && dot + 1 < head.Length ? head[(dot + 1)..] : head;
    }

    private static bool IsUnresolvedResourceToken(string text) =>
        string.IsNullOrWhiteSpace(text) ||
        text.StartsWith("@{", StringComparison.Ordinal) ||
        text.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase);

    private static string ResolvePackageDisplayString(string packageFullName, string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string candidate = raw.Trim();
        if (candidate.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) && packageFullName.Length > 0)
            candidate = $"@{{{packageFullName}?{candidate}}}";
        if (candidate.StartsWith('@'))
        {
            var sb = new StringBuilder(512);
            if (RegistryNative.SHLoadIndirectString(candidate, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0)
                return sb.ToString().Trim();
        }
        return candidate;
    }

    private static string ResolvePackagedExecutable(string relativeExe, string externalLocation, string rootFolder)
    {
        if (string.IsNullOrWhiteSpace(relativeExe)) return "";
        string rel = relativeExe.Trim().Trim('"').Replace('/', '\\');
        if (Path.IsPathRooted(rel))
            return File.Exists(rel) ? rel : "";

        if (!string.IsNullOrWhiteSpace(externalLocation))
        {
            string extCandidate = Path.Combine(externalLocation, rel);
            if (File.Exists(extCandidate)) return extCandidate;
        }
        if (!string.IsNullOrWhiteSpace(rootFolder))
        {
            string rootCandidate = Path.Combine(rootFolder, rel);
            if (File.Exists(rootCandidate)) return rootCandidate;
        }
        return "";
    }

    private static void ParseAppxStartupMetadata(
        string packageFullName,
        string rootFolder,
        string externalLocation,
        out string appDisplayName,
        out string publisherDisplayName,
        out string fallbackExecutable,
        out Dictionary<string, (string Executable, string TaskDisplayName)> tasks)
    {
        appDisplayName = "";
        publisherDisplayName = "";
        fallbackExecutable = "";
        tasks = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);

        string manifestPath = "";
        if (!string.IsNullOrWhiteSpace(rootFolder))
        {
            string p = Path.Combine(rootFolder, "AppxManifest.xml");
            if (File.Exists(p)) manifestPath = p;
        }
        if (manifestPath.Length == 0 && !string.IsNullOrWhiteSpace(externalLocation))
        {
            string p = Path.Combine(externalLocation, "AppxManifest.xml");
            if (File.Exists(p)) manifestPath = p;
        }
        if (manifestPath.Length == 0) return;

        try
        {
            using var fs = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var doc = XDocument.Load(fs);
            var root = doc.Root;
            if (root == null) return;

            var props = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Properties");
            if (props != null)
            {
                string rawDisp = props.Elements().FirstOrDefault(e => e.Name.LocalName == "DisplayName")?.Value ?? "";
                string rawPub = props.Elements().FirstOrDefault(e => e.Name.LocalName == "PublisherDisplayName")?.Value ?? "";
                appDisplayName = ResolvePackageDisplayString(packageFullName, rawDisp);
                publisherDisplayName = ResolvePackageDisplayString(packageFullName, rawPub);
            }

            foreach (var appEl in root.Descendants().Where(e => e.Name.LocalName == "Application"))
            {
                if (fallbackExecutable.Length == 0)
                    fallbackExecutable = appEl.Attribute("Executable")?.Value ?? "";

                foreach (var st in appEl.Descendants().Where(e => e.Name.LocalName == "StartupTask"))
                {
                    string taskId = st.Attribute("TaskId")?.Value ?? "";
                    if (taskId.Length == 0) continue;
                    string exe = st.Attribute("Executable")?.Value ?? fallbackExecutable;
                    string rawTaskDisp = st.Attribute("DisplayName")?.Value ?? "";
                    string taskDisp = ResolvePackageDisplayString(packageFullName, rawTaskDisp);
                    tasks[taskId] = (exe, taskDisp);
                }
            }
        }
        catch
        {
            // Ignore unreadable or malformed manifest
        }
    }

    private static void ScanScheduledTasks(bool includeMicrosoft, List<StartupEntry> output)
    {
        try
        {
            using var apartment = ComApartment.Enter();
            using var service = ComDispatch.Create(ComDispatch.TaskScheduler);
            service.Call("Connect");
            using var root = service.Object("GetFolder", "\\");
            EnumerateTaskFolder(root, includeMicrosoft, output, 0);
        }
        catch { /* Task Scheduler service unavailable or restricted */ }
    }

    private static void EnumerateTaskFolder(ComDispatch folder, bool includeMicrosoft, List<StartupEntry> output, int depth)
    {
        if (depth > 4 || output.Count > 500) return;
        string folderPath = "";
        try { folderPath = folder.String("Path"); } catch { }
        bool isMicrosoftFolder = folderPath.StartsWith("\\Microsoft", StringComparison.OrdinalIgnoreCase);
        if (!includeMicrosoft && isMicrosoftFolder)
            return;

        try
        {
            // TASK_ENUM_HIDDEN = 1：确保隐藏的第三方后台保活任务也被透视出来
            using var tasks = folder.Object("GetTasks", 1);
            int count = checked((int)tasks.Integer("Count"));
            for (int index = 1; index <= count; index++)
            {
                using var task = tasks.Object("Item", index);
                string name = task.String("Name");
                string path = task.String("Path");
                bool enabled = task.Boolean("Enabled");
                string xml = "";
                try { xml = task.String("Xml"); } catch { }
                string rawCmdNode = ExtractXmlTag(xml, "Command");
                string cmd = ExtractTaskExecCommand(xml);
                string author = ExtractXmlTag(xml, "Author");
                bool isMicrosoft = isMicrosoftFolder || author.Contains("Microsoft", StringComparison.OrdinalIgnoreCase);
                if (!includeMicrosoft && isMicrosoft)
                    continue;

                // Skip STools' own read-only NTFS index helper task from casual disable accidents
                if (name.StartsWith("STools.Index.", StringComparison.OrdinalIgnoreCase))
                    continue;

                var (resolved, missing) = InspectCommandBinary(rawCmdNode.Length > 0 ? rawCmdNode : cmd);
                string triggerSummary = ExtractTaskTriggerSummary(xml);
                bool canToggle = !path.StartsWith("\\Microsoft\\Windows\\", StringComparison.OrdinalIgnoreCase);

                output.Add(new StartupEntry(
                    Id: $"ScheduledTask:{path}",
                    Name: name,
                    Command: cmd.Length > 0 ? cmd : path,
                    PublisherOrHint: author.Length > 0 && !author.StartsWith("$(@", StringComparison.Ordinal)
                        ? author
                        : InferSoftwareHint(resolved.Length > 0 ? resolved : cmd),
                    Source: StartupSourceKind.ScheduledTask,
                    Location: "任务计划程序 " + path,
                    Enabled: enabled,
                    CanToggleWithoutAdmin: false,
                    ResolvedExecutablePath: resolved,
                    CanToggle: canToggle,
                    TriggerOrMode: triggerSummary,
                    IsMissingTarget: missing,
                    SystemTarget: path));
            }
        }
        catch { }

        try
        {
            using var folders = folder.Object("GetFolders", 0);
            int count = checked((int)folders.Integer("Count"));
            for (int index = 1; index <= count; index++)
            {
                using var sub = folders.Object("Item", index);
                EnumerateTaskFolder(sub, includeMicrosoft, output, depth + 1);
            }
        }
        catch { }
    }

    private static void ScanThirdPartyServices(IReadOnlyList<DisabledServiceRecord> disabledBackups, List<StartupEntry> output)
    {
        var trackedDisabled = new HashSet<string>(disabledBackups.Select(x => x.ServiceName), StringComparer.OrdinalIgnoreCase);
        nint scm = OpenSCManagerW(null, null, SC_MANAGER_ENUMERATE_SERVICE);
        if (scm == 0) return;
        try
        {
            uint needed = 0, returned = 0, resume = 0;
            _ = EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_STATE_ALL,
                IntPtr.Zero, 0, out needed, out returned, ref resume, null);
            if (needed == 0) return;

            nint buf = Marshal.AllocHGlobal((int)needed);
            try
            {
                if (!EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, SERVICE_STATE_ALL,
                        buf, needed, out _, out returned, ref resume, null))
                    return;

                int stride = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                for (int i = 0; i < returned; i++)
                {
                    var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(buf + i * stride);
                    string svcName = Marshal.PtrToStringUni(item.lpServiceName) ?? "";
                    string dispName = Marshal.PtrToStringUni(item.lpDisplayName) ?? svcName;
                    if (string.IsNullOrWhiteSpace(svcName)) continue;

                    nint svc = OpenServiceW(scm, svcName, SERVICE_QUERY_CONFIG);
                    if (svc == 0) continue;
                    try
                    {
                        var cfg = QueryServiceConfig(svc);
                        if (cfg == null) continue;

                        bool isAuto = cfg.StartType == SERVICE_AUTO_START;
                        bool wasDisabledByUs = cfg.StartType == SERVICE_DEMAND_START && trackedDisabled.Contains(svcName);
                        if (!isAuto && !wasDisabledByUs) continue;

                        if (!IsSafeThirdPartyServiceBinary(cfg.BinaryPathName, out string exePath, out string publisher, out bool missing))
                            continue;

                        bool running = item.ServiceStatusProcess.dwCurrentState == SERVICE_RUNNING;
                        if (running) missing = false;
                        string modeLabel = isAuto
                            ? (running ? "开机自启 · 运行中" : "开机自启")
                            : (running ? "已改为手动 · 运行中" : "已改为手动");

                        output.Add(new StartupEntry(
                            Id: $"WindowsService:{svcName}",
                            Name: dispName,
                            Command: cfg.BinaryPathName,
                            PublisherOrHint: publisher.Length > 0 ? publisher : svcName,
                            Source: StartupSourceKind.WindowsService,
                            Location: $"系统服务 {svcName}",
                            Enabled: isAuto,
                            CanToggleWithoutAdmin: false,
                            ResolvedExecutablePath: exePath,
                            CanToggle: true,
                            TriggerOrMode: modeLabel,
                            IsMissingTarget: missing,
                            SystemTarget: svcName));
                    }
                    finally
                    {
                        CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch { }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    /// <summary>
    /// 严格过滤 Windows 系统内置服务与驱动，只放行安装目录在非系统目录且非 Microsoft 出品的第三方应用服务。
    /// </summary>
    internal static bool IsSafeThirdPartyServiceBinary(string binaryPathName, out string resolvedExe, out string publisher, out bool missing)
    {
        resolvedExe = "";
        publisher = "";
        missing = false;
        if (string.IsNullOrWhiteSpace(binaryPathName)) return false;

        string exe = ExtractExecutablePath(binaryPathName);
        if (string.IsNullOrWhiteSpace(exe) || !Path.IsPathRooted(exe)) return false;

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
        if (exe.StartsWith(winDir, StringComparison.OrdinalIgnoreCase))
            return false;

        string fileName = Path.GetFileName(exe);
        if (fileName.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("services.exe", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!File.Exists(exe))
        {
            if (IsFileDefinitelyMissing(exe))
            {
                missing = true;
                resolvedExe = "";
                publisher = Path.GetFileNameWithoutExtension(exe);
                return true;
            }
            // Directory/file exists but standard user lacks ACL read permission (e.g., ProgramData SYSTEM-only service)
            missing = false;
            resolvedExe = "";
            publisher = Path.GetFileNameWithoutExtension(exe);
            return true;
        }

        resolvedExe = exe;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exe);
            string company = info.CompanyName?.Trim() ?? "";
            if (company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase))
                return false;
            publisher = !string.IsNullOrWhiteSpace(info.ProductName) ? info.ProductName.Trim()
                : !string.IsNullOrWhiteSpace(company) ? company
                : Path.GetFileNameWithoutExtension(exe);
        }
        catch
        {
            publisher = Path.GetFileNameWithoutExtension(exe);
        }
        return true;
    }

    private static (string ResolvedPath, bool IsMissing) InspectCommandBinary(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return ("", false);
        if (File.Exists(commandLine)) return (commandLine, false);
        string exe = ExtractExecutablePath(commandLine);
        if (string.IsNullOrEmpty(exe)) return ("", false);
        if (File.Exists(exe)) return (exe, false);
        // Only flag missing when Win32 confirms FILE_NOT_FOUND / PATH_NOT_FOUND (never on ERROR_ACCESS_DENIED!)
        bool missing = Path.IsPathRooted(exe) && IsFileDefinitelyMissing(exe);
        return ("", missing);
    }

    /// <summary>区分「文件真的不存在 (2/3)」与「权限不足被拒绝访问 (5)」，避免对受保护目录的正常程序误报死链。</summary>
    internal static bool IsFileDefinitelyMissing(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path)) return false;
        uint attrs = GetFileAttributesW(path);
        if (attrs != 0xFFFFFFFFu) return false;
        int err = Marshal.GetLastWin32Error();
        return err is 2 /* ERROR_FILE_NOT_FOUND */ or 3 /* ERROR_PATH_NOT_FOUND */;
    }

    internal static string ResolveShortcutTarget(string lnkPath) => NativeShellLink.TargetPath(lnkPath);

    internal static string ExtractTaskTriggerSummary(string xml)
    {
        if (string.IsNullOrEmpty(xml)) return "后台触发";
        var tags = new List<string>(2);
        if (xml.Contains("<BootTrigger", StringComparison.OrdinalIgnoreCase)) tags.Add("开机启动");
        if (xml.Contains("<LogonTrigger", StringComparison.OrdinalIgnoreCase)) tags.Add("登录时");
        if (xml.Contains("<CalendarTrigger", StringComparison.OrdinalIgnoreCase) || xml.Contains("<TimeTrigger", StringComparison.OrdinalIgnoreCase)) tags.Add("定时运行");
        if (xml.Contains("<EventTrigger", StringComparison.OrdinalIgnoreCase)) tags.Add("事件触发");
        if (xml.Contains("<IdleTrigger", StringComparison.OrdinalIgnoreCase)) tags.Add("空闲时");
        if (xml.Contains("<SessionStateChangeTrigger", StringComparison.OrdinalIgnoreCase)) tags.Add("解锁时");
        return tags.Count > 0 ? string.Join(" / ", tags.Take(2)) : "后台触发";
    }

    private static string ExtractTaskExecCommand(string xml)
    {
        if (string.IsNullOrEmpty(xml)) return "";
        var cmd = ExtractXmlTag(xml, "Command");
        var args = ExtractXmlTag(xml, "Arguments");
        return args.Length > 0 ? $"{cmd} {args}" : cmd;
    }

    private static string ExtractXmlTag(string xml, string tag)
    {
        var m = Regex.Match(xml, $"<{tag}>([^<]+)</{tag}>", RegexOptions.IgnoreCase);
        return m.Success ? System.Net.WebUtility.HtmlDecode(m.Groups[1].Value).Trim() : "";
    }

    private static string InferSoftwareHint(string commandOrPath)
    {
        if (string.IsNullOrWhiteSpace(commandOrPath)) return "";
        string exe = File.Exists(commandOrPath) ? commandOrPath : ExtractExecutablePath(commandOrPath);
        if (exe.Length > 0 && File.Exists(exe))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(exe);
                if (!string.IsNullOrWhiteSpace(info.ProductName)) return info.ProductName.Trim();
                if (!string.IsNullOrWhiteSpace(info.CompanyName)) return info.CompanyName.Trim();
            }
            catch { }
            return Path.GetFileNameWithoutExtension(exe);
        }
        return "";
    }

    public static string ExtractExecutablePath(string commandLine)
    {
        var s = commandLine.Trim();
        if (s.StartsWith('"'))
        {
            int end = s.IndexOf('"', 1);
            if (end > 1) return Environment.ExpandEnvironmentVariables(s[1..end]);
        }
        int exeIdx = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exeIdx > 0)
            return Environment.ExpandEnvironmentVariables(s[..(exeIdx + 4)].Trim());
        return "";
    }

    private sealed record ServiceConfigInfo(uint ServiceType, uint StartType, string BinaryPathName);

    private static ServiceConfigInfo? QueryServiceConfig(nint hService)
    {
        _ = QueryServiceConfigW(hService, IntPtr.Zero, 0, out uint needed);
        if (needed == 0 || needed > 65536) return null;
        nint buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!QueryServiceConfigW(hService, buf, needed, out _)) return null;
            var raw = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(buf);
            string bin = Marshal.PtrToStringUni(raw.lpBinaryPathName) ?? "";
            return new ServiceConfigInfo(raw.dwServiceType, raw.dwStartType, bin);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SERVICE_QUERY_CONFIG = 0x0001;
    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SC_ENUM_PROCESS_INFO = 0;
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_WIN32_SHARE_PROCESS = 0x00000020;
    private const uint SERVICE_WIN32 = SERVICE_WIN32_OWN_PROCESS | SERVICE_WIN32_SHARE_PROCESS;
    private const uint SERVICE_STATE_ALL = 0x00000003;
    private const uint SERVICE_AUTO_START = 0x00000002;
    private const uint SERVICE_DEMAND_START = 0x00000003;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const uint SERVICE_RUNNING = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QUERY_SERVICE_CONFIG
    {
        public uint dwServiceType;
        public uint dwStartType;
        public uint dwErrorControl;
        public IntPtr lpBinaryPathName;
        public IntPtr lpLoadOrderGroup;
        public uint dwTagId;
        public IntPtr lpDependencies;
        public IntPtr lpServiceStartName;
        public IntPtr lpDisplayName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint OpenServiceW(nint hSCManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumServicesStatusExW(nint hSCManager, uint infoLevel, uint serviceType, uint serviceState,
        IntPtr services, uint bufSize, out uint bytesNeeded, out uint servicesReturned, ref uint resumeHandle, string? groupName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfigW(nint hService, IntPtr serviceConfig, uint bufSize, out uint bytesNeeded);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ChangeServiceConfigW(nint hService, uint serviceType, uint startType, uint errorControl,
        string? binaryPathName, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? serviceStartName, string? password, string? displayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(nint hSCObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFileAttributesW(string lpFileName);
}
