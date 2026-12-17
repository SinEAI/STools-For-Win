using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Icons;
using SinE.Tokens;
using SinE.Typography;

namespace STools.Desktop.NativeUi;

internal enum StatusTone : byte
{
    Neutral = 0,
    Info,
    Success,
    Warning,
    Danger,
}

/// <summary>
/// Frame-resolved spatial and control metrics strictly aligned with SinE-Tokens v2.0.0 & SinE-Win v2.0.0.
/// </summary>
internal readonly struct SineMetrics
{
    public const float TitleBarHeightDip = 36f;
    public const float CaptionButtonWidthDip = 46f;
    public const float ShadowAlphaLight = 0.055f;
    public const float ShadowAlphaDark = 0.32f;
    public const float ShadowAlphaHoverLight = 0.085f;
    public const float ShadowAlphaHoverDark = 0.42f;

    public readonly float DpiScale;
    public readonly float TextScale;
    public readonly float HairlineDip;

    public readonly float CompactH;
    public readonly float ControlH;
    public readonly float ComfortableH;
    public readonly float MinHit;
    public readonly float RowH;
    public readonly float FormRowMinH;
    public readonly float SectionHeaderH;
    public readonly float ToggleW;
    public readonly float ToggleH;

    public readonly float IconXs;
    public readonly float IconSm;
    public readonly float IconMd;
    public readonly float IconLg;

    public SineMetrics(float dpiScale, float textScale = 1f)
    {
        DpiScale = dpiScale > 0.25f ? dpiScale : 1f;
        TextScale = Math.Clamp(textScale, 1f, 2.25f);
        HairlineDip = 1f / DpiScale;

        CompactH = MathF.Ceiling((SineTokens.Control.HeightCompactDip * TextScale) / 4f) * 4f;
        ControlH = MathF.Ceiling((SineTokens.Control.HeightStandardDip * TextScale) / 4f) * 4f;
        ComfortableH = MathF.Ceiling((SineTokens.Control.HeightComfortableDip * TextScale) / 4f) * 4f;
        MinHit = SineTokens.Control.MinHitTargetDip;
        RowH = MathF.Ceiling((SineTokens.Control.RowHeightCompactDip * TextScale) / 4f) * 4f;
        FormRowMinH = MathF.Ceiling((SineTokens.Control.RowHeightStandardDip * TextScale) / 4f) * 4f;
        SectionHeaderH = MathF.Ceiling((SineTokens.Control.SectionHeaderHeightDip * TextScale) / 4f) * 4f;
        ToggleW = MathF.Round(36f * MathF.Min(TextScale, 1.35f));
        ToggleH = MathF.Round(18f * MathF.Min(TextScale, 1.35f));

        IconXs = MathF.Round(12f * MathF.Min(TextScale, 1.25f));
        IconSm = MathF.Round(16f * MathF.Min(TextScale, 1.25f));
        IconMd = MathF.Round(20f * MathF.Min(TextScale, 1.25f));
        IconLg = MathF.Round(24f * MathF.Min(TextScale, 1.25f));
    }

    public float SidebarExpandedW => MathF.Round(SineTokens.Layout.SidebarWidthDip * MathF.Max(1f, 1f + (TextScale - 1f) * 0.45f));
    public float SidebarCompactW => SineTokens.Layout.SidebarCompactDip;
    public float SidebarCollapseThreshold => SineTokens.Layout.SidebarCollapseThresholdDip + (TextScale - 1f) * 150f;
    public float Hysteresis => SineTokens.Layout.HysteresisDip;

    public float Snap(float dip) => MathF.Round(dip * DpiScale) / DpiScale;
    public float PxSpan(float dip) => MathF.Max(1f, MathF.Round(dip * DpiScale)) / DpiScale;
    public float Scaled(float dip) => MathF.Round(dip * TextScale);
    public float ProseWidth(float columnWidthDip) => MathF.Min(columnWidthDip, SineTokens.Layout.MaxColumnDip * TextScale);

    public float PagePadding(float stageWidthDip)
    {
        if (stageWidthDip < SineTokens.Layout.PageMarginTightThresholdDip) return SineTokens.Layout.PageMarginTightDip;
        if (stageWidthDip < SineTokens.Layout.PageMarginCompactThresholdDip) return SineTokens.Layout.PageMarginCompactDip;
        return SineTokens.Layout.PageMarginDip;
    }

    public RectangleF FluidPageColumn(RectangleF area, float stageWidthDip)
    {
        float rawPad = PagePadding(MathF.Max(area.Width, stageWidthDip));
        float maxPad = MathF.Floor(MathF.Max(32f, area.Width - 160f) * 0.5f);
        float padX = MathF.Min(rawPad, maxPad);
        float top = area.Height < 500f ? SineTokens.Space.MdDip : SineTokens.Space.XlDip;
        float availW = MathF.Max(160f, area.Width - padX * 2f);
        return new RectangleF(area.X + padX, area.Y + top, availW, MathF.Max(80f, area.Height - top - SineTokens.Space.MdDip));
    }
}

/// <summary>
/// SinE-Tokens v2.0.0 motion curves (tri-section cubic bezier where x(u) == u) and reduced-motion query.
/// </summary>
internal static class SineMotion
{
    public const float InstantSec = SineTokens.Motion.InstantMs / 1000f;
    public const float PanelExitSec = SineTokens.Motion.PanelExitMs / 1000f;
    public const float ControlSec = SineTokens.Motion.ControlMs / 1000f;
    public const float PanelEnterSec = SineTokens.Motion.PanelEnterMs / 1000f;

    public static float EaseOut(float t)
    {
        float u = Math.Clamp(t, 0f, 1f);
        float m = 1f - u;
        return 3f * m * m * u * (float)SineTokens.Motion.EaseDecelFirst + 3f * m * u * u * (float)SineTokens.Motion.EaseDecelSecond + u * u * u;
    }

    public static float Standard(float t)
    {
        float u = Math.Clamp(t, 0f, 1f);
        float m = 1f - u;
        return 3f * m * m * u * (float)SineTokens.Motion.EaseStandardFirst + 3f * m * u * u * (float)SineTokens.Motion.EaseStandardSecond + u * u * u;
    }

    public static bool SystemAnimationsEnabled()
    {
        int enabled = 1;
        return !SystemParametersInfoW(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, ref enabled, 0) || enabled != 0;
    }

    [DllImport("user32.dll")]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref int pvParam, uint fWinIni);
}

/// <summary>
/// Unified SinE-Tokens v2.0.0 palette (Light, Dark, and live Windows High Contrast).
/// Brand Yellow (#FFC72C) is the sole brand accent; Danger Red (#DA291C) is strictly reserved for destructive / error semantics.
/// </summary>
internal sealed class NativeTheme
{
    public bool Dark { get; }
    public bool HighContrast { get; }

    // ─── Official SinE-Tokens v2.0.0 Semantic Roles ───
    public Color BgSurface { get; }
    public Color BgElevated { get; }
    public Color BgCanvas { get; }
    public Color BgRecessed { get; }
    public Color BgSubtle { get; }
    public Color BgMuted { get; }

    public Color BorderSubtle { get; }
    public Color BorderControl { get; }
    public Color BorderStrong { get; }
    public Color FocusRing { get; }

    public Color InkPrimary { get; }
    public Color InkSecondary { get; }
    public Color InkTertiary { get; }
    public Color InkDisabled { get; }
    public Color InkInverse { get; }

    public Color IconSelected { get; }
    public Color IconAction { get; }
    public Color IconSupporting { get; }
    public Color IconDisabled { get; }

    public Color AccentFill { get; }
    public Color AccentHover { get; }
    public Color AccentPressed { get; }
    public Color AccentInk { get; }
    public Color AccentBg { get; }
    public Color AccentBorder { get; }
    public Color AccentText { get; }

    public Color DangerFill { get; }
    public Color DangerHover { get; }
    public Color DangerPressed { get; }
    public Color DangerInk { get; }
    public Color DangerBg { get; }
    public Color DangerBorder { get; }
    public Color DangerText { get; }

    public Color SuccessFill { get; }
    public Color SuccessInk { get; }
    public Color SuccessBg { get; }
    public Color SuccessBorder { get; }
    public Color SuccessText { get; }

    public Color InfoFill { get; }
    public Color InfoInk { get; }
    public Color InfoBg { get; }
    public Color InfoBorder { get; }
    public Color InfoText { get; }

    public Color WarningFill { get; }
    public Color WarningInk { get; }
    public Color WarningBg { get; }
    public Color WarningBorder { get; }
    public Color WarningText { get; }

    public Color OverlaySelection { get; }
    public Color OverlayMarquee { get; }
    public Color OverlayScrim { get; }

    // ─── Compatibility Aliases (for standalone popups / legacy call sites) ───
    public Color Bg => BgCanvas;
    public Color BgAlt => BgCanvas;
    public Color InspectorBg => BgCanvas;
    public Color Surface => BgSurface;
    public Color Chrome => BgRecessed;
    public Color ControlBg => BgSurface;
    public Color ControlHover => BgSubtle;
    public Color Border => BorderControl;
    public Color PopupBorder => BorderControl;
    public Color Divider => BorderSubtle;
    public Color Ink => InkPrimary;
    public Color InkSoft => InkSecondary;
    public Color Muted => InkSecondary;
    public Color Faint => InkTertiary;
    public Color RowSel => BgSubtle;
    public Color RowHover => BgSubtle;
    public Color InvertBg => Dark ? InkPrimary : InkPrimary;
    public Color InvertInk => InkInverse;
    public Color InvertMuted => InkTertiary;
    public Color Wash => BgMuted;
    public Color BrandRed => DangerFill;
    public Color BrandRedSoft => DangerBg;
    public Color BrandYellow => AccentFill;
    public Color BrandYellowHover => AccentHover;
    public Color BrandYellowBorder => AccentBorder;
    public Color BrandInk => AccentInk;
    public Color AiAccent => AccentText;
    public Color AiSoft => AccentBg;
    public Color Error => DangerText;
    public Color ErrorSoft => DangerBg;
    public Color Success => SuccessText;
    public Color SuccessSoft => SuccessBg;
    public Color InnerHighlight => Color.Transparent;
    public int ShadowAlpha => Dark ? 82 : 24;

    private static Color FromRgb(SineColorRgb c, byte alpha = 255) => Color.FromArgb(alpha, c.R, c.G, c.B);
    private static Color FromOverlay(SineOverlay ov, bool dark)
    {
        var rgb = dark ? ov.Dark : ov.Light;
        float a = dark ? ov.DarkAlpha : ov.LightAlpha;
        return Color.FromArgb(Math.Clamp((int)MathF.Round(a * 255f), 0, 255), rgb.R, rgb.G, rgb.B);
    }

    private NativeTheme(bool dark)
    {
        Dark = dark;
        HighContrast = false;
        var p = dark ? SineTokens.DarkPalette : SineTokens.LightPalette;

        BgSurface = FromRgb(p.BgSurface);
        BgElevated = FromRgb(p.BgElevated);
        BgCanvas = FromRgb(p.BgCanvas);
        BgRecessed = FromRgb(p.BgRecessed);
        BgSubtle = FromRgb(p.BgSubtle);
        BgMuted = FromRgb(p.BgMuted);

        BorderSubtle = FromRgb(p.BorderSubtle);
        BorderControl = FromRgb(p.BorderControl);
        BorderStrong = FromRgb(p.BorderStrong);
        FocusRing = FromRgb(p.FocusRing);

        InkPrimary = FromRgb(p.InkPrimary);
        InkSecondary = FromRgb(p.InkSecondary);
        InkTertiary = FromRgb(p.InkTertiary);
        InkDisabled = FromRgb(p.InkDisabled);
        InkInverse = FromRgb(p.InkInverse);

        IconSelected = FromRgb(p.IconSelected);
        IconAction = FromRgb(p.IconAction);
        IconSupporting = FromRgb(p.IconSupporting);
        IconDisabled = FromRgb(p.IconDisabled);

        AccentFill = FromRgb(p.AccentFill);
        AccentHover = FromRgb(p.AccentHover);
        AccentPressed = FromRgb(p.AccentPressed);
        AccentInk = FromRgb(p.AccentInk);
        AccentBg = FromRgb(p.AccentBg);
        AccentBorder = FromRgb(p.AccentBorder);
        AccentText = FromRgb(p.AccentText);

        DangerFill = FromRgb(p.DangerFill);
        DangerHover = FromRgb(p.DangerHover);
        DangerPressed = FromRgb(p.DangerPressed);
        DangerInk = FromRgb(p.DangerInk);
        DangerBg = FromRgb(p.DangerBg);
        DangerBorder = FromRgb(p.DangerBorder);
        DangerText = FromRgb(p.DangerText);

        SuccessFill = FromRgb(p.SuccessFill);
        SuccessInk = FromRgb(p.SuccessInk);
        SuccessBg = FromRgb(p.SuccessBg);
        SuccessBorder = FromRgb(p.SuccessBorder);
        SuccessText = FromRgb(p.SuccessText);

        InfoFill = FromRgb(p.InfoFill);
        InfoInk = FromRgb(p.InfoInk);
        InfoBg = FromRgb(p.InfoBg);
        InfoBorder = FromRgb(p.InfoBorder);
        InfoText = FromRgb(p.InfoText);

        WarningFill = FromRgb(p.WarningFill);
        WarningInk = FromRgb(p.WarningInk);
        WarningBg = FromRgb(p.WarningBg);
        WarningBorder = FromRgb(p.WarningBorder);
        WarningText = FromRgb(p.WarningText);

        OverlaySelection = FromOverlay(SineTokens.Overlay.Selection, dark);
        OverlayMarquee = FromOverlay(SineTokens.Overlay.Marquee, dark);
        OverlayScrim = FromOverlay(SineTokens.Overlay.Scrim, dark);
    }

    private NativeTheme(Color[] sysColors)
    {
        HighContrast = true;
        var hc = SineTokens.HighContrastPalette;
        Color R(SineSysColorRole role) => sysColors[(int)role];
        Color Ov(SineOverlay ov)
        {
            var c = R(ov.HighContrastRole);
            return Color.FromArgb(Math.Clamp((int)MathF.Round(ov.HighContrastAlpha * 255f), 0, 255), c.R, c.G, c.B);
        }

        var winBg = R(SineSysColorRole.Window);
        Dark = (0.2126f * winBg.R + 0.7152f * winBg.G + 0.0722f * winBg.B) < 128f;

        BgSurface = R(hc.BgSurface);
        BgElevated = R(hc.BgElevated);
        BgCanvas = R(hc.BgCanvas);
        BgRecessed = R(hc.BgRecessed);
        BgSubtle = R(hc.BgSubtle);
        BgMuted = R(hc.BgMuted);

        BorderSubtle = R(hc.BorderSubtle);
        BorderControl = R(hc.BorderControl);
        BorderStrong = R(hc.BorderStrong);
        FocusRing = R(hc.FocusRing);

        InkPrimary = R(hc.InkPrimary);
        InkSecondary = R(hc.InkSecondary);
        InkTertiary = R(hc.InkTertiary);
        InkDisabled = R(hc.InkDisabled);
        InkInverse = R(hc.InkInverse);

        IconSelected = R(hc.IconSelected);
        IconAction = R(hc.IconAction);
        IconSupporting = R(hc.IconSupporting);
        IconDisabled = R(hc.IconDisabled);

        AccentFill = R(hc.AccentFill);
        AccentHover = R(hc.AccentHover);
        AccentPressed = R(hc.AccentPressed);
        AccentInk = R(hc.AccentInk);
        AccentBg = R(hc.AccentBg);
        AccentBorder = R(hc.AccentBorder);
        AccentText = R(hc.AccentText);

        DangerFill = R(hc.DangerFill);
        DangerHover = R(hc.DangerHover);
        DangerPressed = R(hc.DangerPressed);
        DangerInk = R(hc.DangerInk);
        DangerBg = R(hc.DangerBg);
        DangerBorder = R(hc.DangerBorder);
        DangerText = R(hc.DangerText);

        SuccessFill = R(hc.SuccessFill);
        SuccessInk = R(hc.SuccessInk);
        SuccessBg = R(hc.SuccessBg);
        SuccessBorder = R(hc.SuccessBorder);
        SuccessText = R(hc.SuccessText);

        InfoFill = R(hc.InfoFill);
        InfoInk = R(hc.InfoInk);
        InfoBg = R(hc.InfoBg);
        InfoBorder = R(hc.InfoBorder);
        InfoText = R(hc.InfoText);

        WarningFill = R(hc.WarningFill);
        WarningInk = R(hc.WarningInk);
        WarningBg = R(hc.WarningBg);
        WarningBorder = R(hc.WarningBorder);
        WarningText = R(hc.WarningText);

        OverlaySelection = Ov(SineTokens.Overlay.Selection);
        OverlayMarquee = Ov(SineTokens.Overlay.Marquee);
        OverlayScrim = Ov(SineTokens.Overlay.Scrim);
    }

    public (Color Fill, Color Ink, Color Bg, Color Border, Color Text) ToneColors(StatusTone tone) => tone switch
    {
        StatusTone.Info => (InfoFill, InfoInk, InfoBg, InfoBorder, InfoText),
        StatusTone.Success => (SuccessFill, SuccessInk, SuccessBg, SuccessBorder, SuccessText),
        StatusTone.Warning => (WarningFill, WarningInk, WarningBg, WarningBorder, WarningText),
        StatusTone.Danger => (DangerFill, DangerInk, DangerBg, DangerBorder, DangerText),
        _ => (BorderStrong, InkInverse, BgRecessed, BorderControl, InkSecondary),
    };

    public static NativeTheme Light { get; } = new(false);
    public static NativeTheme DarkTheme { get; } = new(true);
    public static NativeTheme Current => _highContrastOverride ? ResolveHighContrast() : (_dark ? DarkTheme : Light);

    private static volatile bool _dark;
    private static volatile bool _highContrastOverride;

    public static bool IsDark
    {
        get => _dark;
        set
        {
            if (_dark == value) return;
            _dark = value;
            ThemeChanged?.Invoke();
        }
    }

    public static void RefreshSystemHighContrast()
    {
        bool hc = SystemIsHighContrast();
        if (_highContrastOverride != hc)
        {
            _highContrastOverride = hc;
            ThemeChanged?.Invoke();
        }
    }

    public static unsafe bool SystemIsHighContrast()
    {
        var hc = new HIGHCONTRASTW { cbSize = (uint)Marshal.SizeOf<HIGHCONTRASTW>() };
        return SystemParametersInfoW(0x0042 /* SPI_GETHIGHCONTRAST */, hc.cbSize, ref hc, 0) && (hc.dwFlags & 1u) != 0;
    }

    private static NativeTheme ResolveHighContrast()
    {
        static Color Sys(int idx)
        {
            uint cr = GetSysColor(idx);
            return Color.FromArgb(255, (int)(cr & 0xFF), (int)((cr >> 8) & 0xFF), (int)((cr >> 16) & 0xFF));
        }
        return new NativeTheme([
            Sys(5),  // COLOR_WINDOW
            Sys(8),  // COLOR_WINDOWTEXT
            Sys(15), // COLOR_BTNFACE
            Sys(18), // COLOR_BTNTEXT
            Sys(17), // COLOR_GRAYTEXT
            Sys(13), // COLOR_HIGHLIGHT
            Sys(14), // COLOR_HIGHLIGHTTEXT
        ]);
    }

    public static event Action? ThemeChanged;

    [StructLayout(LayoutKind.Sequential)]
    private struct HIGHCONTRASTW { public uint cbSize; public uint dwFlags; public nint lpszDefaultScheme; }

    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref HIGHCONTRASTW pvParam, uint fWinIni);
    [DllImport("user32.dll")] private static extern uint GetSysColor(int nIndex);
}

internal static class NativeDraw
{
    public const float BodySizeDip = 14f;

    public static void DisposeCachedFonts() => DirectWriteText.ReleaseTransientSurfaces();
    public static void ConfigureGraphics(Graphics g) => _ = g;

    public static void Clear(Graphics g, Color col)
    {
        if (DirectWriteText.IsFrameActive) { DirectWriteText.FrameClear(col); return; }
        g.Clear(col);
    }

    public static void WithClip(Graphics g, RectangleF rect, Action draw)
    {
        if (DirectWriteText.IsFrameActive)
        {
            DirectWriteText.FramePushClip(rect);
            try { draw(); }
            finally { DirectWriteText.FramePopClip(); }
            return;
        }
        var state = g.Save();
        g.SetClip(rect);
        try { draw(); }
        finally { g.Restore(state); }
    }

    public static void DrawBitmap(Graphics g, Bitmap bmp, RectangleF dst)
    {
        if (bmp == null || bmp.IsDisposed || dst.Width <= 0.5f || dst.Height <= 0.5f) return;
        if (DirectWriteText.IsFrameActive) { DirectWriteText.FrameDrawBitmap(bmp, dst); return; }
        g.DrawImage(bmp, dst);
    }

    // ─── Sharp 0px Architectural Primitives (SinE-Win v2.0.0) ───

    public static void FillRect(Graphics g, RectangleF r, Color col) => FillRoundRect(g, r, 0f, col);

    public static void StrokeInsetBox(Graphics g, RectangleF r, int physicalPx, Color col) =>
        StrokeRoundRect(g, r, 0f, col, Math.Max(1, physicalPx));

    public static void DrawHairlineH(Graphics g, float x, float y, float width, Color col)
    {
        if (width <= 0.5f || col.A == 0) return;
        float sy = MathF.Round(y);
        FillRect(g, new RectangleF(MathF.Round(x), sy, MathF.Max(1f, MathF.Round(width)), 1f), col);
    }

    public static void DrawHairlineV(Graphics g, float x, float y, float height, Color col)
    {
        if (height <= 0.5f || col.A == 0) return;
        float sx = MathF.Round(x);
        FillRect(g, new RectangleF(sx, MathF.Round(y), 1f, MathF.Max(1f, MathF.Round(height))), col);
    }

    /// <summary>SinE-Win hard-edge contact shadow (1.5–3.0 DIP right-bottom offset; suppressed in High Contrast).</summary>
    public static void DrawContactShadow(Graphics g, NativeTheme t, RectangleF rPx, float dpiScale, float offsetDip = 2f, bool hovered = false)
    {
        if (t.HighContrast) return;
        float alpha = hovered
            ? (t.Dark ? SineMetrics.ShadowAlphaHoverDark : SineMetrics.ShadowAlphaHoverLight)
            : (t.Dark ? SineMetrics.ShadowAlphaDark : SineMetrics.ShadowAlphaLight);
        var baseCol = t.Dark ? t.BgRecessed : t.InkPrimary;
        var shadow = Color.FromArgb(Math.Clamp((int)MathF.Round(alpha * 255f), 1, 255), baseCol.R, baseCol.G, baseCol.B);
        float offPx = MathF.Max(1f, MathF.Round(offsetDip * dpiScale));
        FillRect(g, new RectangleF(rPx.X + offPx, rPx.Y + offPx, rPx.Width, rPx.Height), shadow);
    }

    /// <summary>
    /// SinE-Win 2px keyboard focus ring: flush on neutral surfaces using FocusRing;
    /// inset by 2px gap on solid fills (Primary/Danger) using the fill's foreground ink.
    /// </summary>
    public static void DrawFocusRing(Graphics g, NativeTheme t, RectangleF rPx, Color? solidFillInk = null)
    {
        if (solidFillInk is { } ink)
        {
            var inner = RectangleF.Inflate(rPx, -2f, -2f);
            if (inner.Width > 4f && inner.Height > 4f)
                StrokeInsetBox(g, inner, 2, ink);
            return;
        }
        StrokeInsetBox(g, rPx, 2, t.FocusRing);
    }

    public static void FillRoundRect(Graphics g, RectangleF r, float radius, Color col)
    {
        if (r.Width <= 0.5f || r.Height <= 0.5f || col.A == 0) return;
        if (DirectWriteText.IsFrameActive) { DirectWriteText.FrameFillRoundRect(r, radius, col); return; }
        g.FillRoundRect(r, radius, col);
    }

    public static void StrokeRoundRect(Graphics g, RectangleF r, float radius, Color col, float width = 1f)
    {
        if (r.Width <= 0.5f || r.Height <= 0.5f || col.A == 0) return;
        if (DirectWriteText.IsFrameActive) { DirectWriteText.FrameStrokeRoundRect(r, radius, col, width); return; }
        float w = Math.Max(1f, width);
        var inset = new RectangleF(r.X + w * 0.5f, r.Y + w * 0.5f, Math.Max(0.5f, r.Width - w), Math.Max(0.5f, r.Height - w));
        g.StrokeRoundRect(inset, Math.Max(0f, radius - w * 0.5f), col, w);
    }

    public static void DrawSoftShadow(Graphics g, RectangleF r, float radius, float spread, float dy, int peakAlpha)
    {
        const int steps = 14;
        for (int i = steps; i >= 1; i--)
        {
            float frac = i / (float)steps;
            float ex = spread * frac;
            float ey = spread * frac;
            float yOff = dy * (0.22f + 0.78f * frac);
            float weight = MathF.Pow(1f - frac, 2.2f);
            int a = Math.Clamp((int)MathF.Round(peakAlpha * (0.06f + 0.94f * weight) / 3.8f), 1, 255);
            var sr = new RectangleF(r.X - ex, r.Y - ey + yOff, r.Width + ex * 2f, r.Height + ey * 2f);
            FillRoundRect(g, sr, radius + ex * 0.50f, Color.FromArgb(a, 0, 0, 0));
        }
        int contactA = Math.Clamp(peakAlpha / 2, 10, 44);
        FillRoundRect(g, new RectangleF(r.X - 0.5f, r.Y + 1f, r.Width + 1f, r.Height + 1.5f), radius + 0.5f, Color.FromArgb(contactA, 0, 0, 0));
    }

    public static void DrawLine(Graphics g, float x1, float y1, float x2, float y2, Color col, float width = 1f, bool roundCaps = false)
    {
        if (col.A == 0) return;
        if (DirectWriteText.IsFrameActive) { DirectWriteText.FrameDrawLine(x1, y1, x2, y2, col, width, roundCaps); return; }
        g.DrawLine(x1, y1, x2, y2, col, Math.Max(1f, width), roundCaps);
    }

    public static void FillCircle(Graphics g, float cx, float cy, float r, Color col)
    {
        if (col.A == 0 || r <= 0.2f) return;
        if (DirectWriteText.IsFrameActive) { DirectWriteText.FrameFillCircle(cx, cy, r, col); return; }
        g.FillCircle(cx, cy, r, col);
    }

    public static void StrokeCircle(Graphics g, float cx, float cy, float r, Color col, float width = 1f)
    {
        if (col.A == 0 || r <= 0.2f) return;
        if (DirectWriteText.IsFrameActive) { DirectWriteText.FrameStrokeCircle(cx, cy, r, col, width); return; }
        g.StrokeCircle(cx, cy, r, col, Math.Max(1f, width));
    }

    // ─── SinE-Icons v2.0.0 Vector Drawing ───

    public static void DrawSineIcon(Graphics g, SineIconId id, RectangleF boxPx, float logicalSizeDip, float dpiScale, Color color) =>
        SineIconRenderer.DrawIcon(g, id, boxPx, logicalSizeDip, dpiScale, color);

    public static bool DrawAppIcon(Graphics g, string? glyph, float cx, float cy, float sizePx, Color color, float strokeWidth = 1.4f, float dpiScale = 1f)
    {
        _ = strokeWidth;
        if (SineIconRenderer.MapLegacyGlyph(glyph) is not { } id) return false;
        float sc = dpiScale > 0.25f ? dpiScale : 1f;
        float logicalDip = MathF.Max(12f, sizePx / sc);
        var box = new RectangleF(cx - sizePx * 0.5f, cy - sizePx * 0.5f, sizePx, sizePx);
        SineIconRenderer.DrawIcon(g, id, box, logicalDip, sc, color);
        return true;
    }

    // ─── Window Chrome 1 Physical px Geometric Control Primitives (SinE-Win SPEC §4.1.2) ───

    public static void DrawCaptionMinimize1Px(Graphics g, RectangleF btnPx, float dpiScale, Color color)
    {
        float len = MathF.Round(10f * dpiScale);
        float x = MathF.Round(btnPx.X + (btnPx.Width - len) * 0.5f);
        float y = MathF.Round(btnPx.Y + btnPx.Height * 0.5f);
        FillRect(g, new RectangleF(x, y, len, 1f), color);
    }

    public static void DrawCaptionMaximize1Px(Graphics g, RectangleF btnPx, float dpiScale, bool maximized, Color color)
    {
        if (!maximized)
        {
            float sz = MathF.Round(10f * dpiScale);
            float x = MathF.Round(btnPx.X + (btnPx.Width - sz) * 0.5f);
            float y = MathF.Round(btnPx.Y + (btnPx.Height - sz) * 0.5f);
            StrokeInsetBox(g, new RectangleF(x, y, sz, sz), 1, color);
            return;
        }
        float off = MathF.Max(2f, MathF.Round(2f * dpiScale));
        float front = MathF.Round(8f * dpiScale);
        float total = front + off;
        float ox = MathF.Round(btnPx.X + (btnPx.Width - total) * 0.5f);
        float oy = MathF.Round(btnPx.Y + (btnPx.Height - total) * 0.5f);
        // Back box (top + right exposed segments only)
        FillRect(g, new RectangleF(ox + off, oy, front, 1f), color);
        FillRect(g, new RectangleF(ox + off + front - 1f, oy, 1f, front), color);
        FillRect(g, new RectangleF(ox + off, oy, 1f, off), color);
        FillRect(g, new RectangleF(ox + front, oy + front - 1f, off, 1f), color);
        // Front box
        StrokeInsetBox(g, new RectangleF(ox, oy + off, front, front), 1, color);
    }

    public static void DrawCaptionClose1Px(Graphics g, RectangleF btnPx, float dpiScale, Color color)
    {
        float sz = MathF.Round(10f * dpiScale);
        float x0 = MathF.Round(btnPx.X + (btnPx.Width - sz) * 0.5f) + 0.5f;
        float y0 = MathF.Round(btnPx.Y + (btnPx.Height - sz) * 0.5f) + 0.5f;
        float x1 = x0 + sz - 1f;
        float y1 = y0 + sz - 1f;
        // Optical coverage compensation for 45-degree 1px diagonals (SinE-Win SPEC §4.1.2)
        float diagWidth = 1.15f;
        DrawLine(g, x0, y0, x1, y1, color, diagWidth, false);
        DrawLine(g, x1, y0, x0, y1, color, diagWidth, false);
    }

    // Legacy wrappers kept for standalone popups (SearchWindow / ClipboardWindow / BrightnessOsd)
    public static void DrawCloseIcon(Graphics g, float cx, float cy, float size, Color color, float strokeWidth = 1.25f)
    {
        float h = size * 0.42f;
        DrawLine(g, cx - h, cy - h, cx + h, cy + h, color, Math.Max(1.1f, strokeWidth), false);
        DrawLine(g, cx + h, cy - h, cx - h, cy + h, color, Math.Max(1.1f, strokeWidth), false);
    }

    public static void DrawChevronDown(Graphics g, float cx, float cy, float size, Color color, float strokeWidth = 1.35f)
    {
        float s = MathF.Max(1f, size / 12f);
        SineIconRenderer.DrawIcon(g, SineIconId.ChevronDown, new RectangleF(cx - size * 0.5f, cy - size * 0.5f, size, size), 12f, s, color);
    }

    public static void DrawChevronRight(Graphics g, float cx, float cy, float size, Color color, float strokeWidth = 1.35f)
    {
        float s = MathF.Max(1f, size / 12f);
        SineIconRenderer.DrawIcon(g, SineIconId.ChevronRight, new RectangleF(cx - size * 0.5f, cy - size * 0.5f, size, size), 12f, s, color);
    }

    public static void DrawCheckIcon(Graphics g, float cx, float cy, float size, Color color, float strokeWidth = 1.4f)
    {
        _ = strokeWidth;
        float s = MathF.Max(1f, size / 12f);
        SineIconRenderer.DrawIcon(g, SineIconId.Check, new RectangleF(cx - size * 0.5f, cy - size * 0.5f, size, size), 12f, s, color);
    }

    public static void DrawBackArrow(Graphics g, float cx, float cy, float size, Color color, float strokeWidth = 1.4f)
    {
        _ = strokeWidth;
        float s = MathF.Max(1f, size / 16f);
        SineIconRenderer.DrawIcon(g, SineIconId.ChevronLeft, new RectangleF(cx - size * 0.5f, cy - size * 0.5f, size, size), 16f, s, color);
    }

    public static void DrawSearchIcon(Graphics g, float cx, float cy, float size, Color color, float strokeWidth = 1.45f)
    {
        float s = MathF.Max(1f, size / 16f);
        SineIconRenderer.DrawIcon(g, SineIconId.Search, new RectangleF(cx - size * 0.5f, cy - size * 0.5f, size, size), 16f, s, color);
    }

    public static void DrawSunIcon(Graphics g, float cx, float cy, float size, Color color, float strokeWidth = 1.45f)
    {
        float s = MathF.Max(1f, size / 16f);
        SineIconRenderer.DrawIcon(g, SineIconId.Sun, new RectangleF(cx - size * 0.5f, cy - size * 0.5f, size, size), 16f, s, color);
    }

    public static void DrawInfoIcon(Graphics g, float cx, float cy, float size, Color ringColor, Color glyphColor, Color? fillColor = null, float strokeWidth = 1.15f)
    {
        _ = fillColor; _ = glyphColor; _ = strokeWidth;
        float s = MathF.Max(1f, size / 16f);
        SineIconRenderer.DrawIcon(g, SineIconId.Info, new RectangleF(cx - size * 0.5f, cy - size * 0.5f, size, size), 16f, s, ringColor);
    }

    public static void DrawElevatedCard(Graphics g, RectangleF sr, float rad, float scale, NativeTheme t, bool hovered = false, bool pressed = false, bool dimmed = false)
    {
        _ = rad; _ = scale;
        if (sr.Width <= 1f || sr.Height <= 1f) return;
        Color fill = pressed ? t.BgMuted : hovered ? t.BgSubtle : dimmed ? t.BgRecessed : t.BgElevated;
        FillRect(g, sr, fill);
        StrokeInsetBox(g, sr, 1, hovered || pressed ? t.BorderStrong : t.BorderControl);
    }

    public static void DrawTactileControl(Graphics g, RectangleF sr, float rad, float scale, NativeTheme t, Color fill, Color border, bool pressed = false)
    {
        _ = rad; _ = scale; _ = t; _ = pressed;
        if (sr.Width <= 1f || sr.Height <= 1f) return;
        if (fill.A > 0) FillRect(g, sr, fill);
        if (border.A > 0) StrokeInsetBox(g, sr, 1, border);
    }

    // ─── Status Indicator & Sharp Badge (SinE-Win v2.0.0) ───

    public static void DrawStatusIndicator(Graphics g, NativeTheme t, RectangleF rectPx, string label, StatusTone tone, float dpiScale, bool alignRight = false)
    {
        var (fill, _, _, _, text) = t.ToneColors(tone);
        Color dotCol = tone == StatusTone.Neutral ? t.InkTertiary : fill;
        Color textCol = tone == StatusTone.Neutral ? t.InkSecondary : text;
        float dot = MathF.Max(5f, MathF.Round(6f * dpiScale));
        float gap = MathF.Round(6f * dpiScale);
        float textW = MeasureRoleText(label, SineTextRole.Caption, dpiScale, dark: t.Dark).Width * dpiScale;
        float totalW = dot + gap + textW;
        float sx = alignRight ? MathF.Max(rectPx.X, rectPx.Right - totalW) : rectPx.X;
        float dy = MathF.Round(rectPx.Y + (rectPx.Height - dot) * 0.5f);
        FillRect(g, new RectangleF(MathF.Round(sx), dy, dot, dot), dotCol);
        DrawRoleText(g, label, new RectangleF(sx + dot + gap, rectPx.Y, MathF.Max(1f, rectPx.Right - (sx + dot + gap)), rectPx.Height),
            SineTextRole.Caption, dpiScale, textCol, dark: t.Dark);
    }

    public static void DrawBadge(Graphics g, NativeTheme t, RectangleF rectPx, string label, StatusTone tone, float dpiScale)
    {
        var (_, _, bg, border, text) = t.ToneColors(tone);
        FillRect(g, rectPx, bg);
        StrokeInsetBox(g, rectPx, 1, border);
        DrawRoleText(g, label, rectPx, SineTextRole.Micro, dpiScale, text, strong: false, dark: t.Dark, hAlign: StringAlignment.Center);
    }

    // ─── SinE-Sans Role Typography Wrappers ───

    public static SizeF MeasureRoleText(string text, SineTextRole role, float dpiScale, bool strong = false, bool dark = false, float maxWidthDip = 4000f, bool multiline = false, float textScale = 1f) =>
        DirectWriteText.MeasureRole(text, role, dpiScale, strong, dark, maxWidthDip, multiline, textScale);

    public static void DrawRoleText(
        Graphics g,
        string text,
        RectangleF rectPx,
        SineTextRole role,
        float dpiScale,
        Color color,
        bool strong = false,
        bool dark = false,
        StringAlignment hAlign = StringAlignment.Near,
        StringAlignment vAlign = StringAlignment.Center,
        bool multiline = false,
        bool ellipsis = true,
        float textScale = 1f)
    {
        if (string.IsNullOrEmpty(text) || rectPx.Width <= 1f || rectPx.Height <= 1f || color.A == 0) return;
        _ = DirectWriteText.DrawRole(g, text, rectPx, role, dpiScale, color, strong, dark, hAlign, vAlign, multiline, ellipsis, textScale);
    }

    // ─── Legacy Typography Wrappers (DirectWrite) ───

    public static void DrawText(
        Graphics g, string text, RectangleF rect, float px, Color color,
        bool bold = false, StringAlignment hAlign = StringAlignment.Near, StringAlignment vAlign = StringAlignment.Center,
        bool mono = false, bool icon = false, bool singleLine = true, bool ellipsis = true) =>
        DrawText(g, text, rect, px, color, bold ? UiFontWeight.SemiBold : UiFontWeight.Regular, hAlign, vAlign, mono, icon, singleLine, ellipsis);

    public static void DrawText(
        Graphics g, string text, RectangleF rect, float px, Color color,
        UiFontWeight weight, StringAlignment hAlign = StringAlignment.Near, StringAlignment vAlign = StringAlignment.Center,
        bool mono = false, bool icon = false, bool singleLine = true, bool ellipsis = true, float lineHeightFactor = 0f)
    {
        if (string.IsNullOrEmpty(text) || rect.Width <= 1f || rect.Height <= 1f || color.A == 0) return;
        _ = DirectWriteText.DrawText(g, text, rect, px, color, weight, hAlign, vAlign, mono, icon, singleLine, ellipsis, lineHeightFactor);
    }

    public static SizeF MeasureText(Graphics? g, string text, float px, bool bold = false, bool mono = false, float maxWidth = 4000f, bool singleLine = true) =>
        MeasureText(g, text, px, bold ? UiFontWeight.SemiBold : UiFontWeight.Regular, mono, maxWidth, singleLine);

    public static SizeF MeasureText(
        Graphics? g, string text, float px, UiFontWeight weight, bool mono = false, float maxWidth = 4000f, bool singleLine = true, float lineHeightFactor = 0f)
    {
        _ = g;
        if (string.IsNullOrEmpty(text)) return SizeF.Empty;
        return DirectWriteText.MeasureText(text, px, weight, mono, maxWidth, singleLine, lineHeightFactor);
    }

    public static void DrawHighlightedText(
        Graphics g, string text, IReadOnlyList<int> matchIndices, RectangleF rect, float px, Color normalColor, Color highlightColor)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (matchIndices.Count == 0) { DrawText(g, text, rect, px, normalColor, UiFontWeight.Regular); return; }
        _ = DirectWriteText.DrawHighlightedText(g, text, matchIndices, rect, px, normalColor, highlightColor, UiFontWeight.Regular, UiFontWeight.SemiBold);
    }

    public static List<int> FindMatchIndices(string title, string query)
    {
        var result = new List<int>();
        if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(query)) return result;
        string q = query.Trim();
        int exact = title.IndexOf(q, StringComparison.OrdinalIgnoreCase);
        if (exact >= 0) { for (int i = exact; i < exact + q.Length; i++) result.Add(i); return result; }
        var terms = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var set = new HashSet<int>();
        foreach (var term in terms)
        {
            int pos = title.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (pos >= 0) { for (int i = pos; i < pos + term.Length; i++) set.Add(i); continue; }
            int qi = 0;
            var sub = new List<int>();
            for (int ti = 0; ti < title.Length && qi < term.Length; ti++)
            {
                if (char.ToLowerInvariant(title[ti]) == char.ToLowerInvariant(term[qi])) { sub.Add(ti); qi++; }
            }
            if (qi == term.Length) foreach (int idx in sub) set.Add(idx);
        }
        result.AddRange(set.OrderBy(x => x));
        return result;
    }

    public static void TrimWorkingSet()
    {
        try
        {
            DirectWriteText.ReleaseTransientSurfaces();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            SetProcessWorkingSetSizeEx(GetCurrentProcess(), -1, -1, 0);
        }
        catch { }
    }

    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSizeEx(nint hProcess, nint min, nint max, uint flags);
}
