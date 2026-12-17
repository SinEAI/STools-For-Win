#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Serialization;
using STools.Contracts;

namespace STools.Features.Translation;

public sealed class TranslationSettings
{
    public List<string> Modes { get; set; } = ["bing", "deepseek"];
    public string OcrEngine { get; set; } = "auto";
    public string OcrPackageUrl { get; set; } = "";
    public bool VisionEnabled { get; set; }
    public bool ParaphraseEnabled { get; set; }
    public double Temperature { get; set; } = 0.3;
    public bool SendAppName { get; set; } = true;
    public string ExtraPrompt { get; set; } = "";
    public string FullScreenHotkey { get; set; } = "Alt+Q";
    public string RegionHotkey { get; set; } = "Alt+W";

    public TranslationSettings Clone() => new()
    {
        Modes = Modes == null ? ["bing", "deepseek"] : [.. Modes],
        OcrEngine = string.IsNullOrWhiteSpace(OcrEngine) ? "auto" : OcrEngine.Trim().ToLowerInvariant(),
        OcrPackageUrl = OcrPackageUrl?.Trim() ?? "",
        VisionEnabled = VisionEnabled,
        ParaphraseEnabled = ParaphraseEnabled,
        Temperature = double.IsFinite(Temperature) ? Math.Clamp(Temperature, 0.0, 2.0) : 0.3,
        SendAppName = SendAppName,
        ExtraPrompt = ExtraPrompt ?? "",
        FullScreenHotkey = string.IsNullOrWhiteSpace(FullScreenHotkey) ? "Alt+Q" : FullScreenHotkey.Trim(),
        RegionHotkey = string.IsNullOrWhiteSpace(RegionHotkey) ? "Alt+W" : RegionHotkey.Trim()
    };
}

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(TranslationSettings))]
internal partial class TranslationSettingsJsonContext : JsonSerializerContext
{
}

public static class Settings
{
    private static readonly object Gate = new();
    private static string? _cachedDir;
    private static ModuleSettingsStore? _store;
    private static bool _readFailed;
    private static TranslationSettings? _current;

    public static string FilePath
    {
        get
        {
            lock (Gate)
            {
                EnsureStoreLocked();
                return _store!.FilePath;
            }
        }
    }

    public static TranslationSettings Current
    {
        get
        {
            lock (Gate)
            {
                EnsureStoreLocked();
                return _current!;
            }
        }
    }

    public static bool ReadFailed
    {
        get { lock (Gate) { EnsureStoreLocked(); return _readFailed; } }
    }

    public static bool Reload(bool reset = false)
    {
        lock (Gate)
        {
            _cachedDir = AppPaths.SettingsDirectory;
            _store = new ModuleSettingsStore("Translation", _cachedDir);
            _readFailed = !_store.TryReadOrReset(out var value, TranslationSettingsJsonContext.Default.TranslationSettings, reset);
            _current = value.Clone();
            return !_readFailed;
        }
    }

    public static void Update(Action<TranslationSettings> mutate) => Update(mutate, null);

    internal static void Update(Action<TranslationSettings> mutate, Action<TranslationSettings>? applyHotkeys)
    {
        lock (Gate)
        {
            EnsureStoreLocked();
            if (_readFailed) throw new IOException("请先在屏幕翻译页面恢复 Translation.json。");
            var original = _current!;
            var draft = original.Clone();
            mutate(draft);
            var normalized = draft.Clone();
            applyHotkeys?.Invoke(normalized);
            if (!_store!.TrySave(normalized, TranslationSettingsJsonContext.Default.TranslationSettings))
            {
                applyHotkeys?.Invoke(original);
                throw new IOException("未能保存翻译设置，请确认设置目录可写后重试。");
            }
            _current = normalized;
        }
        Saved?.Invoke();
    }

    private static void EnsureStoreLocked()
    {
        if (_current == null || !string.Equals(_cachedDir, AppPaths.SettingsDirectory, StringComparison.OrdinalIgnoreCase))
            Reload();
    }

    public static event Action? Saved;
}
