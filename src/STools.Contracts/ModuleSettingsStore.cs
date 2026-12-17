using System;
using System.IO;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace STools.Contracts;

public enum SettingsReadStatus { Loaded, Missing, Failed }

/// <summary>
/// 以 JSON 文件保存设置：%LOCALAPPDATA%\SinE\STools\Settings\&lt;key&gt;.json 。
/// </summary>
public sealed class ModuleSettingsStore
{
    private const string ReflectionWarning = "Use the overload that accepts generated JsonTypeInfo<T> for trimmed or native applications.";

    [RequiresUnreferencedCode(ReflectionWarning)]
    [RequiresDynamicCode(ReflectionWarning)]
    private static class Legacy
    {
        internal static readonly JsonSerializerOptions Options = new()
        {
            WriteIndented = true,
            IncludeFields = true,
            Converters = { new JsonStringEnumConverter() },
        };
    }

    private readonly object _lock = new();

    public ModuleSettingsStore(string key, string? directory = null)
    {
        Key = key;
        FilePath = Path.Combine(directory ?? AppPaths.SettingsDirectory, key + ".json");
    }

    public string Key { get; }

    public string FilePath { get; }

    public event Action<string>? SaveFailed;

    [RequiresUnreferencedCode(ReflectionWarning)]
    [RequiresDynamicCode(ReflectionWarning)]
    public T Load<T>() where T : new()
    {
        Read(out T value);
        return value;
    }

    public T Load<T>(JsonTypeInfo<T> typeInfo) where T : new()
    {
        Read(out T value, typeInfo);
        return value;
    }

    [RequiresUnreferencedCode(ReflectionWarning)]
    [RequiresDynamicCode(ReflectionWarning)]
    public SettingsReadStatus Read<T>(out T value, bool copyCorruptFile = true) where T : new() =>
        ReadCore(out value, copyCorruptFile, static json => JsonSerializer.Deserialize<T>(json, Legacy.Options));

    public SettingsReadStatus Read<T>(out T value, JsonTypeInfo<T> typeInfo, bool copyCorruptFile = true) where T : new() =>
        ReadCore(out value, copyCorruptFile, json => JsonSerializer.Deserialize(json, typeInfo));

    /// <summary>读取失败时保留原文件，只有用户选择重置才备份并替换。</summary>
    public bool TryReadOrReset<T>(out T value, JsonTypeInfo<T> typeInfo, bool reset) where T : new()
    {
        if (!reset) return Read(out value, typeInfo, copyCorruptFile: false) != SettingsReadStatus.Failed;
        value = new T();
        return TrySaveWithBackup(value, typeInfo);
    }

    private SettingsReadStatus ReadCore<T>(out T value, bool copyCorruptFile, Func<string, T?> deserialize) where T : new()
    {
        lock (_lock)
        {
            value = new T();
            ReadOnlySpan<int> retryDelaysMs = [30, 60, 100, 150, 200];
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    string json;
                    using (var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                        json = reader.ReadToEnd();
                    var loaded = deserialize(json);
                    if (loaded is null) throw new JsonException("配置为空。");
                    value = loaded;
                    return SettingsReadStatus.Loaded;
                }
                catch (FileNotFoundException) { return SettingsReadStatus.Missing; }
                catch (DirectoryNotFoundException) { return SettingsReadStatus.Missing; }
                catch (IOException) when (attempt < retryDelaysMs.Length) { System.Threading.Thread.Sleep(retryDelaysMs[attempt]); }
                catch (JsonException ex)
                {
                    Logger.For("Settings").Error($"读取 {FilePath} 失败（JSON 损坏）", ex);
                    if (copyCorruptFile) BackupCurrentFile("corrupt");
                    return SettingsReadStatus.Failed;
                }
                catch (Exception ex)
                {
                    Logger.For("Settings").Error($"读取 {FilePath} 失败", ex);
                    return SettingsReadStatus.Failed;
                }
            }
        }
    }

    private string BackupPath(string suffix) => $"{FilePath}.{suffix}.{DateTime.UtcNow:yyyyMMddHHmmss}.{Guid.NewGuid():N}.bak";

    /// <summary>备份当前配置文件。文件不存在或复制失败时返回 null。</summary>
    public string? BackupCurrentFile(string suffix = "corrupt")
    {
        lock (_lock)
        {
            if (!File.Exists(FilePath)) return null;
            string backupPath = BackupPath(suffix);
            try
            {
                using var src = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var dst = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                src.CopyTo(dst);
                return backupPath;
            }
            catch (Exception) { return null; }
        }
    }

    [RequiresUnreferencedCode(ReflectionWarning)]
    [RequiresDynamicCode(ReflectionWarning)]
    public void Save<T>(T value) => TrySave(value);

    public void Save<T>(T value, JsonTypeInfo<T> typeInfo) => TrySave(value, typeInfo);

    /// <summary>原子替换设置文件；失败时保留旧文件，并通知调用方。</summary>
    [RequiresUnreferencedCode(ReflectionWarning)]
    [RequiresDynamicCode(ReflectionWarning)]
    public bool TrySave<T>(T value) =>
        TrySaveCore(output => JsonSerializer.Serialize(output, value, Legacy.Options));

    public bool TrySave<T>(T value, JsonTypeInfo<T> typeInfo) =>
        TrySaveCore(output => JsonSerializer.Serialize(output, value, typeInfo));

    /// <summary>显式重置时将原文件留作备份。替换失败时不降级为普通覆盖写入。</summary>
    public bool TrySaveWithBackup<T>(T value, JsonTypeInfo<T> typeInfo) =>
        TrySaveCore(output => JsonSerializer.Serialize(output, value, typeInfo), backup: true);

    private bool TrySaveCore(Action<Stream> serialize, bool backup = false)
    {
        string? error = null;
        lock (_lock)
        {
            var tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    serialize(output);
                if (backup)
                {
                    try { File.Replace(tmp, FilePath, BackupPath("corrupt")); }
                    catch (FileNotFoundException) when (!File.Exists(FilePath))
                    {
                        File.Move(tmp, FilePath, overwrite: false);
                    }
                }
                else File.Move(tmp, FilePath, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                Logger.For("Settings").Error($"保存 {FilePath} 失败", ex);
                error = ex.Message;
            }
            finally
            {
                try { File.Delete(tmp); }
                catch (Exception) { /* 不覆盖最初的保存错误。 */ }
            }
        }

        SaveFailed?.Invoke(error!);
        return false;
    }
}
