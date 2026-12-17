using System;

namespace STools.Features.Search
{
    public sealed class TranslationIntent
    {
        public string SourceText { get; init; } = "";
        public bool Explicit { get; init; }
        public string TargetLanguage { get; init; }
        public int InsertIndex { get; init; }
    }

    /// <summary>
    /// 搜索框内联双向翻译路由：支持自然表达与无前缀外语识别，同时支持 fy / tr / 翻译 作为显式兜底召回。
    /// </summary>
    public static class InlineTranslationRouting
    {
        private static readonly string[] ExplicitPrefixes =
        {
            "fy ", "fanyi ", "tr ", "trans ", "translate ",
            "翻译 ", "翻译:", "翻译：", "中译英 ", "英译中 "
        };

        private static readonly string[] ExplicitSuffixes =
        {
            " fy", " tr", " fanyi", " 翻译", " in english", " in chinese"
        };

        internal static bool TryExplicit(string rawQuery, out TranslationIntent intent)
        {
            intent = null;
            if (string.IsNullOrWhiteSpace(rawQuery)) return false;
            string trimmed = rawQuery.Trim();
            if (trimmed.Length is 0 or > 4100) return false;

            // 1. Explicit prefix trigger: "fy 幂等性", "tr idempotent", "翻译 并发控制"
            foreach (string prefix in ExplicitPrefixes)
            {
                if (trimmed.Length > prefix.Length && trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    string body = trimmed.Substring(prefix.Length).Trim();
                    if (body.Length > 0)
                    {
                        intent = new TranslationIntent
                        {
                            SourceText = body,
                            Explicit = true,
                            TargetLanguage = prefix is "中译英 " ? "en" : prefix is "英译中 " ? "zh-Hans" : null
                        };
                        return true;
                    }
                }
            }

            // 2. Explicit suffix trigger: "幂等性 英文", "并发锁 in english", "微信 fy"
            foreach (string suffix in ExplicitSuffixes)
            {
                if (trimmed.Length > suffix.Length && trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    string body = trimmed.Substring(0, trimmed.Length - suffix.Length).Trim();
                    if (body.Length > 0 && !LooksLikePathOrUrl(body))
                    {
                        intent = new TranslationIntent
                        {
                            SourceText = body,
                            Explicit = true,
                            TargetLanguage = suffix is " in english" ? "en"
                                : suffix is " in chinese" ? "zh-Hans" : null
                        };
                        return true;
                    }
                }
            }

            return false;
        }

        public static bool TryMatch(string rawQuery, bool hasStrongLocalMatch, int totalLocalCount, out TranslationIntent intent)
        {
            if (TryExplicit(rawQuery, out intent)) return true;
            string trimmed = rawQuery?.Trim() ?? "";
            if (trimmed.Length is 0 or > 1000) return false;
            if (LooksLikePathOrUrl(trimmed) || LooksLikeCodeOrFilename(trimmed))
                return false;
            if (InlineCalculator.TryEvaluate(trimmed, out _))
                return false;

            // Natural questions ("为什么...", "今天北京天气", "how many...") belong to QuickSearch (随手搜), not literal translation
            if (QuickSearchRouting.IsNaturalQuestion(trimmed))
                return false;

            AnalyzeScript(trimmed, out int hanCount, out int latinLetters, out int otherForeign, out int digits, out int spaces);
            int foreignLetters = latinLetters + otherForeign;

            // Foreign word or sentence -> Chinese
            if (hanCount == 0 && foreignLetters >= 2 && digits * 2 <= foreignLetters)
            {
                bool multiWord = spaces > 0 && trimmed.Length >= 5;
                if (multiWord)
                {
                    int insertAt = hasStrongLocalMatch ? Math.Min(totalLocalCount, 2) : 0;
                    intent = new TranslationIntent { SourceText = trimmed, Explicit = false, InsertIndex = insertAt };
                    return true;
                }

                // Single foreign word: only when nothing matched locally (never hijacks installed apps like "code" or "Edge"!)
                if (!hasStrongLocalMatch && totalLocalCount == 0 && (otherForeign >= 2 || latinLetters >= 4))
                {
                    intent = new TranslationIntent { SourceText = trimmed, Explicit = false, InsertIndex = 0 };
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Distinguishes proper tech entities / acronyms / model names (e.g. "GPT5", "DeepSeek", "CUDA")
        /// from ordinary dictionary words ("ephemeral", "idempotency") when zero local matches exist.
        /// </summary>
        internal static bool IsTechEntityOrAcronym(string rawQuery)
        {
            string s = (rawQuery ?? "").Trim();
            if (s.Length == 0 || s.IndexOf(' ') >= 0) return false;
            int upper = 0, lower = 0, digits = 0;
            bool internalUpper = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c is >= 'A' and <= 'Z')
                {
                    upper++;
                    if (i > 0) internalUpper = true;
                }
                else if (c is >= 'a' and <= 'z') lower++;
                else if (c is >= '0' and <= '9') digits++;
            }
            if (digits > 0 && (upper + lower) > 0) return true; // GPT5, iPhone17, HTTP2
            if (upper >= 2 && lower == 0) return true; // CUDA, NASA, LLM
            if (internalUpper && lower > 0) return true; // DeepSeek, ChatGPT, OpenAI
            return false;
        }

        /// <summary>Whether offering Translation as a quiet secondary fallback row (#2) makes sense.</summary>
        internal static bool CanOfferSecondaryTranslation(string rawQuery)
        {
            string trimmed = (rawQuery ?? "").Trim();
            if (trimmed.Length is < 2 or > 120) return false;
            if (LooksLikePathOrUrl(trimmed) || LooksLikeCodeOrFilename(trimmed)) return false;
            return true;
        }

        private static void AnalyzeScript(string s, out int han, out int latin, out int otherForeign, out int digits, out int spaces)
        {
            han = latin = otherForeign = digits = spaces = 0;
            for (int i = 0; i < s.Length; i++)
            {
                int cp = char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])
                    ? char.ConvertToUtf32(s[i], s[++i])
                    : s[i];
                if ((cp >= 0x4E00 && cp <= 0x9FFF) || (cp >= 0x3400 && cp <= 0x4DBF) || (cp >= 0x20000 && cp <= 0x2CEAF))
                    han++;
                else if ((cp >= 'a' && cp <= 'z') || (cp >= 'A' && cp <= 'Z') || (cp >= 0x00C0 && cp <= 0x024F))
                    latin++;
                else if ((cp >= 0x3040 && cp <= 0x30FF) || // Hiragana & Katakana
                         (cp >= 0xAC00 && cp <= 0xD7AF) || // Hangul
                         (cp >= 0x0400 && cp <= 0x04FF) || // Cyrillic
                         (cp >= 0x0370 && cp <= 0x03FF))   // Greek
                    otherForeign++;
                else if (cp >= '0' && cp <= '9')
                    digits++;
                else if (cp == ' ')
                    spaces++;
            }
        }

        private static bool LooksLikePathOrUrl(string s)
        {
            if (s.Length >= 2 && char.IsLetter(s[0]) && s[1] == ':') return true;
            if (s.IndexOf('\\') >= 0 || s.StartsWith("/") || s.StartsWith("./") || s.StartsWith("../") || s.StartsWith("~/")) return true;
            if (s.IndexOf("://", StringComparison.Ordinal) >= 0 ||
                s.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                return true;
            return false;
        }

        private static bool LooksLikeCodeOrFilename(string s)
        {
            if (s.IndexOf(' ') < 0)
            {
                int dot = s.LastIndexOf('.');
                if (dot > 0 && dot < s.Length - 1 && s.Length - dot <= 10)
                    return true;
            }
            return false;
        }
    }
}
