#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using STools.Contracts;

namespace STools.Features.Search;

public sealed class SearchService : IToolService
{
    private IToolContext _context = null!;
    private CancellationTokenSource? _lifetime;
    private SearchEngine? _engine;
    private readonly AppSettings _savedSettings = new();
    private string _watchScope = "";
    private bool _forceNextIndex;
    private CompactNtfsIndex? _ntfs;
    private NtfsBroker? _broker;
    private Task _ready = Task.CompletedTask;
    private Task _indexing = Task.CompletedTask;
    private readonly object _scopeLock = new();
    private CancellationTokenSource? _scopeScan;
    private Timer? _maintenance;
    private Timer? _appRefreshTimer;
    private readonly List<FileSystemWatcher> _appWatchers = [];
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private int _appRefreshScheduled;

    public string Key => "Search";
    public string DisplayName => "搜索与启动";
    public string Description => "快速查找应用、文件、文件夹与系统设置，支持算式计算、即时翻译与联网问答。";
    public string IconGlyph => "\uE721";
    public bool EnabledByDefault => true;
    public bool IsEnabled { get; private set; }
    public AppSettings Settings { get; private set; } = new();
    public string DataDirectory { get; private set; } = Path.Combine(AppPaths.LocalDataDirectory, "Search");
    public IndexAuthState FastIndexAuthState { get; private set; } = IndexAuthState.NotAuthorized;
    public bool IsFastIndexRunning => _broker?.IsConnected == true;

    private static bool IsCustomTestRoot =>
        Environment.GetEnvironmentVariable("STOOLS_TEST_SEARCH_ROOT") is { Length: > 0 };

    private readonly object _rootsLock = new();
    private List<string> _onlineRoots = [];
    private long _nextDriveCheck;

    private List<string> Roots(bool refresh = false)
    {
        if (Environment.GetEnvironmentVariable("STOOLS_TEST_SEARCH_ROOT") is { Length: > 0 } root)
            return [Path.GetFullPath(root)];
        lock (_rootsLock)
        {
            if (refresh || Environment.TickCount64 >= _nextDriveCheck)
            {
                _onlineRoots = SearchEngine.GetLocalRoots();
                _nextDriveCheck = Environment.TickCount64 + 3000;
            }
            return _onlineRoots;
        }
    }

    internal string EmptyResultHint => !_ready.IsCompleted || !_indexing.IsCompleted || _engine?.CoverageIncomplete == true
        ? "暂无匹配，部分目录仍待索引" : "无匹配项";

    internal bool CanShowPath(string path, bool isDirectory)
    {
        var kind = isDirectory ? ResultKind.Folder : ResultKind.File;
        var item = new SearchResult { Path = path, Kind = kind, Id = SearchResult.CreateId(kind, path) };
        return !Settings.HiddenResults.Any(h => h.Matches(item))
            && !Settings.ExcludedDirectories.Append(DataDirectory).Any(p => SearchPolicy.Within(path, p));
    }

    private static readonly bool IsLocalAdminOwner = IndexAccess.CurrentUserOwnsLocalAdmin();

    public string Status { get; private set; } = "未开启";
    public long ItemCount => (_engine?.Status.ItemCount ?? 0) +
        (_broker is { IsConnected: true } live
            ? _ntfs?.CountForRoots(live.ActiveRoots) ?? 0
            : (IsLocalAdminOwner && Settings.EnableNtfsFastIndex ? _ntfs?.Count ?? 0 : 0));
    public event Action? Changed;

    private HotkeyBinding Binding() => new("search.open", "打开搜索", Settings.Hotkey);

    public void Initialize(IToolContext context)
    {
        _context = context;
        DataDirectory = context.Paths.SubLocal("Search");
        ReloadSettings(false);
    }

    public bool SettingsReadFailed { get; private set; }

    public bool ReloadSettings(bool reset)
    {
        if (IsEnabled) return false;
        SettingsReadFailed = !_context.Settings.TryReadOrReset(out var loaded, SearchModuleJson.Default.AppSettings, reset);
        Settings = loaded.Clone();
        NormalizeInlineSettings();
        Settings.CopyTo(_savedSettings);
        return !SettingsReadFailed;
    }

    private void NormalizeInlineSettings()
    {
        if (Settings.InlineTranslateProvider is not ("bing" or "ai" or "off"))
            Settings.InlineTranslateProvider = "bing";
    }

    public void Enable()
    {
        if (IsEnabled) return;
        if (SettingsReadFailed) throw new IOException("请先在搜索与启动页面恢复 Search.json。");
        try
        {
            _context.Hotkeys.Replace(Key, [Binding()]);
            IsEnabled = true;
            StartIndexingCore();
        }
        catch
        {
            Disable();
            throw;
        }
    }

    private void StartIndexingCore()
    {
        var lifetime = new CancellationTokenSource();
        _lifetime = lifetime;
        var engine = new SearchEngine(DataDirectory);
        var ntfs = new CompactNtfsIndex(DataDirectory);
        _engine = engine;
        _ntfs = ntfs;

        var token = lifetime.Token;
        engine.StatusChanged += status => Publish(status.Message, token);
        _ready = LoadApplicationsAsync(engine, token);
        _indexing = InitializeAsync(engine, ntfs, token);
        StartAppShortcutWatchers(engine, token);

        _maintenance = new Timer(_ => _context.UiDispatcher.BeginInvoke(() =>
        {
            if (IsEnabled && ReferenceEquals(_lifetime, lifetime) && _ready.IsCompletedSuccessfully && _indexing.IsCompleted && IndexMaintenance.CanMaintain)
            {
                _ = RefreshAppsSilentlyAsync(engine, token);
                _indexing = BuildIndexAsync(engine, ntfs, token, maintenance: true);
            }
        }), null, TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(15));
    }

    private void StartAppShortcutWatchers(SearchEngine engine, CancellationToken token)
    {
        StopAppShortcutWatchers();
        if (IsCustomTestRoot) return;

        _appRefreshTimer = new Timer(_ =>
        {
            Interlocked.Exchange(ref _appRefreshScheduled, 0);
            if (!IsEnabled || token.IsCancellationRequested) return;
            _ = RefreshAppsSilentlyAsync(engine, token);
        }, null, Timeout.Infinite, Timeout.Infinite);

        string[] shortcutRoots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory)
        ];

        lock (_appWatchers)
        {
            for (int i = 0; i < shortcutRoots.Length; i++)
            {
                string dir = shortcutRoots[i];
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                try
                {
                    var w = new FileSystemWatcher(dir)
                    {
                        IncludeSubdirectories = i < 2,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite
                    };
                    void Trigger(object s, FileSystemEventArgs e)
                    {
                        string ext = Path.GetExtension(e.FullPath);
                        if (!string.IsNullOrEmpty(ext) &&
                            !ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase) &&
                            !ext.Equals(".appref-ms", StringComparison.OrdinalIgnoreCase))
                            return;
                        if (Interlocked.CompareExchange(ref _appRefreshScheduled, 1, 0) == 0)
                        {
                            try { _appRefreshTimer?.Change(2000, Timeout.Infinite); } catch { }
                        }
                    }
                    w.Created += Trigger;
                    w.Deleted += Trigger;
                    w.Renamed += (s, e) => Trigger(s, e);
                    w.EnableRaisingEvents = true;
                    _appWatchers.Add(w);
                }
                catch { }
            }
        }
    }

    private void StopAppShortcutWatchers()
    {
        lock (_appWatchers)
        {
            foreach (var w in _appWatchers) w.Dispose();
            _appWatchers.Clear();
        }
        _appRefreshTimer?.Dispose();
        _appRefreshTimer = null;
        Interlocked.Exchange(ref _appRefreshScheduled, 0);
    }

    private async Task RefreshAppsSilentlyAsync(SearchEngine engine, CancellationToken token)
    {
        if (IsCustomTestRoot) return;
        try
        {
            var apps = await Task.Run(NativeDesktop.DiscoverApplications, token).ConfigureAwait(false);
            if (!token.IsCancellationRequested)
                await engine.ReplaceApplicationsAsync(apps).ConfigureAwait(false);
        }
        catch { }
    }

    public void SuspendWorker()
    {
        _broker?.Dispose();
        _broker = null;
    }

    public void ReloadIndex() => _ = ReloadIndexAsync();

    public async Task ReloadIndexAsync()
    {
        if (!IsEnabled) return;
        await _reloadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ReloadIndexLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    private async Task ReloadIndexLockedAsync()
    {
        if (!IsEnabled) return;
        Task oldReady = Task.CompletedTask;
        Task oldIndexing = Task.CompletedTask;
        SearchEngine? oldEngine = null;
        CompactNtfsIndex? oldNtfs = null;
        NtfsBroker? oldBroker = null;
        CancellationTokenSource? oldLifetime = null;

        _context.UiDispatcher.Invoke(() =>
        {
            oldReady = _ready;
            oldIndexing = _indexing;
            oldEngine = _engine;
            oldNtfs = _ntfs;
            oldBroker = _broker;
            oldLifetime = _lifetime;

            _lifetime = null;
            _engine = null;
            _ntfs = null;
            _broker = null;
            _maintenance?.Dispose();
            _maintenance = null;
            StopAppShortcutWatchers();
            _watchScope = "";
        });

        oldLifetime?.Cancel();
        oldBroker?.Dispose();
        try { await Task.WhenAll(oldReady, oldIndexing).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
        catch { }
        oldEngine?.Dispose();
        oldNtfs?.Dispose();
        oldLifetime?.Dispose();

        _context.UiDispatcher.Invoke(() =>
        {
            if (!IsEnabled || _lifetime != null) return;
            StartIndexingCore();
            Changed?.Invoke();
        });
    }

    private async Task LoadApplicationsAsync(SearchEngine engine, CancellationToken token)
    {
        await engine.InitializeApplicationsAsync().ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (engine.HasApplications) _ = RefreshAppsSilentlyAsync(engine, token);
        else await RefreshAppsSilentlyAsync(engine, token).ConfigureAwait(false);
    }

    private async Task InitializeAsync(SearchEngine engine, CompactNtfsIndex ntfs, CancellationToken token)
    {
        try
        {
            Task ntfsInit;
            if (Settings.EnableNtfsFastIndex && IsLocalAdminOwner)
            {
                ntfsInit = ntfs.LoadAsync();
            }
            else
            {
                // For non-admin standard accounts, permissions can change while the broker is offline.
                var cachedDriveRoots = Enumerable.Range('A', 26).Select(letter => $"{(char)letter}:\\");
                ntfsInit = ntfs.ReleaseCoveredRootsAsync(cachedDriveRoots, token);
            }
            await Task.WhenAll(engine.InitializeAsync(), ntfsInit).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            Publish("正在准备文件索引。", token);
            bool force = _forceNextIndex;
            _forceNextIndex = false;
            await BuildIndexAsync(engine, ntfs, token, engine.Status.ItemCount >= 1000, force).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Publish("搜索初始化失败：" + ex.Message, token);
            _context.Log.Error("搜索初始化失败", ex);
            throw;
        }
    }

    private async Task BuildIndexAsync(SearchEngine engine, CompactNtfsIndex ntfs, CancellationToken token, bool maintenance = false, bool force = false)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            IndexAuthState authState = IndexAuthState.NotAuthorized;
            try
            {
                authState = await Task.Run(() => IndexAccess.CheckState(out _), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _context.Log.Warn("检查 NTFS 快速索引权限失败：" + ex.Message);
            }
            FastIndexAuthState = authState;

            if (_broker == null && Settings.EnableNtfsFastIndex)
            {
                if (authState == IndexAuthState.Ready)
                {
                    token.ThrowIfCancellationRequested();
                    var broker = new NtfsBroker(ntfs);
                    _broker = broker;
                    broker.StatusChanged += message => Publish(message, token);
                    broker.IndexChanged += () => Publish(broker.LastMessage ?? "索引已更新", token);
                    broker.RootsChanged += () => _context.UiDispatcher.BeginInvoke(() =>
                    {
                        if (ReferenceEquals(_broker, broker) && !token.IsCancellationRequested)
                            _indexing = ReconcileFallbackAsync(engine, token, false, false);
                    });
                    broker.Disconnected += () => _context.UiDispatcher.BeginInvoke(() =>
                    {
                        if (!IsEnabled || !ReferenceEquals(_broker, broker) || token.IsCancellationRequested) return;
                        _broker = null;
                        try { broker.Dispose(); } catch { }
                        Publish("NTFS 快速索引连接已中断，点击刷新可重连。", token);
                    });
                    if (await broker.StartAsync().ConfigureAwait(false))
                        await broker.InitialLoad.WaitAsync(token).ConfigureAwait(false);
                    else if (ReferenceEquals(_broker, broker))
                    {
                        _broker = null;
                        broker.Dispose();
                    }
                }
            }

            await ReconcileFallbackAsync(engine, token, maintenance, force).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _context.Log.Error("索引更新失败", ex);
            Publish("索引更新失败：" + ex.Message, token);
        }
    }

    private bool ShouldDirectoryScanRoot(string root)
    {
        if (IsCustomTestRoot) return true;
        if (!Settings.EnableNtfsFastIndex) return false;
        try
        {
            string? driveRoot = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(driveRoot)) return false;
            var drive = new DriveInfo(driveRoot);
            return drive.IsReady && !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private async Task ReconcileFallbackAsync(SearchEngine engine, CancellationToken lifetime, bool maintenance, bool force)
    {
        CancellationTokenSource scan;
        lock (_scopeLock)
        {
            if (lifetime.IsCancellationRequested) return;
            _scopeScan?.Cancel();
            _scopeScan = scan = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        }
        var token = scan.Token;
        try
        {
            var broker = _broker;
            var fast = broker?.IsConnected == true ? broker.ActiveRoots : [];
            var controlledRoots = Roots(refresh: true)
                .Except(fast, StringComparer.OrdinalIgnoreCase)
                .Where(ShouldDirectoryScanRoot)
                .ToList();
            await engine.PruneOutsideRootsAsync(controlledRoots, token).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            var exclusions = Settings.ExcludedDirectories
                .Concat([DataDirectory])
                .ToArray();
            var scope = string.Join("|", controlledRoots) + "::" + string.Join("|", exclusions);
            if (scope != _watchScope)
            {
                engine.StartWatching(controlledRoots, exclusions);
                _watchScope = scope;
            }

            var pending = controlledRoots
                .Where(root => force || engine.NeedsReconciliation([root], TimeSpan.FromDays(1)))
                .ToArray();
            if (pending.Length > 0)
                await engine.ReindexAsync(pending, exclusions, token, maintenance).ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            if (_broker == null && ReferenceEquals(_engine, engine) && _ntfs is { } ntfs && !Settings.EnableNtfsFastIndex)
                await ntfs.ReleaseCoveredRootsAsync(ntfs.Roots, token).ConfigureAwait(false);

            if (engine.CoverageIncomplete)
            {
                Publish("部分目录仍待索引", token);
            }
            else if (fast.Count > 0)
            {
                Publish($"NTFS 快速索引已就绪 · {fast.Count} 个卷", token);
            }
            else if (IsCustomTestRoot)
            {
                Publish("本地索引已就绪", token);
            }
            else if (!Settings.EnableNtfsFastIndex)
            {
                Publish("全盘文件索引已关闭", token);
            }
            else if (FastIndexAuthState == IndexAuthState.PathChanged)
            {
                Publish("程序路径已变更，请重新授权快速索引", token);
            }
            else if (FastIndexAuthState != IndexAuthState.Ready)
            {
                Publish("快速索引待授权", token);
            }
            else
            {
                Publish(_broker?.LastMessage ?? "NTFS 快速索引尚未连接，点击刷新可重连。", token);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _context.Log.Error("索引更新失败", ex);
            Publish("索引更新失败：" + ex.Message, token);
        }
        finally
        {
            lock (_scopeLock)
            {
                if (ReferenceEquals(_scopeScan, scan)) _scopeScan = null;
                scan.Dispose();
            }
        }
    }

    public async Task AuthorizeIndexAsync()
    {
        if (!IsEnabled) throw new InvalidOperationException("请先开启搜索。");
        await _reloadGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!IsEnabled) return;
            SuspendWorker();
            await Task.Run(() => IndexAccess.Ensure(CancellationToken.None)).ConfigureAwait(false);
            if (!IsEnabled) return;

            _context.UiDispatcher.Invoke(() =>
            {
                if (!IsEnabled) return;
                FastIndexAuthState = IndexAuthState.Ready;
                Settings.EnableNtfsFastIndex = true;
                SaveSettings();
            });

            await ReloadIndexLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    public void SaveSettings()
    {
        Settings.ExcludedDirectories ??= new();
        Settings.HiddenResults ??= new();
        NormalizeInlineSettings();
        bool rebind = IsEnabled && Settings.Hotkey != _savedSettings.Hotkey;
        try
        {
            if (SettingsReadFailed) throw new IOException("请先在搜索与启动页面恢复 Search.json。");
            if (rebind) _context.Hotkeys.Replace(Key, [Binding()]);
            if (!_context.Settings.TrySave(Settings, SearchModuleJson.Default.AppSettings))
                throw new IOException("搜索设置未保存。");
        }
        catch
        {
            _savedSettings.CopyTo(Settings);
            if (rebind && _context.Hotkeys.Bindings.Any(binding => binding.Id == "search.open" && binding.Shortcut != Settings.Hotkey))
                _context.Hotkeys.Replace(Key, [Binding()]);
            Changed?.Invoke();
            throw;
        }
        if (!Settings.ExcludedDirectories.SequenceEqual(_savedSettings.ExcludedDirectories)) _forceNextIndex = true;
        Settings.CopyTo(_savedSettings);
        Changed?.Invoke();
    }

    public void SetShortcut(string value)
    {
        Settings.Hotkey = value;
        SaveSettings();
    }

    public async Task RefreshAsync()
    {
        if (!IsEnabled) throw new InvalidOperationException("请先开启搜索。");
        var engine = _engine;
        var ntfs = _ntfs;
        var lifetime = _lifetime;
        if (engine == null || ntfs == null || lifetime == null) return;
        CancellationToken token;
        try { token = lifetime.Token; }
        catch (ObjectDisposedException) { return; }
        await _ready.ConfigureAwait(false);
        if (token.IsCancellationRequested) return;
        await engine.ReplaceApplicationsAsync(await Task.Run(NativeDesktop.DiscoverApplications, token).ConfigureAwait(false)).ConfigureAwait(false);
        _broker?.RequestRefresh();
        if (_indexing.IsCompleted)
            _indexing = BuildIndexAsync(engine, ntfs, token, maintenance: false, force: true);
    }

    public async Task<List<SearchResult>> QueryAsync(
        string query,
        string filter,
        bool composing,
        CancellationToken token,
        Action<List<SearchResult>>? firstBatch = null, FileDateFilter dateFilter = default, bool forActivation = false)
    {
        if (!IsEnabled) return [];
        var lifetime = _lifetime;
        var engine = _engine;
        var ntfs = _ntfs;
        var ready = _ready;
        if (lifetime == null || engine == null || ntfs == null) return [];

        CancellationTokenSource linked;
        try { linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token); }
        catch (ObjectDisposedException) { return []; }

        using (linked)
        {
            token = linked.Token;
            await ready.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(lifetime, _lifetime)) throw new OperationCanceledException();

            bool emptyQuery = string.IsNullOrWhiteSpace(query);
            int limit = emptyQuery ? 8 : 60;
            var settings = Settings.Clone();
            var usage = engine.UsageSnapshot;
            var exclusions = settings.ExcludedDirectories.Concat([DataDirectory]).ToArray();

            if (dateFilter.Active && !dateFilter.Modified)
                return engine.Usage.QueryRecentFiles(filter, limit, settings.IncludeSystemItems, exclusions, settings.HiddenResults, dateFilter, query);
            if (emptyQuery && dateFilter.Active) return [];

            // 1. Fast Empty-Query Path (< 0.1ms from UsageStore + AppCatalog, zero million-node scan!)
            if (emptyQuery)
            {
                if (filter == "settings") return [];
                var apps = filter is "all" or "apps"
                    ? await engine.SearchAsync("", "apps", limit, token, true, null, settings.HiddenResults).ConfigureAwait(false)
                    : [];
                if (filter == "apps") return apps;

                var recentFiles = engine.Usage.QueryRecentFiles(filter, limit, settings.IncludeSystemItems, exclusions, settings.HiddenResults);
                if (filter is "files" or "folders") return recentFiles;
                if (filter == "all")
                {
                    // Mix recent used apps & recent used files by LastOpen so recently opened documents show up immediately on Alt+Space!
                    var mixedUsed = apps.Where(a => a.UsageCount > 0)
                        .Concat(recentFiles)
                        .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                        .Select(g => g.First())
                        .OrderByDescending(x => x.LastOpen)
                        .ThenByDescending(x => x.UsageCount)
                        .Take(limit)
                        .ToList();
                    if (mixedUsed.Count < limit)
                    {
                        var seen = new HashSet<string>(mixedUsed.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
                        mixedUsed.AddRange(apps.Where(a => !seen.Contains(a.Id)).Take(limit - mixedUsed.Count));
                    }
                    return mixedUsed;
                }
            }

            // 2. Non-empty Query: First stage (In-memory Apps + Expanded Pinyin System Settings)
            string appQuery = InteractionPolicy.ApplicationQuery(query, composing);
            var applications = filter is "all" or "apps"
                ? await engine.SearchAsync(appQuery, "apps", limit, token, true, null, settings.HiddenResults).ConfigureAwait(false)
                : [];
            var system = filter is "all" or "settings"
                ? SystemSettingsCatalog.Search(query, limit).Where(x => !settings.HiddenResults.Any(h => h.Matches(x))).ToList()
                : [];
            foreach (var item in system)
            {
                if (usage.TryGetValue(item.Id, out var stats))
                {
                    item.UsageCount = stats.Count;
                    item.LastOpen = stats.LastOpen;
                }
            }

            var first = applications.Concat(system).ToList();
            token.ThrowIfCancellationRequested();
            if (first.Count > 0)
                firstBatch?.Invoke(first.Take(limit).ToList());

            if (composing || filter is "apps" or "settings" || (forActivation && applications.Any(app =>
                app.Name.Equals(appQuery, StringComparison.OrdinalIgnoreCase) ||
                AppNameMatcher.IsLocalizedAlias(app.Name, appQuery) ||
                (!app.Name.StartsWith("卸载", StringComparison.Ordinal) && !string.IsNullOrEmpty(app.TargetStem) && app.TargetStem.Equals(appQuery, StringComparison.OrdinalIgnoreCase)))))
                return first.Take(limit).ToList();

            // 3. Second stage: Lock-free NTFS Compact Tree + Fallback Tree (short-circuiting empty scopes!) + Pinyin on frequently used files
            var online = Roots();
            var broker = _broker;
            var live = broker?.IsConnected == true ? broker.ActiveRoots : [];
            var fastRoots = settings.EnableNtfsFastIndex
                ? (live.Count > 0 || !IsLocalAdminOwner
                    ? live.Intersect(online, StringComparer.OrdinalIgnoreCase).ToList()
                    : ntfs.Roots.Intersect(online, StringComparer.OrdinalIgnoreCase).ToList())
                : [];
            var fallbackRoots = online
                .Except(live, StringComparer.OrdinalIgnoreCase)
                .Where(ShouldDirectoryScanRoot)
                .ToList();

            var fileFilter = filter == "all" ? "items" : filter;
            bool allowFilePy = !composing;
            string normalizedForFiles = SearchPolicy.NormalizeQuery(query);
            async Task<List<SearchResult>> FindNtfs()
            {
                if (fastRoots.Count == 0) return [];
                if (!emptyQuery && !normalizedForFiles.Contains('\\') && !normalizedForFiles.Contains('/'))
                {
                    var prefixes = await ntfs.SearchAsync(query, fileFilter, limit, token, settings.IncludeSystemItems,
                        exclusions, fastRoots, usage, settings.HiddenResults, prefixOnly: true, dateFilter: dateFilter).ConfigureAwait(false);
                    if (prefixes.Count > 0) firstBatch?.Invoke(first.Concat(prefixes).ToList());
                    if (prefixes.Count >= limit || (forActivation && prefixes.Any(x => x.Name.Equals(query, StringComparison.OrdinalIgnoreCase)))) return prefixes;
                }
                var deep = await ntfs.SearchAsync(query, fileFilter, limit, token, settings.IncludeSystemItems,
                    exclusions, fastRoots, usage, settings.HiddenResults, allowFilePinyin: allowFilePy, dateFilter: dateFilter).ConfigureAwait(false);
                return deep;
            }
            var fastTask = FindNtfs();
            var fallbackTask = fallbackRoots.Count > 0
                ? engine.SearchAsync(query, fileFilter, limit, token, settings.IncludeSystemItems, fallbackRoots, settings.HiddenResults,
                    allowFilePinyin: allowFilePy, dateFilter: dateFilter, exclusions: exclusions)
                : Task.FromResult(new List<SearchResult>());

            var usedPinyinMatches = !composing && !dateFilter.Active
                ? engine.Usage.SearchUsedItemsByPinyin(query, fileFilter, 12, settings.IncludeSystemItems, exclusions, settings.HiddenResults)
                : [];

            await Task.WhenAll(fastTask, fallbackTask).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            // Unified scoring across Apps, System Settings, and Files/Folders so exact filenames beat weak apps!
            bool reqAux = ApplicationPolicy.RequestsAuxiliary(query);
            var combined = first
                .Concat(usedPinyinMatches)
                .Concat(fastTask.Result)
                .Concat(fallbackTask.Result)
                .GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Select(item =>
                {
                    bool allowPy = item.Kind is ResultKind.App or ResultKind.Setting || allowFilePy || item.UsageCount > 0;
                    string effectiveQuery = item.Kind == ResultKind.App ? appQuery : query;
                    int rank = SearchRanking.Rank(item, effectiveQuery, allowPy);
                    var oKind = item.Kind switch
                    {
                        ResultKind.App => OmniboxItemKind.App,
                        ResultKind.Setting => OmniboxItemKind.Setting,
                        _ => OmniboxItemKind.FileOrFolder
                    };
                    bool isAux = item.Kind == ResultKind.App && !reqAux && ApplicationPolicy.IsAuxiliary(item.Name);
                    return (Item: item, Key: OmniboxRanker.ScoreKey(oKind, item.Name, rank, item.UsageCount, item.LastOpen, isAux, item.IsNoise, item.ExactStem, item.IsDemoted, item.Path));
                })
                .OrderBy(x => x.Key)
                .ThenBy(x => x.Item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Item.Path, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .Select(x => x.Item)
                .ToList();

            return combined;
        }
    }

    public void Open(SearchResult result, bool reveal = false, bool preferShortcutItself = false)
    {
        if (result != null && PathPresence.MayStall(result.Path))
        {
            // ShellExecute on a dead share blocks. Keep that off the UI thread.
            var engine = _engine;
            var thread = new Thread(() =>
            {
                try
                {
                    NativeDesktop.Open(result, reveal, preferShortcutItself);
                    if (!reveal) engine?.RecordUsage(result);
                }
                catch (Exception ex)
                {
                    Logger.For("Search").Warn("打开网络路径失败：" + ex.Message);
                }
            })
            { IsBackground = true, Name = "STools.Open" };
            thread.Start();
            return;
        }

        NativeDesktop.Open(result, reveal, preferShortcutItself);
        if (!reveal) _engine?.RecordUsage(result);
    }

    public bool OpenElevated(SearchResult result)
    {
        bool started = NativeDesktop.OpenElevated(result);
        if (started) _engine?.RecordUsage(result);
        return started;
    }

    public bool HideResult(SearchResult result, bool children)
    {
        if (result == null || string.IsNullOrWhiteSpace(result.Path)) return false;

        // Guard against accidentally hiding an entire drive root (e.g. "C:\") when clicking "隐藏所在目录"!
        if (children && result.Kind == ResultKind.Folder)
        {
            string full = Path.GetFullPath(result.Path);
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) &&
                string.Equals(full.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("不能将整个磁盘根目录加入隐藏列表。");
            }
        }

        var candidate = new HiddenResult
        {
            Name = string.IsNullOrWhiteSpace(result.Name) ? Path.GetFileName(result.Path) : result.Name,
            Kind = result.Kind,
            Path = result.Path,
            IncludeChildren = children
        };

        bool exists = Settings.HiddenResults.Any(h =>
            string.Equals(h.Id, candidate.Id, StringComparison.OrdinalIgnoreCase) &&
            (h.IncludeChildren || !candidate.IncludeChildren));
        if (exists) return false;

        Settings.HiddenResults.RemoveAll(h => string.Equals(h.Id, candidate.Id, StringComparison.OrdinalIgnoreCase));
        Settings.HiddenResults.Add(candidate);
        SaveSettings();
        return true;
    }

    public void SetVisible(bool visible)
    {
        IndexMaintenance.SearchVisible = visible;
        if (_engine != null) _engine.SearchVisible = visible;
        _broker?.SetVisible(visible);
    }

    private void Publish(string status, CancellationToken token) =>
        _context.UiDispatcher.BeginInvoke(() =>
        {
            if (IsEnabled && !token.IsCancellationRequested)
            {
                Status = status;
                Changed?.Invoke();
            }
        });

    public void Disable()
    {
        IsEnabled = false;
        _context?.Hotkeys.Release(Key);
        StopAppShortcutWatchers();
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
        _maintenance?.Dispose();
        _maintenance = null;
        _broker?.Dispose();
        _broker = null;
        _engine?.Dispose();
        _engine = null;
        _ntfs?.Dispose();
        _ntfs = null;
        _watchScope = "";
        Status = "未开启";
        SetVisible(false);
        Changed?.Invoke();
    }

    public void Dispose() => Disable();
}
