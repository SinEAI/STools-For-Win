using System;
using System.Runtime.InteropServices;

namespace STools.Features.Touchpad;

/// <summary>
/// Raw Input 与 HID 解析（hid.dll 的 HidP_*）声明，见 Microsoft Learn：Raw Input、RAWINPUTDEVICE、
/// GetRawInputDeviceInfo(RIDI_PREPARSEDDATA)、HidP_GetCaps / HidP_GetValueCaps / HidP_GetUsageValue / HidP_GetUsages。
/// 结构体按字节偏移读取，避免在 C# 里重写 HIDP_CAPS / HIDP_VALUE_CAPS 的联合体布局出错。
/// </summary>
internal static class TouchpadNative
{
    public const ushort PageGenericDesktop = 0x01;
    public const ushort PageDigitizer = 0x0D;
    public const ushort UsageTouchPad = 0x05;
    public const ushort UsageX = 0x30;
    public const ushort UsageY = 0x31;
    public const ushort UsageTipSwitch = 0x42;
    public const ushort UsageConfidence = 0x47;
    public const ushort UsageContactId = 0x51;
    public const ushort UsageContactCount = 0x54;

    public const int WM_INPUT = 0x00FF;
    public const int WM_INPUT_DEVICE_CHANGE = 0x00FE;
    public const int WM_POWERBROADCAST = 0x0218;
    public const int PBT_APMSUSPEND = 0x0004;
    public const int WM_WTSSESSION_CHANGE = 0x02B1;
    public const int WTS_SESSION_LOCK = 0x7;
    public const uint NOTIFY_FOR_THIS_SESSION = 0;
    public const int GIDC_REMOVAL = 2;
    public const uint RIDEV_INPUTSINK = 0x00000100;
    public const uint RIDEV_DEVNOTIFY = 0x00002000;
    public const uint RIDEV_REMOVE = 0x00000001;
    public const uint RID_INPUT = 0x10000003;
    public const uint RIDI_PREPARSEDDATA = 0x20000005;
    public const uint RIDI_DEVICEINFO = 0x2000000B;
    public const uint RIM_TYPEHID = 2;
    public const int HIDP_STATUS_SUCCESS = 0x00110000;
    public const int HidP_Input = 0;

    public const uint INPUT_MOUSE = 0;
    public const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000, MOUSEEVENTF_VIRTUALDESK = 0x4000;

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTDEVICE
    {
        public ushort UsagePage;
        public ushort Usage;
        public uint Flags;
        public IntPtr Target;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RAWINPUTDEVICELIST
    {
        public IntPtr Device;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;

        // KEYBDINPUT/HARDWAREINPUT 比 MOUSEINPUT 小，这里只用鼠标输入
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    public static extern uint GetRawInputData(IntPtr rawInput, uint command, IntPtr data, ref uint size, uint headerSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern uint GetRawInputDeviceInfoW(IntPtr device, uint command, IntPtr data, ref uint size);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint GetRawInputDeviceList([Out] RAWINPUTDEVICELIST[]? list, ref uint count, uint size);

    [DllImport("hid.dll")]
    public static extern int HidP_GetCaps(IntPtr preparsed, byte[] caps);

    [DllImport("hid.dll")]
    public static extern int HidP_GetValueCaps(int reportType, byte[] valueCaps, ref ushort length, IntPtr preparsed);

    [DllImport("hid.dll")]
    public static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        out uint value, IntPtr preparsed, IntPtr report, uint reportLength);

    [DllImport("hid.dll")]
    public static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection, [Out] ushort[] usages,
        ref uint usageLength, IntPtr preparsed, IntPtr report, uint reportLength);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("wtsapi32.dll")]
    public static extern bool WTSRegisterSessionNotification(IntPtr hWnd, uint dwFlags);

    [DllImport("wtsapi32.dll")]
    public static extern bool WTSUnRegisterSessionNotification(IntPtr hWnd);

    /// <summary>HIDP_CAPS 共 64 字节：Usage@0、UsagePage@2、NumberInputValueCaps@48。</summary>
    public const int CapsSize = 64;

    /// <summary>HIDP_VALUE_CAPS 共 72 字节。</summary>
    public const int ValueCapsSize = 72;

    public static ushort U16(byte[] b, int offset) => BitConverter.ToUInt16(b, offset);

    public static int I32(byte[] b, int offset) => BitConverter.ToInt32(b, offset);

    /// <summary>当前系统里有几个精确式触控板（Usage Page 0x0D / Usage 0x05 的 HID 集合）。</summary>
    public static int CountPrecisionTouchpads()
    {
        uint count = 0;
        var size = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
        if (GetRawInputDeviceList(null, ref count, size) != 0 || count == 0)
        {
            return 0;
        }

        var list = new RAWINPUTDEVICELIST[count];
        if (GetRawInputDeviceList(list, ref count, size) == uint.MaxValue)
        {
            return 0;
        }

        var found = 0;
        foreach (var d in list)
        {
            if (d.Type != RIM_TYPEHID)
            {
                continue;
            }

            // RID_DEVICE_INFO：cbSize(4) dwType(4) 之后的 hid 段：VendorId(4) ProductId(4) Version(4) UsagePage(2) Usage(2)
            uint infoSize = 32;
            var info = Marshal.AllocHGlobal(32);
            try
            {
                Marshal.WriteInt32(info, 32);
                if (GetRawInputDeviceInfoW(d.Device, RIDI_DEVICEINFO, info, ref infoSize) != uint.MaxValue
                    && (ushort)Marshal.ReadInt16(info, 20) == PageDigitizer && (ushort)Marshal.ReadInt16(info, 22) == UsageTouchPad)
                {
                    found++;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }
        }

        return found;
    }
}
