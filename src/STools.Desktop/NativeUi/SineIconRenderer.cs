using System.Drawing;
using SinE.Icons;

namespace STools.Desktop.NativeUi;

/// <summary>
/// Renders SinE-Icons v2.0.0 (upstream + STools local spec-compliant icons) directly through Direct2D
/// with optical size selection (12/16/20/24), flat/butt caps, miter joins (limit 2.5), and pixel-snapped stems.
/// </summary>
internal static class SineIconRenderer
{
    public static SineIconId? MapLegacyGlyph(string? glyph) => glyph switch
    {
        "\uE80F" => SineIconId.Home,
        "\uE721" => SineIconId.Search,
        "\uE8BD" => SineIconId.Translate,
        "\uE77F" => SineIconId.Paste,
        "\uE706" => SineIconId.Sun,
        "\uE815" => SineIconId.Touchpad,
        "\uE703" => SineIconId.Monitor,
        "\uE898" => SineIconId.Upload,
        "\uE8C8" => SineIconId.Copy,
        "\uE7F4" => SineIconId.Keymouse,
        "\uE8FD" => SineIconId.List,
        "\uE7E8" => SineIconId.Power,
        "\uE90F" or "\uE81D" => SineIconId.Shield,
        "\uE99A" => SineIconId.AiSpark,
        "\uE765" => SineIconId.Keyboard,
        "\uE713" => SineIconId.Settings,
        "\uE710" => SineIconId.Plus,
        "\uE738" => SineIconId.Minus,
        "\uE711" => SineIconId.Close,
        "\uE73E" => SineIconId.Check,
        "\uE70E" => SineIconId.ChevronUp,
        "\uE70D" => SineIconId.ChevronDown,
        "\uE76B" => SineIconId.ChevronLeft,
        "\uE76C" => SineIconId.ChevronRight,
        "\uE72C" => SineIconId.Refresh,
        "\uE946" => SineIconId.Info,
        "\uE74D" => SineIconId.Trash,
        "\uE70F" => SineIconId.Edit,
        "\uE8B7" => SineIconId.Folder,
        "\uE700" => SineIconId.Menu,
        _ => null,
    };

    /// <summary>
    /// Draws a SinE icon centered inside <paramref name="boxPx"/> (physical pixel coordinates)
    /// at the specified logical DIP size and DPI scale.
    /// </summary>
    public static void DrawIcon(Graphics g, SineIconId id, RectangleF boxPx, float logicalSizeDip, float dpiScale, Color color)
    {
        if (color.A == 0 || logicalSizeDip <= 0.5f) return;
        int optSize = SineIconData.SelectOpticalSize(logicalSizeDip);
        int sizeIdx = SineIconData.OpticalSizeIndex(optSize);
        int masterIdx = (int)id * 4 + sizeIdx;
        if ((uint)masterIdx >= (uint)SineIconData.Masters.Length) return;

        float targetPx = MathF.Max(1f, MathF.Round(logicalSizeDip * dpiScale));
        float ox = MathF.Round(boxPx.X + (boxPx.Width - targetPx) * 0.5f);
        float oy = MathF.Round(boxPx.Y + (boxPx.Height - targetPx) * 0.5f);
        float scale = targetPx / optSize;

        var (primStart, primCount) = SineIconData.Masters[masterIdx];
        if (primCount <= 0) return;

        if (DirectWriteText.IsFrameActive)
        {
            DirectWriteText.FrameDrawSineIcon(primStart, primCount, optSize, ox, oy, scale, color);
            return;
        }

        // Software fallback path (rare — only outside BeginFrame)
        DrawSoftwareFallback(g, primStart, primCount, ox, oy, scale, color);
    }

    private static void DrawSoftwareFallback(Graphics g, int primStart, int primCount, float ox, float oy, float scale, Color color)
    {
        for (int p = 0; p < primCount; p++)
        {
            var prim = SineIconData.Prims[primStart + p];
            if (prim.IsCircle)
            {
                float cx = ox + prim.A * scale;
                float cy = oy + prim.B * scale;
                float r = prim.C * scale;
                if (prim.IsFill) g.FillCircle(cx, cy, r, color);
                if (prim.IsStroke) g.StrokeCircle(cx, cy, r, color, Math.Max(1f, prim.StrokeWidth * scale));
                continue;
            }
            if (!prim.IsStroke) continue;
            float sw = Math.Max(1f, prim.StrokeWidth * scale);
            int argIdx = prim.ArgStart;
            float cx0 = 0f, cy0 = 0f, sx0 = 0f, sy0 = 0f;
            for (int c = 0; c < prim.CmdCount; c++)
            {
                byte op = SineIconData.CmdOps[prim.CmdStart + c];
                switch (op)
                {
                    case 1: // M
                        cx0 = sx0 = SineIconData.CmdArgs[argIdx++];
                        cy0 = sy0 = SineIconData.CmdArgs[argIdx++];
                        break;
                    case 2: // L
                    {
                        float x = SineIconData.CmdArgs[argIdx++], y = SineIconData.CmdArgs[argIdx++];
                        g.DrawLine(ox + cx0 * scale, oy + cy0 * scale, ox + x * scale, oy + y * scale, color, sw, false);
                        cx0 = x; cy0 = y;
                        break;
                    }
                    case 3: // H
                    {
                        float x = SineIconData.CmdArgs[argIdx++];
                        g.DrawLine(ox + cx0 * scale, oy + cy0 * scale, ox + x * scale, oy + cy0 * scale, color, sw, false);
                        cx0 = x;
                        break;
                    }
                    case 4: // V
                    {
                        float y = SineIconData.CmdArgs[argIdx++];
                        g.DrawLine(ox + cx0 * scale, oy + cy0 * scale, ox + cx0 * scale, oy + y * scale, color, sw, false);
                        cy0 = y;
                        break;
                    }
                    case 5: // C
                    {
                        argIdx += 4;
                        float x = SineIconData.CmdArgs[argIdx++], y = SineIconData.CmdArgs[argIdx++];
                        g.DrawLine(ox + cx0 * scale, oy + cy0 * scale, ox + x * scale, oy + y * scale, color, sw, false);
                        cx0 = x; cy0 = y;
                        break;
                    }
                    case 6: // Q
                    {
                        argIdx += 2;
                        float x = SineIconData.CmdArgs[argIdx++], y = SineIconData.CmdArgs[argIdx++];
                        g.DrawLine(ox + cx0 * scale, oy + cy0 * scale, ox + x * scale, oy + y * scale, color, sw, false);
                        cx0 = x; cy0 = y;
                        break;
                    }
                    case 7: // A
                    {
                        argIdx += 5;
                        float x = SineIconData.CmdArgs[argIdx++], y = SineIconData.CmdArgs[argIdx++];
                        g.DrawLine(ox + cx0 * scale, oy + cy0 * scale, ox + x * scale, oy + y * scale, color, sw, false);
                        cx0 = x; cy0 = y;
                        break;
                    }
                    case 8: // Z
                        g.DrawLine(ox + cx0 * scale, oy + cy0 * scale, ox + sx0 * scale, oy + sy0 * scale, color, sw, false);
                        cx0 = sx0; cy0 = sy0;
                        break;
                }
            }
        }
    }
}
