using STools.Contracts;

namespace STools.Application;

public sealed class GeneralSettings
{
    public int SchemaVersion { get; set; } = 4;
    public Dictionary<string, bool> EnabledModules { get; set; } = new();
    public string Theme { get; set; } = "System";
    public bool StartAtLogin { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool TrayHintShown { get; set; }
    public bool CheckUpdates { get; set; }
    public DateTime LastUpdateCheck { get; set; }
    public double WindowWidth { get; set; } = 1000;
    public double WindowHeight { get; set; } = 630;
}

public sealed class ToolController : IDisposable
{
    private readonly IUiDispatcher _dispatcher;
    private readonly IHotkeyRegistry _hotkeys;
    private readonly ModuleSettingsStore _store;
    public bool GeneralReadFailed { get; private set; }
    private const string GeneralReadError = "无法读取 General.json，已暂停自动启用工具和保存通用设置。请重试读取或备份并重置。";
    private readonly List<ToolState> _tools = [];
    private readonly List<ModuleSettingsStore> _stores = [];
    private readonly object _transitionGate = new();
    private bool _disposed;

    public DataPaths Paths { get; }
    public SecretVault Secrets { get; }
    public HostHub Hub { get; }
    public GeneralSettings Settings { get; private set; }
    public IReadOnlyList<ToolState> Tools => _tools;
    public event Action? Changed;
    public event Action<string, string>? Notification;

    public ToolController(IUiDispatcher dispatcher, IHotkeyRegistry hotkeys, string? directory = null, HostHub? hub = null)
    {
        _dispatcher = dispatcher;
        _hotkeys = hotkeys;
        Paths = directory == null
            ? AppPaths.Current
            : new DataPaths(
                Directory.CreateDirectory(Path.GetFullPath(directory)).FullName,
                Directory.CreateDirectory(Path.GetFullPath(directory)).FullName,
                Directory.CreateDirectory(Path.Combine(Path.GetFullPath(directory), "Logs")).FullName);
        Secrets = new SecretVault(Paths.SettingsDirectory);
        Hub = hub ?? new HostHub();
        _store = new("General", Paths.SettingsDirectory);
        var status = _store.Read(out var settings, ApplicationJson.Default.GeneralSettings, copyCorruptFile: false);
        GeneralReadFailed = status == SettingsReadStatus.Failed || settings.EnabledModules == null;
        Settings = settings;
        Settings.EnabledModules ??= new();
        _store.SaveFailed += message => Notification?.Invoke("设置未保存", message);
    }

    public bool TryReloadGeneralSettings()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var status = _store.Read(out var settings, ApplicationJson.Default.GeneralSettings, copyCorruptFile: false);
        if (status == SettingsReadStatus.Failed || settings.EnabledModules == null) return false;
        Settings = settings;
        GeneralReadFailed = false;
        StartConfigured();
        Changed?.Invoke();
        return true;
    }

    public bool BackupAndResetGeneralSettings()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var fresh = new GeneralSettings();
        if (!_store.TrySaveWithBackup(fresh, ApplicationJson.Default.GeneralSettings)) return false;
        Settings = fresh;
        GeneralReadFailed = false;
        StartConfigured();
        Changed?.Invoke();
        return true;
    }

    public void Register(IToolService service)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_tools.Any(x => x.Service.Key == service.Key))
            throw new ArgumentException("重复的工具标识：" + service.Key);
        var state = new ToolState(service);
        var settings = new ModuleSettingsStore(service.Key, Paths.SettingsDirectory);
        settings.SaveFailed += error =>
        {
            state.Error = "设置未保存：" + error;
            Notification?.Invoke(service.DisplayName, state.Error);
            Changed?.Invoke();
        };
        _stores.Add(settings);
        _tools.Add(state);
        try
        {
            service.Initialize(new Context(
                Paths,
                settings,
                Secrets,
                Logger.For(service.Key),
                _dispatcher,
                _hotkeys,
                Hub,
                Hub,
                (title, message) => Notification?.Invoke(title, message)));
        }
        catch (Exception ex)
        {
            state.Error = ex.Message;
            Logger.For(service.Key).Error("初始化失败", ex);
        }
    }

    public void StartConfigured()
    {
        if (GeneralReadFailed)
        {
            Notification?.Invoke("通用设置读取失败", GeneralReadError);
            return;
        }
        foreach (var state in _tools)
        {
            if (state.Error == null &&
                state.Service.Category != ToolCategory.Management &&
                Settings.EnabledModules.GetValueOrDefault(state.Service.Key, state.Service.EnabledByDefault))
            {
                SetEnabled(state.Service.Key, true);
            }
        }
    }

    public ToolState Get(string key) => _tools.Single(x => x.Service.Key == key);
    public ToolState? TryGet(string key) => _tools.FirstOrDefault(x => x.Service.Key == key);

    public bool SetEnabled(string key, bool enabled)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (GeneralReadFailed)
        {
            Notification?.Invoke("通用设置读取失败", GeneralReadError);
            return false;
        }
        (string Title, string Message)? notify = null;
        bool result;
        lock (_transitionGate)
        {
            var state = Get(key);
            var service = state.Service;
            bool wasEnabled = service.IsEnabled;
            bool hadPreference = Settings.EnabledModules.TryGetValue(key, out bool previousPreference);
            try
            {
                if (enabled) service.Enable();
                else service.Disable();
                if (service.IsEnabled != enabled)
                    throw new InvalidOperationException("工具未能切换到请求的状态。");
                if (!hadPreference || previousPreference != enabled)
                {
                    Settings.EnabledModules[key] = enabled;
                    if (!_store.TrySave(Settings, ApplicationJson.Default.GeneralSettings))
                        throw new IOException("启用偏好未能保存，已恢复先前状态。");
                }
                state.Error = null;
                result = true;
            }
            catch (Exception ex)
            {
                try { if (wasEnabled) service.Enable(); else service.Disable(); }
                catch (Exception cleanup) { Logger.For(key).Error("恢复工具状态失败", cleanup); }
                if (hadPreference) Settings.EnabledModules[key] = previousPreference;
                else Settings.EnabledModules.Remove(key);
                state.Error = ex.Message;
                Logger.For(key).Error("切换工具失败", ex);
                notify = (service.DisplayName, ex.Message);
                result = false;
            }
        }
        if (notify is { } n) Notification?.Invoke(n.Title, n.Message);
        Changed?.Invoke();
        return result;
    }

    public bool SaveSettings() => !GeneralReadFailed && _store.TrySave(Settings, ApplicationJson.Default.GeneralSettings);
    public void Notify(string title, string message) => Notification?.Invoke(title, message);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var state in _tools.AsEnumerable().Reverse())
        {
            try { state.Service.Dispose(); }
            catch (Exception ex) { Logger.For(state.Service.Key).Error("退出清理失败", ex); }
            finally { _hotkeys.Release(state.Service.Key); }
        }
    }

    private sealed record Context(
        DataPaths Paths,
        ModuleSettingsStore Settings,
        SecretVault Secrets,
        Logger Log,
        IUiDispatcher UiDispatcher,
        IHotkeyRegistry Hotkeys,
        ISharedState SharedState,
        IHostSignals Signals,
        Action<string, string> Notify) : IToolContext
    {
        public void ShowNotification(string title, string message) => Notify(title, message);
    }
}

public sealed record ToolShortcut(Func<string> Read, Action<string>? Write = null)
{
    public CommandShortcut ToContract() => new(Read, Write);
}

public sealed record ToolAction(
    string Id,
    string ToolKey,
    string Label,
    Func<Task> Execute,
    ToolShortcut? Shortcut = null,
    bool InSearch = false,
    bool IsAi = false,
    bool AllowAutoEnable = false,
    string[]? Keywords = null);

public sealed class ActionCatalog(ToolController controller) : ICommandRegistry
{
    private readonly Dictionary<string, HostCommand> _commands = new(StringComparer.Ordinal);
    private readonly List<FileTargetCommand> _fileTargets = [];

    public IReadOnlyList<HostCommand> Commands => _commands.Values.ToArray();
    public IEnumerable<HostCommand> Actions => _commands.Values;
    public IReadOnlyList<FileTargetCommand> FileTargets => _fileTargets;

    public void Add(ToolAction action) => Register(new HostCommand(
        action.Id,
        action.ToolKey,
        action.Label,
        _ => action.Execute(),
        action.Shortcut?.ToContract(),
        action.InSearch,
        action.IsAi,
        action.AllowAutoEnable,
        action.Keywords));

    public void Register(HostCommand command) => _commands[command.Id] = command;

    public void RegisterFileTarget(FileTargetCommand target)
    {
        _fileTargets.RemoveAll(x => x.Id == target.Id);
        _fileTargets.Add(target);
    }

    public IEnumerable<(string ActionId, string Label, string Shortcut)> AllConfiguredShortcuts() =>
        _commands.Values
            .Where(c => c.Shortcut != null)
            .Select(c => (c.Id, c.Label, c.Shortcut!.Read()));

    public async Task ExecuteAsync(string id, CancellationToken ct = default)
    {
        if (!_commands.TryGetValue(id, out var action)) return;
        var state = controller.TryGet(action.ToolKey);
        if (state is { Enabled: false } && state.Service.Category != ToolCategory.Management)
        {
            if (action.AllowAutoEnable)
            {
                if (!controller.SetEnabled(action.ToolKey, true)) return;
            }
            else
            {
                controller.Notify(action.Label, "请先开启“" + state.Service.DisplayName + "”。");
                return;
            }
        }
        try { await action.Execute(ct); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Logger.For(action.ToolKey).Error("操作失败：" + id, ex);
            controller.Notify(action.Label, ex.Message);
        }
    }
}
