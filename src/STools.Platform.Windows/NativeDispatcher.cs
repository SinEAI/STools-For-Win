using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using STools.Contracts;

namespace STools.Platform.Windows;

public sealed class NativeDispatcher : IUiDispatcher, IDisposable
{
    [ThreadStatic] private static NativeDispatcher? _current;
    public static NativeDispatcher CurrentDispatcher => _current ??= new();
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly NativeMessageWindow _window = new(new("STools.Dispatch") { ParentWindow = -3 });
    private volatile bool _hasShutdownStarted;
    public bool HasShutdownStarted { get => _hasShutdownStarted; private set => _hasShutdownStarted = value; }
    private NativeDispatcher() => _window.AddHook(Message);
    private nint Message(nint h, int m, nint w, nint l, ref bool handled)
    {
        if (m == 0x8001)
        {
            handled = true;
            // Cap per-message drain so chained BeginInvoke work can never starve GetMessage / Win32 input.
            int budget = 64;
            while (budget-- > 0 && _queue.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { Logger.For("Dispatch").Error("后台操作失败", ex); }
            }
            if (!_queue.IsEmpty && !HasShutdownStarted)
                _window.Post(0x8001);
        }
        return 0;
    }
    public void BeginInvoke(Action action, DispatchPriority priority = DispatchPriority.Background)
    {
        if (HasShutdownStarted) return;
        _queue.Enqueue(action);
        _window.Post(0x8001);
    }
    public void Invoke(Action action)
    {
        if (Environment.CurrentManagedThreadId == _threadId) { action(); return; }
        if (HasShutdownStarted) return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(() => { try { action(); completion.TrySetResult(); } catch (Exception ex) { completion.TrySetException(ex); } });
        completion.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    public static void Run()
    {
        var dispatcher = CurrentDispatcher;
        while (!dispatcher.HasShutdownStarted && GetMessage(out var msg, 0, 0, 0) > 0)
        { TranslateMessage(ref msg); DispatchMessage(ref msg); }
        dispatcher.Dispose();
    }
    public void BeginInvokeShutdown(DispatchPriority priority = DispatchPriority.Send) => BeginInvoke(InvokeShutdown, priority);
    public void InvokeShutdown() { if(Environment.CurrentManagedThreadId!=_threadId){BeginInvoke(InvokeShutdown);return;} HasShutdownStarted = true; PostQuitMessage(0); }
    public void Dispose() { HasShutdownStarted = true; _window.Dispose(); if (_current == this) _current = null; }
    [StructLayout(LayoutKind.Sequential)] private struct MessageData { public nint Window; public uint Message; public nuint W; public nint L; public uint Time; public int X,Y; public uint Private; }
    [DllImport("user32.dll")] private static extern int GetMessage(out MessageData message, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MessageData message);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref MessageData message);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
}

public sealed class DispatchTimer : IDisposable
{
    private readonly TimeSpan _interval;
    private readonly IUiDispatcher _dispatcher;
    private readonly EventHandler _tick;
    private System.Threading.Timer? _timer;
    private long _generation;
    public bool IsEnabled => _timer != null;
    public DispatchTimer(TimeSpan interval, DispatchPriority priority, EventHandler tick, IUiDispatcher dispatcher)
    { _interval = interval; _dispatcher = dispatcher; _tick = tick; }
    public void Start()
    {
        Stop(); var generation = ++_generation;
        _timer = new System.Threading.Timer(_ => _dispatcher.BeginInvoke(() =>
        { if (IsEnabled && _generation == generation) _tick(this, EventArgs.Empty); }), null, _interval, _interval);
    }
    public void Stop() { ++_generation; Interlocked.Exchange(ref _timer, null)?.Dispose(); }
    public void Dispose() => Stop();
}
