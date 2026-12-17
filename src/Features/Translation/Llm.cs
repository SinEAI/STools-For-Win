using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using STools.Ai;
using STools.Platform.Windows;

namespace STools.Features.Translation;

public readonly record struct LlmTranslateSummary(int TotalCount, int TranslatedCount, int MissingCount, bool HadPartialError);

public static class Llm
{
    const string SystemPrompt =
@"你是专业的英译中译者，负责翻译用户电脑屏幕上经 OCR 识别出的英文文字。译文会覆盖贴回屏幕原位置，供中文读者直接阅读。

## 输入
一个 JSON 对象：
- app：截图时的前台程序名（可能为空），用于判断语境，例如浏览器、Word、PDF 阅读器、IDE、游戏。
- segments：同一屏幕上按阅读顺序排列的文字段，每段有 id 和 text。

## 输出（json）
只输出一个 json 对象：键是每个 segment 的 id，值是该段的中文译文。
- 必须覆盖全部 id，不能遗漏、合并或拆分段落。
- 值里只能是译文本身：不要附带原文、拼音、注释、括号补充说明，不要写“这是……”“译文：”之类的前缀。
- json 对象之外不要输出任何文字。

## 翻译要求
1. 先通读全部段落，判断内容类型和领域（软件界面、网页、新闻、学术论文、技术文档、法律合同、医学、金融、游戏、聊天、小说等），再按该领域的术语和中文表达习惯翻译。同一屏幕的段落互为上下文，用它来消除歧义。
2. 准确、通顺、地道：意思完整，不漏译，不添加原文没有的信息；使用自然的简体中文，避免翻译腔和逐词直译；语气和正式程度与原文一致。
3. 按文本类型调整风格：
   - 界面元素（按钮、菜单、标签、状态提示）：简洁，采用主流中文软件的惯用译法（如 Settings→设置、Sign in→登录、Save changes→保存更改），不加句号。
   - 标题：简洁有力，不加句号。
   - 正文、说明：完整通顺的句子。
   - 对话、社交媒体：口语化、自然。
   - 学术、法律、医学、金融等：严谨规范，使用该领域的标准译名。
4. 保留原样、不翻译：没有通行译名的人名，品牌和产品名，代码、命令、变量名、文件名、路径、网址、邮箱、快捷键、版本号、占位符（如 {name}、%s）。有通行中文译名的人名、地名、机构名使用通行译名。
5. 输入来自 OCR，可能有识别错误：字母混淆（l/I/1、O/0、rn/m）、单词被拆开或粘连、一句话被截断在相邻两段、混入图标产生的杂字符。按最可能的原意翻译，不要把识别错误带进译文。句子被截断时，只翻译本段已有的内容，但措辞要能和相邻段落自然衔接。
6. 不需要翻译的段落（已是中文、纯数字、纯符号、代码、无法辨认的乱码）原样返回。
7. 格式：中文使用全角标点；中文与英文、数字之间加一个空格；原文末尾的冒号、问号、省略号等保留为对应的中文标点；数字、单位、货币符号保持原样。
8. 译文要贴回原位置，空间有限：在准确的前提下尽量简洁，不要比原文明显更长。

## 示例
输入：{""app"":""Visual Studio Code"",""segments"":[{""id"":""1"",""text"":""Run and Debug""},{""id"":""2"",""text"":""To customize Run and Debug create a launch.json file.""},{""id"":""3"",""text"":""Show all automatic debug configurations""}]}
输出：{""1"":""运行和调试"",""2"":""要自定义运行和调试，请创建 launch.json 文件。"",""3"":""显示所有自动调试配置""}

输入：{""app"":""Google Chrome"",""segments"":[{""id"":""1"",""text"":""Fed holds rates steady, signals two cuts later this year""},{""id"":""2"",""text"":""The central bank kept its benchmark rate unchanged on Wednesday, but officials""},{""id"":""3"",""text"":""penciled in two quarter-point reductions before year-end.""}]}
输出：{""1"":""美联储维持利率不变，暗示年内还将降息两次"",""2"":""美联储周三维持基准利率不变，但官员们"",""3"":""预计年底前还将两次各降息 25 个基点。""}

输入：{""app"":""Steam"",""segments"":[{""id"":""1"",""text"":""Press any key to continue""},{""id"":""2"",""text"":""Quest updated: The Last Ember""},{""id"":""3"",""text"":""Y0u have unl0cked a new skiII!""}]}
输出：{""1"":""按任意键继续"",""2"":""任务已更新：最后的余烬"",""3"":""你解锁了一项新技能！""}";

    const string VisionAddendum =
@"

## 附带的屏幕截图
用户消息里还附有这些文字所在的屏幕截图（可能被缩小过，小字未必看得清）。请用它来：
- 理解版面和语境：分辨按钮、菜单、标题、正文、表格、对话气泡等，据此选择合适的译法和文风；
- 核对 OCR：截图里看得清的文字与 segments 不一致时，以截图为准来理解原意（例如 OCR 把图标认成了字母或数字、漏掉或认错了字母）；
- 忽略图标：不要把图标、装饰符号翻译成文字。
segments 的 id 和顺序保持不变，输出格式与上面相同：只输出 json 对象，只含译文。";

    const string SimpleAddendum =
@"

## 意译
本次请用直白、简单的话意译：不必逐句对应原文，把意思用普通人一看就懂的大白话讲清楚。
- 专业术语、行话、长难句都换成通俗说法，可以改写句式、拆成短句。
- 数字、日期、金额、条件、警告、否定等关键信息不能丢。
- 输出格式不变：每个 segment 只输出它自己的意译，只输出 json 对象。";

    static readonly ConcurrentDictionary<string, string> cache = new();

    public static void TranslateAll(AiTranslation connection, List<Block> blocks, string app, NativeBitmap screenshot, bool simple) =>
        TranslateAllAsync(connection, blocks, app, screenshot, simple, TranslationEnvironment.Cancellation).GetAwaiter().GetResult();

    public static async Task TranslateAllAsync(AiTranslation connection, List<Block> blocks, string app, NativeBitmap screenshot, bool simple, CancellationToken ct) =>
        _ = await TranslateBatchAsync(connection, blocks, app, screenshot, simple, ct).ConfigureAwait(false);

    public static async Task<LlmTranslateSummary> TranslateBatchAsync(AiTranslation connection, List<Block> blocks, string app, NativeBitmap screenshot, bool simple, CancellationToken ct)
    {
        bool vision = screenshot != null;
        Func<Block, string> get = b => simple ? (vision ? b.VisionFree : b.Free) : (vision ? b.Vision : b.Ai);
        Action<Block, string> set = (b, t) => { if (simple) { if (vision) b.VisionFree = t; else b.Free = t; } else if (vision) b.Vision = t; else b.Ai = t; };

        if (cache.Count > 5000) cache.Clear();
        var cfg = Settings.Current;
        if (!cfg.SendAppName) app = null;
        string extra = cfg.ExtraPrompt ?? "";
        double temperature = double.IsFinite(cfg.Temperature) ? Math.Clamp(cfg.Temperature, 0, 2) : 0.3;
        string ck = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("|", connection.CacheIdentity, simple, app, extra, temperature)))) + "\n";

        var todo = new List<Block>();
        foreach (var b in blocks)
        {
            if (!vision && cache.TryGetValue(ck + b.Text, out string t)) set(b, t);
            else if (string.IsNullOrEmpty(get(b))) todo.Add(b);
        }
        if (todo.Count == 0) return new LlmTranslateSummary(0, 0, 0, false);

        string image = vision ? EncodeImage(screenshot) : null;

        var chunks = new List<List<Block>>();
        var cur = new List<Block>();
        int len = 0;
        foreach (var b in todo)
        {
            if (cur.Count > 0 && (cur.Count >= 60 || len + b.Text.Length > 6000))
            {
                chunks.Add(cur);
                cur = new List<Block>();
                len = 0;
            }
            cur.Add(b);
            len += b.Text.Length;
        }
        chunks.Add(cur);

        Exception error = null;
        void Fill(List<Block> chunk, Dictionary<string, string> res)
        {
            for (int i = 0; i < chunk.Count; i++)
            {
                if (res.TryGetValue((i + 1).ToString(), out string t) && t.Trim().Length > 0)
                {
                    set(chunk[i], t.Trim());
                    if (!vision) cache[ck + chunk[i].Text] = t.Trim();
                }
            }
        }

        await Parallel.ForEachAsync(chunks, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (chunk, token) =>
        {
            try
            {
                Fill(chunk, await RequestAsync(connection, chunk, app, image, simple, extra, temperature, token).ConfigureAwait(false));
                var miss = chunk.Where(b => string.IsNullOrEmpty(get(b))).ToList();
                if (miss.Count > 0)
                    Fill(miss, await RequestAsync(connection, miss, app, image, simple, extra, temperature, token).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { Interlocked.CompareExchange(ref error, ex, null); }
        }).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        int missingCount = todo.Count(b => string.IsNullOrEmpty(get(b)));
        int translatedCount = todo.Count - missingCount;
        // 整批完全无有效译文时显式报错；若已有部分段落成功，保留已译段落，不再整屏作废！
        if (translatedCount == 0)
        {
            if (error != null) throw new InvalidOperationException("译文未能完成，请切换后重试。", error);
            throw new InvalidDataException("服务遗漏全部译文，可切换后重试。");
        }
        return new LlmTranslateSummary(todo.Count, translatedCount, missingCount, error != null);
    }

    internal static string EncodeImage(NativeBitmap src)
    {
        double k = Math.Min(1.0, 1600.0 / Math.Max(src.Width, src.Height));
        int targetW = Math.Max(1, (int)(src.Width * k));
        int targetH = Math.Max(1, (int)(src.Height * k));
        using var resized = targetW == src.Width && targetH == src.Height
            ? null
            : src.Resize(targetW, targetH, highQualityCubic: true);
        var active = resized ?? src;
        // 小尺寸截图保留无损 PNG 确保小字锐利；中大图改用高质量 JPEG (Q88) 压缩 60%~80% 上传体积
        if (Math.Max(active.Width, active.Height) > 400)
            return "data:image/jpeg;base64," + Convert.ToBase64String(active.ToJpegBytes(0.88f));
        return "data:image/png;base64," + Convert.ToBase64String(active.ToPngBytes());
    }

    static async Task<Dictionary<string, string>> RequestAsync(AiTranslation connection, List<Block> chunk, string app, string image,
        bool simple, string extra, double temperature, CancellationToken ct)
    {
        var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        var segs = chunk.Select((b, i) => new Dictionary<string, object> { { "id", (i + 1).ToString() }, { "text", b.Text } }).ToList();
        string user = js.Serialize(new Dictionary<string, object> { { "app", app ?? "" }, { "segments", segs } });

        string sys = SystemPrompt + (image != null ? VisionAddendum : "") + (simple ? SimpleAddendum : "");
        if (extra.Length > 0) sys += "\n\n## 用户的额外要求\n" + extra;

        for (int attempt = 0; ; attempt++)
        {
            string content = await connection.TranslateAsync(sys, user, image, temperature, ct).ConfigureAwait(false);
            int a = content.IndexOf('{'), z = content.LastIndexOf('}');
            if (a >= 0 && z > a)
            {
                try
                {
                    if (js.DeserializeObject(content.Substring(a, z - a + 1)) is Dictionary<string, object> obj)
                    {
                        var res = new Dictionary<string, string>();
                        foreach (var kv in obj) if (kv.Value is string s) res[kv.Key] = s;
                        return res;
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidCastException or FormatException or System.Text.Json.JsonException)
                {
                    if (attempt >= 1) throw new InvalidDataException("模型返回了无效 JSON 格式的译文。", ex);
                    continue;
                }
            }
            if (attempt >= 1) throw new InvalidDataException("模型未返回可用的译文。");
        }
    }
}
