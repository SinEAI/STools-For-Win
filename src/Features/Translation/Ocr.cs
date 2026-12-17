using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using STools.Platform.Windows;

namespace STools.Features.Translation;

public static class Ocr
{
    static nint en, zh;
    static bool inited;
    static readonly object lk = new object();

    public static void Warmup() { Task.Run(() => { try { Init(); } catch { } }); }

    static nint TryLang(string tag) => WinRtOcrInterop.TryCreateEngine(tag);

    static void Init()
    {
        lock (lk)
        {
            if (inited) return;
            en = TryLang("en-US");
            if (en == 0) en = TryLang("en-GB");
            zh = TryLang("zh-Hans-CN");
            if (zh == 0) zh = TryLang("zh-Hans");
            if (en == 0 && zh == 0) zh = WinRtOcrInterop.TryCreateEngine(null);
            if (en == 0 && zh == 0) throw new Exception("系统没有可用的 OCR 语言包");
            inited = true;
        }
    }

    public static string EngineLang
    {
        get { Init(); return en != 0 ? (zh != 0 ? "en+zh" : "en") : "zh"; }
    }

    static readonly AsyncLocal<float> _captureDpi = new();
    public static float CaptureDpi { get => _captureDpi.Value; set => _captureDpi.Value = value; }

    static float ScreenDpi
    {
        get
        {
            if (_captureDpi.Value >= 96f) return _captureDpi.Value;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero)
                {
                    uint d = GetDpiForWindow(fg);
                    if (d >= 96) return d;
                }
                uint sys = GetDpiForSystem();
                if (sys >= 96) return sys;
            }
            catch { }
            return 96f;
        }
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();

    public static bool HasEnglishEngine
    {
        get { try { Init(); return en != 0; } catch { return false; } }
    }

    static bool HasWindowsEngine
    {
        get { try { Init(); return true; } catch { return false; } }
    }

    // 按设置选引擎：auto（全屏系统 OCR、框选 PaddleOCR；没装英文 OCR 包时一律 PaddleOCR）/ paddle / windows
    public static bool WantPaddle(bool fullScreen, string force = null)
    {
        string mode = (force ?? Settings.Current.OcrEngine).Trim().ToLowerInvariant();
        if (!PaddleOcr.Available) return false;
        if (mode == "paddle") return true;
        if (mode == "windows") return !HasWindowsEngine;
        return !HasEnglishEngine || !fullScreen;
    }

    public static List<OLine> Recognize(NativeBitmap bmp, bool fullScreen, out string engine, string force = null)
    {
        List<OLine> lines = null;
        engine = null;
        if (WantPaddle(fullScreen, force))
        {
            try { lines = PaddleOcr.Recognize(bmp); engine = "paddle"; }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                bool fallback = HasWindowsEngine;
                string reason = ex is InvalidDataException ? "数据校验失败" : ex.GetType().Name;
                STools.Contracts.Logger.For("Translation").Warn($"PaddleOCR 失败（{reason}），" +
                    (fallback ? "已回退系统 OCR。" : "系统 OCR 不可用。"));
                if (!fallback) throw;
            }
        }
        if (lines == null) { lines = WinRecognize(bmp); engine = "windows[" + EngineLang + "]"; }
        StripIcons(bmp, lines);
        return lines;
    }

    // 图标紧挨文字时，OCR 会把图标认成一个字符（齿轮→“8”），检测框也把图标包进去，贴图时图标就被盖掉了。
    internal static unsafe void StripIcons(NativeBitmap bmp, List<OLine> lines)
    {
        if (lines.Count == 0 || bmp == null || bmp.IsDisposed) return;
        int W = bmp.Width, H = bmp.Height;
        if (W <= 0 || H <= 0) return;
        var pixels = new ReadOnlySpan<int>((void*)bmp.Bits, checked(W * H));

        foreach (var ln in lines)
        {
            var box = ln.Box.IsEmpty ? ln.R : ln.Box;
            float h = ln.R.Height;
            if (!float.IsFinite(h) || h < 6 ||
                !float.IsFinite(box.Left) || !float.IsFinite(box.Top) ||
                !float.IsFinite(box.Right) || !float.IsFinite(box.Bottom))
                continue;

            int x0 = Math.Clamp((int)MathF.Floor(box.Left), 0, W);
            int x1 = Math.Clamp((int)MathF.Ceiling(box.Right), 0, W);
            float padY = ln.Box.IsEmpty ? h * 0.25f : 0;
            int y0 = Math.Clamp((int)MathF.Floor(box.Top - padY), 0, H);
            int y1 = Math.Clamp((int)MathF.Ceiling(box.Bottom + padY), 0, H);
            if (x1 - x0 < 3 * h || y1 - y0 < 3) continue;
            int limit = Math.Min(x1, x0 + (int)(4 * h));
            if (limit <= x0) continue;

            var count = new Dictionary<int, int>();
            int by0 = Math.Clamp((int)MathF.Floor(box.Top), 0, H - 1);
            int by1 = Math.Clamp((int)MathF.Ceiling(box.Bottom) - 1, 0, H - 1);
            int row0 = by0 * W, row1 = by1 * W;
            for (int x = x0; x < limit; x++)
            {
                int k0 = (pixels[row0 + x] >> 4) & 0x0F0F0F;
                count.TryGetValue(k0, out int n0); count[k0] = n0 + 1;
                int k1 = (pixels[row1 + x] >> 4) & 0x0F0F0F;
                count.TryGetValue(k1, out int n1); count[k1] = n1 + 1;
            }
            int bgk = count.OrderByDescending(kv => kv.Value).First().Key;
            int bg = ((bgk << 4) | 0x080808);
            int bgR = (bg >> 16) & 255, bgG = (bg >> 8) & 255, bgB = bg & 255;

            static bool HasInk(ReadOnlySpan<int> pix, int width, int x, int yStart, int yEnd, int r, int g, int b)
            {
                for (int y = yStart; y < yEnd; y++)
                {
                    int c = pix[y * width + x];
                    int d = Math.Abs(((c >> 16) & 255) - r) + Math.Abs(((c >> 8) & 255) - g) + Math.Abs((c & 255) - b);
                    if (d > 90) return true;
                }
                return false;
            }

            string originalText = ln.Text;
            if (ln.Text.Length > 2 && ln.Text[0] > 127 && ln.Text[1] < 128 && char.IsLetter(ln.Text[1]))
                ln.Text = ln.Text.Substring(0, 1) + " " + ln.Text.Substring(1);
            var parts = ln.Text.Split(new[] { ' ' }, 2);
            bool junkLead = parts.Length == 2 && parts[0].Length <= 2 && parts[1].Length > 0 && char.IsLetter(parts[1][0])
                            && !(parts[0].Length == 1 && (parts[0] == "I" || parts[0] == "A" || parts[0] == "a"));
            if (junkLead && parts[0].All(ch => ch > 127 || !char.IsLetterOrDigit(ch))) ln.Text = parts[1];
            float needGap = junkLead ? 0.2f * h : 0.45f * h;

            int xi = x0;
            while (xi < limit && !HasInk(pixels, W, xi, y0, y1, bgR, bgG, bgB)) xi++;
            int s1 = xi, scanEnd = Math.Min(limit, s1 + (int)(2.5f * h));
            var gaps = new List<int[]>();
            while (xi < scanEnd)
            {
                while (xi < scanEnd && HasInk(pixels, W, xi, y0, y1, bgR, bgG, bgB)) xi++;
                int gs = xi;
                while (xi < scanEnd && !HasInk(pixels, W, xi, y0, y1, bgR, bgG, bgB)) xi++;
                if (xi >= scanEnd) break;
                gaps.Add(new[] { gs, xi - gs });
            }
            if (gaps.Count == 0) { ln.Text = originalText; continue; }
            var bestGap = gaps.OrderByDescending(gg => gg[1]).First();
            int bestStart = bestGap[0], bestLen = bestGap[1];
            int widestBefore = gaps.Where(gg => gg[0] < bestStart).Select(gg => gg[1]).DefaultIfEmpty(0).Max();
            int e1 = bestStart, textStart = bestStart + bestLen, w1 = e1 - s1, gap = bestLen;
            TranslationEnvironment.Trace("icon [" + ln.Text + "] h=" + h.ToString("0") + " x0=" + x0 + " s1=" + s1 + " w1=" + w1 + " gap=" + gap + " before=" + widestBefore + " junk=" + junkLead + " gaps=" + string.Join(",", gaps.Select(gg => (gg[0] - x0) + ":" + gg[1])));
            float minW = junkLead ? 2 : 0.35f * h;
            if (s1 - x0 > 1.5 * h || w1 < minW || w1 > 1.8 * h || gap < needGap || gap < 1.5f * widestBefore
                || textStart >= limit || textStart > x1 - h) { ln.Text = originalText; continue; }

            float nl = textStart - 1;
            ln.R = RectangleF.FromLTRB(nl, ln.R.Top, ln.R.Right, ln.R.Bottom);
            if (!ln.Box.IsEmpty) ln.Box = RectangleF.FromLTRB(nl, ln.Box.Top, ln.Box.Right, ln.Box.Bottom);
            if (parts.Length == 2 && parts[0].Length <= 2) ln.Text = parts[1];
        }
    }

    public static string Describe()
    {
        string mode = Settings.Current.OcrEngine.Trim().ToLowerInvariant();
        bool p = PaddleOcr.Available, w = HasWindowsEngine, e = HasEnglishEngine;
        if (!p) return "系统 OCR（" + (w ? EngineLang : "不可用") + "）· 未安装 PP-OCRv5 共享模型";
        if (mode == "paddle") return "PP-OCRv5（SinE 共享）";
        if (mode == "windows" && w) return "系统 OCR（" + EngineLang + "）";
        return e ? "自动：全屏用系统 OCR，框选用 PP-OCRv5" : "PP-OCRv5（系统未安装英文 OCR）";
    }

    public static List<OLine> WinRecognize(NativeBitmap bmp, double forceScale = 0)
    {
        Init();
        double scale = Math.Max(1, Math.Min(2, 144.0 / ScreenDpi));
        if ((long)bmp.Width * bmp.Height < 1500000) scale = Math.Max(scale, 1.5);
        if (forceScale > 0) scale = forceScale;
        int maxDim = (int)WinRtOcrInterop.GetMaxImageDimension();
        if (Math.Max(bmp.Width, bmp.Height) * scale > maxDim)
            scale = (double)maxDim / Math.Max(bmp.Width, bmp.Height);

        int w = Math.Max(1, (int)(bmp.Width * scale));
        int h = Math.Max(1, (int)(bmp.Height * scale));
        double zscale = (long)w * h > 2000000 ? scale * 0.5 : scale;
        int zw = Math.Max(1, (int)(bmp.Width * zscale));
        int zh2 = Math.Max(1, (int)(bmp.Height * zscale));

        using var enScaled = w == bmp.Width && h == bmp.Height ? null : bmp.Resize(w, h, highQualityCubic: true);
        using var zhScaled = en != 0 && zh != 0 && (zw != w || zh2 != h)
            ? bmp.Resize(zw, zh2, highQualityCubic: false)
            : null;

        NativeBitmap enInput = enScaled ?? bmp;
        NativeBitmap zhInput = zhScaled ?? enInput;

        List<OLine> RunPass(nint engineHandle, bool isEn, NativeBitmap input, double s)
        {
            var t0 = Stopwatch.StartNew();
            var rawLines = WinRtOcrInterop.Recognize(engineHandle, input, TimeSpan.FromSeconds(30), TranslationEnvironment.Cancellation);
            var res = Extract(rawLines, s, isEn);
            TranslationEnvironment.Trace((isEn ? "  en " : "  zh ") + input.Width + "x" + input.Height + " " + t0.ElapsedMilliseconds + "ms");
            return res;
        }

        if (en != 0 && zh != 0)
        {
            var tz = Task.Run(() => RunPass(zh, false, zhInput, zscale));
            List<OLine> le;
            try { le = RunPass(en, true, enInput, scale); }
            finally { tz.GetAwaiter().GetResult(); }
            var cn = tz.Result.Where(x => Text.HasHanRun(x.Text)).Select(x => x.R).ToList();
            return le.Where(x => !cn.Any(c => Overlap(x.R, c) > 0.3f)).ToList();
        }
        return en != 0 ? RunPass(en, true, enInput, scale) : RunPass(zh, false, zhInput, zscale);
    }

    static float Overlap(RectangleF a, RectangleF c)
    {
        var i = RectangleF.Intersect(a, c);
        return i.IsEmpty ? 0 : i.Width * i.Height / Math.Max(1, a.Width * a.Height);
    }

    static List<OLine> Extract(List<WinRtOcrInterop.RawOcrLine> rawLines, double scale, bool english)
    {
        var lines = new List<OLine>(rawLines.Count);
        foreach (var line in rawLines)
        {
            double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
            var text = new StringBuilder();
            string prev = null;
            double prevRight = 0, lineH = 0;
            foreach (var word in line.Words) lineH = Math.Max(lineH, word.Bounds.Height);
            foreach (var word in line.Words)
            {
                var br = word.Bounds;
                l = Math.Min(l, br.X); t = Math.Min(t, br.Y);
                r = Math.Max(r, br.X + br.Width); b = Math.Max(b, br.Y + br.Height);
                if (prev != null && Text.NeedSpace(prev[prev.Length - 1], word.Text[0])
                    && (english || br.X - prevRight > lineH * 0.12))
                    text.Append(' ');
                text.Append(word.Text);
                prev = word.Text;
                prevRight = br.X + br.Width;
            }
            if (prev == null) continue;
            string s = EnFix.Clean(text.ToString(), english);
            if (s.Length == 0) continue;
            lines.Add(new OLine
            {
                R = new RectangleF((float)(l / scale), (float)(t / scale), (float)((r - l) / scale), (float)((b - t) / scale)),
                Text = s
            });
        }
        return lines;
    }
}
