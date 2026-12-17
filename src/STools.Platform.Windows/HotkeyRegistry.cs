using System.ComponentModel;
using System.Runtime.InteropServices;
using STools.Contracts;

namespace STools.Platform.Windows;

public readonly record struct HotkeyChord(uint Modifiers, uint Key)
{
    public const uint ModAlt = 1u;
    public const uint ModCtrl = 2u;
    public const uint ModShift = 4u;
    public const uint ModWin = 8u;

    private static readonly Dictionary<string, uint> KeyByName = BuildKeyMap();
    private static readonly Dictionary<uint, string> CanonicalNameByKey = BuildCanonicalNames();

    public static HotkeyChord Parse(string shortcut)
    {
        if (string.IsNullOrWhiteSpace(shortcut))
            throw new ArgumentException("请输入快捷键。");
        var parts = shortcut.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            throw new ArgumentException("请输入快捷键。");
        uint modifiers = 0;
        foreach (var part in parts.SkipLast(1))
        {
            modifiers |= part.ToLowerInvariant() switch
            {
                "alt" => ModAlt,
                "ctrl" or "control" => ModCtrl,
                "shift" => ModShift,
                "win" or "windows" => ModWin,
                _ => throw new ArgumentException("无法识别快捷键修饰键：" + part)
            };
        }
        var keyName = parts[^1];
        if (!KeyByName.TryGetValue(keyName, out var vk) || vk == 0 || vk > 255)
            throw new ArgumentException("无法识别快捷键：" + shortcut);
        if (modifiers == 0 && !(vk >= 0x70 && vk <= 0x87)) // F1..F24
            throw new ArgumentException("快捷键需要 Ctrl、Alt、Shift 或 Win；F1–F24 可以单独使用。");
        return new(modifiers, vk);
    }

    public static bool TryFormat(uint modifiers, uint vk, out string formatted)
    {
        formatted = "";
        if (vk is 0 or > 255 or 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or >= 0xA0 and <= 0xA5)
            return false; // pure modifier press
        if (!CanonicalNameByKey.TryGetValue(vk, out var name))
            return false;
        if (modifiers == 0 && !(vk >= 0x70 && vk <= 0x87))
            return false;
        var parts = new List<string>(5);
        if ((modifiers & ModCtrl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModWin) != 0) parts.Add("Win");
        parts.Add(name);
        formatted = string.Join("+", parts);
        return true;
    }

    public override string ToString() => TryFormat(Modifiers, Key, out var text) ? text : $"{Modifiers}:{Key}";

    private static Dictionary<string, uint> BuildKeyMap()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'A'; c <= 'Z'; c++) map[c.ToString()] = c;
        for (char c = '0'; c <= '9'; c++)
        {
            map[c.ToString()] = c;
            map["D" + c] = c;
            map["Number" + c] = c;
        }
        for (int i = 1; i <= 24; i++) map["F" + i] = (uint)(0x70 + i - 1);
        for (int i = 0; i <= 9; i++) map["NumPad" + i] = (uint)(0x60 + i);

        void Alias(uint vk, params string[] names)
        {
            foreach (var n in names) map[n] = vk;
        }

        Alias(0x08, "Back", "Backspace");
        Alias(0x09, "Tab");
        Alias(0x0D, "Enter", "Return");
        Alias(0x13, "Pause");
        Alias(0x14, "CapsLock", "Capital");
        Alias(0x1B, "Esc", "Escape");
        Alias(0x20, "Space", "Spacebar");
        Alias(0x21, "PageUp", "Prior", "PgUp");
        Alias(0x22, "PageDown", "Next", "PgDn");
        Alias(0x23, "End");
        Alias(0x24, "Home");
        Alias(0x25, "Left");
        Alias(0x26, "Up");
        Alias(0x27, "Right");
        Alias(0x28, "Down");
        Alias(0x2C, "PrintScreen", "Snapshot");
        Alias(0x2D, "Insert", "Ins");
        Alias(0x2E, "Delete", "Del");
        Alias(0x6A, "Multiply");
        Alias(0x6B, "Add");
        Alias(0x6D, "Subtract");
        Alias(0x6E, "Decimal");
        Alias(0x6F, "Divide");
        Alias(0xBA, ";", "OemSemicolon", "Oem1");
        Alias(0xBB, "=", "Plus", "Oemplus");
        Alias(0xBC, ",", "Comma", "Oemcomma");
        Alias(0xBD, "-", "Minus", "OemMinus");
        Alias(0xBE, ".", "Period", "OemPeriod");
        Alias(0xBF, "/", "Slash", "OemQuestion", "Oem2");
        Alias(0xC0, "`", "Tilde", "Oemtilde", "Oem3");
        Alias(0xDB, "[", "OemOpenBrackets", "Oem4");
        Alias(0xDC, "\\", "Backslash", "OemPipe", "Oem5");
        Alias(0xDD, "]", "OemCloseBrackets", "Oem6");
        Alias(0xDE, "'", "Quote", "OemQuotes", "Oem7");
        return map;
    }

    private static Dictionary<uint, string> BuildCanonicalNames()
    {
        var names = new Dictionary<uint, string>();
        for (char c = 'A'; c <= 'Z'; c++) names[c] = c.ToString();
        for (char c = '0'; c <= '9'; c++) names[c] = c.ToString();
        for (int i = 1; i <= 24; i++) names[(uint)(0x70 + i - 1)] = "F" + i;
        for (int i = 0; i <= 9; i++) names[(uint)(0x60 + i)] = "NumPad" + i;
        names[0x08] = "Backspace";
        names[0x09] = "Tab";
        names[0x0D] = "Enter";
        names[0x13] = "Pause";
        names[0x14] = "CapsLock";
        names[0x1B] = "Esc";
        names[0x20] = "Space";
        names[0x21] = "PageUp";
        names[0x22] = "PageDown";
        names[0x23] = "End";
        names[0x24] = "Home";
        names[0x25] = "Left";
        names[0x26] = "Up";
        names[0x27] = "Right";
        names[0x28] = "Down";
        names[0x2C] = "PrintScreen";
        names[0x2D] = "Insert";
        names[0x2E] = "Delete";
        names[0x6A] = "Multiply";
        names[0x6B] = "Add";
        names[0x6D] = "Subtract";
        names[0x6E] = "Decimal";
        names[0x6F] = "Divide";
        names[0xBA] = ";";
        names[0xBB] = "=";
        names[0xBC] = ",";
        names[0xBD] = "-";
        names[0xBE] = ".";
        names[0xBF] = "/";
        names[0xC0] = "`";
        names[0xDB] = "[";
        names[0xDC] = "\\";
        names[0xDD] = "]";
        names[0xDE] = "'";
        return names;
    }
}

public sealed class HotkeyRegistry : IHotkeyRegistry
{
    private readonly NativeMessageWindow _window = new(new("STools.Hotkeys") { ParentWindow = -3 });
    private readonly Dictionary<string, List<(int Id, HotkeyBinding Binding, HotkeyChord Chord)>> _owners = new();
    private int _nextId = 0x200;
    private int _suspendDepth;

    public IReadOnlyList<HotkeyBinding> Bindings => _owners.Values.SelectMany(x => x.Select(b => b.Binding)).ToArray();
    public event Action<string>? ActionRequested;

    public HotkeyRegistry() => _window.AddHook(Message);
    private bool Preview { get; init; }
    public static HotkeyRegistry CreateForPreview() => new() { Preview = true };

    /// <summary>录制快捷键期间临时挂起全部系统热键，避免按到现有快捷键时直接触发浮窗。</summary>
    public void Suspend()
    {
        if (Preview) return;
        if (++_suspendDepth != 1) return;
        foreach (var list in _owners.Values)
            foreach (var item in list)
                UnregisterHotKey(_window.Handle, item.Id);
    }

    public void Resume()
    {
        if (_suspendDepth <= 0 || --_suspendDepth != 0) return;
        foreach (var (owner, list) in _owners.ToArray())
        {
            var restored = new List<(int Id, HotkeyBinding Binding, HotkeyChord Chord)>();
            foreach (var item in list)
            {
                if (RegisterHotKey(_window.Handle, item.Id, item.Chord.Modifiers | 0x4000, item.Chord.Key))
                    restored.Add(item);
                else
                    Logger.For("Hotkeys").Warn("恢复快捷键失败：" + item.Binding.Shortcut);
            }
            if (restored.Count > 0) _owners[owner] = restored;
            else _owners.Remove(owner);
        }
    }

    /// <summary>在修改快捷键时对所有已配置动作（包括当前未开启的模块）做全局冲突预检。</summary>
    public static HotkeyChord ValidateAcrossAll(
        string actionId,
        string candidateShortcut,
        IEnumerable<(string ActionId, string Label, string Shortcut)> allConfiguredShortcuts)
    {
        var chord = HotkeyChord.Parse(candidateShortcut);
        foreach (var other in allConfiguredShortcuts)
        {
            if (string.Equals(other.ActionId, actionId, StringComparison.Ordinal)) continue;
            if (string.IsNullOrWhiteSpace(other.Shortcut)) continue;
            try
            {
                if (HotkeyChord.Parse(other.Shortcut) == chord)
                    throw new InvalidOperationException($"{chord} 已分配给「{other.Label}」，请更换其他组合键。");
            }
            catch (ArgumentException) { /* Ignore malformed legacy entry in unrelated tool */ }
        }
        return chord;
    }

    public void Replace(string owner, IEnumerable<HotkeyBinding> bindings)
    {
        var desired = bindings.Select(b => (Binding: b, Chord: HotkeyChord.Parse(b.Shortcut))).ToArray();
        var occupied = _owners.Where(x => x.Key != owner).SelectMany(x => x.Value).ToArray();
        if (desired.Select(x => x.Chord).Distinct().Count() != desired.Length)
            throw new InvalidOperationException("本工具的快捷键重复。");
        foreach (var item in desired)
            if (occupied.Any(x => x.Chord == item.Chord))
                throw new InvalidOperationException(item.Binding.Shortcut + " 已由另一个工具使用。");

        // Off-screen rendering needs the same chord validation, without taking any desktop shortcuts.
        if (Preview)
        {
            _owners[owner] = desired.Select(item => (++_nextId, item.Binding, item.Chord)).ToList();
            return;
        }
        var previous = _owners.GetValueOrDefault(owner) ?? new();
        if (_suspendDepth == 0)
            foreach (var item in previous) UnregisterHotKey(_window.Handle, item.Id);
        var registered = new List<(int Id, HotkeyBinding Binding, HotkeyChord Chord)>();
        try
        {
            foreach (var item in desired)
            {
                int id = ++_nextId;
                if (!RegisterHotKey(_window.Handle, id, item.Chord.Modifiers | 0x4000, item.Chord.Key))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), item.Binding.Shortcut + " 已被其他程序占用。");
                if (_suspendDepth > 0) UnregisterHotKey(_window.Handle, id);
                registered.Add((id, item.Binding, item.Chord));
            }
            _owners[owner] = registered;
        }
        catch
        {
            if (_suspendDepth == 0)
            {
                foreach (var item in registered) UnregisterHotKey(_window.Handle, item.Id);
                var restored = new List<(int Id, HotkeyBinding Binding, HotkeyChord Chord)>();
                foreach (var item in previous)
                {
                    if (RegisterHotKey(_window.Handle, item.Id, item.Chord.Modifiers | 0x4000, item.Chord.Key))
                        restored.Add(item);
                    else
                        Logger.For("Hotkeys").Warn("无法恢复快捷键 " + item.Binding.Shortcut);
                }
                if (restored.Count > 0) _owners[owner] = restored;
                else _owners.Remove(owner);
            }
            throw;
        }
    }

    public void Release(string owner)
    {
        if (!_owners.Remove(owner, out var bindings) || Preview) return;
        if (_suspendDepth == 0)
            foreach (var item in bindings) UnregisterHotKey(_window.Handle, item.Id);
    }

    private nint Message(nint h, int m, nint w, nint l, ref bool handled)
    {
        if (m == 0x0312) // WM_HOTKEY
        {
            var match = _owners.Values.SelectMany(x => x).FirstOrDefault(x => x.Id == w.ToInt32());
            if (match.Binding != null)
            {
                handled = true;
                if (match.Binding.Execute is { } execute) execute();
                else ActionRequested?.Invoke(match.Binding.Id);
            }
        }
        return 0;
    }

    public void Dispose()
    {
        foreach (var owner in _owners.Keys.ToArray()) Release(owner);
        _window.Dispose();
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hwnd, int id);
}
