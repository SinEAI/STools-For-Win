using System.Drawing;
using SinE.Tokens;

namespace STools.Desktop.NativeUi;

internal sealed class UiStack : UiElement
{
    public List<UiElement> Children { get; } = [];
    public float Spacing { get; set; }
    public float PadH { get; set; }
    public float PadV { get; set; }
    public float EdgeInsetH { get; set; }
    public bool ChromeBox { get; set; }
    public bool AutoCardGroups { get; set; }
    public bool DisableAutoCardGroups { get; set; }
    public bool HighlightDrop { get; set; }
    public Action<string[]>? OnFilesDropped { get; set; }

    public UiStack Add(UiElement child) { Children.Add(child); return this; }
    public void Clear() => Children.Clear();

    private static bool IsCardRow(UiElement e) => e is UiRow or UiSubRow or UiEmptyRow or UiNavLinkRow;
    private static bool IsFullBleed(UiElement e) => e is UiHeader or UiSection or UiRow or UiSubRow or UiEmptyRow or UiNavLinkRow or UiTabs;

    private static void SetFullBleedInset(UiElement e, float inset)
    {
        switch (e)
        {
            case UiHeader h: h.InsetH = inset; break;
            case UiSection s: s.InsetH = inset; break;
            case UiRow r: r.InsetH = inset; break;
            case UiSubRow sr: sr.InsetH = inset; break;
            case UiEmptyRow er: er.InsetH = inset; break;
            case UiNavLinkRow nr: nr.InsetH = inset; break;
            case UiTabs tb: tb.InsetH = inset; break;
        }
    }

    private static void SetRowSuppressDivider(UiElement e, bool suppress)
    {
        switch (e)
        {
            case UiRow r: r.SuppressDivider = suppress; break;
            case UiSubRow sr: sr.SuppressDivider = suppress; break;
            case UiEmptyRow er: er.SuppressDivider = suppress; break;
            case UiNavLinkRow nr: nr.SuppressDivider = suppress; break;
        }
    }

    private void PropagateInsets()
    {
        foreach (var ch in Children)
        {
            if (EdgeInsetH > 0f && !ChromeBox)
            {
                if (ch is UiStack nested && !nested.ChromeBox && nested.PadH == 0f)
                    nested.EdgeInsetH = EdgeInsetH;
                else if (IsFullBleed(ch))
                    SetFullBleedInset(ch, EdgeInsetH);
            }
        }
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        if (!Visible) return SizeF.Empty;
        PropagateInsets();
        float w = FixedWidth ?? availWidth;
        if (MaxWidth.HasValue) w = Math.Min(w, MaxWidth.Value);
        float innerW = Math.Max(1f, w - PadH * 2f);
        float y = PadV;
        bool any = false;
        UiElement? prevVisible = null;
        foreach (var ch in Children)
        {
            if (!ch.Visible) continue;
            if (ch is UiSection secCh)
                secCh.IsFirst = prevVisible is null or UiHeader or UiTabs;
            bool insetChild = EdgeInsetH > 0f && !ChromeBox && !IsFullBleed(ch) && !(ch is UiStack ns && !ns.ChromeBox && ns.PadH == 0f);
            float effW = insetChild ? Math.Max(1f, innerW - EdgeInsetH * 2f) : innerW;
            var sz = ch.Measure(g, effW, scale);
            if (sz.Height <= 0.01f && ch is UiStack) continue;
            if (any) y += Spacing;
            y += ch.MarginTop;
            y += sz.Height + ch.MarginBottom;
            any = true;
            prevVisible = ch;
        }
        y += PadV;
        return new SizeF(w, Math.Max(MinHeight ?? 0f, y));
    }

    public override void Arrange(RectangleF rect) => ArrangeWithGraphics(NativeGraphics.MeasureOnly, rect, 1f);

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        if (!Visible) return;
        PropagateInsets();
        float innerW = Math.Max(1f, rect.Width - PadH * 2f);
        float y = rect.Y + PadV;
        bool any = false;
        UiElement? prevVisible = null;

        foreach (var ch in Children)
        {
            if (!ch.Visible) continue;
            if (ch is UiSection secChPre)
                secChPre.IsFirst = prevVisible is null or UiHeader or UiTabs;
            bool insetChild = EdgeInsetH > 0f && !ChromeBox && !IsFullBleed(ch) && !(ch is UiStack ns && !ns.ChromeBox && ns.PadH == 0f);
            float effW = insetChild ? Math.Max(1f, innerW - EdgeInsetH * 2f) : innerW;
            var sz = ch.Measure(g, effW, scale);
            if (sz.Height <= 0.01f && ch is UiStack)
            {
                ch.Arrange(RectangleF.Empty);
                continue;
            }

            if (ch is UiSection secCh)
            {
                secCh.SuppressTopBorder = true;
                if (prevVisible != null && IsCardRow(prevVisible))
                    SetRowSuppressDivider(prevVisible, true);
            }
            else if (IsCardRow(ch))
            {
                SetRowSuppressDivider(ch, false);
            }

            if (any) y += Spacing;
            y += ch.MarginTop;

            float cw = (ch is UiStack or UiCardGrid or UiInline or UiRow or UiSubRow or UiEmptyRow or UiHeader or UiSection or UiTabs or UiBanner or UiTopology or UiNavLinkRow or UiInfoCard)
                || (ch.FixedWidth == null && ch is UiTextBox or UiText)
                ? effW
                : Math.Min(effW, sz.Width);
            float cx = rect.X + PadH + (insetChild ? EdgeInsetH : 0f);
            var childRect = new RectangleF(cx, y, cw, sz.Height);

            if (ch is UiStack st) st.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiCardGrid grid) grid.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiRow rw) rw.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiSubRow srw) srw.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiInline inl) inl.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiHeader hd) hd.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiSection sec) sec.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiEmptyRow er) er.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiBanner bn) bn.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiNavLinkRow nr) nr.ArrangeWithGraphics(g, childRect, scale);
            else if (ch is UiTabs tb) tb.ArrangeWithGraphics(g, childRect, scale);
            else ch.Arrange(childRect);

            y += sz.Height + ch.MarginBottom;
            any = true;
            prevVisible = ch;
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        foreach (var ch in Children)
            if (ch.Visible) ch.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        var vp = ctx.ViewportClip;
        bool cull = !vp.IsEmpty;
        if (cull && !Bounds.IsEmpty && (Bounds.Bottom < vp.Top - 6f || Bounds.Top > vp.Bottom + 6f))
            return;

        var t = ctx.Theme;
        if (ChromeBox || HighlightDrop)
        {
            var sr = ctx.ScaleRect(Bounds);
            if (HighlightDrop)
            {
                NativeDraw.FillRect(g, sr, t.AccentBg);
                NativeDraw.StrokeInsetBox(g, sr, 2, t.AccentFill);
            }
            else
            {
                NativeDraw.FillRect(g, sr, t.BgRecessed);
                NativeDraw.StrokeInsetBox(g, sr, 1, t.BorderSubtle);
            }
        }
        foreach (var ch in Children)
        {
            if (!ch.Visible) continue;
            if (cull && !ch.Bounds.IsEmpty && (ch.Bounds.Bottom < vp.Top - 6f || ch.Bounds.Top > vp.Bottom + 6f))
                continue;
            ch.Paint(g, ctx);
        }
    }

    public override UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            var hit = Children[i].HitTest(pt);
            if (hit != null) return hit;
        }
        return OnFilesDropped != null ? this : null;
    }

    public override UiElement? HitTestRow(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            var hit = Children[i].HitTestRow(pt);
            if (hit != null) return hit;
        }
        return null;
    }

    public override UiElement? FindRowContaining(UiElement target)
    {
        if (!Visible) return null;
        foreach (var ch in Children)
        {
            var found = ch.FindRowContaining(target);
            if (found != null) return found;
        }
        return null;
    }

    public override IEnumerable<UiElement> SelectableRows()
    {
        if (!Visible) yield break;
        foreach (var ch in Children)
            if (ch.Visible)
                foreach (var row in ch.SelectableRows())
                    yield return row;
    }

    public bool DispatchFilesDropped(PointF pt, string[] files)
    {
        if (!Visible || !Bounds.Contains(pt)) return false;
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            if (Children[i] is UiStack s && s.DispatchFilesDropped(pt, files)) return true;
            if (Children[i] is UiRow r && r.OnFilesDropped != null && r.Bounds.Contains(pt))
            {
                r.OnFilesDropped(files);
                return true;
            }
        }
        if (OnFilesDropped != null)
        {
            OnFilesDropped(files);
            return true;
        }
        return false;
    }
}

internal sealed class UiInline : UiElement
{
    public List<UiElement> Children { get; } = [];
    public float Spacing { get; set; } = SineTokens.Space.XsDip;
    public int FlexIndex { get; set; } = -1;
    public bool AlignRight { get; set; }

    public UiInline(params UiElement[] items) => Children.AddRange(items);

    public override SizeF Measure(Graphics g, float availWidth, float scale) =>
        Visible ? Layout(g, Math.Max(1f, availWidth), scale, PointF.Empty, null) : SizeF.Empty;

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        if (Visible) Layout(g, Math.Max(1f, rect.Width), scale, rect.Location, rect.Height);
    }

    private SizeF Layout(Graphics g, float width, float scale, PointF origin, float? arrangedHeight)
    {
        var items = Children.Where(child => child.Visible).ToArray();
        if (items.Length == 0) return SizeF.Empty;
        var sizes = items.Select(child => child.Measure(g, width, scale)).ToArray();
        for (int i = 0; i < sizes.Length; i++)
            sizes[i].Width = Math.Clamp(sizes[i].Width, 0f, width);

        int flexible = FlexIndex >= 0 && FlexIndex < Children.Count ? Array.IndexOf(items, Children[FlexIndex]) : -1;
        float totalWidth = sizes.Sum(size => size.Width) + Spacing * (items.Length - 1);
        if (flexible >= 0)
        {
            float remaining = width - totalWidth + sizes[flexible].Width;
            sizes[flexible].Width = remaining >= 80f ? remaining : Math.Min(width, 120f);
        }
        for (int i = 0; i < items.Length && flexible < 0 && totalWidth > width; i++)
        {
            if (items[i] is not UiText { Wrap: false }) continue;
            float reduction = Math.Min(Math.Max(0f, sizes[i].Width - 64f), totalWidth - width);
            sizes[i].Width -= reduction;
            totalWidth -= reduction;
        }

        var lines = new List<(int Start, int End, float Width, float Height)>();
        int start = 0;
        float used = 0f, lineHeight = 0f;
        for (int i = 0; i < items.Length; i++)
        {
            if (i > start && used + Spacing + sizes[i].Width > width + 0.1f)
            {
                lines.Add((start, i, used, lineHeight));
                start = i;
                used = 0f;
                lineHeight = 0f;
            }
            used += (i == start ? 0f : Spacing) + sizes[i].Width;
            lineHeight = Math.Max(lineHeight, sizes[i].Height);
        }
        lines.Add((start, items.Length, used, lineHeight));
        float height = lines.Sum(line => line.Height) + Spacing * (lines.Count - 1);
        if (arrangedHeight is float slotHeight)
        {
            float y = origin.Y + Math.Max(0f, (slotHeight - height) * 0.5f);
            foreach (var line in lines)
            {
                float x = origin.X + (AlignRight ? Math.Max(0f, width - line.Width) : 0f);
                for (int i = line.Start; i < line.End; i++)
                {
                    var size = sizes[i];
                    var childRect = new RectangleF(x, y + (line.Height - size.Height) * 0.5f, size.Width, size.Height);
                    if (items[i] is UiInline nested) nested.ArrangeWithGraphics(g, childRect, scale);
                    else items[i].Arrange(childRect);
                    x += size.Width + Spacing;
                }
                y += line.Height + Spacing;
            }
        }

        return new SizeF(flexible >= 0 || lines.Count > 1 ? width : lines[0].Width, Math.Max(MinHeight ?? 0f, height));
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        foreach (var ch in Children)
            if (ch.Visible) ch.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        var vp = ctx.ViewportClip;
        bool cull = !vp.IsEmpty;
        if (cull && !Bounds.IsEmpty && (Bounds.Bottom < vp.Top - 6f || Bounds.Top > vp.Bottom + 6f))
            return;
        foreach (var ch in Children)
        {
            if (!ch.Visible) continue;
            if (cull && !ch.Bounds.IsEmpty && (ch.Bounds.Bottom < vp.Top - 6f || ch.Bounds.Top > vp.Bottom + 6f))
                continue;
            ch.Paint(g, ctx);
        }
    }

    public override UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            var h = Children[i].HitTest(pt);
            if (h != null) return h;
        }
        return null;
    }
}

/// <summary>
/// Responsive equal-column card grid (aligned with SinE-Win responsive_columns / responsive_grid_cell).
/// </summary>
internal sealed class UiCardGrid : UiElement
{
    public List<UiElement> Children { get; } = [];
    /// <summary>Maximum columns; values &lt;= 0 auto-fit as many columns as MinCardWidth allows, up to visible item count.</summary>
    public int Columns { get; set; } = 0;
    public float MinCardWidth { get; set; } = 196f;
    public float Gap { get; set; } = SineTokens.Space.SmDip;
    public bool FlushMatrix { get; set; } = false;

    public UiCardGrid Add(UiElement child) { Children.Add(child); return this; }

    internal static int ResolveColumnCount(float availWidth, int itemCount, int maxColumns, float minCardWidth, float gap)
    {
        if (itemCount <= 1 || minCardWidth <= 1f) return 1;
        int cap = maxColumns > 0 ? Math.Min(maxColumns, itemCount) : itemCount;
        for (int cols = cap; cols >= 2; cols--)
        {
            float needed = cols * minCardWidth + (cols - 1) * gap;
            if (availWidth + 0.01f >= needed) return cols;
        }
        return 1;
    }

    public override SizeF Measure(Graphics g, float availWidth, float scale)
    {
        if (!Visible) return SizeF.Empty;
        var vis = Children.Where(c => c.Visible).ToArray();
        if (vis.Length == 0) return SizeF.Empty;
        int cols = ResolveColumnCount(availWidth, vis.Length, Columns, MinCardWidth, Gap);
        float y = 0f;
        int rows = (vis.Length + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
        {
            if (r > 0) y += Gap;
            int start = r * cols;
            int count = Math.Min(cols, vis.Length - start);
            float colW = Math.Max(1f, (availWidth - Gap * (cols - 1)) / cols);
            float rowH = 0f;
            for (int c = 0; c < count; c++)
                rowH = Math.Max(rowH, vis[start + c].Measure(g, colW, scale).Height);
            y += rowH;
        }
        return new SizeF(availWidth, y);
    }

    public void ArrangeWithGraphics(Graphics g, RectangleF rect, float scale)
    {
        base.Arrange(rect);
        if (!Visible) return;
        var vis = Children.Where(c => c.Visible).ToArray();
        if (vis.Length == 0) return;
        int cols = ResolveColumnCount(rect.Width, vis.Length, Columns, MinCardWidth, Gap);
        float y = rect.Y;
        int rows = (vis.Length + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
        {
            if (r > 0) y += Gap;
            int start = r * cols;
            int count = Math.Min(cols, vis.Length - start);
            float usable = Math.Max(1f, rect.Width - Gap * (cols - 1));
            float sampleW = usable / cols;
            float rowH = 0f;
            for (int c = 0; c < count; c++)
                rowH = Math.Max(rowH, vis[start + c].Measure(g, sampleW, scale).Height);
            for (int c = 0; c < count; c++)
            {
                float x0 = MathF.Round(rect.X + usable * c / cols + Gap * c);
                float x1 = (c + 1 == cols)
                    ? MathF.Round(rect.Right)
                    : MathF.Round(rect.X + usable * (c + 1) / cols + Gap * c);
                var cr = new RectangleF(x0, y, Math.Max(1f, x1 - x0), rowH);
                if (vis[start + c] is UiToolCard card)
                {
                    card.MatrixCell = false;
                    card.ArrangeWithGraphics(g, cr, scale);
                }
                else if (vis[start + c] is UiModuleCard mcard)
                {
                    mcard.ArrangeWithGraphics(g, cr, scale);
                }
                else vis[start + c].Arrange(cr);
            }
            y += rowH;
        }
    }

    public override void OffsetBounds(float dy)
    {
        base.OffsetBounds(dy);
        foreach (var ch in Children)
            if (ch.Visible) ch.OffsetBounds(dy);
    }

    public override void Paint(Graphics g, UiContext ctx)
    {
        if (!Visible) return;
        var vp = ctx.ViewportClip;
        bool cull = !vp.IsEmpty;
        if (cull && !Bounds.IsEmpty && (Bounds.Bottom < vp.Top - 6f || Bounds.Top > vp.Bottom + 6f))
            return;
        foreach (var ch in Children)
        {
            if (!ch.Visible) continue;
            if (cull && !ch.Bounds.IsEmpty && (ch.Bounds.Bottom < vp.Top - 6f || ch.Bounds.Top > vp.Bottom + 6f))
                continue;
            ch.Paint(g, ctx);
        }
    }

    public override UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            var hit = Children[i].HitTest(pt);
            if (hit != null) return hit;
        }
        return null;
    }

    public override UiElement? HitTestRow(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        for (int i = Children.Count - 1; i >= 0; i--)
        {
            var hit = Children[i].HitTestRow(pt);
            if (hit != null) return hit;
        }
        return null;
    }

    public override UiElement? FindRowContaining(UiElement target)
    {
        if (!Visible) return null;
        foreach (var ch in Children)
        {
            var found = ch.FindRowContaining(target);
            if (found != null) return found;
        }
        return null;
    }

    public override IEnumerable<UiElement> SelectableRows()
    {
        if (!Visible) yield break;
        foreach (var ch in Children)
            if (ch.Visible)
                foreach (var row in ch.SelectableRows())
                    yield return row;
    }
}
