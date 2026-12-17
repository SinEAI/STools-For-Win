global using Bitmap = STools.Platform.Windows.NativeBitmap;
global using Graphics = STools.Desktop.NativeUi.NativeGraphics;
global using StringAlignment = STools.Platform.Windows.TextAlign;

using System.Drawing;
using System.Runtime.InteropServices;
using STools.Platform.Windows;

namespace STools.Desktop.NativeUi;

internal readonly record struct GraphicsState(int SavedDc, RectangleF ClipBounds, float OffsetX, float OffsetY);

/// <summary>
/// Lightweight, NativeAOT-safe Direct2D + Win32 DIB drawing context replacing <c>System.Drawing.Graphics</c>.
/// Allocates zero unmanaged resources unless non-FrameActive surface primitives are invoked.
/// </summary>
internal sealed class NativeGraphics : IDisposable
{
    public static readonly NativeGraphics MeasureOnly = new();

    public NativeBitmap Target { get; } = null!;
    public RectangleF ClipBounds { get; private set; }
    private NativeSurfacePainter? _painter;
    private readonly Stack<RectangleF> _d2dClips = new();
    private float _offsetX;
    private float _offsetY;

    private NativeGraphics()
    {
        ClipBounds = new RectangleF(0, 0, 10000, 10000);
    }

    private NativeGraphics(NativeBitmap target)
    {
        Target = target;
        ClipBounds = new RectangleF(0, 0, target.Width, target.Height);
    }

    public static NativeGraphics FromImage(NativeBitmap target) => new(target);

    private NativeSurfacePainter EnsurePainter()
    {
        if (_painter == null)
        {
            var full = new Rectangle(0, 0, Target.Width, Target.Height);
            Rectangle bindRect = full;
            if (_d2dClips.Count > 0 && _offsetX == 0f && _offsetY == 0f)
            {
                int left = Math.Clamp((int)MathF.Floor(ClipBounds.Left) - 1, 0, Target.Width);
                int top = Math.Clamp((int)MathF.Floor(ClipBounds.Top) - 1, 0, Target.Height);
                int right = Math.Clamp((int)MathF.Ceiling(ClipBounds.Right) + 1, left, Target.Width);
                int bottom = Math.Clamp((int)MathF.Ceiling(ClipBounds.Bottom) + 1, top, Target.Height);
                bindRect = Rectangle.FromLTRB(left, top, right, bottom);
            }
            _painter = new NativeSurfacePainter(Target, bindRect, opaque: false);
            if (_offsetX != 0f || _offsetY != 0f)
                _painter.SetTranslation(_offsetX, _offsetY);
            foreach (var c in _d2dClips.Reverse())
                _painter.PushClip(c);
        }
        return _painter;
    }

    public void Clear(Color color)
    {
        Flush();
        if (ClipBounds == new RectangleF(0, 0, Target.Width, Target.Height) && _offsetX == 0f && _offsetY == 0f)
        {
            Target.Clear(color);
            return;
        }
        EnsurePainter().Clear(color);
    }

    public GraphicsState Save()
    {
        Flush();
        int savedDc = SaveDC(Target.MemoryDc);
        return new GraphicsState(savedDc, ClipBounds, _offsetX, _offsetY);
    }

    public void Restore(GraphicsState state)
    {
        // Flush pending Direct2D commands BEFORE restoring GDI clip state so ExcludeClipRect applies to EndDraw!
        Flush();
        _d2dClips.Clear();
        if (state.SavedDc != 0)
            RestoreDC(Target.MemoryDc, state.SavedDc);
        ClipBounds = state.ClipBounds;
        _offsetX = state.OffsetX;
        _offsetY = state.OffsetY;
    }

    public void SetClip(RectangleF rect)
    {
        ClipBounds = RectangleF.Intersect(ClipBounds, rect);
        _d2dClips.Push(rect);
        _painter?.PushClip(rect);
    }

    public void ExcludeClip(Rectangle rect)
    {
        Flush();
        if (rect.Width > 0 && rect.Height > 0)
            ExcludeClipRect(Target.MemoryDc, rect.Left, rect.Top, rect.Right, rect.Bottom);
    }

    public void TranslateTransform(float dx, float dy)
    {
        _offsetX += dx;
        _offsetY += dy;
        _painter?.SetTranslation(_offsetX, _offsetY);
    }

    public void ResetTransform()
    {
        _offsetX = 0f;
        _offsetY = 0f;
        _painter?.SetTranslation(0f, 0f);
    }

    public void FillRectangle(Color color, RectangleF rect)
    {
        if (color.A == 0 || rect.Width <= 0f || rect.Height <= 0f) return;
        EnsurePainter().FillRect(rect, color);
    }

    public void DrawRectangle(Color color, RectangleF rect, float width = 1f)
    {
        if (color.A == 0 || rect.Width <= 0f || rect.Height <= 0f) return;
        EnsurePainter().StrokeRect(rect, color, width);
    }

    public void FillRoundRect(RectangleF rect, float radius, Color color)
    {
        if (color.A == 0 || rect.Width <= 0.5f || rect.Height <= 0.5f) return;
        EnsurePainter().FillRoundRect(rect, radius, color);
    }

    public void StrokeRoundRect(RectangleF rect, float radius, Color color, float width = 1f)
    {
        if (color.A == 0 || rect.Width <= 0.5f || rect.Height <= 0.5f) return;
        EnsurePainter().StrokeRoundRect(rect, radius, color, width);
    }

    public void DrawLine(float x1, float y1, float x2, float y2, Color color, float width = 1f, bool roundCaps = false)
    {
        if (color.A == 0) return;
        if (!roundCaps && width <= 1.05f)
        {
            if (MathF.Abs(y1 - y2) < 0.01f) { float sy = MathF.Floor(y1) + 0.5f; y1 = y2 = sy; }
            else if (MathF.Abs(x1 - x2) < 0.01f) { float sx = MathF.Floor(x1) + 0.5f; x1 = x2 = sx; }
        }
        EnsurePainter().DrawLine(x1, y1, x2, y2, color, width, roundCaps);
    }

    public void FillCircle(float cx, float cy, float r, Color color)
    {
        if (color.A == 0 || r <= 0.2f) return;
        EnsurePainter().FillCircle(cx, cy, r, color);
    }

    public void StrokeCircle(float cx, float cy, float r, Color color, float width = 1f)
    {
        if (color.A == 0 || r <= 0.2f) return;
        EnsurePainter().StrokeCircle(cx, cy, r, color, width);
    }

    public void DrawImage(NativeBitmap bmp, RectangleF dst)
    {
        if (bmp == null || bmp.IsDisposed || dst.Width <= 0.5f || dst.Height <= 0.5f) return;
        if (DirectWriteText.IsFrameActive)
        {
            DirectWriteText.FrameDrawBitmap(bmp, dst);
            return;
        }
        EnsurePainter().DrawBitmap(bmp, dst);
    }

    public void DrawImageUnscaled(NativeBitmap bmp, int x, int y)
    {
        if (bmp == null || bmp.IsDisposed) return;
        Flush();
        Target.CompositeOverFrom(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height), x, y);
    }

    public void Flush()
    {
        if (_painter != null)
        {
            _painter.Dispose();
            _painter = null;
        }
    }

    public void Dispose() => Flush();

    [DllImport("gdi32.dll")] private static extern int SaveDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool RestoreDC(nint hdc, int nSavedDC);
    [DllImport("gdi32.dll")] private static extern int ExcludeClipRect(nint hdc, int left, int top, int right, int bottom);
}
