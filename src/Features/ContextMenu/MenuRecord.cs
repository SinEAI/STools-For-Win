using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.ContextMenu;

public enum MenuRecordKind
{
    /// <summary>静态菜单：加上或去掉 LegacyDisable 标记。</summary>
    ToggleMarker = 0,

    /// <summary>新建的“添加程序”菜单项。</summary>
    Create = 1,

    /// <summary>动态扩展：移除本范围注册项的默认 CLSID。</summary>
    HandlerDisable = 2,
}

/// <summary>一次修改的完整记录：修改前、修改后的子树快照。</summary>
public sealed class MenuRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public DateTime Time { get; set; } = DateTime.Now;

    public MenuRecordKind Kind { get; set; }

    public RegHive Hive { get; set; }

    public int View { get; set; } = 64;

    public string Path { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public RegTree Before { get; set; } = RegTree.Missing;

    public RegTree After { get; set; } = RegTree.Missing;

    [System.Text.Json.Serialization.JsonIgnore]
    public string Location => RegTree.Location(Hive, View, Path);
}

public enum RecoveryState
{
    /// <summary>当前状态等于修改前（尚未生效或已经恢复）。</summary>
    NotApplied,

    /// <summary>当前状态正好等于修改后，可以安全撤销。</summary>
    UndoSafe,

    /// <summary>两者都不是：被其他程序改过，拒绝覆盖。</summary>
    Conflict,
}

/// <summary>
/// 备份目录 %LOCALAPPDATA%\SinE\STools\ContextMenu\Backups。每次写注册表之前先把记录写盘并刷到磁盘，写盘失败就不修改。
/// 文件带 SHA-256 校验，只用于发现意外损坏，不是防同权限恶意程序的安全边界。
/// </summary>
public sealed class BackupStore
{
    private const int MaxBackupBytes = 4 * 1024 * 1024;

    public BackupStore(string? directory = null)
    {
        Directory = directory ?? System.IO.Path.Combine(AppPaths.LocalDataDirectory, "ContextMenu", "Backups");
    }

    public string Directory { get; }

    public static RecoveryState Recovery(MenuRecord r, RegTree current) =>
        current.SameAs(r.Before) ? RecoveryState.NotApplied : current.SameAs(r.After) ? RecoveryState.UndoSafe : RecoveryState.Conflict;

    public void Save(MenuRecord record)
    {
        MenuRules.Validate(record);
        if (record.Id == null || record.Id.Length != 32 || record.Id.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidOperationException("备份标识无效");
        var recordJson = JsonSerializer.Serialize(record, MenuJson.Indented.MenuRecord);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new BackupFile(recordJson, Hash(recordJson)), MenuJson.Indented.BackupFile);
        // Both snapshots, base64 and JSON escaping count towards the reader's limit.
        if (bytes.Length > MaxBackupBytes)
            throw new InvalidOperationException("菜单备份超过 4 MiB，无法保证撤销，已停止修改。");
        System.IO.Directory.CreateDirectory(Directory);
        string root = System.IO.Path.GetFullPath(Directory).TrimEnd('\\', '/');
        string path = System.IO.Path.GetFullPath(System.IO.Path.Combine(root, record.Id + ".json"));
        if (!path.StartsWith(root + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("备份路径无效");
        if (File.Exists(path))
        {
            var existing = File.ReadAllBytes(path);
            if (existing.AsSpan().SequenceEqual(bytes))
            {
                return;
            }
        }
        using var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        fs.Write(bytes);
        fs.Flush(flushToDisk: true);
    }

    /// <summary>读取全部有效记录，损坏、校验失败或不符合规则的文件被忽略。</summary>
    public List<MenuRecord> LoadAll()
    {
        var list = new List<MenuRecord>();
        if (!System.IO.Directory.Exists(Directory))
        {
            return list;
        }

        foreach (var path in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
        {
            try
            {
                if (new FileInfo(path).Length > MaxBackupBytes)
                {
                    continue;
                }

                var file = JsonSerializer.Deserialize(File.ReadAllText(path), MenuJson.Indented.BackupFile);
                if (file == null || file.Checksum != Hash(file.RecordJson))
                {
                    continue;
                }

                var record = JsonSerializer.Deserialize(file.RecordJson, MenuJson.Indented.MenuRecord);
                if (record == null)
                {
                    continue;
                }

                MenuRules.Validate(record);
                list.Add(record);
            }
            catch (Exception ex)
            {
                Logger.For("ContextMenu").Warn($"忽略无效的备份文件 {path}：{ex.Message}");
            }
        }

        return list.OrderByDescending(r => r.Time).ToList();
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal sealed record BackupFile(string RecordJson, string Checksum);
}
