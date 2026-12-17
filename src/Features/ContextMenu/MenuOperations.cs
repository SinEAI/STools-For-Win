using System.Text.Json;
using STools.Contracts;

namespace STools.Features.ContextMenu;
public static class MenuOperations
{
    private static readonly ElevatedRequest Transport = new("--menu-operation", "PendingMenuOperations", 4 * 1024 * 1024);

    public static MenuRecord ToggleRecord(MenuItem item)
    {
        var before=RegTree.Snapshot(item.Hive,item.View,item.Path);
        var reason=MenuRules.Eligibility(item,before);if(reason.Length>0)throw new InvalidOperationException(reason);
        var after=item.IsHandler?before.Clone():MenuRules.WithMarker(before,!item.Hidden);
        if(item.IsHandler)after.Keys[string.Empty].Remove(string.Empty);
        return new(){Kind=item.IsHandler?MenuRecordKind.HandlerDisable:MenuRecordKind.ToggleMarker,Hive=item.Hive,View=item.View,Path=item.Path,Label=item.Title,Before=before,After=after};
    }
    public static async Task ApplyElevatedAsync(MenuRecord record, bool undo, CancellationToken cancellation, string? backupDirectory = null)
    {
        MenuRules.Validate(record);
        var resolvedBackupDir = string.IsNullOrWhiteSpace(backupDirectory) ? new BackupStore().Directory : Path.GetFullPath(backupDirectory);
        var data = JsonSerializer.SerializeToUtf8Bytes(new Request(record, undo, resolvedBackupDir), MenuJson.Default.Request);
        await Transport.SendAsync(data, cancellation).ConfigureAwait(false);
    }

    public static int RunElevated(string path, string digest) => Transport.RunElevated(path, digest, data =>
    {
        var request = JsonSerializer.Deserialize(data, MenuJson.Default.Request) ?? throw new InvalidDataException();
        MenuRules.Validate(request.Record);
        string expectedBackup = Path.GetFullPath(Path.Combine(AppPaths.LocalDataDirectory, "ContextMenu", "Backups"));
        if (!string.IsNullOrWhiteSpace(request.BackupDirectory) &&
            !Path.GetFullPath(request.BackupDirectory).Equals(expectedBackup, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("备份目录无效");
        var writer = new MenuWriter(new BackupStore(expectedBackup));
        if (request.Undo) writer.Undo(request.Record);
        else writer.Apply(request.Record);
    });

    public sealed record Request(MenuRecord Record, bool Undo, string? BackupDirectory = null);
}
