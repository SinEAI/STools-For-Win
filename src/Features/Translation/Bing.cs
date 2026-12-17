using System.Net.Http;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace STools.Features.Translation;

public static class Bing
{
    const string UA = STools.Ai.BingBrowser.UserAgent;
    sealed record BingToken(string Host, string Ig, string Iid, string Key, string Token, DateTime Expires);
    static volatile BingToken _token;
    static int seq;
    static int prewarming;
    static readonly object lk = new object();

    static System.Threading.Timer keeper;
    public static void Warmup()
    {
        // 启动时预取令牌，之后每 5 分钟检查一次，提前刷新，避免用的时候再等
        lock (lk)
        {
            keeper?.Dispose();
            keeper = new System.Threading.Timer(_ => { try { Ensure(false); } catch { } }, null, 0, 5 * 60 * 1000);
        }
    }

    /// <summary>按需轻预热：仅在 Token 缺失或临期时后台异步拉取一次，不常驻后台定时器。</summary>
    public static void PrewarmIfNeeded(STools.Ai.AiServices services)
    {
        var snap = _token;
        if (snap != null && DateTime.Now < snap.Expires) return;
        if (Interlocked.CompareExchange(ref prewarming, 1, 0) != 0) return;
        Task.Run(() =>
        {
            try
            {
                using var request = services.LinkOnlineRequest(default);
                TranslationEnvironment.Cancellation = request.Token;
                Ensure(false);
            }
            catch { }
            finally { Volatile.Write(ref prewarming, 0); }
        });
    }

    public static void Stop()
    {
        lock (lk)
        {
            keeper?.Dispose();
            keeper = null;
        }
    }

    static BingToken Ensure(bool force)
    {
        var snap = _token;
        if (!force && snap != null && DateTime.Now < snap.Expires) return snap;
        lock (lk)
        {
            snap = _token;
            if (!force && snap != null && DateTime.Now < snap.Expires) return snap;
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.bing.com/translator");
            request.Headers.UserAgent.ParseAdd(UA);
            var response = TranslationHttp.Send(request, TimeSpan.FromSeconds(10));
            string html = response.Body;
            string host = response.Uri.Scheme + "://" + response.Uri.Host;
            var m1 = Regex.Match(html, "IG:\"([^\"]+)\"");
            var m2 = Regex.Match(html, "data-iid=\"(translator\\.\\d+)\"");
            var m3 = Regex.Match(html, "params_AbusePreventionHelper\\s*=\\s*\\[(\\d+),\"([^\"]+)\",(\\d+)\\]");
            if (!m1.Success || !m3.Success) throw new Exception("获取 Bing 令牌失败");
            var next = new BingToken(
                host,
                m1.Groups[1].Value,
                m2.Success ? m2.Groups[1].Value : "translator.5023",
                m3.Groups[1].Value,
                m3.Groups[2].Value,
                DateTime.Now.AddMilliseconds(Math.Max(60000, double.Parse(m3.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) - 600000)));
            _token = next;
            return next;
        }
    }

    static string Post(string text, string from)
    {
        for (int attempt = 0; ; attempt++)
        {
            var tok = Ensure(attempt > 0);
            string url = tok.Host + "/ttranslatev3?isVertical=1&IG=" + tok.Ig + "&IID=" + tok.Iid + "." + Interlocked.Increment(ref seq);
            string body = "fromLang=" + from + "&to=" + Config.Target + "&key=" + tok.Key
                + "&token=" + Uri.EscapeDataString(tok.Token) + "&text=" + Uri.EscapeDataString(text);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.UserAgent.ParseAdd(UA);
            request.Headers.Referrer = new Uri(tok.Host + "/translator");
            request.Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded");
            string json = TranslationHttp.Send(request, TimeSpan.FromSeconds(15)).Body;
            if (json.StartsWith("["))
            {
                try
                {
                    if (new JavaScriptSerializer().DeserializeObject(json) is object[] arr && arr.Length > 0 &&
                        arr[0] is Dictionary<string, object> first &&
                        first.TryGetValue("translations", out var trObj) && trObj is object[] tr && tr.Length > 0 &&
                        tr[0] is Dictionary<string, object> tr0 &&
                        tr0.TryGetValue("text", out var txtObj) && txtObj is string translated &&
                        !string.IsNullOrWhiteSpace(translated))
                    {
                        return translated;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidCastException or KeyNotFoundException or IndexOutOfRangeException or System.Text.Json.JsonException)
                {
                    if (attempt >= 1) throw new Exception("Bing 返回格式异常", ex);
                    continue;
                }
            }
            if (attempt >= 1) throw new InvalidDataException("Bing 翻译服务未返回有效译文。");
        }
    }

    // 译文缓存：同一界面反复翻译时，菜单、按钮等不变的文字直接命中
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> cache =
        new System.Collections.Concurrent.ConcurrentDictionary<string, string>();

    public static void TranslateAll(List<Block> blocks)
    {
        if (cache.Count > 5000) cache.Clear();
        var todo = new List<List<Block>>();
        foreach (var grp in blocks.GroupBy(b => b.Text))
        {
            string t;
            if (cache.TryGetValue(grp.Key, out t)) { foreach (var b in grp) b.Bing = t; }
            else todo.Add(grp.ToList());
        }

        // 按长度打包（换行分隔），多个请求并行；包小一些并行度更高、总耗时更短
        const int Limit = 400;
        var chunks = new List<List<List<Block>>>();
        var cur = new List<List<Block>>(); int len = 0;
        foreach (var g in todo)
        {
            int l = Key(g).Length + 1;
            if (cur.Count > 0 && len + l > Limit) { chunks.Add(cur); cur = new List<List<Block>>(); len = 0; }
            cur.Add(g); len += l;
        }
        if (cur.Count > 0) chunks.Add(cur);

        Action<List<Block>, string> set = (g, t) =>
        {
            t = t.Trim();
            cache[Key(g)] = t;
            foreach (var b in g) b.Bing = t;
        };
        Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = TranslationEnvironment.Cancellation }, chunk =>
        {
            if (chunk.Count == 1 && Key(chunk[0]).Length > 900)
            {
                // Keep a single cache entry for the complete block, only after every part succeeds.
                var result = new StringBuilder();
                foreach (string part in SplitLongText(Key(chunk[0])))
                {
                    if (string.IsNullOrWhiteSpace(part)) continue;
                    string translated = Post(part, "auto-detect").Trim();
                    if (result.Length > 0 && Text.NeedSpace(result[^1], translated[0])) result.Append(' ');
                    result.Append(translated);
                }
                set(chunk[0], result.ToString());
                return;
            }
            var res = Post(string.Join("\n", chunk.Select(Key)), "auto-detect").Split('\n');
            if (res.Length == chunk.Count && !res.Any(string.IsNullOrWhiteSpace))
                for (int i = 0; i < chunk.Count; i++) set(chunk[i], res[i]);
            else
                Parallel.ForEach(chunk, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = TranslationEnvironment.Cancellation }, g => set(g, Post(Key(g), "auto-detect").Replace("\n", " ")));
        });
    }

    static string Key(List<Block> g) => g[0].Text;

    static IEnumerable<string> SplitLongText(string text)
    {
        int start = 0;
        while (text.Length - start > 900)
        {
            int end = start + 900;
            for (int i = end - 1; i >= start + 450; i--)
            {
                if (char.IsWhiteSpace(text[i])) { end = i + 1; break; }
            }
            if (char.IsHighSurrogate(text[end - 1])) end--;
            yield return text[start..end];
            start = end;
        }
        if (start < text.Length) yield return text[start..];
    }
}

// ---------------- 贴图渲染 ----------------
