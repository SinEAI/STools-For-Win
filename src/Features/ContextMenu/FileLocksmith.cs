using STools.Contracts;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace STools.Features.ContextMenu;

public sealed record LockedProcessInfo(
    int ProcessId,
    string Name,
    string ExecutablePath,
    string ServiceShortName,
    bool IsCriticalSystemProcess,
    long ProcessStartTimeFileTime = 0,
    bool IsExplorerWindow = false,
    nint ExplorerWindowHandle = 0,
    string WindowTitle = "");

public sealed record LockScanResult(
    IReadOnlyList<LockedProcessInfo> Processes,
    bool Truncated,
    int ScannedFileCount,
    string TargetPath,
    bool IsDirectory);

public sealed record WindowOwnerInfo(
    nint WindowHandle,
    int ProcessId,
    string ProcessName,
    string ExecutablePath,
    string WindowTitle,
    string ClassName,
    bool IsCriticalSystemProcess = false,
    long ProcessStartTimeFileTime = 0,
    int BoundsLeft = 0,
    int BoundsTop = 0,
    int BoundsRight = 0,
    int BoundsBottom = 0);

/// <summary>
/// 占用与定位引擎：
/// 1. 广度优先目录枚举 + Windows Restart Manager (rstrtmgr.dll) 查文件锁 + IShellWindows 检测正停留在目标目录的资源管理器窗口；
/// 2. 支持单次 UAC 提权结束高权限占用/流氓弹窗进程，支持解锁后安全移入回收站；
/// 3. 支持实时瞄准查询桌面任意窗口（含 UWP CoreWindow 解包）的真实所属进程与物理边界框。
/// </summary>
public static class FileLocksmith
{
    private static readonly HashSet<string> ProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "smss", "csrss", "wininit", "services", "lsass", "svchost", "winlogon", "dwm", "explorer"
    };

    public static Task<IReadOnlyList<LockedProcessInfo>> FindLockingProcessesAsync(string targetPath, CancellationToken ct = default) =>
        Task.Run(() => FindLockingProcesses(targetPath, ct), ct);

    public static IReadOnlyList<LockedProcessInfo> FindLockingProcesses(string targetPath, CancellationToken ct = default) =>
        FindLockingProcessesDetailed(targetPath, ct).Processes;

    public static Task<LockScanResult> FindLockingProcessesDetailedAsync(string targetPath, CancellationToken ct = default) =>
        Task.Run(() => FindLockingProcessesDetailed(targetPath, ct), ct);

    internal static string ResolveTargetPath(string targetPath)
    {
        string input = targetPath?.Trim().Trim('"') ?? "";
        if (string.IsNullOrWhiteSpace(input))
            throw new ArgumentException("请选择或输入要检查的文件或目录路径。");

        // Paths supplied by Explorer may contain literal %NAME% components. Only
        // expand a leading variable in typed input, never the selected filename.
        int end = input[0] == '%' ? input.IndexOf('%', 1) : -1;
        if (end > 1 &&
            (end == input.Length - 1 || input[end + 1] is '\\' or '/') &&
            !File.Exists(input) && !Directory.Exists(input) &&
            Environment.GetEnvironmentVariable(input[1..end]) is { Length: > 0 } prefix)
            input = prefix + input[(end + 1)..];
        return Path.GetFullPath(input);
    }

    public static LockScanResult FindLockingProcessesDetailed(string targetPath, CancellationToken ct = default)
    {
        const int maxFiles = 1024;
        string full = ResolveTargetPath(targetPath);
        var resources = new List<string>();
        bool truncated = false;
        bool isDirectory = false;

        if (File.Exists(full))
        {
            resources.Add(full);
        }
        else if (Directory.Exists(full))
        {
            isDirectory = true;
            truncated = EnumerateFilesBreadthFirst(full, maxFiles, resources, ct);
        }
        else
        {
            throw new FileNotFoundException("找不到指定的文件或目录。", full);
        }

        var results = new List<LockedProcessInfo>();

        // 1. Check open Explorer windows currently parked inside this directory (Restart Manager cannot detect CWD/Explorer folder view!)
        if (isDirectory)
        {
            foreach (var win in FindExplorerWindowsHoldingDirectory(full))
                results.Add(win);
        }

        // 2. Check open file handles via Restart Manager
        if (resources.Count > 0)
        {
            var key = Guid.NewGuid().ToString("N");
            int err = RmStartSession(out uint session, 0, key);
            if (err != 0)
                throw new Win32Exception(err, "无法启动系统占用检查会话。");

            try
            {
                string[] arr = resources.ToArray();
                err = RmRegisterResources(session, (uint)arr.Length, arr, 0, null, 0, null);
                if (err != 0)
                    throw new Win32Exception(err, "注册检查目标失败。");

                uint needed = 0, count = 0, rebootReasons = 0;
                err = RmGetList(session, out needed, ref count, null, ref rebootReasons);
                if (err == 234 /* ERROR_MORE_DATA */)
                {
                    count = needed + 4;
                    var infos = new RmProcessInfo[count];
                    err = RmGetList(session, out needed, ref count, infos, ref rebootReasons);
                    if (err != 0)
                        throw new Win32Exception(err, "读取占用进程详情失败。");

                    for (int i = 0; i < count; i++)
                    {
                        int pid = infos[i].Process.ProcessId;
                        if (pid <= 0 || pid == Environment.ProcessId) continue;
                        string exePath = QueryProcessPath(pid);
                        string appName = !string.IsNullOrWhiteSpace(infos[i].AppName) ? infos[i].AppName : Path.GetFileNameWithoutExtension(exePath);
                        string procName = exePath.Length > 0 ? Path.GetFileNameWithoutExtension(exePath) : appName;
                        bool critical = ProtectedProcessNames.Contains(procName) || infos[i].ApplicationType == RmAppType.Critical;
                        long startFt = ((long)infos[i].Process.ProcessStartTime.dwHighDateTime << 32) | (uint)infos[i].Process.ProcessStartTime.dwLowDateTime;
                        results.Add(new LockedProcessInfo(pid, appName, exePath, infos[i].ServiceShortName ?? "", critical, startFt));
                    }
                }
                else if (err != 0)
                {
                    throw new Win32Exception(err, "读取占用进程列表失败。");
                }
            }
            finally
            {
                _ = RmEndSession(session);
            }
        }

        // Keep Explorer windows distinct by handle, deduplicate ordinary processes by PID
        var deduped = new List<LockedProcessInfo>(results.Count);
        var seenPids = new HashSet<int>();
        foreach (var item in results)
        {
            if (item.IsExplorerWindow)
            {
                deduped.Add(item);
            }
            else if (seenPids.Add(item.ProcessId))
            {
                deduped.Add(item);
            }
        }

        // 3. Supplement Restart Manager with process CWD + watchdog-guarded kernel File handle scan:
        //    catches terminals (pwsh/cmd/node/python) parked in the folder, FileSystemWatcher directory handles
        //    (even on empty directories), and locked files beyond the 1,024-file BFS cap.
        ScanWorkingDirectoriesAndOpenHandles(full, isDirectory, seenPids, deduped, ct);

        var ordered = deduped
            .OrderByDescending(x => x.IsExplorerWindow)
            .ThenBy(x => x.IsCriticalSystemProcess)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new LockScanResult(ordered, truncated, resources.Count, full, isDirectory);
    }

    private static bool EnumerateFilesBreadthFirst(string rootDir, int maxFiles, List<string> output, CancellationToken ct)
    {
        var queue = new Queue<string>();
        queue.Enqueue(rootDir);
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            string dir = queue.Dequeue();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    ct.ThrowIfCancellationRequested();
                    if (output.Count >= maxFiles) return true;
                    output.Add(file);
                }
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(sub);
                    if (name.Equals(".git", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                        queue.Enqueue(sub);
                    }
                    catch { }
                }
            }
            catch { }
        }
        return false;
    }

    private static List<LockedProcessInfo> FindExplorerWindowsHoldingDirectory(string targetDir)
    {
        var found = new List<LockedProcessInfo>();
        string normTarget = targetDir.TrimEnd('\\', '/');
        try
        {
            using var apartment = ComApartment.Enter();
            using var shell = ComDispatch.Create(ComDispatch.ShellApplication);
            using var windows = shell.Object("Windows");
            int count = checked((int)windows.Integer("Count"));
            for (int index = 0; index < count; index++)
            {
                using var win = windows.OptionalObject("Item", index);
                if (win == null) continue;
                string url = "";
                try { url = win.String("LocationURL"); } catch { }
                if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !uri.IsFile)
                    continue;

                string localPath = uri.LocalPath.TrimEnd('\\', '/');
                bool matches = localPath.Equals(normTarget, StringComparison.OrdinalIgnoreCase) ||
                               localPath.StartsWith(normTarget + "\\", StringComparison.OrdinalIgnoreCase);
                if (!matches) continue;

                nint hwnd = (nint)win.Integer("HWND");
                if (hwnd == 0) continue;
                _ = GetWindowThreadProcessId(hwnd, out uint pid);
                string title = "";
                try { title = win.String("LocationName"); } catch { }
                found.Add(new LockedProcessInfo(
                    ProcessId: (int)pid,
                    Name: "资源管理器窗口",
                    ExecutablePath: localPath,
                    ServiceShortName: "",
                    IsCriticalSystemProcess: false,
                    ProcessStartTimeFileTime: QueryProcessStartFileTime((int)pid),
                    IsExplorerWindow: true,
                    ExplorerWindowHandle: hwnd,
                    WindowTitle: string.IsNullOrWhiteSpace(title) ? localPath : title));
            }
        }
        catch { /* Explorer may be unavailable while enumerating its windows. */ }
        return found;
    }

    public static void CloseExplorerWindow(nint hwnd)
    {
        if (hwnd == 0) return;
        PostMessageW(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    public static void TerminateLockingProcess(LockedProcessInfo target)
    {
        if (target.IsExplorerWindow)
        {
            CloseExplorerWindow(target.ExplorerWindowHandle);
            return;
        }
        TerminateProcessDirect(target.ProcessId, target.Name, target.IsCriticalSystemProcess, target.ProcessStartTimeFileTime);
    }

    public static async Task TerminateLockingProcessAsync(LockedProcessInfo target, bool allowElevation = true, CancellationToken ct = default)
    {
        if (target.IsExplorerWindow)
        {
            CloseExplorerWindow(target.ExplorerWindowHandle);
            await Task.Delay(180, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await Task.Run(() => TerminateProcessDirect(target.ProcessId, target.Name, target.IsCriticalSystemProcess, target.ProcessStartTimeFileTime), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (allowElevation && (ex is UnauthorizedAccessException || (ex is Win32Exception w32 && w32.NativeErrorCode == 5)))
        {
            await SystemOperations.ExecuteElevatedAsync(
                new SystemOpRequest(SystemOpKind.TerminateProcess, target.Name,
                    ProcessId: target.ProcessId, ProcessStartTimeFileTime: target.ProcessStartTimeFileTime), ct).ConfigureAwait(false);
        }
    }

    public static async Task TerminateWindowOwnerAsync(WindowOwnerInfo owner, bool allowElevation = true, CancellationToken ct = default)
    {
        if (owner.IsCriticalSystemProcess)
            throw new InvalidOperationException($"「{owner.ProcessName}」属于系统核心进程，禁止在此直接结束。");
        try
        {
            await Task.Run(() => TerminateProcessDirect(owner.ProcessId, owner.ProcessName, owner.IsCriticalSystemProcess, owner.ProcessStartTimeFileTime), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (allowElevation && (ex is UnauthorizedAccessException || (ex is Win32Exception w32 && w32.NativeErrorCode == 5)))
        {
            await SystemOperations.ExecuteElevatedAsync(
                new SystemOpRequest(SystemOpKind.TerminateProcess, owner.ProcessName,
                    ProcessId: owner.ProcessId, ProcessStartTimeFileTime: owner.ProcessStartTimeFileTime), ct).ConfigureAwait(false);
        }
    }

    internal static void TerminateProcessElevatedCore(int pid, long expectedStartTimeFileTime)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
            throw new InvalidOperationException("不能结束系统核心进程或 STools 自身。");

        using var proc = Process.GetProcessById(pid);
        if (ProtectedProcessNames.Contains(proc.ProcessName))
            throw new InvalidOperationException($"「{proc.ProcessName}」属于系统核心进程，禁止直接结束。");
        TerminateMatchedProcess(pid, expectedStartTimeFileTime);
        proc.WaitForExit(3000);
    }

    private static void TerminateProcessDirect(int pid, string displayName, bool markedCritical, long expectedStartTimeFileTime)
    {
        if (markedCritical)
            throw new InvalidOperationException($"「{displayName}」属于系统核心进程，为保证系统稳定禁止在此直接结束。");
        if (pid <= 4 || pid == Environment.ProcessId)
            throw new InvalidOperationException("不能结束系统核心进程或 STools 自身。");

        using var proc = Process.GetProcessById(pid);
        if (proc.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("占用方是 Windows 资源管理器 (explorer.exe)，建议先关闭对应文件夹窗口或预览窗格。");
        if (ProtectedProcessNames.Contains(proc.ProcessName))
            throw new InvalidOperationException($"「{proc.ProcessName}」属于系统核心进程，为保证系统稳定禁止在此直接结束。");

        TerminateMatchedProcess(pid, expectedStartTimeFileTime);
        proc.WaitForExit(3000);
    }

    /// <summary>
    /// Query and terminate on one handle. A zero or failed start-time read used to fall through to Kill,
    /// so a recycled PID could be ended without a match.
    /// </summary>
    internal static void TerminateMatchedProcess(int pid, long expectedStartTimeFileTime)
    {
        if (expectedStartTimeFileTime == 0)
            throw new InvalidOperationException("结束进程必须带上启动时间，请重新扫描后再试。");
        nint handle = OpenProcess(0x1000 | 0x0001 /* QUERY_LIMITED | TERMINATE */, false, (uint)pid);
        if (handle == 0)
        {
            int error = Marshal.GetLastWin32Error();
            if (error == 5) throw new Win32Exception(error);
            throw new InvalidOperationException("无法打开目标进程，请重新扫描后再试。");
        }
        try
        {
            if (!GetProcessTimes(handle, out var creation, out _, out _, out _))
                throw new InvalidOperationException("无法核对进程启动时间，请重新扫描后再试。");
            long actual = ((long)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime;
            if (actual != expectedStartTimeFileTime)
                throw new InvalidOperationException("目标进程已退出或 PID 已被复用，请重新扫描。");
            if (!TerminateProcess(handle, 1))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>按确认的绝对路径请求回收。若系统无法回收，必须另行显示永久删除警告。</summary>
    public static void SendToRecycleBin(string targetPath)
    {
        if (!Path.IsPathFullyQualified(targetPath))
            throw new ArgumentException("请使用已经检查过的完整路径。");
        string full = Path.GetFullPath(targetPath);
        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能删除磁盘根目录。");
        if (root.Length != 3 || root[1] != ':' || new DriveInfo(root).DriveType != DriveType.Fixed)
            throw new InvalidOperationException("仅支持将本地固定磁盘上的文件或目录移入回收站。");
        if (!File.Exists(full) && !Directory.Exists(full))
            throw new FileNotFoundException("目标文件或目录已不存在。", full);

        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = full + "\0\0",
            // WANTNUKEWARNING overrides NOCONFIRMATION for permanent deletion.
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_WANTNUKEWARNING
        };
        int res = SHFileOperationW(ref op);
        if (op.fAnyOperationsAborted)
            throw new IOException("系统未完成回收操作，请检查目标是否仍在原位置。");
        if (res != 0)
            throw new IOException($"无法将目标移入回收站（错误码 0x{res:X}），可能仍被其他程序占用。");
    }

    public static WindowOwnerInfo? InspectWindowAtScreenPoint(int x, int y)
    {
        nint hwnd = WindowFromPoint(new NativePoint { X = x, Y = y });
        if (hwnd == 0) return null;
        nint root = GetAncestor(hwnd, 2 /* GA_ROOT */);
        if (root != 0) hwnd = root;
        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;

        var titleBuf = new StringBuilder(512);
        _ = GetWindowTextW(hwnd, titleBuf, titleBuf.Capacity);
        var classBuf = new StringBuilder(256);
        _ = GetClassNameW(hwnd, classBuf, classBuf.Capacity);
        var className = classBuf.ToString();

        // UWP 应用的顶层外壳是 ApplicationFrameWindow (ApplicationFrameHost.exe)，需遍历子窗口定位真实应用进程
        if (string.Equals(className, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
        {
            uint hostPid = pid;
            uint uwpPid = 0;
            EnumChildWindows(hwnd, (child, lParam) =>
            {
                _ = GetWindowThreadProcessId(child, out uint cpid);
                if (cpid != 0 && cpid != hostPid)
                {
                    uwpPid = cpid;
                    return false;
                }
                return true;
            }, 0);
            if (uwpPid != 0) pid = uwpPid;
        }

        string exePath = QueryProcessPath((int)pid);
        string procName = exePath.Length > 0 ? Path.GetFileNameWithoutExtension(exePath) : $"PID {pid}";
        bool critical = pid <= 4 || pid == (uint)Environment.ProcessId || ProtectedProcessNames.Contains(procName);
        long startFt = QueryProcessStartFileTime((int)pid);

        if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out NativeRect rc, Marshal.SizeOf<NativeRect>()) != 0)
            _ = GetWindowRect(hwnd, out rc);

        return new WindowOwnerInfo(hwnd, (int)pid, procName, exePath, titleBuf.ToString(), className, critical, startFt, rc.Left, rc.Top, rc.Right, rc.Bottom);
    }

    private static string QueryProcessPath(int pid)
    {
        nint handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
        if (handle == 0) return "";
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(handle, 0, sb, ref size) ? sb.ToString() : "";
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static long QueryProcessStartFileTime(int pid)
    {
        nint handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
        if (handle == 0) return 0;
        try
        {
            return GetProcessTimes(handle, out var creation, out _, out _, out _)
                ? ((long)creation.dwHighDateTime << 32) | (uint)creation.dwLowDateTime
                : 0;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static void ScanWorkingDirectoriesAndOpenHandles(
        string fullTarget,
        bool isDirectory,
        HashSet<int> seenPids,
        List<LockedProcessInfo> output,
        CancellationToken ct)
    {
        string normTarget = NormalizeDosPath(fullTarget);
        if (normTarget.Length == 0) return;

        int selfPid = Environment.ProcessId;

        // Pass A: Running process executable path + x64 PEB CurrentDirectory.DosPath (~2ms, zero pipe hang risk)
        ScanProcessImagesAndPebWorkingDirectory(normTarget, isDirectory, selfPid, seenPids, output, ct);

        // Pass B: Kernel File handle table scan with per-handle watchdog (catches FileSystemWatcher directory handles,
        // 32-bit process CWDs, and open file handles deeper than 1,024 files)
        ScanKernelDiskHandlesBounded(normTarget, isDirectory, selfPid, seenPids, output, ct);
    }

    private static void ScanProcessImagesAndPebWorkingDirectory(
        string normTarget,
        bool isDirectory,
        int selfPid,
        HashSet<int> seenPids,
        List<LockedProcessInfo> output,
        CancellationToken ct)
    {
        uint[] pids = new uint[4096];
        if (!K32EnumProcesses(pids, (uint)(pids.Length * sizeof(uint)), out uint bytesReturned))
            return;

        int count = (int)(bytesReturned / sizeof(uint));
        byte[] ptrBuf = new byte[IntPtr.Size];
        byte[] usBuf = new byte[16]; // UNICODE_STRING on x64: Length(2), MaxLength(2), Pad(4), Buffer(8)
        byte[] charBytes = new byte[2048];

        for (int i = 0; i < count; i++)
        {
            if ((i & 63) == 0) ct.ThrowIfCancellationRequested();
            int pid = (int)pids[i];
            if (pid <= 4 || pid == selfPid || seenPids.Contains(pid))
                continue;

            string exePath = QueryProcessPath(pid);
            if (exePath.Length > 0 && PathMatchesTarget(NormalizeDosPath(exePath), normTarget, isDirectory))
            {
                AddDetectedProcess(pid, exePath, seenPids, output);
                continue;
            }

            if (!isDirectory || IntPtr.Size != 8)
                continue;

            // Read x64 PEB -> ProcessParameters (+0x20) -> CurrentDirectory.DosPath (+0x38)
            nint hRead = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, (uint)pid);
            if (hRead == 0) continue;
            try
            {
                if (IsWow64Process(hRead, out bool wow64) && wow64)
                    continue;
                if (NtQueryInformationProcess(hRead, 0 /* ProcessBasicInformation */, out PROCESS_BASIC_INFORMATION pbi, Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(), out _) != 0)
                    continue;
                if (pbi.PebBaseAddress == 0)
                    continue;
                if (!ReadProcessMemory(hRead, pbi.PebBaseAddress + 0x20, ptrBuf, ptrBuf.Length, out nuint readPtr) || (int)readPtr != ptrBuf.Length)
                    continue;
                nint procParams = (nint)BitConverter.ToInt64(ptrBuf, 0);
                if (procParams == 0)
                    continue;
                if (!ReadProcessMemory(hRead, procParams + 0x38, usBuf, 16, out nuint readUs) || (int)readUs != 16)
                    continue;

                ushort byteLen = BitConverter.ToUInt16(usBuf, 0);
                nint strPtr = (nint)BitConverter.ToInt64(usBuf, 8);
                if (byteLen < 4 || byteLen > 65534 || (byteLen & 1) != 0 || strPtr == 0)
                    continue;

                byte[] targetBuf = byteLen <= charBytes.Length ? charBytes : new byte[byteLen];
                if (!ReadProcessMemory(hRead, strPtr, targetBuf, byteLen, out nuint readChars) || (int)readChars != byteLen)
                    continue;

                string cwd = NormalizeDosPath(Encoding.Unicode.GetString(targetBuf, 0, byteLen));
                if (cwd.Length > 0 && PathMatchesTarget(cwd, normTarget, targetIsDirectory: true))
                {
                    AddDetectedProcess(pid, exePath, seenPids, output);
                }
            }
            catch
            {
                // Process exited or memory layout inaccessible during read
            }
            finally
            {
                CloseHandle(hRead);
            }
        }
    }

    private sealed class HandleWorkItem
    {
        public int Index;
        public List<(int Priority, int Pid, nint HandleVal, nint KernelObj)> Candidates = null!;
        public HashSet<int> MatchedPids = null!;
        public HashSet<nint> MatchingObjs = null!;
        public HashSet<nint> NonMatchingObjs = null!;
        public string NormTarget = "";
        public bool IsDirectory;
        public long CurrentCallStartTick;
        public volatile bool Stop;
    }

    private static void ScanKernelDiskHandlesBounded(
        string normTarget,
        bool isDirectory,
        int selfPid,
        HashSet<int> seenPids,
        List<LockedProcessInfo> output,
        CancellationToken ct)
    {
        // Open SystemDirectory with 0 desired access to learn the exact kernel ObjectTypeIndex for File objects
        string probeDir = Environment.SystemDirectory;
        if (string.IsNullOrWhiteSpace(probeDir)) return;

        nint probeHandle = CreateFileW(
            probeDir,
            0,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            IntPtr.Zero,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            IntPtr.Zero);
        if (probeHandle == 0 || probeHandle == -1)
            return;

        nint tableBuf = 0;
        try
        {
            int capacity = 512 * 1024;
            tableBuf = Marshal.AllocHGlobal(capacity);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int status = NtQuerySystemInformation(SystemExtendedHandleInformation, tableBuf, capacity, out int needed);
                if (status == 0)
                    break;
                if (status != STATUS_INFO_LENGTH_MISMATCH || capacity >= 64 * 1024 * 1024)
                    return;
                Marshal.FreeHGlobal(tableBuf);
                tableBuf = 0;
                capacity = Math.Max(capacity * 2, needed + 65536);
                tableBuf = Marshal.AllocHGlobal(capacity);
            }

            long rawCount = IntPtr.Size == 8 ? Marshal.ReadInt64(tableBuf) : Marshal.ReadInt32(tableBuf);
            if (rawCount <= 0 || rawCount > 2_000_000)
                return;

            int headerSize = IntPtr.Size * 2;
            int entrySize = Marshal.SizeOf<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
            nint firstEntry = tableBuf + headerSize;
            int totalEntries = (int)Math.Min(rawCount, (capacity - headerSize) / entrySize);

            ushort fileTypeIndex = 0;
            nuint selfPidNu = (nuint)selfPid;
            nuint probeVal = (nuint)probeHandle;
            for (int i = 0; i < totalEntries; i++)
            {
                var e = Marshal.PtrToStructure<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>(firstEntry + i * entrySize);
                if (e.UniqueProcessId == selfPidNu && e.HandleValue == probeVal)
                {
                    fileTypeIndex = e.ObjectTypeIndex;
                    break;
                }
            }
            if (fileTypeIndex == 0)
                return;

            var candidates = new List<(int Priority, int Pid, nint HandleVal, nint KernelObj)>(4096);
            for (int i = 0; i < totalEntries; i++)
            {
                var e = Marshal.PtrToStructure<SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>(firstEntry + i * entrySize);
                if (e.ObjectTypeIndex != fileTypeIndex)
                    continue;
                ulong rawPid = e.UniqueProcessId;
                if (rawPid <= 4 || rawPid > int.MaxValue || (int)rawPid == selfPid)
                    continue;
                int pid = (int)rawPid;
                if (seenPids.Contains(pid))
                    continue;
                // Probe directory/traverse/list handles first so synchronous named-pipe masks (0x0012019F / 0x00120189 / 0x001A019F) never delay directory lock scans
                int priority = e.GrantedAccess is 0x0012019Fu or 0x00120189u or 0x001A019Fu ? 1 : 0;
                candidates.Add((priority, pid, (nint)e.HandleValue, e.Object));
            }
            if (candidates.Count == 0)
                return;

            candidates.Sort(static (a, b) =>
            {
                int cmp = a.Priority.CompareTo(b.Priority);
                return cmp != 0 ? cmp : a.Pid.CompareTo(b.Pid);
            });

            var matchedPids = new HashSet<int>();
            var matchingObjs = new HashSet<nint>();
            var nonMatchingObjs = new HashSet<nint>();
            var state = new HandleWorkItem
            {
                Index = 0,
                Candidates = candidates,
                MatchedPids = matchedPids,
                MatchingObjs = matchingObjs,
                NonMatchingObjs = nonMatchingObjs,
                NormTarget = normTarget,
                IsDirectory = isDirectory
            };

            long deadline = Environment.TickCount64 + 450;
            int respawns = 0;
            while (Volatile.Read(ref state.Index) < candidates.Count && Environment.TickCount64 < deadline && respawns <= 2)
            {
                ct.ThrowIfCancellationRequested();
                var done = new ManualResetEventSlim(false);
                var localState = state;
                var worker = new Thread(() =>
                {
                    try { RunHandleProbeWorker(localState); }
                    catch { }
                    finally { done.Set(); }
                })
                {
                    IsBackground = true,
                    Name = "STools.LocksmithHandleProbe"
                };
                worker.Start();

                bool exitedCleanly = false;
                while (Environment.TickCount64 < deadline)
                {
                    if (ct.IsCancellationRequested)
                    {
                        localState.Stop = true;
                        break;
                    }
                    if (done.Wait(15))
                    {
                        exitedCleanly = true;
                        break;
                    }
                    long callStart = Interlocked.Read(ref localState.CurrentCallStartTick);
                    if (callStart != 0 && Environment.TickCount64 - callStart > 55)
                    {
                        // Worker blocked on a synchronous named pipe: abandon this stuck handle & continue from Index + 1
                        localState.Stop = true;
                        int stuckIdx = Volatile.Read(ref localState.Index);
                        if (stuckIdx < candidates.Count)
                        {
                            lock (nonMatchingObjs) nonMatchingObjs.Add(candidates[stuckIdx].KernelObj);
                        }
                        state = new HandleWorkItem
                        {
                            Index = stuckIdx + 1,
                            Candidates = candidates,
                            MatchedPids = matchedPids,
                            MatchingObjs = matchingObjs,
                            NonMatchingObjs = nonMatchingObjs,
                            NormTarget = normTarget,
                            IsDirectory = isDirectory
                        };
                        respawns++;
                        break;
                    }
                }

                if (exitedCleanly)
                    break;
                if (Environment.TickCount64 >= deadline)
                {
                    localState.Stop = true;
                    break;
                }
            }

            int[] newPids;
            lock (matchedPids) newPids = matchedPids.ToArray();
            foreach (int pid in newPids)
            {
                string exePath = QueryProcessPath(pid);
                AddDetectedProcess(pid, exePath, seenPids, output);
            }
        }
        finally
        {
            if (tableBuf != 0) Marshal.FreeHGlobal(tableBuf);
            CloseHandle(probeHandle);
        }
    }

    private static void RunHandleProbeWorker(HandleWorkItem state)
    {
        nint currentProcess = GetCurrentProcess();
        int currentOpenPid = -1;
        nint hSourceProc = 0;
        var sb = new StringBuilder(1024);

        try
        {
            while (!state.Stop)
            {
                int idx = Volatile.Read(ref state.Index);
                if (idx >= state.Candidates.Count)
                    break;

                var item = state.Candidates[idx];
                bool alreadyMatchedPid;
                lock (state.MatchedPids) alreadyMatchedPid = state.MatchedPids.Contains(item.Pid);
                if (alreadyMatchedPid)
                {
                    Volatile.Write(ref state.Index, idx + 1);
                    continue;
                }

                if (item.KernelObj != 0)
                {
                    lock (state.MatchingObjs)
                    {
                        if (state.MatchingObjs.Contains(item.KernelObj))
                        {
                            lock (state.MatchedPids) state.MatchedPids.Add(item.Pid);
                            Volatile.Write(ref state.Index, idx + 1);
                            continue;
                        }
                    }
                    lock (state.NonMatchingObjs)
                    {
                        if (state.NonMatchingObjs.Contains(item.KernelObj))
                        {
                            Volatile.Write(ref state.Index, idx + 1);
                            continue;
                        }
                    }
                }

                if (item.Pid != currentOpenPid)
                {
                    if (hSourceProc != 0) { CloseHandle(hSourceProc); hSourceProc = 0; }
                    currentOpenPid = item.Pid;
                    hSourceProc = OpenProcess(PROCESS_DUP_HANDLE, false, (uint)item.Pid);
                }

                if (hSourceProc == 0)
                {
                    // Skip remaining handles for inaccessible (elevated/protected) PID
                    int next = idx + 1;
                    while (next < state.Candidates.Count && state.Candidates[next].Pid == item.Pid)
                        next++;
                    Volatile.Write(ref state.Index, next);
                    continue;
                }

                if (DuplicateHandle(hSourceProc, item.HandleVal, currentProcess, out nint dup, 0, false, DUPLICATE_SAME_ACCESS) && dup != 0)
                {
                    bool matched = false;
                    bool resolved = false;
                    try
                    {
                        Interlocked.Exchange(ref state.CurrentCallStartTick, Environment.TickCount64);
                        if (GetFileType(dup) == FILE_TYPE_DISK)
                        {
                            sb.Clear();
                            uint len = GetFinalPathNameByHandleW(dup, sb, (uint)sb.Capacity, 0);
                            if (len > 0 && len < sb.Capacity)
                            {
                                resolved = true;
                                string norm = NormalizeDosPath(sb.ToString(0, (int)len));
                                matched = norm.Length > 0 && PathMatchesTarget(norm, state.NormTarget, state.IsDirectory);
                            }
                            else if (len >= sb.Capacity && len <= 32768)
                            {
                                sb.EnsureCapacity((int)len + 4);
                                uint len2 = GetFinalPathNameByHandleW(dup, sb, (uint)sb.Capacity, 0);
                                if (len2 > 0 && len2 < sb.Capacity)
                                {
                                    resolved = true;
                                    string norm = NormalizeDosPath(sb.ToString(0, (int)len2));
                                    matched = norm.Length > 0 && PathMatchesTarget(norm, state.NormTarget, state.IsDirectory);
                                }
                            }
                        }
                        else
                        {
                            resolved = true;
                        }
                    }
                    finally
                    {
                        Interlocked.Exchange(ref state.CurrentCallStartTick, 0);
                        CloseHandle(dup);
                    }

                    if (state.Stop)
                        return;

                    if (matched)
                    {
                        if (item.KernelObj != 0)
                        {
                            lock (state.MatchingObjs) state.MatchingObjs.Add(item.KernelObj);
                        }
                        lock (state.MatchedPids) state.MatchedPids.Add(item.Pid);
                    }
                    else if (resolved && item.KernelObj != 0)
                    {
                        lock (state.NonMatchingObjs) state.NonMatchingObjs.Add(item.KernelObj);
                    }
                }

                Volatile.Write(ref state.Index, idx + 1);
            }
        }
        finally
        {
            if (hSourceProc != 0) CloseHandle(hSourceProc);
        }
    }

    private static void AddDetectedProcess(int pid, string exePath, HashSet<int> seenPids, List<LockedProcessInfo> output)
    {
        if (!seenPids.Add(pid)) return;
        string procName = exePath.Length > 0 ? Path.GetFileNameWithoutExtension(exePath) : "";
        if (procName.Length == 0)
        {
            try { using var p = Process.GetProcessById(pid); procName = p.ProcessName; }
            catch { return; } // Process already exited
        }
        bool critical = ProtectedProcessNames.Contains(procName);
        long startFt = QueryProcessStartFileTime(pid);
        output.Add(new LockedProcessInfo(pid, procName, exePath, "", critical, startFt));
    }

    private static string NormalizeDosPath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim();
        if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            s = @"\\" + s.Substring(8);
        else if (s.StartsWith(@"\\?\", StringComparison.Ordinal))
            s = s.Substring(4);
        s = s.Replace('/', '\\');
        if (s.IndexOf('~') >= 0)
        {
            var longSb = new StringBuilder(1024);
            uint n = GetLongPathNameW(s, longSb, (uint)longSb.Capacity);
            if (n > 0 && n < longSb.Capacity)
                s = longSb.ToString(0, (int)n);
        }
        if (s.Length > 3)
            s = s.TrimEnd('\\');
        return s;
    }

    private static bool PathMatchesTarget(string candidateNorm, string targetNorm, bool targetIsDirectory)
    {
        if (candidateNorm.Equals(targetNorm, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!targetIsDirectory)
            return false;
        string prefix = targetNorm.EndsWith("\\", StringComparison.Ordinal) ? targetNorm : targetNorm + "\\";
        return candidateNorm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private const uint WM_CLOSE = 0x0010;
    private const uint FO_DELETE = 3;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;
    private const uint PROCESS_DUP_HANDLE = 0x0040;
    private const uint DUPLICATE_SAME_ACCESS = 0x00000002;
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint FILE_SHARE_DELETE = 0x00000004;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
    private const uint FILE_TYPE_DISK = 0x0001;
    private const int SystemExtendedHandleInformation = 64;
    private const int STATUS_INFO_LENGTH_MISMATCH = unchecked((int)0xC0000004);

    private enum RmAppType
    {
        Unknown = 0,
        MainWindow = 1,
        OtherWindow = 2,
        Service = 3,
        Explorer = 4,
        Console = 5,
        Critical = 1000
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceShortName;
        public RmAppType ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint dwSessionHandle, uint nFiles, string[]? rgsFilenames, uint nApplications, RmUniqueProcess[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RmProcessInfo[]? rgAffectedApps, ref uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint dwSessionHandle);

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(NativePoint pt);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint gaFlags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, StringBuilder className, int maxCount);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attr, out NativeRect rect, int size);
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public nint ExitStatus;
        public nint PebBaseAddress;
        public nuint AffinityMask;
        public nint BasePriority;
        public nuint UniqueProcessId;
        public nuint InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX
    {
        public nint Object;
        public nuint UniqueProcessId;
        public nuint HandleValue;
        public uint GrantedAccess;
        public ushort CreatorBackTraceIndex;
        public ushort ObjectTypeIndex;
        public uint HandleAttributes;
        public uint Reserved;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(nint handle, uint exitCode);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool K32EnumProcesses([Out] uint[] lpidProcess, uint cb, out uint lpcbNeeded);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool IsWow64Process(nint hProcess, out bool wow64Process);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadProcessMemory(nint hProcess, nint lpBaseAddress, [Out] byte[] lpBuffer, int nSize, out nuint lpNumberOfBytesRead);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DuplicateHandle(nint hSourceProcessHandle, nint hSourceHandle, nint hTargetProcessHandle, out nint lpTargetHandle, uint dwDesiredAccess, bool bInheritHandle, uint dwOptions);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(nint hFile);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(nint hFile, [Out] StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetLongPathNameW(string lpszShortPath, [Out] StringBuilder lpszLongPath, uint cchBuffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int systemInformationClass, nint systemInformation, int systemInformationLength, out int returnLength);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(nint processHandle, int processInformationClass, out PROCESS_BASIC_INFORMATION processInformation, int processInformationLength, out int returnLength);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(nint proc, uint flags, StringBuilder exeName, ref uint size);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(nint proc, out System.Runtime.InteropServices.ComTypes.FILETIME creation, out System.Runtime.InteropServices.ComTypes.FILETIME exit, out System.Runtime.InteropServices.ComTypes.FILETIME kernel, out System.Runtime.InteropServices.ComTypes.FILETIME user);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW fileOp);
}
