using System.Drawing;

namespace STools.Desktop.NativeUi;

internal sealed record InspectorInfo(
    string Title,
    string Description,
    string? Detail = null,
    (string Label, string Value)[]? Metrics = null,
    (string Label, Action OnClick)? Action = null);

internal sealed class UiContext
{
    public nint Hwnd { get; set; }
    public float Scale { get; set; } = 1f;
    public float TextScale { get; set; } = 1f;
    public SineMetrics Metrics => new(Scale, TextScale);
    public NativeTheme Theme => NativeTheme.Current;
    public UiElement? Hovered { get; set; }
    public UiElement? HoveredRow { get; set; }
    public UiElement? SelectedRow { get; set; }
    public UiElement? Pressed { get; set; }
    public UiElement? Focused { get; private set; }
    public UiElement? Captured { get; set; }
    public RectangleF ViewportClip { get; set; }
    public string? ActiveTooltip { get; set; }
    public PointF TooltipAnchor { get; set; }
    public PointF MouseLogical { get; set; } = new(-9999f, -9999f);
    public bool CaretVisible { get; set; } = true;
    public bool KeyboardFocus { get; set; }
    public bool FrameHasActiveAnimation { get; set; }
    public Action RequestAnimation { get; set; } = static () => { };
    public Action Invalidate { get; set; } = static () => { };

    public UiElement? MoveFocus(UiElement root, bool backwards, params UiElement?[] tail)
    {
        var elements = root.FocusOrder().Concat(tail.OfType<UiElement>().SelectMany(item => item.FocusOrder())).ToList();
        if (elements.Count == 0) return null;
        int index = Focused == null ? -1 : elements.IndexOf(Focused);
        index = index < 0 ? (backwards ? elements.Count - 1 : 0)
            : (index + (backwards ? elements.Count - 1 : 1)) % elements.Count;
        KeyboardFocus = true;
        SetFocus(elements[index]);
        return elements[index];
    }

    public bool HandleFocusedKey(int key, bool ctrl, bool shift, bool alt)
    {
        if (Focused is not { Visible: true, Enabled: true } field) return false;
        if (field.OnKeyDown(this, key, ctrl, shift, alt)) return true;
        if (ctrl || alt || key is not (0x0D or 0x20)) return false;
        switch (field)
        {
            case UiButton button: button.Invoke(this); return true;
            case UiToggle toggle: toggle.Toggle(this); return true;
            case UiChoice choice: choice.OpenMenu(this); return true;
            case UiSegmented segmented: segmented.CycleNext(this); return true;
            case UiNavLinkRow row:
                if (row.SelectOnly) SelectedRow = ReferenceEquals(SelectedRow, row) ? null : row;
                else row.OnClick();
                return true;
            case UiToolCard card: card.OnClick(); return true;
            case UiModuleCard mcard: mcard.OnClick(); return true;
            default: return false;
        }
    }

    public void PaintFocus(Graphics graphics)
    {
        if (!KeyboardFocus || Focused is not { Visible: true, Enabled: true } field || field.Bounds.IsEmpty) return;
        // TextBox and ShortcutBox draw their own 2px FocusRing border directly
        if (field is UiTextBox or UiShortcutBox) return;

        var rectPx = ScaleRect(field.Bounds);
        Color? solidFillInk = field is UiButton btn
            ? btn.Style switch
            {
                ButtonStyle.Primary => Theme.AccentInk,
                ButtonStyle.Danger => Theme.DangerInk,
                _ => null
            }
            : null;

        NativeDraw.DrawFocusRing(graphics, Theme, rectPx, solidFillInk);
    }

    public void SetFocus(UiElement? next)
    {
        if (ReferenceEquals(Focused, next)) return;
        var prev = Focused;
        Focused = next;
        CaretVisible = true;
        prev?.OnBlur(this);
        next?.OnFocus(this);
        Invalidate();
    }

    public RectangleF ScaleRect(RectangleF r) => new(r.X * Scale, r.Y * Scale, r.Width * Scale, r.Height * Scale);
}

internal abstract class UiElement
{
    public bool Visible { get; set; } = true;
    public bool Enabled { get; set; } = true;
    public float MarginTop { get; set; }
    public float MarginBottom { get; set; }
    public float? FixedWidth { get; set; }
    public float? MinWidth { get; set; }
    public float? MaxWidth { get; set; }
    public float? MinHeight { get; set; }
    public string? Tooltip { get; set; }
    public InspectorInfo? Inspector { get; set; }
    public RectangleF Bounds { get; protected set; }
    // SinE-Win SPEC §3.3: regular buttons, nav, menus, toggles, rows stay IDC_ARROW.
    public virtual bool WantHandCursor => false;
    public virtual bool WantIBeamCursor => false;

    public virtual InspectorInfo? GetInspectorInfo() => Inspector;

    public virtual UiElement? HitTestRow(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        return this is UiRow or UiNavLinkRow or UiToolCard or UiModuleCard ? this : null;
    }

    public virtual UiElement? FindRowContaining(UiElement target)
    {
        if (!Visible) return null;
        if (ReferenceEquals(this, target))
            return this is UiRow or UiNavLinkRow or UiToolCard or UiModuleCard ? this : null;
        return null;
    }

    public virtual IEnumerable<UiElement> SelectableRows()
    {
        if (!Visible || Bounds.IsEmpty) yield break;
        if (this is UiRow or UiNavLinkRow or UiToolCard or UiModuleCard) yield return this;
    }

    public bool CanTakeFocus => Visible && Enabled &&
        this is UiTextBox or UiShortcutBox or UiButton { Busy: false } or UiToggle or UiChoice or UiSegmented or UiNumber or UiTabs or UiNavLinkRow { SelectOnly: false } or UiToolCard or UiModuleCard;

    public IEnumerable<UiElement> FocusOrder()
    {
        if (!Visible || !Enabled) yield break;
        if (CanTakeFocus && !Bounds.IsEmpty) yield return this;
        IEnumerable<UiElement?> children = this switch
        {
            UiStack stack => stack.Children,
            UiCardGrid grid => grid.Children,
            UiToolCard card => new UiElement?[] { card.Toggle },
            UiModuleCard card => new UiElement?[] { card.Toggle },
            UiInline inline => inline.Children,
            UiHeader header => new UiElement?[] { header.BackButton, header.ShortcutButton, header.RightControl },
            UiSection section => new UiElement?[] { section.Action },
            UiRow row => new UiElement?[] { row.RightControl },
            UiSubRow row => [row.Inner],
            UiEmptyRow row => new UiElement?[] { row.Action },
            UiNavLinkRow row => new UiElement?[] { row.Toggle, row.RightAction },
            UiBanner banner => [banner.Body],
            _ => []
        };
        foreach (var child in children)
            if (child != null)
                foreach (var item in child.FocusOrder())
                    yield return item;
    }

    public abstract SizeF Measure(Graphics g, float availWidth, float scale);
    public virtual void Arrange(RectangleF rect) => Bounds = rect;

    public virtual void OffsetBounds(float dy)
    {
        if (MathF.Abs(dy) < 0.0001f || Bounds.IsEmpty) return;
        Bounds = new RectangleF(Bounds.X, Bounds.Y + dy, Bounds.Width, Bounds.Height);
    }

    public abstract void Paint(Graphics g, UiContext ctx);

    public virtual UiElement? HitTest(PointF pt)
    {
        if (!Visible || !Bounds.Contains(pt)) return null;
        return this;
    }

    public virtual void OnMouseDown(UiContext ctx, Graphics g, PointF pt, bool doubleClick) { }
    public virtual void OnMouseMove(UiContext ctx, Graphics g, PointF pt) { }
    public virtual void OnMouseUp(UiContext ctx, PointF pt) { }
    public virtual bool OnRightClick(UiContext ctx, Point screenPt, PointF localPt) => false;
    public virtual bool OnMouseWheel(UiContext ctx, int delta) => false;
    public virtual bool OnKeyDown(UiContext ctx, int vk, bool ctrl, bool shift, bool alt) => false;
    public virtual bool OnChar(UiContext ctx, char ch) => false;
    public virtual bool OnImeMessage(UiContext ctx, int msg, nint wParam, nint lParam) => false;
    public virtual void OnFocus(UiContext ctx) { }
    public virtual void OnBlur(UiContext ctx) { }
}
