using System.Text.Json.Serialization;

namespace STools.Contracts;

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal partial class ContractsJson : JsonSerializerContext;
