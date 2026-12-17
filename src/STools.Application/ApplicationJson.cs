using System.Text.Json.Serialization;

namespace STools.Application;

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(GeneralSettings))]
internal partial class ApplicationJson : JsonSerializerContext;
