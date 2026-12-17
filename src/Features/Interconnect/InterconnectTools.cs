using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.Interconnect;

public sealed class FileDropTool(InterconnectHub hub) : IToolService
{
    public string Key => "FileDrop";
    public string DisplayName => "文件投送";
    public string Description => "在局域网设备间直接传输文件与文件夹，支持拖放与右键菜单发送。";
    public string IconGlyph => "\uE898";
    public ToolCategory Category => ToolCategory.Interconnect;
    public bool IsEnabled { get; private set; }
    public void Initialize(IToolContext context) { }
    public void Enable() { if (IsEnabled) return; IsEnabled = true; try { hub.SyncCoreLifecycle(); } catch { IsEnabled = false; throw; } }
    public void Disable() { if (!IsEnabled) return; IsEnabled = false; hub.SyncCoreLifecycle(); }
    public void Dispose() => Disable();
}

public sealed class ClipboardSyncTool(InterconnectHub hub) : IToolService
{
    public string Key => "ClipboardSync";
    public string DisplayName => "同步剪贴";
    public string Description => "在已信任设备间同步文本、图片与复制的文件。";
    public string IconGlyph => "\uE8C8";
    public ToolCategory Category => ToolCategory.Interconnect;
    public bool IsEnabled { get; private set; }
    public void Initialize(IToolContext context) { }
    public void Enable() { if (IsEnabled) return; IsEnabled = true; try { hub.SyncCoreLifecycle(); } catch { IsEnabled = false; throw; } }
    public void Disable() { if (!IsEnabled) return; IsEnabled = false; hub.SyncCoreLifecycle(); }
    public void Dispose() => Disable();
}

public sealed class KeyMouseTool(InterconnectHub hub) : IToolService
{
    private IToolContext? _context;
    public string Key => "KeyMouse";
    public string DisplayName => "键鼠共享";
    public string Description => "跨屏幕边缘共享一套键盘与鼠标，支持 Windows 与 macOS 设备。";
    public string IconGlyph => "\uE7F4";
    public ToolCategory Category => ToolCategory.Interconnect;
    public bool IsEnabled { get; private set; }

    public void Initialize(IToolContext context) => _context = context;

    public void Enable()
    {
        if (IsEnabled) return;
        _context?.Hotkeys.Replace(Key, Bindings());
        IsEnabled = true;
        try { hub.SyncCoreLifecycle(); }
        catch
        {
            IsEnabled = false;
            _context?.Hotkeys.Release(Key);
            throw;
        }
    }

    public void RebindHotkeys()
    {
        if (IsEnabled) _context?.Hotkeys.Replace(Key, Bindings());
    }

    private HotkeyBinding[] Bindings() =>
    [
        new("kvm.return-local", "回到本机", hub.Settings.KvmReturnShortcut, hub.ReturnLocalKvm),
        new("kvm.switch-peer", "切换控制对端", hub.Settings.KvmSwitchShortcut, hub.SwitchPeerKvm)
    ];

    public void Disable()
    {
        if (!IsEnabled) return;
        IsEnabled = false;
        _context?.Hotkeys.Release(Key);
        hub.SyncCoreLifecycle();
    }

    public void Dispose() => Disable();
}
