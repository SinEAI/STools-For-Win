using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using STools.Platform.Windows;

namespace STools.Features.Translation;

public static class Pipeline
{
    // OCR → 分段 → 过滤。返回 null 表示没有要翻译的内容（原因在 msg）
    public static List<Block> Recognize(NativeBitmap img, bool fullScreen, StringBuilder log, out string msg, out string original)
    {
        var sw = Stopwatch.StartNew();
        msg = null;
        string engine;
        var lines = Ocr.Recognize(img, fullScreen, out engine);
        original = string.Join(Environment.NewLine, lines.Select(line => line.Text));
        TranslationEnvironment.Trace("ocr[" + engine + "] " + sw.ElapsedMilliseconds + "ms");
        if (log != null) log.AppendLine("ocr[" + engine + "] " + sw.ElapsedMilliseconds + "ms, lines=" + lines.Count);
        var blocks = Layout.Group(lines);
        foreach (var b in blocks) b.Skip = !Layout.ShouldTranslate(b);
        if (blocks.Count == 0) { msg = "未识别到文字"; return null; }
        if (blocks.All(b => b.Skip)) msg = "无需翻译";
        return blocks;
    }
}
