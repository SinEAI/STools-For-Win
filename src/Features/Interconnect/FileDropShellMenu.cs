using System.Text;
using Microsoft.Win32;
using STools.Contracts;

namespace STools.Features.Interconnect;

/// <summary>
/// 方案 A：免管理员、零 explorer.exe COM 注入的 HKCU 动态级联右键菜单管理器。
/// 在「AllFilesystemObjects\shell\STools.FileDrop」（同时覆盖文件、文件夹与文件+文件夹混选）下
/// 实时同步「STools 文件投送 → 二级设备列表」，并自动清理旧版 *\shell / Directory\shell 键；停用或卸载时彻底清理零残留。
/// </summary>
public sealed class FileDropShellMenu
{
    public const string DefaultClassesSubKey = @"Software\Classes";
    public const string VerbKeyName = "STools.FileDrop";
    private const int MaxDeviceSubCommands = 15; // Explorer static cascading menu supports up to 16 total items
    private const int CommandFlagSeparatorBefore = 0x20;

    private static readonly string[] TargetRoots = [@"AllFilesystemObjects\shell"];
    private static readonly string[] LegacyRoots = [@"*\shell", @"Directory\shell"];

    private readonly string _executablePath;
    private readonly string? _dataDirArgument;
    private readonly string _classesSubKey;
    private readonly object _gate = new();
    private string? _lastSignature;

    public FileDropShellMenu(
        string executablePath,
        string? dataDirArgument = null,
        string classesSubKey = DefaultClassesSubKey)
    {
        _executablePath = executablePath;
        _dataDirArgument = string.IsNullOrWhiteSpace(dataDirArgument) ? null : Path.GetFullPath(dataDirArgument);
        _classesSubKey = string.IsNullOrWhiteSpace(classesSubKey) ? DefaultClassesSubKey : classesSubKey;
    }

    public void Sync(bool enabled, IReadOnlyList<PeerSnapshotDto> peers)
    {
        lock (_gate)
        {
            if (!enabled || string.IsNullOrWhiteSpace(_executablePath))
            {
                RemoveLocked();
                return;
            }

            var items = BuildEntries(peers);
            var sig = ComputeSignature(items);
            if (sig == _lastSignature) return;

            try
            {
                // Clean up legacy separate file/directory roots so upgrading never leaves duplicate menus
                foreach (var legacy in LegacyRoots)
                {
                    try { Registry.CurrentUser.DeleteSubKeyTree($@"{_classesSubKey}\{legacy}\{VerbKeyName}", throwOnMissingSubKey: false); }
                    catch { }
                }
                foreach (var target in TargetRoots)
                    WriteTargetMenu(target, items);
                _lastSignature = sig;
            }
            catch (Exception ex)
            {
                Logger.For("Interconnect").Warn("同步资源管理器右键投送菜单失败：" + ex.Message);
            }
        }
    }

    public void Remove()
    {
        lock (_gate) RemoveLocked();
    }

    private void RemoveLocked()
    {
        _lastSignature = null;
        foreach (var target in TargetRoots.Concat(LegacyRoots))
        {
            try
            {
                string verbPath = $@"{_classesSubKey}\{target}\{VerbKeyName}";
                using var key = Registry.CurrentUser.OpenSubKey(verbPath);
                if (key == null) continue;
                bool owned = key.GetValue("SToolsOwner") is string owner
                    ? string.Equals(owner, BuildCommand("").TrimEnd(), StringComparison.OrdinalIgnoreCase)
                    : string.Equals(key.GetValue("Icon") as string, $"\"{_executablePath}\",0", StringComparison.OrdinalIgnoreCase);
                if (owned)
                    Registry.CurrentUser.DeleteSubKeyTree(verbPath, throwOnMissingSubKey: false);
            }
            catch (Exception ex)
            {
                Logger.For("Interconnect").Warn("清理资源管理器右键投送菜单失败：" + ex.Message);
            }
        }
    }

    private List<MenuVerbEntry> BuildEntries(IReadOnlyList<PeerSnapshotDto> peers)
    {
        var entries = new List<MenuVerbEntry>();

        // 1. Online trusted peers with bilateral file drop readiness
        var onlineTrusted = peers
            .Where(p => p.Trusted && p.Online && !p.RemoteRevokedTrust && p.Policy?.AllowFileDrop == true && p.CanReceiveOurFileDrop && IsSafePeerId(p.DeviceId))
            .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase);

        // 2. Online untrusted nearby peers that explicitly turned on 10-min temporary public mode!
        var onlineNearby = peers
            .Where(p => !p.Trusted && p.Online && p.PublicFileDrop && IsSafePeerId(p.DeviceId))
            .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase);

        int idx = 0;
        foreach (var peer in onlineTrusted)
        {
            if (idx >= MaxDeviceSubCommands) break;
            entries.Add(new MenuVerbEntry(
                KeyName: $"{idx:D2}_{peer.DeviceId}",
                Label: EscapeMenuText(string.IsNullOrWhiteSpace(peer.DisplayName) ? "未知设备" : peer.DisplayName),
                Command: BuildCommand($"--filedrop-send \"{peer.DeviceId}\" \"%1\""),
                SeparatorBefore: false));
            idx++;
        }

        foreach (var peer in onlineNearby)
        {
            if (idx >= MaxDeviceSubCommands) break;
            string name = string.IsNullOrWhiteSpace(peer.DisplayName) ? "附近设备" : peer.DisplayName;
            entries.Add(new MenuVerbEntry(
                KeyName: $"{idx:D2}_{peer.DeviceId}",
                Label: $"{EscapeMenuText(name)}（附近临时）",
                Command: BuildCommand($"--filedrop-send \"{peer.DeviceId}\" \"%1\""),
                SeparatorBefore: false));
            idx++;
        }

        if (idx == 0)
        {
            entries.Add(new MenuVerbEntry(
                KeyName: "99_none",
                Label: "暂无在线设备",
                Command: BuildCommand("--filedrop-send-pick \"%1\""),
                SeparatorBefore: false));
        }

        return entries;
    }

    private void WriteTargetMenu(string target, List<MenuVerbEntry> items)
    {
        string verbPath = $@"{_classesSubKey}\{target}\{VerbKeyName}";
        using var parent = Registry.CurrentUser.CreateSubKey(verbPath, writable: true)
            ?? throw new IOException($"无法创建注册表项 {verbPath}");

        parent.SetValue("MUIVerb", "STools 文件投送", RegistryValueKind.String);
        parent.SetValue("Icon", $"\"{_executablePath}\",0", RegistryValueKind.String);
        parent.SetValue("SToolsOwner", BuildCommand("").TrimEnd(), RegistryValueKind.String);
        parent.SetValue("SubCommands", "", RegistryValueKind.String);
        parent.SetValue("MultiSelectModel", "Document", RegistryValueKind.String);

        using var shell = parent.CreateSubKey("shell", writable: true)
            ?? throw new IOException($"无法创建注册表项 {verbPath}\\shell");

        var desiredNames = new HashSet<string>(items.Select(i => i.KeyName), StringComparer.OrdinalIgnoreCase);
        foreach (var existing in shell.GetSubKeyNames())
        {
            if (!desiredNames.Contains(existing))
                shell.DeleteSubKeyTree(existing, throwOnMissingSubKey: false);
        }

        foreach (var item in items)
        {
            using var sub = shell.CreateSubKey(item.KeyName, writable: true)!;
            sub.SetValue("MUIVerb", item.Label, RegistryValueKind.String);
            sub.SetValue("MultiSelectModel", "Document", RegistryValueKind.String);
            if (item.SeparatorBefore)
                sub.SetValue("CommandFlags", CommandFlagSeparatorBefore, RegistryValueKind.DWord);
            else
                sub.DeleteValue("CommandFlags", throwOnMissingValue: false);

            using var cmd = sub.CreateSubKey("command", writable: true)!;
            cmd.SetValue("", item.Command, RegistryValueKind.String);
        }
    }

    private string BuildCommand(string args)
    {
        string dataArg = _dataDirArgument != null ? $" --data-dir \"{_dataDirArgument}\"" : "";
        return $"\"{_executablePath}\"{dataArg} {args}";
    }

    private string ComputeSignature(List<MenuVerbEntry> items)
    {
        var sb = new StringBuilder();
        sb.Append(_executablePath).Append('|').Append(_dataDirArgument ?? "").Append('\n');
        foreach (var item in items)
            sb.Append(item.KeyName).Append('|').Append(item.Label).Append('|').Append(item.Command).Append('|').Append(item.SeparatorBefore).Append('\n');
        return sb.ToString();
    }

    private static string EscapeMenuText(string text) => text.Replace("&", "&&").Trim();

    private static bool IsSafePeerId(string? id) =>
        !string.IsNullOrEmpty(id) &&
        id.Length <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private sealed record MenuVerbEntry(string KeyName, string Label, string Command, bool SeparatorBefore);
}
