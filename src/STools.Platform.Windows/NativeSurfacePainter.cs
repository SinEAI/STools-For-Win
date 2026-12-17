using System.Drawing;
using System.Runtime.InteropServices;

namespace STools.Platform.Windows;

/// <summary>
/// Thread-safe, NativeAOT-compatible Direct2D + DirectWrite off-screen painter for <see cref="NativeBitmap"/>.
/// Uses a multithreaded D2D1 factory and per-instance software DC render target so concurrent workers
/// (such as parallel screenshot translation pins) never contend or corrupt GDI state.
/// </summary>
public sealed unsafe class NativeSurfacePainter : IDisposable
{
    private const uint DxgiFormatB8G8R8A8Unorm = 87;
    private const uint D2D1AlphaModePremultiplied = 1;
    private const uint D2D1AlphaModeIgnore = 3;
    private const uint D2D1RenderTargetTypeSoftware = 1;
    private const uint D2D1TextAntialiasModeGrayscale = 2;
    private const uint D2D1DrawTextOptionsEnableColorFont = 4;

    private static readonly object FactoryGate = new();
    private static nint s_d2dFactory;
    private static nint s_dwFactory;
    private static nint s_roundStrokeStyle;

    private nint _rt;
    private nint _brush;
    private int _clipDepth;
    private bool _drawing;
    private readonly float _bindOriginX;
    private readonly float _bindOriginY;

    public NativeSurfacePainter(NativeBitmap target, bool opaque = false)
        : this(target.MemoryDc, new Rectangle(0, 0, target.Width, target.Height), opaque)
    {
    }

    public NativeSurfacePainter(NativeBitmap target, Rectangle bindRect, bool opaque = false)
        : this(target.MemoryDc, Rectangle.Intersect(bindRect, new Rectangle(0, 0, target.Width, target.Height)), opaque)
    {
    }

    public NativeSurfacePainter(nint memoryDc, int width, int height, bool opaque = false)
        : this(memoryDc, new Rectangle(0, 0, width, height), opaque)
    {
    }

    public NativeSurfacePainter(nint memoryDc, Rectangle bindRect, bool opaque = false)
    {
        if (bindRect.Width <= 0 || bindRect.Height <= 0)
            return;

        EnsureFactories();
        if (s_d2dFactory == 0 || s_dwFactory == 0)
            throw new InvalidOperationException("无法初始化系统 Direct2D / DirectWrite 渲染工厂。");

        var rtProps = new D2D1_RENDER_TARGET_PROPERTIES
        {
            type = D2D1RenderTargetTypeSoftware,
            pixelFormat = new D2D1_PIXEL_FORMAT
            {
                format = DxgiFormatB8G8R8A8Unorm,
                alphaMode = opaque ? D2D1AlphaModeIgnore : D2D1AlphaModePremultiplied
            },
            dpiX = 96f,
            dpiY = 96f
        };

        nint rt = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, D2D1_RENDER_TARGET_PROPERTIES*, nint*, int>)Vtbl(s_d2dFactory, 16))(
            s_d2dFactory, &rtProps, &rt);
        if (hr < 0 || rt == 0)
            throw new InvalidOperationException($"无法创建 Direct2D 表面渲染目标 (0x{hr:X8})。");

        ((delegate* unmanaged[Stdcall]<nint, uint, void>)Vtbl(rt, 34))(rt, D2D1TextAntialiasModeGrayscale);

        var black = new D2D1_COLOR_F { a = 1f };
        nint brush = 0;
        if (((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, nint, nint*, int>)Vtbl(rt, 8))(rt, &black, 0, &brush) < 0 || brush == 0)
        {
            Release(rt);
            throw new InvalidOperationException("无法创建 Direct2D 纯色画刷。");
        }

        var rc = new RECT { Left = bindRect.Left, Top = bindRect.Top, Right = bindRect.Right, Bottom = bindRect.Bottom };
        if (((delegate* unmanaged[Stdcall]<nint, nint, RECT*, int>)Vtbl(rt, 57))(rt, memoryDc, &rc) < 0)
        {
            Release(brush);
            Release(rt);
            throw new InvalidOperationException("无法将 Direct2D 绑定到内存 DIB DC。");
        }

        _rt = rt;
        _brush = brush;
        _bindOriginX = bindRect.Left;
        _bindOriginY = bindRect.Top;
        ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(_rt, 48))(_rt); // BeginDraw
        _drawing = true;
        if (_bindOriginX != 0f || _bindOriginY != 0f)
            SetTranslation(0f, 0f);
    }

    private static void EnsureFactories()
    {
        if (s_d2dFactory != 0 && s_dwFactory != 0) return;
        lock (FactoryGate)
        {
            if (s_d2dFactory == 0)
            {
                Guid iidD2D1 = new("06152247-6f50-465a-9245-118bfd3b6007");
                // D2D1_FACTORY_TYPE_MULTI_THREADED = 1
                if (D2D1CreateFactory(1, ref iidD2D1, 0, out s_d2dFactory) >= 0 && s_d2dFactory != 0)
                {
                    var props = new D2D1_STROKE_STYLE_PROPERTIES
                    {
                        startCap = 2,
                        endCap = 2,
                        dashCap = 2,
                        lineJoin = 2,
                        miterLimit = 10f
                    };
                    nint ss = 0;
                    if (((delegate* unmanaged[Stdcall]<nint, D2D1_STROKE_STYLE_PROPERTIES*, nint, uint, nint*, int>)Vtbl(s_d2dFactory, 11))(
                        s_d2dFactory, &props, 0, 0, &ss) >= 0)
                    {
                        s_roundStrokeStyle = ss;
                    }
                }
            }

            if (s_dwFactory == 0)
            {
                Guid iidDWrite = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
                // DWRITE_FACTORY_TYPE_SHARED = 0 (thread-safe in DirectWrite)
                _ = DWriteCreateFactory(0, ref iidDWrite, out s_dwFactory);
            }
        }
    }

    public static SizeF MeasureText(
        string text,
        string fontFamily,
        float px,
        int weight = 400,
        float maxWidth = 10000f,
        bool singleLine = true,
        bool includeTrailingSpaces = true)
    {
        if (string.IsNullOrEmpty(text)) return SizeF.Empty;
        EnsureFactories();
        if (s_dwFactory == 0) return SizeF.Empty;

        nint fmt = CreateTextFormat(fontFamily, Math.Max(1f, px), weight, TextAlign.Near, TextAlign.Near, singleLine);
        if (fmt == 0) return SizeF.Empty;
        nint layout = 0;
        try
        {
            fixed (char* pTxt = text)
            {
                int hr = ((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, float, float, nint*, int>)Vtbl(s_dwFactory, 18))(
                    s_dwFactory, pTxt, (uint)text.Length, fmt, Math.Max(1f, maxWidth), 10000f, &layout);
                if (hr < 0 || layout == 0) return SizeF.Empty;
            }
            DWRITE_TEXT_METRICS m = default;
            if (((delegate* unmanaged[Stdcall]<nint, DWRITE_TEXT_METRICS*, int>)Vtbl(layout, 60))(layout, &m) < 0)
                return SizeF.Empty;
            float w = includeTrailingSpaces ? Math.Max(m.width, m.widthIncludingTrailingWhitespace) : m.width;
            return new SizeF(w, m.height);
        }
        finally
        {
            Release(layout);
            Release(fmt);
        }
    }

    public void Clear(Color color)
    {
        if (!_drawing) return;
        var c = ToD2D(color);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_rt, 47))(_rt, &c);
    }

    public void SetTranslation(float dx, float dy)
    {
        if (!_drawing) return;
        var m = new D2D1_MATRIX_3X2_F { m11 = 1f, m22 = 1f, dx = dx - _bindOriginX, dy = dy - _bindOriginY };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_MATRIX_3X2_F*, void>)Vtbl(_rt, 30))(_rt, &m);
    }

    public void FillCircle(float cx, float cy, float r, Color color)
    {
        if (!_drawing || color.A == 0 || r <= 0.2f) return;
        SetBrush(color);
        var el = new D2D1_ELLIPSE { point = new D2D1_POINT_2F { x = cx, y = cy }, radiusX = r, radiusY = r };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ELLIPSE*, nint, void>)Vtbl(_rt, 21))(_rt, &el, _brush);
    }

    public void StrokeCircle(float cx, float cy, float r, Color color, float width = 1f)
    {
        if (!_drawing || color.A == 0 || r <= 0.2f) return;
        SetBrush(color);
        var el = new D2D1_ELLIPSE { point = new D2D1_POINT_2F { x = cx, y = cy }, radiusX = r, radiusY = r };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ELLIPSE*, nint, float, nint, void>)Vtbl(_rt, 20))(_rt, &el, _brush, Math.Max(0.5f, width), 0);
    }

    public void PushClip(RectangleF rect)
    {
        if (!_drawing) return;
        var rc = new D2D1_RECT_F { left = rect.Left, top = rect.Top, right = rect.Right, bottom = rect.Bottom };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, uint, void>)Vtbl(_rt, 45))(_rt, &rc, 1 /* ALIASED */);
        _clipDepth++;
    }

    public void PopClip()
    {
        if (!_drawing || _clipDepth <= 0) return;
        ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(_rt, 46))(_rt);
        _clipDepth--;
    }

    public void FillRect(RectangleF r, Color color)
    {
        if (!_drawing || r.Width <= 0f || r.Height <= 0f || color.A == 0) return;
        SetBrush(color);
        var rc = new D2D1_RECT_F { left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, nint, void>)Vtbl(_rt, 17))(_rt, &rc, _brush);
    }

    public void StrokeRect(RectangleF r, Color color, float width = 1f)
    {
        if (!_drawing || r.Width <= 0f || r.Height <= 0f || color.A == 0) return;
        SetBrush(color);
        var rc = new D2D1_RECT_F { left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, nint, float, nint, void>)Vtbl(_rt, 16))(_rt, &rc, _brush, Math.Max(0.5f, width), 0);
    }

    public void FillRoundRect(RectangleF r, float radius, Color color)
    {
        if (!_drawing || r.Width <= 0.5f || r.Height <= 0.5f || color.A == 0) return;
        if (radius <= 0.5f) { FillRect(r, color); return; }
        SetBrush(color);
        float rad = Math.Min(radius, Math.Min(r.Width, r.Height) * 0.5f);
        var rr = new D2D1_ROUNDED_RECT
        {
            rect = new D2D1_RECT_F { left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom },
            radiusX = rad,
            radiusY = rad
        };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ROUNDED_RECT*, nint, void>)Vtbl(_rt, 19))(_rt, &rr, _brush);
    }

    public void StrokeRoundRect(RectangleF r, float radius, Color color, float width = 1f)
    {
        if (!_drawing || r.Width <= 0.5f || r.Height <= 0.5f || color.A == 0) return;
        if (radius <= 0.5f) { StrokeRect(r, color, width); return; }
        SetBrush(color);
        float rad = Math.Min(radius, Math.Min(r.Width, r.Height) * 0.5f);
        var rr = new D2D1_ROUNDED_RECT
        {
            rect = new D2D1_RECT_F { left = r.Left, top = r.Top, right = r.Right, bottom = r.Bottom },
            radiusX = rad,
            radiusY = rad
        };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ROUNDED_RECT*, nint, float, nint, void>)Vtbl(_rt, 18))(_rt, &rr, _brush, Math.Max(0.5f, width), 0);
    }

    public void DrawLine(float x1, float y1, float x2, float y2, Color color, float width = 1f, bool roundCaps = false)
    {
        if (!_drawing || color.A == 0) return;
        SetBrush(color);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, D2D1_POINT_2F, nint, float, nint, void>)Vtbl(_rt, 15))(
            _rt, new D2D1_POINT_2F { x = x1, y = y1 }, new D2D1_POINT_2F { x = x2, y = y2 },
            _brush, Math.Max(0.5f, width), roundCaps ? s_roundStrokeStyle : 0);
    }

    public void DrawBitmap(NativeBitmap bmp, RectangleF dst, RectangleF? src = null, float opacity = 1f, bool nearestNeighbor = false)
    {
        if (!_drawing || bmp.IsDisposed || dst.Width <= 0f || dst.Height <= 0f) return;
        nint d2dBmp = 0;
        try
        {
            var props = new D2D1_BITMAP_PROPERTIES
            {
                pixelFormat = new D2D1_PIXEL_FORMAT { format = DxgiFormatB8G8R8A8Unorm, alphaMode = D2D1AlphaModePremultiplied },
                dpiX = 96f,
                dpiY = 96f
            };
            var sz = new D2D1_SIZE_U { width = (uint)bmp.Width, height = (uint)bmp.Height };
            if (((delegate* unmanaged[Stdcall]<nint, D2D1_SIZE_U, nint, uint, D2D1_BITMAP_PROPERTIES*, nint*, int>)Vtbl(_rt, 4))(
                _rt, sz, bmp.Bits, (uint)bmp.Stride, &props, &d2dBmp) >= 0 && d2dBmp != 0)
            {
                var d = new D2D1_RECT_F { left = dst.Left, top = dst.Top, right = dst.Right, bottom = dst.Bottom };
                if (src is { } sr)
                {
                    var s = new D2D1_RECT_F { left = sr.Left, top = sr.Top, right = sr.Right, bottom = sr.Bottom };
                    ((delegate* unmanaged[Stdcall]<nint, nint, D2D1_RECT_F*, float, uint, D2D1_RECT_F*, void>)Vtbl(_rt, 26))(
                        _rt, d2dBmp, &d, opacity, nearestNeighbor ? 0u : 1u, &s);
                }
                else
                {
                    ((delegate* unmanaged[Stdcall]<nint, nint, D2D1_RECT_F*, float, uint, D2D1_RECT_F*, void>)Vtbl(_rt, 26))(
                        _rt, d2dBmp, &d, opacity, nearestNeighbor ? 0u : 1u, null);
                }
            }
        }
        finally
        {
            Release(d2dBmp);
        }
    }

    public void DrawText(
        string text,
        string fontFamily,
        float px,
        Color color,
        RectangleF rect,
        int weight = 400,
        TextAlign hAlign = TextAlign.Near,
        TextAlign vAlign = TextAlign.Near,
        bool singleLine = true)
    {
        if (!_drawing || string.IsNullOrEmpty(text) || color.A == 0 || rect.Width <= 0.5f || rect.Height <= 0.5f) return;
        nint fmt = CreateTextFormat(fontFamily, Math.Max(1f, px), weight, hAlign, vAlign, singleLine);
        if (fmt == 0) return;
        nint layout = 0;
        try
        {
            fixed (char* pTxt = text)
            {
                if (((delegate* unmanaged[Stdcall]<nint, char*, uint, nint, float, float, nint*, int>)Vtbl(s_dwFactory, 18))(
                    s_dwFactory, pTxt, (uint)text.Length, fmt, Math.Max(1f, rect.Width), Math.Max(1f, rect.Height), &layout) < 0 || layout == 0)
                    return;
            }
            SetBrush(color);
            ((delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, nint, nint, uint, void>)Vtbl(_rt, 28))(
                _rt, new D2D1_POINT_2F { x = rect.X, y = rect.Y }, layout, _brush, D2D1DrawTextOptionsEnableColorFont);
        }
        finally
        {
            Release(layout);
            Release(fmt);
        }
    }

    public void Flush()
    {
        if (!_drawing) return;
        while (_clipDepth > 0) PopClip();
        _ = ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)Vtbl(_rt, 49))(_rt, null, null); // EndDraw
        _drawing = false;
    }

    public void Dispose()
    {
        if (_drawing) Flush();
        Release(_brush); _brush = 0;
        Release(_rt); _rt = 0;
    }

    private void SetBrush(Color c)
    {
        var dc = ToD2D(c);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_brush, 8))(_brush, &dc);
    }

    private static nint CreateTextFormat(string family, float px, int weight, TextAlign hAlign, TextAlign vAlign, bool singleLine)
    {
        nint fmt = 0;
        fixed (char* pFam = family)
        fixed (char* pLoc = "zh-CN")
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, char*, nint, int, int, int, float, char*, nint*, int>)Vtbl(s_dwFactory, 15))(
                s_dwFactory, pFam, 0, weight, 0, 5, px, pLoc, &fmt);
            if (hr < 0 || fmt == 0) return 0;
        }
        int ha = hAlign switch { TextAlign.Far => 1, TextAlign.Center => 2, _ => 0 };
        int va = vAlign switch { TextAlign.Far => 1, TextAlign.Center => 2, _ => 0 };
        ((delegate* unmanaged[Stdcall]<nint, int, int>)Vtbl(fmt, 3))(fmt, ha);
        ((delegate* unmanaged[Stdcall]<nint, int, int>)Vtbl(fmt, 4))(fmt, va);
        ((delegate* unmanaged[Stdcall]<nint, int, int>)Vtbl(fmt, 5))(fmt, singleLine ? 1 /* NO_WRAP */ : 2 /* EMERGENCY_BREAK */);
        return fmt;
    }

    private static D2D1_COLOR_F ToD2D(Color c) => new()
    {
        r = c.R / 255f,
        g = c.G / 255f,
        b = c.B / 255f,
        a = c.A / 255f
    };

    private static nint Vtbl(nint obj, int slot) => (*(nint**)obj)[slot];
    private static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Vtbl(obj, 2))(obj);
    }

    [DllImport("d2d1.dll")] private static extern int D2D1CreateFactory(int type, ref Guid iid, nint opts, out nint factory);
    [DllImport("dwrite.dll")] private static extern int DWriteCreateFactory(int type, ref Guid iid, out nint factory);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_PIXEL_FORMAT { public uint format, alphaMode; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_RENDER_TARGET_PROPERTIES { public uint type; public D2D1_PIXEL_FORMAT pixelFormat; public float dpiX, dpiY; public uint usage, minLevel; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_COLOR_F { public float r, g, b, a; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_POINT_2F { public float x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_RECT_F { public float left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_ROUNDED_RECT { public D2D1_RECT_F rect; public float radiusX, radiusY; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_ELLIPSE { public D2D1_POINT_2F point; public float radiusX, radiusY; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_MATRIX_3X2_F { public float m11, m12, m21, m22, dx, dy; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_STROKE_STYLE_PROPERTIES { public uint startCap, endCap, dashCap, lineJoin; public float miterLimit; public uint dashStyle; public float dashOffset; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_SIZE_U { public uint width, height; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_BITMAP_PROPERTIES { public D2D1_PIXEL_FORMAT pixelFormat; public float dpiX, dpiY; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_TEXT_METRICS { public float left, top, width, widthIncludingTrailingWhitespace, height, layoutWidth, layoutHeight; public uint maxBidiReorderingDepth, lineCount; }
}
