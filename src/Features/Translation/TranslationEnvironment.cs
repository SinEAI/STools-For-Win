using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using STools.Contracts;

namespace STools.Features.Translation;

public static class Config
{
    public const string AppName = "STools";
    public const string Target = "zh-Hans";
    public const string FontName = "Microsoft YaHei UI";
    public static string BaseDir => Path.Combine(AppPaths.SettingsDirectory, "Translation");
}

public static class TranslationEnvironment
{
    private static readonly AsyncLocal<CancellationToken> CurrentCancellation = new();
    public static CancellationToken Cancellation { get => CurrentCancellation.Value; internal set => CurrentCancellation.Value = value; }
    public static void Trace(string message) => System.Diagnostics.Debug.WriteLine(message);
    public static void Initialize()
    {
        Settings.Reload();
    }
}

/// <summary>Zero-reflection JSON object serializer/deserializer compatible with NativeAOT.</summary>
internal sealed class JavaScriptSerializer
{
    public int MaxJsonLength { get; set; } = 16 * 1024 * 1024;

    public string Serialize(object value)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            WriteValue(writer, value);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static void WriteValue(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case float f:
                writer.WriteNumberValue(f);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            case IDictionary<string, object> dictObj:
                writer.WriteStartObject();
                foreach (var kv in dictObj)
                {
                    writer.WritePropertyName(kv.Key);
                    WriteValue(writer, kv.Value);
                }
                writer.WriteEndObject();
                break;
            case IDictionary<string, string> dictStr:
                writer.WriteStartObject();
                foreach (var kv in dictStr)
                {
                    writer.WriteString(kv.Key, kv.Value);
                }
                writer.WriteEndObject();
                break;
            case IDictionary rawDict:
                writer.WriteStartObject();
                foreach (DictionaryEntry entry in rawDict)
                {
                    writer.WritePropertyName(entry.Key?.ToString() ?? "");
                    WriteValue(writer, entry.Value);
                }
                writer.WriteEndObject();
                break;
            case IEnumerable seq:
                writer.WriteStartArray();
                foreach (var item in seq)
                    WriteValue(writer, item);
                writer.WriteEndArray();
                break;
            default:
                writer.WriteStringValue(value.ToString());
                break;
        }
    }

    public object DeserializeObject(string json)
    {
        if (json.Length > MaxJsonLength) throw new InvalidDataException("翻译响应超过大小限制。");
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64 });
        return Convert(document.RootElement);
    }

    private static object Convert(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => value.EnumerateObject().ToDictionary(p => p.Name, p => Convert(p.Value)),
        JsonValueKind.Array => value.EnumerateArray().Select(Convert).ToArray(),
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.TryGetInt64(out var number) ? (object)number : value.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };
}
