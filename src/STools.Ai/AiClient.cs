using STools.Contracts;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace STools.Ai;

public sealed class AiClient(AiServices services, HttpClient? transport = null)
{
    private const string TinyPngDataUri =
        "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private static readonly HttpClient SharedClient = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal HttpClient Http => transport ?? SharedClient;

    public AiTranslation ConnectForTranslation(bool image) =>
        new(this, services.ConnectSlot(image ? AiSlot.TranslationVision : AiSlot.TranslationText), image);

    public async Task<string> TestAsync(AiProfile profile, string key, CancellationToken token)
    {
        var connection = services.TestConnection(profile, key);
        await CompleteAsync(connection, "", "Reply with OK.", null, 0, false, token).ConfigureAwait(false);
        return connection.Model;
    }

    /// <summary>逐项验证当前表单中填写的文字、视觉与问答模型能力。</summary>
    public async Task<IReadOnlyList<string>> TestCapabilitiesAsync(AiProfile profile, string key, CancellationToken token)
    {
        var connections = services.AllDraftConnections(profile, key);
        var verified = new List<string>(connections.Count);
        var testedTextModels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (cap, conn) in connections)
        {
            switch (cap)
            {
                case AiCapability.FastText:
                    await CompleteAsync(conn, "", "Reply with OK.", null, 0, false, token).ConfigureAwait(false);
                    testedTextModels.Add(conn.Model);
                    verified.Add($"文字 ({conn.Model})");
                    break;
                case AiCapability.Vision:
                    await CompleteAsync(conn, "", "Reply with OK.", TinyPngDataUri, 0, false, token).ConfigureAwait(false);
                    verified.Add($"视觉 ({conn.Model})");
                    break;
                case AiCapability.WebSearch:
                    if (conn.Profile.Provider == AiProvider.Compatible && testedTextModels.Contains(conn.Model))
                    {
                        verified.Add($"随手搜 ({conn.Model})");
                    }
                    else
                    {
                        using var searchTimeout = services.LinkOnlineRequest(token);
                        searchTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                        try
                        {
                            await AiWebSearch.RunAsync(Http, conn, "2+2=?", null, searchTimeout.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested && !services.OfflineMode)
                        {
                            throw new TimeoutException("随手搜测试超时，请检查接口地址与模型。");
                        }
                        catch (JsonException)
                        {
                            throw new InvalidDataException("随手搜测试响应格式无法解析。");
                        }
                        verified.Add($"随手搜 ({conn.Model})");
                    }
                    break;
            }
        }
        return verified;
    }

    public async Task<AiAnswer> SearchAsync(string question, IProgress<string>? progress, CancellationToken token)
    {
        question = question.Trim();
        if (question.Length is 0 or > 8192)
            throw new ArgumentException("请输入 1 到 8192 个字符作为问题。");
        token.ThrowIfCancellationRequested();
        var connection = services.ConnectSlot(AiSlot.QuickSearch);
        using var timeout = services.LinkOnlineRequest(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            return await AiWebSearch.RunAsync(Http, connection, question, progress, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !services.OfflineMode)
        {
            throw new TimeoutException("随手搜请求超时，请重试。");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("随手搜响应格式无法解析，请重试。");
        }
    }

    public Task<string> CompleteSlotAsync(AiSlot slot, string system, string prompt, string? image,
        double temperature, bool jsonOutput, CancellationToken token)
    {
        var connection = services.ConnectSlot(slot);
        return CompleteAsync(connection, system, prompt, image, temperature, jsonOutput, token);
    }

    internal async Task<string> CompleteAsync(AiConnection connection, string system, string prompt, string? image,
        double temperature, bool jsonOutput, CancellationToken token)
    {
        JsonNode userContent = JsonValue.Create(prompt)!;
        if (image != null)
        {
            var imageUrl = new JsonObject { ["url"] = image };
            if (connection.Profile.Provider != AiProvider.DashScope) imageUrl["detail"] = "high";
            userContent = new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = prompt },
                new JsonObject { ["type"] = "image_url", ["image_url"] = imageUrl });
        }

        var user = new JsonObject { ["role"] = "user", ["content"] = userContent };
        var messages = system.Length == 0 ? new JsonArray(user) : new JsonArray(
            new JsonObject { ["role"] = "system", ["content"] = system }, user);
        var body = new JsonObject
        {
            ["model"] = connection.Model,
            ["temperature"] = temperature,
            ["max_tokens"] = jsonOutput ? 8000 : 512,
            ["messages"] = messages
        };
        switch (connection.Profile.Provider)
        {
            case AiProvider.DeepSeek: body["thinking"] = new JsonObject { ["type"] = "disabled" }; break;
            case AiProvider.DashScope: body["enable_thinking"] = false; break;
        }
        if (jsonOutput) body["response_format"] = new JsonObject { ["type"] = "json_object" };
        var path = connection.Profile.Provider == AiProvider.DashScope
            ? "/compatible-mode/v1/chat/completions" : "/chat/completions";

        using var timeout = services.LinkOnlineRequest(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(image != null ? 85 : 50));
        using var request = Request(connection, path, body);
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await HttpResponseBody.ReadTextAsync(response.Content, 1024 * 1024, timeout.Token).ConfigureAwait(false));
            var choice = json.RootElement.Field("choices").Items().FirstOrDefault();
            var reason = choice.Field("finish_reason").Text();
            var text = choice.Field("message").Field("content").Text();
            if ((reason.Length != 0 && reason != "stop") || (!jsonOutput && string.IsNullOrWhiteSpace(text)))
                throw new InvalidDataException("模型未返回完整内容，请检查模型设置后重试。");
            return text;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !services.OfflineMode)
        {
            throw new TimeoutException("模型响应超时，请重试。");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("服务响应格式无法解析。");
        }
    }

    internal static HttpRequestMessage Request(AiConnection connection, string path, JsonObject body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, connection.Profile.Address + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.Key);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, AiRequestJson.Default.JsonObject));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return request;
    }

    public static string Describe(Exception error)
    {
        if (error is HttpRequestException http)
            return http.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "服务拒绝访问，请检查 API Key 和模型权限。",
                HttpStatusCode.PaymentRequired => "账户余额不足，请检查服务额度。",
                HttpStatusCode.TooManyRequests => "请求过多或额度受限，请稍后再试。",
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound => "服务拒绝请求，请检查接口地址、模型及其能力。",
                null => "无法连接服务，请检查网络和接口地址。",
                _ => $"服务返回 HTTP {(int)http.StatusCode}。"
            };
        return error.Message;
    }
}

public sealed class AiTranslation
{
    private readonly AiClient _client;
    private readonly AiConnection _connection;
    private readonly bool _image;

    internal AiTranslation(AiClient client, AiConnection connection, bool image)
    {
        _client = client;
        _connection = connection;
        _image = image;
    }

    public string CacheIdentity => $"{_connection.Profile.Id}|{_connection.Profile.Address}|{_connection.Model}";

    public Task<string> TranslateAsync(string system, string prompt, string? image, double temperature, CancellationToken token)
    {
        if (_image != (image != null)) throw new InvalidOperationException("请求内容与翻译方式不一致。");
        return _client.CompleteAsync(_connection, system, prompt, image, temperature, true, token);
    }
}

internal static class AiJson
{
    public static JsonElement Field(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    public static string Text(this JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "";

    public static IEnumerable<JsonElement> Items(this JsonElement element) =>
        element.ValueKind == JsonValueKind.Array ? element.EnumerateArray() : [];
}
