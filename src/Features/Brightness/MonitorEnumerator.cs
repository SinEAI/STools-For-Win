using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using STools.Contracts;
using STools.Platform.Windows;
using static STools.Features.Brightness.NativeMethods;

namespace STools.Features.Brightness;

/// <summary>
/// 枚举当前所有显示器并判断各自可用的亮度调节方式：
/// 内置屏优先 WMI，其余尝试 DDC/CI。
/// </summary>
internal static class MonitorEnumerator
{
    private static readonly Logger Log = Logger.For("Brightness");

    /// <summary>耗时操作（DDC/CI 探测每台约 50–200ms），请在后台线程调用。</summary>
    /// <param name="lastKnown">按 <see cref="BrightnessMonitor.Key"/> 记录的上次亮度。</param>
    public static List<BrightnessMonitor> Enumerate(IReadOnlyDictionary<string, int> lastKnown)
    {
        var targets = QueryTargetNames();
        var wmi = QueryWmiBrightness();
        var usedWmi = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<BrightnessMonitor>();

        var hMonitors = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT _, IntPtr _) =>
        {
            hMonitors.Add(h);
            return true;
        }, IntPtr.Zero);

        var index = 0;
        foreach (var hMonitor in hMonitors)
        {
            index++;
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            GetMonitorInfo(hMonitor, ref info);
            var gdiDevice = info.szDevice ?? string.Empty;
            var monitorTargets = targets.TryGetValue(gdiDevice, out var list) ? list : new List<TargetInfo>();

            // 1) 内置屏：在当前 HMONITOR 关联的所有目标里查找对应 WMI 实例（支持镜像/复制模式）
            TargetInfo? wmiTarget = null;
            string? wmiMatch = null;
            foreach (var t in monitorTargets)
            {
                var candidate = wmi.Keys.FirstOrDefault(k => !usedWmi.Contains(k) && MatchesWmi(t.DevicePath, k));
                if (candidate == null && t.Internal)
                {
                    candidate = wmi.Keys.FirstOrDefault(k => !usedWmi.Contains(k));
                }

                if (candidate != null)
                {
                    wmiTarget = t;
                    wmiMatch = candidate;
                    break;
                }
            }

            if (wmiMatch != null)
            {
                usedWmi.Add(wmiMatch);
                var wmiName = !string.IsNullOrWhiteSpace(wmiTarget?.FriendlyName) ? wmiTarget.Value.FriendlyName! : "内置显示器";
                var wmiMonitor = new BrightnessMonitor(gdiDevice.Length > 0 ? gdiDevice : $"monitor{index}", wmiName, gdiDevice, wmiTarget?.DevicePath ?? wmiMatch);
                wmiMonitor.UseWmi(wmiMatch, wmi[wmiMatch]);
                result.Add(wmiMonitor);

                // 非镜像模式（该 HMONITOR 仅对应内置屏）时跳过 DDC 探测
                if (monitorTargets.Count <= 1)
                {
                    continue;
                }
            }

            var externalTargets = monitorTargets.Where(t => !wmiTarget.HasValue || !Equals(t, wmiTarget.Value)).ToList();

            // 2) 外接屏：DDC/CI（支持单个 HMONITOR 下挂多台镜像/复制物理显示器）
            var ddcMonitors = new List<BrightnessMonitor>();
            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out var count) && count > 0)
            {
                var physical = new PHYSICAL_MONITOR[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physical))
                {
                    var extCursor = 0;
                    for (var pIdx = 0; pIdx < physical.Length; pIdx++)
                    {
                        var p = physical[pIdx];
                        TargetInfo? extTarget = extCursor < externalTargets.Count ? externalTargets[extCursor] : null;
                        var displayName = !string.IsNullOrWhiteSpace(extTarget?.FriendlyName)
                            ? extTarget.Value.FriendlyName!
                            : (!string.IsNullOrWhiteSpace(p.szPhysicalMonitorDescription) && !p.szPhysicalMonitorDescription.Contains("Generic", StringComparison.OrdinalIgnoreCase)
                                ? p.szPhysicalMonitorDescription
                                : $"显示器 {index}{(physical.Length > 1 ? $"-{pIdx + 1}" : string.Empty)}");
                        var stableKey = !string.IsNullOrWhiteSpace(extTarget?.DevicePath)
                            ? extTarget.Value.DevicePath
                            : (physical.Length > 1 ? $"{gdiDevice}#{pIdx}" : null);
                        var candidate = new BrightnessMonitor(gdiDevice.Length > 0 ? gdiDevice : $"monitor{index}", displayName, gdiDevice, stableKey);
                        int? known = lastKnown.TryGetValue(candidate.Key, out var kv) ? kv
                            : (lastKnown.TryGetValue(candidate.LegacyKey, out var lkv) ? lkv : null);

                        if (candidate.TryUseDdc(p.hPhysicalMonitor, known))
                        {
                            ddcMonitors.Add(candidate);
                            if (extTarget.HasValue)
                            {
                                extCursor++;
                            }
                        }
                        else
                        {
                            DestroyPhysicalMonitor(p.hPhysicalMonitor);
                        }
                    }
                }
            }

            if (ddcMonitors.Count > 0)
            {
                result.AddRange(ddcMonitors);
            }
            else if (wmiMatch == null)
            {
                var fallbackTarget = externalTargets.FirstOrDefault();
                var fallbackName = string.IsNullOrWhiteSpace(fallbackTarget.FriendlyName)
                    ? (fallbackTarget.Internal ? "内置显示器" : $"显示器 {index}")
                    : fallbackTarget.FriendlyName!;
                var unsupported = new BrightnessMonitor(gdiDevice.Length > 0 ? gdiDevice : $"monitor{index}", fallbackName, gdiDevice, fallbackTarget.DevicePath);
                Log.Info($"{fallbackName} ({gdiDevice}) 不支持 DDC/CI 或 WMI 亮度调节");
                result.Add(unsupported);
            }
        }

        // 3) WMI 中还有未匹配的（极少见），单独列出
        foreach (var (instance, current) in wmi)
        {
            if (!usedWmi.Contains(instance))
            {
                var m = new BrightnessMonitor(instance, "内置显示器", string.Empty);
                m.UseWmi(instance, current);
                result.Add(m);
            }
        }

        return result;
    }

    /// <summary>
    /// monitorDevicePath 形如 \\?\DISPLAY#BOE0812#4&amp;1a2b&amp;0&amp;UID265988#{e6f07b5f-...}，
    /// WMI InstanceName 形如 DISPLAY\BOE0812\4&amp;1a2b&amp;0&amp;UID265988_0 。
    /// </summary>
    private static bool MatchesWmi(string? devicePath, string wmiInstance)
    {
        if (string.IsNullOrEmpty(devicePath))
        {
            return false;
        }

        var path = devicePath;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            path = path[4..];
        }

        var guid = path.IndexOf("#{", StringComparison.Ordinal);
        if (guid > 0)
        {
            path = path[..guid];
        }

        path = path.Replace('#', '\\');
        return wmiInstance.StartsWith(path, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, int> QueryWmiBrightness()
    {
        try
        {
            return BrightnessWmi.ReadActive();
        }
        catch (COMException ex) when (BrightnessWmi.ProviderUnavailable(ex.HResult))
        {
            // 外接显示器及无显示器的主机可能没有 WMI 内屏亮度提供程序。
        }
        catch (Exception ex)
        {
            Log.Warn("查询 WMI 亮度失败", ex);
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly record struct TargetInfo(string? FriendlyName, string? DevicePath, bool Internal);

    /// <summary>用 CCD API 把 GDI 设备名（\\.\DISPLAY1）映射到 EDID 友好名称和设备路径（镜像/复制模式保留全部目标）。</summary>
    private static Dictionary<string, List<TargetInfo>> QueryTargetNames()
    {
        var map = new Dictionary<string, List<TargetInfo>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var numPaths, out var numModes) != 0)
            {
                return map;
            }

            var paths = new DISPLAYCONFIG_PATH_INFO[numPaths];
            var modes = new DISPLAYCONFIG_MODE_INFO[numModes];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref numPaths, paths, ref numModes, modes, IntPtr.Zero) != 0)
            {
                return map;
            }

            for (var i = 0; i < numPaths; i++)
            {
                var p = paths[i];
                var source = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                        adapterId = p.sourceInfo.adapterId,
                        id = p.sourceInfo.id,
                    },
                };
                var target = new DISPLAYCONFIG_TARGET_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                        adapterId = p.targetInfo.adapterId,
                        id = p.targetInfo.id,
                    },
                };

                if (DisplayConfigGetDeviceInfo(ref source) == 0 && DisplayConfigGetDeviceInfo(ref target) == 0)
                {
                    if (!map.TryGetValue(source.viewGdiDeviceName, out var list))
                    {
                        list = new List<TargetInfo>();
                        map[source.viewGdiDeviceName] = list;
                    }

                    var info = new TargetInfo(
                        target.monitorFriendlyDeviceName,
                        target.monitorDevicePath,
                        IsInternalOutput(target.outputTechnology));
                    if (!list.Contains(info))
                    {
                        list.Add(info);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn("QueryDisplayConfig 失败", ex);
        }

        return map;
    }
}
