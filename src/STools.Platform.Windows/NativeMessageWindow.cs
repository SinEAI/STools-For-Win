using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using STools.Contracts;

namespace STools.Platform.Windows;

public sealed class NativeWindowOptions(string name)
{
    public string Name { get; } = name;
    public nint ParentWindow { get; init; }
    public int WindowStyle { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
}
public delegate nint WindowMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled);

/// <summary>A hidden Win32 message target, independent of any presentation framework.</summary>
public sealed class NativeMessageWindow : IDisposable
{
    private const string ClassName = "SinE.STools.MessageWindow.v3";
    private static readonly ConcurrentDictionary<nint, NativeMessageWindow> Instances = new();
    private static readonly WndProc Procedure = Dispatch;
    private static readonly Lazy<ushort> Class = new(() =>
    {
        var cls = new WindowClass { Instance = GetModuleHandle(null), ClassName = ClassName, Procedure = Procedure };
        var atom = RegisterClass(ref cls);
        if (atom == 0 && Marshal.GetLastWin32Error() != 1410) throw new Win32Exception(Marshal.GetLastWin32Error());
        return atom;
    });
    private readonly List<WindowMessage> _hooks = new();
    public nint Handle { get; private set; }
    public NativeMessageWindow(NativeWindowOptions options)
    {
        _ = Class.Value;
        Handle = CreateWindowEx(0, ClassName, options.Name, options.WindowStyle, 0, 0, options.Width, options.Height,
            options.ParentWindow, 0, GetModuleHandle(null), 0);
        if (Handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        Instances[Handle] = this;
    }
    public void AddHook(WindowMessage hook) => _hooks.Add(hook);
    public void RemoveHook(WindowMessage hook) => _hooks.Remove(hook);
    public void Post(int message, nint parameter = 0)
    {
        var h = Handle;
        if (h != 0) PostMessage(h, message, parameter, 0);
    }
    private static nint Dispatch(nint hwnd, uint msg, nint wp, nint lp)
    {
        if (Instances.TryGetValue(hwnd, out var window))
        {
            try
            {
                foreach (var hook in window._hooks.ToArray())
                {
                    bool handled = false;
                    var result = hook(hwnd, (int)msg, wp, lp, ref handled);
                    if (handled) return result;
                }
            }
            catch (Exception ex) { Logger.For("NativeWindow").Error("窗口消息处理失败", ex); }
        }
        return DefWindowProc(hwnd, msg, wp, lp);
    }
    public void Dispose()
    {
        var handle = Handle;
        if (handle == 0) return;
        Instances.TryRemove(handle, out _);
        DestroyWindow(handle);
        Handle = 0;
    }
    private delegate nint WndProc(nint hwnd, uint msg, nint wp, nint lp);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style; public WndProc Procedure; public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background; public string? Menu; public string ClassName;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClass(ref WindowClass cls);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(uint ex, string cls, string title, int style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint h, uint m, nint w, nint l);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, int msg, nint wp, nint lp);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? module);
}
