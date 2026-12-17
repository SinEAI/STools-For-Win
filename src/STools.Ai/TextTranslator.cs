using STools.Contracts;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace STools.Ai;

public enum TextTranslateMode
{
    Off = 0,
    Bing = 1,
    Ai = 2
}

public sealed record TextTranslationResult(
    string SourceText,
    string TranslatedText,
    string TargetLanguage,
    string ProviderLabel,
    bool UsedAi);

/// <summary>
/// 独立纯文本双向翻译器（零 UI / 零屏幕 OCR 耦合）：支持免配置异步 Bing 双向互译与统一 STools.Ai 文字槽位。
/// </summary>
public sealed partial class TextTranslator(AiServices services, AiClient ai, HttpClient? transport = null)
{
    private const string BrowserUa = BingBrowser.UserAgent;

    private const string ZhToEnSystemPrompt =
        "你是精准地道的中译英助手。直接输出最自然准确的英文译文：若是单个词汇或技术概念，给出最地道简洁的英文表达；若是短语或句子，输出自然地道的英文。只输出译文本身，不要加引号、前缀或解释。";

    private const string ForeignToZhSystemPrompt =
        "你是精准地道的外译中助手。将用户输入的外文准确自然地译为简体中文：若是单个常见词，可给出最核心的 1 至 3 个简明中文词义（以「；」分隔）；若是短语或句子，直接输出通顺自然的简体中文译文。只输出译文本身，不要加引号、前缀或解释。";

    private static readonly HttpClient SharedBingHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = true,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = true
    })
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    private sealed record BingAuthToken(string Host, string Ig, string Iid, string Key, string Token, DateTime ExpiresUtc);

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private const int CacheBudget = 1024 * 1024;
    private readonly object _cacheLock = new();
    private readonly Dictionary<string, TextTranslationResult> _cache = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, int Bytes)> _cacheOrder = new();
    private int _cacheBytes;
    private volatile BingAuthToken? _bingToken;
    private int _bingSeq;

    private HttpClient BingHttp => transport ?? SharedBingHttp;

    public static string DescribeError(TextTranslateMode mode, Exception ex)
    {
        var e = ex.InnerException ?? ex;
        if (mode == TextTranslateMode.Bing)
        {
            if (e is HttpRequestException http)
            {
                return http.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "Bing 翻译暂时受限，请稍后重试或切换为 AI 翻译。",
                    null => "无法连接 Bing 翻译，请检查网络或切换为 AI 翻译。",
                    _ => $"Bing 翻译服务暂不可用（HTTP {(int)http.StatusCode}），请稍后重试。"
                };
            }
            if (e is TaskCanceledException or TimeoutException)
                return "Bing 翻译请求超时，请稍后重试。";
        }
        return AiClient.Describe(ex);
    }

    public bool IsAvailable(TextTranslateMode mode)
    {
        if (mode == TextTranslateMode.Off || services.OfflineMode) return false;
        if (mode == TextTranslateMode.Ai) return services.CurrentForSlot(AiSlot.TranslationText) != null;
        return true;
    }

    public static string DetectTargetLanguage(string text)
    {
        int han = 0, otherLetters = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            int v = rune.Value;
            if ((v >= 0x4E00 && v <= 0x9FFF) || (v >= 0x3400 && v <= 0x4DBF) || (v >= 0x20000 && v <= 0x2CEAF))
                han++;
            else if (Rune.IsLetter(rune))
                otherLetters++;
        }
        return han > 0 && han * 2 >= otherLetters ? "en" : "zh-Hans";
    }

    public bool TryGetCached(string text, TextTranslateMode mode, out TextTranslationResult? cached, string? targetLanguage = null)
    {
        cached = null;
        if (!IsAvailable(mode)) return false;
        var clean = text.Trim();
        if (clean.Length == 0) return false;
        string target = targetLanguage ?? DetectTargetLanguage(clean);
        string identity = CacheKey(clean, target, mode);
        lock (_cacheLock) return _cache.TryGetValue(identity, out cached);
    }

    public async Task<TextTranslationResult> TranslateAsync(string text, TextTranslateMode mode, CancellationToken ct, string? targetLanguage = null)
    {
        var clean = text.Trim();
        if (clean.Length is 0 or > 4000)
            throw new ArgumentException("翻译文本长度需在 1 到 4000 个字符之间。");
        if (services.OfflineMode)
            throw new InvalidOperationException("已开启纯离线模式，在线翻译已暂停。");
        if (mode == TextTranslateMode.Off)
            throw new InvalidOperationException("搜索翻译已关闭。");

        string target = targetLanguage ?? DetectTargetLanguage(clean);
        string key = CacheKey(clean, target, mode);
        lock (_cacheLock)
            if (_cache.TryGetValue(key, out var hit)) return hit;

        using var online = services.LinkOnlineRequest(ct);
        TextTranslationResult result = mode == TextTranslateMode.Ai
            ? await TranslateWithAiAsync(clean, target, online.Token).ConfigureAwait(false)
            : await TranslateWithBingAsync(clean, target, online.Token).ConfigureAwait(false);

        int bytes = 192 + 2 * (key.Length + clean.Length + result.TranslatedText.Length + result.ProviderLabel.Length);
        lock (_cacheLock)
        {
            if (bytes <= CacheBudget && !_cache.ContainsKey(key))
            {
                while (_cacheBytes + bytes > CacheBudget && _cacheOrder.TryDequeue(out var oldest))
                {
                    _cache.Remove(oldest.Key);
                    _cacheBytes -= oldest.Bytes;
                }
                _cache.Add(key, result);
                _cacheOrder.Enqueue((key, bytes));
                _cacheBytes += bytes;
            }
        }
        return result;
    }

    private string CacheKey(string text, string target, TextTranslateMode mode)
    {
        if (mode == TextTranslateMode.Ai && services.CurrentForSlot(AiSlot.TranslationText) is { } p)
            return $"ai:{p.Id}:{p.ModelForCapability(AiCapability.FastText)}:{target}:{text}";
        return $"bing:{target}:{text}";
    }

    private async Task<TextTranslationResult> TranslateWithAiAsync(string text, string target, CancellationToken ct)
    {
        var profile = services.CurrentForSlot(AiSlot.TranslationText)
            ?? throw new InvalidOperationException("请先在「AI 服务」中为「文字翻译」选择可用连接，或切换为 Bing 翻译。");
        string sys = target == "en" ? ZhToEnSystemPrompt : ForeignToZhSystemPrompt;
        string output = await ai.CompleteSlotAsync(AiSlot.TranslationText, sys, text, null, 0.2, false, ct).ConfigureAwait(false);
        string cleaned = output.Trim();
        if (cleaned.Length >= 2 &&
            ((cleaned[0] == '"' && cleaned[^1] == '"') || (cleaned[0] == '“' && cleaned[^1] == '”')) &&
            !text.StartsWith('"') && !text.StartsWith('“'))
        {
            cleaned = cleaned[1..^1].Trim();
        }
        return new TextTranslationResult(
            text,
            cleaned,
            target,
            $"{profile.Name} · {profile.ModelForCapability(AiCapability.FastText)}",
            UsedAi: true);
    }

    private async Task<TextTranslationResult> TranslateWithBingAsync(string text, string target, CancellationToken ct)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var tok = await EnsureBingTokenAsync(force: attempt > 0, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            int seq = Interlocked.Increment(ref _bingSeq);
            string url = $"{tok.Host}/ttranslatev3?isVertical=1&IG={tok.Ig}&IID={tok.Iid}.{seq}";
            string form = $"fromLang=auto-detect&to={Uri.EscapeDataString(target)}&key={Uri.EscapeDataString(tok.Key)}&token={Uri.EscapeDataString(tok.Token)}&text={Uri.EscapeDataString(text)}";

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.UserAgent.ParseAdd(BrowserUa);
            req.Headers.Referrer = new Uri(tok.Host + "/translator");
            req.Content = new StringContent(form, Encoding.UTF8, "application/x-www-form-urlencoded");

            using var resp = await BingHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode && attempt == 0) continue;
            resp.EnsureSuccessStatusCode();

            string body = await HttpResponseBody.ReadTextAsync(resp.Content, 2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            if (TryParseBingTranslation(body, out var translated))
            {
                string dirLabel = target == "en" ? "Bing · 中译英" : "Bing · 译中";
                return new TextTranslationResult(text, translated, target, dirLabel, UsedAi: false);
            }
            if (attempt > 0)
                throw new InvalidDataException("Bing 翻译服务返回了意外格式，请稍后重试。");
        }
        throw new HttpRequestException("无法连接 Bing 翻译服务。");
    }

    internal static bool TryParseBingTranslation(string json, out string translated)
    {
        translated = "";
        if (string.IsNullOrWhiteSpace(json) || json[0] != '[') return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0) return false;
            var first = doc.RootElement[0];
            if (!first.TryGetProperty("translations", out var trs) || trs.ValueKind != JsonValueKind.Array || trs.GetArrayLength() == 0)
                return false;
            var sb = new StringBuilder();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("translations", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0 &&
                    arr[0].TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(t.GetString());
                }
            }
            translated = sb.ToString().Trim();
            return translated.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<BingAuthToken> EnsureBingTokenAsync(bool force, CancellationToken ct)
    {
        var current = _bingToken;
        if (!force && current != null && DateTime.UtcNow < current.ExpiresUtc)
            return current;

        await _tokenGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            current = _bingToken;
            if (!force && current != null && DateTime.UtcNow < current.ExpiresUtc)
                return current;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.bing.com/translator");
            req.Headers.UserAgent.ParseAdd(BrowserUa);

            using var resp = await BingHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string html = await HttpResponseBody.ReadTextAsync(resp.Content, 2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
            var finalUri = resp.RequestMessage?.RequestUri ?? new Uri("https://www.bing.com/translator");
            string host = $"{finalUri.Scheme}://{finalUri.Host}";

            var igMatch = IgRegex().Match(html);
            var iidMatch = IidRegex().Match(html);
            var helperMatch = AbuseHelperRegex().Match(html);
            if (!igMatch.Success || !helperMatch.Success)
                throw new InvalidDataException("获取 Bing 翻译令牌失败。");

            double ttlMs = double.TryParse(helperMatch.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Max(60_000, parsed - 300_000)
                : 600_000;

            var next = new BingAuthToken(
                host,
                igMatch.Groups[1].Value,
                iidMatch.Success ? iidMatch.Groups[1].Value : "translator.5023",
                helperMatch.Groups[1].Value,
                helperMatch.Groups[2].Value,
                DateTime.UtcNow.AddMilliseconds(ttlMs));
            _bingToken = next;
            return next;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    [GeneratedRegex(@"IG:""([^""]+)""")]
    private static partial Regex IgRegex();

    [GeneratedRegex(@"data-iid=""(translator\.\d+)""")]
    private static partial Regex IidRegex();

    [GeneratedRegex(@"params_AbusePreventionHelper\s*=\s*\[(\d+),""([^""]+)"",(\d+)\]")]
    private static partial Regex AbuseHelperRegex();
}
