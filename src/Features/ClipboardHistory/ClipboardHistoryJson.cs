using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace STools.Features.ClipboardHistory;

public sealed partial class ClipboardHistoryService
{
    [JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
    [JsonSerializable(typeof(ClipboardHistorySettings))]
    [JsonSerializable(typeof(HistoryFile))]
    [JsonSerializable(typeof(JsonElement))]
    private partial class SettingsJson : JsonSerializerContext;

    [JsonSourceGenerationOptions(UseStringEnumConverter = true)]
    [JsonSerializable(typeof(List<PersistedItem>))]
    private partial class LegacyJson : JsonSerializerContext;

    [JsonSerializable(typeof(EntryRecord))]
    private partial class RecordJson : JsonSerializerContext
    {
        internal static readonly RecordJson Relaxed = new(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }
}
