using System.Text.Json.Serialization;

namespace STools.Ai;

[JsonSerializable(typeof(System.Text.Json.Nodes.JsonObject))]
internal partial class AiRequestJson : JsonSerializerContext;
