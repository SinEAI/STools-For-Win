using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace STools.Features.Search
{
    public sealed class DirectTargetMatch
    {
        public bool IsUrl { get; init; }
        public bool IsDirectory { get; init; }
        public string Target { get; init; } = "";
        public string DisplayTitle { get; init; } = "";
        public string Subtitle { get; init; } = "";
        public bool PreferTop { get; init; } = true;
    }

    /// <summary>
    /// 搜索框路径（含 %环境变量% / ~）与网址直达识别器：严格防误判普通文件名或代码符号。
    /// </summary>
    public static class DirectTargetRouting
    {
        private static readonly HashSet<string> WebTlds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "com", "cn", "org", "net", "edu", "gov", "io", "dev", "ai", "app", "me", "tv", "cc",
            "top", "hk", "tw", "uk", "jp", "de", "fr", "co", "xyz", "info", "tech", "cloud"
        };

        private static readonly Regex BareDomainRegex = new Regex(
            @"^(?<host>([a-zA-Z0-9-]+\.)+(?<tld>[a-zA-Z]{2,10}))(?<port>:\d{2,5})?(?<rest>/[^\s]*)?$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly Regex LocalhostOrIpPortRegex = new Regex(
            @"^(localhost|127\.\d{1,3}\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|10\.\d{1,3}\.\d{1,3}\.\d{1,3})(:\d{2,5})(/[^\s]*)?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static bool TryResolve(string rawQuery, out DirectTargetMatch match)
        {
            match = null;
            if (String.IsNullOrWhiteSpace(rawQuery)) return false;
            string trimmed = rawQuery.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[trimmed.Length - 1] == '"')
                trimmed = trimmed.Substring(1, trimmed.Length - 2).Trim();
            if (trimmed.Length == 0 || trimmed.Length > 2048) return false;

            // 1. Environment variable / tilde / explicit local path
            if (TryResolveLocalPath(trimmed, out match))
                return true;

            // 2. Explicit http(s):// URL or bare domain URL
            if (TryResolveWebUrl(trimmed, out match))
                return true;

            return false;
        }

        private static bool TryResolveLocalPath(string input, out DirectTargetMatch match)
        {
            match = null;
            bool hasEnvVar = input.IndexOf('%') >= 0 && input.IndexOf('%', input.IndexOf('%') + 1) > 0;
            bool isTilde = input == "~" || input.StartsWith("~\\", StringComparison.Ordinal) || input.StartsWith("~/", StringComparison.Ordinal);
            bool isDriveOrUnc = (input.Length >= 2 && Char.IsLetter(input[0]) && input[1] == ':' && (input.Length == 2 || input[2] == '\\' || input[2] == '/'))
                                || (input.StartsWith("\\\\", StringComparison.Ordinal) && input.Length > 3);

            if (!hasEnvVar && !isTilde && !isDriveOrUnc)
                return false;

            string expanded = input;
            if (hasEnvVar)
            {
                expanded = Environment.ExpandEnvironmentVariables(expanded);
                if (expanded.IndexOf('%') >= 0 && String.Equals(expanded, input, StringComparison.Ordinal))
                    return false; // Unresolved %UNKNOWN_VAR%
            }
            if (isTilde)
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (String.IsNullOrWhiteSpace(home)) return false;
                expanded = input.Length == 1
                    ? home
                    : Path.Combine(home, input.Substring(2).Replace('/', '\\'));
            }
            else if (expanded.Length == 2 && Char.IsLetter(expanded[0]) && expanded[1] == ':')
            {
                expanded += "\\";
            }
            else
            {
                expanded = expanded.Replace('/', '\\');
            }

            try
            {
                string full = Path.GetFullPath(expanded);
                // An explicit UNC or remote path must not wait on a metadata probe.
                // Opening still goes through the shell; a dead share fails there instead of freezing search.
                if (PathPresence.MayStall(full))
                {
                    bool asDirectory = full.EndsWith("\\", StringComparison.Ordinal) || full.EndsWith("/", StringComparison.Ordinal);
                    match = new DirectTargetMatch
                    {
                        IsUrl = false,
                        IsDirectory = asDirectory,
                        Target = full,
                        DisplayTitle = asDirectory || string.IsNullOrEmpty(Path.GetFileName(full)) ? full : Path.GetFileName(full),
                        Subtitle = asDirectory ? "直接打开此文件夹" : full,
                        PreferTop = true
                    };
                    return true;
                }
                if (Directory.Exists(full))
                {
                    match = new DirectTargetMatch
                    {
                        IsUrl = false,
                        IsDirectory = true,
                        Target = full,
                        DisplayTitle = full,
                        Subtitle = "直接打开此文件夹",
                        PreferTop = true
                    };
                    return true;
                }
                if (File.Exists(full))
                {
                    match = new DirectTargetMatch
                    {
                        IsUrl = false,
                        IsDirectory = false,
                        Target = full,
                        DisplayTitle = Path.GetFileName(full),
                        Subtitle = full,
                        PreferTop = true
                    };
                    return true;
                }
            }
            catch
            {
                // Invalid path chars or inaccessible network share
            }
            return false;
        }

        private static bool TryResolveWebUrl(string input, out DirectTargetMatch match)
        {
            match = null;
            if (input.IndexOf(' ') >= 0) return false;

            if (input.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                input.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                if (Uri.TryCreate(input, UriKind.Absolute, out Uri explicitUri) &&
                    !String.IsNullOrWhiteSpace(explicitUri.Host) &&
                    (explicitUri.Host.IndexOf('.') > 0 || explicitUri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
                {
                    match = new DirectTargetMatch
                    {
                        IsUrl = true,
                        Target = explicitUri.AbsoluteUri,
                        DisplayTitle = input,
                        Subtitle = "在默认浏览器中打开",
                        PreferTop = true
                    };
                    return true;
                }
                return false;
            }

            if (LocalhostOrIpPortRegex.IsMatch(input))
            {
                string full = "http://" + input;
                if (Uri.TryCreate(full, UriKind.Absolute, out Uri localUri))
                {
                    match = new DirectTargetMatch
                    {
                        IsUrl = true,
                        Target = localUri.AbsoluteUri,
                        DisplayTitle = input,
                        Subtitle = "在默认浏览器中打开",
                        PreferTop = true
                    };
                    return true;
                }
            }

            Match m = BareDomainRegex.Match(input);
            if (!m.Success) return false;
            string tld = m.Groups["tld"].Value;
            if (!WebTlds.Contains(tld)) return false;

            bool hasPathOrPort = m.Groups["port"].Success || m.Groups["rest"].Success || input.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
            string candidateUrl = "https://" + input;
            if (Uri.TryCreate(candidateUrl, UriKind.Absolute, out Uri uri))
            {
                match = new DirectTargetMatch
                {
                    IsUrl = true,
                    Target = uri.AbsoluteUri,
                    DisplayTitle = input,
                    Subtitle = "在默认浏览器中打开",
                    // Bare "foo.ai" / "foo.io" / "command.com" yields to exact local files if present; paths like "github.com/SinEAI" go top
                    PreferTop = hasPathOrPort
                };
                return true;
            }
            return false;
        }
    }
}
