using System;
using System.Collections.Generic;

namespace STools.Contracts;

public enum ToolCategory
{
    Daily,
    Interconnect,
    Management
}

public interface IToolService : IDisposable
{
    string Key { get; }
    string DisplayName { get; }
    string Description { get; }
    string IconGlyph { get; }
    ToolCategory Category => ToolCategory.Daily;
    bool EnabledByDefault => false;
    bool IsEnabled { get; }
    void Initialize(IToolContext context);
    void Enable();
    void Disable();
}

public interface IToolContext
{
    DataPaths Paths { get; }
    ModuleSettingsStore Settings { get; }
    SecretVault Secrets { get; }
    Logger Log { get; }
    IUiDispatcher UiDispatcher { get; }
    IHotkeyRegistry Hotkeys { get; }
    ISharedState SharedState { get; }
    IHostSignals Signals { get; }
    void ShowNotification(string title, string message);
}

public enum DispatchPriority { Background, Input, Send, Idle }
public interface IUiDispatcher
{
    bool HasShutdownStarted { get; }
    void BeginInvoke(Action action, DispatchPriority priority = DispatchPriority.Background);
    void Invoke(Action action);
}

public sealed record HotkeyBinding(string Id, string Label, string Shortcut, Action? Execute = null);
public interface IHotkeyRegistry : IDisposable
{
    IReadOnlyList<HotkeyBinding> Bindings { get; }
    void Replace(string owner, IEnumerable<HotkeyBinding> bindings);
    void Release(string owner);
}

public sealed class ToolState(IToolService service)
{
    public IToolService Service { get; } = service;
    public bool Enabled => Service.IsEnabled;
    public string? Error { get; set; }
    public string Status => Error != null ? "需要处理" : Enabled ? "已开启" : "未开启";
}
