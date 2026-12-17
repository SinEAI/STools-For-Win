using System.Drawing;
using System.Runtime.InteropServices;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.Interconnect;

public enum ScreenEdge : byte
{
    Left = 0,
    Right = 1,
    Top = 2,
    Bottom = 3
}

/// <summary>
/// Dedicated low-level mouse/keyboard hook thread, mounted ONLY when Key/Mouse Sharing is active.
/// All outbound network/FFI calls are dispatched via a coalescing lock-free-friendly background queue so
/// WH_MOUSE_LL / WH_KEYBOARD_LL NEVER block on FFI or TCP I/O.
/// </summary>
internal sealed class KvmWindowsHook : IDisposable
{
    public const byte OpEnter = 1;
    public const byte OpLeave = 2;
    public const byte OpRelease = 3;
    public const byte OpTakeBack = 4;
    public const byte OpPointerMove = 5;
    public const byte OpPointerButton = 6;
    public const byte OpScroll = 7;
    public const byte OpKey = 8;

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const uint MsgReturnLocal = 0x8001;
    private const uint MsgSwitchPeer = 0x8002;
    private const uint MsgWarpCursor = 0x8003;
    private static readonly ushort[] OsModifierVks = [0x10, 0x11, 0x12, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];
    private const int WM_QUIT = 0x0012;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MBUTTONUP = 0x0208;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const int WM_XBUTTONUP = 0x020C;
    private const int WM_MOUSEHWHEEL = 0x020E;

    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint LLKHF_EXTENDED = 0x00000001;
    private const uint LLKHF_INJECTED = 0x00000010;
    private const nint SelfInjectedMarker = 0x534C4B56; // 'SLKV'
    private const int MaxOutboundQueue = 512;

    // Physical modifier bitmask tracked inside WH_KEYBOARD_LL (immune to swallowed keys not updating GetAsyncKeyState!)
    private const uint PhysLCtrl = 1 << 0;
    private const uint PhysRCtrl = 1 << 1;
    private const uint PhysLAlt = 1 << 2;
    private const uint PhysRAlt = 1 << 3;
    private const uint PhysLShift = 1 << 4;
    private const uint PhysRShift = 1 << 5;
    private const uint PhysLWin = 1 << 6;
    private const uint PhysRWin = 1 << 7;

    private readonly ISharedState _sharedState;
    private readonly Action<string, byte, byte, float> _sendEdge;
    private readonly Action<string, int, int> _sendMove;
    private readonly Action<string, byte, bool> _sendButton;
    private readonly Action<string, int, int> _sendScroll;
    private readonly Action<string, ushort, bool> _sendKey;
    private readonly Action<string?, ScreenEdge>? _onControlStateChanged;

    internal interface IReceiverInput
    {
        Point Move(Point target);
        void Button(byte button, bool down);
        void Wheel(bool vertical, int delta);
        void Key(ushort vk, bool down, bool extended);
    }

    private sealed class WindowsReceiverInput : IReceiverInput
    {
        public Point Move(Point target)
        {
            SetCursorPos(target.X, target.Y);
            return GetCursorPos(out var actual) ? actual : target;
        }
        public void Button(byte button, bool down) => InjectMouseButton(button, down);
        public void Wheel(bool vertical, int delta) => InjectMouseWheel(vertical, delta);
        public void Key(ushort vk, bool down, bool extended) => InjectKey(vk, down, extended);
    }

    private readonly object _inputGate = new();
    private readonly IReceiverInput _input;
    private readonly Action? _resetSessions;
    private volatile bool _retired;
    private volatile bool _outResetPending;
    private int _signalDisposed;
    private HashSet<string> _readyPeers = [];
    private readonly object _lock = new();
    private (string PeerId, ScreenEdge Side)[] _activeTargets = [];
    private Thread? _hookThread;
    private uint _hookThreadId;
    private HookProc? _mouseProc;
    private HookProc? _keyProc;

    // Dedicated async outbound sender with move coalescing
    private readonly object _outLock = new();
    private readonly Queue<OutboundPacket> _outQueue = new();
    private readonly AutoResetEvent _outSignal = new(false);
    private Thread? _outThread;
    private volatile bool _outDraining;
    private volatile bool _outStopping;
    private string? _pendingMovePeer;
    private int _pendingMoveDx;
    private int _pendingMoveDy;

    private string? _controllingPeerId;
    private ScreenEdge _controllingSide = ScreenEdge.Right;
    private string? _controlledByPeerId;
    private ScreenEdge _returnEdge;
    private Point _anchor;
    private Point _remoteCursor;
    private int _localButtonsDown;
    private uint _physicalMods;
    private readonly HashSet<ushort> _sentKeysDown = [];
    private readonly HashSet<byte> _injectedButtonsDown = [];
    private readonly HashSet<ushort> _injectedKeysDown = [];
    private long _switchCooldownUntil;
    private double _scrollRemainderX;
    private double _scrollRemainderY;
    private ScreenEdge? _edgePushSide;
    private int _edgePushAccum;
    private long _edgePushTick;
    private readonly HashSet<ushort> _osDownAtEnter = new();
    private readonly HashSet<ushort> _swallowedOsUp = new();
    private int _warpX, _warpY;

    public bool BlockWhileDragging { get; set; } = true;
    public bool EdgeCornerGuard { get; set; } = true;
    public HotkeyChord ReturnLocalChord { get; set; } = new(HotkeyChord.ModCtrl | HotkeyChord.ModAlt, 0x70); // Ctrl+Alt+F1
    public HotkeyChord SwitchPeerChord { get; set; } = new(HotkeyChord.ModCtrl | HotkeyChord.ModAlt, 0x71);  // Ctrl+Alt+F2

    public KvmWindowsHook(
        ISharedState sharedState,
        Action<string, byte, byte, float> sendEdge,
        Action<string, int, int> sendMove,
        Action<string, byte, bool> sendButton,
        Action<string, int, int> sendScroll,
        Action<string, ushort, bool> sendKey,
        Action<string?, ScreenEdge>? onControlStateChanged = null, IReceiverInput? receiverInput = null, Action? resetSessions = null)
    {
        _input = receiverInput ?? new WindowsReceiverInput();
        _resetSessions = resetSessions;
        _sharedState = sharedState;
        _sendEdge = sendEdge;
        _sendMove = sendMove;
        _sendButton = sendButton;
        _sendScroll = sendScroll;
        _sendKey = sendKey;
        _onControlStateChanged = onControlStateChanged;
    }

    /// <summary>Updates the cached list of connected desktop peers with KVM permission. Called on state changes, never inside hooks.</summary>
    public void UpdateActiveTargets(IReadOnlyList<(string PeerId, ScreenEdge Side)> targets)
    {
        lock (_inputGate) UpdateTargetsLocked(targets);
    }

    private void UpdateTargetsLocked(IReadOnlyList<(string PeerId, ScreenEdge Side)> targets)
    {
        _readyPeers = targets.Select(t => t.PeerId).ToHashSet(StringComparer.Ordinal);
        var copy = targets.DistinctBy(t => t.Side).ToArray();
        if (_controlledByPeerId is { } controller && !_readyPeers.Contains(controller))
            ReturnLocalLocked();
        string? releasePeer = null;
        lock (_lock)
        {
            _activeTargets = copy;
            if (_controllingPeerId != null && !Array.Exists(copy, t => t.PeerId == _controllingPeerId))
            {
                releasePeer = _controllingPeerId;
                _controllingPeerId = null;
                _switchCooldownUntil = Environment.TickCount64 + 280;
            }
        }
        if (releasePeer != null)
        {
            ReleaseSwallowedLocalKeys();
            ReleaseSentKeysForPeer(releasePeer);
            EnqueuePacket(OutboundPacket.Edge(releasePeer, OpRelease, 0, 0f));
            NotifyControlChanged(null, ScreenEdge.Right);
        }
    }

    public void Start()
    {
        if (_hookThread != null) return;
        StartOutbound();

        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hookThread = new Thread(() => RunHookLoop(ready)) { IsBackground = true, Name = "STools.SLink.KvmHooks" };
        _hookThread.Start();
        try { ready.Task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult(); }
        catch (TimeoutException ex) { throw new InvalidOperationException("键鼠钩子启动超时。", ex); }
    }

    internal void StartOutbound()
    {
        if (_outThread != null) return;
        _outDraining = false;
        _outStopping = false;
        _outThread = new Thread(() =>
        {
            try { RunOutboundLoop(); }
            finally { if (_outStopping) DisposeOutSignal(); }
        }) { IsBackground = true, Name = "STools.SLink.KvmOutbox" };
        _outThread.Start();
    }

    internal int PendingOutboundCount { get { lock (_outLock) return _outQueue.Count; } }

    public void ReturnLocal()
    {
        lock (_inputGate) ReturnLocalLocked();
    }

    private void ReturnLocalLocked()
    {
        string? prevControlling;
        string? prevControlled;
        lock (_lock)
        {
            prevControlling = _controllingPeerId;
            prevControlled = _controlledByPeerId;
            _controllingPeerId = null;
            _controlledByPeerId = null;
            _scrollRemainderX = 0;
            _scrollRemainderY = 0;
            _switchCooldownUntil = Environment.TickCount64 + 350;
        }
        ReleaseAllInjectedInputs();
        ReleaseSwallowedLocalKeys();
        if (prevControlling != null)
        {
            ReleaseSentKeysForPeer(prevControlling);
            EnqueuePacket(OutboundPacket.Edge(prevControlling, OpRelease, 0, 0f));
            NotifyControlChanged(null, ScreenEdge.Right);
        }
        if (prevControlled != null) EnqueuePacket(OutboundPacket.Edge(prevControlled, OpTakeBack, 0, 0f));
    }

    public void SwitchToActivePeer()
    {
        lock (_inputGate)
        {
            if (_retired || _outResetPending) return;
            if (_controlledByPeerId != null) ReturnLocalLocked();
            SwitchPeerLocked();
        }
    }

    private void SwitchPeerLocked()
    {
        string? prevControlling = null;
        (string PeerId, ScreenEdge Side)? nextTarget = null;
        Point anchor = default;
        var monitors = GetMonitorRects();
        var curPos = GetCurrentCursorOrCenter(monitors);

        lock (_lock)
        {
            if (_activeTargets.Length == 0)
            {
                if (_controllingPeerId != null)
                {
                    prevControlling = _controllingPeerId;
                    _controllingPeerId = null;
                    _switchCooldownUntil = Environment.TickCount64 + 350;
                }
            }
            else if (_controllingPeerId == null)
            {
                nextTarget = _activeTargets[0];
            }
            else
            {
                int idx = Array.FindIndex(_activeTargets, t => t.PeerId == _controllingPeerId);
                prevControlling = _controllingPeerId;
                if (idx >= 0 && idx + 1 < _activeTargets.Length)
                    nextTarget = _activeTargets[idx + 1];
                else
                {
                    _controllingPeerId = null;
                    _switchCooldownUntil = Environment.TickCount64 + 350;
                }
            }

            if (nextTarget is { } chosen)
            {
                anchor = ComputeAnchorForPoint(monitors, curPos);
                _anchor = anchor;
                _controllingPeerId = chosen.PeerId;
                _controllingSide = chosen.Side;
                _returnEdge = Opposite(chosen.Side);
            }
        }

        if (prevControlling != null)
        {
            ReleaseSwallowedLocalKeys();
            ReleaseSentKeysForPeer(prevControlling);
            EnqueuePacket(OutboundPacket.Edge(prevControlling, OpRelease, 0, 0f));
        }

        if (nextTarget is { } target)
        {
            CaptureOsDownKeys();
            SetCursorPos(anchor.X, anchor.Y);
            if (GetCursorPos(out var actual)) lock (_lock) _anchor = actual;
            EnqueuePacket(OutboundPacket.Edge(target.PeerId, OpEnter, (byte)Opposite(target.Side), 0.5f));
            NotifyControlChanged(target.PeerId, target.Side);
        }
        else if (prevControlling != null)
        {
            NotifyControlChanged(null, ScreenEdge.Right);
        }
    }

    public void HandleIncoming(string peerId, byte op, int a, int b, float ratio, byte flags)
    {
        lock (_inputGate)
        {
            if (_retired || !_readyPeers.Contains(peerId)) return;
            switch (op)
            {
                case OpEnter:
                    if (_outResetPending || a is < 0 or > 3 || !float.IsFinite(ratio) || _controlledByPeerId == peerId) return;
                    lock (_lock)
                    {
                        if (_controlledByPeerId != null || _controllingPeerId != null || Environment.TickCount64 < _switchCooldownUntil)
                        {
                            EnqueuePacket(OutboundPacket.Edge(peerId, OpTakeBack, 0, 0f));
                            return;
                        }
                        _controlledByPeerId = peerId;
                        _returnEdge = (ScreenEdge)a;
                        _scrollRemainderX = _scrollRemainderY = 0;
                    }
                    _remoteCursor = _input.Move(EntryPointForMonitors(GetMonitorRects(), _returnEdge, Math.Clamp(ratio, 0, 1)));
                    break;
                case OpLeave:
                case OpTakeBack:
                    ScreenEdge previousSide;
                    lock (_lock)
                    {
                        if (_controllingPeerId != peerId) return;
                        previousSide = _controllingSide;
                        _controllingPeerId = null;
                        _switchCooldownUntil = Environment.TickCount64 + 280;
                    }
                    ReleaseSwallowedLocalKeys();
                    ReleaseSentKeysForPeer(peerId);
                    NotifyControlChanged(null, ScreenEdge.Right);
                    if (op == OpLeave && float.IsFinite(ratio))
                        _input.Move(EntryPointForMonitors(GetMonitorRects(), previousSide, Math.Clamp(ratio, 0, 1)));
                    break;
                case OpRelease:
                    if (_controlledByPeerId != peerId) return;
                    EndIncomingControl();
                    break;
                default:
                    if (_controlledByPeerId != peerId) return;
                    ApplyIncomingInput(peerId, op, a, b, flags);
                    break;
            }
        }
    }

    private void EndIncomingControl()
    {
        lock (_lock)
        {
            _controlledByPeerId = null;
            _switchCooldownUntil = Environment.TickCount64 + 280;
            _scrollRemainderX = _scrollRemainderY = 0;
        }
        ReleaseAllInjectedInputs();
    }

    private void ApplyIncomingInput(string peerId, byte op, int a, int b, byte flags)
    {
        switch (op)
        {
            case OpPointerMove:
                var monitors = GetMonitorRects();
                int nx = (int)Math.Clamp((long)_remoteCursor.X + a, int.MinValue, int.MaxValue);
                int ny = (int)Math.Clamp((long)_remoteCursor.Y + b, int.MinValue, int.MaxValue);
                if (CrossesOuterEdge(monitors, _returnEdge, nx, ny, guardCorners: false, out var ratio, out _))
                {
                    EndIncomingControl();
                    EnqueuePacket(OutboundPacket.Edge(peerId, OpLeave, 0, ratio));
                }
                else _remoteCursor = _input.Move(ClampToMonitors(monitors, _remoteCursor, nx, ny));
                break;
            case OpPointerButton:
                if (a is < 1 or > 5) return;
                byte button = (byte)a;
                if (b != 0) _injectedButtonsDown.Add(button);
                else if (!_injectedButtonsDown.Remove(button)) return;
                _input.Button(button, b != 0);
                break;
            case OpScroll:
                if (flags != 0)
                {
                    a = AccumulateWheel(ref _scrollRemainderX, a);
                    b = AccumulateWheel(ref _scrollRemainderY, b);
                }
                if (b != 0) _input.Wheel(true, b);
                if (a != 0) _input.Wheel(false, a);
                break;
            case OpKey:
                var usage = (ushort)a;
                var vk = HidKeyMap.HidToVk(usage, out bool extended);
                if (vk == 0) return;
                if (b != 0) _injectedKeysDown.Add(usage);
                else if (!_injectedKeysDown.Remove(usage)) return;
                _input.Key(vk, b != 0, extended);
                break;
        }
    }

    private static int AccumulateWheel(ref double remainder, int delta)
    {
        double value = Math.Clamp(remainder + delta * 2.5, int.MinValue, int.MaxValue);
        int whole = (int)value;
        remainder = value - whole;
        return whole;
    }

    private void ReleaseAllInjectedInputs()
    {
        byte[] buttons;
        ushort[] keys;
        lock (_lock)
        {
            buttons = _injectedButtonsDown.Count > 0 ? _injectedButtonsDown.ToArray() : [];
            keys = _injectedKeysDown.Count > 0 ? _injectedKeysDown.ToArray() : [];
            _injectedButtonsDown.Clear();
            _injectedKeysDown.Clear();
        }
        foreach (var btn in buttons) _input.Button(btn, false);
        foreach (var hid in keys)
        {
            ushort vk = HidKeyMap.HidToVk(hid, out bool ext);
            if (vk != 0) _input.Key(vk, false, ext);
        }
    }

    private void ReleaseSentKeysForPeer(string peerId)
    {
        ushort[] sent;
        lock (_lock)
        {
            sent = _sentKeysDown.Count > 0 ? _sentKeysDown.ToArray() : [];
            _sentKeysDown.Clear();
        }
        foreach (var hid in sent)
            EnqueuePacket(OutboundPacket.Key(peerId, hid, false));
    }

    private void EnqueueMove(string peerId, int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        lock (_outLock)
        {
            if (_outStopping || _outResetPending) return;
            if (_pendingMovePeer == peerId)
            {
                _pendingMoveDx += dx;
                _pendingMoveDy += dy;
            }
            else
            {
                if (_pendingMovePeer != null && (_pendingMoveDx != 0 || _pendingMoveDy != 0))
                    EnqueuePacketLocked(OutboundPacket.Move(_pendingMovePeer, _pendingMoveDx, _pendingMoveDy));
                _pendingMovePeer = peerId;
                _pendingMoveDx = dx;
                _pendingMoveDy = dy;
            }
        }
        SignalOutbox();
    }

    private void EnqueuePacket(OutboundPacket packet)
    {
        lock (_outLock)
        {
            if (_outStopping || _outResetPending) return;
            FlushPendingMoveLocked();
            EnqueuePacketLocked(packet);
        }
        SignalOutbox();
    }

    private void FlushPendingMoveLocked()
    {
        if (_pendingMovePeer != null && (_pendingMoveDx != 0 || _pendingMoveDy != 0))
        {
            EnqueuePacketLocked(OutboundPacket.Move(_pendingMovePeer, _pendingMoveDx, _pendingMoveDy));
        }
        _pendingMovePeer = null;
        _pendingMoveDx = 0;
        _pendingMoveDy = 0;
    }

    private void EnqueuePacketLocked(OutboundPacket packet)
    {
        if (_outResetPending) return;
        if (_outQueue.Count >= MaxOutboundQueue)
        {
            if (packet.Kind is PacketKind.Move or PacketKind.Scroll) return;
            // A lost key-up can stick on the peer. Replace the backlog with one full release
            // for the sessions which actually received control, and immediately return local control.
            _outQueue.Clear();
            _pendingMovePeer = null;
            _pendingMoveDx = _pendingMoveDy = 0;
            _outResetPending = true;
            _outQueue.Enqueue(new OutboundPacket { Kind = PacketKind.Reset });
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_inputGate)
                    if (!_retired && _outResetPending) ReturnLocalLocked();
            });
            return;
        }
        _outQueue.Enqueue(packet);
    }

    private void RunOutboundLoop()
    {
        while (!_outStopping)
        {
            OutboundPacket? next = null;
            lock (_outLock)
            {
                if (_outQueue.Count > 0)
                {
                    next = _outQueue.Dequeue();
                }
                else if (_pendingMovePeer != null && (_pendingMoveDx != 0 || _pendingMoveDy != 0))
                {
                    next = OutboundPacket.Move(_pendingMovePeer, _pendingMoveDx, _pendingMoveDy);
                    _pendingMovePeer = null;
                    _pendingMoveDx = 0;
                    _pendingMoveDy = 0;
                }
                else if (_outDraining)
                {
                    break;
                }
            }

            if (next is { } pkt)
            {
                try
                {
                    switch (pkt.Kind)
                    {
                        case PacketKind.Reset:
                            try
                            {
                                ReturnLocal();
                                _resetSessions?.Invoke();
                            }
                            finally { lock (_outLock) _outResetPending = false; }
                            break;
                        case PacketKind.Edge:
                            _sendEdge(pkt.PeerId, pkt.ByteA, pkt.ByteB, pkt.Ratio);
                            break;
                        case PacketKind.Move:
                            _sendMove(pkt.PeerId, pkt.IntA, pkt.IntB);
                            break;
                        case PacketKind.Button:
                            _sendButton(pkt.PeerId, pkt.ByteA, pkt.BoolVal);
                            break;
                        case PacketKind.Scroll:
                            _sendScroll(pkt.PeerId, pkt.IntA, pkt.IntB);
                            break;
                        case PacketKind.Key:
                            _sendKey(pkt.PeerId, pkt.UshortVal, pkt.BoolVal);
                            break;
                    }
                }
                catch { /* Peer disconnected or transient send error; core notifies state_changed */ }
            }
            else
            {
                _outSignal.WaitOne(250);
            }
        }
    }

    private void RunHookLoop(TaskCompletionSource ready)
    {
        try
        {
            _hookThreadId = GetCurrentThreadId();
            _ = PeekMessage(out _, 0, 0, 0, 0);
            if (_retired) return;
            _mouseProc = OnMouseHook;
            _keyProc = OnKeyHook;
            nint mod = GetModuleHandle(null);
            RunWithHooks(
                () => SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, mod, 0),
                () => SetWindowsHookEx(WH_KEYBOARD_LL, _keyProc, mod, 0),
                handle => UnhookWindowsHookEx(handle),
                () =>
                {
                    if (_retired) return;
                    ready.TrySetResult();
                    PumpHookMessages();
                });
        }
        catch (Exception ex) when (!ready.Task.IsCompleted)
        {
            ready.TrySetException(ex);
        }
        finally { _hookThreadId = 0; }
    }

    internal static void RunWithHooks(Func<nint> installMouse, Func<nint> installKeyboard, Action<nint> remove, Action pump)
    {
        nint mouse = installMouse();
        if (mouse == 0) throw new InvalidOperationException($"鼠标钩子安装失败（系统错误 {Marshal.GetLastPInvokeError()}）。");
        nint keyboard = 0;
        try
        {
            keyboard = installKeyboard();
            if (keyboard == 0) throw new InvalidOperationException($"键盘钩子安装失败（系统错误 {Marshal.GetLastPInvokeError()}）。");
            pump();
        }
        finally
        {
            if (keyboard != 0) remove(keyboard);
            remove(mouse);
        }
    }

    private void PumpHookMessages()
    {
        while (GetMessage(out var msg, 0, 0, 0) > 0)
        {
            // Posted after the hook proc returns. SetCursorPos/SendInput must not run on the hook stack.
            if (msg.Msg == MsgReturnLocal) { ReturnLocal(); continue; }
            if (msg.Msg == MsgSwitchPeer) { SwitchToActivePeer(); continue; }
            if (msg.Msg == MsgWarpCursor)
            {
                bool active;
                lock (_lock) active = _controllingPeerId != null;
                if (active)
                {
                    SetCursorPos(Volatile.Read(ref _warpX), Volatile.Read(ref _warpY));
                    if (GetCursorPos(out var actual))
                    {
                        lock (_lock)
                        {
                            if (_controllingPeerId != null) _anchor = actual;
                        }
                    }
                }
                continue;
            }
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
    }

    private nint OnMouseHook(int code, nint wp, nint lp)
    {
        if (code < 0) return CallNextHookEx(0, code, wp, lp);
        var info = Marshal.PtrToStructure<MsLlHookStruct>(lp);
        if (info.ExtraInfo == SelfInjectedMarker)
            return CallNextHookEx(0, code, wp, lp);

        bool externalInjected = (info.Flags & LLMHF_INJECTED) != 0 && info.ExtraInfo != _sharedState.TouchpadInjectionMarker;
        if (externalInjected)
            return CallNextHookEx(0, code, wp, lp);

        int msg = wp.ToInt32();
        UpdateLocalButtonMask(msg);

        string? controlling;
        string? controlled;
        Point anchor;
        (string PeerId, ScreenEdge Side)[] targets;
        long cooldownUntil;
        lock (_lock)
        {
            controlling = _controllingPeerId;
            controlled = _controlledByPeerId;
            anchor = _anchor;
            targets = _activeTargets;
            cooldownUntil = _switchCooldownUntil;
        }

        if (controlled != null && msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN)
        {
            PostHook(MsgReturnLocal);
            return CallNextHookEx(0, code, wp, lp);
        }

        if (controlling != null)
        {
            switch (msg)
            {
                case WM_MOUSEMOVE:
                    // WH_MOUSE_LL delivers proposed cursor position before OS applies it;
                    // comparing against actual GetCursorPos() yields exact relative delta even if UIPI/UAC blocked SetCursorPos!
                    Point origin = GetCursorPos(out var actualCur) ? actualCur : anchor;
                    int dx = info.Pt.X - origin.X;
                    int dy = info.Pt.Y - origin.Y;
                    if (dx != 0 || dy != 0) EnqueueMove(controlling, dx, dy);
                    return 1;
                case WM_LBUTTONDOWN: EnqueuePacket(OutboundPacket.Button(controlling, 1, true)); return 1;
                case WM_LBUTTONUP: EnqueuePacket(OutboundPacket.Button(controlling, 1, false)); return 1;
                case WM_RBUTTONDOWN: EnqueuePacket(OutboundPacket.Button(controlling, 2, true)); return 1;
                case WM_RBUTTONUP: EnqueuePacket(OutboundPacket.Button(controlling, 2, false)); return 1;
                case WM_MBUTTONDOWN: EnqueuePacket(OutboundPacket.Button(controlling, 3, true)); return 1;
                case WM_MBUTTONUP: EnqueuePacket(OutboundPacket.Button(controlling, 3, false)); return 1;
                case WM_XBUTTONDOWN:
                {
                    ushort xbtn = (ushort)((info.MouseData >> 16) & 0xFFFF);
                    if (xbtn is 1 or 2) EnqueuePacket(OutboundPacket.Button(controlling, (byte)(3 + xbtn), true));
                    return 1;
                }
                case WM_XBUTTONUP:
                {
                    ushort xbtn = (ushort)((info.MouseData >> 16) & 0xFFFF);
                    if (xbtn is 1 or 2) EnqueuePacket(OutboundPacket.Button(controlling, (byte)(3 + xbtn), false));
                    return 1;
                }
                case WM_MOUSEWHEEL: EnqueuePacket(OutboundPacket.Scroll(controlling, 0, (short)((info.MouseData >> 16) & 0xFFFF))); return 1;
                case WM_MOUSEHWHEEL: EnqueuePacket(OutboundPacket.Scroll(controlling, (short)((info.MouseData >> 16) & 0xFFFF), 0)); return 1;
            }
            return 1;
        }

        if (!_outResetPending && controlled == null && msg == WM_MOUSEMOVE && targets.Length > 0 && Environment.TickCount64 >= cooldownUntil)
        {
            bool dragging = BlockWhileDragging && (_localButtonsDown != 0 || _sharedState.PointerGestureActive);
            if (!dragging)
            {
                bool guard = EdgeCornerGuard;
                var monitors = GetMonitorRects();
                bool hitAnyEdge = false;
                foreach (var target in targets)
                {
                    if (CrossesOuterEdge(monitors, target.Side, info.Pt.X, info.Pt.Y, guard, out float ratio, out int overshoot))
                    {
                        hitAnyEdge = true;
                        if (guard)
                        {
                            long now = Environment.TickCount64;
                            if (_edgePushSide != target.Side || now - _edgePushTick > 380)
                            {
                                _edgePushSide = target.Side;
                                _edgePushAccum = 0;
                            }
                            _edgePushTick = now;
                            _edgePushAccum += Math.Max(0, overshoot);
                            // Require 10px of deliberate push beyond screen boundary so casual scrollbar/edge hovers never misfire!
                            if (_edgePushAccum < 10)
                                break;
                        }
                        _edgePushSide = null;
                        _edgePushAccum = 0;

                        Point nextAnchor = ComputeAnchorForPoint(monitors, info.Pt);
                        lock (_lock)
                        {
                            if (_controlledByPeerId != null || _controllingPeerId != null || !_activeTargets.Contains(target))
                                break;
                            _controllingPeerId = target.PeerId;
                            _controllingSide = target.Side;
                            _returnEdge = Opposite(target.Side);
                            _anchor = nextAnchor;
                            _physicalMods = SnapshotOsModifiers();
                            CaptureOsDownKeysLocked();
                        }
                        PostWarp(nextAnchor.X, nextAnchor.Y);
                        EnqueuePacket(OutboundPacket.Edge(target.PeerId, OpEnter, (byte)Opposite(target.Side), ratio));
                        NotifyControlChanged(target.PeerId, target.Side);
                        return 1;
                    }
                }
                if (!hitAnyEdge && _edgePushAccum > 0)
                {
                    // Reset accumulated push when cursor moves back inward away from the screen edge
                    var mon = PickContainingMonitor(monitors, info.Pt);
                    if (info.Pt.X > mon.Left + 4 && info.Pt.X < mon.Right - 5 && info.Pt.Y > mon.Top + 4 && info.Pt.Y < mon.Bottom - 5)
                    {
                        _edgePushSide = null;
                        _edgePushAccum = 0;
                    }
                }
            }
        }

        return CallNextHookEx(0, code, wp, lp);
    }

    private nint OnKeyHook(int code, nint wp, nint lp)
    {
        if (code < 0) return CallNextHookEx(0, code, wp, lp);
        var info = Marshal.PtrToStructure<KbdLlHookStruct>(lp);
        if (info.ExtraInfo == SelfInjectedMarker || (info.Flags & LLKHF_INJECTED) != 0)
            return CallNextHookEx(0, code, wp, lp);

        int msg = wp.ToInt32();
        bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
        ushort vk = (ushort)info.VkCode;

        UpdatePhysicalModifierMask(vk, down);

        string? controlling;
        lock (_lock) controlling = _controllingPeerId;
        if (controlling == null) return CallNextHookEx(0, code, wp, lp);

        // Match BOTH ReturnLocalChord (Ctrl+Alt+F1) and SwitchPeerChord (Ctrl+Alt+F2) using our physical modifier state!
        if (down && vk == ReturnLocalChord.Key && MatchesPhysicalModifiers(ReturnLocalChord.Modifiers))
        {
            PostHook(MsgReturnLocal);
            return 1;
        }
        if (down && vk == SwitchPeerChord.Key && MatchesPhysicalModifiers(SwitchPeerChord.Modifiers))
        {
            PostHook(MsgSwitchPeer);
            return 1;
        }

        if (!down) NoteSwallowedOsUp(vk);
        bool extended = (info.Flags & LLKHF_EXTENDED) != 0;
        ushort hid = HidKeyMap.VkToHid(vk, extended);
        if (hid != 0)
        {
            lock (_lock)
            {
                if (down) _sentKeysDown.Add(hid);
                else _sentKeysDown.Remove(hid);
            }
            EnqueuePacket(OutboundPacket.Key(controlling, hid, down));
        }
        return 1;
    }

    private void UpdatePhysicalModifierMask(ushort vk, bool down)
    {
        uint bit = vk switch
        {
            0xA2 => PhysLCtrl,
            0xA3 => PhysRCtrl,
            0x11 => PhysLCtrl,
            0xA4 => PhysLAlt,
            0xA5 => PhysRAlt,
            0x12 => PhysLAlt,
            0xA0 => PhysLShift,
            0xA1 => PhysRShift,
            0x10 => PhysLShift,
            0x5B => PhysLWin,
            0x5C => PhysRWin,
            _ => 0u
        };
        if (bit == 0) return;
        if (down) _physicalMods |= bit;
        else _physicalMods &= ~bit;
    }

    private void PostHook(uint message)
    {
        if (_hookThreadId != 0)
            PostThreadMessage(_hookThreadId, (int)message, 0, 0);
    }

    private void PostWarp(int x, int y)
    {
        Volatile.Write(ref _warpX, x);
        Volatile.Write(ref _warpY, y);
        PostHook(MsgWarpCursor);
    }

    private void CaptureOsDownKeys()
    {
        lock (_lock) CaptureOsDownKeysLocked();
    }

    private void CaptureOsDownKeysLocked()
    {
        _osDownAtEnter.Clear();
        _swallowedOsUp.Clear();
        foreach (ushort vk in OsModifierVks)
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                _osDownAtEnter.Add(vk);
        }
    }

    private void NoteSwallowedOsUp(ushort vk)
    {
        lock (_lock)
        {
            if (_osDownAtEnter.Contains(vk))
                _swallowedOsUp.Add(vk);
        }
    }

    private void ReleaseSwallowedLocalKeys()
    {
        ushort[] ups;
        lock (_lock)
        {
            ups = _swallowedOsUp.Count == 0 ? [] : _swallowedOsUp.ToArray();
            _swallowedOsUp.Clear();
            _osDownAtEnter.Clear();
        }
        foreach (ushort vk in ups)
            _input.Key(vk, false, vk is 0xA3 or 0xA5 or 0x5C);
    }

    private static uint SnapshotOsModifiers()
    {
        uint m = 0;
        if ((GetAsyncKeyState(0xA2) & 0x8000) != 0) m |= PhysLCtrl;
        if ((GetAsyncKeyState(0xA3) & 0x8000) != 0) m |= PhysRCtrl;
        if ((GetAsyncKeyState(0xA4) & 0x8000) != 0) m |= PhysLAlt;
        if ((GetAsyncKeyState(0xA5) & 0x8000) != 0) m |= PhysRAlt;
        if ((GetAsyncKeyState(0xA0) & 0x8000) != 0) m |= PhysLShift;
        if ((GetAsyncKeyState(0xA1) & 0x8000) != 0) m |= PhysRShift;
        if ((GetAsyncKeyState(0x5B) & 0x8000) != 0) m |= PhysLWin;
        if ((GetAsyncKeyState(0x5C) & 0x8000) != 0) m |= PhysRWin;
        return m;
    }

    private bool MatchesPhysicalModifiers(uint mods)
    {
        bool ctrl = (_physicalMods & (PhysLCtrl | PhysRCtrl)) != 0;
        bool alt = (_physicalMods & (PhysLAlt | PhysRAlt)) != 0;
        bool shift = (_physicalMods & (PhysLShift | PhysRShift)) != 0;
        bool win = (_physicalMods & (PhysLWin | PhysRWin)) != 0;
        return MatchesModifierMask(mods, ctrl, alt, shift, win);
    }

    internal static bool MatchesModifierMask(uint mods, bool ctrl, bool alt, bool shift, bool win) =>
        ctrl == ((mods & HotkeyChord.ModCtrl) != 0) &&
        alt == ((mods & HotkeyChord.ModAlt) != 0) &&
        shift == ((mods & HotkeyChord.ModShift) != 0) &&
        win == ((mods & HotkeyChord.ModWin) != 0);

    private static Rectangle[] GetMonitorRects()
    {
        var list = new List<Rectangle>(4);
        EnumDisplayMonitors(0, 0, (nint _, nint _, ref NativeRect rect, nint _) =>
        {
            int w = rect.Right - rect.Left;
            int h = rect.Bottom - rect.Top;
            if (w > 0 && h > 0) list.Add(new Rectangle(rect.Left, rect.Top, w, h));
            return true;
        }, 0);
        if (list.Count == 0) list.Add(DesktopCapture.VirtualBounds);
        return list.ToArray();
    }

    private static Point GetCurrentCursorOrCenter(Rectangle[] monitors)
    {
        if (GetCursorPos(out var pt)) return pt;
        var m = monitors[0];
        return new Point(m.Left + m.Width / 2, m.Top + m.Height / 2);
    }

    private static Rectangle PickContainingMonitor(Rectangle[] monitors, Point pt)
    {
        foreach (var m in monitors)
            if (m.Contains(pt)) return m;
        // Pick nearest monitor by clamped distance so off-edge coordinates still land on a real display
        Rectangle best = monitors[0];
        long bestDist = long.MaxValue;
        foreach (var m in monitors)
        {
            int cx = Math.Clamp(pt.X, m.Left, m.Right - 1);
            int cy = Math.Clamp(pt.Y, m.Top, m.Bottom - 1);
            long d = (long)(pt.X - cx) * (pt.X - cx) + (long)(pt.Y - cy) * (pt.Y - cy);
            if (d < bestDist) { bestDist = d; best = m; }
        }
        return best;
    }

    /// <summary>
    /// Places the relative-motion anchor inside a REAL monitor rectangle (never a multi-monitor dead zone!)
    /// while preserving generous unclipped mouse travel headroom in every direction.
    /// </summary>
    private static Point ComputeAnchorForPoint(Rectangle[] monitors, Point currentPt)
    {
        var mon = PickContainingMonitor(monitors, currentPt);
        int insetX = Math.Min(Math.Max(mon.Width / 4, 64), Math.Min(mon.Width / 2, 260));
        int insetY = Math.Min(Math.Max(mon.Height / 4, 64), Math.Min(mon.Height / 2, 260));
        return new Point(
            Math.Clamp(mon.Right - insetX, mon.Left + 1, mon.Right - 2),
            Math.Clamp(mon.Bottom - insetY, mon.Top + 1, mon.Bottom - 2));
    }

    private static Point ClampToMonitors(Rectangle[] monitors, Point prev, int nx, int ny)
    {
        var candidate = new Point(nx, ny);
        foreach (var m in monitors)
            if (m.Contains(candidate)) return candidate;
        // If stepping across a dead-zone corner, clamp to the nearest real monitor (preferring target direction)
        var targetMon = PickContainingMonitor(monitors, candidate);
        if (!targetMon.Contains(prev))
        {
            var prevMon = PickContainingMonitor(monitors, prev);
            // If moving diagonally onto another monitor is valid, allow landing on targetMon; otherwise keep inside prevMon
            int tx = Math.Clamp(nx, targetMon.Left, targetMon.Right - 1);
            int ty = Math.Clamp(ny, targetMon.Top, targetMon.Bottom - 1);
            int px = Math.Clamp(nx, prevMon.Left, prevMon.Right - 1);
            int py = Math.Clamp(ny, prevMon.Top, prevMon.Bottom - 1);
            long dTarget = (long)(nx - tx) * (nx - tx) + (long)(ny - ty) * (ny - ty);
            long dPrev = (long)(nx - px) * (nx - px) + (long)(ny - py) * (ny - py);
            return dTarget < dPrev ? new Point(tx, ty) : new Point(px, py);
        }
        return new Point(
            Math.Clamp(nx, targetMon.Left, targetMon.Right - 1),
            Math.Clamp(ny, targetMon.Top, targetMon.Bottom - 1));
    }

    private void NotifyControlChanged(string? peerId, ScreenEdge side)
    {
        try { _onControlStateChanged?.Invoke(peerId, side); }
        catch { }
    }

    internal static bool CrossesOuterEdge(
        Rectangle[] monitors,
        ScreenEdge edge,
        int x,
        int y,
        bool guardCorners,
        out float ratio,
        out int overshoot)
    {
        var mon = PickContainingMonitor(monitors, new Point(x, y));
        int cornerDeadPx = guardCorners
            ? Math.Clamp(Math.Min(mon.Width, mon.Height) / 16, 24, 48)
            : 0;
        overshoot = 0;

        switch (edge)
        {
            case ScreenEdge.Left when x <= mon.Left:
                if (monitors.Any(o => o != mon && o.Right >= mon.Left - 2 && o.Right <= mon.Left + 2 && y >= o.Top && y < o.Bottom))
                {
                    ratio = 0.5f;
                    return false;
                }
                if (cornerDeadPx > 0 && (y < mon.Top + cornerDeadPx || y >= mon.Bottom - cornerDeadPx))
                {
                    ratio = 0.5f;
                    return false;
                }
                overshoot = mon.Left - x;
                ratio = Math.Clamp((y - mon.Top) / (float)Math.Max(1, mon.Height), 0f, 1f);
                return true;

            case ScreenEdge.Right when x >= mon.Right - 1:
                if (monitors.Any(o => o != mon && o.Left >= mon.Right - 2 && o.Left <= mon.Right + 2 && y >= o.Top && y < o.Bottom))
                {
                    ratio = 0.5f;
                    return false;
                }
                if (cornerDeadPx > 0 && (y < mon.Top + cornerDeadPx || y >= mon.Bottom - cornerDeadPx))
                {
                    ratio = 0.5f;
                    return false;
                }
                overshoot = x - (mon.Right - 1);
                ratio = Math.Clamp((y - mon.Top) / (float)Math.Max(1, mon.Height), 0f, 1f);
                return true;

            case ScreenEdge.Top when y <= mon.Top:
                if (monitors.Any(o => o != mon && o.Bottom >= mon.Top - 2 && o.Bottom <= mon.Top + 2 && x >= o.Left && x < o.Right))
                {
                    ratio = 0.5f;
                    return false;
                }
                if (cornerDeadPx > 0 && (x < mon.Left + cornerDeadPx || x >= mon.Right - cornerDeadPx))
                {
                    ratio = 0.5f;
                    return false;
                }
                overshoot = mon.Top - y;
                ratio = Math.Clamp((x - mon.Left) / (float)Math.Max(1, mon.Width), 0f, 1f);
                return true;

            case ScreenEdge.Bottom when y >= mon.Bottom - 1:
                if (monitors.Any(o => o != mon && o.Top >= mon.Bottom - 2 && o.Top <= mon.Bottom + 2 && x >= o.Left && x < o.Right))
                {
                    ratio = 0.5f;
                    return false;
                }
                if (cornerDeadPx > 0 && (x < mon.Left + cornerDeadPx || x >= mon.Right - cornerDeadPx))
                {
                    ratio = 0.5f;
                    return false;
                }
                overshoot = y - (mon.Bottom - 1);
                ratio = Math.Clamp((x - mon.Left) / (float)Math.Max(1, mon.Width), 0f, 1f);
                return true;

            default:
                ratio = 0.5f;
                return false;
        }
    }

    private static Point EntryPointForMonitors(Rectangle[] monitors, ScreenEdge edge, float ratio)
    {
        ratio = Math.Clamp(ratio, 0.02f, 0.98f);
        const int inset = 6;
        Rectangle mon = edge switch
        {
            ScreenEdge.Left => monitors.OrderBy(m => m.Left).First(),
            ScreenEdge.Right => monitors.OrderByDescending(m => m.Right).First(),
            ScreenEdge.Top => monitors.OrderBy(m => m.Top).First(),
            _ => monitors.OrderByDescending(m => m.Bottom).First()
        };
        return edge switch
        {
            ScreenEdge.Left => new Point(mon.Left + inset, mon.Top + (int)(mon.Height * ratio)),
            ScreenEdge.Right => new Point(mon.Right - 1 - inset, mon.Top + (int)(mon.Height * ratio)),
            ScreenEdge.Top => new Point(mon.Left + (int)(mon.Width * ratio), mon.Top + inset),
            _ => new Point(mon.Left + (int)(mon.Width * ratio), mon.Bottom - 1 - inset)
        };
    }

    private void UpdateLocalButtonMask(int msg)
    {
        switch (msg)
        {
            case WM_LBUTTONDOWN: _localButtonsDown |= 1; break;
            case WM_LBUTTONUP: _localButtonsDown &= ~1; break;
            case WM_RBUTTONDOWN: _localButtonsDown |= 2; break;
            case WM_RBUTTONUP: _localButtonsDown &= ~2; break;
            case WM_MBUTTONDOWN: _localButtonsDown |= 4; break;
            case WM_MBUTTONUP: _localButtonsDown &= ~4; break;
        }
    }

    private static ScreenEdge Opposite(ScreenEdge edge) => edge switch
    {
        ScreenEdge.Left => ScreenEdge.Right,
        ScreenEdge.Right => ScreenEdge.Left,
        ScreenEdge.Top => ScreenEdge.Bottom,
        _ => ScreenEdge.Top
    };

    private static void InjectMouseButton(byte button, bool down)
    {
        uint flags = (button, down) switch
        {
            (1, true) => 0x0002u,
            (1, false) => 0x0004u,
            (2, true) => 0x0008u,
            (2, false) => 0x0010u,
            (3, true) => 0x0020u,
            (3, false) => 0x0040u,
            (4, true) => 0x0080u,  // MOUSEEVENTF_XDOWN (XBUTTON1)
            (4, false) => 0x0100u, // MOUSEEVENTF_XUP   (XBUTTON1)
            (5, true) => 0x0080u,  // MOUSEEVENTF_XDOWN (XBUTTON2)
            (5, false) => 0x0100u, // MOUSEEVENTF_XUP   (XBUTTON2)
            _ => 0u
        };
        if (flags == 0) return;
        var input = new InputUnion { Type = 0 };
        input.Mouse.Flags = flags;
        if (button == 4) input.Mouse.MouseData = 1;
        else if (button == 5) input.Mouse.MouseData = 2;
        input.Mouse.ExtraInfo = SelfInjectedMarker;
        SendInput(1, ref input, Marshal.SizeOf<InputUnion>());
    }

    private static void InjectMouseWheel(bool vertical, int delta)
    {
        var input = new InputUnion { Type = 0 };
        input.Mouse.Flags = vertical ? 0x0800u : 0x01000u;
        input.Mouse.MouseData = unchecked((uint)delta);
        input.Mouse.ExtraInfo = SelfInjectedMarker;
        SendInput(1, ref input, Marshal.SizeOf<InputUnion>());
    }

    private static void InjectKey(ushort vk, bool down, bool extended)
    {
        var input = new InputUnion { Type = 1 };
        input.Keyboard.Vk = vk;
        input.Keyboard.Scan = (ushort)MapVirtualKey(vk, 0);
        input.Keyboard.Flags = (down ? 0u : 0x0002u) | (extended ? 0x0001u : 0u);
        input.Keyboard.ExtraInfo = SelfInjectedMarker;
        SendInput(1, ref input, Marshal.SizeOf<InputUnion>());
    }

    public void Dispose()
    {
        lock (_inputGate)
        {
            if (_retired) return;
            _retired = true;
        }
        // 1. Stop hooks first so no new outbound events are generated
        var t = Interlocked.Exchange(ref _hookThread, null);
        if (t != null)
        {
            if (_hookThreadId != 0) PostThreadMessage(_hookThreadId, WM_QUIT, 0, 0);
            t.Join(TimeSpan.FromSeconds(2));
        }

        // 2. Enqueue OpRelease / OpTakeBack and release any local injected keys/buttons
        ReturnLocal();

        // 3. Drain outbound queue (so OpRelease actually hits the wire!) before stopping the worker
        _outDraining = true;
        SignalOutbox();
        var outT = Interlocked.Exchange(ref _outThread, null);
        if (outT != null && !outT.Join(TimeSpan.FromSeconds(1)))
        {
            _outStopping = true;
            SignalOutbox();
            outT.Join(TimeSpan.FromSeconds(1));
        }
        _outStopping = true;
        if (outT == null || !outT.IsAlive) DisposeOutSignal();
    }

    private void SignalOutbox()
    {
        try { _outSignal.Set(); }
        catch (ObjectDisposedException) when (_outStopping) { }
    }

    private void DisposeOutSignal()
    {
        if (Interlocked.Exchange(ref _signalDisposed, 1) == 0) _outSignal.Dispose();
    }

    private enum PacketKind : byte { Edge, Move, Button, Scroll, Key, Reset }

    private readonly struct OutboundPacket
    {
        public PacketKind Kind { get; init; }
        public string PeerId { get; init; }
        public byte ByteA { get; init; }
        public byte ByteB { get; init; }
        public int IntA { get; init; }
        public int IntB { get; init; }
        public float Ratio { get; init; }
        public ushort UshortVal { get; init; }
        public bool BoolVal { get; init; }

        public static OutboundPacket Edge(string peerId, byte op, byte edge, float ratio) =>
            new() { Kind = PacketKind.Edge, PeerId = peerId, ByteA = op, ByteB = edge, Ratio = ratio };
        public static OutboundPacket Move(string peerId, int dx, int dy) =>
            new() { Kind = PacketKind.Move, PeerId = peerId, IntA = dx, IntB = dy };
        public static OutboundPacket Button(string peerId, byte btn, bool down) =>
            new() { Kind = PacketKind.Button, PeerId = peerId, ByteA = btn, BoolVal = down };
        public static OutboundPacket Scroll(string peerId, int dx, int dy) =>
            new() { Kind = PacketKind.Scroll, PeerId = peerId, IntA = dx, IntB = dy };
        public static OutboundPacket Key(string peerId, ushort hid, bool down) =>
            new() { Kind = PacketKind.Key, PeerId = peerId, UshortVal = hid, BoolVal = down };
    }

    private delegate nint HookProc(int code, nint wp, nint lp);
    private delegate bool MonitorEnumProc(nint hMonitor, nint hdc, ref NativeRect rect, nint lparam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg { public nint Hwnd; public uint Msg; public nuint W; public nint L; public uint Time; public Point Pt; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct { public Point Pt; public uint MouseData; public uint Flags; public uint Time; public nint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct { public uint VkCode; public uint ScanCode; public uint Flags; public uint Time; public nint ExtraInfo; }

    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct InputUnion
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public MouseInputData Mouse;
        [FieldOffset(8)] public KeyboardInputData Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputData { public int Dx, Dy; public uint MouseData, Flags, Time; public nint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInputData { public ushort Vk, Scan; public uint Flags, Time; public nint ExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProc proc, nint mod, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hhk, int code, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern int GetMessage(out NativeMsg msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out NativeMsg msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMsg msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessage(ref NativeMsg msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint tid, int msg, nint wp, nint lp);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point pt);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc proc, nint data);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, ref InputUnion inputs, int size);
    [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint mapType);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
}
