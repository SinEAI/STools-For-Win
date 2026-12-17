using System;
using System.IO;
using STools.Contracts;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "STools.Tests", Guid.NewGuid().ToString("N"));
    private ModuleSettingsStore Store => new("Sample", _directory);

    [Fact]
    public void SavesToNewDirectoryAndReadsBackSettings()
    {
        var store = Store;
        Assert.True(store.TrySave(new Sample { Value = "你好 STools" }));
        Assert.Equal("你好 STools", store.Load<Sample>().Value);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void FailedReplacementPreservesOldSettingsAndNotifiesCaller()
    {
        var store = Store;
        Assert.True(store.TrySave(new Sample { Value = "原设置" }));
        string? error = null;
        store.SaveFailed += message => error = message;
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.False(store.TrySave(new Sample { Value = "未保存的设置" }));
        }
        Assert.NotNull(error);
        Assert.Equal("原设置", store.Load<Sample>().Value);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void SerializationFailureDoesNotOverwriteExistingFile()
    {
        var store = Store;
        Assert.True(store.TrySave(new Sample { Value = "原设置" }));
        var circular = new Circular();
        circular.Child = circular;
        Assert.False(store.TrySave(circular));
        Assert.Equal("原设置", store.Load<Sample>().Value);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void CorruptSettingsReturnDefaultsWithoutErasingTheFile()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Store.FilePath, "{broken");
        Assert.Equal("默认值", Store.Load<Sample>().Value);
        Assert.Equal("{broken", File.ReadAllText(Store.FilePath));
    }

    [Fact]
    public void SharedReadSucceedsWhileAnotherHandleHoldsReadWriteShare()
    {
        var store = Store;
        Assert.True(store.TrySave(new Sample { Value = "共享读取" }));
        using (new FileStream(store.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            Assert.Equal("共享读取", store.Load<Sample>().Value);
        }
    }

    [Fact]
    public void ResetPreservesEachOriginalAndDoesNotFallBackToUnprotectedOverwrite()
    {
        var store = Store;
        var type = FixtureJson.Default.SettingsFixture;
        Directory.CreateDirectory(_directory);
        File.WriteAllText(store.FilePath, "original");
        var first = store.BackupCurrentFile();
        File.WriteAllText(store.FilePath, "changed");
        var second = store.BackupCurrentFile();
        Assert.NotEqual(first, second);
        Assert.Equal("original", File.ReadAllText(first!));
        Assert.Equal("changed", File.ReadAllText(second!));

        File.WriteAllBytes(store.FilePath, [0x80, 0xff]);
        using (File.OpenRead(store.FilePath))
            Assert.False(store.TrySaveWithBackup(new SettingsFixture(), type));
        Assert.Equal(new byte[] { 0x80, 0xff }, File.ReadAllBytes(store.FilePath));
        Assert.True(store.TrySaveWithBackup(new SettingsFixture { Field = 42 }, type));
        Assert.Equal(42, store.Load(type).Field);
        var backup = Assert.Single(Directory.GetFiles(_directory, "*.bak"), path => path != first && path != second);
        Assert.Equal(new byte[] { 0x80, 0xff }, File.ReadAllBytes(backup));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void ResetCreatesFreshSettingsWhenOriginalFileWasAlreadyRemoved()
    {
        var store = Store;
        var type = FixtureJson.Default.SettingsFixture;
        Assert.False(File.Exists(store.FilePath));
        Assert.True(store.TrySaveWithBackup(new SettingsFixture { Field = 7 }, type));
        Assert.Equal(7, store.Load(type).Field);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
        Assert.Empty(Directory.GetFiles(_directory, "*.bak"));
    }

    [Fact]
    public void BackupCurrentFileCopiesExistingFileAndReturnsNullWhenMissing()
    {
        var store = Store;
        Assert.Null(store.BackupCurrentFile());
        Directory.CreateDirectory(_directory);
        File.WriteAllText(store.FilePath, "{broken");
        string? backup = store.BackupCurrentFile("corrupt");
        Assert.NotNull(backup);
        Assert.True(File.Exists(backup));
        Assert.Equal("{broken", File.ReadAllText(backup!));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    public sealed class Sample
    {
        public string Value { get; set; } = "默认值";
    }

    public sealed class Circular
    {
        public Circular? Child { get; set; }
    }
}
