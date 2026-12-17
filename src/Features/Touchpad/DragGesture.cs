using System;
using System.Collections.Generic;
using System.Linq;

namespace STools.Features.Touchpad;

/// <summary>触控板上一个有效触点（已换算成毫米）。</summary>
internal readonly record struct Contact(uint Id, double XMm, double YMm);

/// <summary>手势输出：由调用方转成 SendInput。</summary>
internal interface IDragOutput
{
    bool Press();

    void Release();

    void Move(int dx, int dy);
}

/// <summary>
/// 三指拖动的状态机，逻辑移植自作者的 Win-Touchpad（src/main.cpp、docs/design.md）：
/// Idle → Armed（检测到 N 指，先不按键，避免三指轻点误触）→ Dragging（质心移动超过阈值后按下左键，之后按质心位移移动指针）→ 抬指松开。
/// 在原型基础上实现了设计文档路线图里的“抬指宽限期”：手指短暂离开后在宽限期内放回可以继续拖，适合长距离拖拽。
/// 与输入、时间源解耦，便于单元测试。
/// </summary>
internal sealed class DragGesture
{
    private enum State
    {
        Idle,
        Armed,
        Dragging,
        Lifted, // 拖动中手指离开，宽限期内
    }

    private readonly IDragOutput _output;
    private State _state = State.Idle;
    private uint[] _ids = Array.Empty<uint>();
    private double _lastX, _lastY, _travelled, _carryX, _carryY;
    private long _liftedAt;
    private uint[] _liftIds = Array.Empty<uint>();
    private double _liftX, _liftY, _liftTravelled;

    public DragGesture(IDragOutput output) => _output = output;

    public int Fingers { get; set; } = 3;

    /// <summary>指针速度：每毫米移动多少像素。</summary>
    public double PixelsPerMm { get; set; } = 12;

    /// <summary>移动多少毫米后才按下左键。</summary>
    public double StartThresholdMm { get; set; } = 1.0;

    /// <summary>抬指宽限期（毫秒），0 表示手指一离开就松开。</summary>
    public int LiftGraceMs { get; set; } = 350;

    public bool IsDragging => _state is State.Dragging or State.Lifted;

    public bool IsLifted => _state == State.Lifted;

    /// <summary>处理一帧触点；now 为单调时钟毫秒数。</summary>
    public void OnFrame(IReadOnlyList<Contact> contacts, long now)
    {
        // 启动前（Idle/Armed）与宽限期续接（Lifted）必须严格匹配指头数量，防止 4 指切换桌面误触 3 指拖动；
        // 已进入 Dragging 后允许 >= Fingers（如第 4 指误落）平滑重锚定而不跳变。
        var activeMatch = _state == State.Dragging
            ? contacts.Count >= Fingers
            : contacts.Count == Fingers;

        if (!activeMatch)
        {
            if (_state == State.Dragging && LiftGraceMs > 0)
            {
                _state = State.Lifted;
                _liftedAt = now;
                _liftIds = Array.Empty<uint>();
                _liftTravelled = 0;
            }
            else if (_state == State.Lifted)
            {
                if (contacts.Count == 0)
                {
                    _liftIds = Array.Empty<uint>();
                    _liftTravelled = 0;
                }
                else if (contacts.Count > Fingers)
                {
                    End();
                }
                else
                {
                    // 宽限期内若 1~2 指产生明显移动（如开始单指移动或双指滚动），立即松开左键以免拖跑窗口
                    var subIds = contacts.Select(c => c.Id).OrderBy(i => i).ToArray();
                    var sx = contacts.Average(c => c.XMm);
                    var sy = contacts.Average(c => c.YMm);
                    if (!subIds.SequenceEqual(_liftIds))
                    {
                        _liftIds = subIds;
                        _liftX = sx;
                        _liftY = sy;
                        _liftTravelled = 0;
                    }
                    else
                    {
                        _liftTravelled += Math.Sqrt((sx - _liftX) * (sx - _liftX) + (sy - _liftY) * (sy - _liftY));
                        _liftX = sx;
                        _liftY = sy;
                        if (_liftTravelled >= Math.Max(StartThresholdMm, 1.0))
                        {
                            End();
                        }
                    }
                }
            }
            else
            {
                End();
            }

            return;
        }

        var ids = contacts.Select(c => c.Id).OrderBy(i => i).ToArray();
        var cx = contacts.Average(c => c.XMm);
        var cy = contacts.Average(c => c.YMm);

        // 手指集合变化（含宽限期后放回）会让质心跳变：只重新锚定，这一帧不移动
        if (_state is State.Idle or State.Lifted || !ids.SequenceEqual(_ids))
        {
            _state = _state switch
            {
                State.Idle => State.Armed,
                State.Lifted => State.Dragging,
                _ => _state,
            };
            _ids = ids;
            _lastX = cx;
            _lastY = cy;
            _liftIds = Array.Empty<uint>();
            _liftTravelled = 0;
            return;
        }

        var dx = cx - _lastX;
        var dy = cy - _lastY;
        _lastX = cx;
        _lastY = cy;

        if (_state == State.Armed)
        {
            _travelled += Math.Sqrt(dx * dx + dy * dy);
            if (_travelled < StartThresholdMm)
            {
                return;
            }

            if (!_output.Press())
            {
                _state = State.Idle;
                _ids = Array.Empty<uint>();
                _liftIds = Array.Empty<uint>();
                _travelled = _carryX = _carryY = _liftTravelled = 0;
                return;
            }

            _state = State.Dragging;
        }

        // 亚像素累积：慢速移动也不丢精度
        var px = dx * PixelsPerMm + _carryX;
        var py = dy * PixelsPerMm + _carryY;
        var ix = (int)Math.Truncate(px);
        var iy = (int)Math.Truncate(py);
        _carryX = px - ix;
        _carryY = py - iy;
        if (ix != 0 || iy != 0)
        {
            _output.Move(ix, iy);
        }
    }

    /// <summary>定时调用：宽限期到了还没放回手指就松开。</summary>
    public void OnTick(long now)
    {
        if (_state == State.Lifted && now - _liftedAt >= LiftGraceMs)
        {
            End();
        }
    }

    /// <summary>结束拖动（手指离开、设备移除、模块关闭）。</summary>
    public void End()
    {
        if (_state is State.Dragging or State.Lifted)
        {
            _output.Release();
        }

        _state = State.Idle;
        _ids = Array.Empty<uint>();
        _liftIds = Array.Empty<uint>();
        _travelled = _carryX = _carryY = _liftTravelled = 0;
    }
}
