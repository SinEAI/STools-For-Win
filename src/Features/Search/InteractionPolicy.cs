using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace STools.Features.Search
{
    public static class InteractionPolicy
    {
        // Only the application preview interprets IME syllable separators.
        // Committed text and literal file/path queries remain untouched.
        public static string ApplicationQuery(string text, bool composing)
        {
            string value = text ?? String.Empty;
            if (!composing || value.Length == 0) return value;
            var normalized = new StringBuilder();
            foreach (char c in value)
            {
                if (c == '\'' || c == '\u2019') continue;
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))) return value;
                normalized.Append(c);
            }
            return normalized.Length > 0 ? normalized.ToString() : value;
        }

        public static List<SearchResult> StableResults(IEnumerable<SearchResult> previous, List<SearchResult> current)
        {
            var lookup = current.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
            var stable = previous.Where(x => lookup.ContainsKey(x.Id)).Select(x => lookup[x.Id]).ToList();
            var seen = new HashSet<string>(stable.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
            stable.AddRange(current.Where(x => !seen.Contains(x.Id)));
            // Stable within each group; applications still precede files.
            return stable.OrderBy(x => SearchRanking.Group(x.Kind)).ToList();
        }
    }

    public static class ApplicationPolicy
    {
        private static readonly string[] AuxiliaryPrefixes = { "卸载", "更新", "uninstall", "uninstaller", "update", "updater" };
        public static bool IsAuxiliary(string name)
        {
            string value = (name ?? String.Empty).Trim();
            return AuxiliaryPrefixes.Any(p => value.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                || value.EndsWith("卸载程序", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith("更新程序", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith(" uninstaller", StringComparison.OrdinalIgnoreCase)
                || value.EndsWith(" updater", StringComparison.OrdinalIgnoreCase);
        }
        public static bool RequestsAuxiliary(string query)
        {
            string value = query ?? String.Empty;
            return new[] { "卸载", "更新", "uninstall", "update" }.Any(p => value.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0);
        }
        internal static string AuxiliarySql()
        {
            return "CASE WHEN i.kind=0 AND (i.name_norm LIKE '卸载%' OR i.name_norm LIKE '更新%' OR i.name_norm LIKE 'uninstall%' OR i.name_norm LIKE 'update%' OR i.name_norm LIKE '%卸载程序' OR i.name_norm LIKE '%更新程序' OR i.name_norm LIKE '% uninstaller' OR i.name_norm LIKE '% updater') THEN 1 ELSE 0 END";
        }
    }
}

