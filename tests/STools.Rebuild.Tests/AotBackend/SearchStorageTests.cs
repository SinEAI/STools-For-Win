using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using STools.Contracts;
using STools.Features.Search;
using Xunit;

namespace STools.Rebuild.Tests.AotBackend;

public sealed class SearchStorageTests : IDisposable
{
    private readonly string _root = TestEnvironment.SearchFixturePath("aot-search-storage");

    public SearchStorageTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ModuleAndStandaloneSettingsKeepTheirDistinctLegacyFormats()
    {
        var file = Path.Combine(_root, "standalone.json");
        const string standalone = """{"theme":"Dark","HiddenResults":[{"Name":"test","Path":"X:\\one","Kind":2}]}""";
        File.WriteAllText(file, standalone);
        var settings = AppSettings.Load(file, strict: true);
        Assert.Equal("Dark", settings.Theme);
        Assert.Equal(ResultKind.Folder, Assert.Single(settings.HiddenResults).Kind);
        settings.Save(file);
        using var saved = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal(2, saved.RootElement.GetProperty("HiddenResults")[0].GetProperty("Kind").GetInt32());

        var store = new ModuleSettingsStore("Search", _root);
        store.Save(settings, SearchModuleJson.Default.AppSettings);
        using var module = JsonDocument.Parse(File.ReadAllText(store.FilePath));
        Assert.Equal("Folder", module.RootElement.GetProperty("HiddenResults")[0].GetProperty("Kind").GetString());
        Assert.Equal(ResultKind.Folder, Assert.Single(store.Load(SearchModuleJson.Default.AppSettings).HiddenResults).Kind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MappedOrphanParentsSurviveReloadAndJournalReplay(bool outOfOrder)
    {
        const string root = @"X:\", volume = "fixture";
        using (var seed = new CompactNtfsIndex(_root))
        {
            await seed.ApplySnapshotAsync(new NtfsVolumeSnapshot
            {
                Root = root, VolumeId = volume, JournalId = 3, NextUsn = 10,
                Entries = [new() { Id = 5, ParentId = 5, Attributes = 16, Name = "." },
                    new() { Id = 11, ParentId = 61, Attributes = 32, Name = "one.txt" },
                    new() { Id = 12, ParentId = 62, Attributes = 32, Name = "two.txt" }]
            }, default);
        }
        if (outOfOrder)
        {
            // The original writer did not require a sorted orphan table. Move the two
            // packed (index, parentId) pairs and sign the otherwise identical v2 file.
            var path = Directory.GetFiles(_root, "*.wsm").Single();
            var bytes = File.ReadAllBytes(path);
            int offset = 88;
            for (int i = 0; i < 2; i++) offset += 4 + BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset));
            var pair = bytes.AsSpan(offset, 12).ToArray();
            bytes.AsSpan(offset + 12, 12).CopyTo(bytes.AsSpan(offset));
            pair.CopyTo(bytes, offset + 12);
            var signature = SHA256.HashData(bytes.AsSpan(0, bytes.Length - 36));
            signature.CopyTo(bytes, bytes.Length - 36);
            File.WriteAllBytes(path, bytes);
        }
        using (var mapped = new CompactNtfsIndex(_root))
        {
            await mapped.LoadAsync();
            Assert.Null(mapped.LastWarning);
            Assert.Empty(await mapped.SearchAsync("one.txt", "files", 10, default, false, null));
            await mapped.ApplyChangesAsync(root, volume, 3, 20, [
                new() { Entry = new() { Id = 61, ParentId = 5, Name = "First", Attributes = 16 } },
                new() { Entry = new() { Id = 62, ParentId = 5, Name = "Second", Attributes = 16 } }], default);
        }
        using var restored = new CompactNtfsIndex(_root);
        await restored.LoadAsync();
        Assert.Null(restored.LastWarning);
        Assert.Equal(20, Assert.Single(restored.GetCheckpoints()).NextUsn);
        Assert.Equal(@"X:\First\one.txt", Assert.Single(await restored.SearchAsync("one.txt", "files", 10, default, false, null)).Path);
        Assert.Equal(@"X:\Second\two.txt", Assert.Single(await restored.SearchAsync("two.txt", "files", 10, default, false, null)).Path);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
