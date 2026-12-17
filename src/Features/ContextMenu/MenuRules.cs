using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace STools.Features.ContextMenu;

/// <summary>
/// 安全规则，逐条移植自作者的 RightClickManager（src/model.hpp）：
/// 只允许改动 Software\Classes 下单个菜单项的固定结构，系统标准动词只读，复杂处理器只读，
/// 每条修改记录都要能被校验为“预期内的最小变化”，备份文件不能被当成任意注册表还原文件使用。
/// </summary>
public static class MenuRules
{
    public const string HideMarker = "LegacyDisable";

    private static readonly Regex GuidPattern = new(@"^\{[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\}$");

    private static readonly HashSet<string> ProtectedVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "open", "openas", "runas", "runasuser", "explore", "find", "properties", "print", "printto", "delete", "rename",
        "cut", "copy", "paste", "pastelink", "pintohome", "pintostartscreen",
    };

    private static readonly HashSet<string> ComplexValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "DelegateExecute", "ExplorerCommandHandler", "CommandStateHandler", "SubCommands", "ExtendedSubCommandsKey",
        "ProgrammaticAccessOnly", "LuaShield", "NeverDefault", "RunAsUser",
    };

    /// <summary>可以用“添加程序”创建菜单项的范围。</summary>
    public static readonly IReadOnlyList<(string Scope, string Label, string Argument)> CreateScopes = new[]
    {
        ("*", "所有文件", "\"%1\""),
        ("Directory", "文件夹", "\"%1\""),
        ("Directory\\Background", "文件夹空白处", "\"%V\""),
        ("Drive", "磁盘驱动器", "\"%1\""),
    };

    public static bool IsGuid(string s) => GuidPattern.IsMatch(s);

    public static bool IsProtectedVerb(string verb) => ProtectedVerbs.Contains(verb);

    private static string[]? Parts(string path)
    {
        if (path.Length > 1024 || path.Contains('\0') || path.Contains('/'))
        {
            return null;
        }

        var parts = path.Split('\\');
        return parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.Length > 255) ? null : parts;
    }

    private static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Software\Classes\&lt;范围&gt;\shell\&lt;动词&gt;，范围可以是 Directory\Background。</summary>
    public static bool IsSafeStaticPath(string path)
    {
        var v = Parts(path);
        if (v == null || (v.Length != 5 && v.Length != 6) || !Is(v[0], "Software") || !Is(v[1], "Classes"))
        {
            return false;
        }

        if (v.Length == 6 && (!Is(v[2], "Directory") || !Is(v[3], "Background")))
        {
            return false;
        }

        return Is(v[^2], "shell");
    }

    /// <summary>Software\Classes\&lt;范围&gt;\shellex\ContextMenuHandlers\&lt;名称&gt;：只是一个注册叶键，绝不碰全局 COM 或系统配置。</summary>
    public static bool IsSafeHandlerPath(string path)
    {
        var v = Parts(path);
        if (v == null || (v.Length != 6 && v.Length != 7) || !Is(v[0], "Software") || !Is(v[1], "Classes"))
        {
            return false;
        }

        if (v.Length == 7 && (!Is(v[2], "Directory") || !Is(v[3], "Background")))
        {
            return false;
        }

        if (v[2].ToLowerInvariant() is "clsid" or "interface" or "appid" or "typelib" or "wow6432node")
        {
            return false;
        }

        return Is(v[^3], "shellex") && Is(v[^2], "ContextMenuHandlers");
    }

    /// <summary>注册表里的 REG_SZ/REG_EXPAND_SZ 文本是否规整（以单个 NUL 结尾、中间无 NUL）。</summary>
    public static bool IsRegistryText(RegValue v)
    {
        if ((v.Type != 1 && v.Type != 2) || v.Data.Length < 2 || v.Data.Length > 65536 || v.Data.Length % 2 != 0
            || v.Data[^1] != 0 || v.Data[^2] != 0)
        {
            return false;
        }

        for (var i = 0; i + 2 < v.Data.Length; i += 2)
        {
            if (v.Data[i] == 0 && v.Data[i + 1] == 0)
            {
                return false;
            }
        }

        return true;
    }

    private static readonly HashSet<string> ToggleBlockedValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "ProgrammaticAccessOnly"
    };

    /// <summary>新建静态菜单项时只允许“根键 + command 子键”这一种干净结构。</summary>
    public static void ValidateStaticTree(RegTree t)
    {
        if (!t.Exists)
        {
            if (t.Keys.Count != 0)
            {
                throw new InvalidOperationException("不存在的注册项不应有内容");
            }

            return;
        }

        if (t.Keys.Count != 2 || !t.Keys.ContainsKey(string.Empty) || !t.TryGetSubKey("command", out var cmd))
        {
            throw new InvalidOperationException("复杂或嵌套的菜单结构");
        }

        long total = 0;
        foreach (var vs in t.Keys.Values)
        {
            if (vs.Count > 1024 || vs.Keys.GroupBy(n => n.ToLowerInvariant()).Any(g => g.Count() > 1))
            {
                throw new InvalidOperationException("值过多或重名");
            }

            foreach (var (n, v) in vs)
            {
                if (n.Length > 16383 || n.Contains('\0') || v.Type == RegistryNative.REG_LINK || v.Data.Length > 1024 * 1024)
                {
                    throw new InvalidOperationException("不支持的值");
                }

                if (Is(n, HideMarker) && n != HideMarker)
                {
                    throw new InvalidOperationException("非标准大小写的隐藏标记");
                }

                if (ComplexValues.Contains(n))
                {
                    throw new InvalidOperationException("复杂处理器或特殊系统菜单");
                }

                total += n.Length + v.Data.Length;
            }
        }

        if (total > 1024 * 1024)
        {
            throw new InvalidOperationException("子树过大");
        }

        if (!cmd.TryGetValue(string.Empty, out var c) || !IsRegistryText(c) || c.Data.Length < 4)
        {
            throw new InvalidOperationException("缺少可识别的命令");
        }
    }

    /// <summary>
    /// 隐藏/恢复静态菜单只增删父键上的 LegacyDisable 单值，绝不改动子键；
    /// 因此现代软件常用的 SubCommands、ExplorerCommandHandler、DelegateExecute 等级联/现代菜单均可安全可逆地隐藏与恢复。
    /// </summary>
    public static void ValidateStaticToggleTree(RegTree t)
    {
        if (!t.Exists || !t.Keys.ContainsKey(string.Empty))
        {
            throw new InvalidOperationException("注册项不存在");
        }

        long total = 0;
        foreach (var (subKey, vs) in t.Keys)
        {
            if (vs.Count > 1024 || vs.Keys.GroupBy(n => n.ToLowerInvariant()).Any(g => g.Count() > 1))
            {
                throw new InvalidOperationException("值过多或重名");
            }

            foreach (var (n, v) in vs)
            {
                if (n.Length > 16383 || n.Contains('\0') || v.Type == RegistryNative.REG_LINK || v.Data.Length > 1024 * 1024)
                {
                    throw new InvalidOperationException("不支持的值");
                }

                if (subKey.Length == 0 && Is(n, HideMarker) && n != HideMarker)
                {
                    throw new InvalidOperationException("非标准大小写的隐藏标记");
                }

                if (subKey.Length == 0 && ToggleBlockedValues.Contains(n))
                {
                    throw new InvalidOperationException("仅程序内部调用的隐藏菜单");
                }

                total += n.Length + v.Data.Length;
            }
        }

        if (total > 2 * 1024 * 1024)
        {
            throw new InvalidOperationException("子树过大");
        }
    }

    /// <summary>动态处理器只支持“单个叶键、默认值是有效 CLSID、名称不是 GUID”。</summary>
    public static void ValidateHandlerTree(RegTree t, string path)
    {
        if (!t.Exists || t.Keys.Count != 1 || !t.Keys.ContainsKey(string.Empty))
        {
            throw new InvalidOperationException("只支持单个处理器注册叶键");
        }

        var vs = t.Keys[string.Empty];
        if (vs.Count > 128)
        {
            throw new InvalidOperationException("值过多");
        }

        long total = 0;
        foreach (var (n, v) in vs)
        {
            if (n.Length > 16383 || n.Contains('\0') || v.Type == RegistryNative.REG_LINK)
            {
                throw new InvalidOperationException("不支持的值");
            }

            total += n.Length + v.Data.Length;
        }

        if (total > 65536)
        {
            throw new InvalidOperationException("注册项过大");
        }

        if (IsGuid(path.Split('\\')[^1]))
        {
            throw new InvalidOperationException("以 GUID 命名的处理器可能按键名加载，保持只读");
        }

        if (!vs.TryGetValue(string.Empty, out var def) || !IsGuid(def.AsText()))
        {
            throw new InvalidOperationException("默认值不是有效的 CLSID");
        }
    }

    /// <summary>判断一个菜单项能否修改；返回空字符串表示可以，否则为只读原因。</summary>
    public static string Eligibility(MenuItem item, RegTree t)
    {
        if (item.IsHandler)
        {
            if (!IsSafeHandlerPath(item.Path))
            {
                return "不支持此扩展路径";
            }

            if (item.Backup != null && t.SameAs(item.Backup.After))
            {
                return string.Empty;
            }

            try
            {
                ValidateHandlerTree(t, item.Path);
                return string.Empty;
            }
            catch (Exception ex)
            {
                return "动态扩展只读：" + ex.Message;
            }
        }

        if (IsProtectedVerb(item.Verb))
        {
            return "Windows 标准菜单，只读";
        }

        if (!t.Exists || !t.Keys.ContainsKey(string.Empty))
        {
            return "注册项不存在";
        }

        try
        {
            ValidateStaticToggleTree(t);
        }
        catch (Exception ex)
        {
            return "只读：" + ex.Message;
        }

        return string.Empty;
    }

    /// <summary>
    /// 校验一条修改记录只包含支持的最小变化。写入、撤销以及读取备份文件时都会调用，
    /// 防止损坏或被篡改的备份把任意内容写进注册表。
    /// </summary>
    public static void Validate(MenuRecord r)
    {
        if (r.View is not (32 or 64) || r.Label.Length > 4096 || r.Label.Contains('\0'))
        {
            throw new InvalidOperationException("记录格式无效");
        }

        var p = r.Path.Split('\\');
        switch (r.Kind)
        {
            case MenuRecordKind.HandlerDisable:
            {
                if (!IsSafeHandlerPath(r.Path))
                {
                    throw new InvalidOperationException("记录路径无效");
                }

                ValidateHandlerTree(r.Before, r.Path);
                var expected = r.Before.Clone();
                expected.Keys[string.Empty].Remove(string.Empty);
                if (!r.After.SameAs(expected))
                {
                    throw new InvalidOperationException("隐藏扩展只能移除默认 CLSID，并保留注册键");
                }

                return;
            }

            case MenuRecordKind.ToggleMarker:
            {
                if (!IsSafeStaticPath(r.Path) || IsProtectedVerb(p[^1]))
                {
                    throw new InvalidOperationException("记录路径无效或为系统标准菜单");
                }

                ValidateStaticToggleTree(r.Before);
                ValidateStaticToggleTree(r.After);
                if (!r.Before.Exists || !r.After.Exists)
                {
                    throw new InvalidOperationException("记录不完整");
                }

                var a = r.Before.Clone();
                var b = r.After.Clone();
                a.Keys[string.Empty].Remove(HideMarker);
                b.Keys[string.Empty].Remove(HideMarker);
                if (!a.SameAs(b) || r.Before.SameAs(r.After))
                {
                    throw new InvalidOperationException("记录包含隐藏标记以外的变化");
                }

                var before = r.Before.Keys[string.Empty];
                var after = r.After.Keys[string.Empty];
                if (after.TryGetValue(HideMarker, out var marker))
                {
                    if (before.ContainsKey(HideMarker) || marker.Type != RegistryNative.REG_SZ || !marker.Data.SequenceEqual(new byte[] { 0, 0 }))
                    {
                        throw new InvalidOperationException("隐藏标记格式无效");
                    }
                }
                else if (!before.ContainsKey(HideMarker))
                {
                    throw new InvalidOperationException("缺少原有隐藏标记");
                }

                return;
            }

            case MenuRecordKind.Create:
            {
                if (!IsSafeStaticPath(r.Path) || r.Hive != RegHive.CurrentUser || r.View != 64 || r.Before.Exists)
                {
                    throw new InvalidOperationException("只能在当前用户下新建菜单项");
                }

                var scope = string.Join("\\", p.Skip(2).Take(p.Length - 4));
                if (!CreateScopes.Any(s => Is(s.Scope, scope)) || !p[^1].StartsWith("RCM_", StringComparison.Ordinal) || p[^1].Length > 64)
                {
                    throw new InvalidOperationException("不支持的新建范围或名称");
                }

                ValidateStaticTree(r.After);
                if (r.After.Keys[string.Empty].Count != 1 || !r.After.Keys[string.Empty].TryGetValue(string.Empty, out var label)
                    || !IsRegistryText(label) || r.After.Keys["command"].Count != 1)
                {
                    throw new InvalidOperationException("新建菜单项结构无效");
                }

                var cmd = r.After.Keys["command"][string.Empty];
                if (cmd.Type != RegistryNative.REG_SZ || !cmd.AsText().StartsWith('"'))
                {
                    throw new InvalidOperationException("程序路径必须加引号");
                }

                return;
            }

            default:
                throw new InvalidOperationException("未知的记录类型");
        }
    }

    /// <summary>加上或去掉隐藏标记后的预期子树。</summary>
    public static RegTree WithMarker(RegTree t, bool hide)
    {
        if (!t.Exists)
        {
            throw new InvalidOperationException("注册项不存在");
        }

        var r = t.Clone();
        if (hide)
        {
            r.Keys[string.Empty][HideMarker] = new RegValue(RegistryNative.REG_SZ, new byte[] { 0, 0 });
        }
        else
        {
            r.Keys[string.Empty].Remove(HideMarker);
        }

        return r;
    }
}
