using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using STools.Contracts;
using STools.Platform.Windows;
using static STools.Features.Touchpad.TouchpadNative;

namespace STools.Features.Touchpad;

/// <summary>
/// 在专用线程上用 Raw Input 读取精确式触控板（Usage Page 0x0D / Usage 0x05）的原始 HID 报告，
/// 拼出每一帧的触点交给 <see cref="DragGesture"/>，并用 SendInput 合成鼠标按下、移动、松开。
/// 解析逻辑与 Win-Touchpad 原型一致：只统计 Tip 和 Confidence 都为 1 的触点，支持混合报告模式（一帧分多份报告）。
/// </summary>
internal sealed class TouchpadReader : IDisposable, IDragOutput
{
    private readonly Logger _log;
    private readonly Dictionary<IntPtr, Device> _devices = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private NativeDispatcher? _dispatcher;
    private NativeMessageWindow? _window;
    private DispatchTimer? _timer;
    private Thread? _thread;
    private volatile bool _stopRequested;
    private bool _registered;
    private bool _wtsRegistered;
    private bool _batching;
    private int _batchDx, _batchDy;

    public TouchpadReader(Logger log)
    {
        _log = log;
        Gesture = new DragGesture(this);
    }

    public DragGesture Gesture { get; }

    public void Start()
    {
        if (_thread != null) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _stopRequested = false;
        _thread = new Thread(() =>
        {
            try
            {
                _dispatcher = NativeDispatcher.CurrentDispatcher;
                // 隐藏的顶层窗口：RIDEV_INPUTSINK 需要一个目标窗口，程序不在前台时也能收到输入
                _window = new NativeMessageWindow(new NativeWindowOptions("STools.ThreeFingerDrag") { WindowStyle = 0, Width = 0, Height = 0 });
                _window.AddHook(WndProc);
                var rid = new[]
                {
                    new RAWINPUTDEVICE { UsagePage = PageDigitizer, Usage = UsageTouchPad, Flags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY, Target = _window.Handle },
                };
                if (!RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>()))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取触控板输入");
                }
                _registered = true;
                _wtsRegistered = WTSRegisterSessionNotification(_window.Handle, NOTIFY_FOR_THIS_SESSION);

                // 仅在抬指宽限期启动定时器，空闲时 0Hz 零唤醒
                _timer = new DispatchTimer(TimeSpan.FromMilliseconds(50), DispatchPriority.Input, (_, _) =>
                {
                    Gesture.OnTick(_clock.ElapsedMilliseconds);
                    SyncGraceTimer();
                }, _dispatcher);
                ready.TrySetResult();
                if (!_stopRequested) NativeDispatcher.Run();
            }
            catch (Exception ex)
            {
                _log.Error("触控板线程失败", ex);
                ready.TrySetException(ex);
            }
            finally
            {
                Cleanup();
            }
        })
        { IsBackground = true, Name = "STools.ThreeFingerDrag" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        try { ready.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _stopRequested = true;
        var d = _dispatcher;
        if (d != null && !d.HasShutdownStarted)
        {
            d.BeginInvokeShutdown(DispatchPriority.Send);
        }
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        _dispatcher = null;
    }

    private void Cleanup()
    {
        try
        {
            Gesture.End();
            _timer?.Stop();
            _timer?.Dispose();
            var rid = new[] { new RAWINPUTDEVICE { UsagePage = PageDigitizer, Usage = UsageTouchPad, Flags = RIDEV_REMOVE, Target = IntPtr.Zero } };
            if (_registered) RegisterRawInputDevices(rid, 1, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            _registered = false;
            if (_wtsRegistered && _window != null)
            {
                WTSUnRegisterSessionNotification(_window.Handle);
                _wtsRegistered = false;
            }
            _window?.Dispose();
            _dispatcher?.Dispose();
            foreach (var dev in _devices.Values)
            {
                dev.Dispose();
            }

            _devices.Clear();
        }
        catch (Exception ex) { _log.Error("释放触控板资源失败", ex); }
    }

    /// <summary>在拖动线程上修改参数，避免与手势处理并发。</summary>
    public void Configure(Action<DragGesture> configure) => _dispatcher?.BeginInvoke(() => configure(Gesture));

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        try
        {
            if (msg == WM_INPUT)
            {
                OnRawInput(lParam);
            }
            else if (msg == WM_INPUT_DEVICE_CHANGE && wParam.ToInt32() == GIDC_REMOVAL)
            {
                if (_devices.Remove(lParam, out var dev))
                {
                    dev.Dispose();
                }

                Gesture.End();
                SyncGraceTimer();
            }
            else if ((msg == WM_POWERBROADCAST && wParam.ToInt32() == PBT_APMSUSPEND)
                     || (msg == WM_WTSSESSION_CHANGE && wParam.ToInt32() == WTS_SESSION_LOCK))
            {
                Gesture.End();
                SyncGraceTimer();
            }
        }
        catch (Exception ex)
        {
            _log.Error("处理触控板输入失败", ex);
            Gesture.End();
            SyncGraceTimer();
        }

        return IntPtr.Zero; // WM_INPUT 仍需交给默认窗口过程做清理
    }

    private void OnRawInput(IntPtr rawInput)
    {
        var headerSize = (uint)(8 + IntPtr.Size * 2);
        uint size = 0;
        GetRawInputData(rawInput, RID_INPUT, IntPtr.Zero, ref size, headerSize);
        if (size == 0)
        {
            return;
        }

        var buffer = Marshal.AllocHGlobal((int)size);
        try
        {
            if (GetRawInputData(rawInput, RID_INPUT, buffer, ref size, headerSize) != size
                || (uint)Marshal.ReadInt32(buffer) != RIM_TYPEHID)
            {
                return;
            }

            var hDevice = Marshal.ReadIntPtr(buffer, 8);
            if (!_devices.TryGetValue(hDevice, out var dev))
            {
                dev = Device.Load(hDevice, _log);
                _devices[hDevice] = dev;
            }

            if (!dev.Usable)
            {
                return;
            }

            // RAWHID：dwSizeHid(4) dwCount(4) bRawData[]
            var hid = buffer + (int)headerSize;
            var sizeHid = (uint)Marshal.ReadInt32(hid);
            var count = Marshal.ReadInt32(hid, 4);
            _batching = true;
            _batchDx = 0;
            _batchDy = 0;
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var frame = dev.ProcessReport(hid + 8 + (int)(i * sizeHid), sizeHid);
                    if (frame != null)
                    {
                        Gesture.OnFrame(frame, _clock.ElapsedMilliseconds);
                    }
                }

                FlushBatchMove();
            }
            finally
            {
                _batching = false;
                _batchDx = 0;
                _batchDy = 0;
                SyncGraceTimer();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private void SyncGraceTimer()
    {
        if (_timer == null) return;
        if (Gesture.IsLifted)
        {
            if (!_timer.IsEnabled) _timer.Start();
        }
        else if (_timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    // ───────────── IDragOutput：SendInput ─────────────

    public bool Press()
    {
        FlushBatchMove();
        InputCoordination.SetTouchpadDragging(true);
        if (Send(MOUSEEVENTF_LEFTDOWN, 0, 0)) return true;
        InputCoordination.SetTouchpadDragging(false);
        _log.Warn($"三指拖动按下左键被系统拦截（错误码 {Marshal.GetLastWin32Error()}），已取消本次拖动。");
        return false;
    }

    public void Release()
    {
        try
        {
            FlushBatchMove();
            if (!Send(MOUSEEVENTF_LEFTUP, 0, 0) && !Send(MOUSEEVENTF_LEFTUP, 0, 0))
                _log.Warn($"三指拖动释放左键被系统拦截（错误码 {Marshal.GetLastWin32Error()}）。");
        }
        finally
        {
            InputCoordination.SetTouchpadDragging(false);
        }
    }

    /// <summary>用虚拟桌面绝对坐标移动，不受系统“指针速度 / 提高指针精确度”设置影响（MOUSEINPUT 文档）。</summary>
    public void Move(int dx, int dy)
    {
        if (_batching)
        {
            _batchDx += dx;
            _batchDy += dy;
            return;
        }

        SendMoveAbsolute(dx, dy);
    }

    private void FlushBatchMove()
    {
        if (_batchDx == 0 && _batchDy == 0) return;
        var dx = _batchDx;
        var dy = _batchDy;
        _batchDx = 0;
        _batchDy = 0;
        SendMoveAbsolute(dx, dy);
    }

    private static void SendMoveAbsolute(int dx, int dy)
    {
        if (!GetCursorPos(out var pt))
        {
            return;
        }

        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        if (vw <= 1 || vh <= 1)
        {
            return;
        }

        var x = Math.Clamp(pt.X + dx, vx, vx + vw - 1);
        var y = Math.Clamp(pt.Y + dy, vy, vy + vh - 1);
        var absX = Math.Clamp((int)Math.Floor(((x - vx) + 0.5) * 65536.0 / vw), 0, 65535);
        var absY = Math.Clamp((int)Math.Floor(((y - vy) + 0.5) * 65536.0 / vh), 0, 65535);
        Send(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, absX, absY);
    }

    private static bool Send(uint flags, int dx, int dy)
    {
        var input = new[] { new INPUT { type = INPUT_MOUSE, mi = new MOUSEINPUT { dwFlags = flags, dx = dx, dy = dy, dwExtraInfo = (nint)InputCoordination.TouchpadMarker } } };
        return SendInput(1, input, Marshal.SizeOf<INPUT>()) == 1;
    }

    /// <summary>一个触控板设备：预解析数据、每个手指槽位的坐标换算，以及跨报告拼帧的状态。</summary>
    private sealed class Device : IDisposable
    {
        private readonly List<Finger> _fingers = new();
        private readonly List<Contact> _frame = new();
        private IntPtr _preparsed;
        private uint _expected;
        private uint _received;

        public bool Usable => _fingers.Count > 0;

        public static Device Load(IntPtr handle, Logger log)
        {
            var dev = new Device();
            uint size = 0;
            if (GetRawInputDeviceInfoW(handle, RIDI_PREPARSEDDATA, IntPtr.Zero, ref size) != 0 || size == 0)
            {
                return dev;
            }

            dev._preparsed = Marshal.AllocHGlobal((int)size);
            if (GetRawInputDeviceInfoW(handle, RIDI_PREPARSEDDATA, dev._preparsed, ref size) == uint.MaxValue)
            {
                dev.Dispose();
                return dev;
            }

            var caps = new byte[CapsSize];
            if (HidP_GetCaps(dev._preparsed, caps) != HIDP_STATUS_SUCCESS || U16(caps, 2) != PageDigitizer || U16(caps, 0) != UsageTouchPad)
            {
                dev.Dispose();
                return dev;
            }

            var count = U16(caps, 48);
            var values = new byte[count * ValueCapsSize];
            if (HidP_GetValueCaps(HidP_Input, values, ref count, dev._preparsed) != HIDP_STATUS_SUCCESS)
            {
                dev.Dispose();
                return dev;
            }

            var byLink = new SortedDictionary<ushort, Finger>();
            for (var i = 0; i < count; i++)
            {
                var o = i * ValueCapsSize;
                if (U16(values, o) != PageGenericDesktop)
                {
                    continue;
                }

                var link = U16(values, o + 6);
                var isRange = values[o + 12] != 0;
                var usageMin = U16(values, o + 56); // 联合体第一个字段：UsageMin 或 Usage
                var usageMax = isRange ? U16(values, o + 58) : usageMin;
                if (!byLink.TryGetValue(link, out var f))
                {
                    f = new Finger { Link = link };
                    byLink[link] = f;
                }

                var axis = Axis.From(values, o);
                if (usageMin <= UsageX && UsageX <= usageMax)
                {
                    f.X = axis;
                }
                if (usageMin <= UsageY && UsageY <= usageMax)
                {
                    f.Y = axis;
                }
            }

            foreach (var f in byLink.Values)
            {
                if (f.X != null && f.Y != null)
                {
                    dev._fingers.Add(f);
                }
            }

            if (!dev.Usable)
            {
                dev.Dispose();
                return dev;
            }

            log.Info($"检测到精确式触控板：{dev._fingers.Count} 个手指槽位，X 方向 {dev._fingers[0].X!.MmPerUnit:0.0000} mm/单位");
            return dev;
        }

        /// <summary>处理一份报告；凑齐一帧时返回该帧的有效触点。</summary>
        public List<Contact>? ProcessReport(IntPtr report, uint length)
        {
            if (HidP_GetUsageValue(HidP_Input, PageDigitizer, 0, UsageContactCount, out var contactCount, _preparsed, report, length) != HIDP_STATUS_SUCCESS)
            {
                return null; // 不是触点报告（其他报告 ID）
            }

            // 混合报告模式：首份报告的 Contact Count 是总数，后续报告为 0
            if (contactCount > 0)
            {
                _expected = contactCount;
                _received = 0;
                _frame.Clear();
            }
            else if (_expected == 0)
            {
                // 固件显式上报 0 触点（全指抬离）：立即返回空帧触发抬指，不再苦等下一帧
                return new List<Contact>();
            }

            var pressed = new ushort[16];
            foreach (var f in _fingers)
            {
                if (_received >= _expected)
                {
                    break;
                }

                _received++;
                uint n = 16;
                bool tip = false, confident = false;
                if (HidP_GetUsages(HidP_Input, PageDigitizer, f.Link, pressed, ref n, _preparsed, report, length) == HIDP_STATUS_SUCCESS)
                {
                    for (var i = 0; i < n; i++)
                    {
                        tip |= pressed[i] == UsageTipSwitch;
                        confident |= pressed[i] == UsageConfidence;
                    }
                }

                if (!tip || !confident)
                {
                    continue;
                }

                HidP_GetUsageValue(HidP_Input, PageDigitizer, f.Link, UsageContactId, out var id, _preparsed, report, length);
                if (HidP_GetUsageValue(HidP_Input, PageGenericDesktop, f.Link, UsageX, out var x, _preparsed, report, length) != HIDP_STATUS_SUCCESS
                    || HidP_GetUsageValue(HidP_Input, PageGenericDesktop, f.Link, UsageY, out var y, _preparsed, report, length) != HIDP_STATUS_SUCCESS)
                {
                    continue;
                }

                _frame.Add(new Contact(id, ((int)x - f.X!.LogicalMin) * f.X.MmPerUnit, ((int)y - f.Y!.LogicalMin) * f.Y.MmPerUnit));
            }

            if (_received < _expected)
            {
                return null;
            }

            _expected = 0;
            return new List<Contact>(_frame);
        }

        public void Dispose()
        {
            if (_preparsed != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(_preparsed);
                _preparsed = IntPtr.Zero;
            }
        }
    }

    private sealed class Finger
    {
        public ushort Link;
        public Axis? X;
        public Axis? Y;
    }

    private sealed class Axis
    {
        public int LogicalMin;
        public double MmPerUnit;

        /// <summary>按 HID 描述符的逻辑/物理范围和单位换算成毫米；缺物理范围时按规范最低 300 DPI 估算。</summary>
        public static Axis From(byte[] v, int o)
        {
            var unitsExp = I32(v, o + 32);
            var units = I32(v, o + 36);
            int logicalMin = I32(v, o + 40), logicalMax = I32(v, o + 44), physicalMin = I32(v, o + 48), physicalMax = I32(v, o + 52);
            var exp = unitsExp & 0xF;
            if (exp > 7)
            {
                exp -= 16;
            }

            var unitMm = units switch
            {
                0x11 => 10.0, // SI 线性，厘米
                0x13 => 25.4, // 英制线性，英寸
                _ => 0.0,
            };
            double logical = (double)logicalMax - logicalMin, physical = (double)physicalMax - physicalMin;
            var mm = logical > 0 && physical > 0 && unitMm > 0 ? physical * unitMm * Math.Pow(10, exp) / logical : 25.4 / 300.0;
            return new Axis { LogicalMin = logicalMin, MmPerUnit = mm };
        }
    }
}
