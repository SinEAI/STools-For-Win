using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace STools.Features.ContextMenu;

/// <summary>
/// 注册表 Win32 声明（Microsoft Learn：Registry Functions）。需要按原始字节读写、打开符号链接本身等
/// Microsoft.Win32.Registry 不提供的能力，所以读写快照都直接调用 Win32。
/// </summary>
internal static class RegistryNative
{
    public static readonly IntPtr HKEY_CURRENT_USER = unchecked((IntPtr)(int)0x80000001);
    public static readonly IntPtr HKEY_LOCAL_MACHINE = unchecked((IntPtr)(int)0x80000002);

    public const int KEY_QUERY_VALUE = 0x0001;
    public const int KEY_SET_VALUE = 0x0002;
    public const int KEY_CREATE_SUB_KEY = 0x0004;
    public const int KEY_ENUMERATE_SUB_KEYS = 0x0008;
    public const int KEY_READ = 0x20019;
    public const int KEY_WOW64_64KEY = 0x0100;
    public const int KEY_WOW64_32KEY = 0x0200;
    public const int REG_OPTION_OPEN_LINK = 0x0008;
    public const int REG_LINK = 6;
    public const int REG_SZ = 1;

    public const int ERROR_SUCCESS = 0;
    public const int ERROR_FILE_NOT_FOUND = 2;
    public const int ERROR_PATH_NOT_FOUND = 3;
    public const int ERROR_NO_MORE_ITEMS = 259;
    public const int ERROR_MORE_DATA = 234;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegOpenKeyExW(IntPtr hKey, string subKey, int options, int samDesired, out IntPtr result);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegCreateKeyExW(IntPtr hKey, string subKey, int reserved, string? cls, int options, int samDesired,
        IntPtr securityAttributes, out IntPtr result, out int disposition);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegDeleteKeyExW(IntPtr hKey, string subKey, int samDesired, int reserved);

    [DllImport("advapi32.dll")]
    public static extern int RegCloseKey(IntPtr hKey);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegEnumKeyExW(IntPtr hKey, int index, StringBuilder name, ref int nameLength, IntPtr reserved, IntPtr cls, IntPtr clsLength, IntPtr lastWrite);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegEnumValueW(IntPtr hKey, int index, StringBuilder name, ref int nameLength, IntPtr reserved, out int type, byte[]? data, ref int dataLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegQueryInfoKeyW(IntPtr hKey, IntPtr cls, IntPtr clsLength, IntPtr reserved, out int subKeys, out int maxSubKeyLen,
        IntPtr maxClassLen, out int values, out int maxValueNameLen, out int maxValueLen, IntPtr securityDescriptor, IntPtr lastWrite);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegSetValueExW(IntPtr hKey, string? valueName, int reserved, int type, byte[] data, int dataLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegDeleteValueW(IntPtr hKey, string? valueName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegQueryValueExW(IntPtr hKey, string? valueName, IntPtr reserved, out int type, byte[]? data, ref int dataLength);

    [DllImport("shell32.dll")]
    public static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);

    public const int SHCNE_ASSOCCHANGED = 0x08000000;
    public const int SHCNF_IDLIST = 0;

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    public static extern int SHLoadIndirectString(string source, StringBuilder output, int outputSize, IntPtr reserved);

    public static IntPtr Hive(RegHive hive) => hive == RegHive.LocalMachine ? HKEY_LOCAL_MACHINE : HKEY_CURRENT_USER;

    public static int View(int view) => view == 32 ? KEY_WOW64_32KEY : KEY_WOW64_64KEY;

    public static void Check(int error, string api, string where)
    {
        if (error != ERROR_SUCCESS)
        {
            throw new RegistryOperationException(api, where, error);
        }
    }
}

public enum RegHive
{
    CurrentUser = 0,
    LocalMachine = 1,
}

/// <summary>带 API 名称、注册表位置和系统错误码的失败信息（沿用 RightClickManager 的诊断方式）。</summary>
public sealed class RegistryOperationException : Exception
{
    public RegistryOperationException(string api, string where, int error)
        : base($"{api} 失败：{new Win32Exception(error).Message}（错误码 {error}）\n位置：{where}")
    {
        Error = error;
    }

    /// <summary>在原错误后追加自动恢复的结果。</summary>
    public RegistryOperationException(RegistryOperationException inner, string note)
        : base($"{inner.Message}\n{note}", inner)
    {
        Error = inner.Error;
    }

    public int Error { get; }

    public bool IsAccessDenied => Error == 5;
}
