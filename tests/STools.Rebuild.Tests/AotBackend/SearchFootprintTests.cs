using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using STools.Features.Search;
using Xunit;
using Xunit.Abstractions;

namespace STools.Rebuild.Tests.AotBackend;

// Run this test in its own Release testhost to compare process-wide collected heap sizes.
// The latency distribution includes thread-pool scheduling. Only result order is a test invariant.
public sealed class SearchFootprintTests(ITestOutputHelper output) : IDisposable
{
    private readonly string _root = TestEnvironment.SearchFixturePath("aot-search-footprint");

    [Fact]
    public async Task LoadedCatalogsPreserveQueryOrderAcrossRepresentativeWorkloads()
    {
        var state = Path.Combine(_root, "state");
        var maps = Path.Combine(state, "maps");
        await Seed(state, maps);
        using var index = new CompactNtfsIndex(maps);
        using var engine = new SearchEngine(state);
        await index.LoadAsync();
        await engine.InitializeAsync();
        Assert.Equal(100002, index.Count);
        Assert.Equal(1000, engine.UsageSnapshot.Count);
        output.WriteLine($"Loaded managed bytes {CollectedBytes():N0}");

        await Measure("Mapped prefix", () => index.SearchAsync("item-04565", "files", 20, default, false, null, null, prefixOnly: true),
            "1BB82B868CC09457");
        await Measure("Mapped substring", () => index.SearchAsync("item-045650", "files", 20, default, false, null),
            "E8DECA80377F1C15");
        await Measure("Mapped path", () => index.SearchAsync(@"X:\Projects\item-045650", "files", 20, default, false, null),
            "E8DECA80377F1C15");
        await Measure("Mapped pinyin", () => index.SearchAsync("cqyh", "files", 20, default, false, null, null, allowFilePinyin: true),
            "860767FE52D50660");
        await Measure("Application", () => engine.SearchAsync("cscx0750", "apps", 20, default),
            "BEA0ABF2750A3E28");
        var fallback = await Measure("Directory fallback", () => engine.SearchAsync("doc-177", "files", 20, default, true), null);
        Assert.Equal(Path.Combine(_root, "fallback", "doc-177.txt"), Assert.Single(fallback).Path);
        await Task.Delay(1000);
        output.WriteLine($"Idle managed bytes {CollectedBytes():N0}");
        GC.KeepAlive(engine);
        GC.KeepAlive(index);
    }

    private async Task<List<SearchResult>> Measure(string label, Func<Task<List<SearchResult>>> search, string? expectedDigest)
    {
        for (int i = 0; i < 100; i++) await search();
        var samples = new double[100];
        List<SearchResult> results = [];
        for (int i = 0; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            results = await search();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(samples);
        output.WriteLine($"{label}  P50 {samples[49]:F3} ms  P95 {samples[94]:F3} ms  max {samples[^1]:F3} ms");
        if (expectedDigest != null)
        {
            // These ordered result IDs were recorded against the pre-AOT implementation.
            var ids = Encoding.UTF8.GetBytes(string.Join("\n", results.Select(x => x.Id)));
            Assert.Equal(expectedDigest, Convert.ToHexString(SHA256.HashData(ids))[..16]);
        }
        return results;
    }

    private static long CollectedBytes()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        return GC.GetTotalMemory(true);
    }

    private async Task Seed(string state, string maps)
    {
        Directory.CreateDirectory(state);
        var nodes = new List<NtfsEntry>(100002)
        {
            new() { Id = 5, ParentId = 5, Name = ".", Attributes = 16 },
            new() { Id = 6, ParentId = 5, Name = "Projects", Attributes = 16 }
        };
        for (int i = 0; i < 100000; i++)
        {
            nodes.Add(new NtfsEntry
            {
                Id = (ulong)i + 10,
                ParentId = i % 97 == 0 ? (ulong)i + 1000000 : 6,
                Name = i % 500 == 77 ? $"重庆银行-{i:D6}.pdf" : $"item-{i:D6}.txt",
                Attributes = 32
            });
        }
        using (var seed = new CompactNtfsIndex(maps))
            await seed.ApplySnapshotAsync(new NtfsVolumeSnapshot
            {
                Root = @"X:\", VolumeId = "fixture", JournalId = 1, NextUsn = 20, Entries = nodes
            }, default);

        File.WriteAllText(Path.Combine(state, "apps.json"), JsonSerializer.Serialize(new
        {
            SchemaVersion = 2,
            Apps = Enumerable.Range(0, 800).Select(i => new
            {
                Name = i % 2 == 0 ? $"测试程序{i:D4}" : $"Sample Tool {i:D4}",
                Path = $@"X:\Tools\Sample{i:D4}.lnk", TargetStem = $"sample{i:D4}"
            })
        }));
        File.WriteAllText(Path.Combine(state, "usage.json"), JsonSerializer.Serialize(new
        {
            SchemaVersion = 1,
            Records = Enumerable.Range(0, 1000).Select(i => new
            {
                Id = $@"1:X:\PROJECTS\ITEM-{i:D6}.TXT", Name = $"item-{i:D6}.txt",
                Path = $@"X:\Projects\item-{i:D6}.txt", Kind = 1, Count = 2, LastOpen = (long)i + 1
            })
        }));
        var fallback = Path.Combine(_root, "fallback");
        Directory.CreateDirectory(fallback);
        for (int i = 0; i < 256; i++) File.WriteAllText(Path.Combine(fallback, $"doc-{i:D3}.txt"), "");
        using var engine = new SearchEngine(state);
        await engine.InitializeAsync();
        await engine.ReindexAsync([fallback], null, default);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
