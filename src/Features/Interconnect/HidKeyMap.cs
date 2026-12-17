namespace STools.Features.Interconnect;

/// <summary>Bidirectional mapping between Windows Virtual-Key codes and standard USB HID Usage Page 0x07.</summary>
public static class HidKeyMap
{
    private static readonly Dictionary<ushort, ushort> VkToHidMap = new();
    private static readonly Dictionary<ushort, ushort> HidToVkMap = new();

    static HidKeyMap()
    {
        // A..Z -> 0x04..0x1D
        for (int i = 0; i < 26; i++) Bind((ushort)('A' + i), (ushort)(0x04 + i));
        // 1..9 -> 0x1E..0x26, 0 -> 0x27
        for (int i = 1; i <= 9; i++) Bind((ushort)('0' + i), (ushort)(0x1E + i - 1));
        Bind('0', 0x27);
        // F1..F12 -> 0x3A..0x45, F13..F24 -> 0x68..0x73
        for (int i = 0; i < 12; i++) Bind((ushort)(0x70 + i), (ushort)(0x3A + i));
        for (int i = 0; i < 12; i++) Bind((ushort)(0x7C + i), (ushort)(0x68 + i));

        Bind(0x0D, 0x28); // Enter
        Bind(0x1B, 0x29); // Escape
        Bind(0x08, 0x2A); // Backspace
        Bind(0x09, 0x2B); // Tab
        Bind(0x20, 0x2C); // Space
        Bind(0xBD, 0x2D); // -
        Bind(0xBB, 0x2E); // =
        Bind(0xDB, 0x2F); // [
        Bind(0xDD, 0x30); // ]
        Bind(0xDC, 0x31); // \
        Bind(0xBA, 0x33); // ;
        Bind(0xDE, 0x34); // '
        Bind(0xC0, 0x35); // `
        Bind(0xBC, 0x36); // ,
        Bind(0xBE, 0x37); // .
        Bind(0xBF, 0x38); // /
        Bind(0x14, 0x39); // CapsLock

        Bind(0x2C, 0x46); // PrintScreen
        Bind(0x91, 0x47); // ScrollLock
        Bind(0x13, 0x48); // Pause
        Bind(0x2D, 0x49); // Insert
        Bind(0x24, 0x4A); // Home
        Bind(0x21, 0x4B); // PageUp
        Bind(0x2E, 0x4C); // Delete
        Bind(0x23, 0x4D); // End
        Bind(0x22, 0x4E); // PageDown
        Bind(0x27, 0x4F); // Right
        Bind(0x25, 0x50); // Left
        Bind(0x28, 0x51); // Down
        Bind(0x26, 0x52); // Up

        // NumPad & Application/Menu key
        Bind(0x90, 0x53); // NumLock
        Bind(0x6F, 0x54); // Keypad /
        Bind(0x6A, 0x55); // Keypad *
        Bind(0x6D, 0x56); // Keypad -
        Bind(0x6B, 0x57); // Keypad +
        for (int i = 1; i <= 9; i++) Bind((ushort)(0x60 + i), (ushort)(0x58 + i)); // Keypad 1..9 -> 0x59..0x61
        Bind(0x60, 0x62); // Keypad 0
        Bind(0x6E, 0x63); // Keypad .
        Bind(0x5D, 0x65); // Apps / Context Menu

        // Modifiers (Left & Right)
        Bind(0xA2, 0xE0); // Left Ctrl
        Bind(0xA0, 0xE1); // Left Shift
        Bind(0xA4, 0xE2); // Left Alt
        Bind(0x5B, 0xE3); // Left Win / macOS Left Cmd
        Bind(0xA3, 0xE4); // Right Ctrl
        Bind(0xA1, 0xE5); // Right Shift
        Bind(0xA5, 0xE6); // Right Alt
        Bind(0x5C, 0xE7); // Right Win / macOS Right Cmd

        // Generic modifier fallbacks -> Left
        VkToHidMap.TryAdd(0x11, 0xE0);
        VkToHidMap.TryAdd(0x10, 0xE1);
        VkToHidMap.TryAdd(0x12, 0xE2);
    }

    private static void Bind(ushort vk, ushort hid)
    {
        VkToHidMap[vk] = hid;
        HidToVkMap[hid] = vk;
    }

    public static ushort VkToHid(ushort vk, bool extended = false)
    {
        if (vk == 0x0D && extended) return 0x58; // Keypad Enter
        return VkToHidMap.GetValueOrDefault(vk, (ushort)0);
    }

    public static ushort HidToVk(ushort hid) => HidToVk(hid, out _);

    public static ushort HidToVk(ushort hid, out bool extended)
    {
        if (hid == 0x58) // Keypad Enter
        {
            extended = true;
            return 0x0D;
        }
        ushort vk = HidToVkMap.GetValueOrDefault(hid, (ushort)0);
        extended = IsExtendedVk(vk);
        return vk;
    }

    public static bool IsExtendedVk(ushort vk) =>
        vk is 0xA3 or 0xA5 or 0x5B or 0x5C or 0x5D or 0x2C or 0x6F or 0x90
            or 0x2D or 0x2E or 0x24 or 0x23 or 0x21 or 0x22 or 0x25 or 0x26 or 0x27 or 0x28;
}
