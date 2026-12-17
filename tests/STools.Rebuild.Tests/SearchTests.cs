using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using STools.Ai;
using STools.Features.Search;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class SearchTests : IDisposable
{
    private readonly string _root = TestEnvironment.SearchFixturePath("search");

    public SearchTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task UsageStorePersistsFrecencyRecentFilesAndPinyinLookupAcrossRestarts()
    {
        string searchDir = Path.Combine(_root, "Search");
        Directory.CreateDirectory(searchDir);
        string sampleFile = Path.Combine(_root, "季度复盘.xlsx");
        File.WriteAllText(sampleFile, "report");
        string fileId = SearchResult.CreateId(ResultKind.File, sampleFile);

        using (var firstEngine = new SearchEngine(searchDir))
        {
            await firstEngine.InitializeAsync();
            for (int i = 0; i < 9; i++)
                firstEngine.RecordUsage(new SearchResult { Id = fileId, Name = "季度复盘.xlsx", Path = sampleFile, Kind = ResultKind.File });
        }
        Assert.True(File.Exists(Path.Combine(searchDir, "usage.json")));

        using var engine = new SearchEngine(searchDir);
        await engine.InitializeAsync();
        Assert.Equal(9, engine.UsageSnapshot[fileId].Count);

        var recents = engine.Usage.QueryRecentFiles("files", 10, includeSystemItems: false, exclusions: [], hiddenResults: []);
        Assert.Single(recents);
        Assert.Equal("季度复盘.xlsx", recents[0].Name);

        var byPinyin = engine.Usage.SearchUsedItemsByPinyin("jdfp", "files", 10, includeSystemItems: false, exclusions: [], hiddenResults: []);
        Assert.Single(byPinyin);
        Assert.Equal(sampleFile, byPinyin[0].Path);

        var byFullPinyin = engine.Usage.SearchUsedItemsByPinyin("jidufupan", "files", 10, includeSystemItems: false, exclusions: [], hiddenResults: []);
        Assert.Single(byFullPinyin);
    }

    [Fact]
    public async Task FullPinyinAndInitialsMatchAppsSettingsAndCommands()
    {
        var wechat = AppNameMatcher.Analyze("微信");
        Assert.Equal("wx", wechat.Initials);
        Assert.Equal("weixin", wechat.Full);

        var bank = AppNameMatcher.Analyze("重庆银行");
        Assert.Equal("cqyh", bank.Initials);
        Assert.Equal("chongqingyinhang", bank.Full);

        var music = AppNameMatcher.Analyze("网易云音乐");
        Assert.Equal("wyyyy", music.Initials);
        Assert.Equal("wangyiyunyinyue", music.Full);

        Assert.Contains(SystemSettingsCatalog.Search("daili", 10), s => s.Path == "ms-settings:network-proxy");
        Assert.Contains(SystemSettingsCatalog.Search("dl", 10), s => s.Path == "ms-settings:network-proxy");
        Assert.Contains(SystemSettingsCatalog.Search("chukongban", 10), s => s.Path == "ms-settings:devices-touchpad");
        Assert.Contains(SystemSettingsCatalog.Search("yejianmoshi", 10), s => s.Path == "ms-settings:nightlight");
        Assert.Contains(SystemSettingsCatalog.Search("huanjingbianliang", 10), s => s.Path == "ms-settings:about");

        string stateDir = Path.Combine(_root, "PinyinEngine");
        using var engine = new SearchEngine(stateDir);
        await engine.InitializeAsync();
        await engine.ReplaceApplicationsAsync(
        [
            new SearchResult { Name = "微信", Path = "shell:AppsFolder\\WeChat", Kind = ResultKind.App },
            new SearchResult { Name = "屏幕翻译助手", Path = "shell:AppsFolder\\ScreenTrans", Kind = ResultKind.App }
        ]);

        var hitsFull = await engine.SearchAsync("weixin", "apps", 10, CancellationToken.None);
        Assert.Single(hitsFull);
        Assert.Equal("微信", hitsFull[0].Name);

        var hitsPrefix = await engine.SearchAsync("pingmufan", "apps", 10, CancellationToken.None);
        Assert.Single(hitsPrefix);
        Assert.Equal("屏幕翻译助手", hitsPrefix[0].Name);
    }

    [Fact]
    public void InlineCalculatorEvaluatesDecimalPercentagesHexAndRejectsFalsePositives()
    {
        Assert.True(InlineCalculator.TryEvaluate("0.1 + 0.2", out var decSum));
        Assert.Equal("0.3", decSum.DisplayValue);

        Assert.True(InlineCalculator.TryEvaluate("￥12,450.80 + 3,200", out var money));
        Assert.Equal("15650.8", money.DisplayValue);
        Assert.Contains("万", money.Subtitle);

        Assert.True(InlineCalculator.TryEvaluate("200 + 13%", out var taxAdd));
        Assert.Equal("226", taxAdd.DisplayValue);

        Assert.True(InlineCalculator.TryEvaluate("200 - 15%", out var discountSub));
        Assert.Equal("170", discountSub.DisplayValue);

        Assert.True(InlineCalculator.TryEvaluate("199 * 85%", out var discountMul));
        Assert.Equal("169.15", discountMul.DisplayValue);

        Assert.True(InlineCalculator.TryEvaluate("（100＋50）× 2", out var fullWidth));
        Assert.Equal("300", fullWidth.DisplayValue);

        Assert.True(InlineCalculator.TryEvaluate("0xFF", out var hexToDec));
        Assert.Equal("255", hexToDec.DisplayValue);

        Assert.True(InlineCalculator.TryEvaluate("255 to hex", out var decToHex));
        Assert.Equal("0xFF", decToHex.DisplayValue);

        Assert.True(InlineCalculator.TryEvaluate("1 << 10", out var shift));
        Assert.Equal("1024", shift.DisplayValue);

        // Double fallback used to format with G12 and round away low digits.
        Assert.True(InlineCalculator.TryEvaluate("2^40", out var pow40));
        Assert.Equal("1099511627776", pow40.DisplayValue);
        Assert.Equal(pow40.DisplayValue, pow40.CopyValue);
        Assert.True(InlineCalculator.TryEvaluate("2^63", out var pow63));
        Assert.Equal("9223372036854775808", pow63.DisplayValue);
        Assert.Equal(pow63.DisplayValue, pow63.CopyValue);

        // False-positive guards
        Assert.False(InlineCalculator.TryEvaluate("2026", out _));
        Assert.False(InlineCalculator.TryEvaluate("2026-11-27", out _));
        Assert.False(InlineCalculator.TryEvaluate("192.168.1.1", out _));
        Assert.False(InlineCalculator.TryEvaluate("C:\\Windows\\System32", out _));
        Assert.False(InlineCalculator.TryEvaluate("my-project-v2", out _));
        Assert.False(InlineCalculator.TryEvaluate("10 / 0", out _));
    }

    [Fact]
    public async Task InlineTranslationRoutingAndTranslatorRespectOfflineAndLocalPriority()
    {
        // Explicit prefixes & suffixes
        Assert.True(InlineTranslationRouting.TryMatch("fy 幂等性", hasStrongLocalMatch: true, totalLocalCount: 5, out var exp1));
        Assert.True(exp1.Explicit && exp1.InsertIndex == 0);
        Assert.Equal("幂等性", exp1.SourceText);
        Assert.Equal("en", TextTranslator.DetectTargetLanguage(exp1.SourceText));

        Assert.True(InlineTranslationRouting.TryMatch("幂等性 fy", hasStrongLocalMatch: true, totalLocalCount: 5, out var exp2));
        Assert.True(exp2.Explicit && exp2.InsertIndex == 0);
        Assert.Equal("幂等性", exp2.SourceText);

        // Everyday words like "英文" / "中文" must NOT hijack multi-word local file searches (e.g. "简历 英文", "合同 中文")
        Assert.False(InlineTranslationRouting.TryMatch("简历 英文", hasStrongLocalMatch: false, totalLocalCount: 2, out _));
        Assert.False(InlineTranslationRouting.TryMatch("合同 中文", hasStrongLocalMatch: false, totalLocalCount: 2, out _));

        Assert.True(InlineTranslationRouting.TryMatch("idempotency 翻译", hasStrongLocalMatch: false, totalLocalCount: 0, out var exp3));
        Assert.True(exp3.Explicit);
        Assert.Equal("idempotency", exp3.SourceText);
        Assert.Equal("zh-Hans", TextTranslator.DetectTargetLanguage(exp3.SourceText));

        // Zero-prefix English: single word with strong local match does NOT trigger; multi-word with strong local match inserts unobtrusively below
        Assert.False(InlineTranslationRouting.TryMatch("code", hasStrongLocalMatch: true, totalLocalCount: 3, out _));
        Assert.True(InlineTranslationRouting.TryMatch("visual studio", hasStrongLocalMatch: true, totalLocalCount: 3, out var belowLocal));
        Assert.False(belowLocal.Explicit);
        Assert.Equal(2, belowLocal.InsertIndex);

        Assert.True(InlineTranslationRouting.TryMatch("distributed lock", hasStrongLocalMatch: false, totalLocalCount: 0, out var natEn));
        Assert.False(natEn.Explicit);
        Assert.Equal(0, natEn.InsertIndex);

        Assert.False(InlineTranslationRouting.TryMatch("年度工作总结", false, 1, out _));
        Assert.False(InlineTranslationRouting.TryMatch("服务降级与熔断策略", false, 0, out _));

        // Paths, URLs, filenames with extensions, 2-letter pinyin initials rejected
        Assert.False(InlineTranslationRouting.TryMatch("https://github.com/SinEAI/STools", false, 0, out _));
        Assert.False(InlineTranslationRouting.TryMatch("C:\\Users\\test\\readme.md", false, 0, out _));
        Assert.False(InlineTranslationRouting.TryMatch("readme.md", false, 0, out _));
        Assert.False(InlineTranslationRouting.TryMatch("wx", false, 0, out _));

        // TextTranslator JSON parser + mocked Bing roundtrip + OfflineMode gate
        Assert.True(TextTranslator.TryParseBingTranslation("[{\"translations\":[{\"text\":\"Idempotency\",\"to\":\"en\"}]}]", out string parsed));
        Assert.Equal("Idempotency", parsed);

        var ai = new AiServices(Path.Combine(_root, "AiTest"));
        using var mockHttp = new HttpClient(new FakeBingHandler());
        var translator = new TextTranslator(ai, new AiClient(ai), mockHttp);
        var onlineRes = await translator.TranslateAsync("幂等性", TextTranslateMode.Bing, CancellationToken.None);
        Assert.Equal("Idempotency", onlineRes.TranslatedText);
        Assert.Equal("en", onlineRes.TargetLanguage);
        Assert.False(onlineRes.UsedAi);

        ai.SetOfflineMode(true);
        var offlineEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            translator.TranslateAsync("unknown phrase", TextTranslateMode.Bing, CancellationToken.None));
        Assert.Contains("离线模式", offlineEx.Message);
    }

    [Fact]
    public void OmniboxRankerPrioritizesRunnableActionsOverSettingsPagesAndExactFiles()
    {
        var pageCmd = new LauncherCommandCandidate
        {
            Id = "tool:Translation",
            Title = "屏幕翻译",
            Detail = "工具设置",
            ToolKey = "Translation",
            Keywords = ["截图翻译", "OCR"]
        };
        var actionCmd = new LauncherCommandCandidate
        {
            Id = "action:Translation.Region",
            Title = "框选翻译",
            Detail = "屏幕翻译 · 立即执行",
            ActionId = "Translation.Region",
            Keywords = ["翻译", "框选"]
        };

        // Searching "kx" or "kuangxuan" hits runnable action via pinyin
        Assert.True(OmniboxRanker.MatchesCommand(actionCmd, "kx", out int kxRank));
        Assert.True(kxRank <= 4);
        Assert.False(OmniboxRanker.MatchesCommand(pageCmd, "kx", out _));

        // Searching "翻译" matches both, and ScoreKey ranks Action strictly ahead of ToolPage
        Assert.True(OmniboxRanker.MatchesCommand(actionCmd, "翻译", out int actRank));
        Assert.True(OmniboxRanker.MatchesCommand(pageCmd, "翻译", out int pageRank));
        var actKey = OmniboxRanker.ScoreKey(OmniboxItemKind.Action, actionCmd.Title, actRank, 0, 0);
        var pageKey = OmniboxRanker.ScoreKey(OmniboxItemKind.ToolPage, pageCmd.Title, pageRank, 0, 0);
        Assert.True(actKey.CompareTo(pageKey) < 0);

        // Exact file name (rank 0) outranks weak app path match (rank 6)
        var exactFileKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, "readme", matchRank: 0, usageCount: 0, lastOpen: 0);
        var weakAppKey = OmniboxRanker.ScoreKey(OmniboxItemKind.App, "Launcher", matchRank: 6, usageCount: 0, lastOpen: 0);
        Assert.True(exactFileKey.CompareTo(weakAppKey) < 0);
    }

    [Fact]
    public async Task ControlledFallbackRootsAndConcurrentCompactNtfsQueriesAreSafe()
    {
        string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        var controlled = SearchEngine.GetControlledFallbackRoots([sysRoot, "D:\\Work"], includeSystemItems: false, out var extraExclusions);
        Assert.Contains(controlled, r => string.Equals(r, sysRoot.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || string.Equals(r, sysRoot, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(controlled, r => r.Equals("D:\\Work", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(extraExclusions);

        // PruneOutsideRootsAsync deletes fallback.sdb when NTFS owns all volumes
        string pruneDir = Path.Combine(_root, "PruneState");
        string sampleFolder = Path.Combine(_root, "SampleDocs");
        Directory.CreateDirectory(sampleFolder);
        File.WriteAllText(Path.Combine(sampleFolder, "note.txt"), "hi");
        using (var engine = new SearchEngine(pruneDir))
        {
            await engine.InitializeAsync();
            await engine.ReindexAsync([sampleFolder], [], CancellationToken.None);
            Assert.True(File.Exists(Path.Combine(pruneDir, "fallback.sdb")));
            await engine.PruneOutsideRootsAsync([]);
            Assert.False(File.Exists(Path.Combine(pruneDir, "fallback.sdb")));
        }

        // Concurrent lock-free CompactNtfsIndex queries
        using var ntfs = new CompactNtfsIndex(Path.Combine(_root, "ConcurrentNtfs"));
        var entries = new List<NtfsEntry> { new() { Id = 5, ParentId = 5, Name = ".", Attributes = 0x10 } };
        for (int i = 0; i < 500; i++)
            entries.Add(new NtfsEntry { Id = (ulong)(100 + i), ParentId = 5, Name = $"doc-{i:D4}.md", Attributes = 0x20 });
        await ntfs.ApplySnapshotAsync(new NtfsVolumeSnapshot { Root = "Z:\\", VolumeId = "conc", JournalId = 1, NextUsn = 1, Entries = entries }, CancellationToken.None);

        var parallelTasks = Enumerable.Range(0, 16)
            .Select(i => ntfs.SearchAsync($"doc-{i:D4}", "files", 10, CancellationToken.None, false, []))
            .ToArray();
        var parallelResults = await Task.WhenAll(parallelTasks);
        for (int i = 0; i < 16; i++)
        {
            Assert.Single(parallelResults[i]);
            Assert.Equal($"Z:\\doc-{i:D4}.md", parallelResults[i][0].Path);
        }
    }

    [Fact]
    public async Task ChineseFileAndFolderPinyinWorksAcrossCompactNtfsAndFallbackWithoutCacheBloat()
    {
        // 1. CompactNtfsIndex on-the-fly Chinese file & folder pinyin (never opened before!)
        using var ntfs = new CompactNtfsIndex(Path.Combine(_root, "PinyinNtfs"));
        var entries = new List<NtfsEntry>
        {
            new() { Id = 5, ParentId = 5, Name = ".", Attributes = 0x10 },
            new() { Id = 10, ParentId = 5, Name = "03-历史归档", Attributes = 0x10 },
            new() { Id = 11, ParentId = 10, Name = "季度汇报.pptx", Attributes = 0x20 },
            new() { Id = 12, ParentId = 5, Name = ".git", Attributes = 0x10 },
            new() { Id = 13, ParentId = 12, Name = "内部笔记.txt", Attributes = 0x20 }
        };
        await ntfs.ApplySnapshotAsync(new NtfsVolumeSnapshot { Root = "E:\\", VolumeId = "py-vol", JournalId = 1, NextUsn = 1, Entries = entries }, CancellationToken.None);

        // Exact stem initials "jdhb" matches "季度汇报.pptx" even though never opened before
        var fileHits = await ntfs.SearchAsync("jdhb", "all", 10, CancellationToken.None, includeSystemItems: false, exclusions: [], includedRoots: null, usage: null, hiddenResults: null, allowFilePinyin: true);
        var hitFile = Assert.Single(fileHits);
        Assert.Equal("E:\\03-历史归档\\季度汇报.pptx", hitFile.Path);

        // Partial initials "lsgd" matches "03-历史归档" folder
        var folderHits = await ntfs.SearchAsync("lsgd", "folders", 10, CancellationToken.None, includeSystemItems: false, exclusions: [], includedRoots: null, usage: null, hiddenResults: null, allowFilePinyin: true);
        var hitFolder = Assert.Single(folderHits);
        Assert.Equal("E:\\03-历史归档", hitFolder.Path);

        // Noise folder (.git) Chinese file remains excluded
        var hiddenNoise = await ntfs.SearchAsync("nbbj", "all", 10, CancellationToken.None, includeSystemItems: false, exclusions: [], includedRoots: null, usage: null, hiddenResults: null, allowFilePinyin: true);
        Assert.Empty(hiddenNoise);

        // 2. Fallback SearchEngine also supports allowFilePinyin
        string fbState = Path.Combine(_root, "FallbackPyState");
        string fbDocs = Path.Combine(_root, "FallbackPyDocs");
        Directory.CreateDirectory(Path.Combine(fbDocs, "财务报销"));
        File.WriteAllText(Path.Combine(fbDocs, "财务报销", "差旅发票汇总.xlsx"), "x");
        using var engine = new SearchEngine(fbState);
        await engine.InitializeAsync();
        await engine.ReindexAsync([fbDocs], [], CancellationToken.None, skipNoiseTrees: true);

        var fbHit = await engine.SearchAsync("clfphz", "files", 10, CancellationToken.None, includeSystemItems: false, includedRoots: null, hiddenResults: null, allowFilePinyin: true);
        Assert.Single(fbHit);
        Assert.Equal("差旅发票汇总.xlsx", fbHit[0].Name);
    }

    [Fact]
    public void UsnRecordV3ParserAndDirectTargetRoutingHandleRealWorldInputsSafely()
    {
        // 1. USN_RECORD_V3 (76-byte header + UTF-16 name, 8-byte aligned)
        string name = "测试V3记录.txt";
        byte[] nameBytes = Encoding.Unicode.GetBytes(name);
        int rawLen = 76 + nameBytes.Length;
        int recordLen = (rawLen + 7) & ~7;
        byte[] buffer = new byte[8 + recordLen];
        BitConverter.GetBytes(12345UL).CopyTo(buffer, 0); // 8-byte continuation cursor
        BitConverter.GetBytes((uint)recordLen).CopyTo(buffer, 8 + 0);
        BitConverter.GetBytes((ushort)3).CopyTo(buffer, 8 + 4); // MajorVersion = 3
        BitConverter.GetBytes(900UL).CopyTo(buffer, 8 + 8);     // FileReferenceNumber (low 64)
        BitConverter.GetBytes(5UL).CopyTo(buffer, 8 + 24);      // ParentFileReferenceNumber (low 64)
        BitConverter.GetBytes(2048L).CopyTo(buffer, 8 + 40);    // Usn
        BitConverter.GetBytes(0x00000100u).CopyTo(buffer, 8 + 56); // FileCreate
        BitConverter.GetBytes(0x20u).CopyTo(buffer, 8 + 68);    // Attributes
        BitConverter.GetBytes((ushort)nameBytes.Length).CopyTo(buffer, 8 + 72);
        BitConverter.GetBytes((ushort)76).CopyTo(buffer, 8 + 74);
        Buffer.BlockCopy(nameBytes, 0, buffer, 8 + 76, nameBytes.Length);

        var parsed = NtfsNative.ParseRecords(buffer, buffer.Length, CancellationToken.None);
        var rec = Assert.Single(parsed);
        Assert.Equal(900UL, rec.Entry.Id);
        Assert.Equal(5UL, rec.Entry.ParentId);
        Assert.Equal(name, rec.Entry.Name);
        Assert.Equal(2048L, rec.Usn);

        // 2. DirectTargetRouting: %TEMP%, ~, URLs, and strict non-hijack on filenames
        Assert.True(DirectTargetRouting.TryResolve("%TEMP%", out var tempMatch));
        Assert.False(tempMatch.IsUrl);
        Assert.True(tempMatch.IsDirectory);

        Assert.True(DirectTargetRouting.TryResolve("~", out var homeMatch));
        Assert.True(homeMatch.IsDirectory);

        Assert.True(DirectTargetRouting.TryResolve("github.com/SinEAI/STools", out var ghMatch));
        Assert.True(ghMatch.IsUrl);
        Assert.True(ghMatch.PreferTop);
        Assert.Equal("https://github.com/SinEAI/STools", ghMatch.Target);

        Assert.True(DirectTargetRouting.TryResolve("localhost:3000/api", out var localWeb));
        Assert.True(localWeb.IsUrl);
        Assert.Equal("http://localhost:3000/api", localWeb.Target);

        // Ordinary filenames & version numbers must NOT be misclassified as URLs
        Assert.False(DirectTargetRouting.TryResolve("report.pdf", out _));
        Assert.False(DirectTargetRouting.TryResolve("Program.cs", out _));
        Assert.False(DirectTargetRouting.TryResolve("settings.json", out _));
        Assert.False(DirectTargetRouting.TryResolve("v0.5.3", out _));

        // CanRunAsAdministrator checks
        Assert.True(NativeDesktop.CanRunAsAdministrator(new SearchResult { Name = "PowerShell", Path = @"C:\Apps\pwsh.lnk", Kind = ResultKind.App }));
        Assert.True(NativeDesktop.CanRunAsAdministrator(new SearchResult { Name = "setup.exe", Path = @"C:\Temp\setup.exe", Kind = ResultKind.File }));
        Assert.False(NativeDesktop.CanRunAsAdministrator(new SearchResult { Name = "WeChat", Path = @"shell:AppsFolder\WeChat!App", Kind = ResultKind.App }));
        Assert.False(NativeDesktop.CanRunAsAdministrator(new SearchResult { Name = "note.txt", Path = @"C:\Temp\note.txt", Kind = ResultKind.File }));
    }

    [Fact]
    public async Task ShortcutTargetResolutionAndCompactFallbackPersistenceRoundtripCleanly()
    {
        // 1. Real .lnk target resolution via IShellLinkW
        string appDir = Path.Combine(_root, "MockProgramFiles", "DemoApp");
        Directory.CreateDirectory(appDir);
        string realExe = Path.Combine(appDir, "demo-launcher.exe");
        File.WriteAllText(realExe, "MZ");
        string lnkPath = Path.Combine(_root, "DemoApp.lnk");

        var wshType = Type.GetTypeFromProgID("WScript.Shell");
        Assert.NotNull(wshType);
        object? wsh = Activator.CreateInstance(wshType!);
        Assert.NotNull(wsh);
        try
        {
            object? sc = wshType!.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, wsh, [lnkPath]);
            Assert.NotNull(sc);
            try
            {
                sc!.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, sc, [realExe]);
                sc.GetType().InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, sc, null);
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(sc!); }
        }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(wsh!); }

        Assert.Equal(Path.GetFullPath(realExe), NativeDesktop.ResolveApplicationTargetPath(lnkPath));

        // 2. Compact directory-grouped fallback.sdb persistence roundtrip across engine restarts
        string stateDir = Path.Combine(_root, "RoundtripState");
        string rootA = Path.Combine(_root, "DocsRootA");
        string rootB = Path.Combine(_root, "DocsRootB");
        Directory.CreateDirectory(Path.Combine(rootA, "项目资料"));
        Directory.CreateDirectory(Path.Combine(rootA, "node_modules", "pkg"));
        Directory.CreateDirectory(rootB);
        File.WriteAllText(Path.Combine(rootA, "项目资料", "需求规格说明书.docx"), "a");
        File.WriteAllText(Path.Combine(rootA, "node_modules", "pkg", "index.js"), "b");
        File.WriteAllText(Path.Combine(rootB, "预算表.xlsx"), "c");

        using (var writer = new SearchEngine(stateDir))
        {
            await writer.InitializeAsync();
            await writer.ReindexAsync([rootA, rootB], [], CancellationToken.None, skipNoiseTrees: true);
        }

        using var reader = new SearchEngine(stateDir);
        await reader.InitializeAsync();
        var specHit = await reader.SearchAsync("xqggsms", "files", 10, CancellationToken.None, includeSystemItems: false, includedRoots: null, hiddenResults: null, allowFilePinyin: true);
        Assert.Single(specHit);
        Assert.Equal("需求规格说明书.docx", specHit[0].Name);

        Assert.Empty(await reader.SearchAsync("index", "files", 10, CancellationToken.None, false));
        Assert.Single(await reader.SearchAsync("index.js", "files", 10, CancellationToken.None, false));
        Assert.Single(await reader.SearchAsync("index", "files", 10, CancellationToken.None, true));

        // Pruning to only rootA drops rootB cleanly
        await reader.PruneOutsideRootsAsync([rootA]);
        var prunedHit = await reader.SearchAsync("ysb", "files", 10, CancellationToken.None, includeSystemItems: false, includedRoots: null, hiddenResults: null, allowFilePinyin: true);
        Assert.Empty(prunedHit);
    }

    [Fact]
    public async Task CompactNtfsIndexUtf8ArenaPipeLoadAndIncrementalChangesPreserveAllSemantics()
    {
        string ntfsDir = Path.Combine(_root, "Utf8ArenaNtfs");
        using (var ms = new MemoryStream())
        {
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                void WritePipeEntry(ulong id, ulong parentId, uint attrs, string name)
                {
                    bw.Write(id);
                    bw.Write(parentId);
                    bw.Write(attrs);
                    byte[] utf8 = Encoding.UTF8.GetBytes(name);
                    bw.Write((ushort)utf8.Length);
                    bw.Write(utf8);
                }

                // Unsorted + duplicate ID (last wins) + duplicate filenames across folders + Chinese + noise
                WritePipeEntry(100, 10, 0x20, "index.js");
                WritePipeEntry(5, 5, 0x10, ".");
                WritePipeEntry(10, 5, 0x10, "Workspace");
                WritePipeEntry(11, 5, 0x10, "财务档案");
                WritePipeEntry(101, 11, 0x20, "index.js"); // duplicate filename shares UTF-8 arena slice
                WritePipeEntry(102, 11, 0x20, "年度审计报告.pdf");
                WritePipeEntry(102, 11, 0x20, "年度审计终稿.pdf"); // duplicate ID: last write wins
                WritePipeEntry(103, 10, 0x20, "debug.pdb"); // noise extension
            }
            ms.Position = 0;
            using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            using var index = new CompactNtfsIndex(ntfsDir);
            await index.ApplySnapshotFromPipeAsync("E:\\", "vol-utf8", 42UL, 1000L, "", 8, br, CancellationToken.None);
            Assert.Equal(7, index.Count); // 8 entries with 1 duplicate ID -> 7 unique nodes
        }

        // Reload from persisted .wsi v1 format (zero-sort fast path) + incremental WAL change
        using var reloaded = new CompactNtfsIndex(ntfsDir);
        await reloaded.LoadAsync();
        Assert.Equal(7, reloaded.Count);

        var dupHits = await reloaded.SearchAsync("index.js", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []);
        Assert.Equal(2, dupHits.Count);

        var pyHit = await reloaded.SearchAsync("ndsjzg", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: [], includedRoots: null, usage: null, hiddenResults: null, allowFilePinyin: true);
        var singlePy = Assert.Single(pyHit);
        Assert.Equal("E:\\财务档案\\年度审计终稿.pdf", singlePy.Path);

        // Noise extension hidden by default, shown when includeSystemItems=true
        Assert.Empty(await reloaded.SearchAsync("debug", "files", 10, CancellationToken.None, false, []));
        Assert.Single(await reloaded.SearchAsync("debug.pdb", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []));
        Assert.Single(await reloaded.SearchAsync("debug.pdb", "files", 10, CancellationToken.None, includeSystemItems: true, exclusions: []));

        // Incremental WAL add + delete
        await reloaded.ApplyChangesAsync("E:\\", "vol-utf8", 42UL, 1020L,
        [
            new NtfsEntryChange { Deleted = true, Entry = new NtfsEntry { Id = 100, ParentId = 10, Attributes = 0x20, Name = "index.js" } },
            new NtfsEntryChange { Deleted = false, Entry = new NtfsEntry { Id = 104, ParentId = 11, Attributes = 0x20, Name = "最新合同.docx" } }
        ], CancellationToken.None);

        Assert.Single(await reloaded.SearchAsync("index.js", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []));
        var addedPy = await reloaded.SearchAsync("zxht", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: [], includedRoots: null, usage: null, hiddenResults: null, allowFilePinyin: true);
        Assert.Single(addedPy);
        Assert.Equal("E:\\财务档案\\最新合同.docx", addedPy[0].Path);
    }

    [Fact]
    public async Task CompactNtfsIndexMemoryMappedWsmPersistsReloadsReplacesAndCleans()
    {
        string ntfsDir = Path.Combine(_root, "MmapWsmNtfs");
        using (var index = new CompactNtfsIndex(ntfsDir))
        {
            await index.ApplySnapshotAsync(new NtfsVolumeSnapshot
            {
                Root = "F:\\",
                VolumeId = "vol-mmap",
                JournalId = 77UL,
                NextUsn = 500L,
                Entries =
                [
                    new NtfsEntry { Id = 5, ParentId = 5, Attributes = 0x10, Name = "." },
                    new NtfsEntry { Id = 10, ParentId = 5, Attributes = 0x10, Name = "Projects" },
                    new NtfsEntry { Id = 11, ParentId = 10, Attributes = 0x20, Name = "SinE_Roadmap.md" }
                ]
            }, CancellationToken.None);

            // Must emit an OS memory-mapped .wsm backing file alongside .wsi
            Assert.NotEmpty(Directory.GetFiles(ntfsDir, "*.wsm"));

            // Replacing snapshot while previous .wsm is mapped must NOT throw ERROR_USER_MAPPED_FILE
            await index.ApplySnapshotAsync(new NtfsVolumeSnapshot
            {
                Root = "F:\\",
                VolumeId = "vol-mmap",
                JournalId = 77UL,
                NextUsn = 900L,
                Entries =
                [
                    new NtfsEntry { Id = 5, ParentId = 5, Attributes = 0x10, Name = "." },
                    new NtfsEntry { Id = 10, ParentId = 5, Attributes = 0x10, Name = "Projects" },
                    new NtfsEntry { Id = 12, ParentId = 10, Attributes = 0x20, Name = "SinE_v060_Native.md" }
                ]
            }, CancellationToken.None);
            Assert.Equal(3, index.Count);
        }

        // Fresh instance reloads directly from the cached .wsm without rebuilding from .wsi
        string[] wsmFilesBefore = Directory.GetFiles(ntfsDir, "*.wsm");
        Assert.Single(wsmFilesBefore);
        using (var reopened = new CompactNtfsIndex(ntfsDir))
        {
            await reopened.LoadAsync();
            Assert.Equal(3, reopened.Count);
            var hits = await reopened.SearchAsync("v060", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []);
            var hit = Assert.Single(hits);
            Assert.Equal("F:\\Projects\\SinE_v060_Native.md", hit.Path);
        }

        // SearchCacheCleaner removes both .wsi and .wsm cleanly
        await SearchCacheCleaner.ClearAsync(_root);
        // Also verify direct ntfs subdir cleanup when passed Search data dir layout
        string searchRoot = Path.Combine(_root, "CleanRoot");
        string searchNtfs = Path.Combine(searchRoot, "ntfs");
        Directory.CreateDirectory(searchNtfs);
        File.WriteAllBytes(Path.Combine(searchNtfs, "vol.wsi"), [1, 2, 3]);
        File.WriteAllBytes(Path.Combine(searchNtfs, "vol.abc.wsm"), [4, 5, 6]);
        await SearchCacheCleaner.ClearAsync(searchRoot);
        Assert.Empty(Directory.GetFiles(searchNtfs, "*.wsm"));
        Assert.Empty(Directory.GetFiles(searchNtfs, "*.wsi"));
    }

    [Fact]
    public async Task PinyinSyllableBoundarySupportsMixedPinyinPolyphonicAndBlocksCrossSyllableFalsePositives()
    {
        // 1. Mixed initial + full pinyin on Apps & Files
        Assert.True(AppNameMatcher.TryRankFilePinyin("支付宝账单.xlsx", false, "zfbao", ["zfbao"], out int zfbPrefixRank));
        Assert.Equal(4, zfbPrefixRank);
        Assert.True(AppNameMatcher.TryRankFilePinyin("支付宝.xlsx", false, "zfbao", ["zfbao"], out int zfbStemRank));
        Assert.Equal(3, zfbStemRank);

        var wxPy = AppNameMatcher.Analyze("微信");
        Assert.True(AppNameMatcher.TryRankPinyin(in wxPy, "wxin", ["wxin"], out int wxinRank));
        Assert.Equal(3, wxinRank);

        var wyPy = AppNameMatcher.Analyze("网易云音乐");
        Assert.True(AppNameMatcher.TryRankPinyin(in wyPy, "wyyyinyue", ["wyyyinyue"], out int wyRank));
        Assert.Equal(3, wyRank);

        // 2. High-frequency polyphonic Hanzi + v/u keyboard tolerance
        Assert.True(AppNameMatcher.TryRankFilePinyin("长截图.png", false, "cjt", ["cjt"], out int cjtRank) && cjtRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("长截图.png", false, "changjt", ["changjt"], out int changjtRank) && changjtRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("招行流水.pdf", false, "zhls", ["zhls"], out int zhlsRank) && zhlsRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("招行流水.pdf", false, "zhaohang", ["zhaohang"], out _));
        Assert.True(AppNameMatcher.TryRankFilePinyin("会计报表.xlsx", false, "kjbb", ["kjbb"], out int kjRank) && kjRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("联调记录.md", false, "ltjl", ["ltjl"], out int ltRank) && ltRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("厦门行程.docx", false, "xmxc", ["xmxc"], out int xmRank) && xmRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("国际大厦.docx", false, "gjds", ["gjds"], out int dsRank) && dsRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("通关攻略.md", false, "tggonglue", ["tggonglue"], out int lueRank) && lueRank == 3);

        // SystemSettingsCatalog "显示设置" has keyword "刷新率" -> matches both "shuaxinlv" and "shuaxinlu" / "sxlu"
        Assert.Contains(SystemSettingsCatalog.Search("shuaxinlu", 10), s => s.Path == "ms-settings:display");
        Assert.Contains(SystemSettingsCatalog.Search("sxlv", 10), s => s.Path == "ms-settings:display");

        // 3. Syllable-boundary guard eliminates cross-syllable false positives ("gan" != "fang|an", "nan" != "xian|an")
        Assert.False(AppNameMatcher.TryRankFilePinyin("项目方案.docx", false, "gan", ["gan"], out _));
        Assert.False(AppNameMatcher.TryRankFilePinyin("项目方案.docx", false, "ang", ["ang"], out _));
        Assert.False(AppNameMatcher.TryRankFilePinyin("公安证明.pdf", false, "gan", ["gan"], out _));
        Assert.False(AppNameMatcher.TryRankFilePinyin("先安记录.txt", false, "nan", ["nan"], out _));

        // Real syllable matches still work
        Assert.True(AppNameMatcher.TryRankFilePinyin("方案.docx", false, "fa", ["fa"], out int faRank) && faRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("方案.docx", false, "fangan", ["fangan"], out int fanganRank) && fanganRank == 3);
        Assert.True(AppNameMatcher.TryRankFilePinyin("指南针.txt", false, "nan", ["nan"], out int nanRank) && nanRank == 5);

        // Verify end-to-end inside CompactNtfsIndex
        using var ntfs = new CompactNtfsIndex(Path.Combine(_root, "PolyBoundaryNtfs"));
        await ntfs.ApplySnapshotAsync(new NtfsVolumeSnapshot
        {
            Root = "G:\\",
            VolumeId = "vol-poly",
            JournalId = 1,
            NextUsn = 1,
            Entries =
            [
                new NtfsEntry { Id = 5, ParentId = 5, Attributes = 0x10, Name = "." },
                new NtfsEntry { Id = 10, ParentId = 5, Attributes = 0x20, Name = "项目方案.docx" },
                new NtfsEntry { Id = 11, ParentId = 5, Attributes = 0x20, Name = "招行对账单.pdf" }
            ]
        }, CancellationToken.None);

        Assert.Empty(await ntfs.SearchAsync("gan", "files", 10, CancellationToken.None, false, [], includedRoots: null, usage: null, hiddenResults: null, allowFilePinyin: true));
        var bankHit = await ntfs.SearchAsync("zhdzd", "files", 10, CancellationToken.None, false, [], includedRoots: null, usage: null, hiddenResults: null, allowFilePinyin: true);
        Assert.Single(bankHit);
        Assert.Equal("G:\\招行对账单.pdf", bankHit[0].Path);
    }

    [Fact]
    public async Task AppCatalogTargetStemAcronymAndDomesticHabitualAliasesResolveCleanly()
    {
        // Squirrel wrapper extracts real process stem and ignores bare Update.exe / rundll32.exe
        Assert.Equal("Discord", NativeDesktop.ExtractShortcutTargetStem(@"C:\Users\Demo\AppData\Local\Discord\Update.exe", "--processStart Discord.exe"));
        Assert.Null(NativeDesktop.ExtractShortcutTargetStem(@"C:\Users\Demo\AppData\Local\Discord\Update.exe", ""));
        Assert.Null(NativeDesktop.ExtractShortcutTargetStem(@"C:\Windows\System32\rundll32.exe", "shell32.dll,Control_RunDLL"));
        Assert.Equal("cmd", NativeDesktop.ExtractShortcutTargetStem(@"C:\Windows\System32\cmd.exe", ""));

        string stateDir = Path.Combine(_root, "AppAliasState");
        using (var engine = new SearchEngine(stateDir))
        {
            await engine.InitializeAsync();
            await engine.ReplaceApplicationsAsync(
            [
                new SearchResult { Name = "命令提示符", Path = @"C:\Links\命令提示符.lnk", TargetStem = "cmd", Kind = ResultKind.App },
                new SearchResult { Name = "远程桌面连接", Path = @"C:\Links\远程桌面连接.lnk", TargetStem = "mstsc", Kind = ResultKind.App },
                new SearchResult { Name = "钉钉", Path = @"C:\Links\钉钉.lnk", TargetStem = "DingTalk", Kind = ResultKind.App },
                new SearchResult { Name = "腾讯会议", Path = @"C:\Links\腾讯会议.lnk", TargetStem = "wemeetapp", Kind = ResultKind.App },
                new SearchResult { Name = "自定义套件", Path = @"C:\Links\自定义套件.lnk", TargetStem = "AcmeStudio", Kind = ResultKind.App },
                new SearchResult { Name = "Visual Studio Code", Path = @"C:\Links\Visual Studio Code.lnk", TargetStem = "Code", Kind = ResultKind.App },
                new SearchResult { Name = "7-Zip File Manager", Path = @"C:\Links\7-Zip File Manager.lnk", TargetStem = "7zFM", Kind = ResultKind.App },
                new SearchResult { Name = "PowerPoint 2021", Path = @"C:\Links\PowerPoint 2021.lnk", TargetStem = "POWERPNT", Kind = ResultKind.App },
                new SearchResult { Name = "Adobe Photoshop 2025", Path = @"C:\Links\Adobe Photoshop 2025.lnk", TargetStem = "Photoshop", Kind = ResultKind.App }
            ]);
        }

        // Reopen from disk to verify SchemaVersion=2 TargetStem persistence
        using var reopened = new SearchEngine(stateDir);
        await reopened.InitializeAsync();

        var cmdHit = Assert.Single(await reopened.SearchAsync("cmd", "apps", 10, CancellationToken.None, true));
        Assert.Equal("命令提示符", cmdHit.Name);
        Assert.True(SearchRanking.Rank(cmdHit, "cmd", allowPinyin: true) <= 1);

        Assert.Equal("远程桌面连接", Assert.Single(await reopened.SearchAsync("mstsc", "apps", 10, CancellationToken.None, true)).Name);
        Assert.Equal("钉钉", Assert.Single(await reopened.SearchAsync("dingtalk", "apps", 10, CancellationToken.None, true)).Name);
        Assert.Equal("腾讯会议", Assert.Single(await reopened.SearchAsync("wemeet", "apps", 10, CancellationToken.None, true)).Name);
        Assert.Equal("自定义套件", Assert.Single(await reopened.SearchAsync("acmestudio", "apps", 10, CancellationToken.None, true)).Name);

        foreach (string q in new[] { "vscode", "vsc", "code" })
        {
            var vscHits = await reopened.SearchAsync(q, "apps", 10, CancellationToken.None, true);
            Assert.Contains(vscHits, a => a.Name == "Visual Studio Code");
            var vsc = vscHits.First(a => a.Name == "Visual Studio Code");
            Assert.True(SearchRanking.Rank(vsc, q, allowPinyin: true) <= 3);
        }

        Assert.Equal("7-Zip File Manager", Assert.Single(await reopened.SearchAsync("7zip", "apps", 10, CancellationToken.None, true)).Name);
        Assert.Equal("PowerPoint 2021", Assert.Single(await reopened.SearchAsync("ppt", "apps", 10, CancellationToken.None, true)).Name);
        Assert.Equal("Adobe Photoshop 2025", Assert.Single(await reopened.SearchAsync("ps", "apps", 10, CancellationToken.None, true)).Name);
    }

    [Fact]
    public async Task LeadingTildeAndEnvPathExpansionAndCompactNtfsPathPreFilterWorkAccurately()
    {
        // 1. ~ and %ENV% expansion in SearchPolicy.NormalizeQuery & QuickSearchRouting
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\', '/');
        Assert.Equal(home + "\\Downloads\\发票", SearchPolicy.NormalizeQuery("~/Downloads/发票"));
        Assert.Equal(home + "\\Downloads\\发票", SearchPolicy.NormalizeQuery("~\\Downloads\\发票"));

        string tempDir = (Environment.GetEnvironmentVariable("TEMP") ?? Path.GetTempPath()).TrimEnd('\\', '/');
        Assert.Equal(tempDir + "\\SToolsCheck", SearchPolicy.NormalizeQuery("%TEMP%/SToolsCheck"));
        Assert.True(SearchPolicy.HasExplicitAbsolutePath(SearchPolicy.NormalizeQuery("%APPDATA%\\STools\\General")));
        Assert.True(QuickSearchRouting.IsLocalAddress("%APPDATA%/STools/General"));

        // Unknown env vars & percentages in math/ordinary queries remain untouched
        Assert.Equal("%STOOLS_NONEXISTENT_ENV_999%\\foo", SearchPolicy.NormalizeQuery("%STOOLS_NONEXISTENT_ENV_999%\\foo"));
        Assert.Equal("100% + 20%", SearchPolicy.NormalizeQuery("100% + 20%"));

        // 2. CompactNtfsIndex multi-volume & path pre-filter accuracy (including root, nested dir, trailing slash, forward slash, and AppData unlock)
        using var ntfs = new CompactNtfsIndex(Path.Combine(_root, "PathPreFilterNtfs"));
        var entriesC = new List<NtfsEntry>
        {
            new() { Id = 5, ParentId = 5, Attributes = 0x10, Name = "." },
            new() { Id = 10, ParentId = 5, Attributes = 0x10, Name = "Users" },
            new() { Id = 11, ParentId = 10, Attributes = 0x10, Name = "Demo" },
            new() { Id = 12, ParentId = 11, Attributes = 0x10, Name = "AppData" },
            new() { Id = 13, ParentId = 12, Attributes = 0x10, Name = "Roaming" },
            new() { Id = 14, ParentId = 13, Attributes = 0x10, Name = "STools" },
            new() { Id = 15, ParentId = 14, Attributes = 0x20, Name = "General.json" }
        };
        var entriesD = new List<NtfsEntry>
        {
            new() { Id = 5, ParentId = 5, Attributes = 0x10, Name = "." },
            new() { Id = 10, ParentId = 5, Attributes = 0x20, Name = "RootSummary.pdf" },
            new() { Id = 20, ParentId = 5, Attributes = 0x10, Name = "工作归档" },
            new() { Id = 21, ParentId = 20, Attributes = 0x20, Name = "采购合同2026.docx" }
        };
        for (int i = 0; i < 600; i++)
            entriesD.Add(new NtfsEntry { Id = (ulong)(1000 + i), ParentId = 5, Attributes = 0x20, Name = $"unrelated-{i:D4}.txt" });

        await ntfs.ApplySnapshotAsync(new NtfsVolumeSnapshot { Root = "C:\\", VolumeId = "vol-c", JournalId = 1, NextUsn = 1, Entries = entriesC }, CancellationToken.None);
        await ntfs.ApplySnapshotAsync(new NtfsVolumeSnapshot { Root = "D:\\", VolumeId = "vol-d", JournalId = 2, NextUsn = 1, Entries = entriesD }, CancellationToken.None);

        var hitChinesePath = await ntfs.SearchAsync("D:\\工作归档\\采购合同", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []);
        Assert.Equal("D:\\工作归档\\采购合同2026.docx", Assert.Single(hitChinesePath).Path);

        var hitRelativeForward = await ntfs.SearchAsync("工作归档/采购", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []);
        Assert.Equal("D:\\工作归档\\采购合同2026.docx", Assert.Single(hitRelativeForward).Path);

        var hitRootPath = await ntfs.SearchAsync("D:\\RootSummary", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []);
        Assert.Equal("D:\\RootSummary.pdf", Assert.Single(hitRootPath).Path);

        var hitTrailingSlash = await ntfs.SearchAsync("D:\\工作归档\\", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []);
        Assert.Equal("D:\\工作归档\\采购合同2026.docx", Assert.Single(hitTrailingSlash).Path);

        // Explicit C:\Users\Demo\AppData\... unlocks AppData even when includeSystemItems=false
        var hitAppData = await ntfs.SearchAsync("C:\\Users\\Demo\\AppData\\Roaming\\STools\\General", "files", 10, CancellationToken.None, includeSystemItems: false, exclusions: []);
        Assert.Equal("C:\\Users\\Demo\\AppData\\Roaming\\STools\\General.json", Assert.Single(hitAppData).Path);
    }

    [Fact]
    public void ExactPinyinInitialsAppOutranksPrefixFilesRegardlessOfComposingState()
    {
        var wechat = new SearchResult { Id = "0:WEIXIN", Name = "微信", Path = @"C:\Apps\微信.lnk", TargetStem = "Weixin", Kind = ResultKind.App };
        var uninstallWechat = new SearchResult { Id = "0:UNINSTALL", Name = "卸载微信", Path = @"C:\Apps\卸载微信.lnk", TargetStem = "Uninstall", Kind = ResultKind.App };
        var prefixFile = new SearchResult { Id = "1:WX_CONFIG", Name = "wx_config.json", Path = @"D:\Work\wx_config.json", Kind = ResultKind.File };
        var exactFile = new SearchResult { Id = "1:WX_TXT", Name = "wx.txt", Path = @"D:\Work\wx.txt", Kind = ResultKind.File, ExactStem = true };

        int appRank = SearchRanking.Rank(wechat, "wx", allowPinyin: true);
        int filePrefixRank = SearchRanking.Rank(prefixFile, "wx", allowPinyin: true);
        int fileExactRank = SearchRanking.Rank(exactFile, "wx", allowPinyin: true);
        int auxRank = SearchRanking.Rank(uninstallWechat, "xzwx", allowPinyin: true);

        Assert.Equal(3, appRank);
        Assert.Equal(1, filePrefixRank);
        Assert.Equal(0, fileExactRank);

        var appKey = OmniboxRanker.ScoreKey(OmniboxItemKind.App, wechat.Name, appRank, 0, 0, isAuxiliaryApp: false);
        var prefixFileKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, prefixFile.Name, filePrefixRank, 0, 0, path: prefixFile.Path);
        var usedPrefixFileKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, prefixFile.Name, filePrefixRank, usageCount: 5, lastOpen: 100, path: prefixFile.Path);
        var unopenedStemFileKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, exactFile.Name, fileExactRank, 0, 0, exactStem: true, path: exactFile.Path);
        var usedStemFileKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, exactFile.Name, fileExactRank, usageCount: 1, lastOpen: 50, exactStem: true, path: exactFile.Path);
        var fullNameFileKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, exactFile.Name, matchRank: 0, usageCount: 0, lastOpen: 0, exactStem: false, path: exactFile.Path);
        var demotedStemFileKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, "wx.txt", matchRank: 0, usageCount: 0, lastOpen: 0, exactStem: true, isDemoted: true, path: @"D:\repo\bin\Release\wx.txt");
        var demotedExactDirKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, "wx", matchRank: 0, usageCount: 0, lastOpen: 0, exactStem: false, isDemoted: true, path: @"D:\repo\bin\Release\wx");
        var noiseExactFileKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, "wx.txt", matchRank: 0, usageCount: 0, lastOpen: 0, isNoise: true, exactStem: false, path: @"C:\Users\dev\AppData\Local\wx.txt");
        var auxKey = OmniboxRanker.ScoreKey(OmniboxItemKind.App, uninstallWechat.Name, auxRank, 0, 0, isAuxiliaryApp: true);

        // Exact pinyin initials app ("wx" -> "微信") beats prefix files, unopened stem files, demoted build artifacts, and noise files
        Assert.True(appKey.CompareTo(prefixFileKey) < 0);
        Assert.True(appKey.CompareTo(usedPrefixFileKey) < 0);
        Assert.True(appKey.CompareTo(unopenedStemFileKey) < 0);
        Assert.True(appKey.CompareTo(demotedStemFileKey) < 0);
        Assert.True(appKey.CompareTo(demotedExactDirKey) < 0);
        Assert.True(appKey.CompareTo(noiseExactFileKey) < 0);
        // Explicit full filename ("wx.txt" for query "wx.txt") or previously opened stem file stays Tier 0 ahead of Tier 1 app
        Assert.True(fullNameFileKey.CompareTo(appKey) < 0);
        Assert.True(usedStemFileKey.CompareTo(appKey) < 0);
        // Auxiliary uninstall app stays demoted below clean prefix files
        Assert.True(prefixFileKey.CompareTo(auxKey) < 0);
    }

    [Fact]
    public async Task PathQueryDoesNotMatchALongerDirectorySegment()
    {
        string storage = Path.Combine(_root, "ntfs-boundary");
        static NtfsEntry Entry(ulong id, ulong parent, string name, bool directory) =>
            new() { Id = id, ParentId = parent, Name = name, Attributes = directory ? 0x10u : 0u };
        var snapshot = new NtfsVolumeSnapshot
        {
            Root = "R:\\",
            VolumeId = "boundary-volume",
            JournalId = 7,
            NextUsn = 10,
            Entries =
            [
                Entry(5, 5, ".", true),
                Entry(10, 5, "Projects", true),
                Entry(11, 10, "notPlan", true),
                Entry(12, 10, "Plan", true),
                Entry(100, 11, "readme.txt", false),
                Entry(101, 12, "readme.txt", false)
            ]
        };
        using var index = new CompactNtfsIndex(storage);
        await index.LoadAsync();
        await index.ApplySnapshotAsync(snapshot, CancellationToken.None);
        var hits = await index.SearchAsync("Plan\\readme", "all", 20, CancellationToken.None, includeSystemItems: true, []);
        Assert.Single(hits);
        Assert.EndsWith(@"\Plan\readme.txt", hits[0].Path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EmptySquirrelProcessStartDoesNotThrow()
    {
        Assert.Null(NativeDesktop.ExtractShortcutTargetStem(@"C:\Apps\Update.exe", "--processStart"));
        Assert.Null(NativeDesktop.ExtractShortcutTargetStem(@"C:\Apps\Update.exe", "--processStart   "));
        Assert.Equal("RealApp", NativeDesktop.ExtractShortcutTargetStem(@"C:\Apps\Update.exe", "--processStart RealApp.exe"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, true); } catch { }
        }
    }

    private sealed class FakeBingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            bool isTranslatorPage = request.Method == HttpMethod.Get;
            string body = isTranslatorPage
                ? """<html><div id="rich_tta" data-iid="translator.5028"></div><script>_G={IG:"TESTIG123"};var params_AbusePreventionHelper = [1700000,"fake-token-xyz",3600000];</script></html>"""
                : """[{"translations":[{"text":"Idempotency","to":"en"}]}]""";
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, isTranslatorPage ? "text/html" : "application/json")
            };
            return Task.FromResult(resp);
        }
    }
}

public sealed class PathPresenceTests : IDisposable
{
    private readonly string _root = TestEnvironment.SearchFixturePath("path-presence");

    public PathPresenceTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task RecentAndDirectPathQueriesDoNotWaitOnAnUnreachableShare()
    {
        string searchDir = Path.Combine(_root, "Search");
        Directory.CreateDirectory(searchDir);
        string local = Path.Combine(_root, "local-note.txt");
        File.WriteAllText(local, "ok");
        string missing = Path.Combine(_root, "gone.txt");
        const string unreachable = @"\\192.0.2.1\stools-hardening\missing.txt";

        using var engine = new SearchEngine(searchDir);
        await engine.InitializeAsync();
        engine.RecordUsage(new SearchResult { Name = "local-note.txt", Path = local, Kind = ResultKind.File });
        engine.RecordUsage(new SearchResult { Name = "gone.txt", Path = missing, Kind = ResultKind.File });
        engine.RecordUsage(new SearchResult { Name = "missing.txt", Path = unreachable, Kind = ResultKind.File });

        var clock = Stopwatch.StartNew();
        var recents = engine.Usage.QueryRecentFiles("files", 10, includeSystemItems: false, exclusions: [], hiddenResults: []);
        var byName = engine.Usage.SearchUsedItemsByPinyin("missing", "files", 10, false, [], []);
        bool direct = DirectTargetRouting.TryResolve(unreachable, out var match);
        bool modified = new FileDateFilter(DateTime.UtcNow.AddDays(-1).Ticks, DateTime.UtcNow.AddDays(1).Ticks, Modified: true)
            .Includes(unreachable, DateTime.UtcNow.Ticks);
        clock.Stop();

        Assert.True(clock.ElapsedMilliseconds < 500, "network metadata probe blocked the caller for " + clock.ElapsedMilliseconds + "ms");
        Assert.Contains(recents, item => item.Path.Equals(local, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(recents, item => item.Path.Equals(missing, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(recents, item => item.Path.Equals(unreachable, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(byName, item => item.Path.Equals(unreachable, StringComparison.OrdinalIgnoreCase));
        Assert.True(direct);
        Assert.NotNull(match);
        Assert.False(match!.IsDirectory);
        Assert.Equal(unreachable, match.Target);
        Assert.False(modified);
        Assert.True(PathPresence.MayStall(unreachable));
        Assert.False(PathPresence.Exists(Path.Combine(_root, "does-not-exist.txt"), directory: false));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}

public class NtfsCallerScopeTests
{
    [Fact]
    public void DirectoryDenyRemovesNamesBeforeIpcAndIsRecheckedForDeltas()
    {
        using var user = WindowsIdentity.GetCurrent();
        var root = Directory.CreateTempSubdirectory();
        var allowed = root.CreateSubdirectory("Allowed0");
        var denied = root.CreateSubdirectory("Private");
        var nested = denied.CreateSubdirectory("Child");
        var deny = new FileSystemAccessRule(user.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        void SetDeny(bool enabled)
        {
            var acl = denied.GetAccessControl();
            if (enabled) acl.AddAccessRule(deny);
            else acl.RemoveAccessRuleSpecific(deny);
            denied.SetAccessControl(acl);
        }
        try
        {
            ulong RootId(DirectoryInfo d) => NtfsCallerScope.ReadListableDirectoryId(d.FullName);
            ulong r = RootId(root), a = RootId(allowed), d = RootId(denied), n = RootId(nested);
            Assert.DoesNotContain(0UL, new[] { r, a, d, n });
            var entries = new List<CompactMftEntry>();
            using var arena = new MemoryStream();
            void Add(ulong id, ulong parent, string name, uint attributes)
            {
                var utf8 = Encoding.UTF8.GetBytes(name);
                entries.Add(new() { Id = id, ParentId = parent, Attributes = attributes,
                    NameOffset = (int)arena.Position, NameByteLen = (ushort)utf8.Length });
                arena.Write(utf8);
            }
            Add(r, r, ".", 16);
            Add(a, r, allowed.Name, 16);
            Add(d, r, denied.Name, 16);
            Add(n, d, nested.Name, 16);
            Add(241, a, "allowed-record.log", 0);
            Add(242, n, "private-record.log", 0);
            Add(243, r, "reparse", 0x410);
            Add(244, 243, "redirected-record.log", 0);
            var snapshot = new CompactMftSnapshot { Root = @"X:\", VolumeId = "fixture",
                Entries = entries.ToArray(), NameArena = arena.ToArray(), ActiveCount = entries.Count };
            SetDeny(true);
            var scope = new NtfsCallerScope(user.AccessToken, root.FullName);
            scope.FilterSnapshot(snapshot, default);
            using var wire = new MemoryStream();
            using var output = new BinaryWriter(wire);
            using var ack = new BinaryReader(new MemoryStream([1]));
            NtfsBroker.SendCompactSnapshot(output, ack, snapshot);
            string bytes = Encoding.UTF8.GetString(wire.ToArray());
            Assert.Contains("allowed-record.log", bytes);
            Assert.DoesNotContain("private-record", bytes);
            Assert.DoesNotContain("redirected", bytes);
            Assert.DoesNotContain("Private", bytes);
            var change = new NtfsEntryChange { Entry = new NtfsEntry { Id = 242, ParentId = n, Name = "delta.txt" } };
            Assert.Empty(scope.FilterChanges([change], default));
            SetDeny(false);
            Assert.Single(scope.FilterChanges([change], default));
            SetDeny(true);
            Assert.Empty(scope.FilterChanges([change], default));

            // Moving a previously visible directory into a denied parent emits an immediate tombstone without journal reset.
            var movedIntoDenied = new NtfsEntryChange
            {
                Deleted = false,
                Entry = new NtfsEntry { Id = a, ParentId = d, Name = allowed.Name, Attributes = 16 }
            };
            var tombstoned = Assert.Single(scope.FilterChanges([movedIntoDenied], default));
            Assert.True(tombstoned.Deleted);
            Assert.Equal(a, tombstoned.Entry.Id);
        }
        finally
        {
            SetDeny(false);
            root.Delete(true);
        }
    }
}
