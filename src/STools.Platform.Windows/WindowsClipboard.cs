using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Text;

namespace STools.Platform.Windows;

public static class WindowsClipboard
{
    private const uint CF_BITMAP = 2;
    private const uint CF_DIB = 8;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_HDROP = 15;
    private const uint CF_DIBV5 = 17;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    private static readonly uint ExcludeMonitorFormat = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint CanIncludeHistoryFormat = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint CanUploadFormat = RegisterClipboardFormat("CanUploadToCloudClipboard");
    private static readonly uint ViewerIgnoreFormat = RegisterClipboardFormat("ClipboardViewerIgnore");
    private static readonly uint PngFormat = RegisterClipboardFormat("PNG");

    public static uint SequenceNumber => GetClipboardSequenceNumber();

    public static bool ContainsText() => IsClipboardFormatAvailable(CF_UNICODETEXT);

    public static bool ContainsFileDropList() => IsClipboardFormatAvailable(CF_HDROP);

    public static bool ContainsPng() => PngFormat != 0 && IsClipboardFormatAvailable(PngFormat);

    /// <summary>检查剪贴板中是否包含任意图片格式（PNG / CF_DIB / CF_DIBV5 / CF_BITMAP）。</summary>
    public static bool ContainsImage() =>
        ContainsPng() ||
        IsClipboardFormatAvailable(CF_DIBV5) ||
        IsClipboardFormatAvailable(CF_DIB) ||
        IsClipboardFormatAvailable(CF_BITMAP);

    public sealed record CapturedContent(string Source, string? Text = null, byte[]? Png = null, string[]? Files = null);

    // Both opted-out formats and delayed-rendered data belong to the same clipboard generation.
    public static CapturedContent? Capture(uint expectedSequence, bool forSync, bool files, bool text,
        bool images, int maxTextChars, int maxImageBytes, Func<string?> getSource,
        Predicate<string[]>? preferImageForFiles = null) =>
        WithOpenClipboard(() => ReadConsistent(expectedSequence, () => SequenceNumber, () => IsExcludedWhileOpen(forSync), () =>
        {
            var source = getSource();
            if (source == null) return null;
            bool hasText = ContainsText();
            if (files && ContainsFileDropList())
            {
                var paths = GetFileDropPathsWhileOpen();
                if (paths.Length > 0)
                {
                    if (images && !hasText && preferImageForFiles?.Invoke(paths) == true && ContainsImage()
                        && ReadImageWhileOpen(maxImageBytes) is { Length: > 0 } chatImage)
                        return new CapturedContent(source, Png: chatImage);
                    return new CapturedContent(source, Files: paths);
                }
                if (forSync) return null;
            }
            if (text && hasText)
            {
                var value = GetTextWhileOpen(maxTextChars);
                return value.Length == 0 ? null : new CapturedContent(source, Text: value);
            }
            if (images && ContainsImage() && ReadImageWhileOpen(maxImageBytes) is { Length: > 0 } png)
                return new CapturedContent(source, Png: png);
            return null;
        }));

    internal static T? ReadConsistent<T>(uint expected, Func<uint> sequence, Func<bool> excluded, Func<T?> read)
        where T : class
    {
        if (expected == 0 || sequence() != expected || excluded()) return null;
        var content = read();
        return sequence() == expected ? content : null;
    }

    public static bool IsSensitiveExcluded() =>
        WithOpenClipboard<bool?>(() => IsExcludedWhileOpen(forSync: false)) != false;

    private static bool IsExcludedWhileOpen(bool forSync) => BlocksCapture(forSync,
        (ExcludeMonitorFormat != 0 && IsClipboardFormatAvailable(ExcludeMonitorFormat)) ||
        (ViewerIgnoreFormat != 0 && IsClipboardFormatAvailable(ViewerIgnoreFormat)),
        () => FormatAllowsCapture(CanIncludeHistoryFormat), () => FormatAllowsCapture(CanUploadFormat));

    internal static bool BlocksCapture(bool forSync, bool excluded, Func<bool> historyAllowed, Func<bool> uploadAllowed) =>
        excluded || !historyAllowed() || (forSync && !uploadAllowed());

    private static bool FormatAllowsCapture(uint format)
    {
        if (format == 0) return false;
        if (!IsClipboardFormatAvailable(format)) return true;
        nint handle = GetClipboardData(format);
        if (handle == 0 || GlobalSize(handle) < sizeof(int)) return false;
        nint ptr = GlobalLock(handle);
        if (ptr == 0) return false;
        try { return Marshal.ReadInt32(ptr) == 1; }
        finally { GlobalUnlock(handle); }
    }

    public static string GetText() => WithOpenClipboard(() => GetTextWhileOpen(int.MaxValue - 1)) ?? "";

    private static string GetTextWhileOpen(int maxChars)
    {
        if (!ContainsText()) return "";
        nint handle = GetClipboardData(CF_UNICODETEXT);
        if (handle == 0) return "";
        var count = (int)Math.Min((ulong)GlobalSize(handle) / sizeof(char), (ulong)maxChars + 1);
        if (count == 0) return "";
        nint ptr = GlobalLock(handle);
        if (ptr == 0) return "";
        try
        {
            var value = Marshal.PtrToStringUni(ptr, count)!;
            int end = value.IndexOf('\0');
            return end < 0 ? "" : value[..end];
        }
        finally { GlobalUnlock(handle); }
    }

    public static byte[]? GetPngBytes(int maxBytes = 16 * 1024 * 1024) => GetImagePngBytes(maxBytes);

    /// <summary>优先读取原生 PNG；若剪贴板仅有 CF_DIB / CF_DIBV5 / CF_BITMAP（如 PrintScreen、画图、浏览器复制图片），自动转码为 PNG。</summary>
    public static byte[]? GetImagePngBytes(int maxBytes = 20 * 1024 * 1024) =>
        WithOpenClipboard(() => ReadImageWhileOpen(maxBytes));

    private static byte[]? ReadImageWhileOpen(int maxBytes)
    {
        if (PngFormat != 0 && IsClipboardFormatAvailable(PngFormat))
        {
            var rawPng = ReadGlobalBytes(PngFormat, maxBytes);
            if (rawPng is { Length: > 0 }) return rawPng;
        }

        foreach (var dibFmt in new[] { CF_DIBV5, CF_DIB })
        {
            if (!IsClipboardFormatAvailable(dibFmt)) continue;
            var dib = ReadGlobalBytes(dibFmt, Math.Min(maxBytes * 4, 160 * 1024 * 1024));
            if (dib is { Length: >= 40 })
            {
                var converted = DecodeDibToPng(dib);
                if (converted is { Length: > 0 } && converted.Length <= maxBytes)
                    return converted;
            }
        }

        if (IsClipboardFormatAvailable(CF_BITMAP))
        {
            nint hbmp = GetClipboardData(CF_BITMAP);
            if (hbmp != 0)
            {
                try
                {
                    using var bmp = NativeBitmap.FromHBitmap(hbmp);
                    if (bmp != null)
                    {
                        var bytes = bmp.ToPngBytes();
                        if (bytes.Length > 0 && bytes.Length <= maxBytes) return bytes;
                    }
                }
                catch { }
            }
        }
        return null;
    }

    public static void SetPngBytes(byte[] pngBytes) => SetImagePngBytes(pngBytes);

    /// <summary>同时写入 PNG 与 CF_DIB 两种标准图片格式，确保现代浏览器、微信、画图、Office 等全部 Windows 应用均可直接 Ctrl+V 粘贴。</summary>
    public static void SetImagePngBytes(byte[] pngBytes, nint owner = 0)
    {
        if (pngBytes.Length == 0) return;
        byte[]? dibBytes = null;
        try { dibBytes = EncodePngToDib(pngBytes); } catch { }

        WithOpenClipboard(() =>
        {
            EnsureEmptied();
            bool wroteAny = false;
            if (PngFormat != 0 && WriteGlobalBytes(PngFormat, pngBytes))
                wroteAny = true;
            if (dibBytes is { Length: >= 40 } && WriteGlobalBytes(CF_DIB, dibBytes))
                wroteAny = true;
            if (!wroteAny)
                throw new InvalidOperationException("无法写入剪贴板图片。");
            return true;
        }, throwOnOpenFailure: true, owner: owner);
    }

    internal static unsafe byte[]? DecodeDibToPng(byte[] dib)
    {
        if (dib.Length < 40) return null;
        try
        {
            int headerSize = BitConverter.ToInt32(dib, 0);
            if (headerSize < 40 || headerSize > dib.Length) return null;
            ushort bpp = BitConverter.ToUInt16(dib, 14);
            uint compression = BitConverter.ToUInt32(dib, 16);
            uint clrUsed = BitConverter.ToUInt32(dib, 32);
            uint paletteCount = clrUsed > 0 ? clrUsed : (bpp <= 8 ? (1u << bpp) : 0u);
            uint bitfieldBytes = headerSize == 40
                ? compression switch
                {
                    3 => 12u, // BI_BITFIELDS
                    6 => 16u, // BI_ALPHABITFIELDS
                    _ => 0u
                }
                : 0u;
            int offset = checked(14 + headerSize + (int)bitfieldBytes + (int)(paletteCount * 4));
            if (offset < 54 || offset >= 14 + dib.Length) return null;

            var bmpBytes = new byte[14 + dib.Length];
            bmpBytes[0] = (byte)'B';
            bmpBytes[1] = (byte)'M';
            BitConverter.GetBytes(bmpBytes.Length).CopyTo(bmpBytes, 2);
            BitConverter.GetBytes(0).CopyTo(bmpBytes, 6);
            BitConverter.GetBytes(offset).CopyTo(bmpBytes, 10);
            Buffer.BlockCopy(dib, 0, bmpBytes, 14, dib.Length);

            using var bmp = NativeBitmap.FromMemory(bmpBytes);
            return bmp.ToPngBytes();
        }
        catch { return null; }
    }

    internal static unsafe byte[] EncodePngToDib(byte[] pngBytes)
    {
        using var src = NativeBitmap.FromMemory(pngBytes);
        int w = src.Width, h = src.Height;
        int rowBytes = w * 4;
        int imageBytes = checked(rowBytes * h);
        var dib = new byte[40 + imageBytes];
        BitConverter.GetBytes(40).CopyTo(dib, 0);          // biSize
        BitConverter.GetBytes(w).CopyTo(dib, 4);           // biWidth
        BitConverter.GetBytes(h).CopyTo(dib, 8);           // biHeight (>0 = bottom-up DIB)
        BitConverter.GetBytes((ushort)1).CopyTo(dib, 12);  // biPlanes
        BitConverter.GetBytes((ushort)32).CopyTo(dib, 14); // biBitCount
        BitConverter.GetBytes(0).CopyTo(dib, 16);          // biCompression = BI_RGB
        BitConverter.GetBytes(imageBytes).CopyTo(dib, 20); // biSizeImage

        fixed (byte* pDstBase = dib)
        {
            uint* srcPixels = (uint*)src.Bits;
            for (int y = 0; y < h; y++)
            {
                uint* srcRow = srcPixels + (h - 1 - y) * w;
                uint* dstRow = (uint*)(pDstBase + 40 + (long)y * rowBytes);
                for (int x = 0; x < w; x++)
                {
                    // Flatten premultiplied PBGRA against opaque white (255, 255, 255) for legacy CF_DIB consumers
                    uint p = srcRow[x];
                    uint a = p >> 24;
                    if (a == 255)
                    {
                        dstRow[x] = p;
                        continue;
                    }
                    uint invA = 255u - a;
                    uint r = Math.Min(255u, ((p >> 16) & 0xFFu) + invA);
                    uint g = Math.Min(255u, ((p >> 8) & 0xFFu) + invA);
                    uint b = Math.Min(255u, (p & 0xFFu) + invA);
                    dstRow[x] = 0xFF000000u | (r << 16) | (g << 8) | b;
                }
            }
        }
        return dib;
    }

    private static byte[]? ReadGlobalBytes(uint format, int maxBytes)
    {
        nint handle = GetClipboardData(format);
        if (handle == 0) return null;
        nuint rawSize = GlobalSize(handle);
        if (rawSize == 0 || rawSize > (nuint)maxBytes) return null;
        nint ptr = GlobalLock(handle);
        if (ptr == 0) return null;
        try
        {
            var bytes = new byte[(int)rawSize];
            Marshal.Copy(ptr, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { GlobalUnlock(handle); }
    }

    private static bool WriteGlobalBytes(uint format, byte[] bytes)
    {
        nint mem = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
        if (mem == 0) return false;
        nint ptr = GlobalLock(mem);
        if (ptr == 0) { GlobalFree(mem); return false; }
        try { Marshal.Copy(bytes, 0, ptr, bytes.Length); }
        finally { GlobalUnlock(mem); }
        if (SetClipboardData(format, mem) == 0)
        {
            GlobalFree(mem);
            return false;
        }
        return true;
    }

    public static StringCollection GetFileDropList()
    {
        var result = new StringCollection();
        var files = GetFileDropPaths();
        foreach (var f in files) result.Add(f);
        return result;
    }

    public static string[] GetFileDropPaths() => WithOpenClipboard(GetFileDropPathsWhileOpen) ?? [];

    private static string[] GetFileDropPathsWhileOpen()
    {
        if (!IsClipboardFormatAvailable(CF_HDROP)) return Array.Empty<string>();
        nint hdrop = GetClipboardData(CF_HDROP);
        if (hdrop == 0) return Array.Empty<string>();
        uint count = DragQueryFile(hdrop, 0xFFFFFFFF, null, 0);
        if (count == 0 || count > 100_000) return Array.Empty<string>();
        var list = new List<string>((int)Math.Min(count, 4096));
        var buffer = new StringBuilder(1024);
        for (uint i = 0; i < count; i++)
        {
            uint len = DragQueryFile(hdrop, i, null, 0);
            if (len == 0) continue;
            buffer.EnsureCapacity((int)len + 2);
            if (DragQueryFile(hdrop, i, buffer, len + 1) > 0)
                list.Add(buffer.ToString());
            buffer.Clear();
        }
        return list.ToArray();
    }

    public static void SetFileDropPaths(IReadOnlyList<string> paths, nint owner = 0)
    {
        if (paths.Count == 0) return;
        string joined = string.Join('\0', paths) + "\0\0";
        byte[] strBytes = Encoding.Unicode.GetBytes(joined);
        int headerSize = 20; // DROPFILES struct (20 bytes)
        WithOpenClipboard(() =>
        {
            EnsureEmptied();
            nint mem = GlobalAlloc(GMEM_MOVEABLE, (nuint)(headerSize + strBytes.Length));
            if (mem == 0) throw new OutOfMemoryException("无法分配剪贴板内存。");
            nint ptr = GlobalLock(mem);
            if (ptr == 0) { GlobalFree(mem); throw new InvalidOperationException("无法锁定剪贴板内存。"); }
            try
            {
                Marshal.WriteInt32(ptr, 0, headerSize); // pFiles offset
                Marshal.WriteInt32(ptr, 4, 0);          // pt.x
                Marshal.WriteInt32(ptr, 8, 0);          // pt.y
                Marshal.WriteInt32(ptr, 12, 0);         // fNC = FALSE
                Marshal.WriteInt32(ptr, 16, 1);         // fWide = TRUE (Unicode)
                Marshal.Copy(strBytes, 0, ptr + headerSize, strBytes.Length);
            }
            finally { GlobalUnlock(mem); }
            if (SetClipboardData(CF_HDROP, mem) == 0)
            {
                GlobalFree(mem);
                throw new InvalidOperationException("无法写入文件剪贴板。");
            }
            return true;
        }, throwOnOpenFailure: true, owner: owner);
    }

    public static void SetText(string text, nint owner = 0)
    {
        // Restore CRLF for Windows clipboard consumers if bare LF was received from macOS/Linux
        var normalized = text ?? "";
        if (normalized.Contains('\n') && !normalized.Contains("\r\n", StringComparison.Ordinal))
            normalized = normalized.Replace("\n", "\r\n", StringComparison.Ordinal);
        byte[] bytes = Encoding.Unicode.GetBytes(normalized + "\0");
        WithOpenClipboard(() =>
        {
            EnsureEmptied();
            nint mem = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes.Length);
            if (mem == 0) throw new OutOfMemoryException("无法分配剪贴板内存。");
            nint ptr = GlobalLock(mem);
            if (ptr == 0) { GlobalFree(mem); throw new InvalidOperationException("无法锁定剪贴板内存。"); }
            try { Marshal.Copy(bytes, 0, ptr, bytes.Length); }
            finally { GlobalUnlock(mem); }
            if (SetClipboardData(CF_UNICODETEXT, mem) == 0)
            {
                GlobalFree(mem);
                throw new InvalidOperationException("无法写入剪贴板。");
            }
            return true;
        }, throwOnOpenFailure: true, owner: owner);
    }

    public static void SetDataObject(object data, bool copy)
    {
        _ = copy;
        if (data is string text) SetText(text);
        else if (data is IReadOnlyList<string> files) SetFileDropPaths(files);
        else throw new NotSupportedException("不支持的剪贴板数据类型：" + data?.GetType().Name);
    }

    /// <summary>向前台窗口发送 Ctrl+V 模拟粘贴；发送前自动抬起冲突修饰键（如 Alt+1~9 触发时未松开的 Alt）。</summary>
    public static void SendCtrlV(nint target, uint expectedSequence)
    {
        const ushort VK_CONTROL = 0x11, VK_V = 0x56;
        const ushort VK_LMENU = 0xA4, VK_RMENU = 0xA5, VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1, VK_LWIN = 0x5B, VK_RWIN = 0x5C;
        const uint KEYEVENTF_KEYUP = 0x0002;
        Span<KeyboardInputPacket> inputs = stackalloc KeyboardInputPacket[10];
        int count = 0;
        foreach (ushort mod in new ushort[] { VK_LMENU, VK_RMENU, VK_LSHIFT, VK_RSHIFT, VK_LWIN, VK_RWIN })
        {
            if ((GetAsyncKeyState(mod) & 0x8000) != 0)
                inputs[count++] = KeyPacket(mod, KEYEVENTF_KEYUP);
        }
        inputs[count++] = KeyPacket(VK_CONTROL, 0);
        inputs[count++] = KeyPacket(VK_V, 0);
        inputs[count++] = KeyPacket(VK_V, KEYEVENTF_KEYUP);
        inputs[count++] = KeyPacket(VK_CONTROL, KEYEVENTF_KEYUP);
        if (!CanAutoPaste(target, DesktopCapture.Foreground(), expectedSequence, SequenceNumber)) return;
        uint sent = SendInput((uint)count, ref MemoryMarshal.GetReference(inputs), Marshal.SizeOf<KeyboardInputPacket>());
        CheckPasteInput((uint)count, sent);
    }

    internal static bool CanAutoPaste(nint target, nint foreground, uint expectedSequence, uint currentSequence) =>
        target != 0 && target == foreground && expectedSequence != 0 && expectedSequence == currentSequence;

    internal static void CheckPasteInput(uint requested, uint sent)
    {
        if (sent != requested)
            throw new InvalidOperationException("已复制到剪贴板，但系统未向目标窗口发送粘贴快捷键（可能是管理员窗口），请手动按 Ctrl+V。");
    }

    private static KeyboardInputPacket KeyPacket(ushort vk, uint flags) => new()
    {
        Type = 1, // INPUT_KEYBOARD
        Vk = vk,
        Scan = (ushort)MapVirtualKey(vk, 0),
        Flags = flags
    };

    private static void EnsureEmptied()
    {
        if (!EmptyClipboard()) throw new InvalidOperationException("无法清空剪贴板，写入已取消。");
    }

    private static T? WithOpenClipboard<T>(Func<T> action, bool throwOnOpenFailure = false, nint owner = 0)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (OpenClipboard(owner))
            {
                try { return action(); }
                finally { CloseClipboard(); }
            }
            Thread.Sleep(12);
        }
        if (throwOnOpenFailure) throw new InvalidOperationException("剪贴板正被其他程序占用，请稍后再试。");
        return default;
    }

    public sealed class Listener : IDisposable
    {
        private readonly NativeMessageWindow _window;
        private readonly Action _changed;
        private bool _listening;
        public nint Handle => _window.Handle;

        public Listener(Action changed) : this(changed, AddClipboardFormatListener) { }

        internal Listener(Action changed, Func<nint, bool> register)
        {
            _changed = changed;
            _window = new NativeMessageWindow(new("STools.ClipboardListener") { ParentWindow = -3 });
            try
            {
                _window.AddHook(OnMessage);
                _listening = register(_window.Handle);
                if (!_listening)
                    throw new InvalidOperationException($"无法注册剪贴板监听，Windows 错误码 {Marshal.GetLastWin32Error()}。");
            }
            catch
            {
                _window.Dispose();
                throw;
            }
        }

        private nint OnMessage(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
        {
            if (msg == WM_CLIPBOARDUPDATE)
            {
                handled = true;
                _changed();
            }
            return 0;
        }

        public void Dispose()
        {
            if (_listening)
            {
                _listening = false;
                RemoveClipboardFormatListener(_window.Handle);
            }
            _window.Dispose();
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct KeyboardInputPacket
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public ushort Vk;
        [FieldOffset(10)] public ushort Scan;
        [FieldOffset(12)] public uint Flags;
        [FieldOffset(16)] public uint Time;
        [FieldOffset(24)] public nint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint newOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint mem);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string format);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(nint hwnd);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref KeyboardInputPacket inputs, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint mem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint mem);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint mem);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint mem);
    [DllImport("shell32.dll", EntryPoint = "DragQueryFileW", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(nint hdrop, uint index, StringBuilder? file, uint size);
}
