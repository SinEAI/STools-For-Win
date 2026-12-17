using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace STools.Features.Translation;

public static class Layout
{
    public static List<Block> Group(List<OLine> lines)
    {
        var blocks = new List<Block>();
        foreach (var line in lines.OrderBy(x => x.R.Top).ThenBy(x => x.R.Left))
        {
            Block target = null;
            for (int i = blocks.Count - 1; i >= 0 && target == null; i--)
            {
                var b = blocks[i];
                var last = b.Lines[b.Lines.Count - 1];
                float lh = last.R.Height, h = line.R.Height;
                if (Math.Abs(h - lh) > 0.35f * Math.Max(h, lh)) continue;
                float gap = line.R.Top - last.R.Bottom;
                if (gap < -0.3f * lh || gap > 0.8f * lh) continue;
                float ov = Math.Min(line.R.Right, b.R.Right) - Math.Max(line.R.Left, b.R.Left);
                if (ov <= 0) continue;
                char end = last.Text[last.Text.Length - 1];
                if (".!?:;。！？：；".IndexOf(end) >= 0) continue;
                char first = line.Text[0];

                bool leftAligned = Math.Abs(line.R.Left - b.R.Left) <= 2 * lh
                    && last.R.Width >= 8 * lh
                    && last.R.Right >= b.R.Right - 3 * lh
                    && (last.R.Width >= 20 * lh || char.IsLower(first));

                // 居中排版的双行弹窗正文或标题：中心线对齐且上一行有多个词、无句末标点时合为一段
                float blockCx = (b.R.Left + b.R.Right) * 0.5f;
                float lastCx = (last.R.Left + last.R.Right) * 0.5f;
                float lineCx = (line.R.Left + line.R.Right) * 0.5f;
                bool centerAligned = !leftAligned
                    && Math.Abs(lineCx - blockCx) <= 0.9f * lh
                    && Math.Abs(lastCx - blockCx) <= 0.9f * lh
                    && last.R.Width >= 6 * lh
                    && last.Text.Contains(' ')
                    && (char.IsLower(first) || (last.R.Width >= 12 * lh && line.R.Width <= last.R.Width * 0.95f));

                if (!leftAligned && !centerAligned) continue;
                target = b;
            }
            var cov = line.Box.IsEmpty ? line.R : line.Box;
            if (target == null) { target = new Block(); blocks.Add(target); target.R = line.R; target.Cover = cov; }
            else { target.R = RectangleF.Union(target.R, line.R); target.Cover = RectangleF.Union(target.Cover, cov); }
            target.Lines.Add(line);
        }
        foreach (var b in blocks)
        {
            var sb = new StringBuilder(b.Lines[0].Text);
            for (int i = 1; i < b.Lines.Count; i++)
            {
                string t = b.Lines[i].Text;
                char a = sb[sb.Length - 1];
                if (a == '-' && char.IsLower(t[0])) sb.Length--;
                else if (Text.NeedSpace(a, t[0])) sb.Append(' ');
                sb.Append(t);
            }
            b.Text = sb.ToString();
        }
        return blocks;
    }

    // 不需要翻译的单个词：网址、邮箱、文件名、路径、版本号、驼峰/下划线标识符、快捷键
    static readonly Regex skipToken = new Regex(
        @"^(https?://\S+|www\.\S+|\S+@\S+\.\w+|[\w.-]+\.(?i:md|txt|json|js|ts|tsx|py|cs|html|css|png|jpg|gif|svg|exe|dll|zip|xml|ya?ml|log|sh|bat|ps1|cpp|h|java|go|rs|toml|lock|ini|cfg)"
        + @"|[A-Za-z]:\\\S*|\S*/\S*/\S*|v?\d+(\.\d+)+\S*|[a-z]+[A-Z]\w*|\w*_\w+|(?i:ctrl|alt|shift|win|cmd)\+\S+)$");

    internal static bool IsLatinLetter(char c) =>
        (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '\u00C0' && c <= '\u024F' && char.IsLetter(c));

    public static bool ShouldTranslate(Block b)
    {
        string s = b.Text;
        int letters = s.Count(IsLatinLetter);
        if (letters < 2) return false;                                    // 图标、数字、单个字母
        int han = s.Count(c => c >= 0x4E00 && c <= 0x9FFF);
        if (han >= 2 && han * 2 >= letters) return false;                 // 以中文为主的文字（夹几个英文单词的中文界面）
        var tokens = s.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.All(t => skipToken.IsMatch(t.TrimEnd(',', '.', ';', ':', ')', '(')))) return false; // 整行都是网址、文件名、路径等
        // 代码：符号多且占比高，或有明确的代码结尾。只有一两个括号、引号的普通句子不算
        int sym = s.Count(c => "{}[]();=<>|&$#\\".IndexOf(c) >= 0);
        if (sym >= 3 && sym * 100 >= s.Length * 15) return false;
        if (s.Contains("();") || s.Contains("};") || s.Contains(");") || (s.Contains("{") && s.Contains("}"))
            || (sym >= 3 && (s.Contains("=>") || s.Contains("==")))) return false;
        return true;
    }
}

// ---------------- Bing 翻译 ----------------
