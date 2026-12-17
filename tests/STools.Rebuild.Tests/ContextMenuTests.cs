using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using STools.Features.ContextMenu;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class ContextMenuTests : IDisposable
{
    private readonly string _backups = Path.Combine(Path.GetTempPath(), "STools.Tests", "rcm-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_backups, true);
        }
        catch (Exception)
        {
        }
    }

    [Theory]
    [InlineData(@"Software\Classes\*\shell\Foo", true)]
    [InlineData(@"Software\Classes\Directory\Background\shell\Foo", true)]
    [InlineData(@"Software\Classes\*\shell\..\Foo", false)]
    [InlineData(@"Software\Classes\Directory\Other\shell\Foo", false)]
    [InlineData(@"Software\Policies\x\shell\Foo", false)]
    [InlineData(@"Software\Classes\*\shellex\ContextMenuHandlers\Foo", false)]
    public void StaticPathRules(string path, bool expected) => Assert.Equal(expected, MenuRules.IsSafeStaticPath(path));

    [Theory]
    [InlineData(@"Software\Classes\*\shellex\ContextMenuHandlers\7-Zip", true)]
    [InlineData(@"Software\Classes\Directory\Background\shellex\ContextMenuHandlers\X", true)]
    [InlineData(@"Software\Classes\CLSID\shellex\ContextMenuHandlers\X", false)]
    [InlineData(@"Software\Classes\*\shell\X", false)]
    public void HandlerPathRules(string path, bool expected) => Assert.Equal(expected, MenuRules.IsSafeHandlerPath(path));

    [Theory]
    [InlineData("上传到百度网盘(&B)", "上传到百度网盘")]
    [InlineData("&Open with Code", "Open with Code")]
    [InlineData("Save && Exit\tCtrl+S", "Save & Exit")]
    [InlineData("共享\u200B\u200B", "共享")]
    public void CleansMenuText(string raw, string expected) => Assert.Equal(expected, MenuProbe.CleanMenuText(raw));

    [Theory]
    [InlineData("YunShellExt", @"C:\Users\a\AppData\Roaming\baidu\BaiduNetdisk\YunShellExt64.dll", "", "", "百度网盘")]
    [InlineData("WPS", @"C:\Program Files (x86)\Kingsoft\WPS Office\x.dll", "Zhuhai Kingsoft Office Software Co.,Ltd", "", "WPS Office")]
    [InlineData("Foo", @"C:\Program Files\amd64\foo.dll", "Contoso", "", "Contoso")] // amd64 路径不应被误判为 AMD
    public void IdentifiesSoftware(string name, string dll, string company, string description, string expected) =>
        Assert.Equal(expected, SoftwareNotes.Describe(name, "{00000000-0000-0000-0000-000000000001}", dll, company, description).Software);

    [Fact]
    public void ProtectedVerbsStayReadOnly()
    {
        var item = new MenuItem { Path = @"Software\Classes\*\shell\open", Verb = "open" };
        var tree = new RegTree { Exists = true };
        tree.Keys[string.Empty] = new(StringComparer.Ordinal);
        tree.Keys["command"] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String("notepad.exe \"%1\"") };
        Assert.NotEmpty(MenuRules.Eligibility(item, tree));
    }

    [Fact]
    public void RejectsRecordsWithUnexpectedChanges()
    {
        var before = new RegTree { Exists = true };
        before.Keys[string.Empty] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String("Foo") };
        before.Keys["command"] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String("\"C:\\a.exe\" \"%1\"") };
        var after = MenuRules.WithMarker(before, hide: true);
        after.Keys["command"][string.Empty] = RegValue.String("\"C:\\evil.exe\""); // 篡改：命令也被改了
        var record = new MenuRecord { Kind = MenuRecordKind.ToggleMarker, Path = @"Software\Classes\*\shell\Foo", Label = "Foo", Before = before, After = after };
        Assert.Throws<InvalidOperationException>(() => MenuRules.Validate(record));
    }

    [Fact]
    public void AcceptsCaseInsensitiveCommandSubKeyAndIdempotentBackupSave()
    {
        var before = new RegTree { Exists = true };
        before.Keys[string.Empty] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String("Foo") };
        before.Keys["Command"] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String("\"C:\\a.exe\" \"%1\"") };
        Assert.Equal("\"C:\\a.exe\" \"%1\"", before.Text("command", string.Empty));
        var after = MenuRules.WithMarker(before, hide: true);
        var record = new MenuRecord { Kind = MenuRecordKind.ToggleMarker, Path = @"Software\Classes\*\shell\Foo", Label = "Foo", Before = before, After = after };
        MenuRules.Validate(record);

        var store = new BackupStore(_backups);
        store.Save(record);
        store.Save(record); // 同内容重试幂等，不再因 FileMode.CreateNew 抛错
        Assert.Single(store.LoadAll());
    }

    [Fact]
    public void OversizedMenuBackupStopsBeforeRegistryChangeAndPreservesPriorBackup()
    {
        var store = new BackupStore(_backups);
        var saved = new RegTree { Exists = true };
        saved.Keys[string.Empty] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String("Fixture") };
        var previous = new MenuRecord
        {
            Kind = MenuRecordKind.ToggleMarker, Path = @"Software\Classes\*\shell\Fixture",
            Before = saved, After = MenuRules.WithMarker(saved, true)
        };
        store.Save(previous);
        string previousPath = Assert.Single(Directory.GetFiles(_backups));
        var previousBytes = File.ReadAllBytes(previousPath);

        string fixture = $@"Software\Classes\SToolsFixture_{Guid.NewGuid():N}";
        string path = fixture + @"\shell\Sample";
        try
        {
            // Each value and tree passes MenuRules. Two copies in base64 exceed 4 MiB.
            using (var key = Registry.CurrentUser.CreateSubKey(path + @"\command"))
            {
                var value = new byte[900 * 1024];
                key.SetValue("One", value, RegistryValueKind.Binary);
                key.SetValue("Two", value, RegistryValueKind.Binary);
            }
            var before = RegTree.Snapshot(RegHive.CurrentUser, 64, path);
            var hide = new MenuRecord
            {
                Kind = MenuRecordKind.ToggleMarker, Hive = RegHive.CurrentUser, Path = path,
                Before = before, After = MenuRules.WithMarker(before, true)
            };
            MenuRules.Validate(hide);
            var error = Assert.Throws<InvalidOperationException>(() => new MenuWriter(store).Apply(hide));
            Assert.Contains("4 MiB", error.Message);
            Assert.True(RegTree.Snapshot(RegHive.CurrentUser, 64, path).SameAs(before));
            Assert.Equal(previousPath, Assert.Single(Directory.GetFiles(_backups)));
            Assert.Equal(previousBytes, File.ReadAllBytes(previousPath));
            Assert.Equal(previous.Id, Assert.Single(store.LoadAll()).Id);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(fixture, throwOnMissingSubKey: false);
        }
    }

    [Fact]
    public void BackupSaveRejectsIdThatEscapesTheBackupDirectory()
    {
        var before = new RegTree { Exists = true };
        before.Keys[string.Empty] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String("Foo") };
        before.Keys["command"] = new(StringComparer.Ordinal) { [string.Empty] = RegValue.String("\"C:\\a.exe\" \"%1\"") };
        var record = new MenuRecord
        {
            Id = "..\\outside",
            Kind = MenuRecordKind.ToggleMarker,
            Path = @"Software\Classes\*\shell\Foo",
            Label = "Foo",
            Before = before,
            After = MenuRules.WithMarker(before, hide: true)
        };
        var store = new BackupStore(_backups);
        Assert.Throws<InvalidOperationException>(() => store.Save(record));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_backups)!, "outside.json")));
        Assert.False(Directory.EnumerateFiles(Path.GetDirectoryName(_backups)!, "outside.json", SearchOption.AllDirectories).Any());
    }

    /// <summary>
    /// 真实写注册表（仅当前用户）：在“所有文件”的右键菜单里新建一项，隐藏、恢复、撤销，最后删除。
    /// 验证 KTM 事务写入、备份、冲突检测在这台 Windows 上真正可用。
    /// </summary>
    [Fact]
    public void CreateHideUndoRoundTripInCurrentUser()
    {
        var store = new BackupStore(_backups);
        var writer = new MenuWriter(store);
        var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        var create = MenuWriter.CreateRecord("*", "STools 测试项（可删除）", notepad, "\"%1\"");
        try
        {
            writer.Apply(create);
            using (var key = Registry.CurrentUser.OpenSubKey(create.Path + @"\command"))
            {
                Assert.Equal($"\"{notepad}\" \"%1\"", key?.GetValue(null));
            }

            var item = MenuScanner.Read(RegHive.CurrentUser, 64, "*", create.Path.Split('\\')[^1], create.Path, false, store.LoadAll());
            Assert.True(item.Editable, item.Reason);
            Assert.False(item.Hidden);

            // 隐藏
            var before = RegTree.Snapshot(RegHive.CurrentUser, 64, create.Path);
            var hide = new MenuRecord
            {
                Kind = MenuRecordKind.ToggleMarker, Hive = RegHive.CurrentUser, View = 64, Path = create.Path, Label = item.Title,
                Before = before, After = MenuRules.WithMarker(before, true),
            };
            writer.Apply(hide);
            Assert.True(MenuScanner.Read(RegHive.CurrentUser, 64, "*", item.Verb, create.Path, false, store.LoadAll()).Hidden);

            // 备份文件被篡改的记录会被忽略
            Assert.Equal(2, store.LoadAll().Count);
            var file = Directory.GetFiles(_backups).First();
            File.WriteAllText(file, File.ReadAllText(file).Replace("STools", "SToolz"));
            Assert.Single(store.LoadAll());
            File.Delete(file);
            store.Save(hide.Id == Path.GetFileNameWithoutExtension(file) ? hide : create);

            // 外部改动后不允许撤销
            using (var key = Registry.CurrentUser.OpenSubKey(create.Path, writable: true))
            {
                key!.SetValue("Icon", "x");
            }

            Assert.Throws<InvalidOperationException>(() => writer.Undo(hide));
            using (var key = Registry.CurrentUser.OpenSubKey(create.Path, writable: true))
            {
                key!.DeleteValue("Icon");
            }

            // 撤销隐藏、撤销新建
            writer.Undo(hide);
            Assert.False(MenuScanner.Read(RegHive.CurrentUser, 64, "*", item.Verb, create.Path, false, store.LoadAll()).Hidden);
            writer.Undo(create);
            Assert.Null(Registry.CurrentUser.OpenSubKey(create.Path));
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(create.Path, throwOnMissingSubKey: false);
        }
    }
}
