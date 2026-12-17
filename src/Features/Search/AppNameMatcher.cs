using System;
using System.Threading;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;

namespace STools.Features.Search
{
    internal readonly struct PinyinUnit
    {
        public const byte KindAscii = 0;
        public const byte KindSeparator = 1;
        public const byte KindHanzi = 2;

        public readonly byte Kind;
        public readonly ushort Syl0;
        public readonly ushort Syl1;
        public readonly ushort Syl2;

        private PinyinUnit(byte kind, ushort s0, ushort s1 = 0, ushort s2 = 0)
        {
            Kind = kind;
            Syl0 = s0;
            Syl1 = s1;
            Syl2 = s2;
        }

        public static PinyinUnit Ascii(char lowerChar) => new PinyinUnit(KindAscii, lowerChar);
        public static PinyinUnit Separator => new PinyinUnit(KindSeparator, '|');
        public static PinyinUnit Hanzi(ushort s0, ushort s1 = 0, ushort s2 = 0) => new PinyinUnit(KindHanzi, s0, s1, s2);
    }

    public readonly struct PinyinEntry
    {
        private readonly string _initials;
        private readonly string _full;
        internal readonly PinyinUnit[] Units;

        public string Initials => _initials ?? String.Empty;
        public string Full => _full ?? String.Empty;
        internal bool HasUnits => Units != null && Units.Length > 0;

        public PinyinEntry(string initials, string full)
        {
            _initials = initials ?? String.Empty;
            _full = full ?? String.Empty;
            Units = null;
        }

        internal PinyinEntry(string initials, string full, PinyinUnit[] units)
        {
            _initials = initials ?? String.Empty;
            _full = full ?? String.Empty;
            Units = units;
        }
    }

    /// <summary>
    /// 紧凑全拼 + 首字母 + 混拼匹配器（覆盖全部 44,435 个中日韩统一表意文字、高频多音字、音节边界防跨字误报与常见应用习惯别名）。
    /// </summary>
    public static class AppNameMatcher
    {
        private readonly struct AltSylPair
        {
            public readonly ushort S1;
            public readonly ushort S2;
            public AltSylPair(ushort s1, ushort s2) { S1 = s1; S2 = s2; }
        }

        private sealed class SyllableTable
        {
            public string[] Syllables;
            public int MaxWidth;
            public ushort[] Bmp; // 0x4E00..0x9FFF (20992 entries)
            public uint[] ExtraCodepoints;
            public ushort[] ExtraSyllables;
            public Dictionary<int, AltSylPair> AltByCodepoint;

            public ushort LookupIndex(int codepoint)
            {
                if (codepoint >= 0x4E00 && codepoint <= 0x9FFF)
                    return Bmp[codepoint - 0x4E00];
                if (ExtraCodepoints.Length > 0)
                {
                    int pos = Array.BinarySearch(ExtraCodepoints, (uint)codepoint);
                    if (pos >= 0) return ExtraSyllables[pos];
                }
                return 0;
            }

            public void LookupAll(int codepoint, out ushort s0, out ushort s1, out ushort s2)
            {
                s0 = LookupIndex(codepoint);
                s1 = s2 = 0;
                if (s0 != 0 && AltByCodepoint.TryGetValue(codepoint, out AltSylPair alt))
                {
                    s1 = alt.S1;
                    s2 = alt.S2;
                }
            }
        }

        private readonly struct PolyphonicPhrase
        {
            public readonly string Text;
            public readonly string[] Syllables;

            public PolyphonicPhrase(string text, params string[] syllables)
            {
                Text = text;
                Syllables = syllables;
            }
        }

        private readonly struct HabitualAliasRule
        {
            public readonly string[] Names;
            public readonly string[] Queries;
            public HabitualAliasRule(string[] names, string[] queries)
            {
                Names = names;
                Queries = queries;
            }
        }

        private static readonly Lazy<SyllableTable> Table = new Lazy<SyllableTable>(LoadTable);
        // Keep repeated command-title and keyword lookups cheap without retaining past
        // application catalogs or thousands of one-off filenames.
        private sealed record CachedPinyin(string Name, PinyinEntry Entry);
        private static readonly CachedPinyin[] Cache = new CachedPinyin[256];

        // Unambiguous multi-character phrase readings (pins exact reading when phrase context is fixed).
        private static readonly PolyphonicPhrase[] Phrases =
        {
            new PolyphonicPhrase("音乐", "yin", "yue"),
            new PolyphonicPhrase("银行", "yin", "hang"),
            new PolyphonicPhrase("重庆", "chong", "qing"),
            new PolyphonicPhrase("重启", "chong", "qi"),
            new PolyphonicPhrase("重装", "chong", "zhuang"),
            new PolyphonicPhrase("重复", "chong", "fu"),
            new PolyphonicPhrase("重置", "chong", "zhi"),
            new PolyphonicPhrase("重命名", "chong", "ming", "ming"),
            new PolyphonicPhrase("长城", "chang", "cheng"),
            new PolyphonicPhrase("长安", "chang", "an"),
            new PolyphonicPhrase("长江", "chang", "jiang"),
            new PolyphonicPhrase("长春", "chang", "chun"),
            new PolyphonicPhrase("收藏", "shou", "cang"),
            new PolyphonicPhrase("藏文", "zang", "wen"),
            new PolyphonicPhrase("快乐", "kuai", "le"),
            new PolyphonicPhrase("乐视", "le", "shi"),
            new PolyphonicPhrase("调音", "tiao", "yin"),
            new PolyphonicPhrase("调整", "tiao", "zheng"),
            new PolyphonicPhrase("调节", "tiao", "jie"),
            new PolyphonicPhrase("调试", "tiao", "shi"),
            new PolyphonicPhrase("调用", "diao", "yong"),
            new PolyphonicPhrase("命令行", "ming", "ling", "hang"),
            new PolyphonicPhrase("一行", "yi", "hang")
        };

        private static readonly Dictionary<char, PolyphonicPhrase[]> PhrasesByFirst =
            Phrases.GroupBy(p => p.Text[0]).ToDictionary(g => g.Key, g => g.ToArray());

        // Compact (< 1.5 KB) secondary readings for high-frequency polyphonic Hanzi + v/u keyboard habits.
        private static readonly (char Ch, string Alt1, string Alt2)[] PolyphonicChars =
        {
            ('长', "chang", "zhang"),
            ('行', "hang", "xing"),
            ('会', "kuai", "hui"),
            ('调', "tiao", "diao"),
            ('重', "chong", "zhong"),
            ('传', "zhuan", "chuan"),
            ('弹', "tan", "dan"),
            ('藏', "zang", "cang"),
            ('乐', "yue", "le"),
            ('校', "jiao", "xiao"),
            ('解', "xie", "jie"),
            ('省', "xing", "sheng"),
            ('单', "shan", "chan"),
            ('查', "zha", "cha"),
            ('模', "mu", "mo"),
            ('卡', "qia", "ka"),
            ('便', "pian", "bian"),
            ('还', "huan", "hai"),
            ('降', "xiang", "jiang"),
            ('角', "jue", "jiao"),
            ('参', "shen", "cen"),
            ('差', "chai", "ci"),
            ('强', "jiang", "qiang"),
            ('壳', "qiao", "ke"),
            ('奇', "ji", "qi"),
            ('度', "duo", "du"),
            ('数', "shuo", "shu"),
            ('给', "ji", "gei"),
            ('属', "zhu", "shu"),
            ('系', "ji", "xi"),
            ('厦', "xia", "sha"),
            ('宿', "xiu", "su"),
            ('朝', "zhao", "chao"),
            ('都', "du", "dou"),
            ('提', "di", "ti"),
            ('折', "she", "zhe"),
            ('盛', "cheng", "sheng"),
            ('薄', "bo", "bao"),
            ('露', "lou", "lu"),
            ('熟', "shou", "shu"),
            ('着', "zhao", "zhuo"),
            ('率', "lv", "lu"),
            ('绿', "lv", "lu"),
            ('旅', "lv", "lu"),
            ('履', "lv", "lu"),
            ('滤', "lv", "lu"),
            ('律', "lv", "lu"),
            ('略', "lve", "lue"),
            ('掠', "lve", "lue"),
            ('女', "nv", "nu"),
            ('虐', "nve", "nue")
        };

        // Curated, zero-ambiguity domestic & built-in Windows app aliases.
        private static readonly HabitualAliasRule[] HabitualAppAliases =
        {
            new HabitualAliasRule(new[] { "微信", "WeChat", "Weixin" }, new[] { "微信", "wechat", "weixin" }),
            new HabitualAliasRule(new[] { "企业微信", "WeCom", "WXWork" }, new[] { "企业微信", "wecom", "wxwork" }),
            new HabitualAliasRule(new[] { "钉钉", "DingTalk" }, new[] { "钉钉", "dingtalk" }),
            new HabitualAliasRule(new[] { "飞书", "Feishu", "Lark" }, new[] { "飞书", "feishu", "lark" }),
            new HabitualAliasRule(new[] { "腾讯会议", "VooV Meeting", "WeMeet" }, new[] { "腾讯会议", "wemeet", "voov" }),
            new HabitualAliasRule(new[] { "网易云音乐", "CloudMusic" }, new[] { "网易云音乐", "cloudmusic" }),
            new HabitualAliasRule(new[] { "QQ音乐", "QQMusic" }, new[] { "qq音乐", "qqmusic" }),
            new HabitualAliasRule(new[] { "百度网盘", "BaiduNetdisk" }, new[] { "百度网盘", "baidunetdisk", "netdisk" }),
            new HabitualAliasRule(new[] { "Telegram", "Telegram Desktop", "电报" }, new[] { "telegram", "电报" }),
            new HabitualAliasRule(new[] { "Visual Studio Code", "VS Code" }, new[] { "vscode" }),
            new HabitualAliasRule(new[] { "Windows Terminal", "终端" }, new[] { "wt", "terminal" }),
            new HabitualAliasRule(new[] { "命令提示符", "Command Prompt" }, new[] { "cmd" }),
            new HabitualAliasRule(new[] { "远程桌面连接", "Remote Desktop Connection" }, new[] { "mstsc" }),
            new HabitualAliasRule(new[] { "注册表编辑器", "Registry Editor" }, new[] { "regedit" }),
            new HabitualAliasRule(new[] { "任务管理器", "Task Manager" }, new[] { "taskmgr" }),
            new HabitualAliasRule(new[] { "计算器", "Calculator" }, new[] { "calc" }),
            new HabitualAliasRule(new[] { "记事本", "Notepad" }, new[] { "notepad" }),
            new HabitualAliasRule(new[] { "画图", "Paint" }, new[] { "mspaint" }),
            new HabitualAliasRule(new[] { "控制面板", "Control Panel" }, new[] { "control" })
        };

        public static PinyinEntry Analyze(string name)
        {
            if (String.IsNullOrEmpty(name) || Ascii.IsValid(name)) return default;
            if (name.Length > 256) return Build(name);
            ref var slot = ref Cache[(uint)name.GetHashCode(StringComparison.Ordinal) % (uint)Cache.Length];
            var cached = Volatile.Read(ref slot);
            if (cached?.Name == name) return cached.Entry;
            var entry = Build(name);
            Volatile.Write(ref slot, new CachedPinyin(name, entry));
            return entry;
        }

        /// <summary>无缓存流式计算（供全盘扫描中文文件/目录名按需匹配，零字典驻留开销）。</summary>
        public static PinyinEntry AnalyzeUncached(string name) =>
            String.IsNullOrEmpty(name) ? default(PinyinEntry) : Build(name);

        // Application entries only match syllable units; they never display full/initial strings.
        internal static PinyinUnit[] AnalyzeAppUnits(string name)
        {
            if (String.IsNullOrEmpty(name) || Ascii.IsValid(name)) return null;
            Span<PinyinUnit> units = name.Length <= 256 ? stackalloc PinyinUnit[name.Length] : new PinyinUnit[name.Length];
            return TranscribeUnitsOnly(Table.Value, name, -1, units, out int count, out _) ? units[..count].ToArray() : null;
        }

        internal static bool MatchesAppToken(PinyinUnit[] units, string token) =>
            units != null && MatchesAnyUnitBoundary(Table.Value, units, token);

        internal static bool TryRankAppUnits(PinyinUnit[] units, string query, string[] terms, out int rank)
        {
            rank = 6;
            return units != null && TryRankUnits(Table.Value, units, -1, query, terms, out rank);
        }

        public static bool ContainsChinese(ReadOnlySpan<char> text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if ((ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\u3400' && ch <= '\u4DBF'))
                    return true;
                if (Char.IsHighSurrogate(ch) && i + 1 < text.Length && Char.IsLowSurrogate(text[i + 1]))
                {
                    int cp = Char.ConvertToUtf32(ch, text[++i]);
                    if (cp >= 0x20000 && cp <= 0x3134F) return true;
                }
            }
            return false;
        }

        public static bool IsPinyinCandidateQuery(string normalizedQuery, string[] terms)
        {
            if (String.IsNullOrEmpty(normalizedQuery) || normalizedQuery.Length < 2 || terms == null || terms.Length == 0)
                return false;
            int letters = 0;
            for (int t = 0; t < terms.Length; t++)
            {
                string term = terms[t];
                for (int i = 0; i < term.Length; i++)
                {
                    char c = term[i];
                    if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')) letters++;
                    else if (c < '0' || c > '9') return false;
                }
            }
            return letters >= 2;
        }

        public static bool TryRankFilePinyin(string name, bool isDirectory, string query, string[] terms, out int rank) =>
            TryRankFilePinyin(name.AsSpan(), isDirectory, query, terms, out rank);

        internal static bool TryRankFilePinyin(ReadOnlySpan<char> name, bool isDirectory, string query, string[] terms, out int rank)
        {
            rank = 6;
            if (!ContainsChinese(name) || String.IsNullOrEmpty(query)) return false;
            var table = Table.Value;
            int stem = isDirectory ? -1 : name.LastIndexOf('.');
            Span<PinyinUnit> units = name.Length <= 128 ? stackalloc PinyinUnit[name.Length] : new PinyinUnit[name.Length];
            if (!TranscribeUnitsOnly(table, name, stem, units, out int unitCount, out int stemUnitCount))
                return false;
            return TryRankUnits(table, units[..unitCount], stemUnitCount, query, terms, out rank);
        }

        internal static bool IsLocalizedAlias(string name, string query)
        {
            if (String.IsNullOrWhiteSpace(name) || String.IsNullOrWhiteSpace(query)) return false;
            string q = query.Trim();
            for (int i = 0; i < HabitualAppAliases.Length; i++)
            {
                ref readonly HabitualAliasRule rule = ref HabitualAppAliases[i];
                bool nameHit = false;
                for (int n = 0; n < rule.Names.Length; n++)
                {
                    if (name.Equals(rule.Names[n], StringComparison.OrdinalIgnoreCase))
                    {
                        nameHit = true;
                        break;
                    }
                }
                if (!nameHit) continue;
                for (int k = 0; k < rule.Queries.Length; k++)
                {
                    if (q.Equals(rule.Queries[k], StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            return false;
        }

        /// <summary>提取英文多单词/驼峰缩写（如 Visual Studio Code -> vsc）与去分隔符紧凑串（如 7-Zip -> 7zip）。</summary>
        internal static void ExtractAsciiAppTokens(string name, out string acronym, out string compact)
        {
            acronym = String.Empty;
            compact = String.Empty;
            if (String.IsNullOrWhiteSpace(name)) return;

            Span<char> acBuf = name.Length <= 128 ? stackalloc char[name.Length] : new char[name.Length];
            Span<char> cpBuf = name.Length <= 128 ? stackalloc char[name.Length] : new char[name.Length];
            int acLen = 0, cpLen = 0;
            bool hadSeparator = false;
            bool prevWasAsciiAlphaNum = false;
            bool prevWasLower = false;

            for (int i = 0; i < name.Length; i++)
            {
                char ch = name[i];
                if (ch < 128 && Char.IsAsciiLetterOrDigit(ch))
                {
                    char lower = Char.ToLowerInvariant(ch);
                    cpBuf[cpLen++] = lower;
                    bool isUpper = ch >= 'A' && ch <= 'Z';
                    if (!prevWasAsciiAlphaNum || (isUpper && prevWasLower))
                        acBuf[acLen++] = lower;
                    prevWasAsciiAlphaNum = true;
                    prevWasLower = ch >= 'a' && ch <= 'z';
                }
                else
                {
                    if (prevWasAsciiAlphaNum && (ch == ' ' || ch == '-' || ch == '_' || ch == '.'))
                        hadSeparator = true;
                    prevWasAsciiAlphaNum = false;
                    prevWasLower = false;
                }
            }

            if (acLen >= 2 && acLen < cpLen)
                acronym = new string(acBuf[..acLen]);
            if (hadSeparator && cpLen >= 2)
                compact = new string(cpBuf[..cpLen]);
        }

        internal static bool TryRankAppExtra(
            string name,
            string targetStem,
            string asciiAcronym,
            string asciiCompact,
            string normalizedInput,
            string[] tokens,
            out int rank)
        {
            rank = 6;
            if (String.IsNullOrEmpty(normalizedInput)) return false;

            // 1. Exact habitual localized / command alias (e.g. WeChat<->微信, cmd<->命令提示符, vscode<->Visual Studio Code)
            if (IsLocalizedAlias(name, normalizedInput))
            {
                rank = 0;
                return true;
            }

            // 2. Product-family habitual shorthand (ppt -> PowerPoint, ps -> Photoshop, pr -> Premiere Pro)
            if (!ApplicationPolicy.IsAuxiliary(name) && TryMatchProductFamilyShorthand(name, normalizedInput))
            {
                rank = 1;
                return true;
            }

            // 3. Resolved .lnk / executable TargetStem (e.g. cmd.exe -> cmd, DingTalk.exe -> dingtalk, wemeetapp.exe -> wemeet)
            if (!String.IsNullOrEmpty(targetStem) && normalizedInput.Length >= 2)
            {
                if (targetStem.Equals(normalizedInput, StringComparison.OrdinalIgnoreCase))
                {
                    rank = 1;
                    return true;
                }
                if (normalizedInput.Length >= 3 && targetStem.StartsWith(normalizedInput, StringComparison.OrdinalIgnoreCase))
                {
                    rank = 2;
                    return true;
                }
            }

            // 4. Spaceless ASCII compact form (e.g. "7zip" -> "7-Zip File Manager", "vscode" -> "VS Code")
            if (!String.IsNullOrEmpty(asciiCompact) && normalizedInput.Length >= 2)
            {
                if (asciiCompact.Equals(normalizedInput, StringComparison.OrdinalIgnoreCase) ||
                    (normalizedInput.Length >= 3 && asciiCompact.StartsWith(normalizedInput, StringComparison.OrdinalIgnoreCase)))
                {
                    rank = 1;
                    return true;
                }
            }

            // 5. Multi-word / CamelCase English acronym (e.g. "vsc" -> "Visual Studio Code", same tier as pinyin initials)
            if (!String.IsNullOrEmpty(asciiAcronym) && normalizedInput.Length >= 2)
            {
                if (asciiAcronym.Equals(normalizedInput, StringComparison.OrdinalIgnoreCase))
                {
                    rank = 3;
                    return true;
                }
                if (asciiAcronym.Length >= 3 && asciiAcronym.StartsWith(normalizedInput, StringComparison.OrdinalIgnoreCase))
                {
                    rank = 4;
                    return true;
                }
            }

            // 6. Multi-token match including TargetStem or Compact
            if (tokens != null && tokens.Length > 1 && (!String.IsNullOrEmpty(targetStem) || !String.IsNullOrEmpty(asciiCompact)))
            {
                bool allHit = true;
                for (int i = 0; i < tokens.Length; i++)
                {
                    string t = tokens[i];
                    if (name.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!String.IsNullOrEmpty(targetStem) && targetStem.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (!String.IsNullOrEmpty(asciiCompact) && asciiCompact.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    allHit = false;
                    break;
                }
                if (allHit)
                {
                    rank = 2;
                    return true;
                }
            }

            return false;
        }

        private static bool TryMatchProductFamilyShorthand(string appName, string query)
        {
            if (String.IsNullOrEmpty(appName)) return false;
            if (query.Equals("ppt", StringComparison.OrdinalIgnoreCase) || query.Equals("powerpoint", StringComparison.OrdinalIgnoreCase))
                return appName.IndexOf("PowerPoint", StringComparison.OrdinalIgnoreCase) >= 0;
            if (query.Equals("ps", StringComparison.OrdinalIgnoreCase) || query.Equals("photoshop", StringComparison.OrdinalIgnoreCase))
                return appName.IndexOf("Photoshop", StringComparison.OrdinalIgnoreCase) >= 0;
            if (query.Equals("pr", StringComparison.OrdinalIgnoreCase) || query.Equals("premiere", StringComparison.OrdinalIgnoreCase))
                return appName.IndexOf("Premiere Pro", StringComparison.OrdinalIgnoreCase) >= 0;
            return false;
        }

        public static string Alias(string name) => Analyze(name).Initials;

        public static string FullPinyin(string name) => Analyze(name).Full;

        internal static bool MatchesToken(in PinyinEntry pinyin, string token)
        {
            if (String.IsNullOrEmpty(token)) return true;
            if (pinyin.HasUnits)
                return MatchesAnyUnitBoundary(Table.Value, pinyin.Units, token);
            if (pinyin.Initials.Length == 0) return false;
            return pinyin.Initials.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0 ||
                   pinyin.Full.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static bool MatchesTokens(PinyinEntry pinyin, string[] lowerTokens)
        {
            if ((pinyin.Initials.Length == 0 && !pinyin.HasUnits) || lowerTokens == null || lowerTokens.Length == 0)
                return false;
            for (int i = 0; i < lowerTokens.Length; i++)
            {
                if (!MatchesToken(in pinyin, lowerTokens[i]))
                    return false;
            }
            return true;
        }

        internal static bool TryRankPinyin(in PinyinEntry pinyin, string query, string[] terms, out int rank)
        {
            rank = 6;
            if (String.IsNullOrEmpty(query)) return false;
            if (pinyin.HasUnits)
                return TryRankUnits(Table.Value, pinyin.Units, -1, query, terms, out rank);
            if (pinyin.Initials.Length == 0) return false;
            if (pinyin.Initials.Equals(query, StringComparison.OrdinalIgnoreCase) ||
                pinyin.Full.Equals(query, StringComparison.OrdinalIgnoreCase))
            {
                rank = 3;
                return true;
            }
            if (pinyin.Initials.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
                pinyin.Full.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                rank = 4;
                return true;
            }
            if (terms != null && terms.Length > 0 && MatchesTokens(pinyin, terms))
            {
                rank = 5;
                return true;
            }
            return false;
        }

        private static bool TryRankUnits(
            SyllableTable table,
            ReadOnlySpan<PinyinUnit> units,
            int stemUnitCount,
            string query,
            string[] terms,
            out int rank)
        {
            rank = 6;
            if (units.Length == 0 || String.IsNullOrEmpty(query)) return false;

            // Single-string match from unit 0 (covers pure initials, pure full pinyin, and mixed initial+full like "zfbao")
            if (query.IndexOf(' ') < 0 && query.Length <= 62)
            {
                int m0 = MatchUnitsFrom(table, units, stemUnitCount, 0, query);
                if (m0 == 3 || m0 == 4)
                {
                    rank = m0;
                    return true;
                }
            }

            if (terms == null || terms.Length == 0) return false;
            for (int i = 0; i < terms.Length; i++)
            {
                if (!MatchesAnyUnitBoundary(table, units, terms[i]))
                    return false;
            }
            rank = 5;
            return true;
        }

        private static bool MatchesAnyUnitBoundary(SyllableTable table, ReadOnlySpan<PinyinUnit> units, string rawToken)
        {
            if (String.IsNullOrEmpty(rawToken) || units.Length == 0) return false;
            if (rawToken.Length > 62) return false;

            for (int start = 0; start < units.Length; start++)
            {
                if (units[start].Kind == PinyinUnit.KindSeparator) continue;
                if (MatchUnitsFrom(table, units, -1, start, rawToken) <= 5)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Zero-allocation 64-bit register DP from unit index <paramref name="uStart"/>:
        /// returns 3 (exact/stem boundary), 4 (prefix from 0), 5 (substring boundary), or 6 (no match).
        /// Prevents vowel-initial syllables (an/ang/ao/en/er) from merging onto a prior single-letter consonant initial ("gan" != "g|an").
        /// </summary>
        private static int MatchUnitsFrom(
            SyllableTable table,
            ReadOnlySpan<PinyinUnit> units,
            int stemUnitCount,
            int uStart,
            string rawQuery)
        {
            int qLen = rawQuery.Length;
            if (qLen == 0 || qLen > 62 || uStart >= units.Length) return 6;

            Span<char> q = stackalloc char[qLen];
            for (int i = 0; i < qLen; i++)
            {
                char c = rawQuery[i];
                q[i] = (c >= 'A' && c <= 'Z') ? (char)(c + 32) : c;
            }

            // Fast first-char guard before entering bitmask loop
            if (!CanUnitStartWith(table, in units[uStart], q[0]))
                return 6;

            ulong targetBit = 1UL << qLen;
            ulong keepMask = targetBit - 1UL;
            ulong fullMask = 1UL; // bit k: matched q[0..k] ending with a full syllable or ASCII char (or start)
            ulong initMask = 0UL; // bit k: matched q[0..k] ending with a 1-letter Hanzi initial
            int bestRank = 6;
            string[] sylTable = table.Syllables;

            for (int u = uStart; u < units.Length; u++)
            {
                ref readonly PinyinUnit unit = ref units[u];
                if (unit.Kind == PinyinUnit.KindSeparator) break;

                ulong anyMask = fullMask | initMask;
                if (anyMask == 0) break;

                ulong nextFull = 0UL;
                ulong nextInit = 0UL;
                bool hitPartialEnd = false;

                if (unit.Kind == PinyinUnit.KindAscii)
                {
                    char ch = (char)unit.Syl0;
                    ulong m = anyMask;
                    while (m != 0)
                    {
                        int k = BitOperations.TrailingZeroCount(m);
                        m &= m - 1;
                        if (k < qLen && q[k] == ch)
                            nextFull |= 1UL << (k + 1);
                    }
                }
                else
                {
                    StepHanziSyllable(sylTable, unit.Syl0, q, qLen, fullMask, anyMask, ref nextFull, ref nextInit, ref hitPartialEnd);
                    if (unit.Syl1 != 0)
                        StepHanziSyllable(sylTable, unit.Syl1, q, qLen, fullMask, anyMask, ref nextFull, ref nextInit, ref hitPartialEnd);
                    if (unit.Syl2 != 0)
                        StepHanziSyllable(sylTable, unit.Syl2, q, qLen, fullMask, anyMask, ref nextFull, ref nextInit, ref hitPartialEnd);
                }

                if (((nextFull | nextInit) & targetBit) != 0)
                {
                    if (uStart == 0)
                    {
                        if (u + 1 == units.Length || (stemUnitCount > 0 && u + 1 == stemUnitCount))
                            return 3;
                        if (bestRank > 4) bestRank = 4;
                    }
                    else
                    {
                        return 5;
                    }
                }
                else if (hitPartialEnd)
                {
                    if (uStart == 0)
                    {
                        if (bestRank > 4) bestRank = 4;
                    }
                    else
                    {
                        return 5;
                    }
                }

                fullMask = nextFull & keepMask;
                initMask = nextInit & keepMask;
            }

            return bestRank;
        }

        private static bool CanUnitStartWith(SyllableTable table, in PinyinUnit unit, char firstLower)
        {
            if (unit.Kind == PinyinUnit.KindAscii)
                return (char)unit.Syl0 == firstLower;
            if (unit.Kind == PinyinUnit.KindHanzi)
            {
                string[] s = table.Syllables;
                if (unit.Syl0 != 0 && s[unit.Syl0][0] == firstLower) return true;
                if (unit.Syl1 != 0 && s[unit.Syl1][0] == firstLower) return true;
                if (unit.Syl2 != 0 && s[unit.Syl2][0] == firstLower) return true;
            }
            return false;
        }

        private static void StepHanziSyllable(
            string[] sylTable,
            ushort sylIdx,
            ReadOnlySpan<char> q,
            int qLen,
            ulong fullMask,
            ulong anyMask,
            ref ulong nextFull,
            ref ulong nextInit,
            ref bool hitPartialEnd)
        {
            string syl = sylTable[sylIdx];
            if (syl.Length == 0) return;
            char first = syl[0];
            bool vowelInitial = first == 'a' || first == 'e' || first == 'o';

            // 1. Single-letter initial match (allowed after any prior state)
            ulong m = anyMask;
            while (m != 0)
            {
                int k = BitOperations.TrailingZeroCount(m);
                m &= m - 1;
                if (k < qLen && q[k] == first)
                {
                    if (syl.Length == 1 && ((fullMask >> k) & 1UL) != 0)
                        nextFull |= 1UL << (k + 1);
                    else
                        nextInit |= 1UL << (k + 1);
                }
            }

            if (syl.Length <= 1) return;

            // 2. Multi-letter syllable or trailing partial syllable:
            // Vowel-initial syllables (an, ang, ao, en, er, ou...) require fullMask so "g" + "an" never false-matches "gan".
            ulong allowed = vowelInitial ? fullMask : anyMask;
            ReadOnlySpan<char> sylSpan = syl.AsSpan();
            while (allowed != 0)
            {
                int k = BitOperations.TrailingZeroCount(allowed);
                allowed &= allowed - 1;
                if (k >= qLen || q[k] != first) continue;
                int rem = qLen - k;
                if (rem >= sylSpan.Length)
                {
                    if (q.Slice(k, sylSpan.Length).SequenceEqual(sylSpan))
                        nextFull |= 1UL << (k + sylSpan.Length);
                }
                else if (rem > 1)
                {
                    if (sylSpan.Slice(0, rem).SequenceEqual(q.Slice(k, rem)))
                        hitPartialEnd = true;
                }
            }
        }

        private static PinyinEntry Build(string name)
        {
            var table = Table.Value;
            int width = checked(name.Length * table.MaxWidth);
            Span<char> initials = name.Length <= 256 ? stackalloc char[name.Length] : new char[name.Length];
            Span<char> full = width <= 2048 ? stackalloc char[width] : new char[width];
            Span<PinyinUnit> units = name.Length <= 256 ? stackalloc PinyinUnit[name.Length] : new PinyinUnit[name.Length];
            return Transcribe(table, name, -1, initials, full, units, out int ni, out int nf, out int nu, out _)
                ? new PinyinEntry(new string(initials[..ni]), new string(full[..nf]), units[..nu].ToArray())
                : default(PinyinEntry);
        }

        private static bool TranscribeUnitsOnly(
            SyllableTable table,
            ReadOnlySpan<char> name,
            int stem,
            Span<PinyinUnit> units,
            out int nu,
            out int stemUnits)
        {
            nu = stemUnits = 0;
            bool chinese = false;
            for (int i = 0; i < name.Length; i++)
            {
                if (i == stem) stemUnits = nu;
                char ch = name[i];
                if (ch < 128)
                {
                    if (ch == '|') units[nu++] = PinyinUnit.Separator;
                    else if (Char.IsAsciiLetterOrDigit(ch)) units[nu++] = PinyinUnit.Ascii(Char.ToLowerInvariant(ch));
                    continue;
                }
                if (PhrasesByFirst.TryGetValue(ch, out var choices))
                {
                    bool matched = false;
                    foreach (var phrase in choices)
                    {
                        if (!name[i..].StartsWith(phrase.Text, StringComparison.Ordinal)) continue;
                        for (int p = 0; p < phrase.Syllables.Length; p++)
                        {
                            ushort pIdx = FindSyllableIndex(table.Syllables, phrase.Syllables[p]);
                            if (pIdx != 0) units[nu++] = PinyinUnit.Hanzi(pIdx);
                        }
                        i += phrase.Text.Length - 1;
                        chinese = matched = true;
                        break;
                    }
                    if (matched) continue;
                }
                int cp = Char.IsHighSurrogate(ch) && i + 1 < name.Length && Char.IsLowSurrogate(name[i + 1])
                    ? Char.ConvertToUtf32(ch, name[++i]) : ch;
                table.LookupAll(cp, out ushort s0, out ushort s1, out ushort s2);
                if (s0 == 0) continue;
                units[nu++] = PinyinUnit.Hanzi(s0, s1, s2);
                chinese = true;
            }
            return chinese;
        }

        private static bool Transcribe(
            SyllableTable table,
            ReadOnlySpan<char> name,
            int stem,
            Span<char> initials,
            Span<char> full,
            Span<PinyinUnit> units,
            out int ni,
            out int nf,
            out int nu,
            out int stemUnits)
        {
            ni = nf = nu = stemUnits = 0;
            bool chinese = false;
            for (int i = 0; i < name.Length; i++)
            {
                if (i == stem) stemUnits = nu;
                char ch = name[i];
                if (ch < 128)
                {
                    if (ch == '|')
                    {
                        initials[ni++] = full[nf++] = '|';
                        units[nu++] = PinyinUnit.Separator;
                    }
                    else if (Char.IsAsciiLetterOrDigit(ch))
                    {
                        char lower = Char.ToLowerInvariant(ch);
                        initials[ni++] = full[nf++] = lower;
                        units[nu++] = PinyinUnit.Ascii(lower);
                    }
                    continue;
                }
                if (PhrasesByFirst.TryGetValue(ch, out var choices))
                {
                    bool matched = false;
                    foreach (var phrase in choices)
                    {
                        if (!name[i..].StartsWith(phrase.Text, StringComparison.Ordinal)) continue;
                        for (int p = 0; p < phrase.Syllables.Length; p++)
                        {
                            string ps = phrase.Syllables[p];
                            initials[ni++] = ps[0];
                            ps.AsSpan().CopyTo(full[nf..]);
                            nf += ps.Length;
                            ushort pIdx = FindSyllableIndex(table.Syllables, ps);
                            if (pIdx != 0) units[nu++] = PinyinUnit.Hanzi(pIdx);
                        }
                        i += phrase.Text.Length - 1;
                        chinese = matched = true;
                        break;
                    }
                    if (matched) continue;
                }
                int cp = Char.IsHighSurrogate(ch) && i + 1 < name.Length && Char.IsLowSurrogate(name[i + 1])
                    ? Char.ConvertToUtf32(ch, name[++i]) : ch;
                table.LookupAll(cp, out ushort s0, out ushort s1, out ushort s2);
                if (s0 == 0) continue;
                string syllable = table.Syllables[s0];
                initials[ni++] = syllable[0];
                syllable.AsSpan().CopyTo(full[nf..]);
                nf += syllable.Length;
                units[nu++] = PinyinUnit.Hanzi(s0, s1, s2);
                chinese = true;
            }
            return chinese;
        }

        private static ushort FindSyllableIndex(string[] syllables, string target)
        {
            for (int i = 1; i < syllables.Length; i++)
            {
                if (String.Equals(syllables[i], target, StringComparison.Ordinal))
                    return (ushort)i;
            }
            return 0;
        }

        private static SyllableTable LoadTable()
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("WinSearch.pinyin-syllables.bin"))
            {
                if (stream == null)
                    throw new InvalidOperationException("缺少内嵌拼音资源 WinSearch.pinyin-syllables.bin。");
                using (var reader = new BinaryReader(stream, Encoding.ASCII, false))
                {
                    byte[] magic = reader.ReadBytes(4);
                    if (magic.Length != 4 || magic[0] != 'S' || magic[1] != 'P' || magic[2] != 'Y' || magic[3] != 'N')
                        throw new InvalidDataException("拼音资源头无效。");
                    ushort version = reader.ReadUInt16();
                    ushort sylCount = reader.ReadUInt16();
                    if (version != 1 || sylCount == 0 || sylCount > 2048)
                        throw new InvalidDataException("拼音资源版本不支持。");

                    var syllableList = new List<string>(sylCount + 16);
                    var indexByName = new Dictionary<string, ushort>(sylCount + 16, StringComparer.Ordinal);
                    for (int i = 0; i < sylCount; i++)
                    {
                        int len = reader.ReadByte();
                        string s = len == 0 ? String.Empty : Encoding.ASCII.GetString(reader.ReadBytes(len));
                        syllableList.Add(s);
                        if (i > 0 && s.Length > 0 && !indexByName.ContainsKey(s))
                            indexByName[s] = (ushort)i;
                    }

                    ushort InternSyllable(string s)
                    {
                        if (String.IsNullOrEmpty(s)) return 0;
                        if (indexByName.TryGetValue(s, out ushort existing)) return existing;
                        ushort added = (ushort)syllableList.Count;
                        syllableList.Add(s);
                        indexByName[s] = added;
                        return added;
                    }

                    // Ensure all phrase & polyphonic / v-u syllables exist in the compact table
                    for (int i = 0; i < Phrases.Length; i++)
                        for (int j = 0; j < Phrases[i].Syllables.Length; j++)
                            InternSyllable(Phrases[i].Syllables[j]);

                    const int bmpCount = 0xA000 - 0x4E00;
                    var bmp = new ushort[bmpCount];
                    byte[] bmpBytes = reader.ReadBytes(bmpCount * 2);
                    Buffer.BlockCopy(bmpBytes, 0, bmp, 0, bmpBytes.Length);

                    int extraCount = (int)reader.ReadUInt32();
                    var extraCp = new uint[extraCount];
                    var extraSyl = new ushort[extraCount];
                    for (int i = 0; i < extraCount; i++)
                    {
                        extraCp[i] = reader.ReadUInt32();
                        extraSyl[i] = reader.ReadUInt16();
                    }

                    var altMap = new Dictionary<int, AltSylPair>(PolyphonicChars.Length);
                    for (int i = 0; i < PolyphonicChars.Length; i++)
                    {
                        var entry = PolyphonicChars[i];
                        int cp = entry.Ch;
                        ushort primary = cp >= 0x4E00 && cp <= 0x9FFF ? bmp[cp - 0x4E00] : (ushort)0;
                        ushort a1 = InternSyllable(entry.Alt1);
                        ushort a2 = InternSyllable(entry.Alt2);
                        ushort out1 = 0, out2 = 0;
                        if (a1 != 0 && a1 != primary) out1 = a1;
                        if (a2 != 0 && a2 != primary && a2 != out1)
                        {
                            if (out1 == 0) out1 = a2;
                            else out2 = a2;
                        }
                        if (out1 != 0)
                            altMap[cp] = new AltSylPair(out1, out2);
                    }

                    string[] syllables = syllableList.ToArray();
                    return new SyllableTable
                    {
                        Syllables = syllables,
                        MaxWidth = Math.Max(8, syllables.Max(s => s.Length)),
                        Bmp = bmp,
                        ExtraCodepoints = extraCp,
                        ExtraSyllables = extraSyl,
                        AltByCodepoint = altMap
                    };
                }
            }
        }
    }

    public sealed class UsageStats
    {
        public readonly long Count, LastOpen;
        public UsageStats(long count, long lastOpen) { Count = count; LastOpen = lastOpen; }
    }

    public static class SearchRanking
    {
        public static int Rank(SearchResult item, string query) =>
            Rank(item, query, item != null && (item.Kind == ResultKind.App || item.Kind == ResultKind.Setting));

        public static int Rank(SearchResult item, string query, bool allowPinyin)
        {
            if (item == null) return 6;
            string value = SearchPolicy.NormalizeQuery(query);
            if (value.Length == 0) return 2;
            string name = item.Name ?? String.Empty;
            if (String.Equals(name, value, StringComparison.OrdinalIgnoreCase) ||
                (item.Kind == ResultKind.App && AppNameMatcher.IsLocalizedAlias(name, value))) return 0;
            if (item.Kind == ResultKind.File && SearchPolicy.ExactStem(name, value)) return 0;
            if (name.StartsWith(value, StringComparison.OrdinalIgnoreCase)) return 1;

            string[] terms = value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            int bestRank = 6;
            if (terms.Length > 0 && Array.TrueForAll(terms, t => name.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0))
                bestRank = 2;

            if (item.Kind == ResultKind.App)
            {
                AppNameMatcher.ExtractAsciiAppTokens(name, out string acronym, out string compact);
                if (AppNameMatcher.TryRankAppExtra(name, item.TargetStem, acronym, compact, value, terms, out int appRank) && appRank < bestRank)
                {
                    bestRank = appRank;
                    if (bestRank <= 1) return bestRank;
                }
            }

            if (bestRank <= 2) return bestRank;

            if (allowPinyin)
            {
                if (item.Kind is ResultKind.File or ResultKind.Folder)
                {
                    if (AppNameMatcher.TryRankFilePinyin(name, item.Kind == ResultKind.Folder, value, terms, out int filePyRank) && filePyRank < bestRank)
                        bestRank = filePyRank;
                }
                else
                {
                    PinyinEntry py = AppNameMatcher.Analyze(name);
                    if (AppNameMatcher.TryRankPinyin(in py, value, terms, out int pyRank) && pyRank < bestRank)
                        bestRank = pyRank;
                }
            }
            return bestRank;
        }

        public static int Group(ResultKind kind) =>
            kind == ResultKind.App ? 0 : kind == ResultKind.Setting ? 1 : 2;
    }
}
