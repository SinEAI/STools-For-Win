using System;
using System.Collections.Generic;
using System.Linq;

namespace STools.Features.Search;

// Presentation & routing heuristics only: never submits a request or touches disk.
public static class QuickSearchRouting
{
    private static readonly string[] ChineseQuestionPhrases = {
        "为什么", "为何", "怎么办", "怎么", "如何", "怎样", "是什么", "什么是", "啥是", "叫什么",
        "什么", "有什么", "有哪些", "有没有", "是不是", "能不能", "可不可以", "是否",
        "多少", "几个", "什么时候", "何时", "多久", "多大", "多高", "多长", "多远",
        "哪里", "在哪", "哪个", "哪种", "哪些", "哪儿", "谁是", "是谁", "谁的"
    };

    private static readonly string[] EnglishQuestions = {
        "what", "how", "why", "when", "where", "who", "which", "whose",
        "is", "are", "was", "were", "can", "could", "should", "does", "do", "did"
    };

    private static readonly string[] TrailingAiChineseStems = {
        "什么是", "是什么", "啥是", "什么叫", "为什么", "为何", "怎么", "如何", "怎样",
        "有没有", "关于", "最强", "最好", "最好的", "最强的", "哪个", "哪些", "学习", "使用",
        "用", "学", "做", "的"
    };

    private static readonly string[] TrailingAiEnglishStems = {
        "what is", "what's", "whats", "who is", "how to", "why", "about", "best",
        "using", "use", "learn", "is", "are", "for", "of", "the", "a", "an", "with", "to"
    };

    /// <summary>
    /// Returns true when a query ending in " AI" / "ai" uses "AI" as part of the sentence/object
    /// (e.g. "什么是 AI", "what is AI", "最好的 AI") rather than as a trailing recall command.
    /// </summary>
    internal static bool TakesTrailingAiAsObject(string subjectBeforeAi)
    {
        if (string.IsNullOrWhiteSpace(subjectBeforeAi)) return true;
        string s = subjectBeforeAi.Trim();
        foreach (string stem in TrailingAiChineseStems)
        {
            if (s.EndsWith(stem, StringComparison.Ordinal)) return true;
        }
        string lower = s.ToLowerInvariant();
        foreach (string stem in TrailingAiEnglishStems)
        {
            if (lower.Equals(stem, StringComparison.Ordinal)) return true;
            if (lower.Length > stem.Length && lower.EndsWith(stem, StringComparison.Ordinal) &&
                char.IsWhiteSpace(lower[lower.Length - stem.Length - 1]))
                return true;
        }
        return false;
    }

    // Proactive placement for genuine interrogative questions (never hijacks plain local nouns like "项目版本").
    // Returns 0 when no exact local match competes, 1 (at most Down+Enter) when an exact local item exists, or -1 otherwise.
    public static int Placement(string query, IReadOnlyList<SearchResult> matches)
    {
        if (!CanFallback(query)) return -1;
        string value = SearchPolicy.NormalizeQuery(query);

        if (!HasMeaningfulCharacter(value) || IsLocalAddress(value) || LooksLikeFileName(value)) return -1;
        if (IsNaturalQuestion(value))
            return matches.Any(item => IsStrongLocal(item, value)) ? Math.Min(1, matches.Count) : 0;
        return -1;
    }

    /// <summary>
    /// Returns true when local search yielded no strong clean matches and the query is a meaningful term/phrase
    /// worth falling back to QuickSearch / Translation instead of a dead-end empty state.
    /// Rejects paths, URLs, filenames with extensions, pure numbers/versions, and 1-3 char ASCII/pinyin stubs.
    /// </summary>
    public static bool CanFallbackWhenEmpty(string query)
    {
        if (!CanFallback(query)) return false;
        string value = SearchPolicy.NormalizeQuery(query);
        if (value.Length < 2 || IsLocalAddress(value) || LooksLikeFileName(value)) return false;
        if (InlineCalculator.TryEvaluate(value, out _)) return false;

        int han = 0, foreignLetters = 0, digits = 0, spaces = 0;
        for (int i = 0; i < value.Length; i++)
        {
            int cp = char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])
                ? char.ConvertToUtf32(value[i], value[++i])
                : value[i];
            if ((cp >= 0x4E00 && cp <= 0x9FFF) || (cp >= 0x3400 && cp <= 0x4DBF) || (cp >= 0x20000 && cp <= 0x2CEAF))
                han++;
            else if (char.IsLetter((char)Math.Min(cp, 0xFFFF)))
                foreignLetters++;
            else if (cp is >= '0' and <= '9')
                digits++;
            else if (char.IsWhiteSpace((char)Math.Min(cp, 0xFFFF)))
                spaces++;
        }

        int totalLetters = han + foreignLetters;
        if (totalLetters == 0) return false; // pure numbers / dates / IP / symbols
        if (han == 0 && digits > foreignLetters) return false; // version strings like v0.6.0, 2026a
        if (han >= 2) return true;
        if (foreignLetters >= 4) return true;
        if (spaces > 0 && totalLetters >= 3) return true;
        return false;
    }

    public static bool CanFallback(string query)
    {
        string value = (query ?? "").Trim();
        return value.Length > 0 && value.Length <= 8192;
    }

    private static bool HasMeaningfulCharacter(string value)
    {
        foreach (char c in value) if (char.IsLetterOrDigit(c)) return true;
        return false;
    }

    internal static bool IsLocalAddress(string value)
    {
        if (value.Length >= 2 && char.IsLetter(value[0]) && value[1] == ':') return true;
        if (value.StartsWith("\\", StringComparison.Ordinal) || value.StartsWith("/", StringComparison.Ordinal) ||
            value.StartsWith(".\\", StringComparison.Ordinal) || value.StartsWith("..\\", StringComparison.Ordinal) ||
            value.StartsWith("~\\", StringComparison.Ordinal) ||
            value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith("../", StringComparison.Ordinal) ||
            value.StartsWith("~/", StringComparison.Ordinal)) return true;
        if (value.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase)) return true;
        if (value.Length >= 3 && value[0] == '%' && SearchPolicy.HasExplicitAbsolutePath(SearchPolicy.NormalizeQuery(value)))
            return true;
        int separator = value.IndexOf('\\');
        if (separator >= 0 && value.IndexOf('?') < 0 && value.IndexOf('\uFF1F') < 0 &&
            !StartsWithEnglishQuestion(value) && !HasChineseQuestionPhrase(value.Substring(0, separator))) return true;
        return Uri.TryCreate(value, UriKind.Absolute, out Uri address) &&
            (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps ||
             address.Scheme == Uri.UriSchemeFtp || address.Scheme == Uri.UriSchemeFile);
    }

    internal static bool IsStrongLocal(SearchResult item, string value)
    {
        string name = item.Name ?? string.Empty;
        if (name.Equals(value, StringComparison.OrdinalIgnoreCase)) return true;
        if (item.Kind == ResultKind.File)
        {
            int dot = name.LastIndexOf('.');
            if (dot > 0 && name.Substring(0, dot).Equals(value, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (item.Kind == ResultKind.App)
        {
            if (AppNameMatcher.IsLocalizedAlias(name, value)) return true;
            if (!string.IsNullOrEmpty(item.TargetStem) && item.TargetStem.Equals(value, StringComparison.OrdinalIgnoreCase)) return true;
            AppNameMatcher.ExtractAsciiAppTokens(name, out string acronym, out string compact);
            if ((!string.IsNullOrEmpty(acronym) && acronym.Equals(value, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(compact) && compact.Equals(value, StringComparison.OrdinalIgnoreCase)))
                return true;
            string alias = AppNameMatcher.Alias(name);
            if (alias.Length > 0 && alias.Equals(value, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static bool IsNaturalQuestion(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (IsLocalAddress(value)) return false;
        if (value.IndexOf('?') >= 0 || value.IndexOf('\uFF1F') >= 0) return true;
        if (StartsWithEnglishQuestion(value)) return true;
        int separator = value.IndexOf('\\');
        if (separator >= 0 && HasChineseQuestionPhrase(value.Substring(0, separator))) return true;
        if (LooksLikeFileName(value)) return false;
        return HasChineseQuestionPhrase(value);
    }

    private static bool StartsWithEnglishQuestion(string value)
    {
        foreach (string word in EnglishQuestions)
            if (value.Length > word.Length && value.StartsWith(word, StringComparison.OrdinalIgnoreCase) &&
                char.IsWhiteSpace(value[word.Length]) && !string.IsNullOrWhiteSpace(value.Substring(word.Length))) return true;
        return false;
    }

    private static bool HasChineseQuestionPhrase(string value)
    {
        foreach (string phrase in ChineseQuestionPhrases)
            if (value.IndexOf(phrase, StringComparison.Ordinal) >= 0) return true;
        return false;
    }

    internal static bool LooksLikeFileName(string value)
    {
        int dot = value.LastIndexOf('.');
        if (dot <= 0 || value.Length - dot > 13 || value.Length == dot + 1) return false;
        for (int i = dot + 1; i < value.Length; i++)
            if (value[i] > 127 || !char.IsLetterOrDigit(value[i])) return false;
        return true;
    }
}
