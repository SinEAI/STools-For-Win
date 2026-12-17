using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using STools.Ai;
using STools.Platform.Windows;

namespace STools.Features.Translation;

public readonly record struct ModeTranslateOutcome(bool Translated, int MissingCount, bool HadPartialError);

public static class Modes
{
    public const string Bing = "bing", Ai = "deepseek", Vision = "vision", Free = "free", VisionFree = "vision_free";
    public static readonly string[] All = { Bing, Ai, Vision, Free, VisionFree };

    public static bool ScreenshotEnabled => Settings.Current.VisionEnabled;
    public static bool ParaphraseEnabled => Settings.Current.ParaphraseEnabled;

    public static bool SendsScreenshot(string m) { return m == Vision || m == VisionFree; }
    public static bool IsParaphrase(string m) { return m == Free || m == VisionFree; }
    public static bool UsesAi(string m) => m == Ai || m == Vision || m == Free || m == VisionFree;

    // 该模式对应的增强开关是否都已打开
    public static bool Unlocked(string m, bool screenshot, bool paraphrase)
    {
        if (!All.Contains(m)) return false;
        if (SendsScreenshot(m) && !screenshot) return false;
        if (IsParaphrase(m) && !paraphrase) return false;
        return true;
    }

    // 设置里保存的完整 modes（不按增强开关过滤，用于设置页回显与排序而不丢失已保存的增强模式）
    public static List<string> RawConfigured()
    {
        var list = new List<string>();
        var configured = Settings.Current.Modes ?? ["bing", "deepseek"];
        foreach (var entry in configured)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            foreach (var raw in entry.Split(new[] { ',', '，', ' ', ';', '、' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string m = Normalize(raw);
                if (m != null && !list.Contains(m)) list.Add(m);
            }
        }
        if (list.Count == 0) list.Add(Bing);
        return list;
    }

    // 设置里的 modes（只保留开关已打开的）：空格 / → 按这个顺序轮换，第一个是默认显示的模式
    // 若用户只选了增强模式且随后关闭了对应开关，返回空列表而不是静默回退到 Bing 发送文字
    public static List<string> Configured()
    {
        bool shot = ScreenshotEnabled, para = ParaphraseEnabled;
        return RawConfigured().Where(m => Unlocked(m, shot, para)).ToList();
    }

    public static List<string> Cycle(AiServices services)
    {
        var list = Configured();
        var usable = list.Where(m => Available(m, services, out _)).ToList();
        return usable.Count > 0 ? usable : list;
    }

    static string Normalize(string s)
    {
        s = s.Trim().ToLowerInvariant();
        if (s == "bing") return Bing;
        if (s == "deepseek" || s == "ds" || s == "ai" || s == "api") return Ai;
        if (s == "vision" || s == "screenshot" || s == "截图") return Vision;
        if (s == "free" || s == "paraphrase" || s == "意译" || s == "文字意译") return Free;
        if (s == "vision_free" || s == "截图意译") return VisionFree;
        return null;
    }

    public static string Label(string m)
    {
        switch (m)
        {
            case Bing: return "Bing 翻译";
            case Ai: return "AI 文字翻译";
            case Vision: return "AI 截图翻译";
            case Free: return "AI 文字意译";
            case VisionFree: return "AI 截图意译";
            default: return "未启用";
        }
    }

    public static string Description(string m)
    {
        switch (m)
        {
            case Bing: return "在线整句翻译，无需配置模型";
            case Ai: return "仅发送识别文字，按原意准确翻译";
            case Vision: return "发送区域截图，结合版面与上下文修正识别误差";
            case Free: return "仅发送识别文字，用通俗自然的中文解释含义";
            default: return "发送区域截图，用通俗自然的中文解释含义";
        }
    }

    public static bool Available(string m, AiServices services, out string why)
    {
        why = null;
        if (!All.Contains(m)) { why = "未知翻译模式"; return false; }
        if (services.OfflineMode)
        {
            why = "已开启纯离线模式，联网翻译已暂停。";
            return false;
        }
        if (UsesAi(m) && services.Current(SendsScreenshot(m) ? AiUse.Image : AiUse.Text) == null)
        {
            why = "请在屏幕翻译中选择 AI 连接。";
            return false;
        }
        return true;
    }

    // 带截图的模式：全部文字交给 DeepSeek 自己判断要不要翻；其他模式只翻本地判断需要翻的段落
    public static bool Translate(string m, List<Block> blocks, string app, NativeBitmap screenshot, AiTranslation connection) =>
        TranslateAsync(m, blocks, app, screenshot, connection, TranslationEnvironment.Cancellation).GetAwaiter().GetResult();

    public static async Task<bool> TranslateAsync(string m, List<Block> blocks, string app, NativeBitmap screenshot, AiTranslation connection, CancellationToken ct) =>
        (await TranslateDetailedAsync(m, blocks, app, screenshot, connection, ct).ConfigureAwait(false)).Translated;

    public static async Task<ModeTranslateOutcome> TranslateDetailedAsync(string m, List<Block> blocks, string app, NativeBitmap screenshot, AiTranslation connection, CancellationToken ct)
    {
        var todo = SendsScreenshot(m) ? blocks : blocks.Where(b => !b.Skip).ToList();
        if (todo.Count == 0) return new ModeTranslateOutcome(false, 0, false);
        if (m == Bing)
        {
            await Task.Run(() => global::STools.Features.Translation.Bing.TranslateAll(todo), ct).ConfigureAwait(false);
            return new ModeTranslateOutcome(true, 0, false);
        }
        if (UsesAi(m))
        {
            var summary = await Llm.TranslateBatchAsync(connection, todo, app, SendsScreenshot(m) ? screenshot : null, IsParaphrase(m), ct).ConfigureAwait(false);
            return new ModeTranslateOutcome(true, summary.MissingCount, summary.HadPartialError);
        }
        return new ModeTranslateOutcome(true, 0, false);
    }

    public static string Pick(Block b, string m)
    {
        switch (m)
        {
            case Bing: return b.Bing;
            case Ai: return b.Ai;
            case Vision: return b.Vision;
            case Free: return b.Free;
            default: return b.VisionFree;
        }
    }

    internal static void Clear(Block block, string mode)
    {
        switch (mode)
        {
            case Ai: block.Ai = null; break;
            case Vision: block.Vision = null; break;
            case Free: block.Free = null; break;
            case VisionFree: block.VisionFree = null; break;
        }
    }

    // 出错原因转成一句人话，显示在画面上
    public static string Describe(Exception ex)
    {
        var e = ex.InnerException ?? ex;
        if (e is System.Net.Http.HttpRequestException http)
            return http.StatusCode switch { System.Net.HttpStatusCode.Unauthorized => "API Key 无效（HTTP 401）", System.Net.HttpStatusCode.PaymentRequired => "账户余额不足（HTTP 402）", System.Net.HttpStatusCode.TooManyRequests => "请求太频繁，请稍后再试（HTTP 429）", null => "网络连接失败", _ => "翻译服务返回 HTTP " + (int)http.StatusCode };
        if (e is System.Threading.Tasks.TaskCanceledException) return "请求已取消或超时";
        var we = e as WebException;
        if (we != null)
        {
            var hr = we.Response as HttpWebResponse;
            if (hr != null)
            {
                int code = (int)hr.StatusCode;
                if (code == 400) return "请求被拒绝，请检查模型名称（HTTP 400）";
                if (code == 401) return "API Key 无效（HTTP 401）";
                if (code == 402) return "账户余额不足（HTTP 402）";
                if (code == 422) return "参数错误，请检查模型名称（HTTP 422）";
                if (code == 429) return "请求太频繁，请稍后再试（HTTP 429）";
                if (code >= 500) return "服务器繁忙，请稍后再试（HTTP " + code + "）";
                return "HTTP " + code;
            }
            if (we.Status == WebExceptionStatus.Timeout) return "请求超时";
            return "网络连接失败";
        }
        string msg = e.Message;
        return msg.Length > 40 ? msg.Substring(0, 40) + "…" : msg;
    }
}

// ---------------- DeepSeek 翻译（/chat/completions，JSON 输出，关闭思考模式） ----------------
