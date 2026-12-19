using System.IO;
using System.Text.Json.Serialization;
using STools.Contracts;

namespace STools.Features.QrScan;

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(QrScanSettings))]
internal partial class QrScanJsonContext : JsonSerializerContext;

public sealed class QrScanSettings
{
    public string Hotkey { get; set; } = "Alt+E";

    internal void CopyTo(QrScanSettings target)
    {
        target.Hotkey = Hotkey;
    }
}

public sealed class QrScanModule : IToolService
{
    private IToolContext _host = null!;
    private readonly QrScanSettings _savedSettings = new();

    public string Key => "QrScan";

    public string DisplayName => "二维码识别";

    public string Description => "框选屏幕中的二维码并解析网址、Wi-Fi 与文本内容。";

    public string IconGlyph => "\uED14";

    public bool IsEnabled { get; private set; }

    public bool SettingsReadFailed { get; private set; }

    public QrScanSettings Settings { get; private set; } = new();

    public event Action? StateChanged;

    public void Initialize(IToolContext host)
    {
        _host = host;
        ReloadSettings(false);
    }

    public bool ReloadSettings(bool reset)
    {
        if (IsEnabled) return false;
        SettingsReadFailed = !_host.Settings.TryReadOrReset(out var settings, QrScanJsonContext.Default.QrScanSettings, reset);
        Settings = settings;
        Settings.CopyTo(_savedSettings);
        return !SettingsReadFailed;
    }

    public void Enable()
    {
        if (IsEnabled) return;
        if (SettingsReadFailed) throw new IOException("请先在二维码识别页面恢复 QrScan.json。");
        RegisterHotkeys();
        IsEnabled = true;
        StateChanged?.Invoke();
    }

    public void Disable()
    {
        _host?.Hotkeys.Release(Key);
        IsEnabled = false;
        StateChanged?.Invoke();
    }

    public void SaveSettings()
    {
        if (SettingsReadFailed) throw new IOException("请先在二维码识别页面恢复 QrScan.json。");
        if (!_host.Settings.TrySave(Settings, QrScanJsonContext.Default.QrScanSettings))
        {
            _savedSettings.CopyTo(Settings);
            throw new IOException("二维码识别设置未保存。");
        }
        Settings.CopyTo(_savedSettings);
        if (IsEnabled) RegisterHotkeys();
    }

    public void SetShortcut(string shortcut)
    {
        if (SettingsReadFailed) throw new IOException("请先在二维码识别页面恢复 QrScan.json。");
        string previous = Settings.Hotkey;
        Settings.Hotkey = shortcut;
        try
        {
            if (IsEnabled) RegisterHotkeys();
            SaveSettings();
        }
        catch
        {
            Settings.Hotkey = previous;
            if (IsEnabled) try { RegisterHotkeys(); } catch { }
            throw;
        }
    }

    private void RegisterHotkeys()
    {
        var bindings = new List<HotkeyBinding>();
        if (!string.IsNullOrWhiteSpace(Settings.Hotkey))
            bindings.Add(new HotkeyBinding("qr.scan", "扫描二维码", Settings.Hotkey));
        _host.Hotkeys.Replace(Key, bindings);
    }

    public void Dispose() => Disable();
}
