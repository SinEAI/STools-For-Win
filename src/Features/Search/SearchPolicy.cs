using System;
using System.Collections.Generic;
using System.Text;

namespace STools.Features.Search
{
    // Search-time presentation policy only: every accessible entry stays indexed.
    public static class SearchPolicy
    {
        private static readonly string[] NoiseDirectories = new[]
        {
            "appdata", ".git", "node_modules", "__pycache__", ".venv",
            "cache", "caches", ".cache", ".pytest_cache", ".mypy_cache"
        };
        private static readonly string[] SystemRoots = new[] { "\\Windows", "\\Program Files", "\\Program Files (x86)" };

        // Soft-demoted internal/build directories: never hard-hidden when no better match exists,
        // but ranked strictly below clean user folders/files of equal match quality.
        private static readonly string[] DemotedDirectories = new[]
        {
            "target", "obj", "bin", "dist", "artifacts", "scratch", "vcpkg",
            "temp", "tmp", "packages", "vendor", "third_party"
        };

        public static int PathDepth(string path)
        {
            if (string.IsNullOrEmpty(path)) return 0;
            int depth = 0;
            int len = path.Length;
            while (len > 0 && (path[len - 1] == '\\' || path[len - 1] == '/')) len--;
            for (int i = 0; i < len; i++)
            {
                if (path[i] == '\\' || path[i] == '/') depth++;
            }
            return depth;
        }

        public static bool IsDemotedPath(string path, ResultKind kind)
        {
            if (kind is ResultKind.App or ResultKind.Setting || string.IsNullOrEmpty(path)) return false;
            string dir = kind == ResultKind.File ? System.IO.Path.GetDirectoryName(path) : path;
            return IsDemotedDirectoryPath(dir);
        }

        public static bool IsDemotedDirectoryPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string value = path.Replace('/', '\\').TrimEnd('\\');
            int start = 0;
            if (value.Length >= 2 && value[1] == ':') start = 2;
            while (start < value.Length)
            {
                while (start < value.Length && value[start] == '\\') start++;
                if (start >= value.Length) break;
                int next = value.IndexOf('\\', start);
                int end = next < 0 ? value.Length : next;
                ReadOnlySpan<char> seg = value.AsSpan(start, end - start);
                if (seg.Length > 1 && seg[0] == '.') return true; // hidden dot-directory (.git, .config, .cache, etc.)
                foreach (string d in DemotedDirectories)
                {
                    if (seg.Equals(d.AsSpan(), StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                start = end + 1;
            }
            return false;
        }

        public static string NormalizeQuery(string query)
        {
            string result = (query ?? String.Empty).Trim();
            if (result.Length >= 2 && result[0] == '"' && result[result.Length - 1] == '"')
                result = result.Substring(1, result.Length - 2).Trim();
            result = ExpandLeadingPathPrefix(result);
            return HasExplicitAbsolutePath(result) ? result.Replace('/', '\\') : result;
        }

        private static string ExpandLeadingPathPrefix(string value)
        {
            if (String.IsNullOrEmpty(value)) return value;

            // 1. Expand leading "~", "~\", or "~/" to UserProfile
            if (value == "~" || value.StartsWith("~\\", StringComparison.Ordinal) || value.StartsWith("~/", StringComparison.Ordinal))
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!String.IsNullOrWhiteSpace(home))
                {
                    string cleanHome = home.TrimEnd('\\', '/');
                    return value.Length == 1 ? cleanHome + "\\" : cleanHome + "\\" + value.Substring(2);
                }
                return value;
            }

            // 2. Expand leading "%ENV_VAR%" or "%ENV_VAR%\..." / "%ENV_VAR%/..." when ENV_VAR resolves to a local/UNC path
            if (value.Length >= 3 && value[0] == '%')
            {
                int close = value.IndexOf('%', 1);
                if (close > 1 && (close == value.Length - 1 || value[close + 1] == '\\' || value[close + 1] == '/'))
                {
                    string varName = value.Substring(1, close - 1);
                    string envVal = Environment.GetEnvironmentVariable(varName);
                    if (!String.IsNullOrWhiteSpace(envVal))
                    {
                        string cleanEnv = envVal.Trim().TrimEnd('\\', '/');
                        bool isRooted = (cleanEnv.Length >= 2 && Char.IsLetter(cleanEnv[0]) && cleanEnv[1] == ':')
                                        || cleanEnv.StartsWith("\\\\", StringComparison.Ordinal);
                        if (isRooted)
                        {
                            return close == value.Length - 1
                                ? cleanEnv + "\\"
                                : cleanEnv + "\\" + value.Substring(close + 2);
                        }
                    }
                }
            }

            return value;
        }

        public static bool HasExplicitAbsolutePath(string query)
        {
            string value = (query ?? String.Empty).Trim();
            if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"') value = value.Substring(1, value.Length - 2).Trim();
            if (value.Length >= 3 && Char.IsLetter(value[0]) && value[1] == ':' && (value[2] == '\\' || value[2] == '/')) return true;
            if (value.StartsWith("\\\\", StringComparison.Ordinal) && value.Length > 2)
            {
                int serverEnd = value.IndexOf('\\', 2);
                return serverEnd > 2 && serverEnd < value.Length - 1;
            }
            return false;
        }

        public static bool IsNoisePath(string path, ResultKind kind)
        {
            if (kind == ResultKind.App || kind == ResultKind.Setting) return false;
            return IsNoiseDirectoryPath(kind == ResultKind.File ? System.IO.Path.GetDirectoryName(path) : path) || (kind == ResultKind.File && IsNoiseExtension(System.IO.Path.GetFileName(path)));
        }

        public static bool IsNoiseDirectoryPath(string path)
        {
            string value = (path ?? String.Empty).Replace('/', '\\').TrimEnd('\\');
            if (value.Length >= 3 && value[1] == ':')
            {
                string relative = value.Substring(2);
                foreach (string root in SystemRoots)
                    if (relative.Equals(root, StringComparison.OrdinalIgnoreCase) || relative.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return true;
            }
            foreach (string directory in NoiseDirectories)
                if (value.IndexOf("\\" + directory + "\\", StringComparison.OrdinalIgnoreCase) >= 0 || value.EndsWith("\\" + directory, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public static bool IsNoiseExtension(string name)
        {
            if (String.IsNullOrEmpty(name)) return false;
            int dot = name.LastIndexOf('.');
            if (dot < 0) return false;
            int length = name.Length - dot;
            if (length == 6) return name.EndsWith(".cache", StringComparison.OrdinalIgnoreCase);
            return length == 4 && (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sys", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".mui", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".log", StringComparison.OrdinalIgnoreCase));
        }

        internal static bool ExactStem(ReadOnlySpan<char> name, string query) =>
            query.Length > 0 && name.LastIndexOf('.') == query.Length &&
            name[..query.Length].Equals(query, StringComparison.OrdinalIgnoreCase);

        internal static bool IsUnderExplicitTestRoot(string path)
        {
            string root = Environment.GetEnvironmentVariable("STOOLS_TEST_SEARCH_ROOT");
            return !string.IsNullOrWhiteSpace(root) && Within(path, System.IO.Path.GetFullPath(root));
        }

        internal static bool EndsAtPathBoundary(ReadOnlySpan<char> pathWithTrailingSeparator, ReadOnlySpan<char> prefix)
        {
            if (prefix.IsEmpty || pathWithTrailingSeparator.Length < prefix.Length) return false;
            if (!pathWithTrailingSeparator.EndsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            int start = pathWithTrailingSeparator.Length - prefix.Length;
            return start == 0 || pathWithTrailingSeparator[start - 1] is '\\' or '/';
        }

        internal static bool Within(string path, string parent)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrWhiteSpace(parent)) return false;
            var root = parent.AsSpan().TrimEnd('\\').TrimEnd('/');
            return path.AsSpan().StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                (path.Length == root.Length || path[root.Length] is '\\' or '/');
        }

        internal sealed class FileQuery
        {
            private readonly string _input;
            private readonly string[] _extensions;
            private readonly string[] _directories;
            private readonly bool _fileName;

            internal bool CanPruneByName(SearchResult worst) =>
                !worst.ExactStem && !worst.IsNoise && !worst.IsDemoted;

            internal readonly bool PathTerms;
            internal readonly bool CanRequestNoise;

            internal FileQuery(string input, string[] terms)
            {
                _input = input;
                PathTerms = input.IndexOfAny(['\\', '/']) >= 0;
                _fileName = input.Length > 1 && (input[0] == '.' || QuickSearchRouting.LooksLikeFileName(input));
                _extensions = Array.FindAll(terms, t => t.Length > 1 && t[0] == '.' && t.IndexOf('.', 1) < 0);
                _directories = Array.FindAll(input.Split([' ', '\\', '/'], StringSplitOptions.RemoveEmptyEntries),
                    t => Array.Exists(NoiseDirectories, d => d.Equals(t, StringComparison.OrdinalIgnoreCase)) ||
                         Array.Exists(SystemRoots, d => d.AsSpan(1).Equals(t, StringComparison.OrdinalIgnoreCase)));
                CanRequestNoise = _fileName || _extensions.Length > 0 || _directories.Length > 0;
            }

            internal bool AllowsNoise(string name, string path)
            {
                if (_fileName && name.Equals(_input, StringComparison.OrdinalIgnoreCase)) return true;
                foreach (var ext in _extensions)
                    if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) return true;
                foreach (var dir in _directories)
                    if (name.Equals(dir, StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith("\\" + dir, StringComparison.OrdinalIgnoreCase) ||
                        path.Contains("\\" + dir + "\\", StringComparison.OrdinalIgnoreCase)) return true;
                return false;
            }
        }

        public static bool Matches(SearchResult item, string query)
        {
            if (item == null) return false;
            string[] terms = NormalizeQuery(query).Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            foreach (string term in terms)
                if ((item.Name ?? String.Empty).IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0 && (item.Path ?? String.Empty).IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0) return false;
            return true;
        }
    }
}

