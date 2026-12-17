using System;
using System.Text.Json.Serialization;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.Touchpad;

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ThreeFingerDragSettings))]
internal partial class TouchpadJsonContext : JsonSerializerContext;

public sealed class ThreeFingerDragSettings
{
    public int Fingers { get; set; } = 3;

    public double PixelsPerMm { get; set; } = 12;

    public double StartThresholdMm { get; set; } = 1.0;

    public int LiftGraceMs { get; set; } = 350;

    internal void CopyTo(ThreeFingerDragSettings target)
    {
        target.Fingers = Fingers;
        target.PixelsPerMm = PixelsPerMm;
        target.StartThresholdMm = StartThresholdMm;
        target.LiftGraceMs = LiftGraceMs;
    }
}

/// <summary>
/// 三指拖动：像 macOS 那样，三根手指在精确式触控板上移动就等于按住左键拖动。
/// 移植自作者的 Win-Touchpad 原型（C++/Win32）。同类开源项目 ClementGre/ThreeFingerDragOnWindows（MIT）仅作参考，未使用其代码。
/// </summary>
public sealed class ThreeFingerDragModule : IToolService
{
    private IToolContext _host = null!;
    private TouchpadReader? _reader;
    private readonly ThreeFingerDragSettings _savedSettings = new();

    public string Key => "ThreeFingerDrag";

    public string DisplayName => "三指拖动";

    public string Description => "在精确式触控板上使用三指或四指滑动来移动窗口、选择文本与拖放文件。";

    public string IconGlyph => "";

    public bool IsEnabled { get; private set; }

    public ThreeFingerDragSettings Settings { get; private set; } = new();

    internal IToolContext Host => _host;

    public event Action? StateChanged;

    public void Initialize(IToolContext host)
    {
        _host = host;
        ReloadSettings(false);
    }

    public bool SettingsReadFailed { get; private set; }

    public bool ReloadSettings(bool reset)
    {
        if (IsEnabled) return false;
        SettingsReadFailed = !_host.Settings.TryReadOrReset(out var settings, TouchpadJsonContext.Default.ThreeFingerDragSettings, reset);
        Settings = settings;
        Settings.CopyTo(_savedSettings);
        return !SettingsReadFailed;
    }

    public void Enable()
    {
        if (IsEnabled) return;
        if (SettingsReadFailed) throw new System.IO.IOException("请先在三指拖动页面恢复 ThreeFingerDrag.json。");
        try
        {
            _reader = new TouchpadReader(_host.Log);
            _reader.Start();
            Apply();
            IsEnabled = true;
            StateChanged?.Invoke();
        }
        catch
        {
            Disable();
            throw;
        }
    }

    public void Disable()
    {
        IsEnabled = false;
        _reader?.Dispose();
        _reader = null;
        StateChanged?.Invoke();
    }


    public void SaveSettings()
    {
        if (SettingsReadFailed) throw new System.IO.IOException("请先在三指拖动页面恢复 ThreeFingerDrag.json。");
        if (!_host.Settings.TrySave(Settings, TouchpadJsonContext.Default.ThreeFingerDragSettings))
        {
            _savedSettings.CopyTo(Settings);
            throw new System.IO.IOException("三指拖动设置未保存。");
        }
        Settings.CopyTo(_savedSettings);
        Apply();
    }

    private void Apply()
    {
        var s = Settings;
        _reader?.Configure(g =>
        {
            g.Fingers = Math.Clamp(s.Fingers, 3, 4);
            g.PixelsPerMm = Math.Clamp(s.PixelsPerMm, 2, 40);
            g.StartThresholdMm = Math.Clamp(s.StartThresholdMm, 0.2, 5);
            g.LiftGraceMs = Math.Clamp(s.LiftGraceMs, 0, 1500);
        });
    }

    public void Dispose() => Disable();
}
