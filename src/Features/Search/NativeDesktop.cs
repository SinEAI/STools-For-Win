using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using STools.Contracts;
namespace STools.Features.Search { public static class NativeDesktop {
        public static List<SearchResult> DiscoverApplications()
        {
            return RunSta<List<SearchResult>>(DiscoverApplicationsSta);
        }

        private static List<SearchResult> DiscoverApplicationsSta()
        {
            List<SearchResult> results = new List<SearchResult>();
            HashSet<string> identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var apartment = ComApartment.Enter();
            using var shell = TryCreate(ComDispatch.ShellApplication);
            using var wscript = TryCreate(new Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8"));
            string[] roots = new string[] {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
            };
            for (int i = 0; i < roots.Length; i++)
                AddShortcuts(roots[i], i < 2, shell, wscript, results, identities, paths);

            try
            {
                using var appsFolder = shell?.OptionalObject("NameSpace", "shell:AppsFolder");
                using var items = appsFolder?.OptionalObject("Items");
                int count = items == null ? 0 : checked((int)items.Integer("Count"));
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        using var item = items.OptionalObject("Item", i);
                        if (item == null) continue;
                        string name = item.String("Name");
                        string id = item.String("ExtendedProperty", "System.AppUserModel.ID");
                        string itemPath = item.String("Path");
                        if (String.IsNullOrWhiteSpace(id)) id = itemPath;
                        // Start-menu shortcuts cover Win32 applications. Packaged apps use AUMIDs.
                        if (String.IsNullOrWhiteSpace(name) || String.IsNullOrWhiteSpace(id) || id.IndexOf('!') < 0) continue;
                        string launchPath = "shell:AppsFolder\\" + id;
                        if (identities.Add("aumid:" + id) && paths.Add(launchPath))
                            results.Add(new SearchResult { Id = "app:" + launchPath, Name = name, Path = launchPath, Kind = ResultKind.App });
                    }
                    catch (Exception ex) when (IsShellFailure(ex)) { }
                }
            }
            catch (Exception ex) when (IsShellFailure(ex)) { }
            results.Sort(delegate(SearchResult a, SearchResult b) { return StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name); });
            return results;
        }

        private static void AddShortcuts(string root, bool recursive, ComDispatch shell, ComDispatch wscript,
            List<SearchResult> results, HashSet<string> identities, HashSet<string> paths)
        {
            if (String.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return;
            Stack<string> pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                string[] files;
                try { files = Directory.GetFiles(directory); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                try
                {
                    using var folder = shell?.OptionalObject("NameSpace", directory);
                    foreach (string path in files)
                    {
                        string extension = Path.GetExtension(path);
                        if (!String.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase) &&
                            !String.Equals(extension, ".appref-ms", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!paths.Add(path)) continue;
                        try
                        {
                            string name = Path.GetFileNameWithoutExtension(path);
                            string identity = path;
                            if (folder != null)
                            {
                                using var item = folder.OptionalObject("ParseName", Path.GetFileName(path));
                                if (item != null)
                                {
                                    string displayName = item.String("Name");
                                    if (!String.IsNullOrWhiteSpace(displayName)) name = displayName;
                                    string aumid = item.String("ExtendedProperty", "System.AppUserModel.ID");
                                    if (!String.IsNullOrWhiteSpace(aumid) && aumid.IndexOf('!') >= 0) identity = "aumid:" + aumid;
                                }
                            }
                            string targetStem = null;
                            if (wscript != null && String.Equals(extension, ".lnk", StringComparison.OrdinalIgnoreCase) && !identity.StartsWith("aumid:", StringComparison.OrdinalIgnoreCase))
                            {
                                using var shortcut = wscript.Object("CreateShortcut", path);
                                string target = shortcut.String("TargetPath");
                                string arguments = shortcut.String("Arguments");
                                if (!String.IsNullOrWhiteSpace(target))
                                {
                                    string targetExtension = Path.GetExtension(target);
                                    if (Directory.Exists(target)) continue;
                                    // Do not list readme/PDF/help shortcuts as launchable applications.
                                    if (!String.Equals(targetExtension, ".exe", StringComparison.OrdinalIgnoreCase) &&
                                        !String.Equals(targetExtension, ".com", StringComparison.OrdinalIgnoreCase) &&
                                        !String.Equals(targetExtension, ".bat", StringComparison.OrdinalIgnoreCase) &&
                                        !String.Equals(targetExtension, ".cmd", StringComparison.OrdinalIgnoreCase) &&
                                        !target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) continue;
                                    identity = target + "\n" + arguments;
                                    targetStem = ExtractShortcutTargetStem(target, arguments);
                                }
                            }
                            if (identities.Add(identity))
                                results.Add(new SearchResult { Id = "app:" + path, Name = name, Path = path, TargetStem = targetStem, Kind = ResultKind.App });
                        }
                        catch (Exception ex) when (IsShellFailure(ex))
                        {
                            // A malformed shortcut should not hide the remaining applications.
                        }
                    }
                }
                catch (Exception ex) when (IsShellFailure(ex)) { }
                if (!recursive) continue;
                try
                {
                    foreach (string child in Directory.GetDirectories(directory))
                    {
                        try { if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child); }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        public static bool CanRunAsAdministrator(SearchResult item)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.Path)) return false;
            if (item.Kind == ResultKind.Setting || item.Kind == ResultKind.Folder) return false;
            if (item.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return false;
            string ext = Path.GetExtension(item.Path);
            if (item.Kind == ResultKind.App)
                return ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                       ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase);
            return ext.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".msi", StringComparison.OrdinalIgnoreCase) ||
                   ext.Equals(".msc", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>以管理员权限启动程序（用户在 UAC 弹窗点击取消时返回 false，不抛异常报错）。</summary>
        public static bool OpenElevated(SearchResult item)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.Path)) throw new ArgumentException("结果路径为空。", "item");
            if (!CanRunAsAdministrator(item)) throw new InvalidOperationException("此项目不支持直接以管理员身份运行。");

            string launchFile = item.Path;
            string launchArgs = "";
            string workDir = "";

            if (launchFile.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                if (NativeShellLink.TryResolve(launchFile, out string target, out string args, out string wd) && PathPresence.Exists(target, directory: false))
                {
                    launchFile = target;
                    launchArgs = args;
                    workDir = wd;
                }
            }

            if (!PathPresence.MayStall(launchFile) && !File.Exists(launchFile))
                throw new FileNotFoundException("项目已移动或删除，请刷新索引。", launchFile);

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = launchFile,
                    Arguments = launchArgs ?? "",
                    UseShellExecute = true,
                    Verb = "runas"
                };
                if (!String.IsNullOrWhiteSpace(workDir) && !PathPresence.MayStall(workDir) && Directory.Exists(workDir))
                    psi.WorkingDirectory = workDir;
                else if (Path.GetDirectoryName(launchFile) is { Length: > 0 } parent && !PathPresence.MayStall(parent) && Directory.Exists(parent))
                    psi.WorkingDirectory = parent;

                Process.Start(psi);
                return true;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return false;
            }
        }

        /// <summary>解析 .lnk 快捷方式指向的真实程序路径（若本身就是可执行文件则原样返回）。</summary>
        public static string ResolveApplicationTargetPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                return "";
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                if (NativeShellLink.TryResolve(path, out string target, out _, out _) && PathPresence.Exists(target, directory: false))
                    return Path.GetFullPath(target);
            }
            return PathPresence.Exists(path, directory: false) ? Path.GetFullPath(path) : "";
        }

        public static void Open(SearchResult item, bool reveal)
        {
            Open(item, reveal, preferShortcutItself: false);
        }

        public static void Open(SearchResult item, bool reveal, bool preferShortcutItself)
        {
            if (item == null || String.IsNullOrWhiteSpace(item.Path)) throw new ArgumentException("结果路径为空。", "item");
            if (item.Path.IndexOf('\0') >= 0 || item.Path.IndexOf('"') >= 0) throw new ArgumentException("结果路径无效。", "item");
            if (item.Kind == ResultKind.Setting) {
                if (reveal) throw new InvalidOperationException("系统设置没有文件位置。");
                if (!SystemSettingsCatalog.IsSupportedUri(item.Path)) throw new InvalidOperationException("不支持此系统设置入口。");
                Process.Start(new ProcessStartInfo { FileName = item.Path, UseShellExecute = true }); return;
            }
            if (reveal)
            {
                if (item.Path.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("此应用由 Windows 管理，没有可显示的程序文件位置。");
                string targetToSelect = item.Path;
                if (!preferShortcutItself && item.Kind == ResultKind.App && item.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    string resolved = ResolveApplicationTargetPath(item.Path);
                    if (!String.IsNullOrEmpty(resolved)) targetToSelect = resolved;
                }
                if (!PathPresence.MayStall(targetToSelect) && !File.Exists(targetToSelect) && !Directory.Exists(targetToSelect))
                    throw new FileNotFoundException("项目已移动或删除，请刷新索引。", targetToSelect);
                string fullPath = Path.GetFullPath(targetToSelect);
                Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "/select," + QuoteArgument(fullPath)) { UseShellExecute = true });
                return;
            }
            if (!item.Path.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase) &&
                !PathPresence.MayStall(item.Path) && !File.Exists(item.Path) && !Directory.Exists(item.Path))
                throw new FileNotFoundException("项目已移动或删除，请刷新索引。", item.Path);
            Process.Start(new ProcessStartInfo { FileName = item.Path, UseShellExecute = true });
        }

        // Windows argument quoting, including the otherwise troublesome trailing backslash.
        private static string QuoteArgument(string value)
        {
            StringBuilder result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') result.Append('\\', slashes * 2 + 1).Append('"');
                else result.Append('\\', slashes).Append(c);
                slashes = 0;
            }
            result.Append('\\', slashes * 2).Append('"');
            return result.ToString();
        }

        private static T RunSta<T>(Func<T> action)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return action();
            T result = default(T);
            Exception error = null;
            Thread thread = new Thread(delegate() { try { result = action(); } catch (Exception ex) { error = ex; } });
            thread.IsBackground = true;
            thread.Name = "WinSearch Shell discovery";
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            if (error != null) throw new InvalidOperationException("Windows Shell 操作失败。", error);
            return result;
        }

        private static ComDispatch TryCreate(Guid classId)
        {
            try { return ComDispatch.Create(classId); }
            catch (COMException) { return null; }
        }

        internal static string ExtractShortcutTargetStem(string target, string arguments)
        {
            if (String.IsNullOrWhiteSpace(target) || target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                return null;
            string stem = Path.GetFileNameWithoutExtension(target);
            if (String.IsNullOrWhiteSpace(stem))
                return null;

            // Squirrel apps point to Update.exe --processStart RealApp.exe
            if (stem.Equals("Update", StringComparison.OrdinalIgnoreCase))
            {
                if (!String.IsNullOrWhiteSpace(arguments))
                {
                    int idx = arguments.IndexOf("--processStart", StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        string rest = arguments.Substring(idx + "--processStart".Length).TrimStart();
                        string realExe;
                        if (rest.StartsWith("\"", StringComparison.Ordinal))
                            realExe = rest.Substring(1, Math.Max(0, rest.IndexOf('"', 1) - 1));
                        else
                        {
                            string[] parts = rest.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length == 0) return null;
                            realExe = parts[0];
                        }
                        string realStem = Path.GetFileNameWithoutExtension(realExe);
                        if (!String.IsNullOrWhiteSpace(realStem))
                            return realStem;
                    }
                }
                return null;
            }

            if (stem.Equals("rundll32", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("msiexec", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("wscript", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("cscript", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("conhost", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("javaw", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return stem;
        }

        private static bool IsShellFailure(Exception ex)
        {
            return ex is COMException || ex is IOException ||
                ex is UnauthorizedAccessException || ex is ArgumentException || ex is InvalidCastException;
        }


} }
