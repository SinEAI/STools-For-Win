using System.Security.Cryptography;
using System.Text;
using STools.Features.Search;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class KeyboardSearchTests : IDisposable
{
    private readonly string _state = TestEnvironment.SearchFixturePath("keyboard-search");
    public KeyboardSearchTests() => Directory.CreateDirectory(_state);
    public void Dispose() => Directory.Delete(_state, true);

    [Theory]
    [InlineData("微信", "微信", "Local", "all")]
    [InlineData("微信 ", "微信", "Local", "all")]
    [InlineData("微信AI", "微信", "Ask", "all")]
    [InlineData("微信ai", "微信", "Ask", "all")]
    [InlineData("微信　aI", "微信", "Ask", "all")]
    [InlineData("微信fy", "微信", "Translate", "all")]
    [InlineData("美国总统fy", "美国总统", "Translate", "all")]
    [InlineData("美国总统？fy", "美国总统？", "Translate", "all")]
    [InlineData("美国首都？ai", "美国首都？", "Ask", "all")]
    [InlineData("什么是 AI", "什么是 AI", "Local", "all")]
    [InlineData("什么是ai", "什么是ai", "Local", "all")]
    [InlineData("what is AI", "what is AI", "Local", "all")]
    [InlineData("最好的 AI", "最好的 AI", "Local", "all")]
    [InlineData("最好的ai", "最好的ai", "Local", "all")]
    [InlineData("openai", "openai", "Local", "all")]
    [InlineData("shanghai", "shanghai", "Local", "all")]
    [InlineData("spotify", "spotify", "Local", "all")]
    [InlineData("notify", "notify", "Local", "all")]
    [InlineData("spotify fy", "spotify", "Translate", "all")]
    [InlineData("openai ai", "openai", "Ask", "all")]
    [InlineData("  微信  fy ", "微信", "Translate", "all")]
    [InlineData("微信 翻译", "微信", "Translate", "all")]
    [InlineData("微信 AI 翻译", "微信 AI", "Translate", "all")]
    [InlineData("2026-11-27 jq", "2026-11-27", "Calculate", "all")]
    [InlineData("2026-11-27jq", "2026-11-27", "Calculate", "all")]
    [InlineData("12*8 jsq", "12*8", "Calculate", "all")]
    [InlineData("100+50 计算", "100+50", "Calculate", "all")]
    [InlineData("项目 jq", "项目 jq", "Local", "all")]
    // Everyday words must NEVER be stripped or hijacked as implicit category/action commands
    [InlineData("截图 工具", "截图 工具", "Local", "all")]
    [InlineData("设计 文件", "设计 文件", "Local", "all")]
    [InlineData("打开方式", "打开方式", "Local", "all")]
    [InlineData("查找替换", "查找替换", "Local", "all")]
    [InlineData("简历 英文", "简历 英文", "Local", "all")]
    [InlineData("合同 中文", "合同 中文", "Local", "all")]
    [InlineData("? 微信怎么备份", "微信怎么备份", "Ask", "all")]
    [InlineData("AI", "AI", "Local", "all")]
    [InlineData("fy", "fy", "Local", "all")]
    [InlineData("jq", "jq", "Local", "all")]
    [InlineData("\"微信 AI\"", "微信 AI", "Local", "all")]
    [InlineData(@"C:\文档\AI", @"C:\文档\AI", "Local", "all")]
    [InlineData("如何使用.txt", "如何使用.txt", "Local", "all")]
    [InlineData("昨天修改的报告", "报告", "Local", "files")]
    public void WholeTokensChooseTheActionAndKeepItsSubject(string raw, string subject, string action, string filter)
    {
        var intent = SearchIntent.Parse(raw, "all");
        Assert.Equal((subject, action, filter), (intent.Subject, intent.Action.ToString(), intent.Filter));
    }

    [Fact]
    public void CompositionDirectionsAndLocalQuestions()
    {
        Assert.Equal(InputAction.Local, SearchIntent.Parse("微信 AI", "all", composing: true).Action);
        Assert.Equal("en", SearchIntent.Parse("中译英 API", "all").TargetLanguage);
        Assert.Equal("zh-Hans", SearchIntent.Parse("API in chinese", "all").TargetLanguage);
        Assert.Equal(InputAction.Local, SearchIntent.Parse("回形针用英语怎么说", "all").Action);

        // Only genuine interrogative structures proactively jump ahead of weak local results;
        // plain noun phrases ("项目版本", "接口错误码", "美国首都") yield to local first and rely on empty/weak fallback!
        Assert.Equal(0, QuickSearchRouting.Placement("巴黎在哪", []));
        Assert.Equal(0, QuickSearchRouting.Placement("美国总统是谁", []));
        Assert.Equal(0, QuickSearchRouting.Placement("GPT最强模型是什么", []));
        Assert.Equal(0, QuickSearchRouting.Placement("短跑世界冠军是谁", []));
        Assert.Equal(0, QuickSearchRouting.Placement("什么是 AI", []));
        Assert.Equal(1, QuickSearchRouting.Placement("巴黎在哪", [
            new SearchResult { Name = "巴黎在哪.docx", Kind = ResultKind.File },
            new SearchResult { Name = "旅游计划.txt", Kind = ResultKind.File }
        ]));

        // Plain nouns (no question phrase/mark) NEVER hijack local files proactively!
        Assert.Equal(-1, QuickSearchRouting.Placement("项目版本", []));
        Assert.Equal(-1, QuickSearchRouting.Placement("接口错误码", []));
        Assert.Equal(-1, QuickSearchRouting.Placement("美国首都", []));
        Assert.Equal(-1, QuickSearchRouting.Placement("帮我写一份周报", []));
        Assert.Equal(-1, QuickSearchRouting.Placement("润色这段话", []));
        Assert.Equal(-1, QuickSearchRouting.Placement("微信", []));
        Assert.Equal(-1, QuickSearchRouting.Placement("美国总统名单.xlsx", []));

        // Empty-local fallback accepts meaningful terms/entities and rejects paths, filenames, numbers, and 2-3 char stubs
        Assert.True(QuickSearchRouting.CanFallbackWhenEmpty("阿斯巴甜"));
        Assert.True(QuickSearchRouting.CanFallbackWhenEmpty("ephemeral"));
        Assert.True(QuickSearchRouting.CanFallbackWhenEmpty("DeepSeek"));
        Assert.False(QuickSearchRouting.CanFallbackWhenEmpty("wx"));
        Assert.False(QuickSearchRouting.CanFallbackWhenEmpty("abc"));
        Assert.False(QuickSearchRouting.CanFallbackWhenEmpty("2026"));
        Assert.False(QuickSearchRouting.CanFallbackWhenEmpty("v0.6.0"));
        Assert.False(QuickSearchRouting.CanFallbackWhenEmpty("readme.md"));
        Assert.False(QuickSearchRouting.CanFallbackWhenEmpty(@"C:\Temp\a"));

        // Zero-prefix single foreign word translates only when zero local matches exist; tech acronyms recognized cleanly
        Assert.True(InlineTranslationRouting.TryMatch("ephemeral", hasStrongLocalMatch: false, totalLocalCount: 0, out var singleEn));
        Assert.Equal(0, singleEn.InsertIndex);
        Assert.False(InlineTranslationRouting.TryMatch("ephemeral", hasStrongLocalMatch: false, totalLocalCount: 1, out _));
        Assert.True(InlineTranslationRouting.TryMatch("ありがとう", hasStrongLocalMatch: false, totalLocalCount: 0, out var jpWord));
        Assert.Equal(0, jpWord.InsertIndex);
        Assert.True(InlineTranslationRouting.IsTechEntityOrAcronym("DeepSeek"));
        Assert.True(InlineTranslationRouting.IsTechEntityOrAcronym("GPT5"));
        Assert.True(InlineTranslationRouting.IsTechEntityOrAcronym("CUDA"));
        Assert.False(InlineTranslationRouting.IsTechEntityOrAcronym("ephemeral"));

        Assert.True(SearchIntent.Parse("上周改过的发票", "all").Date.Modified);
        Assert.True(SearchIntent.Parse("昨天打开的文件", "all").Date.Active);
    }

    [Fact]
    public async Task BothIndexesFilterByDateAndHonorExcludedPaths()
    {
        var cache = Path.Combine(_state, "catalog");
        var root = Path.Combine(_state, "files");
        var dirs = Enumerable.Range(0, 80).Select(i => Path.Combine(root, "A" + i.ToString("D2"))).ToArray();
        foreach (string dir in dirs)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "交付报告.pdf"), "");
        }
        using var engine = new SearchEngine(cache);
        await engine.InitializeAsync();
        await engine.ReindexAsync([root], [], default);
        var date = SearchIntent.Parse("昨天修改的交付报告", "all").Date;
        string dated = Path.Combine(dirs[23], "交付报告.pdf");
        File.SetLastWriteTime(dated, DateTime.Today.AddDays(-1).AddHours(12));
        Assert.Equal(dated, (await engine.SearchAsync("交付报告", "files", 1, default, false, [root], dateFilter: date)).Single().Path);

        using var compact = new CompactNtfsIndex(Path.Combine(_state, "maps"));
        var nodes = new List<NtfsEntry> { new() { Id = 5, ParentId = 5, Name = ".", Attributes = 16 } };
        for (int i = 0; i < dirs.Length; i++)
        {
            nodes.Add(new() { Id = (ulong)i + 10, ParentId = 5, Name = Path.GetFileName(dirs[i]), Attributes = 16 });
            nodes.Add(new() { Id = (ulong)i + 1000, ParentId = (ulong)i + 10, Name = "交付报告.pdf", Attributes = 32 });
        }
        await compact.ApplySnapshotAsync(new NtfsVolumeSnapshot { Root = @"Q:\", VolumeId = "fixture", JournalId = 8, NextUsn = 50, Entries = nodes }, default);
        const string excluded = @"Q:\A79";
        foreach (bool prefix in new[] { false, true })
        {
            Assert.DoesNotContain(await compact.SearchAsync("交付报告.pdf", "files", 60, default, false, [excluded], null, prefixOnly: prefix),
                row => row.Path.StartsWith(excluded, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task FullNameThenStemThenPrefixAndOpenedDatesUseActualEvidence()
    {
        var root = Directory.CreateDirectory(Path.Combine(_state, "fixtures")).FullName;
        foreach (var name in new[] { "报告", "报告.md", "报告归档.md", "报告.log" })
            File.WriteAllText(Path.Combine(root, name), "");
        using var engine = new SearchEngine(Path.Combine(_state, "catalog"));
        await engine.InitializeAsync();
        await engine.ReindexAsync([root], [], default);
        var hit = (await engine.SearchAsync("报告归档", "files", 2, default)).Single();
        engine.RecordUsage(hit);
        var ranks = await engine.SearchAsync("报告", "files", 3, default);
        Assert.Equal(new[] { "报告", "报告.md", "报告归档.md" }, ranks.Select(x => x.Name));
        var today = SearchIntent.Parse("今天打开的报告", "all").Date;
        var yesterday = SearchIntent.Parse("昨天打开的报告", "all").Date;
        Assert.Equal(hit.Id, engine.Usage.QueryRecentFiles("files", 10, false, [], [], today, "报告").Single().Id);
        Assert.Empty(engine.Usage.QueryRecentFiles("files", 10, false, [], [], yesterday, "报告"));
        Assert.Empty(engine.Usage.QueryRecentFiles("files", 10, false, [root], [], today, "报告"));
    }

    [Fact]
    public async Task LegacyMapAndJournalMigrateToOneDurableGeneration()
    {
        const string root = @"Q:\";
        string stem = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root)))[..24];
        string oldFile = Path.Combine(_state, stem + ".wsi");
        using (var writer = new BinaryWriter(File.Create(oldFile)))
        {
            void Text(string value) { var bytes = Encoding.UTF8.GetBytes(value); writer.Write(bytes.Length); writer.Write(bytes); }
            writer.Write(0x494e5357u); writer.Write(1); Text(root); Text("test-volume");
            writer.Write(1ul); writer.Write(10L); writer.Write(2L);
            writer.Write(5ul); writer.Write(5ul); writer.Write(16u); Text(".");
            writer.Write(42ul); writer.Write(5ul); writer.Write(32u); Text("原始报告.pdf");
            writer.Write(0x454e5357u);
        }
        // Reproduce the previous release's already-mapped .wsm alongside its durable .wsi.
        string generator = Path.Combine(_state, "generator");
        using (var seed = new CompactNtfsIndex(generator))
        {
            await seed.ApplySnapshotAsync(new NtfsVolumeSnapshot
            {
                Root = root, VolumeId = "test-volume", JournalId = 1, NextUsn = 10,
                Entries = [new() { Id = 5, ParentId = 5, Name = ".", Attributes = 16 },
                           new() { Id = 42, ParentId = 5, Name = "原始报告.pdf", Attributes = 32 }]
            }, default);
        }
        byte[] oldMap = File.ReadAllBytes(Directory.GetFiles(generator, "*.wsm").Single());
        int arenaEnd = checked((int)BitConverter.ToInt64(oldMap, 80) + BitConverter.ToInt32(oldMap, 44));
        Array.Resize(ref oldMap, arenaEnd + 4);
        BitConverter.GetBytes(1).CopyTo(oldMap, 4);
        BitConverter.GetBytes(new FileInfo(oldFile).Length).CopyTo(oldMap, 8);
        BitConverter.GetBytes(File.GetLastWriteTimeUtc(oldFile).Ticks).CopyTo(oldMap, 16);
        BitConverter.GetBytes(0x454e5357u).CopyTo(oldMap, arenaEnd);
        var oldMappedFile = Path.Combine(_state, stem + "." + Guid.NewGuid().ToString("N") + ".wsm");
        File.WriteAllBytes(oldMappedFile, oldMap);

        using (var index = new CompactNtfsIndex(_state))
        {
            await index.LoadAsync();
            Assert.False(File.Exists(oldMappedFile));
            Assert.Single(await index.SearchAsync("原始", "files", 5, default, false, [], null, prefixOnly: true));
            Assert.False(File.Exists(oldFile));
            await index.ApplyChangesAsync(root, "test-volume", 1, 20, [new() {Entry = new() {Id = 42, ParentId = 5, Attributes = 32, Name = "更名报告.pdf"}}], default);
        }
        using (var reloaded = new CompactNtfsIndex(_state))
        {
            await reloaded.LoadAsync();
            Assert.Empty(await reloaded.SearchAsync("原始", "files", 5, default, false, [], null, prefixOnly: true));
            Assert.Single(await reloaded.SearchAsync("更名", "files", 5, default, false, [], null, prefixOnly: true));
            Assert.Equal(20, reloaded.GetCheckpoints().Single().NextUsn);
        }
        string map = Assert.Single(Directory.GetFiles(_state, "*.wsm"));
        Assert.Single(Directory.GetFiles(_state, "*.current"));
        using (var stream = File.Open(map, FileMode.Open, FileAccess.ReadWrite))
        {
            stream.Position = stream.Length - 37;
            byte last = (byte)stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(last ^ 1));
        }
        using var damaged = new CompactNtfsIndex(_state);
        await damaged.LoadAsync();
        Assert.Empty(damaged.Roots);
        Assert.NotNull(damaged.LastWarning);
    }

    [Fact]
    public async Task CompletedFallbackCanReleaseOnlyItsOwnFastSnapshot()
    {
        using (var maps = new CompactNtfsIndex(_state))
        {
            foreach (var root in new[] { @"Q:\", @"R:\" })
                await maps.ApplySnapshotAsync(new NtfsVolumeSnapshot
                {
                    Root = root, VolumeId = "test-" + root[0], JournalId = 1, NextUsn = 2,
                    Entries = [new() { Id = 5, ParentId = 5, Name = ".", Attributes = 16 },
                               new() { Id = 42, ParentId = 5, Name = "交付单.pdf", Attributes = 32 }]
                }, default);
            await maps.ReleaseCoveredRootsAsync([@"R:\"], default);
            Assert.Equal(new[] { @"Q:\" }, maps.Roots);
            Assert.Single(Directory.GetFiles(_state, "*.wsm"));
        }
        using var restored = new CompactNtfsIndex(_state);
        await restored.LoadAsync();
        Assert.Equal(@"Q:\交付单.pdf", (await restored.SearchAsync("交付单", "files", 1, default, false, [])).Single().Path);
    }

    [Fact]
    public void DirectoryScanCommitsProgressAndResumesOnRestart()
    {
        string root = Path.Combine(_state, "docs");
        for (int i = 0; i < 110; i++)
        {
            string dir = Path.Combine(root, i.ToString("D3"));
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "报告.txt"), "");
        }
        var catalog = new DirectoryCatalog(_state);
        using var cancel = new CancellationTokenSource();
        int batches = 0;
        Assert.Throws<OperationCanceledException>(() => catalog.Scan([root], [], cancel.Token, () => { },
            (_, _) => { if (++batches == 2) cancel.Cancel(); }));
        var reopened = new DirectoryCatalog(_state);
        reopened.Load();
        Assert.True(reopened.Incomplete);
        Assert.InRange(reopened.Count, 112L, 220L);
        reopened.Scan([root], [], default, () => { }, (_, _) => { });
        Assert.True(reopened.Covers(root));
        Assert.False(reopened.Incomplete);
        Assert.Equal(221, reopened.Count);
    }

    [Fact]
    public async Task PartialLegacyDirectoryIndexKeepsRecordsAndQueuesCoverage()
    {
        const string root = @"Q:\Projects";
        using (var w = new BinaryWriter(File.Create(Path.Combine(_state, "fallback.wsi"))))
        {
            w.Write(0x31424653u); w.Write(1); w.Write(true);
            w.Write(1); w.Write(root); w.Write(0L);
            w.Write(2); w.Write(root); w.Write(@"Q:\");
            w.Write(3);
            w.Write(0); w.Write(false); w.Write("验收.md");
            w.Write(1); w.Write(true); w.Write("Projects");
            w.Write(1); w.Write(false); w.Write("不应纳入.txt");
            w.Write(0x45424653u);
        }
        using var engine = new SearchEngine(_state);
        await engine.InitializeAsync();
        Assert.True(engine.CoverageIncomplete);
        Assert.Single(await engine.SearchAsync("验收", "files", 5, default));
        Assert.Empty(await engine.SearchAsync("不应纳入", "files", 5, default));
        Assert.False(File.Exists(Path.Combine(_state, "fallback.wsi")));
        Assert.True(File.Exists(Path.Combine(_state, "fallback.sdb")));
    }

    [Fact]
    public async Task LargeAsciiResultSetsNeverThrowAndRankShallowCleanFoldersFirst()
    {
        using var compact = new CompactNtfsIndex(Path.Combine(_state, "large-ascii"));
        var cNodes = new List<NtfsEntry>
        {
            new() { Id = 5, ParentId = 5, Name = ".", Attributes = 16 },
            new() { Id = 10, ParentId = 5, Name = "Users", Attributes = 16 },
            new() { Id = 11, ParentId = 10, Name = "dev", Attributes = 16 },
            new() { Id = 12, ParentId = 11, Name = ".gemini", Attributes = 16 },
            new() { Id = 13, ParentId = 12, Name = "scratch", Attributes = 16 },
            new() { Id = 14, ParentId = 13, Name = "STools", Attributes = 16 },
            new() { Id = 20, ParentId = 11, Name = "artifacts", Attributes = 16 }
        };
        // Add 70+ deep buried STools folders and 70+ STools* files on C:\ to exceed maximum=60 and exercise fast pruning!
        for (int i = 0; i < 75; i++)
        {
            ulong runDir = 100UL + (ulong)i * 4;
            cNodes.Add(new() { Id = runDir, ParentId = 20, Name = $"run-{i:D2}", Attributes = 16 });
            cNodes.Add(new() { Id = runDir + 1, ParentId = runDir, Name = "STools", Attributes = 16 });
            cNodes.Add(new() { Id = runDir + 2, ParentId = runDir, Name = $"STools_extra_{i:D2}.txt", Attributes = 32 });
        }
        await compact.ApplySnapshotAsync(new NtfsVolumeSnapshot
        {
            Root = @"C:\", VolumeId = "vol-c", JournalId = 1, NextUsn = 10, Entries = cNodes
        }, default);

        var dNodes = new List<NtfsEntry>
        {
            new() { Id = 5, ParentId = 5, Name = ".", Attributes = 16 },
            new() { Id = 10, ParentId = 5, Name = "Work", Attributes = 16 },
            new() { Id = 11, ParentId = 10, Name = "Projects", Attributes = 16 },
            new() { Id = 12, ParentId = 11, Name = "STools", Attributes = 16 },
            new() { Id = 13, ParentId = 11, Name = "SWork", Attributes = 16 },
            new() { Id = 14, ParentId = 13, Name = "target", Attributes = 16 },
            new() { Id = 15, ParentId = 14, Name = "swork.d", Attributes = 32 },
            new() { Id = 16, ParentId = 12, Name = "unique-in-project.txt", Attributes = 32 }
        };
        for (int i = 0; i < 70; i++)
            dNodes.Add(new() { Id = 200UL + (ulong)i, ParentId = 14, Name = $"SWork_dep_{i:D2}.txt", Attributes = 32 });
        await compact.ApplySnapshotAsync(new NtfsVolumeSnapshot
        {
            Root = @"D:\", VolumeId = "vol-d", JournalId = 2, NextUsn = 20, Entries = dNodes
        }, default);

        foreach (bool prefixOnly in new[] { true, false })
        {
            var stoolsHits = await compact.SearchAsync("STools", "items", 60, default, false, [], null, prefixOnly: prefixOnly);
            Assert.NotEmpty(stoolsHits);
            Assert.Equal(@"D:\Work\Projects\STools", stoolsHits[0].Path);

            var sworkHits = await compact.SearchAsync("SWork", "items", 60, default, false, [], null, prefixOnly: prefixOnly);
            Assert.NotEmpty(sworkHits);
            Assert.Equal(@"D:\Work\Projects\SWork", sworkHits[0].Path);
        }

        // Verify OmniboxRanker also preserves shallow clean > deep demoted ordering
        var shallowKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, "STools", 0, 0, 0, isDemoted: false, path: @"D:\Work\Projects\STools");
        var deepCleanKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, "STools", 0, 0, 0, isDemoted: false, path: @"C:\Users\dev\a\b\c\STools");
        var dotDirKey = OmniboxRanker.ScoreKey(OmniboxItemKind.FileOrFolder, "STools", 0, 0, 0, isDemoted: true, path: @"C:\Users\dev\.gemini\STools");
        Assert.True(shallowKey.CompareTo(deepCleanKey) < 0);
        Assert.True(deepCleanKey.CompareTo(dotDirKey) < 0);
    }
}

public sealed class SearchTestRootTests
{
    [Fact]
    public void ExplicitTestRootIsNotTreatedAsNoise()
    {
        string root = Path.Combine(Path.GetTempPath(), "STools.SearchRoot", Guid.NewGuid().ToString("N"));
        string file = Path.Combine(root, "SinE_v060_测试文档.txt");
        string? previous = Environment.GetEnvironmentVariable("STOOLS_TEST_SEARCH_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("STOOLS_TEST_SEARCH_ROOT", root);
            Assert.True(SearchPolicy.IsNoisePath(file, ResultKind.File));
            Assert.True(SearchPolicy.IsUnderExplicitTestRoot(file));
        }
        finally
        {
            Environment.SetEnvironmentVariable("STOOLS_TEST_SEARCH_ROOT", previous);
        }
    }
}
