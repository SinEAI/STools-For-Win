using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Contracts;
using STools.Features.ContextMenu;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class AotBackendComTests
{
    [Fact]
    public void TaskSchedulerSupportsReadOnlyQueriesAndUnregisteredExecDefinitions()
    {
        using var apartment = ComApartment.Enter();
        using var scheduler = ComDispatch.Create(ComDispatch.TaskScheduler);
        scheduler.Call("Connect");
        using var root = scheduler.Object("GetFolder", @"\");
        Assert.Equal(@"\", root.String("Path"));
        using var folders = root.Object("GetFolders", 0);
        if (folders.Integer("Count") > 0)
        {
            using var first = folders.Object("Item", 1);
            Assert.NotEmpty(first.String("Path"));
        }

        var missing = Assert.Throws<COMException>(() => root.Object("GetTask", "STools.Absent." + Guid.NewGuid().ToString("N")));
        Assert.Equal(unchecked((int)0x80070002), missing.HResult);

        using var definition = scheduler.Object("NewTask", 0);
        using var settings = definition.Object("Settings");
        settings.Set("Hidden", true);
        Assert.True(settings.Boolean("Hidden"));
        using var actions = definition.Object("Actions");
        using var action = actions.Object("Create", 0);
        action.Set("Path", @"C:\Example\worker.exe");
        action.Set("Arguments", @"--ntfs-worker ""$(Arg0)"" --parent-pid ""$(Arg1)""");
        using var stored = actions.Object("Item", 1);
        Assert.Equal(1, actions.Integer("Count"));
        Assert.Equal(0, stored.Integer("Type"));
        Assert.Equal(@"C:\Example\worker.exe", stored.String("Path"));
        Assert.Equal(action.String("Arguments"), stored.String("Arguments"));
    }

    [Fact]
    public void WorkerArgumentsRoundTripAsAnOrderedBstrArray()
    {
        string[] arguments = ["WinSearch.Ntfs.1234.synthetic", "1234"];
        using var apartment = ComApartment.Enter();
        using var dictionary = ComDispatch.Create(new Guid("EE09B103-97E0-11CF-978F-00A02463E06F"));
        dictionary.Call("Add", "arguments", arguments);

        // The managed x64 test host's built-in Automation binder independently decodes the SAFEARRAY.
        object reader = Marshal.GetObjectForIUnknown(dictionary.Pointer);
        try
        {
            object? stored = reader.GetType().InvokeMember("Item", System.Reflection.BindingFlags.GetProperty,
                null, reader, ["arguments"]);
            Assert.Equal(arguments, Assert.IsType<string[]>(stored));
        }
        finally { Marshal.ReleaseComObject(reader); }
    }

    [Fact]
    public void ShellLinkResolvesSyntheticTargetAndLaunchDetails()
    {
        string path = Path.Combine(Path.GetTempPath(), $"STools-Test-{Guid.NewGuid():N}.lnk");
        string target = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        try
        {
            using var apartment = ComApartment.Enter();
            using var script = ComDispatch.Create(new Guid("72C24DD5-D70A-438B-8A42-98424B88AFB8"));
            using var shortcut = script.Object("CreateShortcut", path);
            shortcut.Set("TargetPath", target);
            shortcut.Set("Arguments", "sample.txt");
            shortcut.Set("WorkingDirectory", Environment.SystemDirectory);
            shortcut.Call("Save");
            Assert.True(NativeShellLink.TryResolve(path, out var resolved, out var arguments, out var directory));
            Assert.Equal(target, resolved, ignoreCase: true);
            Assert.Equal("sample.txt", arguments);
            Assert.Equal(Environment.SystemDirectory, directory, ignoreCase: true);
            Assert.Equal(resolved, StartupInspector.ResolveShortcutTarget(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void GeneratedMenuJsonPreservesOperationBackupAndSettingsBytes()
    {
        var tree = new RegTree { Exists = true };
        tree.Keys[""] = new(StringComparer.Ordinal) { ["Example"] = RegValue.String("中文") };
        var record = new MenuRecord { Kind = MenuRecordKind.Create, Before = tree };
        var indented = new JsonSerializerOptions { WriteIndented = true };
        string legacy = JsonSerializer.Serialize(record, indented);
        Assert.Equal(legacy, JsonSerializer.Serialize(record, MenuJson.Indented.MenuRecord));
        var loaded = JsonSerializer.Deserialize(legacy, MenuJson.Default.MenuRecord);
        Assert.True(loaded!.Before.SameAs(record.Before));
        var request = new MenuOperations.Request(record, false);
        Assert.Equal(JsonSerializer.SerializeToUtf8Bytes(request), JsonSerializer.SerializeToUtf8Bytes(request, MenuJson.Default.Request));

        List<StartupBackupRecord> backups = [new("id", "Example", StartupSourceKind.RegistryCurrentUser, "key", "app", DateTimeOffset.UnixEpoch)];
        var settings = new JsonSerializerOptions { WriteIndented = true, IncludeFields = true, Converters = { new JsonStringEnumConverter() } };
        string previous = JsonSerializer.Serialize(backups, settings);
        Assert.Equal(previous, JsonSerializer.Serialize(backups, StartupJson.Default.ListStartupBackupRecord));
        Assert.Equal(backups, JsonSerializer.Deserialize(previous, StartupJson.Default.ListStartupBackupRecord));
    }
}
