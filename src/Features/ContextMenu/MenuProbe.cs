using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.ContextMenu;

/// <summary>
/// 读出动态扩展（ContextMenuHandlers）真正显示的菜单文字。这些文字由扩展 DLL 在运行时生成，注册表里没有。
/// 做法和资源管理器一样：CoCreateInstance → IShellExtInit::Initialize（传一个示例文件）→ IContextMenu::QueryContextMenu
/// 填到一个不显示的菜单里，再读出菜单项文字（Microsoft Learn：Creating Shortcut Menu Handlers）。
/// 第三方扩展可能崩溃或卡死，所以每个扩展都在独立的 STools 子进程里加载，超时即结束，不会影响主程序。
/// </summary>
public static class MenuProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);
    private static readonly string WorkDir = Path.Combine(Path.GetTempPath(), "STools", "MenuProbe");
    private static string CacheFile => Path.Combine(AppPaths.LocalDataDirectory, "ContextMenu", "probe-cache.json");

    private static readonly object CacheLock = new();
    private static Dictionary<string, List<string>>? _cache;
    private static string _loadedCachePath = string.Empty;

    /// <summary>示例对象的种类，决定传给扩展的是文件、文件夹、文件夹空白处还是磁盘。</summary>
    public static string TargetKind(string scope) => scope switch
    {
        "Directory" or "Folder" => "folder",
        "Directory\\Background" or "DesktopBackground" => "background",
        "Drive" => "drive",
        _ when scope.StartsWith('.') => "file" + scope,
        _ => "file.txt",
    };

    private static string CacheKey(MenuItem item)
    {
        var stamp = File.Exists(item.DllPath) ? File.GetLastWriteTimeUtc(item.DllPath).Ticks : 0;
        return $"{item.Clsid}|{TargetKind(item.Scope)}|{item.DllPath}|{stamp}".ToLowerInvariant();
    }

    /// <summary>只读缓存，供扫描时立即显示上次读到的文字。</summary>
    public static List<string>? Cached(MenuItem item)
    {
        lock (CacheLock)
        {
            LoadCache();
            return _cache!.TryGetValue(CacheKey(item), out var v) ? v : null;
        }
    }

    /// <summary>为一批动态扩展读取菜单文字（每个扩展一个子进程，最多 4 个并行），结果写入缓存。</summary>
    public static async Task ProbeAsync(IReadOnlyList<MenuItem> items, Action<MenuItem, List<string>> found, CancellationToken ct)
    {
        var exe = ContextMenuModule.ResolveWorkerExecutable();
        if (exe == null)
        {
            return; // 不在 STools 宿主或 Worker 环境里运行（例如单元测试）
        }

        var todo = items.Where(i => i.IsHandler && MenuRules.IsGuid(i.Clsid) && Cached(i) == null)
            .GroupBy(CacheKey).Select(g => g.ToList()).ToList();
        using var gate = new SemaphoreSlim(4);
        var updated = false;
        try
        {
            await Task.WhenAll(todo.Select(async group =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var (texts, timedOut) = await ProbeOneAsync(exe, group[0], ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (!timedOut)
                    {
                        lock (CacheLock)
                        {
                            _cache![CacheKey(group[0])] = texts;
                            updated = true;
                        }
                    }

                    foreach (var item in group)
                    {
                        found(item, texts);
                    }
                }
                finally
                {
                    gate.Release();
                }
            })).ConfigureAwait(false);
        }
        finally
        {
            if (updated)
            {
                SaveCache();
            }
        }
    }

    private static async Task<(List<string> Texts, bool TimedOut)> ProbeOneAsync(string exe, MenuItem item, CancellationToken ct)
    {
        Directory.CreateDirectory(WorkDir);
        var output = Path.Combine(WorkDir, Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe)
            {
                ArgumentList = { "--module", "ContextMenu", "probe", item.Clsid, TargetKind(item.Scope), output },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            if (p == null)
            {
                return (new List<string>(), false);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            try
            {
                await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    p.Kill();
                }
                catch (Exception)
                {
                }

                ct.ThrowIfCancellationRequested();
                Logger.For("ContextMenu").Warn($"读取扩展 {item.Title} ({item.Clsid}) 的菜单超时");
                return (new List<string> { "（这个扩展没有在规定时间内响应）" }, true);
            }

            var parsed = File.Exists(output) ? JsonSerializer.Deserialize(File.ReadAllText(output), MenuJson.Default.ListString) ?? new List<string>() : new List<string>();
            return (parsed, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Logger.For("ContextMenu").Warn($"读取扩展 {item.Clsid} 的菜单失败：{ex.Message}");
            return (new List<string>(), false);
        }
        finally
        {
            try
            {
                File.Delete(output);
            }
            catch (Exception)
            {
            }
        }
    }

    private static void LoadCache()
    {
        string path = CacheFile;
        if (_cache != null && string.Equals(_loadedCachePath, path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _loadedCachePath = path;
        try
        {
            _cache = File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), MenuJson.Default.DictionaryStringListString) ?? new()
                : new();
        }
        catch (Exception)
        {
            _cache = new();
        }
    }

    private static void SaveCache()
    {
        lock (CacheLock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
                File.WriteAllText(CacheFile, JsonSerializer.Serialize(_cache!, MenuJson.Indented.DictionaryStringListString));
            }
            catch (Exception ex)
            {
                Logger.For("ContextMenu").Warn($"保存菜单文字缓存失败：{ex.Message}");
            }
        }
    }

    // ───────────── 子进程内：真正加载扩展 ─────────────

    /// <summary>子进程入口：probe &lt;CLSID&gt; &lt;目标种类&gt; &lt;输出文件&gt;。</summary>
    internal static int RunInChild(string clsid, string kind, string outputFile)
    {
        var texts = new List<string>();
        try
        {
            var (path, isBackground) = PrepareTarget(kind);
            InspectMenu(new Guid(clsid), path, isBackground, texts);
        }
        catch (Exception ex)
        {
            Logger.For("ContextMenu").Info($"扩展 {clsid} 未能加载：{ex.Message}");
        }

        File.WriteAllText(outputFile, JsonSerializer.Serialize(texts.Distinct().Take(40).ToList(), MenuJson.Default.ListString));
        return 0;
    }

    private static unsafe void InspectMenu(Guid clsid, string path, bool background, List<string> texts)
    {
        using var apartment = ComApartment.Enter();
        nint pidlFolder = 0;
        try
        {
            if (background)
                Marshal.ThrowExceptionForHR(SHParseDisplayName(path, 0, out pidlFolder, 0, out _));
            using var data = background ? null : BindDataObject(path);
            using var handler = ComReference.Create(clsid, ShellExtInit, 5);
            var initialize = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint, int>)handler.Method(3); // IShellExtInit
            Marshal.ThrowExceptionForHR(initialize(handler.Pointer, pidlFolder, data?.Pointer ?? 0, 0));
            using var contextMenu = handler.Query(ContextMenuIid);
            using var contextMenu2 = handler.TryQuery(ContextMenu2Iid);
            nint menu = CreatePopupMenu();
            if (menu == 0) throw new InvalidOperationException("无法创建弹出菜单。");
            try
            {
                var query = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, int>)contextMenu.Method(3);
                Marshal.ThrowExceptionForHR(query(contextMenu.Pointer, menu, 0, 1, 0x7FFF, 0 /* CMF_NORMAL */));
                ReadMenu(menu, contextMenu2, contextMenu, string.Empty, texts, 0);
            }
            finally { DestroyMenu(menu); }
        }
        finally { Marshal.FreeCoTaskMem(pidlFolder); }
    }

    private static unsafe ComReference BindDataObject(string path)
    {
        Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(path, 0, in ShellItem, out nint itemPointer));
        using var item = new ComReference(itemPointer);
        Guid handlerId = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4"); // BHID_DataObject
        Guid iidData = new("0000010E-0000-0000-C000-000000000046"); // IDataObject
        var bind = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, Guid*, nint*, int>)item.Method(3); // IShellItem::BindToHandler
        nint result = 0;
        Marshal.ThrowExceptionForHR(bind(item.Pointer, 0, &handlerId, &iidData, &result));
        return new ComReference(result);
    }

    private static (string Path, bool Background) PrepareTarget(string kind)
    {
        Directory.CreateDirectory(WorkDir);
        var folder = Path.Combine(WorkDir, "示例文件夹");
        Directory.CreateDirectory(folder);
        switch (kind)
        {
            case "folder":
                return (folder, false);
            case "background":
                return (folder, true);
            case "drive":
                return (Path.GetPathRoot(Environment.SystemDirectory)!, false);
            default:
                var ext = kind.StartsWith("file", StringComparison.Ordinal) ? kind[4..] : ".txt";
                if (ext.Length < 2 || ext.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                {
                    ext = ".txt";
                }

                var file = Path.Combine(WorkDir, "示例" + ext);
                if (!File.Exists(file))
                {
                    File.WriteAllBytes(file, Array.Empty<byte>());
                }

                return (file, false);
        }
    }

    private static unsafe void ReadMenu(IntPtr menu, ComReference? contextMenu2, ComReference contextMenu, string prefix, List<string> texts, int depth)
    {
        var count = GetMenuItemCount(menu);
        for (var i = 0; i < count && depth < 3; i++)
        {
            var info = new MENUITEMINFOW { cbSize = Marshal.SizeOf<MENUITEMINFOW>(), fMask = MIIM_FTYPE | MIIM_ID | MIIM_SUBMENU | MIIM_STRING };
            if (!GetMenuItemInfoW(menu, (uint)i, true, ref info) || (info.fType & MFT_SEPARATOR) != 0)
            {
                continue;
            }

            var text = string.Empty;
            if (info.cch > 0)
            {
                var buffer = Marshal.AllocHGlobal((int)(info.cch + 1) * 2);
                try
                {
                    info.cch++;
                    info.dwTypeData = buffer;
                    info.fMask = MIIM_STRING;
                    if (GetMenuItemInfoW(menu, (uint)i, true, ref info))
                    {
                        text = Marshal.PtrToStringUni(buffer) ?? string.Empty;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            text = CleanMenuText(text);
            if (text.Length == 0 && info.wID > 0)
            {
                // 自绘菜单项没有文字，退而读命令的说明文字或动词
                text = CommandString(contextMenu, info.wID - 1, 0x5 /* GCS_HELPTEXTW */);
                if (text.Length == 0)
                {
                    text = CommandString(contextMenu, info.wID - 1, 0x4 /* GCS_VERBW */);
                }
            }

            if (text.Length == 0)
            {
                continue;
            }

            var full = prefix.Length == 0 ? text : prefix + " › " + text;
            texts.Add(full);
            if (info.hSubMenu != IntPtr.Zero)
            {
                // 有的扩展在子菜单弹出时才填内容（IContextMenu2::HandleMenuMsg WM_INITMENUPOPUP）
                if (contextMenu2 != null)
                {
                    var handleMessage = (delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)contextMenu2.Method(6);
                    _ = handleMessage(contextMenu2.Pointer, 0x0117 /* WM_INITMENUPOPUP */, info.hSubMenu, i);
                }

                ReadMenu(info.hSubMenu, contextMenu2, contextMenu, full, texts, depth + 1);
            }
        }
    }

    private static unsafe string CommandString(ComReference contextMenu, uint id, uint flags)
    {
        var buffer = Marshal.AllocHGlobal(1024);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            var getCommandString = (delegate* unmanaged[Stdcall]<nint, nuint, uint, nint, nint, uint, int>)contextMenu.Method(5);
            return getCommandString(contextMenu.Pointer, id, flags, 0, buffer, 511) == 0
                ? CleanMenuText(Marshal.PtrToStringUni(buffer) ?? string.Empty)
                : string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>去掉访问键 &amp; 和快捷键提示（\t 之后的部分）。</summary>
    internal static string CleanMenuText(string text)
    {
        var tab = text.IndexOf('\t');
        if (tab >= 0)
        {
            text = text[..tab];
        }

        // 中文菜单常见的 “上传到网盘(&B)” 访问键括号整体去掉
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\s*\(&[^)]\)", string.Empty);

        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '&')
            {
                if (i + 1 < text.Length && text[i + 1] == '&')
                {
                    sb.Append('&');
                    i++;
                }

                continue;
            }

            sb.Append(text[i]);
        }

        // 有的菜单文字里夹着零宽字符（例如系统“共享”项）
        return sb.ToString().Replace("​", string.Empty).Replace("‎", string.Empty).Replace("‏", string.Empty).Trim();
    }

    // ───────────── Shell COM 声明（shobjidl_core.h） ─────────────

    private const uint MIIM_ID = 0x2, MIIM_SUBMENU = 0x4, MIIM_STRING = 0x40, MIIM_FTYPE = 0x100;
    private const uint MFT_SEPARATOR = 0x800;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MENUITEMINFOW
    {
        public int cbSize;
        public uint fMask;
        public uint fType;
        public uint fState;
        public uint wID;
        public IntPtr hSubMenu;
        public IntPtr hbmpChecked;
        public IntPtr hbmpUnchecked;
        public IntPtr dwItemData;
        public IntPtr dwTypeData;
        public uint cch;
        public IntPtr hbmpItem;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern int GetMenuItemCount(IntPtr menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMenuItemInfoW(IntPtr menu, uint item, bool byPosition, ref MENUITEMINFOW info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid riid, out nint item);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl, uint sfgaoIn, out uint sfgaoOut);

    private static readonly Guid ShellItem = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private static readonly Guid ShellExtInit = new("000214E8-0000-0000-C000-000000000046");
    private static readonly Guid ContextMenuIid = new("000214E4-0000-0000-C000-000000000046");
    private static readonly Guid ContextMenu2Iid = new("000214F4-0000-0000-C000-000000000046");
}
