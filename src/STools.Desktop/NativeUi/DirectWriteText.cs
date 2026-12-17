using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Icons;
using SinE.Typography;

namespace STools.Desktop.NativeUi;

internal enum UiFontWeight
{
    Regular = 400,
    Medium = 500,
    SemiBold = 600,
    Bold = 700
}

/// <summary>
/// Direct2D frame rendering, SinE-Icons vector rasterization, and DirectWrite variable-font
/// text layout (SinE Sans Common VF, tnum, CJK middle-dot halt, Cap-Height optical centering,
/// and monitor-aware ClearType on live opaque windows).
/// </summary>
internal static unsafe class DirectWriteText
{
    private const uint DxgiFormatB8G8R8A8Unorm = 87;
    private const uint D2D1AlphaModePremultiplied = 1;
    private const uint D2D1AlphaModeIgnore = 3;
    private const uint D2D1RenderTargetTypeSoftware = 1;
    private const uint D2D1TextAntialiasModeClearType = 1;
    private const uint D2D1TextAntialiasModeGrayscale = 2;
    private const uint D2D1TextAntialiasModeAliased = 3;
    private const int DWritePixelGeometryFlat = 0;
    private const int DWriteRenderingMode1Default = 0;
    private const int DWriteGridFitModeDefault = 0;
    private const uint D2D1DrawTextOptionsEnableColorFont = 4;

    private const uint TagWght = 0x74686777u; // 'wght'
    private const uint TagTnum = 0x6D756E74u; // 'tnum'
    private const uint TagHalt = 0x746C6168u; // 'halt'

    // SinE Sans vertical metrics (unitsPerEm = 1000, ascent = 980, descent = 220, capHeight = 733)
    private const float SineAscentRatio = 0.980f;
    private const float SineDescentRatio = 0.220f;
    private const float SineCapHeightRatio = 0.733f;

    private static readonly object Gate = new();
    private static bool _initialized;
    private static bool _available;

    private static nint _dwFactory;
    private static nint _sineFontFile;
    private static nint _sineFontSet;
    private static nint _sineFontCollection;
    private static nint _systemFallback;
    private static nint _typoTabular;
    private static nint _typoTabularHalt;
    private static nint _textRenderingParams;
    private static readonly Dictionary<nint, (nint Opaque, nint Grayscale)> MonitorParamsCache = [];

    private static string _uiFamily = "Microsoft YaHei UI";
    private static bool _usingCustomSineCollection;
    private static string _monoFamily = "Consolas";
    private static string _iconFamily = "Segoe Fluent Icons";

    // Shared D2D factory & stroke styles
    private static nint _d2dFactory;
    private static nint _roundStrokeStyle;
    private static nint _sharpStrokeStyle; // SinE-Icons: butt caps, miter join, miterLimit=2.5

    // Opaque DC render target for the main window, dialogs, and popup interiors.
    private static nint _frameRt;
    private static nint _frameBrush;
    private static nint _frameHighlightBrush;
    private static uint _frameAntialiasMode = D2D1TextAntialiasModeGrayscale;
    private static nint _frameRenderingParams;
    [ThreadStatic] private static bool _frameActive;
    [ThreadStatic] private static int _clipDepth;

    // Transparent scratch target for text drawn onto NativeGraphics.
    private static nint _scratchRt;
    private static nint _scratchBrushPrimary;
    private static nint _scratchBrushHighlight;
    private static Bitmap? _scratchBmp;
    private static int _scratchW;
    private static int _scratchH;

    private readonly record struct FormatKey(
        byte Kind,
        float SizePx,
        int Weight,
        byte HAlign,
        byte VAlign,
        bool SingleLine,
        bool Ellipsis,
        int LineHeightPx10);

    private static readonly Dictionary<FormatKey, nint> FormatCache = [];

    public static bool IsFrameActive => _frameActive;
    public static bool UsingBundledSinESans => _usingCustomSineCollection;

    public static bool EnsureInitialized()
    {
        lock (Gate)
        {
            EnsureFactoryLocked();
            return _available;
        }
    }

    private static void EnsureFactoryLocked()
    {
        if (_initialized) return;
        _initialized = true;

        try
        {
            Guid iidDWrite5 = new("958DB99A-BE2A-4F09-AF7D-65189803D1D3");
            int hr = DWriteCreateFactory(0, ref iidDWrite5, out _dwFactory);
            if (hr >= 0 && _dwFactory != 0)
            {
                TryLoadBundledSinESansLocked();
            }
            else
            {
                Guid iidDWrite = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
                hr = DWriteCreateFactory(0, ref iidDWrite, out _dwFactory);
                if (hr < 0 || _dwFactory == 0) return;
            }

            if (!_usingCustomSineCollection)
                _uiFamily = SystemHasFamilyLocked(SineTypography.FamilyUi) ? SineTypography.FamilyUi : "Microsoft YaHei UI";

            _monoFamily = SystemHasFamilyLocked("Cascadia Mono") ? "Cascadia Mono" : "Consolas";
            _iconFamily = SystemHasFamilyLocked("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

            InitTypographyAndFallbackLocked();
            _textRenderingParams = CreateTextRenderingParamsLocked();
            _available = true;
        }
        catch
        {
            _available = false;
        }
    }

    private static void InitTypographyAndFallbackLocked()
    {
        if (_dwFactory == 0) return;

        // OpenType tnum + halt typography objects (IDWriteFactory slot 16 = CreateTypography)
        var createTypo = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(_dwFactory, 16);
        nint t1 = 0;
        if (createTypo(_dwFactory, &t1) >= 0 && t1 != 0)
        {
            var addFeat = (delegate* unmanaged[Stdcall]<nint, DWRITE_FONT_FEATURE, int>)Vtbl(t1, 3);
            addFeat(t1, new DWRITE_FONT_FEATURE { nameTag = TagTnum, parameter = 1 });
            _typoTabular = t1;
        }

        nint t2 = 0;
        if (createTypo(_dwFactory, &t2) >= 0 && t2 != 0)
        {
            var addFeat = (delegate* unmanaged[Stdcall]<nint, DWRITE_FONT_FEATURE, int>)Vtbl(t2, 3);
            addFeat(t2, new DWRITE_FONT_FEATURE { nameTag = TagTnum, parameter = 1 });
            addFeat(t2, new DWRITE_FONT_FEATURE { nameTag = TagHalt, parameter = 1 });
            _typoTabularHalt = t2;
        }

        // System font fallback so rare CJK glyphs outside SinE Sans Common fall back cleanly
        Guid iidFactory2 = new("0439FC60-CA44-4994-8DEE-3A9AF7B732EC");
        nint factory2 = 0;
        var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(_dwFactory, 0);
        if (qi(_dwFactory, &iidFactory2, &factory2) >= 0 && factory2 != 0)
        {
            try
            {
                nint fb = 0;
                var getFb = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(factory2, 26);
                if (getFb(factory2, &fb) >= 0 && fb != 0)
                    _systemFallback = fb;
            }
            finally { Release(factory2); }
        }
    }

    private static nint CreateGrayscaleParamsFromBaseLocked(nint baseParams)
    {
        if (_dwFactory == 0 || baseParams == 0) return 0;

        Guid iidFactory3 = new("9A1B41C3-D3BB-466A-87FC-FE67556A3B65");
        Guid iidParams3 = new("B7924BAA-391B-412A-8C5C-E44CC2D867DC");
        nint factory3 = 0, base3 = 0;
        try
        {
            var qiFac = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(_dwFactory, 0);
            if (qiFac(_dwFactory, &iidFactory3, &factory3) < 0 || factory3 == 0) return 0;

            var qiPar = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(baseParams, 0);
            if (qiPar(baseParams, &iidParams3, &base3) < 0 || base3 == 0) return 0;

            // Match upstream SinE-Win (sine_typography.cpp): preserve system/monitor gamma, enhanced contrast,
            // and grayscale enhanced contrast, with FLAT geometry and DEFAULT rendering/grid-fit mode so
            // DirectWrite's CFF2 2D symmetric AA + Adobe stem darkening + psautohint work natively on all displays.
            float gamma = ((delegate* unmanaged[Stdcall]<nint, float>)Vtbl(base3, 3))(base3);
            float contrast = ((delegate* unmanaged[Stdcall]<nint, float>)Vtbl(base3, 4))(base3);
            float grayContrast = ((delegate* unmanaged[Stdcall]<nint, float>)Vtbl(base3, 8))(base3);
            nint grayParams = 0;
            var createCustom3 = (delegate* unmanaged[Stdcall]<nint, float, float, float, float, int, int, int, nint*, int>)Vtbl(factory3, 32);
            int hr = createCustom3(factory3, gamma, contrast, grayContrast, 0f,
                DWritePixelGeometryFlat, DWriteRenderingMode1Default, DWriteGridFitModeDefault, &grayParams);
            return hr >= 0 ? grayParams : 0;
        }
        finally
        {
            Release(base3);
            Release(factory3);
        }
    }

    private static nint CreateTextRenderingParamsLocked()
    {
        nint systemParams = 0;
        try
        {
            var createRenderingParams = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(_dwFactory, 10);
            if (createRenderingParams(_dwFactory, &systemParams) < 0 || systemParams == 0) return 0;
            nint gray = CreateGrayscaleParamsFromBaseLocked(systemParams);
            if (gray != 0) return gray;
            // Fallback to raw system params if Factory3 unavailable
            nint keep = systemParams;
            systemParams = 0;
            return keep;
        }
        finally
        {
            Release(systemParams);
        }
    }

    private static (uint AntialiasMode, nint Params) ResolveMonitorTextParamsLocked(nint hwnd)
    {
        if (hwnd == 0 || _dwFactory == 0)
            return (D2D1TextAntialiasModeGrayscale, _textRenderingParams);

        nint mon = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (mon == 0)
            return (D2D1TextAntialiasModeGrayscale, _textRenderingParams);

        if (!MonitorParamsCache.TryGetValue(mon, out var cached) || cached.Opaque == 0)
        {
            nint monParams = 0;
            var createMonParams = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(_dwFactory, 11);
            if (createMonParams(_dwFactory, mon, &monParams) < 0 || monParams == 0)
                return (D2D1TextAntialiasModeGrayscale, _textRenderingParams);
            nint monGray = CreateGrayscaleParamsFromBaseLocked(monParams);
            if (MonitorParamsCache.Count > 16)
            {
                foreach (var pair in MonitorParamsCache.Values)
                {
                    Release(pair.Opaque);
                    Release(pair.Grayscale);
                }
                MonitorParamsCache.Clear();
            }
            cached = (monParams, monGray);
            MonitorParamsCache[mon] = cached;
        }

        int smoothing = 1;
        uint smoothType = 0;
        SystemParametersInfoW(0x004A /* SPI_GETFONTSMOOTHING */, 0, ref smoothing, 0);
        SystemParametersInfoW(0x200A /* SPI_GETFONTSMOOTHINGTYPE */, 0, ref smoothType, 0);
        if (smoothing == 0)
            return (D2D1TextAntialiasModeAliased, cached.Opaque);

        // Check pixel geometry != FLAT and ClearTypeLevel > 0 (IDWriteRenderingParams: 5=GetClearTypeLevel, 6=GetPixelGeometry)
        float ctLevel = ((delegate* unmanaged[Stdcall]<nint, float>)Vtbl(cached.Opaque, 5))(cached.Opaque);
        int geom = ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(cached.Opaque, 6))(cached.Opaque);
        if (smoothType == 2 /* FE_FONTSMOOTHINGCLEARTYPE */ && geom != DWritePixelGeometryFlat && ctLevel > 0.0f)
            return (D2D1TextAntialiasModeClearType, cached.Opaque);

        return (D2D1TextAntialiasModeGrayscale, cached.Grayscale != 0 ? cached.Grayscale : _textRenderingParams);
    }

    private static void ConfigureTextRendering(nint target, uint antialiasMode = D2D1TextAntialiasModeGrayscale, nint renderingParams = 0)
    {
        ((delegate* unmanaged[Stdcall]<nint, uint, void>)Vtbl(target, 34))(target, antialiasMode);
        SetTextRenderingParams(target, renderingParams != 0 ? renderingParams : _textRenderingParams);
    }

    private static void SetTextRenderingParams(nint target, nint renderingParams) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, void>)Vtbl(target, 36))(target, renderingParams);

    private static void TryLoadBundledSinESansLocked()
    {
        string? path = FindSinESansFontPath();
        if (string.IsNullOrEmpty(path)) return;

        nint fontFile = 0, builder = 0, fontSet = 0, fontCol = 0;
        try
        {
            fixed (char* pPath = path)
            {
                var createFontFileRef = (delegate* unmanaged[Stdcall]<nint, char*, nint, nint*, int>)Vtbl(_dwFactory, 7);
                if (createFontFileRef(_dwFactory, pPath, 0, &fontFile) < 0 || fontFile == 0) return;
            }
            var createBuilder = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(_dwFactory, 43);
            if (createBuilder(_dwFactory, &builder) < 0 || builder == 0) return;
            var addFontFile = (delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(builder, 7);
            if (addFontFile(builder, fontFile) < 0) return;
            var createFontSet = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(builder, 6);
            if (createFontSet(builder, &fontSet) < 0 || fontSet == 0) return;
            var createCol = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(_dwFactory, 37);
            if (createCol(_dwFactory, fontSet, &fontCol) < 0 || fontCol == 0) return;

            // Detect actual family name inside the private collection (SinE Sans Common vs SinE Sans)
            string? resolvedFamily = null;
            if (CollectionHasFamilyLocked(fontCol, SineTypography.FamilyCommon))
                resolvedFamily = SineTypography.FamilyCommon;
            else if (CollectionHasFamilyLocked(fontCol, SineTypography.FamilyUi))
                resolvedFamily = SineTypography.FamilyUi;

            if (resolvedFamily == null) return;

            _sineFontFile = fontFile; fontFile = 0;
            _sineFontSet = fontSet; fontSet = 0;
            _sineFontCollection = fontCol; fontCol = 0;
            _uiFamily = resolvedFamily;
            _usingCustomSineCollection = true;
        }
        finally
        {
            Release(builder);
            Release(fontCol);
            Release(fontSet);
            Release(fontFile);
        }
    }

    private static bool CollectionHasFamilyLocked(nint collection, string family)
    {
        if (collection == 0) return false;
        uint idx = 0;
        int exists = 0;
        fixed (char* pFam = family)
        {
            var find = (delegate* unmanaged[Stdcall]<nint, char*, uint*, int*, int>)Vtbl(collection, 5);
            return find(collection, pFam, &idx, &exists) >= 0 && exists != 0;
        }
    }

    private static string? FindSinESansFontPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] relCandidates =
        [
            Path.Combine("assets", "sans", "SinESansCommon-VF.otf"),
            Path.Combine("assets", "sine", "sans", "SinESansCommon-VF.otf"),
        ];
        foreach (var rel in relCandidates)
        {
            string p = Path.Combine(baseDir, rel);
            if (File.Exists(p)) return p;
        }
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
        {
            foreach (var rel in relCandidates)
            {
                string p = Path.Combine(dir.FullName, rel);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    private static bool SystemHasFamilyLocked(string family)
    {
        if (_dwFactory == 0) return false;
        nint sysCol = 0;
        try
        {
            var getSysCol = (delegate* unmanaged[Stdcall]<nint, nint*, int, int>)Vtbl(_dwFactory, 3);
            if (getSysCol(_dwFactory, &sysCol, 0) < 0 || sysCol == 0) return false;
            return CollectionHasFamilyLocked(sysCol, family);
        }
        finally { Release(sysCol); }
    }

    private static bool EnsureD2DFactoryLocked()
    {
        if (!_available || _dwFactory == 0) return false;
        if (_d2dFactory == 0)
        {
            Guid iidD2D1 = new("06152247-6f50-465a-9245-118bfd3b6007");
            // MULTI_THREADED: the window picker paints on its own STA thread while the UI thread
            // already owns this factory. A single-threaded factory is not legal across threads even
            // when calls are serialized by Gate.
            if (D2D1CreateFactory(1, ref iidD2D1, 0, out _d2dFactory) < 0 || _d2dFactory == 0) return false;
        }
        if (_roundStrokeStyle == 0)
        {
            var props = new D2D1_STROKE_STYLE_PROPERTIES
            {
                startCap = 2, endCap = 2, dashCap = 2, lineJoin = 2, miterLimit = 10f
            };
            nint ss = 0;
            var createSs = (delegate* unmanaged[Stdcall]<nint, D2D1_STROKE_STYLE_PROPERTIES*, nint, uint, nint*, int>)Vtbl(_d2dFactory, 11);
            if (createSs(_d2dFactory, &props, 0, 0, &ss) >= 0) _roundStrokeStyle = ss;
        }
        if (_sharpStrokeStyle == 0)
        {
            var props = new D2D1_STROKE_STYLE_PROPERTIES
            {
                startCap = 0, // FLAT (butt)
                endCap = 0,   // FLAT (butt)
                dashCap = 0,
                lineJoin = 0, // MITER
                miterLimit = 2.5f
            };
            nint ss = 0;
            var createSs = (delegate* unmanaged[Stdcall]<nint, D2D1_STROKE_STYLE_PROPERTIES*, nint, uint, nint*, int>)Vtbl(_d2dFactory, 11);
            if (createSs(_d2dFactory, &props, 0, 0, &ss) >= 0) _sharpStrokeStyle = ss;
        }
        return true;
    }

    private static bool EnsureFrameTargetLocked()
    {
        if (!EnsureD2DFactoryLocked()) return false;
        if (_frameRt != 0) return true;

        var rtProps = new D2D1_RENDER_TARGET_PROPERTIES
        {
            type = D2D1RenderTargetTypeSoftware,
            pixelFormat = new D2D1_PIXEL_FORMAT { format = DxgiFormatB8G8R8A8Unorm, alphaMode = D2D1AlphaModeIgnore },
            dpiX = 96f,
            dpiY = 96f
        };
        nint rt = 0;
        var createDcRt = (delegate* unmanaged[Stdcall]<nint, D2D1_RENDER_TARGET_PROPERTIES*, nint*, int>)Vtbl(_d2dFactory, 16);
        if (createDcRt(_d2dFactory, &rtProps, &rt) < 0 || rt == 0) return false;
        ConfigureTextRendering(rt);
        var black = new D2D1_COLOR_F { r = 0f, g = 0f, b = 0f, a = 1f };
        var createBrush = (delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, nint, nint*, int>)Vtbl(rt, 8);
        nint b1 = 0, b2 = 0;
        if (createBrush(rt, &black, 0, &b1) < 0 || createBrush(rt, &black, 0, &b2) < 0)
        {
            Release(b1); Release(b2); Release(rt);
            return false;
        }
        _frameRt = rt;
        _frameBrush = b1;
        _frameHighlightBrush = b2;
        return true;
    }

    public static bool BeginFrame(nint memoryDc, int width, int height, float offsetX = 0f, float offsetY = 0f, nint monitorHwnd = 0)
    {
        if (_frameActive || memoryDc == 0 || width <= 0 || height <= 0) return false;
        Monitor.Enter(Gate);
        try
        {
            EnsureFactoryLocked();
            if (!EnsureFrameTargetLocked())
            {
                Monitor.Exit(Gate);
                return false;
            }

            var (aaMode, rp) = ResolveMonitorTextParamsLocked(monitorHwnd);
            _frameAntialiasMode = aaMode;
            _frameRenderingParams = rp;
            ConfigureTextRendering(_frameRt, aaMode, rp);

            var rc = new Win32.RECT { Left = 0, Top = 0, Right = width, Bottom = height };
            var bindDc = (delegate* unmanaged[Stdcall]<nint, nint, Win32.RECT*, int>)Vtbl(_frameRt, 57);
            if (bindDc(_frameRt, memoryDc, &rc) < 0)
            {
                Monitor.Exit(Gate);
                return false;
            }

            ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(_frameRt, 48))(_frameRt); // BeginDraw

            var xform = new D2D1_MATRIX_3X2_F { m11 = 1f, m22 = 1f, dx = MathF.Round(offsetX), dy = MathF.Round(offsetY) };
            ((delegate* unmanaged[Stdcall]<nint, D2D1_MATRIX_3X2_F*, void>)Vtbl(_frameRt, 30))(_frameRt, &xform);

            _frameActive = true;
            _clipDepth = 0;
            return true;
        }
        catch
        {
            Monitor.Exit(Gate);
            return false;
        }
    }

    public static void EndFrame()
    {
        if (!_frameActive) return;
        try
        {
            while (_clipDepth > 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(_frameRt, 46))(_frameRt);
                _clipDepth--;
            }
            var identity = new D2D1_MATRIX_3X2_F { m11 = 1f, m22 = 1f };
            ((delegate* unmanaged[Stdcall]<nint, D2D1_MATRIX_3X2_F*, void>)Vtbl(_frameRt, 30))(_frameRt, &identity);
            int hr = ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)Vtbl(_frameRt, 49))(_frameRt, null, null);
            if (hr < 0) ReleaseFrameTargetLocked();
            else DetachBoundDcLocked(_frameRt, ReleaseFrameTargetLocked);
        }
        finally
        {
            _frameActive = false;
            Monitor.Exit(Gate);
        }
    }

    public static void FrameClear(Color color)
    {
        if (!_frameActive) return;
        var c = ToD2D(color);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameRt, 47))(_frameRt, &c);
    }

    public static void FramePushClip(RectangleF rect)
    {
        if (!_frameActive) return;
        var rc = new D2D1_RECT_F { left = rect.Left, top = rect.Top, right = rect.Right, bottom = rect.Bottom };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, uint, void>)Vtbl(_frameRt, 45))(_frameRt, &rc, 1 /* ALIASED */);
        _clipDepth++;
    }

    public static void FramePopClip()
    {
        if (!_frameActive || _clipDepth <= 0) return;
        ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(_frameRt, 46))(_frameRt);
        _clipDepth--;
    }

    public static void FrameFillRoundRect(RectangleF r, float radius, Color col)
    {
        if (!_frameActive || r.Width <= 0.5f || r.Height <= 0.5f || col.A == 0) return;
        var c = ToD2D(col);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameBrush, 8))(_frameBrush, &c);
        if (radius <= 0.5f)
        {
            var snapped = new D2D1_RECT_F
            {
                left = MathF.Round(r.Left),
                top = MathF.Round(r.Top),
                right = MathF.Round(r.Right),
                bottom = MathF.Round(r.Bottom)
            };
            if (snapped.right <= snapped.left) snapped.right = snapped.left + 1f;
            if (snapped.bottom <= snapped.top) snapped.bottom = snapped.top + 1f;
            ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, nint, void>)Vtbl(_frameRt, 17))(_frameRt, &snapped, _frameBrush);
            return;
        }
        var rect = new D2D1_RECT_F { left = MathF.Round(r.Left), top = MathF.Round(r.Top), right = MathF.Round(r.Right), bottom = MathF.Round(r.Bottom) };
        float rad = Math.Min(radius, Math.Min(rect.right - rect.left, rect.bottom - rect.top) * 0.5f);
        var rr = new D2D1_ROUNDED_RECT { rect = rect, radiusX = rad, radiusY = rad };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ROUNDED_RECT*, nint, void>)Vtbl(_frameRt, 19))(_frameRt, &rr, _frameBrush);
    }

    public static void FrameStrokeRoundRect(RectangleF r, float radius, Color col, float width)
    {
        if (!_frameActive || r.Width <= 0.5f || r.Height <= 0.5f || col.A == 0) return;
        float w = Math.Max(1f, MathF.Round(width));
        float half = w * 0.5f;
        float x0 = MathF.Round(r.Left) + half;
        float y0 = MathF.Round(r.Top) + half;
        float x1 = MathF.Round(r.Right) - half;
        float y1 = MathF.Round(r.Bottom) - half;
        if (x1 <= x0 || y1 <= y0) return;

        var c = ToD2D(col);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameBrush, 8))(_frameBrush, &c);
        var rect = new D2D1_RECT_F { left = x0, top = y0, right = x1, bottom = y1 };
        if (radius <= 0.5f)
        {
            ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, nint, float, nint, void>)Vtbl(_frameRt, 16))(_frameRt, &rect, _frameBrush, w, 0);
            return;
        }
        float rad = Math.Min(Math.Max(0f, radius - half), Math.Min(x1 - x0, y1 - y0) * 0.5f);
        var rr = new D2D1_ROUNDED_RECT { rect = rect, radiusX = rad, radiusY = rad };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ROUNDED_RECT*, nint, float, nint, void>)Vtbl(_frameRt, 18))(_frameRt, &rr, _frameBrush, w, 0);
    }

    public static void FrameDrawLine(float x1, float y1, float x2, float y2, Color col, float width, bool roundCaps = false)
    {
        if (!_frameActive || col.A == 0) return;
        float w = Math.Max(1f, width);
        if (!roundCaps && w <= 1.05f)
        {
            if (MathF.Abs(y1 - y2) < 0.01f) { float sy = MathF.Round(y1) + 0.5f; y1 = y2 = sy; x1 = MathF.Round(x1); x2 = MathF.Round(x2); }
            else if (MathF.Abs(x1 - x2) < 0.01f) { float sx = MathF.Round(x1) + 0.5f; x1 = x2 = sx; y1 = MathF.Round(y1); y2 = MathF.Round(y2); }
        }
        var c = ToD2D(col);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameBrush, 8))(_frameBrush, &c);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, D2D1_POINT_2F, nint, float, nint, void>)Vtbl(_frameRt, 15))(
            _frameRt, new D2D1_POINT_2F { x = x1, y = y1 }, new D2D1_POINT_2F { x = x2, y = y2 },
            _frameBrush, w, roundCaps ? _roundStrokeStyle : _sharpStrokeStyle);
    }

    public static void FrameFillCircle(float cx, float cy, float r, Color col)
    {
        if (!_frameActive || col.A == 0 || r <= 0.2f) return;
        var c = ToD2D(col);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameBrush, 8))(_frameBrush, &c);
        var el = new D2D1_ELLIPSE { point = new D2D1_POINT_2F { x = cx, y = cy }, radiusX = r, radiusY = r };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ELLIPSE*, nint, void>)Vtbl(_frameRt, 21))(_frameRt, &el, _frameBrush);
    }

    public static void FrameStrokeCircle(float cx, float cy, float r, Color col, float width)
    {
        if (!_frameActive || col.A == 0 || r <= 0.2f) return;
        var c = ToD2D(col);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameBrush, 8))(_frameBrush, &c);
        var el = new D2D1_ELLIPSE { point = new D2D1_POINT_2F { x = cx, y = cy }, radiusX = r, radiusY = r };
        ((delegate* unmanaged[Stdcall]<nint, D2D1_ELLIPSE*, nint, float, nint, void>)Vtbl(_frameRt, 20))(_frameRt, &el, _frameBrush, Math.Max(1f, width), 0);
    }

    /// <summary>
    /// Renders a SinE-Icons v2.0.0 vector master directly on the active Direct2D render target
    /// with flat/butt caps, miter joins (2.5), and quantized stroke width + orthogonal stem snapping.
    /// </summary>
    public static void FrameDrawSineIcon(int primStart, int primCount, int optSize, float ox, float oy, float scale, Color col)
    {
        if (!_frameActive || _d2dFactory == 0 || col.A == 0) return;

        var c = ToD2D(col);
        ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameBrush, 8))(_frameBrush, &c);

        float baseMasterSw = optSize switch { 12 => 1.0f, 16 => 1.0f, 20 => 1.35f, _ => 1.5f };

        for (int p = 0; p < primCount; p++)
        {
            var prim = SineIconData.Prims[primStart + p];
            if (prim.IsCircle)
            {
                var el = new D2D1_ELLIPSE
                {
                    point = new D2D1_POINT_2F { x = ox + prim.A * scale, y = oy + prim.B * scale },
                    radiusX = prim.C * scale,
                    radiusY = prim.C * scale
                };
                if (prim.IsFill)
                    ((delegate* unmanaged[Stdcall]<nint, D2D1_ELLIPSE*, nint, void>)Vtbl(_frameRt, 21))(_frameRt, &el, _frameBrush);
                if (prim.IsStroke)
                {
                    float sw = MathF.Max(1f, prim.StrokeWidth * scale);
                    ((delegate* unmanaged[Stdcall]<nint, D2D1_ELLIPSE*, nint, float, nint, void>)Vtbl(_frameRt, 20))(_frameRt, &el, _frameBrush, sw, _sharpStrokeStyle);
                }
                continue;
            }

            // Quantize base orthogonal stroke to integer physical px for crisp stems; preserve optical curve boost
            float swPx = prim.IsStroke ? MathF.Max(1f, prim.StrokeWidth * scale) : 0f;
            bool isBaseStroke = prim.IsStroke && MathF.Abs(prim.StrokeWidth - baseMasterSw) < 0.03f;
            int stemPx = isBaseStroke ? Math.Max(1, (int)MathF.Round(swPx)) : 0;
            if (isBaseStroke) swPx = stemPx;
            float phase = (stemPx & 1) == 1 ? 0.5f : 0f;

            float MapX(float u, bool snap) => snap && isBaseStroke ? (MathF.Round(ox + u * scale - phase) + phase) : (ox + u * scale);
            float MapY(float v, bool snap) => snap && isBaseStroke ? (MathF.Round(oy + v * scale - phase) + phase) : (oy + v * scale);

            nint geom = 0, sink = 0;
            try
            {
                var createPath = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(_d2dFactory, 10);
                if (createPath(_d2dFactory, &geom) < 0 || geom == 0) continue;
                var openSink = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(geom, 17);
                if (openSink(geom, &sink) < 0 || sink == 0) continue;

                var beginFig = (delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, uint, void>)Vtbl(sink, 5);
                var endFig = (delegate* unmanaged[Stdcall]<nint, uint, void>)Vtbl(sink, 8);
                var closeSink = (delegate* unmanaged[Stdcall]<nint, int>)Vtbl(sink, 9);
                var addLine = (delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, void>)Vtbl(sink, 10);
                var addBezier = (delegate* unmanaged[Stdcall]<nint, D2D1_BEZIER_SEGMENT*, void>)Vtbl(sink, 11);
                var addQuad = (delegate* unmanaged[Stdcall]<nint, D2D1_QUADRATIC_BEZIER_SEGMENT*, void>)Vtbl(sink, 12);
                var addArc = (delegate* unmanaged[Stdcall]<nint, D2D1_ARC_SEGMENT*, void>)Vtbl(sink, 14);

                bool figureOpen = false;
                uint figBegin = prim.IsFill ? 0u /* FILLED */ : 1u /* HOLLOW */;
                int argIdx = prim.ArgStart;
                float cx = 0f, cy = 0f, sx = 0f, sy = 0f;

                // Determine if path is purely axis-aligned (only M/H/V/Z) for razor-sharp snapping
                bool orthoOnly = isBaseStroke;
                if (orthoOnly)
                {
                    for (int ci = 0; ci < prim.CmdCount; ci++)
                    {
                        byte cop = SineIconData.CmdOps[prim.CmdStart + ci];
                        if (cop is 2 or 5 or 6 or 7) { orthoOnly = false; break; }
                    }
                }

                for (int ci = 0; ci < prim.CmdCount; ci++)
                {
                    byte op = SineIconData.CmdOps[prim.CmdStart + ci];
                    switch (op)
                    {
                        case 1: // M
                        {
                            if (figureOpen) { endFig(sink, 0 /* OPEN */); figureOpen = false; }
                            sx = cx = SineIconData.CmdArgs[argIdx++];
                            sy = cy = SineIconData.CmdArgs[argIdx++];
                            beginFig(sink, new D2D1_POINT_2F { x = MapX(cx, orthoOnly), y = MapY(cy, orthoOnly) }, figBegin);
                            figureOpen = true;
                            break;
                        }
                        case 2: // L
                        {
                            cx = SineIconData.CmdArgs[argIdx++];
                            cy = SineIconData.CmdArgs[argIdx++];
                            addLine(sink, new D2D1_POINT_2F { x = MapX(cx, orthoOnly), y = MapY(cy, orthoOnly) });
                            break;
                        }
                        case 3: // H
                        {
                            cx = SineIconData.CmdArgs[argIdx++];
                            addLine(sink, new D2D1_POINT_2F { x = MapX(cx, orthoOnly), y = MapY(cy, orthoOnly) });
                            break;
                        }
                        case 4: // V
                        {
                            cy = SineIconData.CmdArgs[argIdx++];
                            addLine(sink, new D2D1_POINT_2F { x = MapX(cx, orthoOnly), y = MapY(cy, orthoOnly) });
                            break;
                        }
                        case 5: // C
                        {
                            float x1 = SineIconData.CmdArgs[argIdx++], y1 = SineIconData.CmdArgs[argIdx++];
                            float x2 = SineIconData.CmdArgs[argIdx++], y2 = SineIconData.CmdArgs[argIdx++];
                            cx = SineIconData.CmdArgs[argIdx++]; cy = SineIconData.CmdArgs[argIdx++];
                            var seg = new D2D1_BEZIER_SEGMENT
                            {
                                point1 = new D2D1_POINT_2F { x = ox + x1 * scale, y = oy + y1 * scale },
                                point2 = new D2D1_POINT_2F { x = ox + x2 * scale, y = oy + y2 * scale },
                                point3 = new D2D1_POINT_2F { x = ox + cx * scale, y = oy + cy * scale }
                            };
                            addBezier(sink, &seg);
                            break;
                        }
                        case 6: // Q
                        {
                            float qx = SineIconData.CmdArgs[argIdx++], qy = SineIconData.CmdArgs[argIdx++];
                            cx = SineIconData.CmdArgs[argIdx++]; cy = SineIconData.CmdArgs[argIdx++];
                            var seg = new D2D1_QUADRATIC_BEZIER_SEGMENT
                            {
                                point1 = new D2D1_POINT_2F { x = ox + qx * scale, y = oy + qy * scale },
                                point2 = new D2D1_POINT_2F { x = ox + cx * scale, y = oy + cy * scale }
                            };
                            addQuad(sink, &seg);
                            break;
                        }
                        case 7: // A (rx ry xRot largeArc sweep x y)
                        {
                            float rx = SineIconData.CmdArgs[argIdx++], ry = SineIconData.CmdArgs[argIdx++];
                            float rot = SineIconData.CmdArgs[argIdx++];
                            float largeArc = SineIconData.CmdArgs[argIdx++];
                            float sweep = SineIconData.CmdArgs[argIdx++];
                            cx = SineIconData.CmdArgs[argIdx++]; cy = SineIconData.CmdArgs[argIdx++];
                            var arc = new D2D1_ARC_SEGMENT
                            {
                                point = new D2D1_POINT_2F { x = ox + cx * scale, y = oy + cy * scale },
                                size = new D2D1_SIZE_F { width = rx * scale, height = ry * scale },
                                rotationAngle = rot,
                                sweepDirection = sweep > 0.5f ? 1u /* CW */ : 0u /* CCW */,
                                arcSize = largeArc > 0.5f ? 1u /* LARGE */ : 0u /* SMALL */
                            };
                            addArc(sink, &arc);
                            break;
                        }
                        case 8: // Z
                        {
                            if (figureOpen) { endFig(sink, 1 /* CLOSED */); figureOpen = false; }
                            cx = sx; cy = sy;
                            break;
                        }
                    }
                }
                if (figureOpen) endFig(sink, 0 /* OPEN */);
                if (closeSink(sink) < 0) continue;

                if (prim.IsFill)
                    ((delegate* unmanaged[Stdcall]<nint, nint, nint, nint, void>)Vtbl(_frameRt, 23))(_frameRt, geom, _frameBrush, 0);
                if (prim.IsStroke)
                    ((delegate* unmanaged[Stdcall]<nint, nint, nint, float, nint, void>)Vtbl(_frameRt, 22))(_frameRt, geom, _frameBrush, swPx, _sharpStrokeStyle);
            }
            finally
            {
                Release(sink);
                Release(geom);
            }
        }
    }

    public static void FrameDrawBitmap(Bitmap bmp, RectangleF dst)
    {
        if (!_frameActive || bmp == null || bmp.IsDisposed || dst.Width <= 0.5f || dst.Height <= 0.5f) return;
        FrameDrawPbgraMemory(bmp.Bits, bmp.Width, bmp.Height, bmp.Stride, dst);
    }

    public static void FrameDrawPbgraPixels(byte[] pixels, int width, int height, RectangleF dst)
    {
        if (!_frameActive || pixels == null || width <= 0 || height <= 0 || pixels.Length < width * height * 4 ||
            dst.Width <= 0.5f || dst.Height <= 0.5f) return;
        fixed (byte* p = pixels)
            FrameDrawPbgraMemory((nint)p, width, height, width * 4, dst);
    }

    private static void FrameDrawPbgraMemory(nint bits, int width, int height, int stride, RectangleF dst)
    {
        if (!_frameActive || bits == 0 || width <= 0 || height <= 0) return;
        nint d2dBmp = 0;
        try
        {
            var props = new D2D1_BITMAP_PROPERTIES
            {
                pixelFormat = new D2D1_PIXEL_FORMAT { format = DxgiFormatB8G8R8A8Unorm, alphaMode = D2D1AlphaModePremultiplied },
                dpiX = 96f,
                dpiY = 96f
            };
            var sz = new D2D1_SIZE_U { width = (uint)width, height = (uint)height };
            var createBmp = (delegate* unmanaged[Stdcall]<nint, D2D1_SIZE_U, nint, uint, D2D1_BITMAP_PROPERTIES*, nint*, int>)Vtbl(_frameRt, 4);
            if (createBmp(_frameRt, sz, bits, (uint)stride, &props, &d2dBmp) >= 0 && d2dBmp != 0)
            {
                var d = new D2D1_RECT_F { left = dst.Left, top = dst.Top, right = dst.Right, bottom = dst.Bottom };
                var drawBmp = (delegate* unmanaged[Stdcall]<nint, nint, D2D1_RECT_F*, float, uint, D2D1_RECT_F*, void>)Vtbl(_frameRt, 26);
                drawBmp(_frameRt, d2dBmp, &d, 1f, 1 /* LINEAR */, null);
            }
        }
        finally { Release(d2dBmp); }
    }

    // ─── SinE-Sans 7-Role Typography API ───

    public static SizeF MeasureRole(
        string text,
        SineTextRole role,
        float dpiScale,
        bool strong = false,
        bool dark = false,
        float maxWidthDip = 4000f,
        bool multiline = false,
        float textScale = 1f)
    {
        if (string.IsNullOrEmpty(text)) return SizeF.Empty;
        float sc = dpiScale > 0.25f ? dpiScale : 1f;
        var spec = SineTypography.SpecFor(role);
        float sizePx = spec.SizeDip * textScale * sc;
        int weight = spec.ResolveWeight(strong, dark);
        float lineHPx = spec.ResolveLineHeightDip(sc, multiline, textScale) * sc;
        float maxWPx = MathF.Max(1f, MathF.Round(maxWidthDip * sc));

        lock (Gate)
        {
            EnsureFactoryLocked();
            if (!_available) return SizeF.Empty;
            nint fmt = GetOrCreateFormatLocked(0, sizePx, weight, StringAlignment.Near, StringAlignment.Near, !multiline, false, lineHPx);
            if (fmt == 0) return SizeF.Empty;
            nint layout = CreateStyledLayoutLocked(text, fmt, maxWPx, 100000f, weight, isUiFont: true);
            if (layout == 0) return SizeF.Empty;
            try
            {
                DWRITE_TEXT_METRICS m = default;
                var getMetrics = (delegate* unmanaged[Stdcall]<nint, DWRITE_TEXT_METRICS*, int>)Vtbl(layout, 60);
                if (getMetrics(layout, &m) < 0) return SizeF.Empty;
                return new SizeF(Math.Max(m.width, m.widthIncludingTrailingWhitespace) / sc, m.height / sc);
            }
            finally { Release(layout); }
        }
    }

    public static bool DrawRole(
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
        if (string.IsNullOrEmpty(text) || rectPx.Width <= 1f || rectPx.Height <= 1f || color.A == 0) return true;
        float sc = dpiScale > 0.25f ? dpiScale : 1f;
        var spec = SineTypography.SpecFor(role);
        float sizePx = spec.SizeDip * textScale * sc;
        int weight = spec.ResolveWeight(strong, dark);
        float lineHPx = spec.ResolveLineHeightDip(sc, multiline, textScale) * sc;

        if (_frameActive)
            return DrawRoleIntoActiveFrame(text, rectPx, sizePx, weight, lineHPx, color, hAlign, vAlign, !multiline, ellipsis);
        return DrawScratchFallback(g, text, null, rectPx, sizePx, color, color, weight, weight, hAlign, vAlign,
            mono: false, icon: false, singleLine: !multiline, ellipsis: ellipsis, lineHeightPx: lineHPx);
    }

    private static bool DrawRoleIntoActiveFrame(
        string text,
        RectangleF rectPx,
        float sizePx,
        int weight,
        float lineHPx,
        Color color,
        StringAlignment hAlign,
        StringAlignment vAlign,
        bool singleLine,
        bool ellipsis)
    {
        nint fmt = GetOrCreateFormatLocked(0, sizePx, weight, hAlign, StringAlignment.Near, singleLine, ellipsis, lineHPx);
        if (fmt == 0) return false;

        float layoutW = MathF.Max(1f, MathF.Round(rectPx.Width));
        float layoutH = MathF.Max(1f, MathF.Round(rectPx.Height));
        nint layout = CreateStyledLayoutLocked(text, fmt, layoutW, singleLine ? layoutH : 100000f, weight, isUiFont: true);
        if (layout == 0) return false;

        try
        {
            var c1 = ToD2D(color);
            ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameBrush, 8))(_frameBrush, &c1);

            float drawY = MathF.Round(rectPx.Y);
            if (vAlign == StringAlignment.Center)
            {
                drawY = ComputeCenteredOriginY(layout, rectPx, sizePx, lineHPx);
            }
            else if (vAlign == StringAlignment.Far)
            {
                DWRITE_TEXT_METRICS tm = default;
                if (((delegate* unmanaged[Stdcall]<nint, DWRITE_TEXT_METRICS*, int>)Vtbl(layout, 60))(layout, &tm) >= 0)
                    drawY = MathF.Round(rectPx.Bottom - tm.height);
            }

            DrawTextLayout(_frameRt, layout, _frameBrush, new PointF(MathF.Round(rectPx.X), drawY), icon: false);
            return true;
        }
        finally { Release(layout); }
    }

    private static float ComputeCenteredOriginY(nint layout, RectangleF rectPx, float sizePx, float lineHPx)
    {
        DWRITE_TEXT_METRICS tm = default;
        if (((delegate* unmanaged[Stdcall]<nint, DWRITE_TEXT_METRICS*, int>)Vtbl(layout, 60))(layout, &tm) < 0)
            return MathF.Round(rectPx.Y);

        float mid = (MathF.Round(rectPx.Top) + MathF.Round(rectPx.Bottom)) * 0.5f;
        if (tm.lineCount <= 1)
        {
            float baseline = sizePx * SineAscentRatio + (lineHPx - sizePx * (SineAscentRatio + SineDescentRatio)) * 0.5f;
            DWRITE_LINE_METRICS line0 = default;
            uint actualLines = 0;
            var getLineMetrics = (delegate* unmanaged[Stdcall]<nint, DWRITE_LINE_METRICS*, uint, uint*, int>)Vtbl(layout, 59);
            if (getLineMetrics(layout, &line0, 1, &actualLines) >= 0 && actualLines > 0 && line0.baseline > 0f)
                baseline = line0.baseline;
            float capPx = sizePx * SineCapHeightRatio;
            float offset = MathF.Round(baseline) - capPx * 0.5f;
            return MathF.Round(mid - offset);
        }
        return MathF.Round(mid - tm.height * 0.5f);
    }

    // ─── General Text Layout & Drawing (Backward-compatible + SinE Sans powered) ───

    private static nint GetOrCreateFormatLocked(
        byte kind,
        float fontSizePx,
        int weight,
        StringAlignment hAlign,
        StringAlignment vAlign,
        bool singleLine,
        bool ellipsis,
        float lineHeightPx)
    {
        float fontSize = Math.Max(1f, fontSizePx);
        byte ha = hAlign switch { StringAlignment.Far => (byte)1, StringAlignment.Center => (byte)2, _ => (byte)0 };
        byte va = vAlign switch { StringAlignment.Far => (byte)1, StringAlignment.Center => (byte)2, _ => (byte)0 };
        int lh10 = lineHeightPx > 0.5f ? (int)MathF.Round(lineHeightPx * 10f) : 0;

        var key = new FormatKey(kind, fontSize, weight, ha, va, singleLine, ellipsis, lh10);
        if (FormatCache.TryGetValue(key, out nint cached) && cached != 0)
            return cached;

        if (FormatCache.Count > 384)
        {
            foreach (var f in FormatCache.Values) Release(f);
            FormatCache.Clear();
        }

        string family = kind switch { 2 => _iconFamily, 1 => _monoFamily, _ => _uiFamily };
        nint collection = kind == 0 && _usingCustomSineCollection ? _sineFontCollection : 0;

        nint fmt = 0;
        fixed (char* pFam = family)
        fixed (char* pLoc = "zh-CN")
        {
            // Match upstream SinE-Win (sine_typography.cpp): always create via IDWriteFactory::CreateTextFormat
            // (slot 15) on the WSS private collection, then drive exact continuous wght via IDWriteTextLayout4::SetFontAxisValues.
            var createFmt = (delegate* unmanaged[Stdcall]<nint, char*, nint, int, int, int, float, char*, nint*, int>)Vtbl(_dwFactory, 15);
            if (createFmt(_dwFactory, pFam, collection, weight, 0, 5, fontSize, pLoc, &fmt) < 0 || fmt == 0) return 0;
        }

        // Attach system font fallback on private SinE Sans Common collection
        if (kind == 0 && _usingCustomSineCollection && _systemFallback != 0)
        {
            Guid iidFmt1 = new("5F174B49-0D8B-4CFB-8BCA-F1CCE9D06C67");
            nint fmt1 = 0;
            var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(fmt, 0);
            if (qi(fmt, &iidFmt1, &fmt1) >= 0 && fmt1 != 0)
            {
                try { ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(fmt1, 34))(fmt1, _systemFallback); }
                finally { Release(fmt1); }
            }
        }

        ((delegate* unmanaged[Stdcall]<nint, int, int>)Vtbl(fmt, 3))(fmt, ha);
        ((delegate* unmanaged[Stdcall]<nint, int, int>)Vtbl(fmt, 4))(fmt, va);
        ((delegate* unmanaged[Stdcall]<nint, int, int>)Vtbl(fmt, 5))(fmt, singleLine ? 1 /* NO_WRAP */ : 2 /* EMERGENCY_BREAK */);

        if (lineHeightPx > 0.5f)
        {
            float ascent = fontSize * SineAscentRatio;
            float descent = fontSize * SineDescentRatio;
            float baseline = MathF.Round(ascent + (lineHeightPx - ascent - descent) * 0.5f);
            ((delegate* unmanaged[Stdcall]<nint, int, float, float, int>)Vtbl(fmt, 10))(fmt, 1 /* UNIFORM */, lineHeightPx, baseline);
        }

        if (singleLine && ellipsis)
        {
            nint sign = 0;
            var createSign = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(_dwFactory, 20);
            if (createSign(_dwFactory, fmt, &sign) >= 0 && sign != 0)
            {
                var trim = new DWRITE_TRIMMING { granularity = 1, delimiter = 0, delimiterCount = 0 };
                ((delegate* unmanaged[Stdcall]<nint, DWRITE_TRIMMING*, nint, int>)Vtbl(fmt, 9))(fmt, &trim, sign);
                Release(sign);
            }
        }

        FormatCache[key] = fmt;
        return fmt;
    }

    private static nint CreateStyledLayoutLocked(string text, nint fmt, float maxW, float maxH, int weight, bool isUiFont)
    {
        nint layout = 0;
        fixed (char* pTxt = text)
        {
            var createLayout = (delegate* unmanaged[Stdcall]<nint, char*, uint, nint, float, float, nint*, int>)Vtbl(_dwFactory, 18);
            if (createLayout(_dwFactory, pTxt, (uint)text.Length, fmt, maxW, maxH, &layout) < 0 || layout == 0)
                return 0;
        }

        if (text.Length > 0 && isUiFont)
        {
            var setTypo = (delegate* unmanaged[Stdcall]<nint, nint, DWRITE_TEXT_RANGE, int>)Vtbl(layout, 40);
            var fullRange = new DWRITE_TEXT_RANGE { startPosition = 0, length = (uint)text.Length };
            if (_typoTabular != 0)
                setTypo(layout, _typoTabular, fullRange);

            if (_usingCustomSineCollection && _typoTabularHalt != 0)
            {
                int i = 0;
                while (i < text.Length)
                {
                    if (SineTypography.IsCjkMiddleDot(text[i]))
                    {
                        int start = i;
                        while (i < text.Length && SineTypography.IsCjkMiddleDot(text[i])) i++;
                        setTypo(layout, _typoTabularHalt, new DWRITE_TEXT_RANGE { startPosition = (uint)start, length = (uint)(i - start) });
                    }
                    else i++;
                }
            }

            if (_usingCustomSineCollection)
            {
                Guid iidLayout4 = new("05A9BF42-223F-4441-B5FB-8263685F55E9");
                nint layout4 = 0;
                var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(layout, 0);
                if (qi(layout, &iidLayout4, &layout4) >= 0 && layout4 != 0)
                {
                    try
                    {
                        var axis = new DWRITE_FONT_AXIS_VALUE { axisTag = TagWght, value = Math.Clamp(weight, 250f, 900f) };
                        var setAxis = (delegate* unmanaged[Stdcall]<nint, DWRITE_FONT_AXIS_VALUE*, uint, DWRITE_TEXT_RANGE, int>)Vtbl(layout4, 84);
                        setAxis(layout4, &axis, 1, fullRange);
                    }
                    finally { Release(layout4); }
                }
            }
        }
        return layout;
    }

    public static SizeF MeasureText(
        string text,
        float px,
        UiFontWeight weight = UiFontWeight.Regular,
        bool mono = false,
        float maxWidth = 4000f,
        bool singleLine = true,
        float lineHeightFactor = 0f)
    {
        if (string.IsNullOrEmpty(text)) return SizeF.Empty;
        byte kind = mono ? (byte)1 : (byte)0;
        float lineHPx = !singleLine ? px * (lineHeightFactor > 0.1f ? lineHeightFactor : 1.46f) : 0f;
        lock (Gate)
        {
            EnsureFactoryLocked();
            if (!_available) return SizeF.Empty;

            nint fmt = GetOrCreateFormatLocked(kind, px, (int)weight, StringAlignment.Near, StringAlignment.Near, singleLine, false, lineHPx);
            if (fmt == 0) return SizeF.Empty;

            nint layout = CreateStyledLayoutLocked(text, fmt, Math.Max(1f, maxWidth), 10000f, (int)weight, isUiFont: !mono);
            if (layout == 0) return SizeF.Empty;
            try
            {
                DWRITE_TEXT_METRICS m = default;
                var getMetrics = (delegate* unmanaged[Stdcall]<nint, DWRITE_TEXT_METRICS*, int>)Vtbl(layout, 60);
                if (getMetrics(layout, &m) < 0) return SizeF.Empty;
                return new SizeF(Math.Max(m.width, m.widthIncludingTrailingWhitespace), m.height);
            }
            finally { Release(layout); }
        }
    }

    public static bool DrawText(
        Graphics g,
        string text,
        RectangleF rect,
        float px,
        Color color,
        UiFontWeight weight = UiFontWeight.Regular,
        StringAlignment hAlign = StringAlignment.Near,
        StringAlignment vAlign = StringAlignment.Center,
        bool mono = false,
        bool icon = false,
        bool singleLine = true,
        bool ellipsis = true,
        float lineHeightFactor = 0f)
    {
        if (string.IsNullOrEmpty(text) || rect.Width <= 1f || rect.Height <= 1f || color.A == 0) return true;
        int resolvedW = !mono && !icon && NativeTheme.IsDark
            ? Math.Max(SineTypography.DarkSurfaceMinWeight, (int)weight + SineTypography.DarkSurfaceWeightDelta)
            : (int)weight;
        float lineHPx = !singleLine ? px * (lineHeightFactor > 0.1f ? lineHeightFactor : 1.46f) : 0f;
        if (_frameActive)
            return DrawIntoActiveFrame(text, null, rect, px, color, color, resolvedW, resolvedW, hAlign, vAlign, mono, icon, singleLine, ellipsis, lineHPx);
        return DrawScratchFallback(g, text, null, rect, px, color, color, resolvedW, resolvedW, hAlign, vAlign, mono, icon, singleLine, ellipsis, lineHPx);
    }

    public static bool DrawHighlightedText(
        Graphics g,
        string text,
        IReadOnlyList<int> matchIndices,
        RectangleF rect,
        float px,
        Color normalColor,
        Color highlightColor,
        UiFontWeight normalWeight = UiFontWeight.Regular,
        UiFontWeight highlightWeight = UiFontWeight.SemiBold)
    {
        if (string.IsNullOrEmpty(text) || rect.Width <= 1f || rect.Height <= 1f) return true;
        int wNorm = NativeTheme.IsDark ? Math.Max(SineTypography.DarkSurfaceMinWeight, (int)normalWeight + SineTypography.DarkSurfaceWeightDelta) : (int)normalWeight;
        int wHi = NativeTheme.IsDark ? Math.Max(SineTypography.DarkSurfaceMinWeight, (int)highlightWeight + SineTypography.DarkSurfaceWeightDelta) : (int)highlightWeight;
        if (_frameActive)
            return DrawIntoActiveFrame(text, matchIndices, rect, px, normalColor, highlightColor, wNorm, wHi,
                StringAlignment.Near, StringAlignment.Center, false, false, true, true, 0f);
        return DrawScratchFallback(g, text, matchIndices, rect, px, normalColor, highlightColor, wNorm, wHi,
            StringAlignment.Near, StringAlignment.Center, false, false, true, true, 0f);
    }

    private static bool DrawIntoActiveFrame(
        string text,
        IReadOnlyList<int>? matchIndices,
        RectangleF rect,
        float px,
        Color normalColor,
        Color highlightColor,
        int normalWeight,
        int highlightWeight,
        StringAlignment hAlign,
        StringAlignment vAlign,
        bool mono,
        bool icon,
        bool singleLine,
        bool ellipsis,
        float lineHeightPx)
    {
        byte kind = icon ? (byte)2 : mono ? (byte)1 : (byte)0;
        nint fmt = GetOrCreateFormatLocked(kind, px, normalWeight, hAlign, vAlign, singleLine, ellipsis, lineHeightPx);
        if (fmt == 0) return false;

        nint layout = CreateStyledLayoutLocked(text, fmt, Math.Max(1f, rect.Width), Math.Max(1f, rect.Height), normalWeight, isUiFont: kind == 0);
        if (layout == 0) return false;
        try
        {
            var c1 = ToD2D(normalColor);
            var setColor = (delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_frameBrush, 8);
            setColor(_frameBrush, &c1);

            if (matchIndices is { Count: > 0 })
            {
                var c2 = ToD2D(highlightColor);
                setColor(_frameHighlightBrush, &c2);
                ApplyHighlightRanges(layout, text.Length, matchIndices, highlightWeight, _frameHighlightBrush);
            }

            DrawTextLayout(_frameRt, layout, _frameBrush, new PointF(MathF.Round(rect.X), MathF.Round(rect.Y)), icon);
            return true;
        }
        finally { Release(layout); }
    }

    private static void DrawTextLayout(nint target, nint layout, nint brush, PointF origin, bool icon)
    {
        if (icon) SetTextRenderingParams(target, 0);
        var drawLayout = (delegate* unmanaged[Stdcall]<nint, D2D1_POINT_2F, nint, nint, uint, void>)Vtbl(target, 28);
        drawLayout(target, new D2D1_POINT_2F { x = origin.X, y = origin.Y },
            layout, brush, D2D1DrawTextOptionsEnableColorFont);
        if (icon) SetTextRenderingParams(target, target == _frameRt && _frameRenderingParams != 0 ? _frameRenderingParams : _textRenderingParams);
    }

    private static void ApplyHighlightRanges(nint layout, int textLen, IReadOnlyList<int> matchIndices, int weight, nint brush)
    {
        var setWeight = (delegate* unmanaged[Stdcall]<nint, int, DWRITE_TEXT_RANGE, int>)Vtbl(layout, 32);
        var setEffect = (delegate* unmanaged[Stdcall]<nint, nint, DWRITE_TEXT_RANGE, int>)Vtbl(layout, 38);

        nint layout4 = 0;
        if (_usingCustomSineCollection)
        {
            Guid iidLayout4 = new("05A9BF42-223F-4441-B5FB-8263685F55E9");
            var qi = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(layout, 0);
            if (qi(layout, &iidLayout4, &layout4) < 0) layout4 = 0;
        }
        try
        {
            var axis = new DWRITE_FONT_AXIS_VALUE { axisTag = TagWght, value = Math.Clamp(weight, 250f, 900f) };
            var setAxis = layout4 != 0
                ? (delegate* unmanaged[Stdcall]<nint, DWRITE_FONT_AXIS_VALUE*, uint, DWRITE_TEXT_RANGE, int>)Vtbl(layout4, 84)
                : null;

            var sorted = matchIndices.Where(idx => idx >= 0 && idx < textLen).Distinct().OrderBy(idx => idx).ToArray();
            int i = 0;
            while (i < sorted.Length)
            {
                int start = sorted[i];
                int end = start + 1;
                while (i + 1 < sorted.Length && sorted[i + 1] == end) { i++; end++; }
                var range = new DWRITE_TEXT_RANGE { startPosition = (uint)start, length = (uint)(end - start) };
                if (setAxis != null) setAxis(layout4, &axis, 1, range);
                else setWeight(layout, weight, range);
                setEffect(layout, brush, range);
                i++;
            }
        }
        finally { Release(layout4); }
    }

    private static bool EnsureScratchD2DLocked(int needW, int needH)
    {
        if (!EnsureD2DFactoryLocked()) return false;
        if (_scratchRt == 0)
        {
            var rtProps = new D2D1_RENDER_TARGET_PROPERTIES
            {
                type = D2D1RenderTargetTypeSoftware,
                pixelFormat = new D2D1_PIXEL_FORMAT { format = DxgiFormatB8G8R8A8Unorm, alphaMode = D2D1AlphaModePremultiplied },
                dpiX = 96f,
                dpiY = 96f
            };
            nint rt = 0;
            var createDcRt = (delegate* unmanaged[Stdcall]<nint, D2D1_RENDER_TARGET_PROPERTIES*, nint*, int>)Vtbl(_d2dFactory, 16);
            if (createDcRt(_d2dFactory, &rtProps, &rt) < 0 || rt == 0) return false;
            _scratchRt = rt;
            ConfigureTextRendering(_scratchRt);

            var black = new D2D1_COLOR_F { r = 0f, g = 0f, b = 0f, a = 1f };
            var createBrush = (delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, nint, nint*, int>)Vtbl(_scratchRt, 8);
            nint b1 = 0, b2 = 0;
            if (createBrush(_scratchRt, &black, 0, &b1) < 0 || createBrush(_scratchRt, &black, 0, &b2) < 0)
            {
                Release(b1); Release(b2);
                return false;
            }
            _scratchBrushPrimary = b1;
            _scratchBrushHighlight = b2;
        }

        if (_scratchBmp == null || _scratchBmp.IsDisposed || _scratchW < needW || _scratchH < needH)
        {
            int allocW = Math.Max(256, Math.Max(_scratchW, ((needW + 63) / 64) * 64));
            int allocH = Math.Max(64, Math.Max(_scratchH, ((needH + 31) / 32) * 32));
            FreeScratchDibLocked();
            _scratchBmp = new Bitmap(allocW, allocH);
            _scratchW = allocW;
            _scratchH = allocH;
        }
        return true;
    }

    private static bool DrawScratchFallback(
        Graphics g,
        string text,
        IReadOnlyList<int>? matchIndices,
        RectangleF rect,
        float px,
        Color normalColor,
        Color highlightColor,
        int normalWeight,
        int highlightWeight,
        StringAlignment hAlign,
        StringAlignment vAlign,
        bool mono,
        bool icon,
        bool singleLine,
        bool ellipsis,
        float lineHeightPx)
    {
        RectangleF vis = rect;
        try
        {
            var clip = g.ClipBounds;
            if (!clip.IsEmpty && clip.Width < 100000f && clip.Height < 100000f)
            {
                vis = RectangleF.Intersect(RectangleF.Inflate(rect, 2f, 2f), RectangleF.Inflate(clip, 4f, 4f));
                if (vis.Width <= 0.5f || vis.Height <= 0.5f) return true;
            }
            else vis = RectangleF.Inflate(rect, 2f, 2f);
        }
        catch { vis = RectangleF.Inflate(rect, 2f, 2f); }

        int dstX = (int)MathF.Floor(vis.X);
        int dstY = (int)MathF.Floor(vis.Y);
        int bw = Math.Clamp((int)MathF.Ceiling(vis.Right) - dstX, 1, 4092);
        int bh = Math.Clamp((int)MathF.Ceiling(vis.Bottom) - dstY, 1, 4092);
        const int gutter = 4;

        byte kind = icon ? (byte)2 : mono ? (byte)1 : (byte)0;
        lock (Gate)
        {
            EnsureFactoryLocked();
            if (!_available || !EnsureScratchD2DLocked(bw + gutter, bh + gutter)) return false;

            nint fmt = GetOrCreateFormatLocked(kind, px, normalWeight, hAlign, vAlign, singleLine, ellipsis, lineHeightPx);
            if (fmt == 0) return false;

            nint layout = CreateStyledLayoutLocked(text, fmt, Math.Max(1f, rect.Width), Math.Max(1f, rect.Height), normalWeight, isUiFont: kind == 0);
            if (layout == 0) return false;
            try
            {
                var c1 = ToD2D(normalColor);
                var setColor = (delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_scratchBrushPrimary, 8);
                setColor(_scratchBrushPrimary, &c1);

                if (matchIndices is { Count: > 0 })
                {
                    var c2 = ToD2D(highlightColor);
                    setColor(_scratchBrushHighlight, &c2);
                    ApplyHighlightRanges(layout, text.Length, matchIndices, highlightWeight, _scratchBrushHighlight);
                }

                var subRc = new Win32.RECT { Left = 0, Top = 0, Right = bw + gutter, Bottom = bh + gutter };
                var bindDc = (delegate* unmanaged[Stdcall]<nint, nint, Win32.RECT*, int>)Vtbl(_scratchRt, 57);
                if (bindDc(_scratchRt, _scratchBmp!.MemoryDc, &subRc) < 0) return false;

                var transparent = new D2D1_COLOR_F { r = 0f, g = 0f, b = 0f, a = 0f };
                var clipRc = new D2D1_RECT_F { left = 0f, top = 0f, right = bw, bottom = bh };
                ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(_scratchRt, 48))(_scratchRt);
                ((delegate* unmanaged[Stdcall]<nint, D2D1_COLOR_F*, void>)Vtbl(_scratchRt, 47))(_scratchRt, &transparent);
                ((delegate* unmanaged[Stdcall]<nint, D2D1_RECT_F*, uint, void>)Vtbl(_scratchRt, 45))(_scratchRt, &clipRc, 1);

                DrawTextLayout(_scratchRt, layout, _scratchBrushPrimary, new PointF(MathF.Round(rect.X) - dstX, rect.Y - dstY), icon);

                ((delegate* unmanaged[Stdcall]<nint, void>)Vtbl(_scratchRt, 46))(_scratchRt);
                if (((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*, int>)Vtbl(_scratchRt, 49))(_scratchRt, null, null) < 0)
                {
                    ReleaseScratchTargetLocked();
                    return false;
                }
                DetachBoundDcLocked(_scratchRt, ReleaseScratchTargetLocked);

                g.Flush();
                g.Target.CompositeOverFrom(_scratchBmp, new Rectangle(0, 0, bw, bh), dstX, dstY);
                return true;
            }
            finally { Release(layout); }
        }
    }

    private static void ReleaseFrameTargetLocked()
    {
        Release(_frameHighlightBrush);
        Release(_frameBrush);
        Release(_frameRt);
        _frameHighlightBrush = _frameBrush = _frameRt = 0;
    }

    public static void ReleaseTransientSurfaces()
    {
        lock (Gate)
        {
            if (_frameActive) return;
            foreach (var f in FormatCache.Values) Release(f);
            FormatCache.Clear();
            foreach (var pair in MonitorParamsCache.Values)
            {
                Release(pair.Opaque);
                Release(pair.Grayscale);
            }
            MonitorParamsCache.Clear();
            FreeScratchDibLocked();
            ReleaseScratchTargetLocked();
            ReleaseFrameTargetLocked();
            Release(_roundStrokeStyle); _roundStrokeStyle = 0;
            Release(_sharpStrokeStyle); _sharpStrokeStyle = 0;
            Release(_d2dFactory); _d2dFactory = 0;
        }
    }

    private static void FreeScratchDibLocked()
    {
        // BindDC requires the HDC to stay alive until the next bind or Release.
        DetachBoundDcLocked(_scratchRt, ReleaseScratchTargetLocked);
        try { _scratchBmp?.Dispose(); } catch { }
        _scratchBmp = null;
        _scratchW = 0;
        _scratchH = 0;
    }

    private static void ReleaseScratchTargetLocked()
    {
        Release(_scratchBrushHighlight); _scratchBrushHighlight = 0;
        Release(_scratchBrushPrimary); _scratchBrushPrimary = 0;
        Release(_scratchRt); _scratchRt = 0;
    }

    // A process-lifetime 1x1 DC so a caller can DeleteDC the frame or scratch bitmap
    // immediately after EndDraw without leaving the render target bound to a dead HDC.
    private static nint _sentinelDc, _sentinelBmp, _sentinelOld;

    private static void DetachBoundDcLocked(nint renderTarget, Action releaseTarget)
    {
        if (renderTarget == 0) return;
        if (!EnsureSentinelDcLocked())
        {
            releaseTarget();
            return;
        }
        var rc = new Win32.RECT { Left = 0, Top = 0, Right = 1, Bottom = 1 };
        var bindDc = (delegate* unmanaged[Stdcall]<nint, nint, Win32.RECT*, int>)Vtbl(renderTarget, 57);
        if (bindDc(renderTarget, _sentinelDc, &rc) < 0)
            releaseTarget();
    }

    private static bool EnsureSentinelDcLocked()
    {
        if (_sentinelDc != 0) return true;
        nint screen = GetDC(0);
        try
        {
            nint dc = CreateCompatibleDC(screen);
            if (dc == 0) return false;
            nint bmp = CreateCompatibleBitmap(screen, 1, 1);
            if (bmp == 0)
            {
                DeleteDC(dc);
                return false;
            }
            _sentinelOld = SelectObject(dc, bmp);
            _sentinelDc = dc;
            _sentinelBmp = bmp;
            return true;
        }
        finally
        {
            if (screen != 0) ReleaseDC(0, screen);
        }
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

    [DllImport("dwrite.dll")] private static extern int DWriteCreateFactory(int type, ref Guid iid, out nint factory);
    [DllImport("d2d1.dll")] private static extern int D2D1CreateFactory(int type, ref Guid iid, nint opts, out nint factory);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint hdc, int width, int height);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref int pvParam, uint fWinIni);
    [DllImport("user32.dll")] private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref uint pvParam, uint fWinIni);

    [StructLayout(LayoutKind.Sequential)] private struct D2D1_PIXEL_FORMAT { public uint format; public uint alphaMode; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_RENDER_TARGET_PROPERTIES { public uint type; public D2D1_PIXEL_FORMAT pixelFormat; public float dpiX, dpiY; public uint usage, minLevel; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_COLOR_F { public float r, g, b, a; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_POINT_2F { public float x, y; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_SIZE_F { public float width, height; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_RECT_F { public float left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_ROUNDED_RECT { public D2D1_RECT_F rect; public float radiusX, radiusY; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_ELLIPSE { public D2D1_POINT_2F point; public float radiusX, radiusY; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_BEZIER_SEGMENT { public D2D1_POINT_2F point1, point2, point3; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_QUADRATIC_BEZIER_SEGMENT { public D2D1_POINT_2F point1, point2; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_ARC_SEGMENT { public D2D1_POINT_2F point; public D2D1_SIZE_F size; public float rotationAngle; public uint sweepDirection; public uint arcSize; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_MATRIX_3X2_F { public float m11, m12, m21, m22, dx, dy; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_STROKE_STYLE_PROPERTIES { public uint startCap, endCap, dashCap, lineJoin; public float miterLimit; public uint dashStyle; public float dashOffset; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_SIZE_U { public uint width, height; }
    [StructLayout(LayoutKind.Sequential)] private struct D2D1_BITMAP_PROPERTIES { public D2D1_PIXEL_FORMAT pixelFormat; public float dpiX, dpiY; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_TRIMMING { public uint granularity, delimiter, delimiterCount; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_TEXT_RANGE { public uint startPosition, length; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_TEXT_METRICS { public float left, top, width, widthIncludingTrailingWhitespace, height, layoutWidth, layoutHeight; public uint maxBidiReorderingDepth, lineCount; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_LINE_METRICS { public uint length, trailingWhitespaceLength, newlineLength; public float height, baseline; public int isTrimmed; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_FONT_AXIS_VALUE { public uint axisTag; public float value; }
    [StructLayout(LayoutKind.Sequential)] private struct DWRITE_FONT_FEATURE { public uint nameTag; public uint parameter; }
}
