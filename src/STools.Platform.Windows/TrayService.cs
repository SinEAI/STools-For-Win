using System.Runtime.InteropServices;

namespace STools.Platform.Windows;

public enum TrayNotificationKind
{
    Info = 1,
    Warning = 2,
    Error = 3
}

public sealed record TrayMenuEntry(string? Label, Action? Execute = null, string? Hint = null);

/// <summary>纯 Win32 托盘服务（零 WinForms 依赖），支持动态悬停进度提示、分级系统通知与点击直达、Explorer 重启自愈及电源唤醒监听。</summary>
public sealed class TrayService : IDisposable
{
    private const int CallbackMessage = 0x8024;
    private const int WM_ENDSESSION = 0x0016;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_TIMER = 0x0113;
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private const nint RetryTimerId = 1;
    private const nint DisplayDebounceTimerId = 2;
    private static readonly Guid GuidConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;
    private const int NIN_BALLOONHIDE = 0x0403;
    private const int NIN_BALLOONTIMEOUT = 0x0404;
    private const int NIN_BALLOONUSERCLICK = 0x0405;

    private const uint NIF_MESSAGE = 0x01;
    private const uint NIF_ICON = 0x02;
    private const uint NIF_TIP = 0x04;
    private const uint NIF_INFO = 0x10;
    private const uint NIM_ADD = 0x00;
    private const uint NIM_MODIFY = 0x01;
    private const uint NIM_DELETE = 0x02;
    private const uint NIIF_INFO = 0x01;
    private const uint NIIF_WARNING = 0x02;
    private const uint NIIF_ERROR = 0x03;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x0010;
    private const uint LR_DEFAULTSIZE = 0x0040;
    private const uint MF_STRING = 0x0000;
    private const uint MF_SEPARATOR = 0x0800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;

    private static readonly uint TaskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

    private readonly NativeMessageWindow _window;
    private readonly Action _showMain;
    private readonly Func<IReadOnlyList<TrayMenuEntry>> _buildMenu;
    private readonly Action<int, int, IReadOnlyList<TrayMenuEntry>>? _customMenuPresenter;
    private readonly Action? _onSystemResume;
    private readonly Action? _onRestartManagerExit;
    private readonly Action? _onDisplayChanged;
    private readonly nint _iconHandle;
    private readonly bool _ownsIcon;
    private nint _displayPowerNotify;
    private string _tooltip = "STools · SinE";
    private Action? _pendingBalloonClick;
    private int _addRetries;
    private bool _added;
    private bool _disposed;
    private bool _exitRequested;
    private long _lastShowMainTick;
    private long _lastMenuTick;
    private int _consoleDisplayState = -1;

    public TrayService(
        Action showMain,
        Func<IReadOnlyList<TrayMenuEntry>> buildMenu,
        Action? onSystemResume = null,
        Action? onRestartManagerExit = null,
        Action? onDisplayChanged = null,
        Action<int, int, IReadOnlyList<TrayMenuEntry>>? customMenuPresenter = null)
    {
        _showMain = showMain;
        _buildMenu = buildMenu;
        _customMenuPresenter = customMenuPresenter;
        _onSystemResume = onSystemResume;
        _onRestartManagerExit = onRestartManagerExit;
        _onDisplayChanged = onDisplayChanged;

        // Top-level invisible window (ParentWindow = 0) so TaskbarCreated broadcasts, WM_DISPLAYCHANGE, and WM_ENDSESSION reach it.
        _window = new NativeMessageWindow(new("STools.TrayHost") { ParentWindow = 0 });
        _window.AddHook(OnWindowMessage);
        var displayGuid = GuidConsoleDisplayState;
        _displayPowerNotify = RegisterPowerSettingNotification(_window.Handle, ref displayGuid, 0);

        var iconPath = Path.Combine(AppContext.BaseDirectory, "STools.ico");
        if (File.Exists(iconPath))
        {
            _iconHandle = LoadImage(0, iconPath, IMAGE_ICON, 0, 0, LR_LOADFROMFILE | LR_DEFAULTSIZE);
            _ownsIcon = _iconHandle != 0;
        }
        if (_iconHandle == 0)
        {
            _iconHandle = LoadIcon(0, (nint)32512); // IDI_APPLICATION
        }

        AddOrRestoreIcon();
    }

    public void SetTooltip(string text)
    {
        if (_disposed) return;
        var next = Truncate(string.IsNullOrWhiteSpace(text) ? "STools · SinE" : text, 126);
        if (next == _tooltip) return;
        _tooltip = next;
        if (!_added) return;
        var data = CreateData();
        data.uFlags = NIF_TIP;
        data.szTip = _tooltip;
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    public void Notify(
        string title,
        string message,
        TrayNotificationKind kind = TrayNotificationKind.Info,
        Action? onBalloonClick = null)
    {
        if (_disposed || !_added) return;
        // Do not clobber an active clickable toast action unless the new toast itself replaces it
        if (onBalloonClick != null) _pendingBalloonClick = onBalloonClick;
        string body = string.IsNullOrWhiteSpace(message) ? (string.IsNullOrWhiteSpace(title) ? "STools" : title) : message;
        var data = CreateData();
        data.uFlags = NIF_INFO;
        data.dwInfoFlags = kind switch
        {
            TrayNotificationKind.Warning => NIIF_WARNING,
            TrayNotificationKind.Error => NIIF_ERROR,
            _ => NIIF_INFO
        };
        data.szInfoTitle = Truncate(title, 60);
        data.szInfo = Truncate(body, 250);
        Shell_NotifyIcon(NIM_MODIFY, ref data);
    }

    private void AddOrRestoreIcon()
    {
        if (_disposed || _window.Handle == 0) return;
        var data = CreateData();
        data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        data.uCallbackMessage = CallbackMessage;
        data.hIcon = _iconHandle;
        data.szTip = _tooltip;
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
        if (_added)
        {
            _addRetries = 0;
            KillTimer(_window.Handle, RetryTimerId);
        }
        else if (_addRetries < 20)
        {
            _addRetries++;
            SetTimer(_window.Handle, RetryTimerId, 1000, 0);
        }
    }

    private NotifyIconData CreateData() => new()
    {
        cbSize = Marshal.SizeOf<NotifyIconData>(),
        hWnd = _window.Handle,
        uID = 1,
        szTip = "",
        szInfo = "",
        szInfoTitle = ""
    };

    private nint OnWindowMessage(nint hwnd, int msg, nint wp, nint lp, ref bool handled)
    {
        if (TaskbarCreatedMessage != 0 && (uint)msg == TaskbarCreatedMessage)
        {
            _addRetries = 0;
            AddOrRestoreIcon();
            handled = true;
            return 0;
        }

        if (msg == WM_TIMER)
        {
            if (wp == RetryTimerId)
            {
                AddOrRestoreIcon();
                handled = true;
                return 0;
            }
            if (wp == DisplayDebounceTimerId)
            {
                KillTimer(hwnd, DisplayDebounceTimerId);
                _onDisplayChanged?.Invoke();
                handled = true;
                return 0;
            }
        }

        if (msg == WM_DISPLAYCHANGE)
        {
            SetTimer(hwnd, DisplayDebounceTimerId, 900, 0);
            return 0;
        }

        if (msg == WM_POWERBROADCAST)
        {
            int ev = wp.ToInt32();
            if (ev == PBT_APMRESUMEAUTOMATIC)
            {
                _onSystemResume?.Invoke();
                return 0;
            }
            if (ev == PBT_POWERSETTINGCHANGE && lp != 0)
            {
                var setting = Marshal.PtrToStructure<PowerBroadcastSetting>(lp);
                if (setting.PowerSetting == GuidConsoleDisplayState && setting.DataLength >= 4)
                {
                    int nextState = Marshal.ReadInt32(lp + 20);
                    int prevState = _consoleDisplayState;
                    _consoleDisplayState = nextState;
                    // RegisterPowerSettingNotification immediately delivers the initial state (=1);
                    // only trigger a display refresh when transitioning back to On from Off/Dimmed.
                    if (nextState == 1 && prevState != -1 && prevState != 1)
                        SetTimer(hwnd, DisplayDebounceTimerId, 1500, 0);
                }
                return 0;
            }
        }

        if (!_exitRequested && msg == WM_ENDSESSION && wp != 0)
        {
            _exitRequested = true;
            _onRestartManagerExit?.Invoke();
            return 0;
        }

        if (msg == CallbackMessage)
        {
            int ev = (int)(lp.ToInt64() & 0xFFFF);
            if (ev == NIN_BALLOONUSERCLICK)
            {
                handled = true;
                var clickAction = Interlocked.Exchange(ref _pendingBalloonClick, null);
                clickAction?.Invoke();
            }
            else if (ev is NIN_BALLOONTIMEOUT or NIN_BALLOONHIDE)
            {
                handled = true;
                Interlocked.Exchange(ref _pendingBalloonClick, null);
            }
            else if (ev == WM_LBUTTONDBLCLK || ev == WM_LBUTTONUP)
            {
                handled = true;
                long now = Environment.TickCount64;
                if (now - _lastShowMainTick >= 300)
                {
                    _lastShowMainTick = now;
                    _showMain();
                }
            }
            else if (ev is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                handled = true;
                ShowPopupMenu();
            }
        }
        return 0;
    }

    private void ShowPopupMenu()
    {
        long now = Environment.TickCount64;
        if (now - _lastMenuTick < 120) return;
        _lastMenuTick = now;

        var entries = _buildMenu();
        if (entries.Count == 0) return;

        if (_customMenuPresenter != null)
        {
            GetCursorPos(out var curPt);
            _customMenuPresenter(curPt.X, curPt.Y, entries);
            return;
        }

        nint menu = CreatePopupMenu();
        if (menu == 0) return;
        try
        {
            var actions = new Dictionary<int, Action>();
            int id = 1;
            foreach (var entry in entries)
            {
                if (entry.Label == null)
                {
                    AppendMenu(menu, MF_SEPARATOR, 0, null);
                }
                else
                {
                    int currentId = id++;
                    if (entry.Execute != null) actions[currentId] = entry.Execute;
                    AppendMenu(menu, MF_STRING, (nuint)currentId, entry.Label.Replace("&", "&&"));
                }
            }

            GetCursorPos(out var pt);
            SetForegroundWindow(_window.Handle);
            int selected = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, pt.X, pt.Y, _window.Handle, 0);
            if (_disposed) return;
            if (_window.Handle != 0) PostMessage(_window.Handle, 0, 0, 0); // Required by Win32 to dismiss menu cleanly
            if (selected > 0 && actions.TryGetValue(selected, out var callback))
            {
                callback();
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= max ? value : value[..max];
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pendingBalloonClick = null;
        EndMenu();
        if (_window.Handle != 0)
        {
            KillTimer(_window.Handle, RetryTimerId);
            KillTimer(_window.Handle, DisplayDebounceTimerId);
        }
        if (_displayPowerNotify != 0)
        {
            UnregisterPowerSettingNotification(_displayPowerNotify);
            _displayPowerNotify = 0;
        }
        if (_added)
        {
            var data = CreateData();
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
        _window.Dispose();
        if (_ownsIcon && _iconHandle != 0) DestroyIcon(_iconHandle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public int cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerBroadcastSetting
    {
        public Guid PowerSetting;
        public uint DataLength;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern nint LoadIcon(nint hInstance, nint iconName);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint idNewItem, string? newItem);
    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, nint tpmParams);
    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")]
    private static extern bool EndMenu();
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint pt);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint hwnd, uint msg, nint wp, nint lp);
    [DllImport("user32.dll")]
    private static extern nuint SetTimer(nint hwnd, nint id, uint elapseMs, nint timerProc);
    [DllImport("user32.dll")]
    private static extern bool KillTimer(nint hwnd, nint id);
    [DllImport("user32.dll")]
    private static extern nint RegisterPowerSettingNotification(nint recipient, ref Guid powerSettingGuid, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnregisterPowerSettingNotification(nint handle);
}
