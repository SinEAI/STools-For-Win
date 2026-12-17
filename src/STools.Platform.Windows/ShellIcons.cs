using System.Runtime.InteropServices;

namespace STools.Platform.Windows;

public static class ShellIcons
{
    private static readonly Dictionary<string, byte[]?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Queue<string> Order = new();
    private static readonly SemaphoreSlim Workers = new(2);

    public static async Task<byte[]?> ReadAsync(string path, CancellationToken cancellation)
    {
        lock (Cache) if (Cache.TryGetValue(path, out var cached)) return cached;
        await Workers.WaitAsync(cancellation);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var bytes = await Task.Run(() => Read(path), cancellation);
            lock (Cache)
            {
                if (!Cache.ContainsKey(path))
                {
                    while (Cache.Count >= 384) Cache.Remove(Order.Dequeue());
                    Cache[path] = bytes; Order.Enqueue(path);
                }
            }
            return bytes;
        }
        finally { Workers.Release(); }
    }

    private static byte[]? Read(string path)
    {
        var info = new FileInfoNative(); nint pidl = 0;
        int initialized = CoInitializeEx(0, 2);
        try
        {
            const uint flags = 0x100;
            if (path.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
            {
                if (SHParseDisplayName(path, 0, out pidl, 0, out _) != 0 || pidl == 0) return null;
                SHGetFileInfoPidl(pidl, 0, ref info, (uint)Marshal.SizeOf<FileInfoNative>(), flags | 8);
            }
            else
            {
                if (!File.Exists(path) && !Directory.Exists(path)) return null;
                SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<FileInfoNative>(), flags);
            }
            if (info.Icon == 0) return null;
            using var bitmap = NativeBitmap.FromHIcon(info.Icon);
            return bitmap?.ToPngBytes();
        }
        catch (ExternalException) { return null; }
        catch (ArgumentException) { return null; }
        finally
        {
            if (info.Icon != 0) DestroyIcon(info.Icon);
            if (pidl != 0) Marshal.FreeCoTaskMem(pidl);
            if (initialized >= 0) CoUninitialize();
        }
    }
    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    private struct FileInfoNative
    {
        public nint Icon; public int Index; public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=80)] public string TypeName;
    }
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] private static extern nint SHGetFileInfo(string path,uint attributes,ref FileInfoNative info,uint size,uint flags);
    [DllImport("shell32.dll",EntryPoint="SHGetFileInfoW",CharSet=CharSet.Unicode)] private static extern nint SHGetFileInfoPidl(nint pidl,uint attributes,ref FileInfoNative info,uint size,uint flags);
    [DllImport("shell32.dll",CharSet=CharSet.Unicode)] private static extern int SHParseDisplayName(string name,nint bind,out nint pidl,uint mask,out uint attributes);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved,uint flags);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
}
