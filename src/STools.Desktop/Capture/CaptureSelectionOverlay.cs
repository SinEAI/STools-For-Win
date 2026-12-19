using System.Drawing;
using STools.Desktop.NativeUi;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// 1:1 physical-pixel region selector:
/// - Takes ownership of the captured screenshot (zero full-screen clone) and builds the dimmed layer in one LUT pass;
/// - Decouples input from rendering: mouse messages only update state and invalidate minimal diff strips so WM_PAINT never starves;
/// - Draws borders directly into the DIB with pure pixel primitives (zero per-frame Direct2D allocations).
/// </summary>
internal sealed class NativeSelectionOverlay : NativeOverlayWindowBase
{
    private const string DefaultSelectHintText = "拖选要翻译的区域  ·  Esc 取消";
    private const byte DimOverlayAlpha = 95;
    private static readonly Color OuterRimColor = Color.FromArgb(140, 0x14, 0x14, 0x12);
    private static readonly Color SelectionBorderColor = Color.FromArgb(255, 0xFA, 0xC2, 0x32);

    private readonly Bitmap _bright;
    private readonly Bitmap _dimmed;
    private readonly Rectangle _screenBounds;
    private readonly Action<Bitmap, Rectangle> _onSelected;
    private readonly Action _onCancelled;
    private readonly string _hintText;
    private readonly float _dpiScale;
    private readonly int _borderWidth;
    private readonly RectangleF _hintPillRect;
    private readonly Rectangle _hintDirtyRect;

    private Point? _dragStart;
    private Rectangle _selection;
    private Rectangle _renderedSelection;
    private bool _hintVisible = true;
    private bool _renderedHintVisible = true;
    private bool _completed;

    public NativeSelectionOverlay(
        Bitmap screenshot,
        Rectangle screenBounds,
        Action<Bitmap, Rectangle> onSelected,
        Action onCancelled,
        string? hintText = null)
        : base(screenBounds, LoadCursorW(0, (nint)32515 /* IDC_CROSS */))
    {
        _screenBounds = screenBounds;
        _onSelected = onSelected;
        _onCancelled = onCancelled;
        _hintText = string.IsNullOrWhiteSpace(hintText) ? DefaultSelectHintText : hintText;
        _dpiScale = Math.Max(1f, DesktopCapture.GetDpiForRect(screenBounds) / 96f);
        _borderWidth = Math.Max(2, (int)MathF.Round(1.5f * _dpiScale));

        _bright = screenshot;
        _dimmed = _bright.CreateDimmedCopy(DimOverlayAlpha);
        Surface.Canvas.CopyAllFrom(_dimmed);

        (_hintPillRect, _hintDirtyRect) = ComputeHintBounds(Surface.Width, Surface.Height, _dpiScale, _hintText);
        DrawHintToSurface();
        ShowAndActivate();
    }

    private static (RectangleF Pill, Rectangle Dirty) ComputeHintBounds(int surfaceW, int surfaceH, float dpi, string hintText)
    {
        float fontPx = 13f * dpi;
        var textSz = NativeDraw.MeasureText(null, hintText, fontPx, UiFontWeight.Medium);
        float w = Math.Max(180f * dpi, textSz.Width + 32f * dpi);
        float h = 36f * dpi;
        float x = MathF.Round((surfaceW - w) * 0.5f);
        float y = MathF.Round(surfaceH * 0.42f);
        var pill = new RectangleF(x, y, w, h);

        int pad = Math.Max(4, (int)MathF.Ceiling(3f * dpi));
        int left = Math.Clamp((int)MathF.Floor(pill.Left) - pad, 0, surfaceW);
        int top = Math.Clamp((int)MathF.Floor(pill.Top) - pad, 0, surfaceH);
        int right = Math.Clamp((int)MathF.Ceiling(pill.Right) + pad, left, surfaceW);
        int bottom = Math.Clamp((int)MathF.Ceiling(pill.Bottom) + pad, top, surfaceH);
        return (pill, Rectangle.FromLTRB(left, top, right, bottom));
    }

    private void DrawHintToSurface()
    {
        if (_hintDirtyRect.Width <= 0 || _hintDirtyRect.Height <= 0) return;

        // Render the pill onto a tiny local DIB (~70 KB) instead of binding full-screen Direct2D (~15-60 MB).
        using var local = new Bitmap(_hintDirtyRect.Width, _hintDirtyRect.Height);
        local.CopyPixelsFrom(_dimmed, _hintDirtyRect, 0, 0);

        var localPill = new RectangleF(
            MathF.Round(_hintPillRect.X - _hintDirtyRect.X),
            MathF.Round(_hintPillRect.Y - _hintDirtyRect.Y),
            MathF.Round(_hintPillRect.Width),
            MathF.Round(_hintPillRect.Height));

        using (var g = Graphics.FromImage(local))
        {
            bool d2d = DirectWriteText.BeginFrame(local.MemoryDc, local.Width, local.Height);
            try
            {
                NativeDraw.FillRect(g, localPill, Color.FromArgb(242, 0x1A, 0x1A, 0x18));
                NativeDraw.StrokeInsetBox(g, localPill, 1, Color.FromArgb(72, 255, 255, 255));
                NativeDraw.FillRect(g, new RectangleF(localPill.X, localPill.Y, MathF.Max(2f, MathF.Round(3f * _dpiScale)), localPill.Height), NativeTheme.Current.AccentFill);
                NativeDraw.DrawRoleText(g, _hintText, localPill, SinE.Typography.SineTextRole.Caption, _dpiScale,
                    Color.FromArgb(255, 0xF5, 0xF4, 0xF0), strong: true, dark: true, hAlign: StringAlignment.Center);
            }
            finally
            {
                if (d2d) DirectWriteText.EndFrame();
            }
        }

        Surface.Canvas.CopyPixelsFrom(local, new Rectangle(0, 0, local.Width, local.Height), _hintDirtyRect.X, _hintDirtyRect.Y);
    }

    protected override void OnBeforePaint()
    {
        if (_renderedHintVisible == _hintVisible && _renderedSelection == _selection)
            return;

        if (_renderedHintVisible && !_hintVisible && _hintDirtyRect.Width > 0 && _hintDirtyRect.Height > 0)
            Surface.Canvas.CopyPixelsFrom(_dimmed, _hintDirtyRect, _hintDirtyRect.X, _hintDirtyRect.Y);

        if (_renderedSelection != _selection)
            ApplySelectionDiff(_renderedSelection, _selection);

        if (!_renderedHintVisible && _hintVisible)
            DrawHintToSurface();

        _renderedHintVisible = _hintVisible;
        _renderedSelection = _selection;
    }

    private void ApplySelectionDiff(Rectangle prev, Rectangle next)
    {
        // 1. Restore shrunk regions (prev \ next) back to dimmed pixels.
        ForEachDifference(prev, next, r => Surface.Canvas.CopyPixelsFrom(_dimmed, r, r.X, r.Y));

        // 2. Reveal newly expanded regions (next \ prev) from bright screenshot pixels.
        ForEachDifference(next, prev, r => Surface.Canvas.CopyPixelsFrom(_bright, r, r.X, r.Y));

        // 3. Erase the previous border ring (outer dark rim + inner yellow border) cleanly against `next`.
        if (!prev.IsEmpty)
            ForEachBorderStrip(prev, strip => RestoreBand(strip, next));

        // 4. Draw the new selection outline directly into the DIB (pure pixel FillRect, zero D2D).
        if (next.Width > 0 && next.Height > 0)
        {
            if (next.Width > 2 && next.Height > 2)
                Surface.Canvas.StrokeRect(Rectangle.Inflate(next, 1, 1), OuterRimColor, 1);
            Surface.Canvas.StrokeRect(next, SelectionBorderColor, _borderWidth);
        }
    }

    private void RestoreBand(Rectangle band, Rectangle brightRect)
    {
        ForEachDifference(band, brightRect, r => Surface.Canvas.CopyPixelsFrom(_dimmed, r, r.X, r.Y));
        var inside = Rectangle.Intersect(band, brightRect);
        if (inside.Width > 0 && inside.Height > 0)
            Surface.Canvas.CopyPixelsFrom(_bright, inside, inside.X, inside.Y);
    }

    private void InvalidateSelectionDiff(Rectangle prev, Rectangle next)
    {
        if (prev == next) return;
        ForEachDifference(prev, next, InvalidateClamped);
        ForEachDifference(next, prev, InvalidateClamped);
        if (!prev.IsEmpty) ForEachBorderStrip(prev, InvalidateClamped);
        if (!next.IsEmpty) ForEachBorderStrip(next, InvalidateClamped);
    }

    private void InvalidateClamped(Rectangle rect)
    {
        rect.Intersect(new Rectangle(0, 0, Surface.Width, Surface.Height));
        if (rect.Width > 0 && rect.Height > 0)
            Invalidate(rect);
    }

    private void ForEachBorderStrip(Rectangle rect, Action<Rectangle> action)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return;
        var outer = Rectangle.Inflate(rect, 1, 1);
        int t = 1 + _borderWidth;
        var surfaceBounds = new Rectangle(0, 0, Surface.Width, Surface.Height);

        if (outer.Width <= t * 2 || outer.Height <= t * 2)
        {
            var clipped = Rectangle.Intersect(outer, surfaceBounds);
            if (clipped.Width > 0 && clipped.Height > 0) action(clipped);
            return;
        }

        Emit(new Rectangle(outer.X, outer.Y, outer.Width, t));
        Emit(new Rectangle(outer.X, outer.Bottom - t, outer.Width, t));
        Emit(new Rectangle(outer.X, outer.Y + t, t, outer.Height - t * 2));
        Emit(new Rectangle(outer.Right - t, outer.Y + t, t, outer.Height - t * 2));

        void Emit(Rectangle strip)
        {
            var clipped = Rectangle.Intersect(strip, surfaceBounds);
            if (clipped.Width > 0 && clipped.Height > 0)
                action(clipped);
        }
    }

    private static void ForEachDifference(Rectangle a, Rectangle b, Action<Rectangle> action)
    {
        if (a.Width <= 0 || a.Height <= 0) return;
        var inter = Rectangle.Intersect(a, b);
        if (inter.Width <= 0 || inter.Height <= 0)
        {
            action(a);
            return;
        }
        if (inter.Top > a.Top)
            action(Rectangle.FromLTRB(a.Left, a.Top, a.Right, inter.Top));
        if (inter.Bottom < a.Bottom)
            action(Rectangle.FromLTRB(a.Left, inter.Bottom, a.Right, a.Bottom));
        if (inter.Left > a.Left)
            action(Rectangle.FromLTRB(a.Left, inter.Top, inter.Left, inter.Bottom));
        if (inter.Right < a.Right)
            action(Rectangle.FromLTRB(inter.Right, inter.Top, a.Right, inter.Bottom));
    }

    private void ResetSelectionAndRestoreHint()
    {
        var prev = _selection;
        _selection = Rectangle.Empty;
        InvalidateSelectionDiff(prev, Rectangle.Empty);
        if (!_hintVisible)
        {
            _hintVisible = true;
            InvalidateClamped(_hintDirtyRect);
        }
    }

    protected override nint HandleMessage(nint hwnd, int msg, nint wp, nint lp)
    {
        switch (msg)
        {
            case WM_LBUTTONDOWN:
                _dragStart = UnpackPoint(lp);
                SetCapture(hwnd);
                if (_hintVisible)
                {
                    _hintVisible = false;
                    InvalidateClamped(_hintDirtyRect);
                }
                if (!_selection.IsEmpty)
                {
                    var prev = _selection;
                    _selection = Rectangle.Empty;
                    InvalidateSelectionDiff(prev, Rectangle.Empty);
                }
                return 0;

            case WM_MOUSEMOVE when _dragStart is { } s:
                var pt = UnpackPoint(lp);
                int x1 = Math.Clamp(Math.Min(s.X, pt.X), 0, Surface.Width);
                int y1 = Math.Clamp(Math.Min(s.Y, pt.Y), 0, Surface.Height);
                int x2 = Math.Clamp(Math.Max(s.X, pt.X), 0, Surface.Width);
                int y2 = Math.Clamp(Math.Max(s.Y, pt.Y), 0, Surface.Height);
                var next = Rectangle.FromLTRB(x1, y1, x2, y2);
                if (next != _selection)
                {
                    var prev = _selection;
                    _selection = next;
                    InvalidateSelectionDiff(prev, next);
                }
                return 0;

            case WM_LBUTTONUP when _dragStart != null:
                _dragStart = null;
                ReleaseCapture();
                if (_selection.Width >= 6 && _selection.Height >= 6)
                {
                    var selectedRect = _selection;
                    var crop = _bright.Clone(selectedRect);
                    var screenRect = new Rectangle(
                        _screenBounds.Left + selectedRect.Left,
                        _screenBounds.Top + selectedRect.Top,
                        selectedRect.Width,
                        selectedRect.Height);
                    _completed = true;
                    Close();
                    _onSelected(crop, screenRect);
                }
                else
                {
                    ResetSelectionAndRestoreHint();
                }
                return 0;

            case WM_CAPTURECHANGED:
            case WM_CANCELMODE:
                if (_dragStart != null)
                {
                    _dragStart = null;
                    ResetSelectionAndRestoreHint();
                }
                return 0;

            case WM_RBUTTONDOWN:
                return 0; // Swallow down so desktop context menu never pops on release!

            case WM_RBUTTONUP:
                Close();
                return 0;

            case WM_KEYDOWN when wp.ToInt32() == 0x1B: // VK_ESCAPE
                Close();
                return 0;
        }
        return base.HandleMessage(hwnd, msg, wp, lp);
    }

    protected override void OnDisposed()
    {
        _bright.Dispose();
        _dimmed.Dispose();
        if (!_completed) _onCancelled();
    }
}
