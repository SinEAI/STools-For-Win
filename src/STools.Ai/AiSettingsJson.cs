using System.Text.Json.Serialization;

namespace STools.Ai;

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AiServices.Configuration))]
[JsonSerializable(typeof(AiSearchHistory.ProtectedHistory))]
[JsonSerializable(typeof(List<AiHistoryEntry>))]
[JsonSerializable(typeof(AiHistoryEntry[]))]
internal partial class AiSettingsJson : JsonSerializerContext;
