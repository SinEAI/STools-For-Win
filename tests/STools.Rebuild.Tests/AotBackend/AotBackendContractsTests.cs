using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Contracts;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class AotBackendContractsTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("", "STools.Test.v1")]
    [InlineData("00FF0080E38182", "")]
    [InlineData("00FF0080E38182", "用途 v1")]
    public void NativeAndFrameworkDpapiReadEachOthersBlobs(string hex, string purpose)
    {
        var bytes = Convert.FromHexString(hex);
        var entropy = Encoding.UTF8.GetBytes(purpose);
        var legacy = ProtectedData.Protect(bytes, entropy, DataProtectionScope.CurrentUser);
        Assert.Equal(bytes, SecretVault.UnprotectBytes(Convert.ToBase64String(legacy), purpose));

        string current = SecretVault.ProtectBytes(bytes, purpose);
        Assert.Equal(bytes, ProtectedData.Unprotect(Convert.FromBase64String(current), entropy, DataProtectionScope.CurrentUser));
        Assert.Null(SecretVault.UnprotectBytes(current, purpose + "!"));
        Assert.Null(SecretVault.UnprotectBytes("%%%", purpose));
    }

    [Fact]
    public void GeneratedSettingsPreserveLegacyBytesAndFailureSemantics()
    {
        var directory = Directory.CreateTempSubdirectory("STools-AotSettings-");
        try
        {
            var store = new ModuleSettingsStore("fixture", directory.FullName);
            var metadata = FixtureJson.Default.SettingsFixture;
            Assert.Equal(SettingsReadStatus.Missing, store.Read(out var missing, metadata));
            Assert.Equal(1, missing.Field);
            var sample = new SettingsFixture { Mode = FixtureMode.Second, Field = 12, Text = "<值>" };
            store.Save(sample);
            var previous = File.ReadAllBytes(store.FilePath);
            var restored = store.Load(metadata);
            Assert.Equal(sample.Mode, restored.Mode);
            Assert.Equal(sample.Field, restored.Field);
            Assert.Equal(sample.Text, restored.Text);
            Assert.True(store.TrySave(restored, metadata));
            Assert.Equal(previous, File.ReadAllBytes(store.FilePath));
            Assert.Equal(sample.Field, store.Load<SettingsFixture>().Field);

            File.WriteAllText(store.FilePath, """{"Mode":1,"Field":45}""", Encoding.Unicode);
            Assert.Equal(FixtureMode.Second, store.Load(metadata).Mode);
            File.WriteAllText(store.FilePath, "{broken");
            Assert.Equal(SettingsReadStatus.Failed, store.Read(out _, metadata, copyCorruptFile: false));
            Assert.Empty(directory.GetFiles("*.bak"));
            Assert.Equal("{broken", File.ReadAllText(store.FilePath));

            store.Save(sample, metadata);
            string? error = null;
            store.SaveFailed += reason => error = reason;
            using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.False(store.TrySave(new SettingsFixture(), metadata));
            Assert.NotNull(error);
            Assert.Equal(previous, File.ReadAllBytes(store.FilePath));
            Assert.Empty(directory.GetFiles("*.tmp"));
        }
        finally { directory.Delete(recursive: true); }
    }
}

internal enum FixtureMode { First, Second }
internal sealed class SettingsFixture
{
    public int Field = 1;
    public FixtureMode Mode { get; set; }
    public string Text { get; set; } = "";
}

[JsonSourceGenerationOptions(WriteIndented = true, IncludeFields = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(SettingsFixture))]
internal partial class FixtureJson : JsonSerializerContext;
