using System.Diagnostics;

namespace STools.Desktop.NativeUi;

/// <summary>
/// Frame-rate-independent critically-damped exponential scroll accumulator.
/// Supports both notched mouse wheels (silky damped glide) and high-resolution precision touchpads (crisp immediate tracking).
/// Stops automatically once settled so idle CPU usage stays 0%.
/// </summary>
internal sealed class SmoothScroll
{
    public float Current { get; private set; }
    public float Target { get; private set; }
    public float Max { get; private set; }

    private float _stiffness = 22f;
    private long _lastTick;

    public bool IsAnimating => MathF.Abs(Target - Current) > 0.25f;

    public void Clamp(float max)
    {
        Max = Math.Max(0f, max);
        Target = Math.Clamp(Target, 0f, Max);
        Current = Math.Clamp(Current, 0f, Max);
        if (!IsAnimating) Current = Target;
    }

    public void JumpTo(float value)
    {
        float v = Math.Clamp(value, 0f, Max);
        Current = v;
        Target = v;
        _lastTick = 0;
    }

    public void Reset()
    {
        Current = 0f;
        Target = 0f;
        Max = 0f;
        _lastTick = 0;
    }

    /// <summary>Applies a raw WM_MOUSEWHEEL delta (120 per standard wheel notch).</summary>
    public bool AddWheelDelta(int wheelDelta, float pxPerNotch)
    {
        if (wheelDelta == 0 || Max <= 0.5f) return false;
        // Precision touchpads emit fine deltas (< 120); track tightly with higher stiffness.
        bool fine = Math.Abs(wheelDelta) < 120;
        _stiffness = fine ? 38f : 22f;
        float deltaPx = -(wheelDelta / 120f) * pxPerNotch;
        float prevTarget = Target;
        Target = Math.Clamp(Target + deltaPx, 0f, Max);
        if (MathF.Abs(Target - Current) <= 0.25f)
        {
            Current = Target;
            return false;
        }
        // Always stamp now so the first timer tick uses accurate elapsed dt
        if (_lastTick == 0 || MathF.Abs(prevTarget - Current) <= 0.25f)
            _lastTick = Stopwatch.GetTimestamp();
        return true;
    }

    /// <summary>Smoothly glides to a specific scroll offset (e.g. keyboard focus or programmatic scroll).</summary>
    public bool AnimateTo(float value, float stiffness = 24f)
    {
        float target = Math.Clamp(value, 0f, Max);
        _stiffness = stiffness;
        Target = target;
        if (MathF.Abs(Target - Current) <= 0.25f)
        {
            Current = Target;
            return false;
        }
        if (_lastTick == 0) _lastTick = Stopwatch.GetTimestamp();
        return true;
    }

    /// <summary>Advances one frame. Returns true if Current changed.</summary>
    public bool Step(long nowTick)
    {
        if (!IsAnimating)
        {
            _lastTick = 0;
            return false;
        }
        float dt = _lastTick == 0
            ? (1f / 120f)
            : (float)((nowTick - _lastTick) / (double)Stopwatch.Frequency);
        _lastTick = nowTick;
        dt = Math.Clamp(dt, 0.001f, 0.05f);

        float alpha = 1f - MathF.Exp(-_stiffness * dt);
        float next = Current + (Target - Current) * alpha;
        if (MathF.Abs(Target - next) < 0.25f)
        {
            Current = Target;
            _lastTick = 0;
        }
        else
        {
            Current = next;
        }
        return true;
    }
}

/// <summary>
/// Frame-rate-independent critically-damped exponential scalar for crisp high-frequency popup feel
/// (height transitions, selection bar glide, and subtle entrance fade/rise). Zero idle CPU once settled.
/// </summary>
internal sealed class SmoothValue
{
    private readonly float _epsilon;
    private float _stiffness = 32f;
    private long _lastTick;

    public float Current { get; private set; }
    public float Target { get; private set; }
    public bool IsAnimating => MathF.Abs(Target - Current) > _epsilon;

    public SmoothValue(float initial = 0f, float epsilon = 0.25f)
    {
        Current = initial;
        Target = initial;
        _epsilon = Math.Max(0.001f, epsilon);
    }

    public void JumpTo(float value)
    {
        Current = value;
        Target = value;
        _lastTick = 0;
    }

    public bool AnimateTo(float target, float stiffness = 32f)
    {
        _stiffness = stiffness;
        Target = target;
        if (!IsAnimating)
        {
            Current = target;
            _lastTick = 0;
            return false;
        }
        if (_lastTick == 0)
            _lastTick = Stopwatch.GetTimestamp();
        return true;
    }

    public bool Step(long nowTick)
    {
        if (!IsAnimating)
        {
            _lastTick = 0;
            return false;
        }
        float dt = _lastTick == 0
            ? (1f / 120f)
            : (float)((nowTick - _lastTick) / (double)Stopwatch.Frequency);
        _lastTick = nowTick;
        dt = Math.Clamp(dt, 0.001f, 0.05f);

        float alpha = 1f - MathF.Exp(-_stiffness * dt);
        float next = Current + (Target - Current) * alpha;
        if (MathF.Abs(Target - next) <= _epsilon)
        {
            Current = Target;
            _lastTick = 0;
        }
        else
        {
            Current = next;
        }
        return true;
    }
}
