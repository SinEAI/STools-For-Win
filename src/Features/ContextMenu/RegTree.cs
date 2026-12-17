using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static STools.Features.ContextMenu.RegistryNative;

namespace STools.Features.ContextMenu;

/// <summary>注册表值：类型 + 原始字节，备份和比较都按字节进行，不做任何转换。</summary>
public sealed record RegValue(int Type, byte[] Data)
{
    public bool Equals(RegValue? other) => other != null && Type == other.Type && Data.AsSpan().SequenceEqual(other.Data);

    public override int GetHashCode() => HashCode.Combine(Type, Data.Length);

    public static RegValue String(string s) => new(REG_SZ, Encoding.Unicode.GetBytes(s + "\0"));

    /// <summary>REG_SZ / REG_EXPAND_SZ 转文本；其他类型返回空字符串。</summary>
    public string AsText()
    {
        if ((Type != 1 && Type != 2) || Data.Length % 2 != 0)
        {
            return string.Empty;
        }

        var s = Encoding.Unicode.GetString(Data);
        var nul = s.IndexOf('\0');
        return nul >= 0 ? s[..nul] : s;
    }
}

/// <summary>
/// 一个菜单注册项子树的完整快照：子键相对路径（"" 表示根，"command" 等）→ 值名 → 值。
/// 写入前后都会做快照并逐字节比较，用来判断能否安全撤销（RightClickManager 的核心思路）。
/// </summary>
public sealed class RegTree
{
    public bool Exists { get; set; }

    private SortedDictionary<string, SortedDictionary<string, RegValue>> _keys = new(StringComparer.Ordinal);

    /// <summary>反序列化得到的字典会被重新包装成按序号比较（Ordinal），保证与实时快照的比较方式一致。</summary>
    public SortedDictionary<string, SortedDictionary<string, RegValue>> Keys
    {
        get => _keys;
        set
        {
            _keys = new SortedDictionary<string, SortedDictionary<string, RegValue>>(StringComparer.Ordinal);
            foreach (var (k, vs) in value)
            {
                _keys[k] = new SortedDictionary<string, RegValue>(vs, StringComparer.Ordinal);
            }
        }
    }

    public static RegTree Missing => new();

    public RegTree Clone()
    {
        var t = new RegTree { Exists = Exists };
        foreach (var (k, vs) in Keys)
        {
            t.Keys[k] = new SortedDictionary<string, RegValue>(vs.ToDictionary(p => p.Key, p => p.Value with { Data = (byte[])p.Value.Data.Clone() }), StringComparer.Ordinal);
        }

        return t;
    }

    public SortedDictionary<string, RegValue> Root => Keys.TryGetValue(string.Empty, out var v) ? v : new SortedDictionary<string, RegValue>(StringComparer.Ordinal);

    public bool TryGetSubKey(string key, out SortedDictionary<string, RegValue> values)
    {
        if (Keys.TryGetValue(key, out values!))
        {
            return true;
        }

        foreach (var (k, vs) in Keys)
        {
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                values = vs;
                return true;
            }
        }

        values = null!;
        return false;
    }

    public string Text(string key, string valueName)
    {
        if (!TryGetSubKey(key, out var vs))
        {
            return string.Empty;
        }

        foreach (var (n, v) in vs)
        {
            if (string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase))
            {
                return v.AsText();
            }
        }

        return string.Empty;
    }

    public bool HasValue(string key, string valueName) =>
        TryGetSubKey(key, out var vs) && vs.Keys.Any(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));

    public bool SameAs(RegTree other)
    {
        if (Exists != other.Exists || Keys.Count != other.Keys.Count)
        {
            return false;
        }

        foreach (var (k, vs) in Keys)
        {
            if (!other.Keys.TryGetValue(k, out var ovs) || vs.Count != ovs.Count)
            {
                return false;
            }

            foreach (var (n, v) in vs)
            {
                if (!ovs.TryGetValue(n, out var ov) || !v.Equals(ov))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>读取 HKCU/HKLM\path 子树的完整快照。</summary>
    public static RegTree Snapshot(RegHive hive, int view, string path)
    {
        var access = KEY_READ | View(view);
        var error = RegOpenKeyExW(Hive(hive), path, 0, access, out var key);
        if (error is ERROR_FILE_NOT_FOUND or ERROR_PATH_NOT_FOUND)
        {
            return Missing;
        }

        Check(error, "RegOpenKey", Location(hive, view, path));
        var tree = new RegTree { Exists = true };
        long bytes = 0;
        try
        {
            ReadKey(key, tree, string.Empty, 0, ref bytes, hive, view, path, access);
        }
        finally
        {
            RegCloseKey(key);
        }

        return tree;
    }

    private static void ReadKey(IntPtr key, RegTree tree, string prefix, int depth, ref long bytes, RegHive hive, int view, string path, int access)
    {
        if (depth > 12 || tree.Keys.Count >= 1024)
        {
            throw new InvalidOperationException("注册表子树过深或过大，按只读处理");
        }

        Check(RegQueryInfoKeyW(key, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var subKeys, out var maxSubKey, IntPtr.Zero,
            out var valueCount, out var maxValueName, out var maxValue, IntPtr.Zero, IntPtr.Zero), "RegQueryInfoKey", Location(hive, view, path));

        var values = new SortedDictionary<string, RegValue>(StringComparer.Ordinal);
        for (var i = 0; i < valueCount; i++)
        {
            var nameLen = maxValueName + 2;
            var name = new StringBuilder(nameLen);
            var dataLen = maxValue + 2;
            var data = new byte[dataLen];
            var e = RegEnumValueW(key, i, name, ref nameLen, IntPtr.Zero, out var type, data, ref dataLen);
            if (e == ERROR_NO_MORE_ITEMS)
            {
                break;
            }

            Check(e, "RegEnumValue", Location(hive, view, path + (prefix.Length > 0 ? "\\" + prefix : string.Empty)));
            bytes += dataLen + nameLen * 2;
            if (bytes > 4 * 1024 * 1024)
            {
                throw new InvalidOperationException("注册表子树数据过大，按只读处理");
            }

            values[name.ToString()] = new RegValue(type, data.AsSpan(0, dataLen).ToArray());
        }

        tree.Keys[prefix] = values;

        for (var i = 0; i < subKeys; i++)
        {
            var nameLen = maxSubKey + 2;
            var name = new StringBuilder(nameLen);
            var e = RegEnumKeyExW(key, i, name, ref nameLen, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (e == ERROR_NO_MORE_ITEMS)
            {
                break;
            }

            Check(e, "RegEnumKeyEx", Location(hive, view, path));
            var child = name.ToString();
            var relative = prefix.Length == 0 ? child : prefix + "\\" + child;
            var full = path + "\\" + relative;
            e = RegOpenKeyExW(Hive(hive), full, 0, access, out var sub);
            Check(e, "RegOpenKey", Location(hive, view, full));
            try
            {
                ReadKey(sub, tree, relative, depth + 1, ref bytes, hive, view, path, access);
            }
            finally
            {
                RegCloseKey(sub);
            }
        }
    }

    public static string Location(RegHive hive, int view, string path) =>
        $"{(hive == RegHive.LocalMachine ? "HKLM" : "HKCU")}\\{path}（{view} 位视图）";
}
