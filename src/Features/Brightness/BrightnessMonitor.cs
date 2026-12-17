using System;
using System.Threading;
using System.Threading.Tasks;
using STools.Contracts;
using STools.Platform.Windows;
using static STools.Features.Brightness.NativeMethods;

namespace STools.Features.Brightness;

public enum BrightnessMethod
{
    /// <summary>不支持调节（例如显示器关闭了 DDC/CI，或通过不传 DDC 的转接线连接）。</summary>
    None,

    /// <summary>笔记本/一体机内屏：WMI root\WMI 的 WmiMonitorBrightness / WmiMonitorBrightnessMethods。</summary>
    Wmi,

    /// <summary>外接显示器：DDC/CI（dxva2 Monitor Configuration API，VCP 0x10）。</summary>
    Ddc,
}

/// <summary>一台可调亮度的显示器。所有硬件读写都可能较慢（DDC/CI 单次约 40–100ms），只在后台线程调用。</summary>
public sealed class BrightnessMonitor : IDisposable
{
    private static readonly Logger Log = Logger.For("Brightness");

    private readonly object _ioLock = new();
    private IntPtr _physical;
    private uint _ddcMin;
    private uint _ddcMax = 100;
    private bool _useHighLevelApi;
    private int _pending = -1;
    private int _brightness;
    private int _targetBrightness;
    private int _pumpRunning;
    private long _lastWmiSyncTick;

    internal BrightnessMonitor(string id, string name, string gdiDevice, string? stableKey = null)
    {
        Id = id;
        Name = name;
        GdiDevice = gdiDevice;
        Key = string.IsNullOrWhiteSpace(stableKey) ? $"{name}|{id}" : stableKey;
    }

    public string Id { get; }

    /// <summary>用于记住亮度的键：优先使用稳定的显示器设备路径，回退到名称 + 设备名。</summary>
    public string Key { get; }

    internal string LegacyKey => $"{Name}|{Id}";

    internal long LastWmiSyncTick => Interlocked.Read(ref _lastWmiSyncTick);

    public string Name { get; }

    /// <summary>\\.\DISPLAY1 之类的 GDI 设备名；WMI 未匹配到显示器时为空。</summary>
    public string GdiDevice { get; }

    public BrightnessMethod Method { get; private set; }

    /// <summary>最近一次成功写入（或读取）的亮度。</summary>
    public int Brightness
    {
        get => Volatile.Read(ref _brightness);
        private set
        {
            Volatile.Write(ref _brightness, value);
            Volatile.Write(ref _targetBrightness, value);
        }
    }

    /// <summary>最近一次请求的亮度（可能尚未写入硬件），连续调节时以此为基准。</summary>
    public int TargetBrightness
    {
        get => Volatile.Read(ref _targetBrightness);
        private set => Volatile.Write(ref _targetBrightness, value);
    }

    internal Func<int, bool>? WriteOverride { get; init; }

    public string? WmiInstanceName { get; private set; }

    public bool IsSupported => Method != BrightnessMethod.None;

    /// <summary>显示器可写入但读不出当前亮度，界面上的数值是估计值。</summary>
    public bool ValueUnknown { get; private set; }

    public string MethodText => Method switch
    {
        BrightnessMethod.Wmi => "内置屏幕 · WMI",
        BrightnessMethod.Ddc when ValueUnknown => "外接显示器 · DDC/CI（读不到当前亮度，拖动滑块即可设置）",
        BrightnessMethod.Ddc => "外接显示器 · DDC/CI",
        _ => "不支持亮度调节（请在显示器菜单中开启 DDC/CI）",
    };

    /// <summary>设置完成后在后台线程触发，参数为实际写入的亮度。</summary>
    public event Action<BrightnessMonitor>? BrightnessChanged;

    /// <summary>硬件写入失败且目标亮度回滚到上次已确认值时在后台线程触发。</summary>
    public event Action<BrightnessMonitor>? WriteFailed;

    /// <summary>DDC 物理显示器句柄失效（如休眠唤醒或热插拔后）时在后台线程触发。</summary>
    public event Action<BrightnessMonitor>? HandleInvalidated;

    internal void UseWmi(string instanceName, int current)
    {
        Method = BrightnessMethod.Wmi;
        WmiInstanceName = instanceName;
        Brightness = Math.Clamp(current, 0, 100);
        Interlocked.Exchange(ref _lastWmiSyncTick, Environment.TickCount64);
    }

    /// <summary>重新读取 WMI 当前亮度（用于同步 Fn 键或系统滑块的外部改动）。</summary>
    internal bool TryRefreshWmiBrightness()
    {
        if (Method != BrightnessMethod.Wmi || string.IsNullOrEmpty(WmiInstanceName))
        {
            return false;
        }

        if (Volatile.Read(ref _pending) >= 0 || Volatile.Read(ref _pumpRunning) != 0)
        {
            return false;
        }

        lock (_ioLock)
        {
            if (Method != BrightnessMethod.Wmi || string.IsNullOrEmpty(WmiInstanceName))
            {
                return false;
            }

            try
            {
                if (BrightnessWmi.ReadActive().TryGetValue(WmiInstanceName, out var current))
                {
                    current = Math.Clamp(current, 0, 100);
                    Interlocked.Exchange(ref _lastWmiSyncTick, Environment.TickCount64);
                    if (Volatile.Read(ref _pending) >= 0) return false;

                    var changed = _brightness != current || TargetBrightness != current;
                    Brightness = current;
                    return changed;
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"读取 WMI 当前亮度失败（{Name}）", ex);
            }
        }

        return false;
    }

    /// <summary>尝试通过 DDC/CI 读取亮度，成功则接管物理显示器句柄。</summary>
    /// <param name="lastKnown">上次记录的亮度；显示器有应答但始终读不出数值时用它作为初始显示值。</param>
    internal bool TryUseDdc(IntPtr physicalMonitor, int? lastKnown)
    {
        // DDC/CI 走 I²C 总线，不少显示器的应答经常是坏包（ERROR_GRAPHICS_DDCCI_INVALID_MESSAGE_* 一类错误），
        // 实测写入稳定、读取需要多试几次；MCCS 要求两条指令间隔至少 40ms。
        // 对明确不支持 DDC/CI 的非坏包错误快速失败（最多试 2 次），避免拖慢枚举。
        uint cur = 0, max = 0;
        var vcpOk = false;
        var lastError = 0;
        for (var attempt = 0; attempt < 15 && !vcpOk; attempt++)
        {
            if (attempt > 0)
            {
                Thread.Sleep(60);
            }

            vcpOk = GetVCPFeatureAndVCPFeatureReply(physicalMonitor, VcpLuminance, out _, out cur, out max) && max > 0;
            if (!vcpOk)
            {
                lastError = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                if (attempt >= 1 && lastError != 0 && !IsMalformedReply(lastError))
                {
                    break;
                }
            }
            else if (attempt > 0)
            {
                Log.Info($"{Name} DDC/CI 第 {attempt + 1} 次读取成功");
            }
        }

        if (!vcpOk)
        {
            Log.Info($"{Name} DDC/CI 读取亮度失败，错误码 0x{lastError:X}");
        }

        if (vcpOk)
        {
            _ddcMax = max;
            Brightness = Math.Clamp((int)Math.Round(cur * 100.0 / max), 0, 100);
        }
        else if (GetMonitorBrightness(physicalMonitor, out var min, out cur, out max) && max > min)
        {
            // 部分显示器只响应高层 API
            _useHighLevelApi = true;
            _ddcMin = min;
            _ddcMax = max;
            Brightness = Math.Clamp((int)Math.Round((cur - min) * 100.0 / (max - min)), 0, 100);
        }
        else if (IsMalformedReply(lastError))
        {
            // 显示器确实在 DDC/CI 上应答了，只是回包损坏：仍可写入，当前值先用上次记录（没有则 50%）
            ValueUnknown = true;
            Brightness = Math.Clamp(lastKnown ?? 50, 0, 100);
            Log.Info($"{Name} 读不到当前亮度，按可写入处理，初始显示 {Brightness}%");
        }
        else
        {
            return false;
        }

        _physical = physicalMonitor;
        Method = BrightnessMethod.Ddc;
        return true;
    }

    /// <summary>
    /// 0xC0262583–0xC026258B：ERROR_GRAPHICS_I2C_ERROR_RECEIVING_DATA 到 ERROR_GRAPHICS_DDCCI_INVALID_MESSAGE_CHECKSUM，
    /// 表示总线上有设备应答但数据无效（定义见 winerror.h）。
    /// </summary>
    private static bool IsMalformedReply(int error) => unchecked((uint)error) is >= 0xC0262583 and <= 0xC026258B;

    /// <summary>请求设置亮度（0–100）。连续调用时只写入最后一个值，避免 DDC/CI 指令堆积。</summary>
    public void RequestBrightness(int percent)
    {
        if (!IsSupported)
        {
            return;
        }

        int target = Math.Clamp(percent, 0, 100);
        Volatile.Write(ref _targetBrightness, target);
        Interlocked.Exchange(ref _pending, target);
        if (Interlocked.Exchange(ref _pumpRunning, 1) == 0)
        {
            Task.Run(Pump);
        }
    }

    private void Pump()
    {
        int activeValue = -1;
        try
        {
            while (true)
            {
                var value = Interlocked.Exchange(ref _pending, -1);
                if (value < 0)
                {
                    Volatile.Write(ref _pumpRunning, 0);

                    // 退出前再检查一次，防止竞争丢掉最后一个值
                    if (Volatile.Read(ref _pending) < 0 || Interlocked.Exchange(ref _pumpRunning, 1) == 1)
                    {
                        return;
                    }

                    continue;
                }

                activeValue = value;
                if (Write(value))
                {
                    Volatile.Write(ref _brightness, value);
                    BrightnessChanged?.Invoke(this);
                }
                else
                {
                    RollbackTargetIfIdle(value);
                }

                activeValue = -1;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"设置 {Name} 亮度失败", ex);
            int failedValue = activeValue;
            Volatile.Write(ref _pumpRunning, 0);
            if (Volatile.Read(ref _pending) >= 0)
            {
                // A request that arrived during the failing write must not sit in _pending forever.
                if (Interlocked.Exchange(ref _pumpRunning, 1) == 0)
                    Task.Run(Pump);
            }
            else if (failedValue >= 0)
            {
                RollbackTargetIfIdle(failedValue);
            }
        }
    }

    private void RollbackTargetIfIdle(int failedValue)
    {
        int confirmed = Volatile.Read(ref _brightness);
        if (Volatile.Read(ref _pending) < 0 &&
            Interlocked.CompareExchange(ref _targetBrightness, confirmed, failedValue) == failedValue)
        {
            int newer = Volatile.Read(ref _pending);
            if (newer >= 0)
            {
                Volatile.Write(ref _targetBrightness, newer);
                return;
            }

            WriteFailed?.Invoke(this);
        }
    }

    private bool Write(int percent)
    {
        if (WriteOverride is { } writeOverride)
        {
            return writeOverride(percent);
        }
        var handleInvalid = false;
        var ok = false;
        lock (_ioLock)
        {
            switch (Method)
            {
                case BrightnessMethod.Ddc:
                    var raw = (uint)Math.Round(_ddcMin + percent * (_ddcMax - _ddcMin) / 100.0);
                    ok = _useHighLevelApi ? SetMonitorBrightness(_physical, raw) : SetVCPFeature(_physical, VcpLuminance, raw);
                    if (!ok)
                    {
                        var err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        Log.Warn($"DDC/CI 写入 {Name} 失败，错误码 0x{err:X}");
                        handleInvalid = unchecked((uint)err) is 0xC0262580 or 0xC0262581 or 0xC0262582;
                    }
                    break;

                case BrightnessMethod.Wmi:
                    ok = BrightnessWmi.Set(WmiInstanceName!, (byte)percent);
                    if (ok) Interlocked.Exchange(ref _lastWmiSyncTick, Environment.TickCount64);
                    break;
            }
        }

        if (handleInvalid)
        {
            HandleInvalidated?.Invoke(this);
        }

        return ok;
    }

    public void Dispose()
    {
        lock (_ioLock)
        {
            if (_physical != IntPtr.Zero)
            {
                DestroyPhysicalMonitor(_physical);
                _physical = IntPtr.Zero;
            }

            Method = BrightnessMethod.None;
        }
    }
}
