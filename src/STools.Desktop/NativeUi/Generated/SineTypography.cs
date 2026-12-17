// Auto-generated from spec/typography.json (SinE Sans v2.0.0) — DO NOT EDIT BY HAND.
#nullable enable
using System;

namespace SinE.Typography;

public enum SineTextRole : byte
{
    Micro = 0,
    Caption = 1,
    Control = 2,
    Body = 3,
    Section = 4,
    Title = 5,
    Display = 6,
}

public readonly record struct SineRoleSpec(
    float SizeDip,
    ushort Weight,
    ushort StrongWeight,
    float LineHeightSingle,
    float LineHeightMulti,
    float TrackingDip,
    uint LightInkRgb,
    uint DarkInkRgb)
{
    public ushort ResolveWeight(bool strong = false, bool dark = false)
    {
        int baseW = strong ? StrongWeight : Weight;
        if (!dark)
            return (ushort)baseW;
        return (ushort)Math.Max((int)SineTypography.DarkSurfaceMinWeight, baseW + SineTypography.DarkSurfaceWeightDelta);
    }

    public uint ResolveInkRgb(bool strong = false, bool dark = false)
    {
        if (strong)
            return dark ? SineTypography.DarkInkPrimaryRgb : SineTypography.LightInkPrimaryRgb;
        return dark ? DarkInkRgb : LightInkRgb;
    }

    public float ResolveLineHeightDip(float dpiScale, bool multiline = false, float textScale = 1.0f)
    {
        float sc = dpiScale > 0.0f ? dpiScale : 1.0f;
        float raw = SizeDip * textScale * (multiline ? LineHeightMulti : LineHeightSingle);
        return MathF.Max(1.0f, MathF.Round(raw * sc)) / sc;
    }
}

public static class SineTypography
{
    public const string Version = "2.0.0";
    public const string FamilyUi = "SinE Sans";
    public const string FamilyCommon = "SinE Sans Common";
    public const int DarkSurfaceWeightDelta = -20;
    public const ushort DarkSurfaceMinWeight = 300;

    public const ushort WeightLight = 300;
    public const ushort WeightNormal = 350;
    public const ushort WeightRegular = 400;
    public const ushort WeightMedium = 500;
    public const ushort WeightSemiBold = 600;
    public const ushort WeightBold = 700;
    public const ushort WeightSectionHeading = 575;
    public const ushort WeightPageTitle = 580;

    public static bool IsCjkMiddleDot(char ch) => ch is '\u00B7' or '\u2022' or '\u2027' or '\u30FB';

    public const uint LightInkPrimaryRgb = 0x191919u; // #191919
    public const uint LightInkSecondaryRgb = 0x434343u; // #434343
    public const uint LightInkTertiaryRgb = 0x676767u; // #676767
    public const uint LightInkDisabledRgb = 0x9E9E9Eu; // #9E9E9E
    public const uint LightInkInverseRgb = 0xFFFFFFu; // #FFFFFF

    public const uint DarkInkPrimaryRgb = 0xECECECu; // #ECECEC
    public const uint DarkInkSecondaryRgb = 0xC2C2C2u; // #C2C2C2
    public const uint DarkInkTertiaryRgb = 0x9E9E9Eu; // #9E9E9E
    public const uint DarkInkDisabledRgb = 0x696969u; // #696969
    public const uint DarkInkInverseRgb = 0x191919u; // #191919

    public static readonly SineRoleSpec Micro = new(12.0f, 400, 500, 1.20f, 1.35f, 0.00f, 0x434343u, 0xC2C2C2u);
    public static readonly SineRoleSpec Caption = new(13.0f, 400, 500, 1.20f, 1.45f, 0.00f, 0x434343u, 0xC2C2C2u);
    public static readonly SineRoleSpec Control = new(14.0f, 400, 500, 1.20f, 1.40f, 0.00f, 0x191919u, 0xECECECu);
    public static readonly SineRoleSpec Body = new(15.0f, 400, 500, 1.20f, 1.55f, 0.00f, 0x191919u, 0xECECECu);
    public static readonly SineRoleSpec Section = new(17.0f, 575, 600, 1.20f, 1.40f, 0.00f, 0x191919u, 0xECECECu);
    public static readonly SineRoleSpec Title = new(22.0f, 580, 600, 1.20f, 1.30f, 0.00f, 0x191919u, 0xECECECu);
    public static readonly SineRoleSpec Display = new(28.0f, 600, 700, 1.20f, 1.25f, 0.00f, 0x191919u, 0xECECECu);

    public static SineRoleSpec SpecFor(SineTextRole role) => role switch
    {
        SineTextRole.Micro => Micro,
        SineTextRole.Caption => Caption,
        SineTextRole.Control => Control,
        SineTextRole.Body => Body,
        SineTextRole.Section => Section,
        SineTextRole.Title => Title,
        _ => Display,
    };
}
