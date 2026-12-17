using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using STools.Contracts;
using Microsoft.Win32.SafeHandles;

namespace STools.Features.Search
{
    public enum IndexAuthState
    {
        NotAuthorized = 0,
        Ready = 1,
        PathChanged = 2
    }

    // Only fixed NTFS index worker actions are registered (read-only MFT/USN scans, plus
    // one-time standard USN journal initialization when a volume has no active journal).
    // The executable and registration live beneath Program Files with a protected ACL.
    public static class IndexAccess
    {
        private static string WorkerSourcePath => Path.Combine(AppContext.BaseDirectory, "Workers", "STools.IndexWorker.exe");
        private const string WorkerContract = "stools-ntfs-user-filter-v4";
        private const string SystemSid = "S-1-5-18";
        public static string OwnerSid { get { using var identity = WindowsIdentity.GetCurrent(); return identity.User.Value; } }
        private static string TaskName(string sid) => "STools.Index." + sid;

        internal static string InstallRoot(string sid)
        {
            new SecurityIdentifier(sid);
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "SinE", "STools", "Index-" + sid);
        }

        private static string RegistrationPath(string sid) => Path.Combine(InstallRoot(sid), "registration.txt");

        public static string Status()
        {
            try
            {
                string worker;
                IndexAuthState state = CheckState(out worker);
                return state switch
                {
                    IndexAuthState.Ready => "已完成一次授权，日常启动与同步无需再次提权。",
                    IndexAuthState.PathChanged => "程序安装路径已变更，需重新授权一次快速索引。",
                    _ => "首次启用需一次授权；界面和打开的应用保持普通权限。"
                };
            }
            catch
            {
                return "索引授权入口需要初始化或修复。";
            }
        }

        public static IndexAuthState CheckState(out string worker)
        {
            worker = null;
            string sid = OwnerSid, own = Environment.ProcessPath;
            var registration = ReadRegistration(sid);
            if (registration == null || registration[0] != sid)
                return IndexAuthState.NotAuthorized;
            if (!String.Equals(registration[1], own, StringComparison.OrdinalIgnoreCase))
                return IndexAuthState.PathChanged;

            worker = Path.Combine(InstallRoot(sid), "index-" + registration[2] + ".exe");
            if (!File.Exists(worker) || IsReparse(worker) || HashFile(worker) != registration[2])
            {
                worker = null;
                return IndexAuthState.NotAuthorized;
            }

            using (var apartment = ComApartment.Enter())
            {
                using var service = ComDispatch.Create(ComDispatch.TaskScheduler);
                service.Call("Connect");
                using var folder = service.Object("GetFolder", "\\");
                using var task = FindTask(folder, sid);
                if (task == null) { worker = null; return IndexAuthState.NotAuthorized; }
                using var definition = task.Object("Definition");
                using var principal = definition.Object("Principal");
                using var actions = definition.Object("Actions");
                using var action = actions.Integer("Count") == 1 ? actions.Object("Item", 1) : null;
                bool valid = action != null && action.Integer("Type") == 0 &&
                    String.Equals(action.String("Path"), worker, StringComparison.OrdinalIgnoreCase) &&
                    action.String("Arguments") == WorkerArguments(sid) &&
                    principal.Integer("RunLevel") == 1 &&
                    principal.Integer("LogonType") == 5 &&
                    PrincipalMatches(principal.String("UserId"), SystemSid) &&
                    task.Boolean("Enabled");
                if (!valid)
                {
                    worker = null;
                    return IndexAuthState.NotAuthorized;
                }
                return IndexAuthState.Ready;
            }
        }

        private static ComDispatch FindTask(ComDispatch folder, string sid)
        {
            try { return folder.Object("GetTask", TaskName(sid)); }
            catch (COMException) { return null; }
        }

        public static bool TryReady(out string worker) => CheckState(out worker) == IndexAuthState.Ready;

        private static string WorkerArguments(string sid) =>
            "--ntfs-worker \"$(Arg0)\" --parent-pid \"$(Arg1)\" --registered-owner " + sid;

        internal static bool PrincipalMatches(string user, string sid)
        {
            if (String.Equals(user, sid, StringComparison.OrdinalIgnoreCase)) return true;
            try { return ((SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier))).Value == sid; }
            catch (IdentityNotMappedException) { return false; }
            catch (ArgumentException) { return false; }
        }

        public static string Ensure(CancellationToken token)
        {
            string worker;
            if (TryReady(out worker)) return worker;
            token.ThrowIfCancellationRequested();
            using (var setup = Process.Start(new ProcessStartInfo(
                WorkerSourcePath,
                "--setup-index-access --parent-pid " + Process.GetCurrentProcess().Id + " --owner-sid " + OwnerSid)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            }))
            {
                if (setup == null) throw new IOException("索引授权初始化未启动。");
                while (!setup.WaitForExit(200)) token.ThrowIfCancellationRequested();
                if (setup.ExitCode != 0)
                {
                    string error = Path.Combine(InstallRoot(OwnerSid), "setup-error.txt");
                    string detail = File.Exists(error) && new FileInfo(error).Length < 32768 ? File.ReadAllText(error) : "错误代码 " + setup.ExitCode;
                    throw new IOException("索引授权初始化失败：" + detail);
                }
            }
            token.ThrowIfCancellationRequested();
            if (!TryReady(out worker)) throw new IOException("索引授权入口验证失败。");
            return worker;
        }

        public static void StartWorker(string pipeName, int parentId)
        {
            if (!ValidPipe(pipeName, parentId)) throw new ArgumentException("Invalid worker request.");
            using (var apartment = ComApartment.Enter())
            {
                using var service = ComDispatch.Create(ComDispatch.TaskScheduler);
                service.Call("Connect");
                using var folder = service.Object("GetFolder", "\\");
                using var task = folder.Object("GetTask", TaskName(OwnerSid));
                task.Call("Run", (object)new[] { pipeName, parentId.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            }
        }

        public static void Remove()
        {
            using (var setup = Process.Start(new ProcessStartInfo(
                WorkerSourcePath,
                "--setup-index-access --remove-index-access --parent-pid " + Process.GetCurrentProcess().Id + " --owner-sid " + OwnerSid)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            }))
            {
                if (setup == null) throw new IOException("移除程序未启动。");
                setup.WaitForExit();
                if (setup.ExitCode != 0) throw new IOException("未能移除授权组件。");
            }
        }

        internal static bool ValidPipe(string name, int parentId) =>
            parentId > 0 && name != null &&
            Regex.IsMatch(name, "\\AWinSearch\\.Ntfs\\." + parentId + "\\.[a-f0-9]{32}\\z", RegexOptions.CultureInvariant);

        internal static SafeAccessTokenHandle OpenVerifiedCaller(Process parent, string ownerSid)
        {
            using var self = WindowsIdentity.GetCurrent();
            if (!self.IsSystem || string.IsNullOrEmpty(ownerSid)) return null;
            var registration = ReadRegistration(ownerSid);
            if (registration == null || registration[0] != ownerSid) return null;

            string own = Environment.ProcessPath;
            string worker = Path.Combine(InstallRoot(ownerSid), "index-" + registration[2] + ".exe");
            if (!String.Equals(own, worker, StringComparison.OrdinalIgnoreCase) || HashFile(own) != registration[2]) return null;

            // Pin the process object before checking its image, logon session and primary token.
            var process = parent.SafeHandle;
            var image = new StringBuilder(32768);
            int length = image.Capacity;
            if (!QueryFullProcessImageName(process.DangerousGetHandle(), 0, image, ref length) ||
                !String.Equals(image.ToString(), registration[1], StringComparison.OrdinalIgnoreCase) ||
                !OpenCallerToken(process, 0x000A /* TOKEN_QUERY | TOKEN_DUPLICATE */, out var token)) return null;
            try
            {
                using var identity = new WindowsIdentity(token.DangerousGetHandle());
                if (identity.User?.Value == ownerSid &&
                    GetTokenInformation(token, 12 /* TokenSessionId */, out int session, sizeof(int), out _) &&
                    session == parent.SessionId && session != 0) return token;
            }
            catch { token.Dispose(); throw; }
            token.Dispose();
            return null;
        }

        public static bool CurrentUserOwnsLocalAdmin()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    return true;
                if (GetTokenInformation(identity.AccessToken, 18 /* TokenElevationType */, out int elevType, sizeof(int), out _))
                    return elevType == 2 /* Full */ || elevType == 3 /* Limited (UAC split-token Administrator) */;
            }
            catch { }
            return false;
        }

        internal static bool IsSplitOrFullAdmin(SafeAccessTokenHandle callerToken)
        {
            if (callerToken == null || callerToken.IsInvalid) return false;
            try
            {
                using (var identity = new WindowsIdentity(callerToken.DangerousGetHandle()))
                {
                    if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                        return true;
                }
                if (!GetTokenInformation(callerToken, 18 /* TokenElevationType */, out int elevType, sizeof(int), out _))
                    return false;
                if (elevType == 2 /* Full */) return true;
                if (elevType == 3 /* Limited */ &&
                    GetTokenLinkedHandle(callerToken, 19 /* TokenLinkedToken */, out IntPtr linked, IntPtr.Size, out _) &&
                    linked != IntPtr.Zero)
                {
                    try
                    {
                        using var linkedIdentity = new WindowsIdentity(linked);
                        return new WindowsPrincipal(linkedIdentity).IsInRole(WindowsBuiltInRole.Administrator);
                    }
                    finally { CloseHandle(linked); }
                }
            }
            catch { }
            return false;
        }

        [DllImport("advapi32.dll", EntryPoint = "OpenProcessToken", SetLastError = true)]
        private static extern bool OpenCallerToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int length, out int needed);
        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
        private static extern bool GetTokenLinkedHandle(SafeAccessTokenHandle token, int kind, out IntPtr value, int length, out int needed);

        private static string[] ReadRegistration(string sid)
        {
            string path = RegistrationPath(sid);
            if (!File.Exists(path) || IsReparse(path) || new FileInfo(path).Length > 32768) return null;
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            return lines.Length == 4 && lines[3] == WorkerContract && Regex.IsMatch(lines[2], "\\A[a-f0-9]{64}\\z") ? lines : null;
        }

        private static bool IsReparse(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        internal static string HashFile(string path)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(file)).Replace("-", "").ToLowerInvariant();
        }

        internal static int SetupMain(string[] args)
        {
            try
            {
                if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                    return 20;

                string own = Environment.ProcessPath;
                bool installerMode = args.Contains("--installer-setup");
                bool removeMode = args.Contains("--remove-index-access");
                string client;
                var targetSids = new List<string>();

                if (installerMode)
                {
                    string workerDir = Path.GetDirectoryName(own);
                    if (String.IsNullOrEmpty(workerDir) || !String.Equals(Path.GetFileName(workerDir), "Workers", StringComparison.OrdinalIgnoreCase))
                        return 21;
                    string appDir = Path.GetFullPath(Path.Combine(workerDir, ".."));
                    client = Path.Combine(appDir, "STools.exe");
                    if (!removeMode && !File.Exists(client))
                        return 21;

                    if (removeMode)
                    {
                        string root = Path.GetDirectoryName(InstallRoot(OwnerSid));
                        if (!Directory.Exists(root)) return 0;
                        foreach (var dir in Directory.EnumerateDirectories(root, "Index-S-1-*"))
                        {
                            if (IsReparse(dir)) continue;
                            string candidate = Path.GetFileName(dir).Substring("Index-".Length);
                            if (!Regex.IsMatch(candidate, @"\AS-1-[0-9-]+\z")) continue;
                            string path = Path.Combine(dir, "registration.txt");
                            if (!File.Exists(path) || IsReparse(path) || new FileInfo(path).Length > 32768) continue;
                            var lines = File.ReadAllLines(path);
                            if (RegistrationBelongsTo(lines, candidate, client))
                                targetSids.Add(candidate);
                        }
                    }
                    else
                    {
                        string processArg = SearchEnvironment.GetArgument(args, "--installer-owner-process");
                        string explicitSid = SearchEnvironment.GetArgument(args, "--owner-sid");
                        if (processArg != null)
                        {
                            if (!int.TryParse(processArg, out var pid) || pid <= 0) return 21;
                            explicitSid = ResolveInstallerOwner(pid);
                            if (String.IsNullOrEmpty(explicitSid)) return 21;
                        }
                        if (!String.IsNullOrWhiteSpace(explicitSid))
                        {
                            new SecurityIdentifier(explicitSid);
                            targetSids.Add(explicitSid);
                        }
                        else
                        {
                            string shellSid = ResolveInteractiveShellSid();
                            if (!String.IsNullOrWhiteSpace(shellSid)) targetSids.Add(shellSid);
                            if (!targetSids.Contains(OwnerSid, StringComparer.OrdinalIgnoreCase))
                                targetSids.Add(OwnerSid);
                        }
                    }
                }
                else
                {
                    string sid = SearchEnvironment.GetArgument(args, "--owner-sid");
                    int parentId;
                    if (String.IsNullOrEmpty(sid) || !Int32.TryParse(SearchEnvironment.GetArgument(args, "--parent-pid"), out parentId))
                        return 20;

                    using (var parent = Process.GetProcessById(parentId))
                    {
                        if (ProcessSid(parentId) != sid) return 21;
                        client = parent.MainModule.FileName;
                        if (!String.Equals(Path.Combine(Path.GetDirectoryName(client), "Workers", "STools.IndexWorker.exe"), own, StringComparison.OrdinalIgnoreCase))
                            return 21;
                    }
                    targetSids.Add(sid);
                }

                foreach (string sid in targetSids)
                {
                    int code = ApplySetupForSid(own, client, sid, removeMode);
                    if (code != 0) return code;
                }
                return 0;
            }
            catch (Exception ex)
            {
                try
                {
                    string path = Path.Combine(InstallRoot(OwnerSid), "setup-error.txt");
                    if (Directory.Exists(Path.GetDirectoryName(path)) &&
                        !IsReparse(Path.GetDirectoryName(path)) &&
                        (!File.Exists(path) || !IsReparse(path)))
                    {
                        File.WriteAllText(path, ex.ToString());
                    }
                }
                catch { }
                return 23;
            }
        }

        private static int ApplySetupForSid(string own, string client, string sid, bool removeMode)
        {
            string installRoot = InstallRoot(sid);
            string baseRoot = Path.GetDirectoryName(installRoot);

            if (removeMode && !Directory.Exists(installRoot)) return 0;
            if (!removeMode) EnsureSharedBaseDirectory(baseRoot);
            // Serialize setup, repair and removal for this account, including across user sessions.
            using var lease = AcquireSetupLease(installRoot);
            if (!removeMode)
            {
                EnsureProtectedDirectory(installRoot, sid);
                string digest = HashFile(own), worker = Path.Combine(installRoot, "index-" + digest + ".exe");

                if (!StageWorker(own, worker, digest, path => ProtectFile(path, sid))) return 22;
                StopLingeringWorkers(installRoot);

                string destination = RegistrationPath(sid), temporary = destination + ".tmp";
                try
                {
                    File.Delete(temporary);
                    using (var fs = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        writer.WriteLine(sid);
                        writer.WriteLine(client);
                        writer.WriteLine(digest);
                        writer.WriteLine(WorkerContract);
                        writer.Flush();
                        fs.Flush(true);
                    }

                    using var apartment = ComApartment.Enter();
                    using var service = ComDispatch.Create(ComDispatch.TaskScheduler);
                    service.Call("Connect");
                    using var folder = service.Object("GetFolder", "\\");
                    using var definition = service.Object("NewTask", 0);
                    using var information = definition.Object("RegistrationInfo");
                    information.Set("Description", "STools 按需读取 NTFS 文件名与路径（未启用变更日志的 NTFS 卷按系统标准初始化）；应用退出后索引进程结束。");
                    using var principal = definition.Object("Principal");
                    principal.Set("UserId", SystemSid);
                    principal.Set("LogonType", 5);
                    principal.Set("RunLevel", 1);
                    using var settings = definition.Object("Settings");
                    settings.Set("Enabled", true);
                    settings.Set("Hidden", true);
                    settings.Set("AllowDemandStart", true);
                    settings.Set("DisallowStartIfOnBatteries", false);
                    settings.Set("StopIfGoingOnBatteries", false);
                    settings.Set("ExecutionTimeLimit", "PT0S");
                    settings.Set("MultipleInstances", 3);
                    using var actions = definition.Object("Actions");
                    using var action = actions.Object("Create", 0);
                    action.Set("Path", worker);
                    action.Set("Arguments", WorkerArguments(sid));
                    string security = "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;" + sid + ")";
                    CommitRegistrationWithRollback(
                        temporary,
                        destination,
                        () => folder.Call("RegisterTaskDefinition", TaskName(sid), definition, 6, SystemSid, null, 5, security),
                        protectFile: path => ProtectFile(path, sid));
                }
                finally
                {
                    TryDeleteFile(temporary);
                }
                // Keep the previous executable until the task and its registration have switched.
                try
                {
                    foreach (string old in Directory.EnumerateFiles(installRoot, "index-*.exe"))
                        if (!String.Equals(old, worker, StringComparison.OrdinalIgnoreCase) && IsIndexWorker(installRoot, old))
                            TryDeleteFile(old);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                return 0;
            }
            else
            {
                // Another installation may have taken over this user's task since enumeration.
                if (!Directory.Exists(installRoot)) return 0;
                string registration = RegistrationPath(sid);
                if (IsReparse(installRoot) || IsReparse(registration) || new FileInfo(registration).Length > 32768)
                    return 21;
                if (!RegistrationBelongsTo(File.ReadAllLines(registration), sid, client)) return 21;
                using (var apartment = ComApartment.Enter())
                {
                    using var service = ComDispatch.Create(ComDispatch.TaskScheduler);
                    service.Call("Connect");
                    using var folder = service.Object("GetFolder", "\\");
                    try
                    {
                        using var task = folder.Object("GetTask", TaskName(sid));
                        try { task.Call("Stop", 0); }
                        catch (COMException ex) when (ex.ErrorCode == unchecked((int)0x8004130B)) { }
                        folder.Call("DeleteTask", TaskName(sid), 0);
                    }
                    catch (COMException ex) { if (ex.ErrorCode != unchecked((int)0x80070002)) throw; }
                }

                StopLingeringWorkers(installRoot);
                RemoveWorkerFiles(installRoot);
                return 0;
            }
        }

        internal static bool RegistrationBelongsTo(string[] lines, string sid, string client) =>
            lines.Length == 4 && lines[0] == sid && String.Equals(lines[1], client, StringComparison.OrdinalIgnoreCase);

        internal static FileStream AcquireSetupLease(string installRoot) =>
            new FileStream(installRoot + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.None, 1, FileOptions.DeleteOnClose);

        private static void TryDeleteFile(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // The scheduler update must be the last fallible commit step. An old worker will
        // reject a mismatched record while the task switches. Never replay a task definition
        // read from the machine or delete an existing task to compensate for a file error.
        internal static void CommitRegistrationWithRollback(
            string temporary, string destination, Action registerTask, Action<string> protectFile)
        {
            string backup = null;
            try
            {
                protectFile(temporary);
                if (File.Exists(destination))
                {
                    if (IsReparse(destination) || new FileInfo(destination).Length > 32768)
                        throw new IOException("索引登记文件异常，未更改计划任务。");
                    backup = destination + ".previous-" + Guid.NewGuid().ToString("N");
                    File.Copy(destination, backup);
                }
                // Rename within the protected directory. The new file carries its own ACL.
                File.Move(temporary, destination, overwrite: backup != null);
                try { registerTask(); }
                catch (Exception failure)
                {
                    try
                    {
                        if (backup == null) File.Delete(destination);
                        else File.Move(backup, destination, overwrite: true);
                    }
                    catch (Exception recovery)
                    {
                        // A locked destination can also block rollback. Keep the prior bytes for repair.
                        string detail = backup == null ? "请重试授权。" : "旧登记保留在 " + backup;
                        backup = null;
                        throw new IOException("索引任务注册及登记恢复均失败。" + detail,
                            new AggregateException(failure, recovery));
                    }
                    throw;
                }
            }
            finally
            {
                TryDeleteFile(temporary);
                if (backup != null) TryDeleteFile(backup);
            }
        }

        internal static bool StageWorker(string sourcePath, string worker, string digest, Action<string> protectFile)
        {
            bool replacing = File.Exists(worker);
            if (replacing)
            {
                if (IsReparse(worker)) return false;
                if (HashFile(worker) == digest)
                {
                    protectFile(worker);
                    return true;
                }
            }

            // A failed or interrupted copy must not poison the content-addressed path on retry.
            string staging = worker + ".tmp";
            File.Delete(staging);
            try
            {
                using (var source = File.OpenRead(sourcePath))
                using (var target = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    source.CopyTo(target);
                    target.Flush(true);
                }
                if (HashFile(staging) != digest) return false;
                protectFile(staging);
                File.Move(staging, worker, overwrite: replacing);
                return true;
            }
            finally { TryDeleteFile(staging); }
        }

        internal static bool IsIndexWorker(string root, string image) =>
            String.Equals(Path.GetDirectoryName(image), root, StringComparison.OrdinalIgnoreCase) &&
            Regex.IsMatch(Path.GetFileName(image), @"\Aindex-[a-f0-9]{64}\.exe\z");

        internal static void RemoveWorkerFiles(string root)
        {
            // Retain the ownership record until the last worker is gone so a failed removal is retryable.
            foreach (string file in Directory.GetFiles(root, "index-*.exe"))
                if (IsIndexWorker(root, file))
                    File.Delete(file);
            foreach (string file in Directory.GetFiles(root, "index-*.exe.tmp"))
                if (IsIndexWorker(root, Path.ChangeExtension(file, null)))
                    File.Delete(file);
            foreach (string file in Directory.GetFiles(root, "registration.txt.previous-*"))
                if (Regex.IsMatch(Path.GetFileName(file), @"\Aregistration\.txt\.previous-[a-f0-9]{32}\z"))
                    File.Delete(file);
            File.Delete(Path.Combine(root, "setup-error.txt"));
            File.Delete(Path.Combine(root, "registration.txt.tmp"));
            File.Delete(Path.Combine(root, "registration.txt"));
            if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
        }

        // ExecAsOriginalUser starts this binary with the installer's original token. Keep a
        // short-lived witness so alternate admin credentials and shell-less installs work alike.
        internal static int StartOwnerWitness()
        {
            using var witness = Process.Start(new ProcessStartInfo(Environment.ProcessPath, "--wait-installer-owner")
            {
                UseShellExecute = false, CreateNoWindow = true
            });
            return witness?.Id ?? 0;
        }

        private static string WitnessEvent(int pid) => @"Local\STools.Index.InstallOwner." + pid;

        internal static int WaitAsInstallerOwner()
        {
            var acl = new EventWaitHandleSecurity();
            acl.SetAccessRuleProtection(true, false);
            using var owner = WindowsIdentity.GetCurrent();
            acl.AddAccessRule(new EventWaitHandleAccessRule(owner.User,
                EventWaitHandleRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                EventWaitHandleRights.Modify, AccessControlType.Allow));
            using var done = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset,
                WitnessEvent(Environment.ProcessId), out bool created, acl);
            return created && done.WaitOne(TimeSpan.FromSeconds(30)) ? 0 : 1;
        }

        private static string ResolveInstallerOwner(int pid)
        {
            using var witness = Process.GetProcessById(pid);
            using var setup = Process.GetCurrentProcess();
            var handle = witness.SafeHandle;
            var image = new StringBuilder(32768);
            int length = image.Capacity;
            if (witness.SessionId != setup.SessionId ||
                !QueryFullProcessImageName(handle.DangerousGetHandle(), 0, image, ref length) ||
                !String.Equals(image.ToString(), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                return null;
            for (int i = 0; i < 100 && !witness.HasExited; i++)
            {
                if (EventWaitHandleAcl.TryOpenExisting(WitnessEvent(pid), EventWaitHandleRights.Modify, out var done))
                {
                    using (done)
                    {
                        string sid = ProcessSid(pid);
                        done.Set();
                        return sid;
                    }
                }
                Thread.Sleep(25);
            }
            return null;
        }

        private static string ResolveInteractiveShellSid()
        {
            try
            {
                IntPtr shellWnd = GetShellWindow();
                if (shellWnd == IntPtr.Zero) return null;
                uint pid;
                GetWindowThreadProcessId(shellWnd, out pid);
                if (pid == 0) return null;
                return ProcessSid((int)pid);
            }
            catch { return null; }
        }

        private static void EnsureSharedBaseDirectory(string path)
        {
            string parent = Path.GetDirectoryName(path);
            if (!String.IsNullOrEmpty(parent) && Directory.Exists(parent) && IsReparse(parent))
                throw new IOException("索引安装目录不能是重解析点。");
            Directory.CreateDirectory(path);
            if (IsReparse(path)) throw new IOException("索引安装目录不能是重解析点。");
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (var identity in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(acl);
        }

        private static void EnsureProtectedDirectory(string path, string sid)
        {
            Directory.CreateDirectory(path);
            if (IsReparse(path)) throw new IOException("索引安装目录不能是重解析点。");
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (var identity in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(acl);
        }

        private static void ProtectFile(string path, string sid)
        {
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
            foreach (var identity in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(identity, FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            new FileInfo(path).SetAccessControl(acl);
        }

        private static void StopLingeringWorkers(string installRoot)
        {
            // The client-side worker also handles unrelated menu and startup changes.
            // Only a scheduled worker owned by this account may be stopped here.
            const uint terminateAndQuery = 0x00101001; // PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE
            foreach (var proc in Process.GetProcesses())
            {
                using (proc)
                {
                    IntPtr handle = IntPtr.Zero;
                    try
                    {
                        if (proc.Id == Environment.ProcessId ||
                            !proc.ProcessName.StartsWith("index-", StringComparison.OrdinalIgnoreCase)) continue;
                        // Pin one minimal-rights handle from path verification through termination to avoid PID reuse
                        // and avoid requesting PROCESS_ALL_ACCESS against SYSTEM-owned scheduled workers.
                        handle = OpenProcess(terminateAndQuery, false, (uint)proc.Id);
                        if (handle == IntPtr.Zero) continue;
                        var image = new StringBuilder(32768);
                        int length = image.Capacity;
                        if (!QueryFullProcessImageName(handle, 0, image, ref length) ||
                            !IsIndexWorker(installRoot, image.ToString())) continue;
                        if (TerminateProcess(handle, 1))
                            WaitForSingleObject(handle, 1500);
                    }
                    catch { }
                    finally
                    {
                        if (handle != IntPtr.Zero) CloseHandle(handle);
                    }
                }
            }
        }

        private static string ProcessSid(int pid)
        {
            IntPtr process = OpenProcess(0x1000, false, (uint)pid), token;
            if (process == IntPtr.Zero) return null;
            try
            {
                if (!OpenProcessToken(process, 8, out token)) return null;
                try { using (var identity = new WindowsIdentity(token)) return identity.User.Value; }
                finally { CloseHandle(token); }
            }
            finally { CloseHandle(process); }
        }

        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint id);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    }
}
