using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using STools.Application;
using STools.Contracts;
using STools.Features.Search;
using STools.Platform.Windows;
using Xunit;
using Xunit.Abstractions;

namespace STools.Rebuild.Tests;
public sealed class SearchRegressionTests(ITestOutputHelper output)
{
    [Fact] public void OriginalSqliteSearchBehavior() => output.WriteLine(EngineTests.Run());
    [Fact] public void OriginalCompactNtfsBehavior() => output.WriteLine(CompactNtfsTests.Run());
    [Fact] public void OriginalRankingPinyinAndSettings() => output.WriteLine(Version03Tests.Run());
    [Fact] public void OriginalImeHiddenRulesAndWorkerValidation() => output.WriteLine(Version04Tests.Run());
}

public sealed class LifecycleTests : IDisposable
{
    private readonly string _root=Path.Combine(Path.GetTempPath(),"STools.Lifecycle",Guid.NewGuid().ToString("N"));
    private readonly FakeDispatch _dispatcher=new();private readonly FakeHotkeys _hotkeys=new();
    [Fact]
    public void PartialStartFailureRollsBackAndDoesNotPersistEnabled()
    {
        using var controller=new ToolController(_dispatcher,_hotkeys,_root);var tool=new FakeTool{FailStart=true};controller.Register(tool);
        Assert.False(controller.SetEnabled(tool.Key,true));Assert.False(tool.IsEnabled);Assert.NotNull(controller.Get(tool.Key).Error);
        Assert.False(controller.Settings.EnabledModules.GetValueOrDefault(tool.Key));Assert.Equal(1,tool.Stops);
    }
    [Fact]
    public void SaveFailureRestoresRuntimeAndPreference()
    {
        using var controller=new ToolController(_dispatcher,_hotkeys,_root);var tool=new FakeTool();controller.Register(tool);
        Assert.True(controller.SaveSettings());using var locked=new FileStream(Path.Combine(_root,"General.json"),FileMode.Open,FileAccess.Read,FileShare.Read);
        Assert.False(controller.SetEnabled(tool.Key,true));Assert.False(tool.IsEnabled);Assert.False(controller.Settings.EnabledModules.ContainsKey(tool.Key));
    }
    [Fact]
    public void StartingSavedToolsOnlyRequiresReadAccessToGeneralSettings()
    {
        using (var writer = new ToolController(_dispatcher, _hotkeys, _root))
        {
            writer.Register(new FakeTool());
            Assert.True(writer.SetEnabled("fake", true));
        }
        using var locked = File.Open(Path.Combine(_root, "General.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var controller = new ToolController(_dispatcher, _hotkeys, _root);
        var tool = new FakeTool();
        controller.Register(tool);
        controller.StartConfigured();
        Assert.True(tool.IsEnabled);
        Assert.Null(controller.Get(tool.Key).Error);
        Assert.False(controller.SetEnabled(tool.Key, false));
        Assert.True(tool.IsEnabled);
    }

    [Fact]
    public void UnreadableSearchSettingsCannotStartAnIndexWithoutExclusionsOrOverwritePreferences()
    {
        using var controller = new ToolController(_dispatcher, _hotkeys, _root);
        var search = new SearchService();
        Directory.CreateDirectory(_root);
        string file = Path.Combine(_root, "Search.json");
        const string json = """{"EnableNtfsFastIndex":false,"ExcludedDirectories":["C:\\Example"]}""";
        File.WriteAllText(file, json);
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None))
            controller.Register(search);
        Assert.True(search.SettingsReadFailed);
        Assert.False(controller.SetEnabled(search.Key, true));
        Assert.False(search.IsEnabled);
        Assert.Throws<IOException>(() => search.SetShortcut("Alt+F10"));
        Assert.Equal(json, File.ReadAllText(file));
        Assert.True(search.ReloadSettings(reset: false));
        Assert.False(search.Settings.EnableNtfsFastIndex);
        Assert.Equal(@"C:\Example", Assert.Single(search.Settings.ExcludedDirectories));
    }

    [Fact]
    public void CorruptDeviceSettingsRequireRecoveryBeforeApplyingOrSaving()
    {
        using var controller = new ToolController(_dispatcher, _hotkeys, _root);
        var brightness = new STools.Features.Brightness.BrightnessModule();
        var drag = new STools.Features.Touchpad.ThreeFingerDragModule();
        Directory.CreateDirectory(_root);
        foreach (var service in new IToolService[] { brightness, drag })
        {
            var file = Path.Combine(_root, service.Key + ".json");
            File.WriteAllText(file, "{broken");
            controller.Register(service);
            Assert.False(controller.SetEnabled(service.Key, true));
            Assert.Equal("{broken", File.ReadAllText(file));
        }
        Assert.Throws<IOException>(brightness.SaveSettings);
        Assert.Throws<IOException>(drag.SaveSettings);
        Assert.True(brightness.ReloadSettings(reset: true));
        Assert.True(drag.ReloadSettings(reset: true));
        var backups = Directory.GetFiles(_root, "*.json.corrupt.*.bak");
        Assert.Equal(2, backups.Length);
        Assert.All(backups, path => Assert.Equal("{broken", File.ReadAllText(path)));
    }

    [Fact]
    public void FailedSearchSaveRestoresLiveOptionsAndDoesNotLeakIntoTheNextSave()
    {
        using var controller = new ToolController(_dispatcher, _hotkeys, _root);
        var search = new SearchService();
        controller.Register(search);
        var settings = search.Settings;
        settings.ExcludedDirectories.Add(@"C:\Example");
        settings.HiddenResults.Add(new() { Kind = ResultKind.Folder, Name = "hidden", Path = @"C:\Hidden" });
        search.SaveSettings();
        using (File.Open(Path.Combine(_root, "Search.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            settings.ExcludedDirectories.Clear();
            settings.HiddenResults[0].Name = "new";
            settings.DetailsVisible = true;
            settings.SaveAiHistory = true;
            Assert.Throws<IOException>(search.SaveSettings);
        }
        Assert.Same(settings, search.Settings);
        Assert.False(settings.DetailsVisible);
        Assert.False(settings.SaveAiHistory);
        Assert.Equal("hidden", Assert.Single(settings.HiddenResults).Name);
        Assert.Equal(@"C:\Example", Assert.Single(settings.ExcludedDirectories));
        search.SetShortcut("Alt+F10");
        Assert.True(search.ReloadSettings(reset: false));
        Assert.False(search.Settings.SaveAiHistory);
        Assert.Single(search.Settings.ExcludedDirectories);
    }

    [Fact]
    public void DeviceControlsDoNotKeepFailedEdits()
    {
        using var controller = new ToolController(_dispatcher, _hotkeys, _root);
        var brightness = new STools.Features.Brightness.BrightnessModule();
        var drag = new STools.Features.Touchpad.ThreeFingerDragModule();
        controller.Register(brightness);
        controller.Register(drag);
        brightness.SaveSettings();
        drag.SaveSettings();
        using var b = File.Open(Path.Combine(_root, "Brightness.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        using var d = File.Open(Path.Combine(_root, "ThreeFingerDrag.json"), FileMode.Open, FileAccess.Read, FileShare.Read);
        brightness.Settings.StepPercent = 17;
        drag.Settings.Fingers = 4;
        drag.Settings.LiftGraceMs = 10;
        Assert.Throws<IOException>(brightness.SaveSettings);
        Assert.Throws<IOException>(drag.SaveSettings);
        Assert.Equal(10, brightness.Settings.StepPercent);
        Assert.Equal(3, drag.Settings.Fingers);
        Assert.Equal(350, drag.Settings.LiftGraceMs);
    }

    [Fact]
    public void LockedGeneralSettingsCannotBeOverwrittenAfterTheLockClears()
    {
        using (var writer = new ToolController(_dispatcher, _hotkeys, _root))
        {
            writer.Register(new FakeTool());
            writer.Settings.Theme = "Dark";
            Assert.True(writer.SetEnabled("fake", true));
        }
        var path = Path.Combine(_root, "General.json");
        var before = File.ReadAllBytes(path);
        ToolController blocked;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            blocked = new ToolController(_dispatcher, _hotkeys, _root);
        using (blocked)
        {
            var tool = new FakeTool();
            blocked.Register(tool);
            string? warning = null;
            blocked.Notification += (_, message) => warning = message;
            blocked.StartConfigured();
            Assert.Contains("General.json", warning);
            Assert.False(blocked.SetEnabled("fake", true));
            Assert.False(tool.IsEnabled);
            Assert.False(blocked.SaveSettings());
        }
        Assert.Equal(before, File.ReadAllBytes(path));
        using var reopened = new ToolController(_dispatcher, _hotkeys, _root);
        reopened.Register(new FakeTool());
        reopened.StartConfigured();
        Assert.True(reopened.Get("fake").Enabled);
        Assert.Equal("Dark", reopened.Settings.Theme);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"EnabledModules\":null}")]
    public void DamagedGeneralSettingsArePreserved(string json)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "General.json");
        File.WriteAllText(path, json);
        using var controller = new ToolController(_dispatcher, _hotkeys, _root);
        Assert.True(controller.GeneralReadFailed);
        Assert.False(controller.SaveSettings());
        Assert.Equal(json, File.ReadAllText(path));
    }

    [Fact]
    public void GeneralSettingsCanReloadAfterUnlockOrBackupAndResetWhenCorrupt()
    {
        using (var writer = new ToolController(_dispatcher, _hotkeys, _root))
        {
            writer.Register(new FakeTool());
            writer.Settings.Theme = "Dark";
            Assert.True(writer.SetEnabled("fake", true));
        }
        var path = Path.Combine(_root, "General.json");
        ToolController blocked;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            blocked = new ToolController(_dispatcher, _hotkeys, _root);
        using (blocked)
        {
            var tool = new FakeTool();
            blocked.Register(tool);
            Assert.True(blocked.GeneralReadFailed);
            Assert.True(blocked.TryReloadGeneralSettings());
            Assert.False(blocked.GeneralReadFailed);
            Assert.Equal("Dark", blocked.Settings.Theme);
            Assert.True(tool.IsEnabled);
        }

        File.WriteAllText(path, "{corrupt");
        using var corrupt = new ToolController(_dispatcher, _hotkeys, _root);
        Assert.True(corrupt.GeneralReadFailed);
        Assert.False(corrupt.TryReloadGeneralSettings());
        Assert.Empty(Directory.GetFiles(_root, "General.json.corrupt.*.bak"));
        Assert.True(corrupt.BackupAndResetGeneralSettings());
        Assert.False(corrupt.GeneralReadFailed);
        Assert.True(corrupt.SaveSettings());
        Assert.Equal("{corrupt", File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "General.json.corrupt.*.bak"))));
    }

    [Fact]
    public void DisposalContinuesAfterOneToolThrows()
    {
        var controller=new ToolController(_dispatcher,_hotkeys,_root);var good=new FakeTool();var bad=new FakeTool{Key="bad",FailDispose=true};controller.Register(good);controller.Register(bad);
        controller.Dispose();controller.Dispose();Assert.Equal(1,good.Disposals);Assert.Equal(1,bad.Disposals);Assert.Equal(2,_hotkeys.Released.Count);
    }
    [Fact]
    public void EnabledPreferenceSurvivesReopening()
    {
        using(var controller=new ToolController(_dispatcher,_hotkeys,_root)){var t=new FakeTool();controller.Register(t);Assert.True(controller.SetEnabled(t.Key,true));}
        using var reopened=new ToolController(_dispatcher,_hotkeys,_root);var tool=new FakeTool();reopened.Register(tool);reopened.StartConfigured();Assert.True(tool.IsEnabled);
    }
    [Fact]
    public void PreviewHotkeysAreIsolatedButRejectConflictingBindingsWithinEachHost()
    {
        using var first = HotkeyRegistry.CreateForPreview();
        using var second = HotkeyRegistry.CreateForPreview();
        HotkeyBinding[] bindings = [new("example", "example", "Ctrl+Alt+Shift+F23")];
        first.Replace("test", bindings);
        second.Replace("test", bindings);
        first.Suspend();
        first.Resume();
        Assert.Throws<InvalidOperationException>(() => first.Replace("conflict", bindings));
        Assert.Throws<ArgumentException>(() => first.Replace("bad", [new("bare", "bare", "A")]));
        first.Release("test");
        Assert.Empty(first.Bindings);
        Assert.Single(second.Bindings);
    }

    [Fact]
    public void CoreDailyToolsDefaultEnabledAndTrayHintPersists()
    {
        var aiServices = new STools.Ai.AiServices(_root);
        var aiClient = new STools.Ai.AiClient(aiServices);
        IToolService search = new SearchService();
        IToolService translation = new STools.Features.Translation.TranslationService(aiServices, aiClient);
        IToolService clipboard = new STools.Features.ClipboardHistory.ClipboardHistoryService();
        IToolService brightness = new STools.Features.Brightness.BrightnessModule();
        IToolService touchpad = new STools.Features.Touchpad.ThreeFingerDragModule();
        IToolService fileDrop = new STools.Features.Interconnect.FileDropTool(null!);
        IToolService clipSync = new STools.Features.Interconnect.ClipboardSyncTool(null!);
        IToolService keyMouse = new STools.Features.Interconnect.KeyMouseTool(null!);
        IToolService contextMenu = new STools.Features.ContextMenu.ContextMenuModule();

        Assert.True(search.EnabledByDefault);
        Assert.True(translation.EnabledByDefault);
        Assert.True(clipboard.EnabledByDefault);
        Assert.False(brightness.EnabledByDefault);
        Assert.False(touchpad.EnabledByDefault);
        Assert.False(fileDrop.EnabledByDefault);
        Assert.False(clipSync.EnabledByDefault);
        Assert.False(keyMouse.EnabledByDefault);
        Assert.False(contextMenu.EnabledByDefault);

        var defaultBrightness = new STools.Features.Brightness.BrightnessSettings();
        Assert.Equal("Alt+Up", defaultBrightness.IncreaseShortcut);
        Assert.Equal("Alt+Down", defaultBrightness.DecreaseShortcut);
        Assert.Equal("System", new GeneralSettings().Theme);

        using (var writer = new ToolController(_dispatcher, _hotkeys, _root))
        {
            Assert.False(writer.Settings.TrayHintShown);
            writer.Settings.TrayHintShown = true;
            Assert.True(writer.SaveSettings());
        }
        using var reopened = new ToolController(_dispatcher, _hotkeys, _root);
        Assert.True(reopened.Settings.TrayHintShown);
    }

    [Fact]
    public void DefaultDataRootAlignsWithSinEAppDataLayout()
    {
        string expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SinE", "STools");
        Assert.Equal(expected, DataPaths.DefaultDataRoot);
    }

    [Fact]
    public void HotkeyParsingPreservesAliasesAndRejectsBareLetters()
    {Assert.Equal(HotkeyChord.Parse("Control+Alt+PageUp"),HotkeyChord.Parse("Ctrl+Alt+PageUp"));Assert.Throws<ArgumentException>(()=>HotkeyChord.Parse("Q"));Assert.Equal(0u,HotkeyChord.Parse("F12").Modifiers);}
    public void Dispose(){if(Directory.Exists(_root))Directory.Delete(_root,true);}
    private sealed class FakeTool : IToolService
    {
        public string Key{get;init;}="fake";public string DisplayName=>"测试";public string Description=>"测试";public string IconGlyph=>"";public bool IsEnabled{get;private set;}
        public bool FailStart,FailDispose;public int Stops,Disposals;
        public void Initialize(IToolContext context){}
        public void Enable(){if(IsEnabled)return;IsEnabled=true;if(FailStart)throw new IOException("partial startup");}
        public void Disable(){Stops++;IsEnabled=false;}
        public void Dispose(){Disposals++;if(FailDispose)throw new IOException("stop failed");Disable();}
    }
    internal sealed class FakeDispatch : IUiDispatcher{public bool HasShutdownStarted=>false;public void BeginInvoke(Action a,DispatchPriority p=DispatchPriority.Background)=>a();public void Invoke(Action a)=>a();}
    internal sealed class FakeHotkeys : IHotkeyRegistry
    {public List<string> Released{get;}=[];public IReadOnlyList<HotkeyBinding> Bindings=>[];public void Replace(string owner,IEnumerable<HotkeyBinding> bindings){}public void Release(string owner)=>Released.Add(owner);public void Dispose(){}}
}

public sealed class SearchCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "STools.SearchCache", Guid.NewGuid().ToString("N"));
    public SearchCacheTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task SearchCacheCleanupRemovesSnapshotsAndKeepsUsageStats()
    {
        using (var store = new UsageStore(_root))
        {
            store.Load();
            for (int i = 0; i < 7; i++)
                store.Record(new SearchResult { Name = "TestApp", Path = "shell:AppsFolder\\TestApp", Kind = ResultKind.App });
            store.Flush();
        }
        string expectedId = SearchResult.CreateId(ResultKind.App, "shell:AppsFolder\\TestApp");
        File.WriteAllText(Path.Combine(_root, "fallback.wsi"), "cached-snapshot");
        File.WriteAllText(Path.Combine(_root, "apps.json"), "cached-apps");
        await SearchCacheCleaner.ClearAsync(_root);
        Assert.False(File.Exists(Path.Combine(_root, "fallback.wsi")));
        Assert.False(File.Exists(Path.Combine(_root, "apps.json")));
        using var cleaned = new UsageStore(_root);
        cleaned.Load();
        Assert.Equal(7, cleaned.StatsSnapshot[expectedId].Count);
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}

public sealed class AppPathsRaceTests
{
    [Fact]
    public void ConcurrentReadersObserveTheConfiguredRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "STools.AppPaths", Guid.NewGuid().ToString("N"));
        try
        {
            AppPaths.Configure(root);
            int mismatches = 0;
            Parallel.For(0, 8, _ =>
            {
                for (int i = 0; i < 40; i++)
                {
                    AppPaths.Configure(root);
                    string current = AppPaths.Current.LocalDataDirectory;
                    if (!current.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        Interlocked.Increment(ref mismatches);
                }
            });
            Assert.Equal(0, mismatches);
            Assert.StartsWith(root, AppPaths.SettingsDirectory, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            AppPaths.Configure(null);
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }
}

public sealed class DispatcherTests
{
    [Fact]
    public async Task ShutdownFromAnotherThreadStopsTheOwningMessagePump()
    {
        var ready = new TaskCompletionSource<NativeDispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { ready.SetResult(NativeDispatcher.CurrentDispatcher); NativeDispatcher.Run(); stopped.SetResult(); }
            catch (Exception ex) { ready.TrySetException(ex); stopped.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        int executed = 0;
        dispatcher.BeginInvoke(() => Interlocked.Increment(ref executed));
        dispatcher.InvokeShutdown();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, executed);
        Assert.True(dispatcher.HasShutdownStarted);
    }
}

public sealed class HttpResponseBodyTests
{
    private sealed class Segments(byte[] data, int chunk) : MemoryStream(data)
    {
        public int Consumed { get; private set; }
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);
            Consumed += count;
            return count;
        }
    }

    [Fact]
    public async Task UnknownLengthIsBoundedWhileReadingAndContentCharsetIsHonored()
    {
        var input = new Segments(new byte[50000], 3);
        using var unknown = new StreamContent(input);
        await Assert.ThrowsAsync<InvalidDataException>(() => HttpResponseBody.ReadTextAsync(unknown, 64, default));
        Assert.Equal(65, input.Consumed);
        using var text = new StringContent("温度 18 °C", Encoding.Unicode);
        Assert.Equal("温度 18 °C", await HttpResponseBody.ReadTextAsync(text, 64, default));
        var empty = new StreamContent(new Segments([], 2));
        using (empty) Assert.Equal("", await HttpResponseBody.ReadTextAsync(empty, 0, default));
    }

    private static async Task<List<string>> Lines(Stream input, int total, int line, CancellationToken ct = default)
    {
        var lines = new List<string>();
        await foreach (var text in HttpResponseBody.ReadEventLinesAsync(input, total, line, ct)) lines.Add(text);
        return lines;
    }

    [Fact]
    public async Task EventLinesRespectByteLimitsAndSplitTerminators()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("\uFEFFdata: 示例\r\n\rnext\nlast");
        using var chunks = new Segments(bytes, 1);
        Assert.Equal(new[] { "data: 示例", "", "next", "last" }, await Lines(chunks, bytes.Length, 32));
        using var longLine = new Segments(new byte[4096], 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => Lines(longLine, 1024, 16));
        Assert.Equal(17, longLine.Consumed);
        using var manyLines = new Segments(Encoding.UTF8.GetBytes("x\nx\nx\n"), 1);
        await Assert.ThrowsAsync<InvalidDataException>(() => Lines(manyLines, 4, 1));
        Assert.Equal(5, manyLines.Consumed);
        using var cancelled = new Segments(bytes, 2);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Lines(cancelled, 64, 32, new CancellationToken(true)));
    }
}

public sealed class UpdateCheckerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "STools.UpdateCheckerTests", Guid.NewGuid().ToString("N"));

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public void ParseReleaseCheckFindsMatchingSetupAndChecksumsAndRejectsUntrustedHosts()
    {
        const string json = """
        {
          "tag_name": "v0.7.0",
          "html_url": "https://github.com/SinEAI/STools-For-Win/releases/tag/v0.7.0",
          "assets": [
            { "name": "STools-0.7.0-Setup-win-x64.exe", "browser_download_url": "https://github.com/SinEAI/STools-For-Win/releases/download/v0.7.0/STools-0.7.0-Setup-win-x64.exe" },
            { "name": "STools-0.7.0-SHA256SUMS.txt", "browser_download_url": "https://github.com/SinEAI/STools-For-Win/releases/download/v0.7.0/STools-0.7.0-SHA256SUMS.txt" }
          ]
        }
        """;
        var found = UpdateChecker.ParseReleaseCheck(json, new Version(0, 6, 1));
        Assert.True(found.HasUpdate);
        Assert.NotNull(found.Release);
        Assert.True(found.Release!.CanDownloadInApp);
        Assert.Equal("v0.7.0", found.Release.Tag);

        var same = UpdateChecker.ParseReleaseCheck(json, new Version(0, 7, 0));
        Assert.False(same.HasUpdate);

        const string evilJson = """
        {
          "tag_name": "v0.7.0",
          "html_url": "https://evil.example/fake",
          "assets": [
            { "name": "STools-0.7.0-Setup-win-x64.exe", "browser_download_url": "https://evil.example/STools-0.7.0-Setup-win-x64.exe" },
            { "name": "STools-0.7.0-SHA256SUMS.txt", "browser_download_url": "https://evil.example/STools-0.7.0-SHA256SUMS.txt" }
          ]
        }
        """;
        var blocked = UpdateChecker.ParseReleaseCheck(evilJson, new Version(0, 6, 1));
        Assert.True(blocked.HasUpdate);
        Assert.False(blocked.Release!.CanDownloadInApp);
        Assert.Equal(UpdateChecker.ReleasesUrl, blocked.Release.ReleasePageUrl);
    }

    [Fact]
    public async Task DownloadVerifiedInstallerFollowsAllowedRedirectVerifiesSha256AndReusesCache()
    {
        byte[] payload = Encoding.UTF8.GetBytes("synthetic-stools-installer-payload-v070");
        string sha = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        string sums = $"{sha}  STools-0.7.0-Setup-win-x64.exe\n";

        var handler = new StubHandler(req =>
        {
            string url = req.RequestUri!.AbsoluteUri;
            if (url.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sums) };
            if (url.StartsWith("https://github.com/", StringComparison.Ordinal))
            {
                var redir = new HttpResponseMessage(HttpStatusCode.Found);
                redir.Headers.Location = new Uri("https://release-assets.githubusercontent.com/dl/setup.exe");
                return redir;
            }
            if (url.StartsWith("https://release-assets.githubusercontent.com/", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var release = new UpdateReleaseInfo(
            new Version(0, 7, 0),
            "v0.7.0",
            UpdateChecker.ReleasesUrl,
            "STools-0.7.0-Setup-win-x64.exe",
            "https://github.com/SinEAI/STools-For-Win/releases/download/v0.7.0/STools-0.7.0-Setup-win-x64.exe",
            "https://github.com/SinEAI/STools-For-Win/releases/download/v0.7.0/STools-0.7.0-SHA256SUMS.txt");

        using var client = new HttpClient(handler);
        UpdateChecker.TestClient.Value = client;
        try
        {
            string path = await UpdateChecker.DownloadVerifiedInstallerAsync(release, updatesDirOverride: _dir);
            Assert.True(File.Exists(path));
            Assert.Equal(payload, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(_dir, "*.part"));
            Assert.Equal(3, handler.Calls);

            // Second call verifies cached installer without downloading binary again.
            string cached = await UpdateChecker.DownloadVerifiedInstallerAsync(release, updatesDirOverride: _dir);
            Assert.Equal(path, cached);
            Assert.Equal(4, handler.Calls);
        }
        finally
        {
            UpdateChecker.TestClient.Value = null;
        }
    }

    [Fact]
    public async Task DownloadVerifiedInstallerRejectsTamperedHashAndUntrustedRedirect()
    {
        string badSha = new('a', 64);
        string sums = $"{badSha}  STools-0.7.0-Setup-win-x64.exe\n";
        var release = new UpdateReleaseInfo(
            new Version(0, 7, 0),
            "v0.7.0",
            UpdateChecker.ReleasesUrl,
            "STools-0.7.0-Setup-win-x64.exe",
            "https://github.com/SinEAI/STools-For-Win/releases/download/v0.7.0/STools-0.7.0-Setup-win-x64.exe",
            "https://github.com/SinEAI/STools-For-Win/releases/download/v0.7.0/STools-0.7.0-SHA256SUMS.txt");

        using (var client = new HttpClient(new StubHandler(req =>
            req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sums) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("tampered"u8.ToArray()) })))
        {
            UpdateChecker.TestClient.Value = client;
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    UpdateChecker.DownloadVerifiedInstallerAsync(release, updatesDirOverride: _dir));
                Assert.Empty(Directory.GetFiles(_dir));
            }
            finally { UpdateChecker.TestClient.Value = null; }
        }

        using (var client = new HttpClient(new StubHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("SHA256SUMS.txt", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sums) };
            var redir = new HttpResponseMessage(HttpStatusCode.Found);
            redir.Headers.Location = new Uri("https://untrusted.example/malicious.exe");
            return redir;
        })))
        {
            UpdateChecker.TestClient.Value = client;
            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    UpdateChecker.DownloadVerifiedInstallerAsync(release, updatesDirOverride: _dir));
                Assert.Empty(Directory.GetFiles(_dir));
            }
            finally { UpdateChecker.TestClient.Value = null; }
        }
    }

    [Fact]
    public void CleanupOldInstallersRemovesOlderVersionsAndPartFilesOnly()
    {
        Directory.CreateDirectory(_dir);
        string oldExe = Path.Combine(_dir, "STools-0.6.0-Setup-win-x64.exe");
        string curExe = Path.Combine(_dir, "STools-0.6.1-Setup-win-x64.exe");
        string nextExe = Path.Combine(_dir, "STools-0.6.2-Setup-win-x64.exe");
        string part = Path.Combine(_dir, "STools-0.6.2-Setup-win-x64.exe.abc.part");
        File.WriteAllText(oldExe, "old");
        File.WriteAllText(curExe, "cur");
        File.WriteAllText(nextExe, "next");
        File.WriteAllText(part, "part");

        UpdateChecker.CleanupOldInstallers(_dir, new Version(0, 6, 1));
        Assert.False(File.Exists(oldExe));
        Assert.False(File.Exists(curExe));
        Assert.False(File.Exists(part));
        Assert.True(File.Exists(nextExe));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }
}
