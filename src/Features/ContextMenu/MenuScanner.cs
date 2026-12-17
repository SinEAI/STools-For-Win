using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Win32;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.ContextMenu;

/// <summary>一个右键菜单注册项。</summary>
public sealed class MenuItem
{
    public RegHive Hive { get; init; }

    public int View { get; init; } = 64;

    /// <summary>注册范围，例如 *、Directory、Directory\Background、.txt、txtfile。</summary>
    public string Scope { get; init; } = string.Empty;

    /// <summary>shell 下的动词名或 ContextMenuHandlers 下的处理器名。</summary>
    public string Verb { get; init; } = string.Empty;

    public string Path { get; init; } = string.Empty;

    public bool IsHandler { get; init; }

    public string Title { get; set; } = string.Empty;

    /// <summary>静态菜单的命令行，或动态扩展的 CLSID。</summary>
    public string Command { get; set; } = string.Empty;

    public string Clsid { get; set; } = string.Empty;

    public string DllPath { get; set; } = string.Empty;

    /// <summary>程序或 DLL 版本信息里的厂商名（文件自述，未验证签名）。</summary>
    public string Company { get; set; } = string.Empty;

    /// <summary>程序或 DLL 版本信息里的文件说明。</summary>
    public string FileDescription { get; set; } = string.Empty;

    /// <summary>在资源管理器右键菜单上实际显示的文字（动态扩展需加载后才知道）。</summary>
    public List<string> MenuTexts { get; set; } = new();

    public string Software { get; set; } = string.Empty;

    public string Purpose { get; set; } = string.Empty;

    public bool OnlyWithShift { get; set; }

    public bool Hidden { get; set; }

    public bool Editable { get; set; }

    /// <summary>指向的目标 .exe 或扩展 .dll 在磁盘上已不存在（常见于卸载残留垃圾菜单）。</summary>
    public bool IsMissingTarget { get; set; }

    /// <summary>归类为 Windows 系统自带菜单项。</summary>
    public bool IsSystemItem { get; set; }

    /// <summary>只读原因；可修改时为空。</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>动态扩展已被本程序隐藏时对应的备份记录。</summary>
    public MenuRecord? Backup { get; set; }

    public string ScopeLabel => MenuScanner.ScopeLabel(Scope);

    public string SourceLabel => $"{(Hive == RegHive.LocalMachine ? "所有用户（HKLM）" : "当前用户（HKCU）")}{(View == 32 ? " · 32 位" : string.Empty)}";

    public string Location => RegTree.Location(Hive, View, Path);
}

/// <summary>
/// 枚举 HKCU 和 HKLM 的 Software\Classes（分别读 64 位和 32 位视图，而不是合并后的 HKCR），
/// 包括 shell 下的静态菜单和 shellex\ContextMenuHandlers 下的动态扩展。只读注册表，不加载任何扩展 DLL。
/// </summary>
public static class MenuScanner
{
    /// <summary>最常见的右键菜单范围。</summary>
    public static readonly string[] CommonScopes =
    {
        "*", "AllFilesystemObjects", "Directory", "Directory\\Background", "Folder", "Drive", "DesktopBackground",
    };

    public static string ScopeLabel(string scope) => scope switch
    {
        "*" => "所有文件",
        "AllFilesystemObjects" => "文件和文件夹",
        "Directory" => "文件夹",
        "Directory\\Background" => "文件夹空白处",
        "Folder" => "文件夹（含特殊文件夹）",
        "Drive" => "磁盘驱动器",
        "DesktopBackground" => "桌面空白处",
        _ when scope.StartsWith('.') => $"{scope} 文件",
        _ => scope,
    };

    public static List<MenuItem> Scan(bool allClasses, IReadOnlyList<MenuRecord> records)
    {
        var items = new List<MenuItem>();
        const int view = 64;
        foreach (var hive in new[] { RegHive.CurrentUser, RegHive.LocalMachine })
        {
            // Software\Classes\*\shell 与 shellex\ContextMenuHandlers 在 32/64 位视图间共享，仅扫 64 位视图避免所有静态项重复列出
            var scopes = allClasses ? SubKeys(hive, view, @"Software\Classes").ToList() : CommonScopes.ToList();
            if (allClasses)
            {
                scopes.Add("Directory\\Background");
            }

            foreach (var scope in scopes.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var basePath = $@"Software\Classes\{scope}";
                foreach (var verb in SubKeys(hive, view, basePath + @"\shell"))
                {
                    items.Add(Read(hive, view, scope, verb, basePath + @"\shell\" + verb, false, records));
                }

                foreach (var name in SubKeys(hive, view, basePath + @"\shellex\ContextMenuHandlers"))
                {
                    items.Add(Read(hive, view, scope, name, basePath + @"\shellex\ContextMenuHandlers\" + name, true, records));
                }
            }
        }

        return items;
    }

    public static MenuItem Read(RegHive hive, int view, string scope, string verb, string path, bool isHandler, IReadOnlyList<MenuRecord> records)
    {
        var item = new MenuItem { Hive = hive, View = view, Scope = scope, Verb = verb, Path = path, IsHandler = isHandler };
        try
        {
            var tree = RegTree.Snapshot(hive, view, path);
            if (isHandler)
            {
                item.Clsid = tree.Text(string.Empty, string.Empty);
                if (string.IsNullOrEmpty(item.Clsid) && MenuRules.IsGuid(verb))
                {
                    item.Clsid = verb;
                }

                // 被本程序隐藏过的扩展：从备份找回原 CLSID
                item.Backup = records.FirstOrDefault(r => r.Kind == MenuRecordKind.HandlerDisable && r.Hive == hive && r.View == view
                                                           && string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase)
                                                           && BackupStore.Recovery(r, tree) == RecoveryState.UndoSafe);
                if (item.Backup != null)
                {
                    item.Hidden = true;
                    item.Clsid = item.Backup.Before.Text(string.Empty, string.Empty);
                }

                ResolveClsid(item);
                item.Title = string.IsNullOrEmpty(item.Title) ? verb : item.Title;
                item.Command = string.IsNullOrEmpty(item.Clsid) ? "（没有 CLSID）" : "CLSID " + item.Clsid;
                item.MenuTexts = MenuProbe.Cached(item) ?? new List<string>();
                item.IsMissingTarget = !string.IsNullOrEmpty(item.DllPath) && StartupInspector.IsFileDefinitelyMissing(item.DllPath);
                item.IsSystemItem = DetectSystemItem(item.Software, item.Verb, item.DllPath, item.Company);
            }
            else
            {
                var title = tree.Text(string.Empty, "MUIVerb");
                if (string.IsNullOrEmpty(title))
                {
                    title = tree.Text(string.Empty, string.Empty);
                }

                item.Title = string.IsNullOrEmpty(title) ? verb : ResolveIndirect(title).Replace("&", string.Empty);
                item.Command = tree.Text("command", string.Empty);
                item.Hidden = tree.HasValue(string.Empty, MenuRules.HideMarker);
                item.OnlyWithShift = tree.HasValue(string.Empty, "Extended");
                item.MenuTexts = new List<string> { item.Title };
                var exe = ExecutableOf(item.Command);
                if (string.IsNullOrEmpty(exe))
                {
                    var icon = tree.Text(string.Empty, "Icon");
                    if (!string.IsNullOrEmpty(icon))
                    {
                        var comma = icon.LastIndexOf(',');
                        var iconPath = Environment.ExpandEnvironmentVariables((comma > 0 ? icon[..comma] : icon).Trim().Trim('"'));
                        if (iconPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || iconPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                            exe = iconPath;
                    }
                }
                if (string.IsNullOrEmpty(item.Command) && tree.HasValue(string.Empty, "SubCommands"))
                    item.Command = "级联子菜单";
                else if (string.IsNullOrEmpty(item.Command) && tree.HasValue(string.Empty, "ExplorerCommandHandler"))
                    item.Command = "现代命令扩展 " + tree.Text(string.Empty, "ExplorerCommandHandler");

                var info = VersionInfo(exe);
                item.Company = info.Company;
                item.FileDescription = info.Description;
                (item.Software, item.Purpose, _) = SoftwareNotes.Describe(verb + " " + item.Title, string.Empty, exe, info.Company, info.Description);
                item.IsMissingTarget = !string.IsNullOrEmpty(exe) &&
                                       (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || exe.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) &&
                                       StartupInspector.IsFileDefinitelyMissing(exe);
                item.IsSystemItem = DetectSystemItem(item.Software, item.Verb, exe, item.Company);
            }

            item.Reason = MenuRules.Eligibility(item, tree);
            item.Editable = item.Reason.Length == 0;
        }
        catch (Exception ex)
        {
            item.Title = string.IsNullOrEmpty(item.Title) ? verb : item.Title;
            item.Reason = "读取失败：" + ex.Message;
        }

        return item;
    }

    /// <summary>
    /// 解析 “@shell32.dll,-8506” 一类的资源字符串。SHLoadIndirectString 只以资源方式映射 DLL，不会执行其中代码。
    /// </summary>
    private static string ResolveIndirect(string text)
    {
        if (!text.StartsWith('@'))
        {
            return text;
        }

        var sb = new StringBuilder(512);
        return RegistryNative.SHLoadIndirectString(text, sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString() : text;
    }

    /// <summary>从 HKCR\CLSID 读取扩展的名称和 InprocServer32 路径（只读，不加载 DLL）。</summary>
    private static void ResolveClsid(MenuItem item)
    {
        if (!MenuRules.IsGuid(item.Clsid))
        {
            return;
        }

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, view);
            using var key = root.OpenSubKey($@"CLSID\{item.Clsid}");
            if (key == null)
            {
                continue;
            }

            var name = key.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(name) && string.IsNullOrEmpty(item.Title))
            {
                item.Title = ResolveIndirect(name);
            }

            using var server = key.OpenSubKey("InprocServer32");
            if (server?.GetValue(null) is string dll && !string.IsNullOrWhiteSpace(dll))
            {
                item.DllPath = Environment.ExpandEnvironmentVariables(dll.Trim('"'));
                break;
            }
        }

        var info = VersionInfo(item.DllPath);
        item.Company = info.Company;
        item.FileDescription = info.Description;
        (item.Software, item.Purpose, _) = SoftwareNotes.Describe(item.Verb + " " + item.Title, item.Clsid, item.DllPath, info.Company, info.Description);
    }

    /// <summary>读取文件自带的版本资源（厂商、描述）。只是文件的自述，不等于签名验证。</summary>
    private static (string Company, string Description) VersionInfo(string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                var v = FileVersionInfo.GetVersionInfo(path);
                return (v.CompanyName ?? string.Empty, v.FileDescription ?? string.Empty);
            }
        }
        catch (Exception)
        {
        }

        return (string.Empty, string.Empty);
    }

    private static readonly HashSet<string> BuiltInSystemBinaries = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "explorer.exe", "rundll32.exe", "msiexec.exe",
        "notepad.exe", "mspaint.exe", "regedit.exe", "mmc.exe", "control.exe"
    };

    private static bool DetectSystemItem(string software, string verb, string binaryPath, string company)
    {
        if (MenuRules.IsProtectedVerb(verb)) return true;
        if (software.StartsWith("Windows 自带", StringComparison.Ordinal) ||
            software.Equals("Windows PowerShell", StringComparison.OrdinalIgnoreCase) ||
            software.Equals("命令提示符", StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrEmpty(binaryPath))
        {
            string fileName = System.IO.Path.GetFileName(binaryPath);
            if (BuiltInSystemBinaries.Contains(fileName))
                return true;
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (binaryPath.StartsWith(winDir, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(company) || company.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    /// <summary>从命令行里取出可执行文件路径（支持带引号和不带引号）。</summary>
    internal static string ExecutableOf(string command)
    {
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            return end > 1 ? command[1..end] : string.Empty;
        }

        var exe = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return exe > 0 ? command[..(exe + 4)] : command.Split(' ')[0];
    }

    private static IEnumerable<string> SubKeys(RegHive hive, int view, string path)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive == RegHive.LocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
                view == 32 ? RegistryView.Registry32 : RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            return key?.GetSubKeyNames() ?? Array.Empty<string>();
        }
        catch (Exception ex)
        {
            Logger.For("ContextMenu").Warn($"读取 {RegTree.Location(hive, view, path)} 失败：{ex.Message}");
            return Array.Empty<string>();
        }
    }
}
