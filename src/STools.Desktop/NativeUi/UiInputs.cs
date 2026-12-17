using System.Diagnostics;
using System.Drawing;
using SinE.Icons;
using SinE.Tokens;
using SinE.Typography;
using STools.Platform.Windows;

namespace STools.Desktop.NativeUi;

/// <summary>
/// Sharp 0px 36x18 DIP toggle switch matching SinE-Win draw_toggle:
/// Off = bg.recessed + border.control + ink.secondary square thumb;
/// On  = accent.bg + focus.ring border + focus.ring square thumb (HighContrast: accent.fill / accent.ink).
/// Motion uses SinE-Tokens 140ms standard cubic bezier and respects reduced motion.
/// </summary>
internal sealed class UiToggle : UiElement
{
    private bool _isOn;
    private float _knobPos;
    private float _animFrom;
    private long _animStartTick;
    private bool _animating;

    public bool IsOn
    {
        get => _isOn;
        set
        {
            if (_isOn == value) return;
            _isOn = value;
            if (!_animating) _knobPos = value ? 1f : 0f;
        }
    }

    public Action<bool> Changed { get; }
    public bool Quiet { get; set; }

    public UiToggle(bool initial, Action<bool> changed)
    {
        _isOn = initial;
        _knobPos = initial ? 1f : 0f;
        Changed = changed;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) => new(36f, 18f);

    private static Color LerpColor(Color a, Color b, float t)
    {
        float k = Math.Clamp(t, 0f, 1f);
        return Color.FromArgb(
            (int)MathF.Round(a.A + (b.A - a.A) * k),
            (int)MathF.Round(a.R + (b.R - a.R) * k),
            (int)MathF.Round(a.G + (b.G - a.G) * k),
            (int)MathF.Round(a.B + (b.B - a.B) * k));
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        if (_animating)
        {
            if (!SineMotion.SystemAnimationsEnabled())
            {
                _knobPos = _isOn ? 1f : 0f;
                _animating = false;
            }
            else
            {
                float elapsed = (float)((Stopwatch.GetTimestamp() - _animStartTick) / (double)Stopwatch.Frequency);
                float p = Math.Clamp(elapsed / SineMotion.ControlSec, 0f, 1f);
                float eased = SineMotion.Standard(p);
                float target = _isOn ? 1f : 0f;
                _knobPos = _animFrom + (target - _animFrom) * eased;
                if (p >= 1f) { _knobPos = target; _animating = false; }
                else ctx.FrameHasActiveAnimation = true;
            }
        }

        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        bool hov = ctx.Hovered == this && Enabled;
        float pos = Math.Clamp(_knobPos, 0f, 1f);
        bool on = pos >= 0.5f;

        Color bg, brd, thumb;
        if (t.HighContrast)
        {
            bg = !Enabled ? t.BgSubtle : (on && !Quiet ? t.AccentFill : t.BgRecessed);
            brd = !Enabled ? t.BorderSubtle : (on && !Quiet ? t.FocusRing : (hov ? t.BorderStrong : t.BorderControl));
            thumb = !Enabled ? t.InkDisabled : (on && !Quiet ? t.AccentInk : t.InkPrimary);
        }
        else if (Quiet)
        {
            bg = !Enabled ? t.BgSubtle : (hov ? t.BgSubtle : t.BgRecessed);
            brd = !Enabled ? t.BorderSubtle : (hov ? t.BorderStrong : t.BorderControl);
            thumb = !Enabled ? t.InkDisabled : t.InkTertiary;
        }
        else
        {
            Color offBg = hov ? t.BgSubtle : t.BgRecessed;
            bg = !Enabled ? t.BgSubtle : LerpColor(offBg, t.AccentBg, pos);
            brd = !Enabled ? t.BorderSubtle : LerpColor(hov ? t.BorderStrong : t.BorderControl, t.FocusRing, pos);
            thumb = !Enabled ? t.InkDisabled : LerpColor(t.InkSecondary, t.FocusRing, pos);
        }

        NativeDraw.FillRect(g, sr, bg);
        NativeDraw.StrokeInsetBox(g, sr, 1, brd);

        float pad = MathF.Max(2f, MathF.Round(3f * s));
        float thumbSz = MathF.Max(4f, MathF.Round(sr.Height - pad * 2f));
        float x0 = MathF.Round(sr.X) + pad;
        float x1 = MathF.Round(sr.Right) - pad - thumbSz;
        float kx = MathF.Round(x0 + (x1 - x0) * pos);
        NativeDraw.FillRect(g, new RectangleF(kx, MathF.Round(sr.Y) + pad, thumbSz, thumbSz), thumb);
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick) => Toggle(ctx);

    public void Toggle(UiContext ctx)
    {
        if (!Enabled) return;
        _animFrom = _knobPos;
        _isOn = !_isOn;
        if (SineMotion.SystemAnimationsEnabled())
        {
            _animStartTick = Stopwatch.GetTimestamp();
            _animating = true;
            ctx.RequestAnimation();
        }
        else
        {
            _knobPos = _isOn ? 1f : 0f;
            _animating = false;
        }
        ctx.Invalidate();
        Changed(_isOn);
    }
}

internal enum ButtonStyle { Default, Primary, Ghost, Danger, Ai, Chip, Icon }

/// <summary>
/// Sharp 0px button implementing SinE-Win ButtonRole (Primary=AccentFill/AccentInk, Secondary=Neutral outline,
/// Subtle/Ghost=Borderless neutral, Danger=DangerFill/DangerInk, Chip=Toggleable filter chip, Icon=Icon button).
/// </summary>
internal sealed class UiButton : UiElement
{
    public string Label { get; set; }
    public string? Glyph { get; set; }
    public SineIconId? Icon { get; set; }
    public ButtonStyle Style { get; set; }
    public bool Active { get; set; }
    public bool Busy { get; set; }
    public float? FixedHeight { get; set; }
    private readonly Action _onClick;

    public UiButton(string label, Action onClick, string? glyph = null, ButtonStyle style = ButtonStyle.Default, SineIconId? icon = null)
    {
        Label = label;
        Glyph = glyph;
        Icon = icon;
        Style = style;
        _onClick = onClick;
    }

    private UiContext? _lastCtx;

    public static UiButton Async(string label, Func<Task> action, Action<Exception> onError, string? glyph = null, ButtonStyle style = ButtonStyle.Default, SineIconId? icon = null)
    {
        UiButton btn = null!;
        btn = new UiButton(label, async () =>
        {
            if (btn.Busy || !btn.Enabled) return;
            btn.Busy = true;
            btn._lastCtx?.Invalidate();
            try { await action(); }
            catch (Exception ex) { onError(ex); }
            finally
            {
                btn.Busy = false;
                btn._lastCtx?.Invalidate();
            }
        }, glyph, style, icon);
        return btn;
    }

    private SineIconId? ResolvedIcon => Icon ?? SineIconRenderer.MapLegacyGlyph(Glyph);

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        if (!Visible) return SizeF.Empty;
        if (Style == ButtonStyle.Icon)
            return new SizeF(FixedWidth ?? SineTokens.Control.HeightStandardDip, FixedHeight ?? MinHeight ?? SineTokens.Control.HeightStandardDip);

        bool compact = Style == ButtonStyle.Chip || (FixedHeight.HasValue && FixedHeight.Value <= SineTokens.Control.HeightCompactDip);
        var role = compact ? SineTextRole.Caption : SineTextRole.Control;
        bool strong = Style is ButtonStyle.Primary or ButtonStyle.Danger || (Style == ButtonStyle.Chip && Active);
        float tw = string.IsNullOrEmpty(Label) ? 0f : MathF.Ceiling(NativeDraw.MeasureRoleText(Label, role, scale, strong: strong, dark: NativeTheme.IsDark).Width);
        bool hasIcon = ResolvedIcon.HasValue;
        float gw = hasIcon ? (string.IsNullOrEmpty(Label) ? 16f : 16f + 6f) : 0f;
        float padH = compact ? 10f : 14f;
        float h = FixedHeight ?? (Style == ButtonStyle.Chip ? SineTokens.Control.HeightCompactDip : SineTokens.Control.HeightStandardDip);
        float minW = Style is ButtonStyle.Chip or ButtonStyle.Ghost ? 0f : 64f;
        return new SizeF(Math.Max(MinWidth ?? minW, FixedWidth ?? (tw + gw + padH * 2f)), Math.Max(MinHeight ?? 0f, h));
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        bool enabled = Enabled && !Busy;
        bool hov = ctx.Hovered == this && enabled;
        bool pressed = ctx.Pressed == this && enabled;

        Color bg = Color.Transparent;
        Color border = Color.Transparent;
        Color fg = enabled ? t.InkPrimary : t.InkDisabled;
        bool strong = false;
        bool textOnDarkSurface = t.Dark;

        switch (Style)
        {
            case ButtonStyle.Primary:
            case ButtonStyle.Ai:
                bg = !enabled ? t.BgSubtle : pressed ? t.AccentPressed : hov ? t.AccentHover : t.AccentFill;
                border = enabled ? Color.Transparent : t.BorderSubtle;
                fg = enabled ? t.AccentInk : t.InkDisabled;
                strong = true;
                textOnDarkSurface = enabled && (0.2126f * bg.R + 0.7152f * bg.G + 0.0722f * bg.B) < 128f;
                break;

            case ButtonStyle.Danger:
                bg = !enabled ? t.BgSubtle : pressed ? t.DangerPressed : hov ? t.DangerHover : t.DangerFill;
                border = enabled ? Color.Transparent : t.BorderSubtle;
                fg = enabled ? t.DangerInk : t.InkDisabled;
                strong = true;
                textOnDarkSurface = enabled && (0.2126f * bg.R + 0.7152f * bg.G + 0.0722f * bg.B) < 128f;
                break;

            case ButtonStyle.Ghost:
            case ButtonStyle.Icon:
                bg = !enabled ? Color.Transparent : pressed ? t.BgMuted : (hov || Active) ? t.BgSubtle : Color.Transparent;
                border = t.HighContrast && (hov || Active) ? t.BorderStrong : Color.Transparent;
                fg = !enabled ? t.InkDisabled : (hov || Active) ? t.InkPrimary : t.InkSecondary;
                break;

            case ButtonStyle.Chip:
                if (Active)
                {
                    bg = !enabled ? t.BgSubtle : (t.HighContrast ? t.AccentFill : t.AccentBg);
                    border = !enabled ? t.BorderSubtle : t.FocusRing;
                    fg = !enabled ? t.InkDisabled : (t.HighContrast ? t.AccentInk : t.InkPrimary);
                    strong = true;
                }
                else
                {
                    bg = !enabled ? t.BgSubtle : pressed ? t.BgMuted : hov ? t.BgSubtle : t.BgSurface;
                    border = !enabled ? t.BorderSubtle : (hov || pressed) ? t.BorderStrong : t.BorderControl;
                    fg = enabled ? t.InkPrimary : t.InkDisabled;
                }
                break;

            default: // Secondary
                bg = !enabled ? t.BgSubtle : pressed ? t.BgMuted : hov ? t.BgSubtle : t.BgSurface;
                border = !enabled ? t.BorderSubtle : (hov || pressed) ? t.BorderStrong : t.BorderControl;
                fg = enabled ? t.InkPrimary : t.InkDisabled;
                break;
        }

        if (bg.A > 0) NativeDraw.FillRect(g, sr, bg);
        if (border.A > 0) NativeDraw.StrokeInsetBox(g, sr, 1, border);

        var iconId = ResolvedIcon;
        if (Style == ButtonStyle.Icon && iconId.HasValue)
        {
            Color icCol = !enabled ? t.IconDisabled : (hov || Active) ? t.IconSelected : t.IconAction;
            NativeDraw.DrawSineIcon(g, iconId.Value, sr, 16f, s, icCol);
            return;
        }

        bool compact = Style == ButtonStyle.Chip || (FixedHeight.HasValue && FixedHeight.Value <= SineTokens.Control.HeightCompactDip);
        var role = compact ? SineTextRole.Caption : SineTextRole.Control;

        if (iconId.HasValue && !string.IsNullOrEmpty(Label))
        {
            float icDip = compact ? 14f : 16f;
            float icPx = MathF.Round(icDip * s);
            float gapPx = MathF.Round(6f * s);
            float textWPx = MathF.Ceiling(NativeDraw.MeasureRoleText(Label, role, s, strong: strong, dark: textOnDarkSurface).Width * s);
            float totalW = icPx + gapPx + textWPx;
            float startX = MathF.Round(sr.X + MathF.Max(8f * s, (sr.Width - totalW) * 0.5f));
            NativeDraw.DrawSineIcon(g, iconId.Value, new RectangleF(startX, sr.Y, icPx, sr.Height), icDip, s, fg);
            NativeDraw.DrawRoleText(g, Label, new RectangleF(startX + icPx + gapPx, sr.Y, MathF.Max(1f, sr.Right - 6f * s - (startX + icPx + gapPx)), sr.Height),
                role, s, fg, strong: strong, dark: textOnDarkSurface);
        }
        else if (iconId.HasValue)
        {
            NativeDraw.DrawSineIcon(g, iconId.Value, sr, 16f, s, fg);
        }
        else
        {
            NativeDraw.DrawRoleText(g, Label, sr, role, s, fg, strong: strong, dark: textOnDarkSurface, hAlign: StringAlignment.Center);
        }
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        if (!Enabled || Busy) return;
        _lastCtx = ctx;
        ctx.Pressed = this;
        ctx.Captured = this;
    }

    public override void OnMouseUp(UiContext ctx, PointF pt)
    {
        bool wasPressed = ctx.Pressed == this;
        if (ctx.Pressed == this) ctx.Pressed = null;
        if (ctx.Captured == this) ctx.Captured = null;
        if (wasPressed && Enabled && !Busy && Bounds.Contains(pt)) Invoke(ctx);
    }

    public void Invoke(UiContext ctx)
    {
        if (!Enabled || Busy) return;
        _lastCtx = ctx;
        _onClick();
        ctx.Invalidate();
    }
}

/// <summary>
/// Sharp 0px dropdown selector matching SinE-Win draw_select (32 DIP standard height, SinE-Icons chevron-down).
/// </summary>
internal sealed class UiChoice : UiElement
{
    public List<string> Items { get; } = [];
    public int SelectedIndex { get; set; }
    public Action<int> Changed { get; }
    public string? FooterLabel { get; set; }
    public Action? FooterAction { get; set; }

    public UiChoice(IEnumerable<string> items, int selected, Action<int> changed, float width = 188f)
    {
        Items.AddRange(items);
        SelectedIndex = selected;
        Changed = changed;
        FixedWidth = width;
    }

    public void SetItems(IEnumerable<string> items, int selected)
    {
        Items.Clear();
        Items.AddRange(items);
        SelectedIndex = selected;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) =>
        new(Math.Min(availWidth, FixedWidth ?? 188f), SineTokens.Control.HeightStandardDip);

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        bool hov = ctx.Hovered == this && Enabled;
        bool pressed = ctx.Pressed == this && Enabled;

        Color bg = !Enabled ? t.BgSubtle : pressed ? t.BgMuted : hov ? t.BgSubtle : t.BgSurface;
        Color bd = !Enabled ? t.BorderSubtle : (hov || pressed) ? t.BorderStrong : t.BorderControl;
        NativeDraw.FillRect(g, sr, bg);
        NativeDraw.StrokeInsetBox(g, sr, 1, bd);

        string text = SelectedIndex >= 0 && SelectedIndex < Items.Count ? Items[SelectedIndex] : "";
        NativeDraw.DrawRoleText(g, text, new RectangleF(sr.X + 10f * s, sr.Y, Math.Max(1f, sr.Width - 32f * s), sr.Height),
            SineTextRole.Control, s, Enabled ? t.InkPrimary : t.InkDisabled, dark: t.Dark);

        NativeDraw.DrawSineIcon(g, SineIconId.ChevronDown, new RectangleF(sr.Right - 26f * s, sr.Y, 20f * s, sr.Height),
            12f, s, Enabled ? (hov ? t.IconSelected : t.IconAction) : t.IconDisabled);
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick) => OpenMenu(ctx);

    public void OpenMenu(UiContext ctx)
    {
        if (!Enabled || Items.Count == 0 || ctx.Hwnd == 0) return;
        var ptScr = new Win32.POINT { X = (int)(Bounds.X * ctx.Scale), Y = (int)(Bounds.Bottom * ctx.Scale) };
        Win32.ClientToScreen(ctx.Hwnd, ref ptScr);
        var menuItems = new List<DropdownItem>(Items.Count);
        for (int i = 0; i < Items.Count; i++)
        {
            int idx = i;
            menuItems.Add(new DropdownItem(Items[i], () =>
            {
                if (SelectedIndex != idx)
                {
                    SelectedIndex = idx;
                    Changed(idx);
                    ctx.Invalidate();
                }
            }, Selected: i == SelectedIndex));
        }
        if (!string.IsNullOrWhiteSpace(FooterLabel) && FooterAction != null)
        {
            menuItems.Add(new DropdownItem("", null, Enabled: false, Separator: true));
            menuItems.Add(new DropdownItem(FooterLabel, FooterAction));
        }
        NativeDropdownMenu.Show(ptScr.X, ptScr.Y + 2, menuItems, (int)Bounds.Width);
    }
}

/// <summary>
/// Sharp 0px numeric stepper matching SinE-Win draw_stepper (32 DIP height, SinE-Icons minus/plus, tnum value).
/// </summary>
internal sealed class UiNumber : UiElement
{
    public double Value { get; set; }
    public double Min { get; }
    public double Max { get; }
    public double Step { get; }
    public Action<double> Changed { get; }

    public UiNumber(double value, double min, double max, double step, Action<double> changed)
    {
        Value = value;
        Min = min;
        Max = max;
        Step = step;
        Changed = changed;
        FixedWidth = 128f;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) =>
        new(FixedWidth ?? 128f, SineTokens.Control.HeightStandardDip);

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        bool hov = ctx.Hovered == this && Enabled;

        NativeDraw.FillRect(g, sr, Enabled ? t.BgSurface : t.BgSubtle);
        NativeDraw.StrokeInsetBox(g, sr, 1, !Enabled ? t.BorderSubtle : hov ? t.BorderStrong : t.BorderControl);

        float btnW = MathF.Round(30f * s);
        NativeDraw.DrawHairlineV(g, sr.X + btnW, sr.Y + 1f, sr.Height - 2f, t.BorderSubtle);
        NativeDraw.DrawHairlineV(g, sr.Right - btnW - 1f, sr.Y + 1f, sr.Height - 2f, t.BorderSubtle);

        bool canDec = Enabled && Value > Min;
        bool canInc = Enabled && Value < Max;
        NativeDraw.DrawSineIcon(g, SineIconId.Minus, new RectangleF(sr.X, sr.Y, btnW, sr.Height), 12f, s, canDec ? t.IconAction : t.IconDisabled);
        NativeDraw.DrawSineIcon(g, SineIconId.Plus, new RectangleF(sr.Right - btnW, sr.Y, btnW, sr.Height), 12f, s, canInc ? t.IconAction : t.IconDisabled);

        string fmt = Step < 1 ? Value.ToString("0.0") : ((int)Math.Round(Value)).ToString();
        NativeDraw.DrawRoleText(g, fmt, new RectangleF(sr.X + btnW, sr.Y, Math.Max(1f, sr.Width - btnW * 2f), sr.Height),
            SineTextRole.Control, s, Enabled ? t.InkPrimary : t.InkDisabled, dark: t.Dark, hAlign: StringAlignment.Center);
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        if (!Enabled) return;
        if (pt.X < Bounds.X + 30f) Adjust(ctx, -Step);
        else if (pt.X > Bounds.Right - 30f) Adjust(ctx, Step);
    }

    public override bool OnKeyDown(UiContext ctx, int vk, bool ctrl, bool shift, bool alt)
    {
        if (!Enabled || ctrl || alt || vk is not (0x25 or 0x26 or 0x27 or 0x28)) return false;
        Adjust(ctx, vk is 0x27 or 0x26 ? Step : -Step);
        return true;
    }

    public override bool OnMouseWheel(UiContext ctx, int delta)
    {
        if (!Enabled) return false;
        Adjust(ctx, delta > 0 ? Step : -Step);
        return true;
    }

    private void Adjust(UiContext ctx, double d)
    {
        double next = Math.Clamp(Math.Round((Value + d) * 1000.0) / 1000.0, Min, Max);
        if (Math.Abs(next - Value) < 1e-6) return;
        Value = next;
        Changed(Value);
        ctx.Invalidate();
    }
}

/// <summary>
/// Sharp 0px slider matching SinE-Win draw_slider (bg.muted track, accent.fill active track, sharp focus.ring thumb).
/// </summary>
internal sealed class UiSlider : UiElement
{
    public double Value { get; set; }
    public double Min { get; }
    public double Max { get; }
    public Action<double> Changed { get; }
    private bool _dragging;

    public UiSlider(double value, double min, double max, Action<double> changed, float width = 216f)
    {
        Value = value;
        Min = min;
        Max = max;
        Changed = changed;
        FixedWidth = width;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) =>
        new(Math.Min(availWidth, FixedWidth ?? 216f), SineTokens.Control.HeightCompactDip);

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        float cy = MathF.Round(sr.Y + sr.Height * 0.5f);
        float pad = MathF.Round(6f * s);
        float trackH = MathF.Max(2f, MathF.Round(4f * s));
        float trackW = Math.Max(10f, sr.Width - pad * 2f);
        float frac = (float)Math.Clamp((Value - Min) / Math.Max(0.001, Max - Min), 0.0, 1.0);
        float kx = MathF.Round(sr.X + pad + trackW * frac);

        NativeDraw.FillRect(g, new RectangleF(sr.X + pad, cy - trackH * 0.5f, trackW, trackH), t.BgMuted);
        float fillW = Math.Max(0f, kx - (sr.X + pad));
        if (fillW > 1f)
            NativeDraw.FillRect(g, new RectangleF(sr.X + pad, cy - trackH * 0.5f, fillW, trackH), Enabled ? t.AccentFill : t.BorderControl);

        float kw = MathF.Round((_dragging || ctx.Hovered == this ? 10f : 8f) * s);
        float kh = MathF.Round((_dragging || ctx.Hovered == this ? 18f : 16f) * s);
        var thumbR = new RectangleF(MathF.Round(kx - kw * 0.5f), MathF.Round(cy - kh * 0.5f), kw, kh);
        NativeDraw.FillRect(g, thumbR, t.BgSurface);
        NativeDraw.StrokeInsetBox(g, thumbR, _dragging ? 2 : 1, Enabled ? t.FocusRing : t.BorderControl);
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        if (!Enabled) return;
        _dragging = true;
        ctx.Captured = this;
        UpdateFromX(ctx, pt.X);
    }

    public override void OnMouseMove(UiContext ctx, Graphics g, PointF pt)
    {
        if (_dragging) UpdateFromX(ctx, pt.X);
    }

    public override void OnMouseUp(UiContext ctx, PointF pt)
    {
        _dragging = false;
        if (ctx.Captured == this) ctx.Captured = null;
    }

    private void UpdateFromX(UiContext ctx, float x)
    {
        float frac = Math.Clamp((x - (Bounds.X + 6f)) / Math.Max(10f, Bounds.Width - 12f), 0f, 1f);
        double next = Math.Round(Min + (Max - Min) * frac);
        if (Math.Abs(next - Value) < 0.001) return;
        Value = next;
        Changed(Value);
        ctx.Invalidate();
    }
}

/// <summary>
/// Sharp 0px recessed text input matching SinE-Win draw_input_chrome (bg.recessed resting, bg.surface + 2px focus.ring focused).
/// </summary>
internal sealed class UiTextBox : UiElement
{
    public ImeTextInput Editor { get; } = new();
    public float BoxHeight { get; set; } = SineTokens.Control.HeightStandardDip;
    public SineIconId? LeadingIcon { get; set; }
    public event Action? EnterPressed;
    public event Action? TextChanged;
    public override bool WantIBeamCursor => Enabled;

    public string Text { get => Editor.Text; set => Editor.Text = value; }
    public string Placeholder { get => Editor.Placeholder; set => Editor.Placeholder = value; }

    public UiTextBox(string text = "", string placeholder = "", float? width = null, bool multiLine = false, bool password = false, float height = 32f, SineIconId? leadingIcon = null)
    {
        Editor.MultiLine = multiLine;
        Editor.Password = password;
        Editor.Placeholder = placeholder;
        Editor.SetTextSilent(text);
        Editor.TextChanged += () => TextChanged?.Invoke();
        FixedWidth = width;
        LeadingIcon = leadingIcon;
        BoxHeight = multiLine ? Math.Max(92f, height) : Math.Max(SineTokens.Control.HeightStandardDip, height);
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) => new(FixedWidth ?? availWidth, BoxHeight);

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        bool focused = ctx.Focused == this;
        bool hovered = ctx.Hovered == this;

        NativeDraw.FillRect(g, sr, focused ? t.BgSurface : t.BgRecessed);
        if (focused)
            NativeDraw.StrokeInsetBox(g, sr, 2, t.FocusRing);
        else
            NativeDraw.StrokeInsetBox(g, sr, 1, hovered ? t.BorderStrong : t.BorderControl);

        float leadPad = 10f * s;
        if (LeadingIcon is { } ic && !Editor.MultiLine)
        {
            NativeDraw.DrawSineIcon(g, ic, new RectangleF(sr.X + 8f * s, sr.Y, 18f * s, sr.Height), 16f, s, t.IconSupporting);
            leadPad = 30f * s;
        }

        var inner = new RectangleF(sr.X + leadPad, sr.Y + (Editor.MultiLine ? 8f * s : 1.5f * s),
            Math.Max(4f, sr.Width - leadPad - 10f * s), Math.Max(4f, sr.Height - (Editor.MultiLine ? 16f * s : 3f * s)));
        Editor.Paint(g, inner, 14f * s, t, focused, ctx.CaretVisible);
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        if (!Enabled) return;
        ctx.SetFocus(this);
        ctx.Captured = this;
        Editor.OnMouseDown(g, new PointF(pt.X * ctx.Scale, pt.Y * ctx.Scale), doubleClick);
        Editor.UpdateImeWindowPosition(ctx.Hwnd);
        ctx.Invalidate();
    }

    public override void OnMouseMove(UiContext ctx, Graphics g, PointF pt)
    {
        if (ctx.Captured == this)
        {
            Editor.OnMouseMove(g, new PointF(pt.X * ctx.Scale, pt.Y * ctx.Scale));
            ctx.Invalidate();
        }
    }

    public override void OnMouseUp(UiContext ctx, PointF pt)
    {
        Editor.OnMouseUp();
        if (ctx.Captured == this) ctx.Captured = null;
    }

    public override bool OnRightClick(UiContext ctx, Point screenPt, PointF localPt)
    {
        if (!Enabled) return false;
        ctx.SetFocus(this);
        Editor.ShowContextMenu(screenPt.X, screenPt.Y, onChanged: ctx.Invalidate, onClosed: () =>
        {
            if (ctx.Hwnd != 0) Win32.SetForegroundWindow(ctx.Hwnd);
            ctx.Invalidate();
        });
        return true;
    }

    public override bool OnMouseWheel(UiContext ctx, int delta)
    {
        if (!Editor.MultiLine) return false;
        Editor.OnMouseWheel(delta);
        ctx.Invalidate();
        return true;
    }

    public override bool OnKeyDown(UiContext ctx, int vk, bool ctrl, bool shift, bool alt)
    {
        if (!Editor.MultiLine && vk == 0x0D && !Editor.IsComposing && EnterPressed != null)
        {
            EnterPressed.Invoke();
            return true;
        }
        bool handled = Editor.HandleKeyDown(vk, ctrl, shift);
        if (handled) { ctx.Invalidate(); Editor.UpdateImeWindowPosition(ctx.Hwnd); }
        return handled;
    }

    public override bool OnChar(UiContext ctx, char ch)
    {
        bool handled = Editor.HandleChar(ch);
        if (handled) { ctx.Invalidate(); Editor.UpdateImeWindowPosition(ctx.Hwnd); }
        return handled;
    }

    public override bool OnImeMessage(UiContext ctx, int msg, nint wParam, nint lParam)
    {
        bool handled = Editor.HandleImeMessage(ctx.Hwnd, msg, wParam, lParam);
        if (handled) ctx.Invalidate();
        return handled;
    }

    public override void OnFocus(UiContext ctx) => Editor.UpdateImeWindowPosition(ctx.Hwnd);
}

internal sealed class UiShortcutBox : UiElement
{
    public string Text { get; set; }
    private readonly Action<string> _onCaptured;
    private readonly Action? _onFocus;
    private readonly Action? _onBlur;
    private readonly Func<string>? _getCommitted;

    public UiShortcutBox(string initial, Action<string> onCaptured, Action? onFocus = null, Action? onBlur = null, Func<string>? getCommitted = null)
    {
        Text = initial;
        _onCaptured = onCaptured;
        _onFocus = onFocus;
        _onBlur = onBlur;
        _getCommitted = getCommitted;
        FixedWidth = 208f;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) =>
        new(FixedWidth ?? 208f, SineTokens.Control.HeightStandardDip);

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        bool focused = ctx.Focused == this;
        bool hovered = ctx.Hovered == this;

        NativeDraw.FillRect(g, sr, focused ? t.AccentBg : t.BgRecessed);
        if (focused)
            NativeDraw.StrokeInsetBox(g, sr, 2, t.FocusRing);
        else
            NativeDraw.StrokeInsetBox(g, sr, 1, hovered ? t.BorderStrong : t.BorderControl);

        string shown = focused ? "请按下组合键…" : Text;
        NativeDraw.DrawRoleText(g, shown, sr, SineTextRole.Control, s, focused ? t.AccentText : t.InkPrimary,
            strong: focused, dark: t.Dark, hAlign: StringAlignment.Center);
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick) => ctx.SetFocus(this);
    public override void OnFocus(UiContext ctx) => _onFocus?.Invoke();
    public override void OnBlur(UiContext ctx)
    {
        _onBlur?.Invoke();
        if (_getCommitted != null) Text = _getCommitted();
    }

    public override bool OnKeyDown(UiContext ctx, int vk, bool ctrl, bool shift, bool alt)
    {
        if (vk == 0x09 && !ctrl && !alt) return false;
        if (vk == 0x1B) { ctx.SetFocus(null); return true; }
        uint mods = 0;
        if (ctrl) mods |= HotkeyChord.ModCtrl;
        if (alt) mods |= HotkeyChord.ModAlt;
        if (shift) mods |= HotkeyChord.ModShift;
        if ((Win32.GetKeyState(0x5B) & 0x8000) != 0 || (Win32.GetKeyState(0x5C) & 0x8000) != 0) mods |= HotkeyChord.ModWin;
        if (HotkeyChord.TryFormat(mods, (uint)vk, out var formatted))
        {
            _onCaptured(formatted);
            ctx.SetFocus(null);
            ctx.Invalidate();
        }
        return true;
    }
}

/// <summary>
/// Underline pivot tabs matching SinE-Win draw_pivot_tabs:
/// Shared 1px border.subtle baseline + 2px Brand Yellow (accent.fill) active underline.
/// </summary>
internal sealed class UiTabs : UiElement
{
    public string[] Labels { get; }
    public int SelectedIndex { get; set; }
    public Action<int> Changed { get; }
    public float InsetH { get; set; }
    private RectangleF[] _tabRects = [];

    public UiTabs(string[] labels, int selected, Action<int> changed)
    {
        Labels = labels;
        SelectedIndex = selected;
        Changed = changed;
        MarginBottom = SineTokens.Space.SmDip;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) => new(availWidth, 36f);

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        _tabRects = new RectangleF[Labels.Length];
        // Pull first tab left by 10 DIP so its label aligns flush with the page Title left axis
        float x = Math.Max(rect.X, rect.X + InsetH - 10f);
        for (int i = 0; i < Labels.Length; i++)
        {
            float w = MathF.Ceiling(NativeDraw.MeasureRoleText(Labels[i], SineTextRole.Control, scale, strong: true, dark: NativeTheme.IsDark).Width) + 20f;
            _tabRects[i] = new RectangleF(x, rect.Y, w, rect.Height);
            x += w + 4f;
        }
    }

    public override void Arrange(RectangleF rect) => ArrangeWithGraphics(NativeGraphics.MeasureOnly, rect, 1f);

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        for (int i = 0; i < _tabRects.Length; i++)
            _tabRects[i] = new RectangleF(_tabRects[i].X, _tabRects[i].Y + dy, _tabRects[i].Width, _tabRects[i].Height);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        float padX = MathF.Round(InsetH * s);

        // Shared 1px baseline across column width
        NativeDraw.DrawHairlineH(g, sr.X + padX, sr.Bottom - 1f, Math.Max(1f, sr.Width - padX * 2f), t.BorderSubtle);

        float barH = MathF.Max(2f, MathF.Round(2f * s));
        for (int i = 0; i < Labels.Length && i < _tabRects.Length; i++)
        {
            var tr = ctx.ScaleRect(_tabRects[i]);
            bool sel = i == SelectedIndex;
            bool hov = ctx.Hovered == this && _tabRects[i].Contains(ctx.MouseLogical);
            var fg = (sel || hov) ? t.InkPrimary : t.InkSecondary;
            NativeDraw.DrawRoleText(g, Labels[i], new RectangleF(tr.X, tr.Y, tr.Width, tr.Height - barH),
                SineTextRole.Control, s, fg, strong: sel, dark: t.Dark, hAlign: StringAlignment.Center);
            if (sel)
            {
                float textW = MathF.Ceiling(NativeDraw.MeasureRoleText(Labels[i], SineTextRole.Control, s, strong: true, dark: t.Dark).Width * s);
                float barW = Math.Clamp(textW + MathF.Round(12f * s), MathF.Round(18f * s), Math.Max(18f * s, tr.Width - MathF.Round(4f * s)));
                float barX = MathF.Round(tr.X + (tr.Width - barW) * 0.5f);
                NativeDraw.FillRect(g, new RectangleF(barX, MathF.Round(tr.Bottom - barH), barW, barH), t.AccentFill);
            }
        }
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        for (int i = 0; i < _tabRects.Length; i++)
        {
            if (!_tabRects[i].Contains(pt)) continue;
            Select(ctx, i);
            return;
        }
    }

    public override bool OnKeyDown(UiContext ctx, int vk, bool ctrl, bool shift, bool alt)
    {
        if (!Enabled || ctrl || alt || Labels.Length == 0 || vk is not (0x25 or 0x27)) return false;
        Select(ctx, (SelectedIndex + (vk == 0x27 ? 1 : Labels.Length - 1)) % Labels.Length);
        return true;
    }

    private void Select(UiContext ctx, int index)
    {
        if (!Enabled || index == SelectedIndex) return;
        SelectedIndex = index;
        Changed(index);
        ctx.Invalidate();
    }
}

/// <summary>
/// Sharp 0px segmented radio control matching SinE-Win draw_segmented:
/// Shared 1px hairline outer & inner seams, unselected = bg.elevated / border.control (hover bg.subtle / border.strong),
/// selected = accent.bg + focus.ring 1px frame + strong ink.primary (HighContrast: accent.fill / accent.ink).
/// </summary>
internal sealed class UiSegmented : UiElement
{
    public string[] Labels { get; }
    public int SelectedIndex { get; set; }
    public Action<int> Changed { get; }
    public bool Compact { get; set; }
    public bool EqualWidths { get; set; } = true;
    private float[] _cellWidths = [];

    public UiSegmented(string[] labels, int selected, Action<int> changed, bool compact = false, bool equalWidths = true)
    {
        Labels = (string[])labels.Clone();
        SelectedIndex = Math.Clamp(selected, 0, Math.Max(0, Labels.Length - 1));
        Changed = changed;
        Compact = compact;
        EqualWidths = equalWidths;
    }

    public void SetLabel(int index, string text)
    {
        if (index >= 0 && index < Labels.Length) Labels[index] = text;
    }

    private SineTextRole TextRole => Compact ? SineTextRole.Caption : SineTextRole.Control;
    private float HeightDip => Compact ? SineTokens.Control.HeightCompactDip : SineTokens.Control.HeightStandardDip;

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        if (!Visible || Labels.Length == 0) return SizeF.Empty;
        float padH = Compact ? 10f : 14f;
        var role = TextRole;
        var widths = new float[Labels.Length];
        float maxCell = Compact ? 48f : 62f;
        float sum = 0f;
        for (int i = 0; i < Labels.Length; i++)
        {
            float tw = MathF.Ceiling(NativeDraw.MeasureRoleText(Labels[i], role, scale, strong: true, dark: NativeTheme.IsDark).Width);
            widths[i] = Math.Max(Compact ? 42f : 56f, tw + padH * 2f);
            maxCell = Math.Max(maxCell, widths[i]);
            sum += widths[i];
        }
        float desired = FixedWidth ?? (EqualWidths ? maxCell * Labels.Length : sum);
        float finalW = Math.Min(availWidth, desired);
        _cellWidths = widths;
        return new SizeF(finalW, HeightDip);
    }

    private RectangleF CellRectLogical(int index)
    {
        int n = Labels.Length;
        if (n <= 0) return RectangleF.Empty;
        if (EqualWidths || _cellWidths.Length != n)
        {
            float step = Bounds.Width / n;
            float x0 = index == 0 ? Bounds.X : Bounds.X + index * step;
            float x1 = index + 1 == n ? Bounds.Right : Bounds.X + (index + 1) * step;
            return new RectangleF(x0, Bounds.Y, Math.Max(1f, x1 - x0), Bounds.Height);
        }
        float total = 0f;
        for (int i = 0; i < n; i++) total += _cellWidths[i];
        if (total <= 0.1f) total = 1f;
        float acc = 0f;
        for (int i = 0; i < index; i++) acc += _cellWidths[i];
        float lx0 = Bounds.X + Bounds.Width * (acc / total);
        float lx1 = index + 1 == n ? Bounds.Right : Bounds.X + Bounds.Width * ((acc + _cellWidths[index]) / total);
        return new RectangleF(lx0, Bounds.Y, Math.Max(1f, lx1 - lx0), Bounds.Height);
    }

    private int HitCell(PointF pt)
    {
        if (!Bounds.Contains(pt) || Labels.Length == 0) return -1;
        for (int i = 0; i < Labels.Length; i++)
            if (CellRectLogical(i).Contains(pt)) return i;
        return -1;
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible || Labels.Length == 0) return;
        float s = ctx.Scale;
        var t = ctx.Theme;
        var role = TextRole;
        int n = Labels.Length;
        int hovIdx = Enabled && ctx.Hovered == this ? HitCell(ctx.MouseLogical) : -1;

        RectangleF CellPx(int i)
        {
            var cr = CellRectLogical(i);
            float x0 = i == 0 ? MathF.Round(Bounds.X * s) : MathF.Round(cr.X * s) - 1f;
            float x1 = i + 1 == n ? MathF.Round(Bounds.Right * s) : MathF.Round(cr.Right * s);
            return new RectangleF(x0, MathF.Round(Bounds.Y * s), Math.Max(2f, x1 - x0), MathF.Round(Bounds.Height * s));
        }

        // Paint unselected cells first so selected cell's 1px focus.ring border cleanly owns shared seams
        for (int i = 0; i < n; i++)
        {
            if (i == SelectedIndex) continue;
            var cell = CellPx(i);
            bool hov = i == hovIdx;
            Color bg = !Enabled ? t.BgSubtle : hov ? t.BgSubtle : t.BgElevated;
            Color bd = !Enabled ? t.BorderSubtle : hov ? t.BorderStrong : t.BorderControl;
            Color fg = !Enabled ? t.InkDisabled : hov ? t.InkPrimary : t.InkSecondary;
            NativeDraw.FillRect(g, cell, bg);
            NativeDraw.StrokeInsetBox(g, cell, 1, bd);
            NativeDraw.DrawRoleText(g, Labels[i], new RectangleF(cell.X + 4f * s, cell.Y, Math.Max(1f, cell.Width - 8f * s), cell.Height),
                role, s, fg, strong: false, dark: t.Dark, hAlign: StringAlignment.Center);
        }

        if (SelectedIndex >= 0 && SelectedIndex < n)
        {
            var cell = CellPx(SelectedIndex);
            Color bg = !Enabled ? t.BgSubtle : (t.HighContrast ? t.AccentFill : t.AccentBg);
            Color bd = !Enabled ? t.BorderSubtle : t.FocusRing;
            Color fg = !Enabled ? t.InkDisabled : (t.HighContrast ? t.AccentInk : t.InkPrimary);
            bool darkSurf = t.HighContrast ? (0.2126f * bg.R + 0.7152f * bg.G + 0.0722f * bg.B) < 128f : t.Dark;
            NativeDraw.FillRect(g, cell, bg);
            NativeDraw.StrokeInsetBox(g, cell, 1, bd);
            NativeDraw.DrawRoleText(g, Labels[SelectedIndex], new RectangleF(cell.X + 4f * s, cell.Y, Math.Max(1f, cell.Width - 8f * s), cell.Height),
                role, s, fg, strong: true, dark: darkSurf, hAlign: StringAlignment.Center);
        }
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        if (!Enabled) return;
        int idx = HitCell(pt);
        if (idx >= 0) Select(ctx, idx);
    }

    public override bool OnKeyDown(UiContext ctx, int vk, bool ctrl, bool shift, bool alt)
    {
        if (!Enabled || ctrl || alt || Labels.Length == 0 || vk is not (0x25 or 0x27)) return false;
        Select(ctx, (SelectedIndex + (vk == 0x27 ? 1 : Labels.Length - 1)) % Labels.Length);
        return true;
    }

    public void CycleNext(UiContext ctx)
    {
        if (!Enabled || Labels.Length == 0) return;
        Select(ctx, (SelectedIndex + 1) % Labels.Length);
    }

    private void Select(UiContext ctx, int index)
    {
        if (!Enabled || index < 0 || index >= Labels.Length || index == SelectedIndex) return;
        SelectedIndex = index;
        Changed(index);
        ctx.Invalidate();
    }
}
