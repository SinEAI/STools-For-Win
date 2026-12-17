using System.Text.Json.Serialization;

namespace STools.Features.Search;

// The standalone settings file uses numeric enum values. The module store writes names.
[JsonSourceGenerationOptions(IncludeFields = true, PropertyNameCaseInsensitive = true, WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal partial class SearchFileSettingsJson : JsonSerializerContext;

[JsonSourceGenerationOptions(IncludeFields = true, WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal partial class SearchModuleJson : JsonSerializerContext;

[JsonSourceGenerationOptions(IncludeFields = true, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(PersistedAppCatalog))]
[JsonSerializable(typeof(UsagePayload))]
internal partial class SearchCatalogJson : JsonSerializerContext;
