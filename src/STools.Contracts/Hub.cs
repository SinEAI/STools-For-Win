using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace STools.Contracts;

public sealed record CommandShortcut(Func<string> Read, Action<string>? Write = null);

public sealed record HostCommand(
    string Id,
    string ToolKey,
    string Label,
    Func<CancellationToken, Task> Execute,
    CommandShortcut? Shortcut = null,
    bool InSearch = false,
    bool IsAi = false,
    bool AllowAutoEnable = false,
    string[]? Keywords = null);

public sealed record FileTargetSubItem(
    string Id,
    string Label,
    Func<IReadOnlyList<string>, CancellationToken, Task> ExecuteFiles);

public sealed record FileTargetCommand(
    string Id,
    string ToolKey,
    string Label,
    string IconGlyph,
    Func<bool> IsAvailable,
    Func<IReadOnlyList<string>, CancellationToken, Task> ExecuteFiles,
    Func<IReadOnlyList<FileTargetSubItem>>? ResolveSubItems = null);

/// <summary>槽位 1：模块对外动作与文件消费能力注册表。</summary>
public interface ICommandRegistry
{
    IReadOnlyList<HostCommand> Commands { get; }
    IReadOnlyList<FileTargetCommand> FileTargets { get; }
    void Register(HostCommand command);
    void RegisterFileTarget(FileTargetCommand target);
    Task ExecuteAsync(string id, CancellationToken ct = default);
}

/// <summary>槽位 2：微秒级无锁共享状态槽（供输入钩子、防回环剪贴板等高频协同使用）。</summary>
public interface ISharedState
{
    nint TouchpadInjectionMarker { get; }
    bool PointerGestureActive { get; }
    void SetPointerGestureActive(bool active);
    void MarkRemoteClipboardWrite(string fingerprint, string sourceDeviceName);
    bool TryConsumeRemoteClipboardOrigin(string fingerprint, out string? sourceDeviceName);
}

/// <summary>槽位 3：宿主协调信号（截图前浮窗避让、休眠恢复、主题切换）。</summary>
public interface IHostSignals
{
    /// <summary>订阅截图前避让回调；若回调实际隐藏了某个可见浮窗则返回 true。</summary>
    IDisposable OnBeforeScreenCapture(Func<bool> hideIfVisible);
    bool NotifyBeforeScreenCapture();
    void RecordPopupHidden();
    long LastPopupHiddenTick { get; }

    event Action? SystemResumed;
    void RaiseSystemResumed();

    event Action? DisplayChanged;
    void RaiseDisplayChanged();

    event Action? ThemeChanged;
    void RaiseThemeChanged();
}

/// <summary>本机通用底座内部的轻量三槽位沟通中心（零业务耦合，不跨 Rust 边界）。</summary>
public sealed class HostHub : ISharedState, IHostSignals
{
    public nint TouchpadInjectionMarker => 0x53545444;

    private int _pointerGestureActive;
    private long _lastPopupHiddenTick;
    private readonly object _echoLock = new();
    private readonly LinkedList<(string Fingerprint, string Source, long ExpiresTick)> _echoes = new();
    private readonly List<Func<bool>> _captureListeners = new();
    private readonly object _signalLock = new();

    public long LastPopupHiddenTick => Interlocked.Read(ref _lastPopupHiddenTick);
    public void RecordPopupHidden() => Interlocked.Exchange(ref _lastPopupHiddenTick, Environment.TickCount64);

    public bool PointerGestureActive => Volatile.Read(ref _pointerGestureActive) != 0;

    public void SetPointerGestureActive(bool active) =>
        Interlocked.Exchange(ref _pointerGestureActive, active ? 1 : 0);

    public void MarkRemoteClipboardWrite(string fingerprint, string sourceDeviceName)
    {
        if (string.IsNullOrEmpty(fingerprint)) return;
        long now = Environment.TickCount64;
        lock (_echoLock)
        {
            PruneEchoes(now);
            _echoes.AddFirst((fingerprint, sourceDeviceName, now + 8_000));
            while (_echoes.Count > 16) _echoes.RemoveLast();
        }
    }

    public bool TryConsumeRemoteClipboardOrigin(string fingerprint, out string? sourceDeviceName)
    {
        sourceDeviceName = null;
        if (string.IsNullOrEmpty(fingerprint)) return false;
        long now = Environment.TickCount64;
        lock (_echoLock)
        {
            PruneEchoes(now);
            for (var node = _echoes.First; node != null; node = node.Next)
            {
                if (string.Equals(node.Value.Fingerprint, fingerprint, StringComparison.Ordinal))
                {
                    sourceDeviceName = node.Value.Source;
                    return true;
                }
            }
        }
        return false;
    }

    private void PruneEchoes(long now)
    {
        while (_echoes.Last is { } tail && tail.Value.ExpiresTick < now)
            _echoes.RemoveLast();
    }

    public IDisposable OnBeforeScreenCapture(Func<bool> hideIfVisible)
    {
        lock (_signalLock) _captureListeners.Add(hideIfVisible);
        return new Unsubscriber(() => { lock (_signalLock) _captureListeners.Remove(hideIfVisible); });
    }

    public bool NotifyBeforeScreenCapture()
    {
        Func<bool>[] snapshot;
        lock (_signalLock) snapshot = _captureListeners.ToArray();
        bool anyHid = false;
        foreach (var listener in snapshot)
        {
            try { if (listener()) anyHid = true; }
            catch (Exception ex) { Logger.For("Hub").Warn("截图避让回调异常", ex); }
        }
        if (anyHid) RecordPopupHidden();
        return anyHid;
    }

    public event Action? SystemResumed;
    public void RaiseSystemResumed() => SystemResumed?.Invoke();

    public event Action? DisplayChanged;
    public void RaiseDisplayChanged() => DisplayChanged?.Invoke();

    public event Action? ThemeChanged;
    public void RaiseThemeChanged() => ThemeChanged?.Invoke();

    private sealed class Unsubscriber(Action dispose) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) dispose(); }
    }
}
