using System.Drawing;
using SinE.Icons;
using SinE.Tokens;
using SinE.Typography;

namespace STools.Desktop.NativeUi;

/// <summary>
/// Pure-typography overview metric card matching SinE-Win draw_info_card (0px sharp, bg.elevated, 1px border.control, no icon).
/// </summary>
internal sealed class UiInfoCard : UiElement
{
    public string Title { get; set; }
    public string Description { get; set; }
    public StatusTone? Tone { get; set; }

    public UiInfoCard(string title, string description, StatusTone? tone = null)
    {
        Title = title;
        Description = description;
        Tone = tone;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        if (!Visible) return SizeF.Empty;
        float textW = Math.Max(40f, availWidth - SineTokens.Space.MdDip * 2f);
        float titleH = MathF.Ceiling(NativeDraw.MeasureRoleText(Title, SineTextRole.Control, scale, strong: true, dark: NativeTheme.IsDark, maxWidthDip: textW, multiline: true).Height);
        float descH = string.IsNullOrEmpty(Description)
            ? 0f
            : MathF.Ceiling(NativeDraw.MeasureRoleText(Description, SineTextRole.Caption, scale, dark: NativeTheme.IsDark, maxWidthDip: textW, multiline: true).Height);
        float rawH = SineTokens.Space.SmDip * 2f + titleH + (descH > 0f ? 4f + descH : 0f);
        float snapped = MathF.Ceiling(Math.Max(74f, rawH) / 4f) * 4f;
        return new SizeF(availWidth, snapped);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;

        Color bg = t.BgElevated;
        Color border = t.BorderControl;
        if (Tone is { } tone && tone != StatusTone.Neutral)
        {
            var (_, _, tbg, tbd, _) = t.ToneColors(tone);
            bg = tbg;
            border = tbd;
        }

        NativeDraw.FillRect(g, sr, bg);
        NativeDraw.StrokeInsetBox(g, sr, 1, border);

        float padX = MathF.Round(SineTokens.Space.MdDip * s);
        float padY = MathF.Round(SineTokens.Space.SmDip * s);
        float twPx = Math.Max(20f, sr.Width - padX * 2f);
        float twDip = twPx / s;

        float titleHPx = MathF.Ceiling(NativeDraw.MeasureRoleText(Title, SineTextRole.Control, s, strong: true, dark: t.Dark, maxWidthDip: twDip, multiline: true).Height * s);
        NativeDraw.DrawRoleText(g, Title, new RectangleF(sr.X + padX, sr.Y + padY, twPx, titleHPx + 2f),
            SineTextRole.Control, s, t.InkPrimary, strong: true, dark: t.Dark, vAlign: StringAlignment.Near, multiline: true, ellipsis: false);

        if (!string.IsNullOrEmpty(Description))
        {
            float descY = sr.Y + padY + titleHPx + MathF.Round(4f * s);
            float descH = Math.Max(12f, sr.Bottom - padY - descY);
            NativeDraw.DrawRoleText(g, Description, new RectangleF(sr.X + padX, descY, twPx, descH),
                SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark, vAlign: StringAlignment.Near, multiline: true, ellipsis: false);
        }
    }
}

internal sealed class UiToolCard : UiElement
{
    public string Title { get; set; }
    public string Subtitle { get; set; }
    public string Glyph { get; set; }
    public string Status { get; set; } = "";
    public bool Compact { get; set; }
    public bool MatrixCell { get; set; }
    public UiToggle? Toggle { get; set; }
    public Action OnClick { get; }

    public UiToolCard(string title, string subtitle, string glyph, Action onClick, UiToggle? toggle = null, bool compact = false)
    {
        Title = title;
        Subtitle = subtitle;
        Glyph = glyph;
        Tooltip = subtitle;
        OnClick = onClick;
        Toggle = toggle;
        Compact = compact;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) => new(availWidth, Compact ? 56f : 64f);

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        if (Toggle != null)
        {
            var sz = Toggle.Measure(g, 50f, scale);
            Toggle.Arrange(new RectangleF(rect.Right - 14f - sz.Width, rect.Y + 10f + (20f - sz.Height) * 0.5f, sz.Width, sz.Height));
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        Toggle?.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        bool hovered = ctx.Hovered == this;
        bool pressed = ctx.Pressed == this;
        bool active = Toggle == null || Toggle.IsOn;

        NativeDraw.DrawElevatedCard(g, sr, 0f, s, t, hovered, pressed, dimmed: !active);

        float padX = 14f * s;
        float topY = sr.Y + 10f * s;
        float topH = 20f * s;
        float rightReserve = Toggle != null ? 44f * s : 16f * s;
        float titleW = Math.Max(20f * s, sr.Width - padX * 2f - rightReserve);

        NativeDraw.DrawRoleText(g, Title, new RectangleF(sr.X + padX, topY, titleW, topH),
            SineTextRole.Control, s, active ? t.InkPrimary : t.InkSecondary, strong: active, dark: t.Dark);

        Toggle?.Paint(g, ctx);

        float botY = sr.Y + 34f * s;
        float botH = 18f * s;
        NativeDraw.DrawRoleText(g, Subtitle, new RectangleF(sr.X + padX, botY, Math.Max(20f * s, sr.Width - padX * 2f), botH),
            SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark);
    }

    public override UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        if (Toggle?.HitTest(pt) is { } th) return th;
        return this;
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        if (!Enabled) return;
        ctx.Pressed = this;
        ctx.Captured = this;
    }

    public override void OnMouseUp(UiContext ctx, PointF pt)
    {
        bool wasPressed = ctx.Pressed == this;
        if (ctx.Pressed == this) ctx.Pressed = null;
        if (ctx.Captured == this) ctx.Captured = null;
        if (wasPressed && Enabled && Bounds.Contains(pt)) OnClick();
    }
}

/// <summary>
/// First-principles SinE-Win workbench card for daily utility modules:
/// - Strict 0px geometry with bg.elevated / border.control (hover: bg.subtle + border.strong + 2 DIP contact shadow)
/// - Top row: strong module name + independent 36x18 UiToggle
/// - Middle: concise <=18-char capability summary
/// - Bottom: semantic status indicator (left) + tabular shortcut badge & drill-down chevron (right)
/// </summary>
internal sealed class UiModuleCard : UiElement
{
    public string Title { get; set; }
    public string Description { get; set; }
    public string StatusText { get; set; } = "";
    public StatusTone StatusToneValue { get; set; } = StatusTone.Neutral;
    public string ShortcutCue { get; set; } = "";
    public UiToggle? Toggle { get; set; }
    public Action OnClick { get; }

    public UiModuleCard(string title, string description, Action onClick, UiToggle? toggle = null)
    {
        Title = title;
        Description = description;
        OnClick = onClick;
        Toggle = toggle;
    }

    public override UiElement? HitTestRow(PointF pt) => Visible && Bounds.Contains(pt) ? this : null;

    public override UiElement? FindRowContaining(UiElement target)
    {
        if (!Visible) return null;
        if (ReferenceEquals(this, target) || ReferenceEquals(Toggle, target)) return this;
        return null;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) => new(availWidth, 116f);

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        if (Toggle != null)
        {
            var sz = Toggle.Measure(g, 50f, scale);
            Toggle.Arrange(new RectangleF(rect.Right - 16f - sz.Width, rect.Y + 16f + (20f - sz.Height) * 0.5f, sz.Width, sz.Height));
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        Toggle?.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        bool hovered = ctx.Hovered == this || ReferenceEquals(ctx.HoveredRow, this);
        bool pressed = ctx.Pressed == this;
        bool active = Toggle == null || Toggle.IsOn;
        bool hasError = StatusToneValue == StatusTone.Danger;

        if (!t.HighContrast)
        {
            if (pressed)
                sr = new RectangleF(sr.X + 1f, sr.Y + 1f, sr.Width, sr.Height);
            else if (hovered)
                NativeDraw.DrawContactShadow(g, t, sr, s, offsetDip: 2f);
        }

        Color fill = pressed
            ? t.BgMuted
            : hovered
                ? t.BgSubtle
                : active
                    ? t.BgElevated
                    : t.BgSurface;
        Color border = hasError
            ? t.DangerBorder
            : (hovered || pressed)
                ? t.BorderStrong
                : active
                    ? t.BorderControl
                    : t.BorderSubtle;

        NativeDraw.FillRect(g, sr, fill);
        NativeDraw.StrokeInsetBox(g, sr, 1, border);

        if (hasError)
        {
            float barW = MathF.Max(2f, MathF.Round(3f * s));
            NativeDraw.FillRect(g, new RectangleF(sr.X, sr.Y, barW, sr.Height), t.DangerFill);
        }

        float padX = MathF.Round(16f * s);
        float topY = MathF.Round(sr.Y + 16f * s);
        float titleH = MathF.Round(20f * s);
        float toggleReserve = Toggle != null ? MathF.Round((Toggle.Bounds.Width + 12f) * s) : 0f;
        float titleW = Math.Max(20f * s, sr.Width - padX * 2f - toggleReserve);

        NativeDraw.DrawRoleText(g, Title, new RectangleF(sr.X + padX, topY, titleW, titleH),
            SineTextRole.Control, s, active || hovered ? t.InkPrimary : t.InkSecondary, strong: true, dark: t.Dark);

        Toggle?.Paint(g, ctx);

        float descY = topY + titleH + MathF.Round(8f * s);
        float descH = MathF.Round(20f * s);
        NativeDraw.DrawRoleText(g, Description, new RectangleF(sr.X + padX, descY, Math.Max(20f * s, sr.Width - padX * 2f), descH),
            SineTextRole.Caption, s, active ? t.InkSecondary : t.InkTertiary, dark: t.Dark);

        // Footer hairline + live status (left) + shortcut badge & chevron (right)
        float footY = MathF.Round(sr.Bottom - 36f * s);
        float footH = MathF.Round(24f * s);
        float rightEdge = sr.Right - padX;

        float chevW = MathF.Round(14f * s);
        NativeDraw.DrawSineIcon(g, SineIconId.ChevronRight, new RectangleF(rightEdge - chevW, footY, chevW, footH), 12f, s,
            hovered ? t.IconSelected : t.IconSupporting);
        rightEdge -= chevW + MathF.Round(6f * s);

        if (!string.IsNullOrWhiteSpace(ShortcutCue))
        {
            float badgeH = MathF.Round(20f * s);
            float badgeW = MathF.Ceiling(NativeDraw.MeasureRoleText(ShortcutCue, SineTextRole.Micro, s, dark: t.Dark).Width * s) + MathF.Round(12f * s);
            float maxBadgeW = Math.Max(40f * s, (sr.Width - padX * 2f) * 0.62f);
            badgeW = Math.Min(badgeW, maxBadgeW);
            var badgeRect = new RectangleF(rightEdge - badgeW, MathF.Round(footY + (footH - badgeH) * 0.5f), badgeW, badgeH);
            NativeDraw.DrawBadge(g, t, badgeRect, ShortcutCue, StatusTone.Neutral, s);
            rightEdge -= badgeW + MathF.Round(8f * s);
        }

        float statusW = Math.Max(30f * s, rightEdge - (sr.X + padX));
        var statusRect = new RectangleF(sr.X + padX, footY, statusW, footH);
        if (!string.IsNullOrWhiteSpace(StatusText))
        {
            if (StatusToneValue is StatusTone.Danger or StatusTone.Success or StatusTone.Warning or StatusTone.Info)
            {
                NativeDraw.DrawStatusIndicator(g, t, statusRect, StatusText, StatusToneValue, s);
            }
            else
            {
                NativeDraw.DrawRoleText(g, StatusText, statusRect, SineTextRole.Caption, s, t.InkTertiary, dark: t.Dark);
            }
        }
    }

    public override UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        if (Toggle?.HitTest(pt) is { } th) return th;
        return this;
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        if (!Enabled) return;
        ctx.Pressed = this;
        ctx.Captured = this;
    }

    public override void OnMouseUp(UiContext ctx, PointF pt)
    {
        bool wasPressed = ctx.Pressed == this;
        if (ctx.Pressed == this) ctx.Pressed = null;
        if (ctx.Captured == this) ctx.Captured = null;
        if (wasPressed && Enabled && Bounds.Contains(pt)) OnClick();
    }
}

/// <summary>
/// Sharp 0px semantic alert / request banner (SinE-Win v2.0.0 tones with 3 DIP left indicator bar).
/// </summary>
internal sealed class UiBanner : UiElement
{
    public UiStack Body { get; } = new() { PadH = 16f, PadV = 12f, Spacing = 6f };
    public bool IsError { get; set; }
    public bool IsSuccess { get; set; }
    public StatusTone? ToneOverride { get; set; }

    public UiBanner() { MarginTop = 8f; MarginBottom = 12f; }

    public override SizeF Measure(Graphics g, float availWidth, float scale) =>
        Visible ? Body.Measure(g, availWidth, scale) : SizeF.Empty;

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        Body.ArrangeWithGraphics(g, rect, scale);
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        Body.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        var tone = ToneOverride ?? (IsError ? StatusTone.Danger : IsSuccess ? StatusTone.Success : StatusTone.Warning);
        var (fill, _, bg, border, _) = t.ToneColors(tone);

        NativeDraw.FillRect(g, sr, bg);
        NativeDraw.StrokeInsetBox(g, sr, 1, border);
        float barW = MathF.Max(2f, MathF.Round(3f * s));
        NativeDraw.FillRect(g, new RectangleF(sr.X, sr.Y, barW, sr.Height), fill);
        Body.Paint(g, ctx);
    }

    public override UiElement? HitTest(PointF pt) => Visible && Bounds.Contains(pt) ? Body.HitTest(pt) : null;
    public override UiElement? HitTestRow(PointF pt) => Visible && Bounds.Contains(pt) ? Body.HitTestRow(pt) : null;
    public override UiElement? FindRowContaining(UiElement target) => Visible ? Body.FindRowContaining(target) : null;
}

/// <summary>
/// Sharp 0px recessed viewport diagram for 4-edge KeyMouse screen topology.
/// </summary>
internal sealed class UiTopology : UiElement
{
    public (string Text, bool Configured, bool Ready) Center { get; set; }
    public (string Text, bool Configured, bool Ready) Left { get; set; }
    public (string Text, bool Configured, bool Ready) Right { get; set; }
    public (string Text, bool Configured, bool Ready) Top { get; set; }
    public (string Text, bool Configured, bool Ready) Bottom { get; set; }

    public UiTopology() { MarginTop = 12f; MarginBottom = 16f; }

    public override SizeF Measure(Graphics g, float availWidth, float scale) => new(availWidth, 168f);

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;

        NativeDraw.FillRect(g, sr, t.BgRecessed);
        NativeDraw.StrokeInsetBox(g, sr, 1, t.BorderSubtle);

        float cw = 164f * s, sw = 136f * s, ch = 50f * s, sh = 32f * s, gap = 8f * s;
        float totalW = sw * 2f + cw + gap * 2f;
        float totalH = sh * 2f + ch + gap * 2f;
        float ox = MathF.Round(sr.X + (sr.Width - totalW) * 0.5f);
        float oy = MathF.Round(sr.Y + (sr.Height - totalH) * 0.5f);

        void Tile(RectangleF r, (string Text, bool Configured, bool Ready) st, bool self)
        {
            Color bg = self ? t.AccentBg : st.Ready ? t.SuccessBg : st.Configured ? t.BgSurface : Color.Transparent;
            Color bd = self ? t.FocusRing : st.Ready ? t.SuccessBorder : st.Configured ? t.BorderControl : t.BorderSubtle;
            if (bg.A > 0) NativeDraw.FillRect(g, r, bg);
            NativeDraw.StrokeInsetBox(g, r, 1, bd);
            if (self)
            {
                float barW = MathF.Max(2f, MathF.Round(3f * s));
                NativeDraw.FillRect(g, new RectangleF(r.X, r.Y, barW, r.Height), t.AccentFill);
                NativeDraw.DrawRoleText(g, st.Text, new RectangleF(r.X + 8f * s, r.Y + 6f * s, r.Width - 16f * s, 20f * s),
                    SineTextRole.Caption, s, t.InkPrimary, strong: true, dark: t.Dark, hAlign: StringAlignment.Center);
                NativeDraw.DrawRoleText(g, "本机", new RectangleF(r.X + 8f * s, r.Y + 26f * s, r.Width - 16f * s, 16f * s),
                    SineTextRole.Micro, s, t.InkSecondary, dark: t.Dark, hAlign: StringAlignment.Center);
            }
            else
            {
                NativeDraw.DrawRoleText(g, st.Text, new RectangleF(r.X + 8f * s, r.Y, r.Width - 16f * s, r.Height),
                    SineTextRole.Caption, s, st.Ready ? t.SuccessText : st.Configured ? t.InkPrimary : t.InkTertiary,
                    strong: st.Ready, dark: t.Dark, hAlign: StringAlignment.Center);
            }
        }

        Tile(new RectangleF(ox + sw + gap, oy, cw, sh), Top, false);
        Tile(new RectangleF(ox, oy + sh + gap, sw, ch), Left, false);
        Tile(new RectangleF(ox + sw + gap, oy + sh + gap, cw, ch), Center, true);
        Tile(new RectangleF(ox + sw + gap + cw + gap, oy + sh + gap, sw, ch), Right, false);
        Tile(new RectangleF(ox + sw + gap, oy + sh + gap + ch + gap, cw, sh), Bottom, false);
    }
}
