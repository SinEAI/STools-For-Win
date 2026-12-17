using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using STools.Platform.Windows;

namespace STools.Features.Translation;

public static class Renderer
{
    static readonly ConcurrentDictionary<string, float> w100 = new(StringComparer.Ordinal);
    static readonly Regex tokenRe = new(@"[A-Za-z0-9][A-Za-z0-9\-_'.@/:%+]*| |.", RegexOptions.Compiled);
    const string NoLineStart = "，。、；：？！）》」』”’,.;:?!)%…";
    const string NoLineEnd = "（《「『“‘([{【";

    static float TokW(string tok, float size)
    {
        if (!w100.TryGetValue(tok, out float w))
        {
            w = NativeSurfacePainter.MeasureText(tok, Config.FontName, 100f, weight: 400, singleLine: true, includeTrailingSpaces: true).Width;
            if (w100.Count > 20000) w100.Clear();
            w100[tok] = w;
        }
        return w * size / 100f;
    }

    static List<string> Wrap(List<string> toks, float size, float maxW)
    {
        var lines = new List<string>();
        var cur = new StringBuilder();
        float x = 0;
        foreach (var tok in toks)
        {
            if (tok == " " && cur.Length == 0) continue;
            float tw = TokW(tok, size);
            bool noStart = tok.Length == 1 && NoLineStart.IndexOf(tok[0]) >= 0;
            if (x + tw > maxW && cur.Length > 0 && !noStart)
            {
                string carry = "";
                if (cur.Length > 1 && NoLineEnd.IndexOf(cur[cur.Length - 1]) >= 0) { carry = cur[cur.Length - 1].ToString(); cur.Length--; }
                lines.Add(cur.ToString().TrimEnd());
                cur.Clear(); x = 0;
                if (carry.Length > 0) { cur.Append(carry); x += TokW(carry, size); }
                if (tok == " ") continue;
            }
            cur.Append(tok); x += tw;
        }
        if (cur.Length > 0) lines.Add(cur.ToString().TrimEnd());

        int n = lines.Count;
        if (n >= 2 && lines[n - 1].Length <= 2)
        {
            var prev = tokenRe.Matches(lines[n - 2]).Cast<Match>().Select(m => m.Value).ToList();
            while (prev.Count > 0 && prev[prev.Count - 1] == " ") prev.RemoveAt(prev.Count - 1);
            string mv = prev.Count >= 4 ? prev[prev.Count - 1] : null;
            if (mv != null && !(mv.Length == 1 && NoLineStart.IndexOf(mv[0]) >= 0))
            {
                prev.RemoveAt(prev.Count - 1);
                lines[n - 2] = string.Concat(prev).TrimEnd();
                lines[n - 1] = mv + lines[n - 1];
            }
        }
        return lines;
    }

    static float StrokeRatio(int[] px, int W, int H, Rectangle r, Color bgc)
    {
        r.Intersect(new Rectangle(0, 0, W, H));
        if (r.Width < 4 || r.Height < 6) return 0;
        int bg = bgc.ToArgb(), rowStep = Math.Max(1, r.Height / 12);
        long inkPx = 0, runs = 0;
        for (int y = r.Top + r.Height / 6; y < r.Bottom - r.Height / 6; y += rowStep)
        {
            bool inRun = false;
            for (int x = r.Left; x < r.Right; x++)
            {
                bool ink = Dist(px[y * W + x], bg) > 150;
                if (ink) { inkPx++; if (!inRun) runs++; }
                inRun = ink;
            }
        }
        return runs == 0 ? 0 : (float)inkPx / runs / r.Height;
    }

    static bool LooksCentered(int[] px, int W, int H, Rectangle tr, Color bgc, float h, out int leftPad, out int rightPad)
    {
        leftPad = 0; rightPad = 0;
        int bg = bgc.ToArgb(), y = Math.Max(0, Math.Min(H - 1, tr.Top + tr.Height / 2)), lim = (int)Math.Max(4 * h, 1.5f * tr.Width);
        int dl = -1, dr = -1;
        for (int d = 1; d <= lim && tr.Left - d >= 0 && tr.Left - d < W; d++) if (Dist(px[y * W + tr.Left - d], bg) > 60) { dl = d; break; }
        for (int d = 1; d <= lim && tr.Right + d < W; d++) if (Dist(px[y * W + tr.Right + d], bg) > 60) { dr = d; break; }
        if (dl < 3 || dr < 3) return false;
        if (Math.Abs(dl - dr) > Math.Max(4, 0.25f * (dl + dr))) return false;
        leftPad = dl;
        rightPad = dr;
        return true;
    }

    static bool IsCenteredMultiLine(Block b)
    {
        if (b.Lines.Count < 2) return false;
        float blockCx = (b.R.Left + b.R.Right) * 0.5f;
        float h = Math.Max(6f, b.LineH);
        bool hasIndentedLine = false;
        foreach (var ln in b.Lines)
        {
            float cx = (ln.R.Left + ln.R.Right) * 0.5f;
            if (Math.Abs(cx - blockCx) > 0.9f * h) return false;
            if (ln.R.Left - b.R.Left > 0.45f * h && b.R.Right - ln.R.Right > 0.45f * h)
                hasIndentedLine = true;
        }
        return hasIndentedLine;
    }

    public static NativeBitmap Draw(NativeBitmap orig, List<Block> blocks, Func<Block, string> pick)
    {
        int W = orig.Width, H = orig.Height;
        var px = new int[W * H];
        Marshal.Copy(orig.Bits, px, 0, W * H);

        var outb = orig.Clone();
        try
        {
            using var painter = new NativeSurfacePainter(outb, opaque: true);
            var unified = UnifyLineHeights(blocks);

            var density = new Dictionary<Block, float>();
            foreach (var b in blocks)
            {
                var r0 = Rectangle.Round(b.R); r0.Inflate(2, 2);
                r0.Intersect(new Rectangle(0, 0, W, H));
                density[b] = r0.Width < 2 || r0.Height < 2 ? 0 : StrokeRatio(px, W, H, Rectangle.Round(b.R), SampleBg(px, W, H, r0));
            }
            var ds = density.Values.Where(v => v > 0).OrderBy(v => v).ToList();
            float medianDensity = ds.Count >= 3 ? ds[ds.Count / 2] : 0;

            foreach (var b in blocks)
            {
                string trans = pick(b);
                if (string.IsNullOrEmpty(trans)) continue;
                if (Norm(trans) == Norm(b.Text)) continue;
                var tr = Rectangle.Round(b.R);
                var r = tr; r.Inflate(2, 2);
                r = Rectangle.Union(r, Rectangle.Round(b.Cover));
                r.Intersect(new Rectangle(0, 0, W, H));
                if (r.Width < 2 || r.Height < 2) continue;

                int maxBottom = H;
                int minLeft = 0;
                int maxRight = Math.Min(W, tr.Right + 8);
                int neighborRight = W;
                foreach (var o in blocks)
                {
                    if (ReferenceEquals(o, b)) continue;
                    var or = Rectangle.Round(o.R);
                    if (Math.Min(or.Right, r.Right) - Math.Max(or.Left, r.Left) > 4 && or.Top >= tr.Bottom - 2)
                        maxBottom = Math.Min(maxBottom, Math.Max(r.Bottom, or.Top - 1));
                    if (Math.Min(or.Bottom, r.Bottom) - Math.Max(or.Top, r.Top) > 4)
                    {
                        if (or.Left >= tr.Right - 2)
                        {
                            maxRight = Math.Min(maxRight, Math.Max(tr.Right, or.Left - 2));
                            neighborRight = Math.Min(neighborRight, Math.Max(tr.Right, or.Left - 2));
                        }
                        if (or.Right <= tr.Left + 2)
                            minLeft = Math.Max(minLeft, Math.Min(tr.Left, or.Right + 2));
                    }
                }
                int availH = Math.Max(r.Height, maxBottom - r.Top);
                float wrapWidth = Math.Max(tr.Width + 2, maxRight - tr.Left);

                Color bg = SampleBg(px, W, H, r);
                Color fg = SampleFg(px, W, H, tr, bg);
                bool bold = medianDensity > 0 && density[b] > medianDensity * 1.35f;
                int weight = bold ? 700 : 400;
                int leftPad = 0, rightPad = 0;
                bool singleCentered = b.Lines.Count == 1 && LooksCentered(px, W, H, tr, bg, b.LineH, out leftPad, out rightPad);
                bool centered = singleCentered || IsCenteredMultiLine(b);
                int centeredLeftLimit = minLeft;
                int centeredRightLimit = maxRight;
                if (singleCentered)
                {
                    int safePad = Math.Max(0, Math.Min(leftPad, rightPad) - 4);
                    centeredLeftLimit = Math.Max(minLeft, tr.Left - safePad);
                    centeredRightLimit = Math.Min(neighborRight, tr.Right + safePad);
                }
                TranslationEnvironment.Trace("style [" + b.Text + "] density=" + density[b].ToString("0.000") + " median=" + medianDensity.ToString("0.000") + " h=" + b.LineH.ToString("0") + " bold=" + bold + " centered=" + centered);
                float boldK = bold ? 1.06f : 1f;

                var toks = tokenRe.Matches(trans).Cast<Match>().Select(m => m.Value).ToList();
                int k = b.Lines.Count;
                float lineH = unified[b];
                float pitch = k >= 2 ? (b.Lines[k - 1].R.Top - b.Lines[0].R.Top) / (k - 1) : 0;
                float size = Math.Max(10f, lineH * 0.95f), minSize = Math.Max(9f, lineH * 0.52f);
                float centeredSpanW = singleCentered ? Math.Max(tr.Width + 2, centeredRightLimit - centeredLeftLimit) : tr.Width + 2;
                List<string> lines; float p, need;
                while (true)
                {
                    float allowW = singleCentered
                        ? centeredSpanW
                        : (size < lineH * 0.85f && !centered ? wrapWidth : tr.Width + 2);
                    lines = Wrap(toks, size, allowW / boldK);
                    p = k >= 2 ? Math.Max(pitch, size * 1.15f) : size * 1.2f;
                    need = (lines.Count - 1) * p + size * 1.15f;
                    float targetH = size <= lineH * 0.78f ? availH : r.Height + 2;
                    if (need <= targetH || size <= minSize) break;
                    size = Math.Max(minSize, size - Math.Max(0.5f, size * 0.06f));
                }
                var fill = r;
                if (need > fill.Height)
                    fill.Height = Math.Min(availH, (int)Math.Ceiling(need) + 4);

                float cy0 = k >= 2 ? b.Lines[0].R.Top + b.Lines[0].R.Height / 2f
                                   : tr.Top + tr.Height / 2f - (lines.Count - 1) * p / 2f;
                if (need > r.Height + 2) cy0 = fill.Top + size * 0.6f;

                var lineWidths = new float[lines.Count];
                float maxLineW = 0;
                for (int i = 0; i < lines.Count; i++)
                {
                    float lw = NativeSurfacePainter.MeasureText(lines[i], Config.FontName, size, weight: weight, singleLine: true).Width;
                    lineWidths[i] = lw;
                    maxLineW = Math.Max(maxLineW, lw);
                }

                if (centered)
                {
                    int wantLeft = Math.Max(centeredLeftLimit, (int)Math.Floor(tr.Left + tr.Width / 2f - maxLineW / 2f) - 2);
                    int wantRight = Math.Min(centeredRightLimit, (int)Math.Ceiling(tr.Left + tr.Width / 2f + maxLineW / 2f) + 2);
                    int newLeft = Math.Min(fill.Left, wantLeft);
                    int newRight = Math.Max(fill.Right, wantRight);
                    fill = Rectangle.FromLTRB(newLeft, fill.Top, Math.Min(W, newRight), fill.Bottom);
                }
                else
                {
                    int wantRight = Math.Min(maxRight, tr.Left + (int)Math.Ceiling(maxLineW) + 3);
                    if (wantRight > fill.Right)
                        fill = Rectangle.FromLTRB(fill.Left, fill.Top, Math.Min(W, wantRight), fill.Bottom);
                }

                painter.FillRect(fill, bg);
                painter.PushClip(fill);
                try
                {
                    for (int i = 0; i < lines.Count; i++)
                    {
                        float cy = cy0 + i * p;
                        float x = centered ? tr.Left + tr.Width / 2f - lineWidths[i] / 2f : tr.X;
                        painter.DrawText(
                            lines[i],
                            Config.FontName,
                            size,
                            fg,
                            new RectangleF(x, cy - size, Math.Max(16f, lineWidths[i] + 16f), size * 2f),
                            weight: weight,
                            hAlign: TextAlign.Near,
                            vAlign: TextAlign.Center,
                            singleLine: true);
                    }
                }
                finally
                {
                    painter.PopClip();
                }
            }

            painter.Flush();
            outb.ForceOpaqueAlpha();
            return outb;
        }
        catch
        {
            outb.Dispose();
            throw;
        }
    }

    static string Norm(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    static Dictionary<Block, float> UnifyLineHeights(List<Block> blocks)
    {
        var res = new Dictionary<Block, float>();
        foreach (var b in blocks)
        {
            float h = b.LineH;
            var peers = blocks.Where(o => Math.Abs(o.R.Left - b.R.Left) < 2 * h && Math.Abs(o.LineH - h) < 0.35f * Math.Max(h, o.LineH))
                              .Select(o => o.LineH).OrderBy(x => x).ToList();
            res[b] = peers.Count >= 3 ? peers[peers.Count / 2] : h;
        }
        return res;
    }

    static int Dist(int a, int b) =>
        Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255)) +
        Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)) +
        Math.Abs((a & 255) - (b & 255));

    static Color SampleBg(int[] px, int W, int H, Rectangle r)
    {
        var count = new Dictionary<int, int>();
        var sums = new Dictionary<int, long[]>();
        Action<int, int> add = (x, y) =>
        {
            if (x < 0 || y < 0 || x >= W || y >= H) return;
            int c = px[y * W + x];
            int k = ((c >> 20) & 15) << 8 | ((c >> 12) & 15) << 4 | ((c >> 4) & 15);
            int n; count.TryGetValue(k, out n); count[k] = n + 1;
            long[] s; if (!sums.TryGetValue(k, out s)) { s = new long[3]; sums[k] = s; }
            s[0] += (c >> 16) & 255; s[1] += (c >> 8) & 255; s[2] += c & 255;
        };
        int step = Math.Max(1, (r.Width + r.Height) / 400);
        for (int x = r.Left; x < r.Right; x += step) { add(x, r.Top); add(x, r.Bottom - 1); }
        for (int y = r.Top; y < r.Bottom; y += step) { add(r.Left, y); add(r.Right - 1, y); }
        if (count.Count == 0) return Color.White;
        int best = count.OrderByDescending(kv => kv.Value).First().Key;
        var sm = sums[best]; int cnt = count[best];
        return Color.FromArgb((int)(sm[0] / cnt), (int)(sm[1] / cnt), (int)(sm[2] / cnt));
    }

    static Color SampleFg(int[] px, int W, int H, Rectangle r, Color bgc)
    {
        r.Intersect(new Rectangle(0, 0, W, H));
        int bg = bgc.ToArgb();
        int maxD = 0;
        int step = Math.Max(1, (int)Math.Sqrt((double)r.Width * r.Height / 20000));
        for (int y = r.Top; y < r.Bottom; y += step)
            for (int x = r.Left; x < r.Right; x += step) maxD = Math.Max(maxD, Dist(px[y * W + x], bg));
        long sr = 0, sg = 0, sb = 0, n = 0;
        int th = Math.Max(90, maxD * 6 / 10);
        for (int y = r.Top; y < r.Bottom; y += step)
            for (int x = r.Left; x < r.Right; x += step)
            {
                int c = px[y * W + x];
                if (Dist(c, bg) < th) continue;
                sr += (c >> 16) & 255; sg += (c >> 8) & 255; sb += c & 255; n++;
            }
        double lum = 0.299 * bgc.R + 0.587 * bgc.G + 0.114 * bgc.B;
        Color fallback = lum > 128 ? Color.Black : Color.White;
        if (n < 3) return fallback;
        var fg = Color.FromArgb((int)(sr / n), (int)(sg / n), (int)(sb / n));
        return Dist(fg.ToArgb(), bg) < 150 ? fallback : fg;
    }
}
