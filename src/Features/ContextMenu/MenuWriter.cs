using System;
using static STools.Features.ContextMenu.RegistryNative;

namespace STools.Features.ContextMenu;

/// <summary>
/// 写注册表的流程（沿用 RightClickManager 的思路）：
/// 校验记录 → 拒绝注册表符号链接 → 确认当前状态等于修改前 → 先把备份写盘 → 写入最小改动 → 复读并逐字节比对预期。
/// 比对不一致或写入出错时，立即按备份把这一项恢复成修改前的样子（补偿回滚）。
/// </summary>
/// <remarks>
/// RightClickManager 原版要求必须使用 KTM 注册表事务，事务不可用就拒绝修改。
/// 在真实 Windows 10 上实测：用户的 Classes 配置单元（UsrClass.dat，即 HKCU\Software\Classes）打开事务返回 1346
/// （ERROR_BAD_IMPERSONATION_LEVEL），HKLM\Software\Classes 返回 6801（不支持事务），右键菜单所在的位置都用不了事务，
/// 照搬原规则会导致什么都改不了。因此这里改为“备份 + 校验 + 失败自动恢复”。每次改动只涉及一个值
/// （新建菜单项是两个键），单个值的写入本身是原子的。
/// </remarks>
public sealed class MenuWriter
{
    private readonly BackupStore _store;

    public MenuWriter(BackupStore store) => _store = store;

    public void Apply(MenuRecord r)
    {
        MenuRules.Validate(r);
        RejectLinks(r.Hive, r.View, r.Path);
        if (!RegTree.Snapshot(r.Hive, r.View, r.Path).SameAs(r.Before))
        {
            throw new InvalidOperationException("注册表在此期间被修改过，请刷新后重试");
        }

        // 先校验写权限再写备份文件，避免非管理员修改 HKLM 时先落盘孤儿备份、随后提权重试时因 CreateNew 冲突返回错误码 32
        EnsureWriteAccess(r);
        _store.Save(r);
        Transition(r, r.Before, r.After, "修改");
    }

    private static void EnsureWriteAccess(MenuRecord r)
    {
        if (r.Kind is MenuRecordKind.ToggleMarker or MenuRecordKind.HandlerDisable)
        {
            Check(RegOpenKeyExW(Hive(r.Hive), r.Path, 0, KEY_SET_VALUE | KEY_QUERY_VALUE | View(r.View), out var key), "RegOpenKeyEx", r.Location);
            RegCloseKey(key);
        }
    }

    public void Undo(MenuRecord r)
    {
        MenuRules.Validate(r);
        RejectLinks(r.Hive, r.View, r.Path);
        if (BackupStore.Recovery(r, RegTree.Snapshot(r.Hive, r.View, r.Path)) != RecoveryState.UndoSafe)
        {
            throw new InvalidOperationException("当前状态与修改后的记录不一致（已恢复过，或被其他程序改过），为避免覆盖别人的修改，不执行撤销");
        }

        Transition(r, r.After, r.Before, "撤销");
    }

    /// <summary>把注册项从 from 状态改成 to 状态；失败时尽力改回 from。</summary>
    private static void Transition(MenuRecord r, RegTree from, RegTree to, string action)
    {
        try
        {
            Write(r, to);
            if (!RegTree.Snapshot(r.Hive, r.View, r.Path).SameAs(to))
            {
                throw new InvalidOperationException($"{action}后的校验未通过");
            }
        }
        catch (Exception ex)
        {
            string restore;
            try
            {
                Write(r, from);
                restore = RegTree.Snapshot(r.Hive, r.View, r.Path).SameAs(from)
                    ? "已自动恢复为原来的状态。"
                    : "自动恢复后状态仍不一致，请在修改记录中检查这一项。";
            }
            catch (Exception)
            {
                restore = "自动恢复失败，请在修改记录中检查这一项。";
            }

            throw ex is RegistryOperationException roe
                ? new RegistryOperationException(roe, restore)
                : new InvalidOperationException($"{ex.Message}。{restore}", ex);
        }

        SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>把注册项写成目标快照对应的样子（只处理三种受支持的改动）。</summary>
    private static void Write(MenuRecord r, RegTree target)
    {
        switch (r.Kind)
        {
            case MenuRecordKind.ToggleMarker:
                WithKey(r, key => SetMarker(key, target, r.Location));
                break;

            case MenuRecordKind.HandlerDisable:
                WithKey(r, key =>
                {
                    if (target.Keys[string.Empty].TryGetValue(string.Empty, out var clsid))
                    {
                        Check(RegSetValueExW(key, null, 0, clsid.Type, clsid.Data, clsid.Data.Length), "RegSetValueEx（恢复默认 CLSID）", r.Location);
                    }
                    else
                    {
                        var e = RegDeleteValueW(key, null);
                        if (e != ERROR_FILE_NOT_FOUND)
                        {
                            Check(e, "RegDeleteValue（仅移除本范围的默认 CLSID）", r.Location);
                        }
                    }
                });
                break;

            case MenuRecordKind.Create when target.Exists:
                foreach (var (relative, values) in target.Keys)
                {
                    var path = relative.Length == 0 ? r.Path : r.Path + "\\" + relative;
                    Check(RegCreateKeyExW(Hive(r.Hive), path, 0, null, 0, KEY_SET_VALUE | KEY_QUERY_VALUE | View(r.View), IntPtr.Zero, out var key, out _),
                        "RegCreateKeyEx", r.Location);
                    try
                    {
                        foreach (var (name, v) in values)
                        {
                            Check(RegSetValueExW(key, name.Length == 0 ? null : name, 0, v.Type, v.Data, v.Data.Length), "RegSetValueEx", r.Location);
                        }
                    }
                    finally
                    {
                        RegCloseKey(key);
                    }
                }

                break;

            case MenuRecordKind.Create:
                // 只删除本程序创建的两个键（RCM_ 开头的菜单键和它的 command 子键）
                foreach (var path in new[] { r.Path + @"\command", r.Path })
                {
                    var e = RegDeleteKeyExW(Hive(r.Hive), path, View(r.View), 0);
                    if (e is not (ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND))
                    {
                        Check(e, "RegDeleteKeyEx", r.Location);
                    }
                }

                break;
        }
    }

    private static void WithKey(MenuRecord r, Action<IntPtr> action)
    {
        Check(RegOpenKeyExW(Hive(r.Hive), r.Path, 0, KEY_SET_VALUE | KEY_QUERY_VALUE | View(r.View), out var key), "RegOpenKeyEx", r.Location);
        try
        {
            action(key);
        }
        finally
        {
            RegCloseKey(key);
        }
    }

    private static void SetMarker(IntPtr key, RegTree target, string where)
    {
        if (target.Keys[string.Empty].TryGetValue(MenuRules.HideMarker, out var marker))
        {
            Check(RegSetValueExW(key, MenuRules.HideMarker, 0, marker.Type, marker.Data, marker.Data.Length), "RegSetValueEx（LegacyDisable）", where);
        }
        else
        {
            var e = RegDeleteValueW(key, MenuRules.HideMarker);
            if (e != ERROR_FILE_NOT_FOUND)
            {
                Check(e, "RegDeleteValue（LegacyDisable）", where);
            }
        }
    }

    /// <summary>路径上任何一级是注册表符号链接都拒绝（系统自带的 HKCU\Software\Classes 链接除外），避免被重定向到别处。</summary>
    private static void RejectLinks(RegHive hive, int view, string path)
    {
        var prefix = string.Empty;
        foreach (var part in path.Split('\\'))
        {
            prefix = prefix.Length == 0 ? part : prefix + "\\" + part;
            var e = RegOpenKeyExW(Hive(hive), prefix, REG_OPTION_OPEN_LINK, KEY_QUERY_VALUE | View(view), out var key);
            if (e is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND)
            {
                return;
            }

            Check(e, "RegOpenKeyEx（检查注册表链接）", RegTree.Location(hive, view, prefix));
            try
            {
                var size = 0;
                var q = RegQueryValueExW(key, "SymbolicLinkValue", IntPtr.Zero, out var type, null, ref size);
                if (q == ERROR_SUCCESS && type == REG_LINK && !IsUserClassesLink(hive, prefix, key, size))
                {
                    throw new InvalidOperationException("路径中包含注册表符号链接，不支持修改");
                }
            }
            finally
            {
                RegCloseKey(key);
            }
        }
    }

    /// <summary>
    /// HKCU\Software\Classes 本身就是 Windows 建立的符号链接，指向 \REGISTRY\USER\&lt;SID&gt;_Classes（用户的 UsrClass.dat）。
    /// 只放行这一个系统链接；RightClickManager 原版会把它也当成链接拒绝，导致在真实 Windows 上无法修改任何 HKCU 菜单。
    /// </summary>
    private static bool IsUserClassesLink(RegHive hive, string prefix, IntPtr key, int size)
    {
        if (hive != RegHive.CurrentUser || !string.Equals(prefix, @"Software\Classes", StringComparison.OrdinalIgnoreCase) || size <= 0 || size > 1024)
        {
            return false;
        }

        var data = new byte[size];
        if (RegQueryValueExW(key, "SymbolicLinkValue", IntPtr.Zero, out _, data, ref size) != ERROR_SUCCESS)
        {
            return false;
        }

        var target = System.Text.Encoding.Unicode.GetString(data, 0, size).TrimEnd('\0');
        var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
        return sid != null && string.Equals(target, $@"\REGISTRY\USER\{sid}_Classes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>构造“添加程序”的修改记录。</summary>
    public static MenuRecord CreateRecord(string scope, string label, string exePath, string arguments)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Length > 260)
        {
            throw new ArgumentException("请填写菜单名称（不超过 260 个字符）");
        }

        if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(exePath))
        {
            throw new ArgumentException("请选择本机上存在的 .exe 程序");
        }

        var path = $@"Software\Classes\{scope}\shell\RCM_{Guid.NewGuid():N}";
        var after = new RegTree { Exists = true };
        after.Keys[string.Empty] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String(label.Trim()) };
        after.Keys["command"] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String($"\"{exePath}\" {arguments}".TrimEnd()) };
        return new MenuRecord
        {
            Kind = MenuRecordKind.Create,
            Hive = RegHive.CurrentUser,
            View = 64,
            Path = path,
            Label = label.Trim(),
            Before = RegTree.Missing,
            After = after,
        };
    }
}
