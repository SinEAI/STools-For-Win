using System;
using System.Text.Json.Serialization;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.Brightness;

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(BrightnessSettings))]
internal partial class BrightnessJsonContext : JsonSerializerContext;

public sealed class BrightnessSettings
{
    /// <summary>是否注册全局快捷键 Alt+Up / Alt+Down 调节所有显示器亮度。</summary>
    public bool HotkeysEnabled { get; set; } = true;
    public string IncreaseShortcut { get; set; } = "Alt+Up";
    public string DecreaseShortcut { get; set; } = "Alt+Down";

    /// <summary>快捷键每次调节的百分比。</summary>
    public int StepPercent { get; set; } = 10;

    /// <summary>每台显示器最近一次设置的亮度，用于读不出当前值的显示器。</summary>
    public Dictionary<string, int> LastBrightness { get; set; } = new();
}

/// <summary>
/// 屏幕亮度调节。PowerToys 没有这个功能，这里直接基于 Windows 官方接口实现：
/// 内置屏用 WMI WmiMonitorBrightnessMethods，外接显示器用 DDC/CI（dxva2 Monitor Configuration API）。
/// 同类开源项目 Twinkle Tray (https://github.com/xanderfrangos/twinkle-tray, MIT) 也采用同样的两条路径，仅作思路参考，未复制其代码。
/// </summary>
public sealed class BrightnessModule : IToolService
{
    private const int HotkeyUp = 0x5301;
    private const int HotkeyDown = 0x5302;
    private const uint ModAlt = 0x1, ModControl = 0x2, ModNoRepeat = 0x4000;
    private const uint VkPrior = 0x21, VkNext = 0x22;
    private const int WmHotkey = 0x0312;

    private IToolContext _host = null!;
    private List<BrightnessMonitor> _monitors = new();
    private Task? _refreshTask;
    private int _generation;
    private long _lastInvalidationRefreshTick;
    private (bool Enabled,string Up,string Down) _savedHotkeys;
    private int _savedStepPercent;
    private DispatchTimer? _saveTimer;

    public string Key => "Brightness";

    public string DisplayName => "屏幕亮度";

    public string Description => "统一或分别调节笔记本内屏与外接显示器亮度，支持全局快捷键调节。";

    public string IconGlyph => "";

    public bool IsEnabled { get; private set; }

    public BrightnessSettings Settings { get; private set; } = new();

    public IReadOnlyList<BrightnessMonitor> Monitors => _monitors;

    public bool IsRefreshing { get; private set; }

    /// <summary>显示器列表刷新完成，在 UI 线程触发。</summary>
    public event Action? MonitorsChanged;

    public void Initialize(IToolContext host)
    {
        _host = host;
        ReloadSettings(false);
    }

    public bool SettingsReadFailed { get; private set; }

    public bool ReloadSettings(bool reset)
    {
        if (IsEnabled) return false;
        SettingsReadFailed = !_host.Settings.TryReadOrReset(out var settings, BrightnessJsonContext.Default.BrightnessSettings, reset);
        Settings = settings;
        Settings.LastBrightness??=new();
        _savedHotkeys=(Settings.HotkeysEnabled,Settings.IncreaseShortcut,Settings.DecreaseShortcut);
        _savedStepPercent = Settings.StepPercent;
        return !SettingsReadFailed;
    }

    public void Enable()
    {
        if (IsEnabled) return;
        if (SettingsReadFailed) throw new System.IO.IOException("请先在屏幕亮度页面恢复 Brightness.json。");
        IsEnabled = true;
        try
        {
            ApplyHotkeys();
        }
        catch (Exception ex)
        {
            _host.Log.Warn("亮度快捷键注册失败，已继续启用页面滑块调节", ex);
            _host.ShowNotification("屏幕亮度", $"亮度快捷键被占用（{ex.Message}），仍可在页面拖动滑块调节，或在快捷键页更换。");
        }
        _ = RefreshAsync();
    }

    public void Disable()
    {
        IsEnabled = false; _generation++; IsRefreshing = false;
        if (_saveTimer?.IsEnabled == true)
        {
            _saveTimer.Stop();
            _host.Settings.Save(Settings, BrightnessJsonContext.Default.BrightnessSettings);
        }
        UnregisterHotkeys();
        DisposeMonitors();
        MonitorsChanged?.Invoke();
    }


    public void SaveSettings()
    {
        var currentHotkeys = (Settings.HotkeysEnabled, Settings.IncreaseShortcut, Settings.DecreaseShortcut);
        var hotkeysChanged = currentHotkeys != _savedHotkeys;
        try
        {
            if (SettingsReadFailed) throw new System.IO.IOException("请先在屏幕亮度页面恢复 Brightness.json。");
            if (hotkeysChanged)
            {
                ApplyHotkeys();
            }
            if(!_host.Settings.TrySave(Settings, BrightnessJsonContext.Default.BrightnessSettings))throw new System.IO.IOException("亮度设置未保存。");
            _savedHotkeys = currentHotkeys;
            _savedStepPercent = Settings.StepPercent;
        }
        catch
        {
            Settings.StepPercent = _savedStepPercent;
            if (hotkeysChanged)
            {
                (Settings.HotkeysEnabled,Settings.IncreaseShortcut,Settings.DecreaseShortcut)=_savedHotkeys;
                try { ApplyHotkeys(); } catch { }
            }
            throw;
        }
    }

    /// <summary>后台重新枚举显示器。</summary>
    public Task RefreshAsync()
    {
        if (!IsEnabled) return Task.CompletedTask;
        if (IsRefreshing)
        {
            return _refreshTask!;
        }

        int generation=++_generation;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _refreshTask = done.Task;
        IsRefreshing = true;
        MonitorsChanged?.Invoke();
        var lastKnown = new Dictionary<string, int>(Settings.LastBrightness);
        _ = Task.Run(() => MonitorEnumerator.Enumerate(lastKnown)).ContinueWith(t =>
        {
            _host.UiDispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (generation != _generation)
                    {
                        if (t.IsCompletedSuccessfully) t.Result.ForEach(m => m.Dispose());
                        else if (t.IsFaulted) _host.Log.Error("已取消的显示器枚举失败", t.Exception);
                        return;
                    }
                    DisposeMonitors();
                    if (t.IsFaulted)
                    {
                        _host.Log.Error("枚举显示器失败", t.Exception);
                    }
                    else if (IsEnabled)
                    {
                        _monitors = t.Result;
                        foreach (var m in _monitors.Where(m => m.IsSupported))
                        {
                            m.BrightnessChanged += changed => _host.UiDispatcher.BeginInvoke(() => RememberBrightness(changed));
                            m.WriteFailed += _ => _host.UiDispatcher.BeginInvoke(() => TargetsChanged?.Invoke());
                            m.HandleInvalidated += invalidated => _host.UiDispatcher.BeginInvoke(() =>
                            {
                                var now = Environment.TickCount64;
                                if (!IsEnabled || IsRefreshing || now - _lastInvalidationRefreshTick < 3000) return;
                                _lastInvalidationRefreshTick = now;
                                _ = RefreshAsync();
                            });
                        }

                        _host.Log.Info("显示器：" + string.Join("；", _monitors.Select(m => $"{m.Name} [{m.Method}] {m.Brightness}%")));
                    }
                    else
                    {
                        t.Result.ForEach(m => m.Dispose());
                    }

                    IsRefreshing = false;
                    MonitorsChanged?.Invoke();
                }
                finally
                {
                    done.TrySetResult();
                }
            });
        }, TaskScheduler.Default);
        return done.Task;
    }

    /// <summary>通过快捷键等非页面途径改变了目标亮度，在 UI 线程触发。</summary>
    public event Action? TargetsChanged;

    public void AdjustAll(int delta)
    {
        foreach (var m in _monitors.Where(m => m.IsSupported))
        {
            m.RequestBrightness(m.TargetBrightness + delta);
        }

        TargetsChanged?.Invoke();
    }

    public void AdjustByStep(bool increase) => AdjustAll((increase ? 1 : -1) * Math.Clamp(Settings.StepPercent, 1, 50));

    /// <summary>等待首次枚举完成后再同步过期 WMI 值并步进调节（供搜索自动启用与全局快捷键调用）。</summary>
    public async Task AdjustByStepAsync(bool increase)
    {
        if (!IsEnabled) return;
        if (_monitors.Count == 0 && IsRefreshing && _refreshTask != null)
        {
            await _refreshTask;
        }
        if (!IsEnabled) return;

        var now = Environment.TickCount64;
        if (_monitors.Any(m => m.Method == BrightnessMethod.Wmi && now - m.LastWmiSyncTick > 1500))
        {
            await RefreshWmiValuesAsync();
        }
        if (!IsEnabled) return;

        AdjustByStep(increase);
    }

    /// <summary>后台同步所有内置屏 WMI 当前亮度（避免 Fn 键或系统滑块改过亮度后跳变）。</summary>
    public async Task RefreshWmiValuesAsync()
    {
        if (!IsEnabled) return;
        var wmiMonitors = _monitors.Where(m => m.Method == BrightnessMethod.Wmi).ToArray();
        if (wmiMonitors.Length == 0) return;

        var anyChanged = await Task.Run(() =>
        {
            var changed = false;
            foreach (var m in wmiMonitors)
            {
                changed |= m.TryRefreshWmiBrightness();
            }
            return changed;
        });

        if (anyChanged && IsEnabled)
        {
            _host.UiDispatcher.BeginInvoke(() => TargetsChanged?.Invoke());
        }
    }

    public void SetAll(int percent)
    {
        foreach (var m in _monitors.Where(m => m.IsSupported))
        {
            m.RequestBrightness(percent);
        }
    }

    public void Dispose()
    {
        Disable();
    }

    /// <summary>记住最近一次写入的亮度，停止调节 2 秒后再落盘，避免拖动滑块时频繁写文件。</summary>
    private void RememberBrightness(BrightnessMonitor monitor)
    {
        if(!IsEnabled||!_monitors.Contains(monitor))return;
        Settings.LastBrightness[monitor.Key] = monitor.Brightness;
        _saveTimer ??= new DispatchTimer(TimeSpan.FromSeconds(2), DispatchPriority.Background, (_, _) =>
        {
            _saveTimer!.Stop();
            _host.Settings.Save(Settings, BrightnessJsonContext.Default.BrightnessSettings);
        }, _host.UiDispatcher);
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void DisposeMonitors()
    {
        var old = _monitors;
        _monitors = new List<BrightnessMonitor>();
        if (old.Count == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var m in old)
            {
                try { m.Dispose(); } catch { }
            }
        });
    }

    private void ApplyHotkeys()
    {
        if (!IsEnabled || !Settings.HotkeysEnabled) { UnregisterHotkeys(); return; }
        _host.Hotkeys.Replace(Key, new[] {
            new HotkeyBinding("brightness.increase", "提高亮度", Settings.IncreaseShortcut),
            new HotkeyBinding("brightness.decrease", "降低亮度", Settings.DecreaseShortcut) });
    }
    private void UnregisterHotkeys() => _host.Hotkeys.Release(Key);
}
