using System;

namespace STools.Features.Search;

internal enum InputAction { Local, Calculate, Ask, Translate }

internal sealed record SearchIntent(string Subject, string Filter, InputAction Action = InputAction.Local,
    bool Literal = false, bool LocalRequest = false, string TargetLanguage = null, FileDateFilter Date = default)
{
    internal static SearchIntent Parse(string raw, string filter, bool composing = false)
    {
        string text = (raw ?? "").Trim();
        if (composing || text.Length == 0) return new(text, filter);
        if (text.Length > 1 && text[0] == '"' && text[^1] == '"')
            return new(text[1..^1], filter, Literal: true);
        if (text[0] is '?' or '？')
        {
            string rest = text[1..].Trim();
            if (rest.Length > 0) return new(rest, filter, InputAction.Ask);
        }

        // 1. Whitespace-separated unambiguous recall tokens (works after any language/subject)
        int end = text.Length - 1;
        while (end >= 0 && !char.IsWhiteSpace(text[end])) end--;
        if (end > 0)
        {
            string subject = text[..end].TrimEnd();
            string modifier = text[(end + 1)..].ToLowerInvariant();
            switch (modifier)
            {
                case "ai":
                    if (subject.Length > 0 &&
                        !QuickSearchRouting.IsLocalAddress(text) &&
                        !QuickSearchRouting.TakesTrailingAiAsObject(subject))
                        return new(subject, filter, InputAction.Ask);
                    break;
                case "fy":
                case "tr":
                case "fanyi":
                case "翻译":
                    if (subject.Length > 0 && !QuickSearchRouting.IsLocalAddress(text))
                        return new(subject, filter, InputAction.Translate);
                    break;
                case "jq":
                case "jsq":
                case "js":
                case "calc":
                case "计算":
                    if (subject.Length > 0 && InlineCalculator.TryEvaluate("=" + subject, out _))
                        return new(subject, filter, InputAction.Calculate);
                    break;
            }
        }

        // 2. Explicit translation prefix / language direction ("fy 微信", "中译英 API", "API in chinese")
        if (InlineTranslationRouting.TryExplicit(text, out var translation))
            return new(translation.SourceText, filter, InputAction.Translate, TargetLanguage: translation.TargetLanguage);

        // 3. Direct recall suffix without space across a clean script boundary (never collides with English words like "spotify"/"openai"):
        // e.g. "微信fy", "美国总统fy", "美国总统？fy", "微信ai", "美国总统ai", "2026-11-27jq".
        if (text.Length >= 3 && !QuickSearchRouting.IsLocalAddress(text) && !QuickSearchRouting.LooksLikeFileName(text))
        {
            string prefix2 = text[..^2];
            string tail2 = text[^2..];
            char prev = prefix2[^1];
            if (IsDirectBoundary(prev))
            {
                if (tail2.Equals("fy", StringComparison.OrdinalIgnoreCase))
                    return new(prefix2.TrimEnd(), filter, InputAction.Translate);
                if (tail2.Equals("ai", StringComparison.OrdinalIgnoreCase) &&
                    !QuickSearchRouting.TakesTrailingAiAsObject(prefix2))
                    return new(prefix2.TrimEnd(), filter, InputAction.Ask);
            }
            else if ((char.IsDigit(prev) || prev is ')' or '）' or '%') &&
                tail2.Equals("jq", StringComparison.OrdinalIgnoreCase) &&
                InlineCalculator.TryEvaluate("=" + prefix2, out _))
            {
                return new(prefix2.TrimEnd(), filter, InputAction.Calculate);
            }
        }

        return Local(text, filter);
    }

    private static bool IsDirectBoundary(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF') ||
        c is '？' or '?' or '！' or '!' or '。';

    private static SearchIntent Local(string text, string filter)
    {
        if (QuickSearchRouting.IsLocalAddress(text))
            return new(text, filter, Literal: true, LocalRequest: true);
        if (FileDateFilter.TryParse(text, out var term, out var date))
            return new(term is "文件" or "文档" ? "" : term, filter == "all" ? "files" : filter, LocalRequest: true, Date: date);
        if (QuickSearchRouting.LooksLikeFileName(text))
            return new(text, filter, Literal: true, LocalRequest: true);
        return new(text, filter);
    }
}
