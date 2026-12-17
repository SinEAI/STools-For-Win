using System.Drawing;
using SinE.Icons;
using SinE.Tokens;
using SinE.Typography;

namespace STools.Desktop.NativeUi;

internal sealed class UiText : UiElement
{
    public string Text { get; set; }
    public float FontSize { get; set; } = 14f;
    public SineTextRole? Role { get; set; }
    public bool Bold { get; set; }
    public bool Muted { get; set; }
    public bool Ai { get; set; }
    public bool Error { get; set; }
    public bool Mono { get; set; }
    public bool Wrap { get; set; } = true;
    public StringAlignment Align { get; set; } = StringAlignment.Near;
    public float Opacity { get; set; } = 1f;

    public UiText(string text, float size = 14f, bool muted = false, bool ai = false)
    {
        Text = text;
        FontSize = size;
        Muted = muted;
        Ai = ai;
    }

    private SineTextRole EffectiveRole => Role ?? (FontSize <= 12.2f ? SineTextRole.Micro : FontSize <= 13.5f ? SineTextRole.Caption : SineTextRole.Control);

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        if (!Visible) return SizeF.Empty;
        float maxW = FixedWidth ?? Math.Min(availWidth, MaxWidth ?? availWidth);
        if (string.IsNullOrEmpty(Text)) return new SizeF(MinWidth ?? 0f, FontSize * 1.4f);
        if (!Mono)
        {
            var rsz = NativeDraw.MeasureRoleText(Text, EffectiveRole, scale, strong: Bold, dark: NativeTheme.IsDark, maxWidthDip: maxW, multiline: Wrap);
            float rw = Math.Max(MinWidth ?? 0f, FixedWidth ?? Math.Min(maxW, MathF.Ceiling(rsz.Width) + 2f));
            float rh = Math.Max(SineTypography.SpecFor(EffectiveRole).ResolveLineHeightDip(scale, Wrap), MathF.Ceiling(rsz.Height));
            return new SizeF(rw, rh);
        }
        var sz = NativeDraw.MeasureText(g, Text, FontSize * scale, Bold ? UiFontWeight.SemiBold : UiFontWeight.Regular, true, maxW * scale, singleLine: !Wrap);
        float w = Math.Max(MinWidth ?? 0f, FixedWidth ?? Math.Min(maxW, (sz.Width / scale) + 2f));
        float h = Math.Max(FontSize * 1.45f, (sz.Height / scale) + 2f);
        return new SizeF(w, h);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible || string.IsNullOrEmpty(Text)) return;
        var t = ctx.Theme;
        Color col = Error ? t.DangerText : Ai ? t.AccentText : Muted ? t.InkSecondary : t.InkPrimary;
        if (Opacity < 0.99f) col = Color.FromArgb((int)(col.A * Opacity), col);
        if (!Mono)
        {
            NativeDraw.DrawRoleText(g, Text, ctx.ScaleRect(Bounds), EffectiveRole, ctx.Scale, col,
                strong: Bold, dark: t.Dark, hAlign: Align, vAlign: Wrap ? StringAlignment.Near : StringAlignment.Center,
                multiline: Wrap, ellipsis: !Wrap);
            return;
        }
        NativeDraw.DrawText(g, Text, ctx.ScaleRect(Bounds), FontSize * ctx.Scale, col,
            Bold ? UiFontWeight.SemiBold : UiFontWeight.Regular, Align,
            Wrap ? StringAlignment.Near : StringAlignment.Center, true, singleLine: !Wrap, ellipsis: !Wrap);
    }
}

/// <summary>
/// Open-fluid page header matching SinE-Win draw_page_title (Title 22 DIP / 580, optional breadcrumb back link,
/// optional inline shortcut chip, optional concise subtitle, and right module toggle/control, zero bottom divider).
/// </summary>
internal sealed class UiHeader : UiElement
{
    public string Title { get; set; }
    public string? HelpTip { get; set; }
    public UiButton? BackButton { get; set; }
    public UiButton? ShortcutButton { get; set; }
    public UiElement? RightControl { get; set; }
    public float InsetH { get; set; }
    public float RightExtraInset { get; set; }

    public UiHeader(string title, string? helpTip = null, UiElement? rightControl = null, string? backLabel = null, Action? onBack = null)
    {
        Title = title;
        HelpTip = helpTip;
        RightControl = rightControl;
        if (!string.IsNullOrWhiteSpace(backLabel) && onBack != null)
        {
            BackButton = new UiButton(backLabel, onBack, style: ButtonStyle.Ghost, icon: SineIconId.ChevronLeft)
            {
                FixedHeight = 26f
            };
        }
        MarginBottom = 0f;
    }

    public void SetShortcutAction(string text, Action onClick)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            ShortcutButton = null;
            return;
        }
        if (ShortcutButton == null)
        {
            ShortcutButton = new UiButton(text, onClick, style: ButtonStyle.Chip)
            {
                FixedHeight = 26f,
                Tooltip = "点击前往快捷键设置"
            };
        }
        else
        {
            ShortcutButton.Label = text;
        }
    }

    private float BackRowHeight => BackButton is { Visible: true } ? 32f : 0f;

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        float innerW = Math.Max(80f, availWidth - InsetH * 2f);
        float titleH = Math.Max(30f, SineTypography.Title.ResolveLineHeightDip(scale) + 2f);
        float subH = 0f;
        if (!string.IsNullOrWhiteSpace(HelpTip))
        {
            float proseW = Math.Min(innerW, SineTokens.Layout.MaxColumnDip);
            subH = 4f + MathF.Ceiling(NativeDraw.MeasureRoleText(HelpTip, SineTextRole.Caption, scale, dark: NativeTheme.IsDark, maxWidthDip: proseW, multiline: true).Height);
        }
        return new SizeF(availWidth, BackRowHeight + titleH + subH + SineTokens.Space.MdDip);
    }

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        float y = rect.Y;
        if (BackButton is { Visible: true })
        {
            var bsz = BackButton.Measure(g, 180f, scale);
            // Pull left by 8 DIP so chevron aligns optically with Title's left edge
            BackButton.Arrange(new RectangleF(Math.Max(rect.X, rect.X + InsetH - 8f), y, bsz.Width, bsz.Height));
            y += BackRowHeight;
        }

        float titleH = Math.Max(30f, SineTypography.Title.ResolveLineHeightDip(scale) + 2f);
        float rightPad = InsetH + RightExtraInset;
        float rightEdge = rect.Right - rightPad;
        float innerW = Math.Max(40f, rect.Width - InsetH - rightPad);

        if (RightControl is { Visible: true })
        {
            var rsz = RightControl.Measure(g, innerW * 0.45f, scale);
            var rr = new RectangleF(rightEdge - rsz.Width, y + (titleH - rsz.Height) * 0.5f, rsz.Width, rsz.Height);
            if (RightControl is UiInline inl) inl.ArrangeWithGraphics(g, rr, scale);
            else RightControl.Arrange(rr);
            rightEdge = rr.Left - 12f;
        }

        if (ShortcutButton is { Visible: true })
        {
            var ssz = ShortcutButton.Measure(g, Math.Min(220f, innerW * 0.42f), scale);
            var sr = new RectangleF(rightEdge - ssz.Width, y + (titleH - ssz.Height) * 0.5f, ssz.Width, ssz.Height);
            ShortcutButton.Arrange(sr);
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        BackButton?.OffsetBounds(dy);
        ShortcutButton?.OffsetBounds(dy);
        RightControl?.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        float padX = MathF.Round(InsetH * s);
        float rightPad = MathF.Round((InsetH + RightExtraInset) * s);
        float titleTopPx = sr.Y + MathF.Round(BackRowHeight * s);
        float titleH = Math.Max(30f, SineTypography.Title.ResolveLineHeightDip(s) + 2f) * s;

        BackButton?.Paint(g, ctx);

        float rightLimitPx = sr.Right - rightPad;
        if (RightControl is { Visible: true })
            rightLimitPx = Math.Min(rightLimitPx, RightControl.Bounds.Left * s - 12f * s);
        if (ShortcutButton is { Visible: true })
            rightLimitPx = Math.Min(rightLimitPx, ShortcutButton.Bounds.Left * s - 12f * s);
        float textW = Math.Max(40f * s, rightLimitPx - (sr.X + padX));

        NativeDraw.DrawRoleText(g, Title, new RectangleF(sr.X + padX, titleTopPx, textW, titleH),
            SineTextRole.Title, s, t.InkPrimary, strong: false, dark: t.Dark, vAlign: StringAlignment.Center);

        if (!string.IsNullOrWhiteSpace(HelpTip))
        {
            float maxProsePx = Math.Min(Math.Max(40f * s, sr.Width - padX * 2f), SineTokens.Layout.MaxColumnDip * s);
            float subY = titleTopPx + titleH + MathF.Round(4f * s);
            float subH = Math.Max(14f, sr.Bottom - subY - SineTokens.Space.MdDip * s + 4f);
            NativeDraw.DrawRoleText(g, HelpTip, new RectangleF(sr.X + padX, subY, maxProsePx, subH),
                SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark, vAlign: StringAlignment.Near, multiline: true, ellipsis: false);
        }

        ShortcutButton?.Paint(g, ctx);
        RightControl?.Paint(g, ctx);
    }

    public override UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        if (BackButton?.HitTest(pt) is { } bh) return bh;
        if (ShortcutButton?.HitTest(pt) is { } sh) return sh;
        return RightControl?.HitTest(pt);
    }
}

/// <summary>
/// Section heading matching SinE-Win draw_section_header:
/// Generous top breathing space + 3 DIP Brand Yellow vertical bar + Section (17 DIP / 575) title, no bottom hairline.
/// </summary>
internal sealed class UiSection : UiElement
{
    public string Title { get; set; }
    public string? Subtitle { get; set; }
    public bool Ai { get; set; }
    public UiElement? Action { get; set; }
    public float InsetH { get; set; }
    public bool SuppressTopBorder { get; set; }
    public bool IsFirst { get; set; }

    public UiSection(string title, UiElement? action = null, bool ai = false, string? subtitle = null)
    {
        Title = title;
        Action = action;
        Ai = ai;
        Subtitle = subtitle;
    }

    private float TopSpace => IsFirst ? SineTokens.Space.XsDip : SineTokens.Space.XlDip;

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        if (!Visible) return SizeF.Empty;
        float titleH = MathF.Ceiling(SineTypography.Section.ResolveLineHeightDip(scale));
        float bandH = Math.Max(26f, titleH + 4f);
        if (Action is { Visible: true })
            bandH = Math.Max(bandH, Action.Measure(g, Math.Max(40f, availWidth - InsetH * 2f) * 0.5f, scale).Height);
        float subH = 0f;
        if (!string.IsNullOrWhiteSpace(Subtitle))
        {
            float proseW = Math.Min(Math.Max(80f, availWidth - InsetH * 2f), SineTokens.Layout.MaxColumnDip);
            subH = 4f + MathF.Ceiling(NativeDraw.MeasureRoleText(Subtitle, SineTextRole.Caption, scale, dark: NativeTheme.IsDark, maxWidthDip: proseW, multiline: true).Height);
        }
        return new SizeF(availWidth, TopSpace + bandH + subH + SineTokens.Space.XsDip);
    }

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        if (Action is { Visible: true })
        {
            float bandTop = rect.Y + TopSpace;
            float titleH = MathF.Ceiling(SineTypography.Section.ResolveLineHeightDip(scale));
            float bandH = Math.Max(26f, titleH + 4f);
            float innerW = Math.Max(40f, rect.Width - InsetH * 2f);
            var sz = Action.Measure(g, innerW * 0.5f, scale);
            bandH = Math.Max(bandH, sz.Height);
            var ar = new RectangleF(rect.Right - InsetH - sz.Width, bandTop + (bandH - sz.Height) * 0.5f, sz.Width, sz.Height);
            if (Action is UiInline inl) inl.ArrangeWithGraphics(g, ar, scale);
            else Action.Arrange(ar);
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        Action?.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        float padX = MathF.Round(InsetH * s);
        float bandY = MathF.Round(sr.Y + TopSpace * s);
        float titleH = Math.Max(26f, MathF.Ceiling(SineTypography.Section.ResolveLineHeightDip(s)) + 4f);
        if (Action is { Visible: true }) titleH = Math.Max(titleH, Action.Bounds.Height);
        float bandHPx = MathF.Round(titleH * s);

        float barW = MathF.Max(2f, MathF.Round(3f * s));
        float barH = MathF.Round(14f * s);
        float barGap = MathF.Round(SineTokens.Space.XsDip * s);
        NativeDraw.FillRect(g, new RectangleF(sr.X + padX, MathF.Round(bandY + (bandHPx - barH) * 0.5f), barW, barH), t.AccentFill);

        float rightReserve = Action is { Visible: true } ? Action.Bounds.Width * s + 12f * s : 0f;
        float textX = sr.X + padX + barW + barGap;
        NativeDraw.DrawRoleText(g, Title, new RectangleF(textX, bandY, Math.Max(1f, sr.Right - padX - rightReserve - textX), bandHPx),
            SineTextRole.Section, s, t.InkPrimary, strong: false, dark: t.Dark, vAlign: StringAlignment.Center);

        if (!string.IsNullOrWhiteSpace(Subtitle))
        {
            float maxProsePx = Math.Min(Math.Max(40f * s, sr.Width - padX * 2f), SineTokens.Layout.MaxColumnDip * s);
            float subY = bandY + bandHPx + MathF.Round(2f * s);
            float subH = Math.Max(14f, sr.Bottom - subY);
            NativeDraw.DrawRoleText(g, Subtitle, new RectangleF(sr.X + padX, subY, maxProsePx, subH),
                SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark, vAlign: StringAlignment.Near, multiline: true, ellipsis: false);
        }

        Action?.Paint(g, ctx);
    }

    public override UiElement? HitTest(PointF pt) => Visible && Bounds.Contains(pt) ? Action?.HitTest(pt) : null;
}

/// <summary>
/// Adaptive setting / form row matching SinE-Win draw_form_row:
/// Inline title + readable wrapped description (prose max 680 DIP), automatic vertical stacking on narrow widths,
/// 1px border.subtle hairline, and accent.bg + 3 DIP yellow bar selection state.
/// </summary>
internal sealed class UiRow : UiElement
{
    private const float RowMinTextW = 160f;
    private const float RowGap = SineTokens.Space.LgDip;
    private const float ProseCapDip = 680f;

    public string Title { get; set; }
    public string Subtext { get; set; }
    public bool ShowSubtext { get; set; }
    public string? Cue { get; set; }
    public string? DetailText { get; set; }
    public (string Label, Action OnClick)? InspectorAction { get; set; }
    public float InsetH { get; set; }
    public List<(string Text, bool Warn)> Tags { get; } = [];
    public UiElement? RightControl { get; set; }
    public bool Dimmed { get; set; }
    public bool ShowDivider { get; set; } = true;
    public bool SuppressDivider { get; set; }
    public Action<string[]>? OnFilesDropped { get; set; }

    private bool _stacked;
    private RectangleF _textRect;

    public UiRow(string title, string subtext, UiElement? rightControl, bool showSubtext = true, float minHeight = 56f)
    {
        Title = title;
        Subtext = subtext ?? "";
        ShowSubtext = showSubtext;
        RightControl = rightControl;
        MinHeight = minHeight;
    }

    private string EffectiveSubtext()
    {
        if (!ShowSubtext) return "";
        string baseText = Subtext;
        if (!string.IsNullOrWhiteSpace(DetailText) && !baseText.Contains(DetailText, StringComparison.Ordinal))
        {
            return string.IsNullOrWhiteSpace(baseText) ? DetailText : $"{baseText} 例：{DetailText}";
        }
        return baseText;
    }

    public override UiElement? HitTestRow(PointF pt) => Visible && Bounds.Contains(pt) ? this : null;

    public override UiElement? FindRowContaining(UiElement target)
    {
        if (!Visible) return null;
        if (ReferenceEquals(this, target)) return this;
        if (RightControl != null && ContainsElement(RightControl, target)) return this;
        return null;
    }

    private static bool ContainsElement(UiElement root, UiElement target)
    {
        if (ReferenceEquals(root, target)) return true;
        if (root is UiInline inl)
        {
            foreach (var ch in inl.Children)
                if (ContainsElement(ch, target)) return true;
        }
        return false;
    }

    private (float TotalH, bool Stacked, float RightW, float RightH, float TextW, float TextH) ComputeLayout(Graphics g, float availWidth, float scale)
    {
        float innerW = Math.Max(80f, availWidth - InsetH * 2f);
        string sub = EffectiveSubtext();
        bool hasSub = !string.IsNullOrWhiteSpace(sub);

        float rightW = 0f, rightH = 0f;
        if (RightControl is { Visible: true })
        {
            var rsz = RightControl.Measure(g, innerW * 0.62f, scale);
            rightW = Math.Min(innerW, rsz.Width);
            rightH = rsz.Height;
        }

        bool stacked = RightControl is { Visible: true } && innerW < rightW + RowMinTextW + RowGap;
        float textW = stacked
            ? Math.Min(innerW, ProseCapDip)
            : Math.Min(Math.Max(60f, innerW - (rightW > 0f ? rightW + RowGap : 0f)), ProseCapDip);

        float titleH = MathF.Ceiling(SineTypography.Control.ResolveLineHeightDip(scale));
        float subH = hasSub
            ? MathF.Ceiling(NativeDraw.MeasureRoleText(sub, SineTextRole.Caption, scale, dark: NativeTheme.IsDark, maxWidthDip: textW, multiline: true).Height)
            : 0f;
        float textH = hasSub ? titleH + 3f + subH : titleH;

        if (stacked)
        {
            var stackCtrlSz = RightControl!.Measure(g, innerW, scale);
            rightW = Math.Min(innerW, stackCtrlSz.Width);
            rightH = stackCtrlSz.Height;
            float totalH = 10f + textH + 8f + rightH + 12f;
            return (totalH, true, rightW, rightH, textW, textH);
        }

        float minH = hasSub ? Math.Max(MinHeight ?? SineTokens.Control.RowHeightStandardDip, SineTokens.Control.RowHeightStandardDip) : Math.Min(MinHeight ?? 44f, 44f);
        float rowH = Math.Max(minH, Math.Max(textH + 18f, rightH + 16f));
        return (rowH, false, rightW, rightH, textW, textH);
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        if (!Visible) return SizeF.Empty;
        var m = ComputeLayout(g, availWidth, scale);
        return new SizeF(availWidth, m.TotalH);
    }

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        var m = ComputeLayout(g, rect.Width, scale);
        _stacked = m.Stacked;

        if (m.Stacked)
        {
            _textRect = new RectangleF(rect.X + InsetH, rect.Y + 10f, m.TextW, m.TextH);
            if (RightControl is { Visible: true })
            {
                var rr = new RectangleF(rect.X + InsetH, _textRect.Bottom + 8f, m.RightW, m.RightH);
                if (RightControl is UiInline inl) inl.ArrangeWithGraphics(g, rr, scale);
                else RightControl.Arrange(rr);
            }
        }
        else
        {
            _textRect = new RectangleF(rect.X + InsetH, rect.Y, m.TextW, rect.Height);
            if (RightControl is { Visible: true })
            {
                var rr = new RectangleF(rect.Right - InsetH - m.RightW, rect.Y + (rect.Height - m.RightH) * 0.5f, m.RightW, m.RightH);
                if (RightControl is UiInline inl) inl.ArrangeWithGraphics(g, rr, scale);
                else RightControl.Arrange(rr);
            }
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        _textRect = new RectangleF(_textRect.X, _textRect.Y + dy, _textRect.Width, _textRect.Height);
        RightControl?.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        float padX = MathF.Round(InsetH * s);
        bool selected = ReferenceEquals(ctx.SelectedRow, this);
        bool hovered = ReferenceEquals(ctx.HoveredRow, this);

        // Unified draw_list_row_state (accent.bg + 3 DIP yellow bar for selected, bg.subtle for hover)
        if (InsetH > 0f)
        {
            var rowBgRect = new RectangleF(sr.X + padX - MathF.Round(8f * s), sr.Y, sr.Width - (padX - MathF.Round(8f * s)) * 2f, sr.Height);
            if (selected)
            {
                NativeDraw.FillRect(g, rowBgRect, t.HighContrast ? t.BgSubtle : t.AccentBg);
                NativeDraw.FillRect(g, new RectangleF(rowBgRect.X, rowBgRect.Y, MathF.Max(2f, MathF.Round(3f * s)), rowBgRect.Height), t.AccentFill);
            }
            else if (hovered)
            {
                NativeDraw.FillRect(g, rowBgRect, t.BgSubtle);
            }
        }

        var tr = ctx.ScaleRect(_textRect);
        string sub = EffectiveSubtext();
        bool hasSub = !string.IsNullOrWhiteSpace(sub);
        Color titleCol = Dimmed ? t.InkSecondary : t.InkPrimary;

        if (hasSub)
        {
            float titleH = MathF.Ceiling(SineTypography.Control.ResolveLineHeightDip(s)) * s;
            float subH = MathF.Ceiling(NativeDraw.MeasureRoleText(sub, SineTextRole.Caption, s, dark: t.Dark, maxWidthDip: _textRect.Width, multiline: true).Height) * s;
            float blockH = titleH + 3f * s + subH;
            float topY = _stacked ? tr.Y : MathF.Round(tr.Y + (tr.Height - blockH) * 0.5f);

            float titleAvail = tr.Width;
            float titleW = Tags.Count > 0 || !string.IsNullOrEmpty(Cue)
                ? Math.Min(titleAvail - 60f * s, NativeDraw.MeasureRoleText(Title, SineTextRole.Control, s, strong: false, dark: t.Dark).Width * s + 4f * s)
                : titleAvail;

            NativeDraw.DrawRoleText(g, Title, new RectangleF(tr.X, topY, Math.Max(20f * s, titleW), titleH),
                SineTextRole.Control, s, titleCol, strong: selected, dark: t.Dark);

            float tx = tr.X + titleW + 8f * s;
            if (!string.IsNullOrEmpty(Cue) && tx + 40f * s < tr.Right)
            {
                float cw = NativeDraw.MeasureRoleText(Cue, SineTextRole.Micro, s, dark: t.Dark).Width * s + 12f * s;
                if (tx + cw <= tr.Right)
                {
                    NativeDraw.DrawBadge(g, t, new RectangleF(tx, MathF.Round(topY + (titleH - 18f * s) * 0.5f), cw, MathF.Round(18f * s)), Cue, StatusTone.Neutral, s);
                    tx += cw + 6f * s;
                }
            }
            foreach (var (tag, warn) in Tags)
            {
                float tw = NativeDraw.MeasureRoleText(tag, SineTextRole.Micro, s, dark: t.Dark).Width * s + 12f * s;
                if (tx + tw > tr.Right) break;
                NativeDraw.DrawBadge(g, t, new RectangleF(tx, MathF.Round(topY + (titleH - 18f * s) * 0.5f), tw, MathF.Round(18f * s)),
                    tag, warn ? StatusTone.Danger : StatusTone.Neutral, s);
                tx += tw + 6f * s;
            }

            NativeDraw.DrawRoleText(g, sub, new RectangleF(tr.X, topY + titleH + MathF.Round(3f * s), tr.Width, subH + 4f),
                SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark, vAlign: StringAlignment.Near, multiline: true, ellipsis: false);
        }
        else
        {
            NativeDraw.DrawRoleText(g, Title, tr, SineTextRole.Control, s, titleCol, strong: selected, dark: t.Dark);
        }

        RightControl?.Paint(g, ctx);
        if (ShowDivider && !SuppressDivider)
            NativeDraw.DrawHairlineH(g, sr.X + padX, sr.Bottom - 1f, sr.Width - padX * 2f, t.BorderSubtle);
    }

    public override UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        if (RightControl?.HitTest(pt) is { } rh) return rh;
        return null;
    }
}

internal sealed class UiSubRow : UiElement
{
    public UiRow Inner { get; }
    public bool SuppressDivider { get; set; }
    public float InsetH { get; set; }

    public UiSubRow(string title, UiElement control, string helpTip = "")
    {
        Inner = new UiRow(title, helpTip, control, showSubtext: !string.IsNullOrWhiteSpace(helpTip), minHeight: 44f) { ShowDivider = false };
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) =>
        Visible ? new SizeF(availWidth, Inner.Measure(g, Math.Max(40f, availWidth - InsetH * 2f - 16f), scale).Height) : SizeF.Empty;

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        Inner.InsetH = 0f;
        Inner.ArrangeWithGraphics(g, new RectangleF(rect.X + InsetH + 16f, rect.Y, Math.Max(40f, rect.Width - InsetH * 2f - 16f), rect.Height), scale);
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        Inner.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        float padX = MathF.Round(InsetH * s);
        bool selected = ReferenceEquals(ctx.SelectedRow, Inner);
        NativeDraw.FillRect(g, new RectangleF(sr.X + padX + MathF.Round(4f * s), sr.Y + MathF.Round(10f * s), MathF.Max(2f, MathF.Round(2f * s)), MathF.Max(10f, sr.Height - MathF.Round(20f * s))),
            selected ? ctx.Theme.AccentFill : ctx.Theme.BorderControl);
        Inner.Paint(g, ctx);
        if (!SuppressDivider)
            NativeDraw.DrawHairlineH(g, sr.X + padX + MathF.Round(16f * s), sr.Bottom - 1f, sr.Width - padX * 2f - MathF.Round(16f * s), ctx.Theme.BorderSubtle);
    }

    public override UiElement? HitTest(PointF pt) => Visible && Bounds.Contains(pt) ? Inner.HitTest(pt) : null;
    public override UiElement? HitTestRow(PointF pt) => Visible && Bounds.Contains(pt) ? Inner : null;
    public override UiElement? FindRowContaining(UiElement target) => Inner.FindRowContaining(target);
    public override IEnumerable<UiElement> SelectableRows() { if (Visible && !Bounds.IsEmpty) yield return Inner; }
}

internal sealed class UiEmptyRow : UiElement
{
    public string Text { get; set; }
    public SineIconId? Icon { get; set; }
    public UiElement? Action { get; set; }
    public bool SuppressDivider { get; set; }
    public float InsetH { get; set; }

    public UiEmptyRow(string text, UiElement? action = null, SineIconId? icon = null)
    {
        Text = text;
        Action = action;
        Icon = icon;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) => Visible ? new SizeF(availWidth, 48f) : SizeF.Empty;

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        if (Action is { Visible: true })
        {
            float innerW = Math.Max(40f, rect.Width - InsetH * 2f);
            var sz = Action.Measure(g, innerW * 0.5f, scale);
            var ar = new RectangleF(rect.Right - InsetH - sz.Width, rect.Y + (rect.Height - sz.Height) * 0.5f, sz.Width, sz.Height);
            if (Action is UiInline inl) inl.ArrangeWithGraphics(g, ar, scale);
            else Action.Arrange(ar);
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        Action?.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        float padX = MathF.Round(InsetH * s);
        float textX = sr.X + padX;
        if (Icon is { } ic)
        {
            NativeDraw.DrawSineIcon(g, ic, new RectangleF(textX, sr.Y, 18f * s, sr.Height), 16f, s, t.IconSupporting);
            textX += 24f * s;
        }
        float rw = Action is { Visible: true } ? Action.Bounds.Width * s + 14f * s : 0f;
        NativeDraw.DrawRoleText(g, Text, new RectangleF(textX, sr.Y, Math.Max(40f * s, sr.Right - padX - rw - textX), sr.Height),
            SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark);
        Action?.Paint(g, ctx);
        if (!SuppressDivider)
            NativeDraw.DrawHairlineH(g, sr.X + padX, sr.Bottom - 1f, sr.Width - padX * 2f, t.BorderSubtle);
    }

    public override UiElement? HitTest(PointF pt) => Visible && Bounds.Contains(pt) ? Action?.HitTest(pt) : null;
}

/// <summary>
/// Pure-typography module row for HomePage (zero duplicate sidebar icons!).
/// Displays Title + inline 1-line description + status indicator/shortcut + right Toggle/Button.
/// Clicking the row directly navigates to the module page.
/// </summary>
internal sealed class UiNavLinkRow : UiElement
{
    public string Title { get; set; }
    public string Description { get; set; }
    public string Glyph { get; set; }
    public string Status { get; set; } = "";
    public StatusTone StatusToneValue { get; set; } = StatusTone.Neutral;
    public string ShortcutCue { get; set; } = "";
    public string? ExtraMetricLabel { get; set; }
    public string? ExtraMetricValue { get; set; }
    public bool SelectOnly { get; set; }
    public bool ShowChevron { get; set; }
    public bool SuppressDivider { get; set; }
    public float InsetH { get; set; }
    public UiToggle? Toggle { get; set; }
    public UiElement? RightAction { get; set; }
    public Action OnClick { get; }

    public UiNavLinkRow(string title, string glyph, string description, Action onClick, bool showChevron = false, UiToggle? toggle = null, UiElement? rightAction = null, bool selectOnly = false)
    {
        Title = title;
        Glyph = glyph;
        Description = description;
        Tooltip = description;
        OnClick = onClick;
        ShowChevron = showChevron;
        Toggle = toggle;
        RightAction = rightAction;
        SelectOnly = selectOnly;
    }

    public override UiElement? HitTestRow(PointF pt) => Visible && Bounds.Contains(pt) ? this : null;

    public override UiElement? FindRowContaining(UiElement target)
    {
        if (!Visible) return null;
        if (ReferenceEquals(this, target) || ReferenceEquals(Toggle, target) || ReferenceEquals(RightAction, target)) return this;
        return null;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale) => new(availWidth, string.IsNullOrWhiteSpace(Description) ? 44f : 56f);

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        if (Toggle != null)
        {
            var sz = Toggle.Measure(g, 60f, scale);
            Toggle.Arrange(new RectangleF(rect.Right - InsetH - sz.Width, rect.Y + (rect.Height - sz.Height) * 0.5f, sz.Width, sz.Height));
        }
        else if (RightAction is { Visible: true })
        {
            var sz = RightAction.Measure(g, 120f, scale);
            RightAction.Arrange(new RectangleF(rect.Right - InsetH - sz.Width, rect.Y + (rect.Height - sz.Height) * 0.5f, sz.Width, sz.Height));
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        Toggle?.OffsetBounds(dy);
        RightAction?.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        float s = ctx.Scale;
        var sr = ctx.ScaleRect(Bounds);
        var t = ctx.Theme;
        float padX = MathF.Round(InsetH * s);
        bool selected = ReferenceEquals(ctx.SelectedRow, this);
        bool hovered = ReferenceEquals(ctx.HoveredRow, this) || ctx.Hovered == this;
        bool pressed = ctx.Pressed == this;

        var bgRect = new RectangleF(sr.X + padX - MathF.Round(8f * s), sr.Y, sr.Width - (padX - MathF.Round(8f * s)) * 2f, sr.Height);
        if (selected)
        {
            NativeDraw.FillRect(g, bgRect, t.HighContrast ? t.BgSubtle : t.AccentBg);
            NativeDraw.FillRect(g, new RectangleF(bgRect.X, bgRect.Y, MathF.Max(2f, MathF.Round(3f * s)), bgRect.Height), t.AccentFill);
        }
        else if (pressed)
        {
            NativeDraw.FillRect(g, bgRect, t.BgMuted);
        }
        else if (hovered)
        {
            NativeDraw.FillRect(g, bgRect, t.BgSubtle);
        }

        float titleX = sr.X + padX;
        float rightEdge = sr.Right - padX;
        float rightCtrlW = Toggle != null
            ? (Toggle.Bounds.Width + 16f) * s
            : RightAction is { Visible: true }
                ? (RightAction.Bounds.Width + 16f) * s
                : (ShowChevron ? 20f * s : 0f);
        float availRight = rightEdge - rightCtrlW;

        float statusW = 0f;
        if (!string.IsNullOrEmpty(Status))
        {
            bool isErr = Status == "需要处理";
            bool isOn = Toggle is { IsOn: true };
            var tone = isErr ? StatusTone.Danger : StatusToneValue != StatusTone.Neutral ? StatusToneValue : (isOn ? StatusTone.Success : StatusTone.Neutral);
            float measured = NativeDraw.MeasureRoleText(Status, SineTextRole.Caption, s, dark: t.Dark).Width * s + 16f * s;
            statusW = Math.Min(180f * s, measured);
            var stRect = new RectangleF(availRight - statusW, sr.Y, statusW, sr.Height);
            if (isErr || StatusToneValue != StatusTone.Neutral)
            {
                NativeDraw.DrawStatusIndicator(g, t, stRect, Status, tone, s, alignRight: true);
            }
            else
            {
                NativeDraw.DrawRoleText(g, Status, stRect, SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark, hAlign: StringAlignment.Far);
            }
            statusW += 16f * s;
        }

        float textW = Math.Max(40f * s, availRight - statusW - titleX);
        if (!string.IsNullOrWhiteSpace(Description))
        {
            float titleH = MathF.Ceiling(SineTypography.Control.ResolveLineHeightDip(s)) * s;
            float descH = MathF.Ceiling(SineTypography.Caption.ResolveLineHeightDip(s)) * s;
            float blockH = titleH + 2f * s + descH;
            float topY = MathF.Round(sr.Y + (sr.Height - blockH) * 0.5f);
            NativeDraw.DrawRoleText(g, Title, new RectangleF(titleX, topY, textW, titleH),
                SineTextRole.Control, s, t.InkPrimary, strong: true, dark: t.Dark);
            NativeDraw.DrawRoleText(g, Description, new RectangleF(titleX, topY + titleH + MathF.Round(2f * s), Math.Min(textW, 640f * s), descH),
                SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark);
        }
        else
        {
            NativeDraw.DrawRoleText(g, Title, new RectangleF(titleX, sr.Y, textW, sr.Height),
                SineTextRole.Control, s, t.InkPrimary, strong: true, dark: t.Dark);
        }

        if (Toggle == null && RightAction == null && ShowChevron)
            NativeDraw.DrawSineIcon(g, SineIconId.ChevronRight, new RectangleF(rightEdge - 14f * s, sr.Y, 14f * s, sr.Height), 12f, s, hovered ? t.IconSelected : t.IconSupporting);

        Toggle?.Paint(g, ctx);
        RightAction?.Paint(g, ctx);
        if (!SuppressDivider)
            NativeDraw.DrawHairlineH(g, titleX, sr.Bottom - 1f, rightEdge - titleX, t.BorderSubtle);
    }

    public override UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        if (Toggle?.HitTest(pt) is { } th) return th;
        if (RightAction?.HitTest(pt) is { } ah) return ah;
        return SelectOnly ? null : this;
    }

    public override void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick)
    {
        if (!Enabled || SelectOnly) return;
        ctx.Pressed = this;
        ctx.Captured = this;
    }

    public override void OnMouseUp(UiContext ctx, PointF pt)
    {
        bool wasPressed = ctx.Pressed == this;
        if (ctx.Pressed == this) ctx.Pressed = null;
        if (ctx.Captured == this) ctx.Captured = null;
        if (wasPressed && Enabled && !SelectOnly && Bounds.Contains(pt)) OnClick();
    }
}
