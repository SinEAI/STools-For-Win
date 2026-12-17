using System.Text.Json;
using System.Text.Json.Serialization;

namespace STools.Features.ContextMenu;

[JsonSerializable(typeof(MenuOperations.Request))]
[JsonSerializable(typeof(SystemOpRequest))]
[JsonSerializable(typeof(BackupStore.BackupFile))]
[JsonSerializable(typeof(MenuRecord))]
[JsonSerializable(typeof(Dictionary<string, List<string>>))]
internal partial class MenuJson : JsonSerializerContext
{
    internal static MenuJson Indented { get; } = new(new JsonSerializerOptions { WriteIndented = true });
}

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(List<StartupBackupRecord>))]
[JsonSerializable(typeof(List<DisabledServiceRecord>))]
internal partial class StartupJson : JsonSerializerContext;
