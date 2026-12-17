using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using STools.Application;
using STools.Contracts;
using STools.Features.ContextMenu;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class SystemManageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "STools.SystemManageTests", Guid.NewGuid().ToString("N"));
    private readonly string _testRunValueName = "STools_UnitTest_TempStartup_" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public void ManagementModuleIsStatelessAndDoesNotPersistEnableSwitch()
    {
        using var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root);
        var module = new ContextMenuModule();
        controller.Register(module);

        Assert.Equal(ToolCategory.Management, module.Category);
        Assert.True(module.IsEnabled);
        Assert.DoesNotContain(module.Key, controller.Settings.EnabledModules.Keys);
    }

    [Fact]
    public void StartupInspectorReversiblyDisablesAndRestoresCurrentUserRunEntryViaStartupApproved()
    {
        const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string approvedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
        const string cmd = "\"C:\\Windows\\notepad.exe\" --stools-test";

        using (var key = Registry.CurrentUser.CreateSubKey(runKeyPath, writable: true)!)
        {
            key.SetValue(_testRunValueName, cmd, RegistryValueKind.String);
        }

        var inspector = new StartupInspector(_root);
        var initial = inspector.Scan(includeMicrosoftTasks: false);
        var entry = Assert.Single(initial, x => x.Name == _testRunValueName);
        Assert.True(entry.Enabled);
        Assert.True(entry.CanToggleWithoutAdmin);
        Assert.False(entry.IsMissingTarget);

        // Disable -> Run value remains intact (resisting self-healing apps), StartupApproved marks odd disabled byte (0x03)
        inspector.SetEnabled(entry, enable: false);
        using (var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: false)!)
        {
            Assert.Equal(cmd, key.GetValue(_testRunValueName));
        }
        using (var approved = Registry.CurrentUser.OpenSubKey(approvedKeyPath, writable: false)!)
        {
            var raw = Assert.IsType<byte[]>(approved.GetValue(_testRunValueName));
            Assert.True(raw.Length >= 12);
            Assert.Equal(1, raw[0] & 1);
        }
        var afterDisable = Assert.Single(inspector.Scan(includeMicrosoftTasks: false), x => x.Name == _testRunValueName);
        Assert.False(afterDisable.Enabled);

        // Re-enable -> StartupApproved flips back to even enabled byte (0x02)
        inspector.SetEnabled(afterDisable, enable: true);
        using (var approved = Registry.CurrentUser.OpenSubKey(approvedKeyPath, writable: false)!)
        {
            var raw = Assert.IsType<byte[]>(approved.GetValue(_testRunValueName));
            Assert.Equal(0, raw[0] & 1);
        }
        var afterRestore = Assert.Single(inspector.Scan(includeMicrosoftTasks: false), x => x.Name == _testRunValueName);
        Assert.True(afterRestore.Enabled);
    }

    [Fact]
    public void RegeneratedStartupEntryIsNotOverwrittenByAnOlderDisabledCommand()
    {
        var inspector = new StartupInspector(_root);
        var store = new ModuleSettingsStore("startup-backups", Path.Combine(_root, "SystemManage"));
        var old = new StartupBackupRecord($@"RegistryCurrentUser:HKCU\{StartupInspector.RunSubKey}\{_testRunValueName}",
            _testRunValueName, StartupSourceKind.RegistryCurrentUser, StartupInspector.RunSubKey,
            "synthetic-old.exe", DateTimeOffset.UnixEpoch);
        Assert.True(store.TrySave([old], StartupJson.Default.ListStartupBackupRecord));
        var staleRow = Assert.Single(inspector.Scan(), x => x.Name == _testRunValueName);
        Assert.Equal(old, staleRow.LegacyBackup);

        using var key = Registry.CurrentUser.CreateSubKey(StartupInspector.RunSubKey, writable: true);
        const string updated = "synthetic-new.exe";
        key.SetValue(_testRunValueName, updated);
        Assert.Throws<IOException>(() => inspector.SetEnabled(staleRow, true));
        var liveRow = Assert.Single(inspector.Scan(), x => x.Name == _testRunValueName);
        Assert.Null(liveRow.LegacyBackup);
        inspector.SetEnabled(liveRow, true);
        Assert.Equal(updated, key.GetValue(_testRunValueName));
        Assert.Equal(old, Assert.Single(inspector.LoadBackups()));

        key.DeleteValue(_testRunValueName);
        inspector.SetEnabled(staleRow, true);
        Assert.Equal(old.OriginalCommandOrFile, key.GetValue(_testRunValueName));
        Assert.Empty(inspector.LoadBackups());
    }

    [Fact]
    public void InvalidLegacyRecordsDoNotOfferToMoveUnrelatedFiles()
    {
        var inspector = new StartupInspector(_root);
        var store = new ModuleSettingsStore("startup-backups", Path.Combine(_root, "SystemManage"));
        var target = Path.Combine(_root, "unrelated.txt");
        var source = Path.Combine(_root, "SystemManage", "DisabledStartupShortcuts", "old.txt");
        var record = new StartupBackupRecord($"StartupFolderUser:{target}", "unrelated",
            StartupSourceKind.StartupFolderUser, target, source, DateTimeOffset.UnixEpoch);
        Assert.True(store.TrySave([null!, record], StartupJson.Default.ListStartupBackupRecord));
        Assert.Empty(inspector.LoadBackups());
    }

    [Fact]
    public void MenuRulesAllowsToggleOnModernSubCommandsAndExplorerCommandHandlerWhileBlockingProtectedAndProgrammatic()
    {
        static RegValue RegSz(string text) => new(RegistryNative.REG_SZ, Encoding.Unicode.GetBytes(text + "\0"));

        // 1. Cascading SubCommands static menu (like WinRAR / VS Code / Terminal) -> eligible & validatable for ToggleMarker
        var cascading = new RegTree { Exists = true };
        cascading.Keys[""] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["MUIVerb"] = RegSz("Modern Cascade"),
            ["SubCommands"] = RegSz("")
        };
        cascading.Keys["shell\\item1\\command"] = new(StringComparer.OrdinalIgnoreCase)
        {
            [""] = RegSz("\"C:\\Tools\\app.exe\" \"%1\"")
        };
        var cascadingItem = new MenuItem
        {
            Hive = RegHive.LocalMachine,
            View = 64,
            Scope = "Directory",
            Verb = "ModernAppMenu",
            Path = @"Software\Classes\Directory\shell\ModernAppMenu",
            Title = "Modern Cascade"
        };
        Assert.Equal(string.Empty, MenuRules.Eligibility(cascadingItem, cascading));

        var record = new MenuRecord
        {
            Kind = MenuRecordKind.ToggleMarker,
            Hive = RegHive.LocalMachine,
            View = 64,
            Path = cascadingItem.Path,
            Label = cascadingItem.Title,
            Before = cascading,
            After = MenuRules.WithMarker(cascading, hide: true)
        };
        MenuRules.Validate(record);

        // 2. ExplorerCommandHandler static menu -> eligible for ToggleMarker
        var modernHandler = new RegTree { Exists = true };
        modernHandler.Keys[""] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["MUIVerb"] = RegSz("Explorer Command"),
            ["ExplorerCommandHandler"] = RegSz("{11111111-2222-3333-4444-555555555555}")
        };
        Assert.Equal(string.Empty, MenuRules.Eligibility(cascadingItem, modernHandler));

        // 3. ProgrammaticAccessOnly -> blocked
        var progOnly = new RegTree { Exists = true };
        progOnly.Keys[""] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ProgrammaticAccessOnly"] = RegSz("")
        };
        Assert.NotEmpty(MenuRules.Eligibility(cascadingItem, progOnly));

        // 4. Protected verb ("open") -> blocked
        var protectedItem = new MenuItem
        {
            Hive = RegHive.LocalMachine,
            View = 64,
            Scope = "*",
            Verb = "open",
            Path = @"Software\Classes\*\shell\open",
            Title = "Open"
        };
        Assert.NotEmpty(MenuRules.Eligibility(protectedItem, cascading));
    }

    [Fact]
    public void SystemOperationsAllowlistBlocksUnsafeTargetsAndAcceptsValidOnes()
    {
        // Valid requests pass
        SystemOperations.ValidateRequest(new SystemOpRequest(
            SystemOpKind.ToggleStartupApproved,
            StartupInspector.ApprovedRunSubKey,
            "ThirdPartyApp",
            Enable: false));
        SystemOperations.ValidateRequest(new SystemOpRequest(
            SystemOpKind.ToggleScheduledTask,
            @"\Vendor\AutoUpdate",
            Enable: false));
        SystemOperations.ValidateRequest(new SystemOpRequest(
            SystemOpKind.ToggleServiceStartType,
            "Bonjour Service",
            Enable: false));
        SystemOperations.ValidateRequest(new SystemOpRequest(
            SystemOpKind.TerminateProcess,
            "popup.exe",
            ProcessId: 12345,
            ProcessStartTimeFileTime: 1));

        // Invalid / dangerous targets rejected
        Assert.Throws<InvalidOperationException>(() => SystemOperations.ValidateRequest(
            new SystemOpRequest(SystemOpKind.ToggleStartupApproved, @"Software\Evil\Key", "Val", false)));
        Assert.Throws<InvalidOperationException>(() => SystemOperations.ValidateRequest(
            new SystemOpRequest(SystemOpKind.ToggleScheduledTask, @"\Microsoft\Windows\UpdateOrchestrator\Schedule Scan", Enable: false)));
        Assert.Throws<InvalidOperationException>(() => SystemOperations.ValidateRequest(
            new SystemOpRequest(SystemOpKind.ToggleScheduledTask, @"\..\Microsoft\Windows\Foo", Enable: false)));
        Assert.Throws<InvalidOperationException>(() => SystemOperations.ValidateRequest(
            new SystemOpRequest(SystemOpKind.ToggleServiceStartType, @"bad\name", Enable: false)));
        Assert.Throws<InvalidOperationException>(() => SystemOperations.ValidateRequest(
            new SystemOpRequest(SystemOpKind.TerminateProcess, "System", ProcessId: 4)));
        Assert.Throws<InvalidOperationException>(() => SystemOperations.ValidateRequest(
            new SystemOpRequest(SystemOpKind.TerminateProcess, "popup.exe", ProcessId: 12345)));
    }

    [Fact]
    public void StartupInspectorServiceFilterAndTriggerSummaryWorkSafely()
    {
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        Assert.False(StartupInspector.IsSafeThirdPartyServiceBinary($"\"{Path.Combine(winDir, "System32", "svchost.exe")}\" -k netsvcs", out _, out _, out _));
        Assert.False(StartupInspector.IsSafeThirdPartyServiceBinary(Path.Combine(winDir, "notepad.exe"), out _, out _, out _));

        // Non-existent third-party binary under Program Files is marked missing & allowed (zombie cleanup visibility)
        Assert.True(StartupInspector.IsSafeThirdPartyServiceBinary(@"C:\NonExistentVendor_SToolsTest\ghost.exe --svc", out _, out _, out bool missing));
        Assert.True(missing);
        Assert.True(StartupInspector.IsFileDefinitelyMissing(@"C:\NonExistentVendor_SToolsTest\ghost.exe"));
        Assert.False(StartupInspector.IsFileDefinitelyMissing(Path.Combine(winDir, "notepad.exe")));

        // XML trigger summaries
        Assert.Equal("开机启动 / 登录时", StartupInspector.ExtractTaskTriggerSummary("<Triggers><BootTrigger/><LogonTrigger/></Triggers>"));
        Assert.Equal("定时运行", StartupInspector.ExtractTaskTriggerSummary("<Triggers><CalendarTrigger/></Triggers>"));
        Assert.Equal("后台触发", StartupInspector.ExtractTaskTriggerSummary(""));
    }

    [Fact]
    public void Win11ContextMenuIsReadSafe()
    {
        _ = Win11ContextMenu.IsWindows11;
        _ = Win11ContextMenu.IsClassicEnabled();
    }

    [Fact]
    public void FileLocksmithSendToRecycleBinRemovesTempFileAndBlocksDriveRoot()
    {
        Directory.CreateDirectory(_root);
        var tempFile = Path.Combine(_root, "recycle-sample.txt");
        File.WriteAllText(tempFile, "hello");
        Assert.True(File.Exists(tempFile));

        FileLocksmith.SendToRecycleBin(tempFile);
        Assert.False(File.Exists(tempFile));

        Assert.Throws<InvalidOperationException>(() => FileLocksmith.SendToRecycleBin(@"C:\"));
    }

    [Fact]
    public async Task LocksmithScansAndRecyclesTheSameLiteralPercentName()
    {
        Directory.CreateDirectory(_root);
        string variable = "STOOLS_LOCK_" + Guid.NewGuid().ToString("N");
        string literal = Path.Combine(_root, $"%{variable}%.txt");
        string other = Path.Combine(_root, "unrelated.txt");
        Environment.SetEnvironmentVariable(variable, "unrelated");
        try
        {
            File.WriteAllText(literal, "selected");
            File.WriteAllText(other, "keep");
            var scan = await FileLocksmith.FindLockingProcessesDetailedAsync($"\"{literal}\"");
            Assert.Equal(literal, scan.TargetPath);
            Assert.False(scan.IsDirectory);
            FileLocksmith.SendToRecycleBin(scan.TargetPath);
            Assert.False(File.Exists(literal));
            Assert.Equal("keep", File.ReadAllText(other));

            // A disappearing target must not redirect a subsequent attempt to its expanded sibling.
            Assert.Throws<FileNotFoundException>(() => FileLocksmith.SendToRecycleBin(scan.TargetPath));
            Assert.Equal("keep", File.ReadAllText(other));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public void LocksmithExpandsOnlyTheLeadingDirectoryAndRejectsUnsafeRecyclePaths()
    {
        string variable = "STOOLS_ROOT_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, _root);
        try
        {
            Assert.Equal(Path.Combine(_root, "%TEMP%.txt"),
                FileLocksmith.ResolveTargetPath($"%{variable}%\\%TEMP%.txt"));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }

        Assert.Throws<ArgumentException>(() => FileLocksmith.SendToRecycleBin("relative.txt"));
        Assert.Throws<InvalidOperationException>(() => FileLocksmith.SendToRecycleBin(@"\\server.invalid\share\x.txt"));
        Assert.Throws<InvalidOperationException>(() => FileLocksmith.SendToRecycleBin(@"\\?\C:\fixture.txt"));
    }

    [Fact]
    public async Task FileLocksmithDetectsExternalProcessLockingFileViaRestartManager()
    {
        Directory.CreateDirectory(_root);
        var lockedFile = Path.Combine(_root, "locked-sample.dat");
        File.WriteAllText(lockedFile, "lock-test");

        var escaped = lockedFile.Replace("'", "''");
        var script = $"$f = [IO.File]::Open('{escaped}', 'Open', 'ReadWrite', 'None'); [Console]::Out.WriteLine('LOCKED'); [Console]::Out.Flush(); Start-Sleep -Seconds 30";

        using var holder = new Process
        {
            StartInfo = new ProcessStartInfo("powershell.exe")
            {
                Arguments = $"-NoLogo -NoProfile -NonInteractive -Command \"{script}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            }
        };
        holder.Start();
        try
        {
            var readyLine = await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("LOCKED", readyLine);

            var lockers = await FileLocksmith.FindLockingProcessesAsync(lockedFile);
            Assert.Contains(lockers, p => p.ProcessId == holder.Id && !p.IsCriticalSystemProcess);

            // Also verify directory breadth-first lock scan discovers the locked file inside _root
            var dirScan = await FileLocksmith.FindLockingProcessesDetailedAsync(_root);
            Assert.Contains(dirScan.Processes, p => p.ProcessId == holder.Id);
            Assert.True(dirScan.ScannedFileCount >= 1);
        }
        finally
        {
            try { if (!holder.HasExited) holder.Kill(entireProcessTree: true); } catch { }
        }
    }

    [Fact]
    public async Task FileLocksmithDetectsProcessCurrentWorkingDirectoryAndDirectoryWatcherOnEmptyFolders()
    {
        // 1. Empty folder held ONLY as Current Working Directory (CWD) by a terminal process (0 files -> Restart Manager blind spot)
        var emptyCwdDir = Path.Combine(_root, "empty-cwd-folder");
        Directory.CreateDirectory(emptyCwdDir);

        using var cwdHolder = new Process
        {
            StartInfo = new ProcessStartInfo("cmd.exe")
            {
                Arguments = "/c echo CWD_READY & ping -n 31 127.0.0.1 >nul",
                WorkingDirectory = emptyCwdDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            }
        };
        cwdHolder.Start();
        try
        {
            var line = await cwdHolder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("CWD_READY", line?.Trim());

            var cwdScan = await FileLocksmith.FindLockingProcessesDetailedAsync(emptyCwdDir);
            Assert.Equal(0, cwdScan.ScannedFileCount);
            Assert.Contains(cwdScan.Processes, p => p.ProcessId == cwdHolder.Id && !p.IsCriticalSystemProcess);
        }
        finally
        {
            try { if (!cwdHolder.HasExited) cwdHolder.Kill(entireProcessTree: true); } catch { }
        }

        // 2. Empty folder held ONLY via FileSystemWatcher directory handle while process CWD is elsewhere
        var emptyWatchDir = Path.Combine(_root, "empty-watcher-folder");
        Directory.CreateDirectory(emptyWatchDir);
        var escapedWatch = emptyWatchDir.Replace("'", "''");
        var escapedTemp = Path.GetTempPath().TrimEnd('\\').Replace("'", "''");
        var watchScript = $"Set-Location -LiteralPath '{escapedTemp}'; $w = [IO.FileSystemWatcher]::new('{escapedWatch}'); $w.EnableRaisingEvents = $true; [Console]::Out.WriteLine('WATCH_READY'); [Console]::Out.Flush(); Start-Sleep -Seconds 30; $w.Dispose()";

        using var watchHolder = new Process
        {
            StartInfo = new ProcessStartInfo("powershell.exe")
            {
                Arguments = $"-NoLogo -NoProfile -NonInteractive -Command \"{watchScript}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            }
        };
        watchHolder.Start();
        try
        {
            var line = await watchHolder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("WATCH_READY", line);

            var watchScan = await FileLocksmith.FindLockingProcessesDetailedAsync(emptyWatchDir);
            Assert.Equal(0, watchScan.ScannedFileCount);
            Assert.Contains(watchScan.Processes, p => p.ProcessId == watchHolder.Id && !p.IsCriticalSystemProcess);
        }
        finally
        {
            try { if (!watchHolder.HasExited) watchHolder.Kill(entireProcessTree: true); } catch { }
        }
    }

    [Fact]
    public void StartupInspectorScansAndTogglesPackagedStartupTasksWhileFilteringGhostsAndPolicyLocks()
    {
        Assert.Equal("5319275A.WhatsAppDesktop_cv1g1gvanyjgm",
            StartupInspector.PackageFamilyNameFromFullName("5319275A.WhatsAppDesktop_2.2646.103.0_x64__cv1g1gvanyjgm"));
        Assert.Equal("Claude_pzs8sxrjxfjjc",
            StartupInspector.PackageFamilyNameFromFullName("Claude_5.11492.5.0_x64__pzs8sxrjxfjjc"));

        string regBase = @"Software\STools_UnitTest_AppModel_" + Guid.NewGuid().ToString("N")[..10];
        string sysAppSub = regBase + @"\SystemAppData";
        string repoSub = regBase + @"\Repository\Packages";

        string pkgDir = Path.Combine(_root, "MockWindowsAppPkg");
        Directory.CreateDirectory(Path.Combine(pkgDir, "app"));
        string exeFile = Path.Combine(pkgDir, "app", "DemoChat.exe");
        File.WriteAllText(exeFile, "MZ");
        File.WriteAllText(Path.Combine(pkgDir, "AppxManifest.xml"), """
            <?xml version="1.0" encoding="utf-8"?>
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                     xmlns:uap5="http://schemas.microsoft.com/appx/manifest/uap/windows10/5">
              <Properties>
                <DisplayName>DemoChat Desktop</DisplayName>
                <PublisherDisplayName>SinE Labs</PublisherDisplayName>
              </Properties>
              <Applications>
                <Application Id="App" Executable="app\DemoChat.exe">
                  <Extensions>
                    <uap5:Extension Category="windows.startupTask">
                      <uap5:StartupTask TaskId="DemoChatStartup" Enabled="true" DisplayName="DemoChat" />
                    </uap5:Extension>
                  </Extensions>
                </Application>
              </Applications>
            </Package>
            """);

        try
        {
            // 1. Installed package with active task (State = 2) + policy-locked task (State = 3)
            using (var k = Registry.CurrentUser.CreateSubKey(repoSub + @"\SinE.DemoChat_1.2.0.0_x64__abcdef123456", writable: true)!)
            {
                k.SetValue("DisplayName", "DemoChat Desktop", RegistryValueKind.String);
                k.SetValue("PackageRootFolder", pkgDir, RegistryValueKind.String);
            }
            using (var k = Registry.CurrentUser.CreateSubKey(sysAppSub + @"\SinE.DemoChat_abcdef123456\DemoChatStartup", writable: true)!)
            {
                k.SetValue("State", 2, RegistryValueKind.DWord);
            }
            using (var k = Registry.CurrentUser.CreateSubKey(sysAppSub + @"\SinE.DemoChat_abcdef123456\PolicyLockedTask", writable: true)!)
            {
                k.SetValue("State", 3, RegistryValueKind.DWord);
            }
            // Non-task AppModel subkey without State DWORD must be ignored
            using (Registry.CurrentUser.CreateSubKey(sysAppSub + @"\SinE.DemoChat_abcdef123456\SplashScreen", writable: true)!) { }

            // Uninstalled ghost package in SystemAppData (absent from Repository\Packages) must be ignored
            using (var ghost = Registry.CurrentUser.CreateSubKey(sysAppSub + @"\Uninstalled.Ghost_zzz999\StartupId", writable: true)!)
            {
                ghost.SetValue("State", 2, RegistryValueKind.DWord);
            }

            var inspector = new StartupInspector(_root)
            {
                SystemAppDataSubKey = sysAppSub,
                PackageRepositorySubKey = repoSub
            };

            var scanned = inspector.Scan(includeMicrosoftTasks: false)
                .Where(x => x.Source == StartupSourceKind.PackagedStartupTask)
                .ToArray();

            Assert.Equal(2, scanned.Length);
            Assert.DoesNotContain(scanned, x => x.Id.Contains("Uninstalled.Ghost", StringComparison.OrdinalIgnoreCase));

            var toggleable = Assert.Single(scanned, x => x.SystemTarget.EndsWith("!DemoChatStartup", StringComparison.Ordinal));
            Assert.True(toggleable.Enabled);
            Assert.True(toggleable.CanToggle);
            Assert.True(toggleable.CanToggleWithoutAdmin);
            Assert.Equal("现代应用自启", toggleable.SourceLabel);
            Assert.Equal("SinE Labs", toggleable.PublisherOrHint);
            Assert.Equal(exeFile, toggleable.ResolvedExecutablePath);
            Assert.False(toggleable.IsMissingTarget);

            var locked = Assert.Single(scanned, x => x.SystemTarget.EndsWith("!PolicyLockedTask", StringComparison.Ordinal));
            Assert.False(locked.Enabled);
            Assert.False(locked.CanToggle);
            Assert.Throws<InvalidOperationException>(() => inspector.SetEnabled(locked, enable: true));

            // Disable -> writes State = 1 (DisabledByUser)
            inspector.SetEnabled(toggleable, enable: false);
            var afterDisable = Assert.Single(inspector.Scan(false), x => x.Id == toggleable.Id);
            Assert.False(afterDisable.Enabled);
            using (var k = Registry.CurrentUser.OpenSubKey(sysAppSub + @"\SinE.DemoChat_abcdef123456\DemoChatStartup")!)
            {
                Assert.Equal(1, k.GetValue("State"));
            }

            // Re-enable -> writes State = 2 (Enabled) + UserEnabledStartupOnce = 1
            inspector.SetEnabled(afterDisable, enable: true);
            var afterEnable = Assert.Single(inspector.Scan(false), x => x.Id == toggleable.Id);
            Assert.True(afterEnable.Enabled);
            using (var k = Registry.CurrentUser.OpenSubKey(sysAppSub + @"\SinE.DemoChat_abcdef123456\DemoChatStartup")!)
            {
                Assert.Equal(2, k.GetValue("State"));
                Assert.Equal(1, k.GetValue("UserEnabledStartupOnce"));
            }
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(regBase, throwOnMissingSubKey: false); } catch { }
        }
    }

    [Fact]
    public void TerminateRefusesMissingOrMismatchedStartTime()
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping 127.0.0.1 -n 8")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        });
        Assert.NotNull(process);
        try
        {
            Assert.Throws<InvalidOperationException>(() => FileLocksmith.TerminateMatchedProcess(process!.Id, 0));
            Assert.False(process.HasExited);
            Assert.Throws<InvalidOperationException>(() => FileLocksmith.TerminateMatchedProcess(process.Id, 1));
            Assert.False(process.HasExited);
        }
        finally
        {
            try
            {
                if (!process!.HasExited) process.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            key?.DeleteValue(_testRunValueName, throwOnMissingValue: false);
        }
        catch { }
        try
        {
            using var approved = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", writable: true);
            approved?.DeleteValue(_testRunValueName, throwOnMissingValue: false);
        }
        catch { }
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}

public sealed class ElevatedRequestTests
{
    [Theory]
    [InlineData("PendingMenuOperations", "--menu-operation")]
    [InlineData("PendingSystemOperations", "--system-operation")]
    public void RejectedRequestsAndWorkerFailuresNeverWriteSiblingFiles(string folder, string command)
    {
        var transport = new ElevatedRequest(command, folder, 32);
        string directory = Directory.CreateDirectory(Path.Combine(AppPaths.LocalDataDirectory, folder)).FullName;
        string path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        string sibling = path + ".err";
        byte[] bytes = "{"u8.ToArray();
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        try
        {
            File.WriteAllBytes(path, bytes);
            int calls = 0;
            void Reject(byte[] _) { calls++; throw new InvalidOperationException("sensitive context"); }

            Assert.Equal(30, transport.ReadAndApply(Path.Combine(directory, "wrong.json"), digest, Reject));
            Assert.Equal(30, transport.ReadAndApply(Path.Combine(directory, "..", Path.GetFileName(path)), digest, Reject));
            Assert.Equal(31, transport.ReadAndApply(path, "wrong digest", Reject));
            Assert.Equal(0, calls);
            Assert.Equal(35, transport.ReadAndApply(path, digest, Reject));
            Assert.Equal(1, calls);
            Assert.False(File.Exists(sibling));

            File.WriteAllText(sibling, "untouched");
            int status = command == "--menu-operation"
                ? MenuOperations.RunElevated(path, digest)
                : SystemOperations.RunElevated(path, digest);
            Assert.Equal(Environment.IsPrivilegedProcess ? 34 : 30, status);
            Assert.Equal(33, transport.ReadAndApply(path, digest, _ => throw new UnauthorizedAccessException()));
            Assert.Equal(34, transport.ReadAndApply(path, digest, _ => throw new ArgumentException("bad arg")));
            Assert.Equal(37, transport.ReadAndApply(path, digest, _ => throw new FileNotFoundException("missing")));
            Assert.Equal(37, transport.ReadAndApply(path, digest, _ => throw new DirectoryNotFoundException("missing dir")));
            Assert.Equal(37, transport.ReadAndApply(path, digest, _ => throw new KeyNotFoundException("missing key")));
            Assert.Equal(37, transport.ReadAndApply(path, digest, _ => throw new System.ComponentModel.Win32Exception(1060)));
            Assert.Equal(38, transport.ReadAndApply(path, digest, _ => throw new TimeoutException("timed out")));
            Assert.Contains("不存在", ElevatedRequest.DescribeFailure(37));
            Assert.Contains("超时", ElevatedRequest.DescribeFailure(38));
            Assert.Equal("untouched", File.ReadAllText(sibling));
            Assert.DoesNotContain("sensitive context", ElevatedRequest.DescribeFailure(35));

            byte[]? received = null;
            Assert.Equal(0, transport.ReadAndApply(path, digest, data => received = data));
            Assert.Equal(bytes, received);
            File.WriteAllBytes(path, new byte[33]);
            Assert.Equal(30, transport.ReadAndApply(path, digest, Reject));
            Assert.Equal(1, calls);
        }
        finally
        {
            File.Delete(path);
            File.Delete(sibling);
        }
    }
}

public sealed class ServiceRecoveryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "STools.ServiceRecoveryTests", Guid.NewGuid().ToString("N"));
    private readonly StartupInspector _inspector;
    private readonly ModuleSettingsStore _records;

    public ServiceRecoveryTests()
    {
        _inspector = new StartupInspector(_root);
        _records = new ModuleSettingsStore("service-backups", Path.Combine(_root, "SystemManage"));
    }

    [Fact]
    public async Task DisableWritesBeforeScmAndRetryPreservesOriginalRecord()
    {
        async Task Change(bool enable, Func<Task> operation) =>
            await _inspector.ChangeServiceWithRecoveryAsync("Fixture", "First name", enable, operation);
        await Assert.ThrowsAsync<OperationCanceledException>(() => Change(false, () =>
        {
            Assert.Equal("Fixture", Assert.Single(_records.Load<List<DisabledServiceRecord>>()).ServiceName);
            throw new OperationCanceledException();
        }));
        var original = Assert.Single(_records.Load<List<DisabledServiceRecord>>());
        await _inspector.ChangeServiceWithRecoveryAsync("fixture", "Renamed", false, () => Task.CompletedTask);
        Assert.Equal(original, Assert.Single(_records.Load<List<DisabledServiceRecord>>()));
        await Assert.ThrowsAsync<IOException>(() => Change(true, () => throw new IOException()));
        Assert.Equal(original, Assert.Single(_records.Load<List<DisabledServiceRecord>>()));
        await Change(true, () => Task.CompletedTask);
        Assert.Empty(_records.Load<List<DisabledServiceRecord>>());
    }

    [Fact]
    public async Task InvalidOrLockedJournalPreventsSystemChange()
    {
        File.WriteAllText(_records.FilePath, "{invalid");
        int changes = 0;
        Task Apply() { changes++; return Task.CompletedTask; }
        await Assert.ThrowsAsync<IOException>(() => _inspector.ChangeServiceWithRecoveryAsync("Fixture", "Fixture", false, Apply));
        Assert.Equal("{invalid", File.ReadAllText(_records.FilePath));
        File.WriteAllText(_records.FilePath, "[]");
        using (File.Open(_records.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => _inspector.ChangeServiceWithRecoveryAsync("Fixture", "Fixture", false, Apply));
        using (File.Open(_records.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<IOException>(() => _inspector.ChangeServiceWithRecoveryAsync("Fixture", "Fixture", false, Apply));
        Assert.Equal(0, changes);
        Assert.Empty(_records.Load<List<DisabledServiceRecord>>());
    }

    [Fact]
    public async Task RestoreReportsJournalCleanupFailureAndCanRetry()
    {
        await _inspector.ChangeServiceWithRecoveryAsync("Fixture", "Fixture", false, () => Task.CompletedTask);
        using (File.Open(_records.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            int changes = 0;
            var error = await Assert.ThrowsAsync<IOException>(() => _inspector.ChangeServiceWithRecoveryAsync(
                "Fixture", "Fixture", true, () => { changes++; return Task.CompletedTask; }));
            Assert.Equal(1, changes);
            Assert.Contains("已恢复", error.Message);
        }
        Assert.Single(_records.Load<List<DisabledServiceRecord>>());
        await _inspector.ChangeServiceWithRecoveryAsync("Fixture", "Fixture", true, () => Task.CompletedTask);
        Assert.Empty(_records.Load<List<DisabledServiceRecord>>());
    }

    [Fact]
    public async Task ConcurrentServiceChangesKeepBothRecoveryEntries()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = _inspector.ChangeServiceWithRecoveryAsync("A", "A", false, () =>
        {
            started.SetResult();
            return resume.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = new StartupInspector(_root).ChangeServiceWithRecoveryAsync("B", "B", false, () => Task.CompletedTask);
        resume.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "A", "B" }, _records.Load<List<DisabledServiceRecord>>().Select(x => x.ServiceName));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
