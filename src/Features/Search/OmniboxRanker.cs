using System;
using System.Collections.Generic;
using System.Linq;

namespace STools.Features.Search
{
    public enum OmniboxItemKind
    {
        Action = 0,
        App = 1,
        Setting = 2,
        FileOrFolder = 3,
        ToolPage = 4
    }

    public sealed class LauncherCommandCandidate
    {
        public string Id { get; init; } = "";
        public string Title { get; init; } = "";
        public string Detail { get; init; } = "";
        public string Glyph { get; init; } = "";
        public string ActionId { get; init; }
        public string ToolKey { get; init; }
        public bool IsAi { get; init; }
        public string[] Keywords { get; init; }
    }

    /// <summary>
    /// 统一启动器匹配与意图分档排序器：打通工具动作（全拼+首字母）、应用、系统设置、文件/文件夹与设置页的统一标尺，彻底修复“动作沉底”与“弱应用压死精准文件”。
    /// </summary>
    public static class OmniboxRanker
    {
        public static bool MatchesCommand(LauncherCommandCandidate cmd, string rawQuery, out int rank)
        {
            rank = 6;
            string value = SearchPolicy.NormalizeQuery(rawQuery);
            if (value.Length == 0)
            {
                rank = 2;
                return true;
            }

            string[] terms = value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (terms.Length == 0) return false;

            if (cmd.ActionId is "brightness.increase" or "brightness.decrease" &&
                (value is "亮度" or "屏幕亮度" or "显示器" or "屏幕" || value.Equals("brightness", StringComparison.OrdinalIgnoreCase)))
            {
                rank = 5;
                return true;
            }

            string title = cmd.Title ?? String.Empty;
            if (title.Equals(value, StringComparison.OrdinalIgnoreCase)) { rank = 0; return true; }
            if (title.StartsWith(value, StringComparison.OrdinalIgnoreCase)) { rank = 1; return true; }
            if (Array.TrueForAll(terms, t => title.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)) { rank = 2; return true; }

            PinyinEntry titlePy = AppNameMatcher.Analyze(title);
            if (AppNameMatcher.TryRankPinyin(in titlePy, value, terms, out int titlePyRank))
            {
                rank = titlePyRank;
                return true;
            }

            // Match keywords & detail (join separate keywords with '|' so pinyin initials never false-match across synonym boundaries)
            string joinedKeywords = cmd.Keywords != null && cmd.Keywords.Length > 0
                ? String.Join("|", cmd.Keywords) + "|" + (cmd.Detail ?? String.Empty)
                : (cmd.Detail ?? String.Empty);
            if (joinedKeywords.Length > 0)
            {
                PinyinEntry kwPy = AppNameMatcher.Analyze(joinedKeywords);
                bool allMatched = true;
                foreach (string t in terms)
                {
                    if (title.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        joinedKeywords.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                    if (AppNameMatcher.MatchesToken(in titlePy, t))
                        continue;
                    if (AppNameMatcher.MatchesToken(in kwPy, t))
                        continue;
                    allMatched = false;
                    break;
                }
                if (allMatched)
                {
                    rank = cmd.Keywords != null && cmd.Keywords.Any(k => k.Equals(value, StringComparison.OrdinalIgnoreCase)) ? 2 : 5;
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// 计算统一排序键（值越小越靠前）：
        /// - 同等精准命中下：直接执行动作(Action) ≥ 应用(App) > 精准文件/系统设置 > 普通文件 > 工具设置页(ToolPage)
        /// - 精准/前缀文件名命中高于弱路径/弱别名应用命中
        /// </summary>
        public static (int Tier, int CategoryOrder, int SubRank, long NegUsage, long NegLastOpen, int DemoteRank, int NameLen, int PathDepth, int PathLen) ScoreKey(
            OmniboxItemKind kind,
            string title,
            int matchRank,
            long usageCount,
            long lastOpen,
            bool isAuxiliaryApp = false, bool isNoise = false, bool exactStem = false, bool isDemoted = false, string path = null)
        {
            int tier = matchRank switch
            {
                0 when kind == OmniboxItemKind.FileOrFolder && exactStem && usageCount == 0 => 1,
                                 // Unopened stem-only file match (e.g. "wx" -> "wx.txt") yields to Tier 1 apps
                0 => 0,          // Exact full name / opened exact stem / localized alias match
                1 => 1,          // Prefix name match
                3 when kind is OmniboxItemKind.Action or OmniboxItemKind.App or OmniboxItemKind.Setting => 1,
                                 // Exact full-pinyin / exact initials / exact ASCII acronym on Action/App/Setting
                2 or 3 => 2,     // All-tokens in name OR exact file/folder/toolpage pinyin
                4 or 5 => 3,     // Pinyin prefix / multi-token pinyin / keyword match
                _ => 4           // Path-only fallback match
            };

            if (kind == OmniboxItemKind.FileOrFolder && usageCount == 0)
            {
                if (isNoise)
                    tier = Math.Min(4, tier + 3);
                else if (isDemoted)
                    tier = Math.Min(4, tier + 2);
            }

            if (isAuxiliaryApp && tier < 4)
                tier = Math.Max(tier + 1, 3);

            int catOrder = kind switch
            {
                OmniboxItemKind.Action => 0,
                OmniboxItemKind.App => 1,
                OmniboxItemKind.Setting => 2,
                OmniboxItemKind.FileOrFolder => tier == 0 ? 2 : (usageCount > 0 ? 2 : 3),
                OmniboxItemKind.ToolPage => 5, // Settings pages ALWAYS yield to runnable Actions, Apps & exact files!
                _ => 4
            };

            int subRank = matchRank * 2 + (exactStem ? 1 : 0);
            int demoteRank = kind == OmniboxItemKind.FileOrFolder && isDemoted ? 1 : 0;
            int depth = kind == OmniboxItemKind.FileOrFolder ? SearchPolicy.PathDepth(path) : 0;
            int pathLen = kind == OmniboxItemKind.FileOrFolder ? (path ?? String.Empty).Length : 0;
            return (tier, isNoise ? catOrder + 8 : catOrder, subRank, -usageCount, -lastOpen, demoteRank, (title ?? String.Empty).Length, depth, pathLen);
        }
    }
}
