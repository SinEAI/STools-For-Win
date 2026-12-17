using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;

namespace STools.Platform.Windows;

public enum TextAlign
{
    Near = 0,
    Center = 1,
    Far = 2
}

/// <summary>
/// Zero-dependency, NativeAOT-safe 32bpp top-down premultiplied BGRA (PBGRA) DIB surface,
/// backed by Win32 CreateDIBSection and Windows Imaging Component (WIC) codecs.
/// </summary>
public sealed unsafe class NativeBitmap : IDisposable
{
    public int Width { get; }
    public int Height { get; }
    public Size Size => new(Width, Height);
    public int Stride => Width * 4;
    public nint MemoryDc { get; private set; }
    public nint HBitmap { get; private set; }
    public nint Bits { get; private set; }
    private nint _oldObj;

    public bool IsDisposed => Bits == 0;

    public NativeBitmap(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(width <= 0 ? nameof(width) : nameof(height), "图像尺寸必须大于 0。");

        Width = width;
        Height = height;

        nint screenDc = GetDC(0);
        try
        {
            MemoryDc = CreateCompatibleDC(screenDc);
            if (MemoryDc == 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建内存兼容 DC。");

            var bmi = new BITMAPINFOHEADER
            {
                biSize = sizeof(BITMAPINFOHEADER),
                biWidth = Width,
                biHeight = -Height, // Top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            };

            HBitmap = CreateDIBSection(screenDc, ref bmi, 0, out nint bits, 0, 0);
            if (HBitmap == 0 || bits == 0)
            {
                int err = Marshal.GetLastWin32Error();
                DeleteDC(MemoryDc);
                MemoryDc = 0;
                throw new Win32Exception(err, "无法分配原生 32 位 DIB 缓冲区。");
            }

            Bits = bits;
            _oldObj = SelectObject(MemoryDc, HBitmap);
        }
        finally
        {
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    public static uint PackPremultiplied(Color c)
    {
        uint a = c.A;
        if (a == 255) return (uint)c.ToArgb();
        if (a == 0) return 0u;
        uint r = (c.R * a + 127u) / 255u;
        uint g = (c.G * a + 127u) / 255u;
        uint b = (c.B * a + 127u) / 255u;
        return (a << 24) | (r << 16) | (g << 8) | b;
    }

    public static Color UnpackPremultiplied(uint p)
    {
        uint a = p >> 24;
        if (a == 255) return Color.FromArgb((int)p);
        if (a == 0) return Color.FromArgb(0, 0, 0, 0);
        int r = (int)Math.Min(255u, (((p >> 16) & 0xFFu) * 255u + (a >> 1)) / a);
        int g = (int)Math.Min(255u, (((p >> 8) & 0xFFu) * 255u + (a >> 1)) / a);
        int b = (int)Math.Min(255u, ((p & 0xFFu) * 255u + (a >> 1)) / a);
        return Color.FromArgb((int)a, r, g, b);
    }

    private void EnsureAlive()
    {
        ObjectDisposedException.ThrowIf(Bits == 0, this);
    }

    public Color GetPixel(int x, int y)
    {
        EnsureAlive();
        if ((uint)x >= (uint)Width) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
        uint raw = ((uint*)Bits)[y * Width + x];
        return UnpackPremultiplied(raw);
    }

    public void SetPixel(int x, int y, Color color)
    {
        EnsureAlive();
        if ((uint)x >= (uint)Width) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
        ((uint*)Bits)[y * Width + x] = PackPremultiplied(color);
    }

    public void ClearTransparent()
    {
        EnsureAlive();
        NativeMemory.Clear((void*)Bits, (nuint)Width * (nuint)Height * 4u);
    }

    public void Clear(Color color)
    {
        EnsureAlive();
        uint packed = PackPremultiplied(color);
        if (packed == 0)
        {
            ClearTransparent();
            return;
        }
        new Span<uint>((void*)Bits, Width * Height).Fill(packed);
    }

    public void ForceOpaqueAlpha()
    {
        EnsureAlive();
        int total = Width * Height;
        ulong* p64 = (ulong*)Bits;
        int pairs = total / 2;
        for (int i = 0; i < pairs; i++) p64[i] |= 0xFF000000FF000000UL;
        if ((total & 1) != 0) ((uint*)Bits)[total - 1] |= 0xFF000000u;
    }

    public void FillRect(Rectangle rect, Color color)
    {
        EnsureAlive();
        if (color.A == 0) return;
        var clipped = Rectangle.Intersect(rect, new Rectangle(0, 0, Width, Height));
        if (clipped.Width <= 0 || clipped.Height <= 0) return;

        uint packed = PackPremultiplied(color);
        if (color.A == 255)
        {
            for (int y = clipped.Top; y < clipped.Bottom; y++)
                new Span<uint>((uint*)Bits + y * Width + clipped.Left, clipped.Width).Fill(packed);
            return;
        }

        uint sa = color.A;
        uint invA = 255u - sa;
        uint sr = (packed >> 16) & 0xFFu;
        uint sg = (packed >> 8) & 0xFFu;
        uint sb = packed & 0xFFu;

        for (int y = clipped.Top; y < clipped.Bottom; y++)
        {
            uint* row = (uint*)Bits + y * Width + clipped.Left;
            for (int x = 0; x < clipped.Width; x++)
            {
                uint d = row[x];
                uint da = sa + (((d >> 24) * invA + 127u) / 255u);
                uint dr = sr + ((((d >> 16) & 0xFFu) * invA + 127u) / 255u);
                uint dg = sg + ((((d >> 8) & 0xFFu) * invA + 127u) / 255u);
                uint db = sb + (((d & 0xFFu) * invA + 127u) / 255u);
                row[x] = (Math.Min(255u, da) << 24) | (Math.Min(255u, dr) << 16) | (Math.Min(255u, dg) << 8) | Math.Min(255u, db);
            }
        }
    }

    /// <summary>Draws an axis-aligned rectangle outline directly into the DIB without overlapping corners or allocating Direct2D.</summary>
    public void StrokeRect(Rectangle rect, Color color, int thickness = 1)
    {
        EnsureAlive();
        if (color.A == 0 || rect.Width <= 0 || rect.Height <= 0 || thickness <= 0) return;
        int t = thickness;
        if (rect.Width <= t * 2 || rect.Height <= t * 2)
        {
            FillRect(rect, color);
            return;
        }
        FillRect(new Rectangle(rect.X, rect.Y, rect.Width, t), color);
        FillRect(new Rectangle(rect.X, rect.Bottom - t, rect.Width, t), color);
        FillRect(new Rectangle(rect.X, rect.Y + t, t, rect.Height - t * 2), color);
        FillRect(new Rectangle(rect.Right - t, rect.Y + t, t, rect.Height - t * 2), color);
    }

    /// <summary>Fast contiguous copy when source and destination share identical dimensions.</summary>
    public void CopyAllFrom(NativeBitmap source)
    {
        EnsureAlive();
        source.EnsureAlive();
        if (source.Width != Width || source.Height != Height)
        {
            CopyPixelsFrom(source, new Rectangle(0, 0, source.Width, source.Height), 0, 0);
            return;
        }
        long totalBytes = (long)Stride * Height;
        Buffer.MemoryCopy((void*)source.Bits, (void*)Bits, totalBytes, totalBytes);
    }

    /// <summary>Creates a new bitmap dimmed by a black overlay of <paramref name="blackAlpha"/> in a single LUT pass (zero divisions per pixel).</summary>
    public NativeBitmap CreateDimmedCopy(byte blackAlpha)
    {
        EnsureAlive();
        if (blackAlpha == 0) return Clone();
        var copy = new NativeBitmap(Width, Height);
        try
        {
            byte* lut = stackalloc byte[256];
            uint invA = 255u - blackAlpha;
            for (uint i = 0; i < 256; i++)
                lut[i] = (byte)((i * invA + 127u) / 255u);

            int total = Width * Height;
            uint* src = (uint*)Bits;
            uint* dst = (uint*)copy.Bits;
            uint sa = blackAlpha;
            for (int i = 0; i < total; i++)
            {
                uint p = src[i];
                uint a = p >> 24;
                uint oa = a == 255u ? 255u : Math.Min(255u, sa + lut[a]);
                dst[i] = (oa << 24)
                    | ((uint)lut[(p >> 16) & 0xFFu] << 16)
                    | ((uint)lut[(p >> 8) & 0xFFu] << 8)
                    | lut[p & 0xFFu];
            }
            return copy;
        }
        catch
        {
            copy.Dispose();
            throw;
        }
    }

    public void CopyPixelsFrom(NativeBitmap source, Rectangle srcRect, int dstX, int dstY)
    {
        EnsureAlive();
        source.EnsureAlive();

        int sx = srcRect.X, sy = srcRect.Y, w = srcRect.Width, h = srcRect.Height;
        if (sx < 0) { w += sx; dstX -= sx; sx = 0; }
        if (sy < 0) { h += sy; dstY -= sy; sy = 0; }
        if (dstX < 0) { w += dstX; sx -= dstX; dstX = 0; }
        if (dstY < 0) { h += dstY; sy -= dstY; dstY = 0; }
        w = Math.Min(w, Math.Min(source.Width - sx, Width - dstX));
        h = Math.Min(h, Math.Min(source.Height - sy, Height - dstY));
        if (w <= 0 || h <= 0) return;

        long rowBytes = (long)w * 4;
        for (int row = 0; row < h; row++)
        {
            byte* srcPtr = (byte*)source.Bits + (long)(sy + row) * source.Stride + (long)sx * 4;
            byte* dstPtr = (byte*)Bits + (long)(dstY + row) * Stride + (long)dstX * 4;
            Buffer.MemoryCopy(srcPtr, dstPtr, rowBytes, rowBytes);
        }
    }

    public void CompositeOverFrom(NativeBitmap source, Rectangle srcRect, int dstX, int dstY)
    {
        EnsureAlive();
        source.EnsureAlive();

        int sx = srcRect.X, sy = srcRect.Y, w = srcRect.Width, h = srcRect.Height;
        if (sx < 0) { w += sx; dstX -= sx; sx = 0; }
        if (sy < 0) { h += sy; dstY -= sy; sy = 0; }
        if (dstX < 0) { w += dstX; sx -= dstX; dstX = 0; }
        if (dstY < 0) { h += dstY; sy -= dstY; dstY = 0; }
        w = Math.Min(w, Math.Min(source.Width - sx, Width - dstX));
        h = Math.Min(h, Math.Min(source.Height - sy, Height - dstY));
        if (w <= 0 || h <= 0) return;

        for (int row = 0; row < h; row++)
        {
            uint* srcRow = (uint*)((byte*)source.Bits + (long)(sy + row) * source.Stride) + sx;
            uint* dstRow = (uint*)((byte*)Bits + (long)(dstY + row) * Stride) + dstX;
            for (int x = 0; x < w; x++)
            {
                uint s = srcRow[x];
                uint sa = s >> 24;
                if (sa == 0) continue;
                if (sa == 255) { dstRow[x] = s; continue; }
                uint invA = 255u - sa;
                uint d = dstRow[x];
                uint da = sa + (((d >> 24) * invA + 127u) / 255u);
                uint dr = ((s >> 16) & 0xFFu) + ((((d >> 16) & 0xFFu) * invA + 127u) / 255u);
                uint dg = ((s >> 8) & 0xFFu) + ((((d >> 8) & 0xFFu) * invA + 127u) / 255u);
                uint db = (s & 0xFFu) + (((d & 0xFFu) * invA + 127u) / 255u);
                dstRow[x] = (Math.Min(255u, da) << 24) | (Math.Min(255u, dr) << 16) | (Math.Min(255u, dg) << 8) | Math.Min(255u, db);
            }
        }
    }

    public NativeBitmap Clone()
    {
        EnsureAlive();
        var copy = new NativeBitmap(Width, Height);
        long totalBytes = (long)Stride * Height;
        Buffer.MemoryCopy((void*)Bits, (void*)copy.Bits, totalBytes, totalBytes);
        return copy;
    }

    public NativeBitmap Clone(Rectangle crop)
    {
        EnsureAlive();
        var clipped = Rectangle.Intersect(crop, new Rectangle(0, 0, Width, Height));
        if (clipped.Width <= 0 || clipped.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(crop), "裁剪区域超出图像范围。");
        var copy = new NativeBitmap(clipped.Width, clipped.Height);
        copy.CopyPixelsFrom(this, clipped, 0, 0);
        return copy;
    }

    public NativeBitmap Resize(int newWidth, int newHeight, bool highQualityCubic = true)
    {
        EnsureAlive();
        return WicImaging.Resize(this, Math.Max(1, newWidth), Math.Max(1, newHeight), highQualityCubic);
    }

    public byte[] ToPngBytes()
    {
        EnsureAlive();
        return WicImaging.EncodePng(this);
    }

    public void SavePng(Stream output)
    {
        var bytes = ToPngBytes();
        output.Write(bytes, 0, bytes.Length);
    }

    public void SavePng(string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(filePath, ToPngBytes());
    }

    public byte[] ToJpegBytes(float quality = 0.88f)
    {
        EnsureAlive();
        return WicImaging.EncodeJpeg(this, quality);
    }

    public void SaveJpeg(Stream output, float quality = 0.88f)
    {
        var bytes = ToJpegBytes(quality);
        output.Write(bytes, 0, bytes.Length);
    }

    /// <summary>Writes an uncompressed 24bpp bottom-up BMP file directly from memory in &lt;1ms (used by local RapidOCR IPC).</summary>
    public void SaveBmp24(string filePath)
    {
        EnsureAlive();
        int rowStride = (Width * 3 + 3) & ~3;
        int imageBytes = checked(rowStride * Height);
        int fileBytes = 54 + imageBytes;
        var buffer = new byte[fileBytes];

        buffer[0] = (byte)'B';
        buffer[1] = (byte)'M';
        BitConverter.GetBytes(fileBytes).CopyTo(buffer, 2);
        BitConverter.GetBytes(54).CopyTo(buffer, 10);
        BitConverter.GetBytes(40).CopyTo(buffer, 14);
        BitConverter.GetBytes(Width).CopyTo(buffer, 18);
        BitConverter.GetBytes(Height).CopyTo(buffer, 22); // bottom-up
        BitConverter.GetBytes((ushort)1).CopyTo(buffer, 26);
        BitConverter.GetBytes((ushort)24).CopyTo(buffer, 28);
        BitConverter.GetBytes(imageBytes).CopyTo(buffer, 34);

        uint* srcPixels = (uint*)Bits;
        fixed (byte* pDst = buffer)
        {
            for (int y = 0; y < Height; y++)
            {
                uint* srcRow = srcPixels + (Height - 1 - y) * Width;
                byte* dstRow = pDst + 54 + (long)y * rowStride;
                for (int x = 0; x < Width; x++)
                {
                    uint p = srcRow[x];
                    dstRow[x * 3 + 0] = (byte)(p & 0xFFu);         // B
                    dstRow[x * 3 + 1] = (byte)((p >> 8) & 0xFFu);  // G
                    dstRow[x * 3 + 2] = (byte)((p >> 16) & 0xFFu); // R
                }
            }
        }

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllBytes(filePath, buffer);
    }

    public static NativeBitmap FromMemory(ReadOnlySpan<byte> encodedBytes) => WicImaging.Decode(encodedBytes);

    /// <summary>
    /// Decodes and downscales an encoded image directly into a managed 32bpp PBGRA byte buffer via WIC,
    /// allocating zero Win32 GDI handles (safe and contention-free on background threads).
    /// </summary>
    public static (int Width, int Height, byte[] Pixels) DecodeThumbnailPbgra(ReadOnlySpan<byte> encodedBytes, int maxWidth, int maxHeight) =>
        WicImaging.DecodeScaledPbgra(encodedBytes, maxWidth, maxHeight);

    public static NativeBitmap FromStream(Stream stream)
    {
        if (stream is MemoryStream ms && ms.TryGetBuffer(out var seg))
            return WicImaging.Decode(seg.AsSpan((int)ms.Position, (int)(ms.Length - ms.Position)));
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return WicImaging.Decode(copy.GetBuffer().AsSpan(0, (int)copy.Length));
    }

    public static NativeBitmap FromFile(string filePath) => WicImaging.Decode(File.ReadAllBytes(filePath));

    public static NativeBitmap? FromHIcon(nint hIcon) => hIcon == 0 ? null : WicImaging.FromHIcon(hIcon);

    public static NativeBitmap? FromHBitmap(nint hBitmap) => hBitmap == 0 ? null : WicImaging.FromHBitmap(hBitmap);

    public void Dispose()
    {
        if (MemoryDc != 0)
        {
            if (_oldObj != 0) { SelectObject(MemoryDc, _oldObj); _oldObj = 0; }
            if (HBitmap != 0) { DeleteObject(HBitmap); HBitmap = 0; }
            DeleteDC(MemoryDc);
            MemoryDc = 0;
        }
        Bits = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
}

internal static unsafe class WicImaging
{
    private static readonly Guid ClsidWicFactory2 = new("317d06e8-5f24-433d-bdf7-79ce68d8abc2");
    private static readonly Guid ClsidWicFactory1 = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
    private static readonly Guid IidWicFactory = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
    private static readonly Guid GuidContainerPng = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");
    private static readonly Guid GuidContainerJpeg = new("19e4a5aa-5662-4fc5-a0c0-1758028e1057");
    private static readonly Guid Format32bppBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
    private static readonly Guid Format32bppPBGRA = new("6fddc324-4e03-4bfe-b185-3d77768dc910");
    private static readonly Guid Format24bppBGR = new("6fddc324-4e03-4bfe-b185-3d77768dc90c");

    private const uint CLSCTX_INPROC_SERVER = 1;
    private const uint WICBitmapEncoderNoCache = 2;
    private const uint WICBitmapUseAlpha = 0;
    private const uint WICBitmapInterpolationModeLinear = 1;
    private const uint WICBitmapInterpolationModeHighQualityCubic = 4;

    public static NativeBitmap Decode(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) throw new InvalidDataException("图像数据为空。");
        using var scope = EnterCom();
        nint factory = CreateFactory();
        nint stream = 0, decoder = 0, frame = 0, converter = 0;
        try
        {
            fixed (byte* pData = data)
            {
                stream = SHCreateMemStream(pData, (uint)data.Length);
                if (stream == 0) throw new OutOfMemoryException("无法创建内存图像流。");
            }

            // IWICImagingFactory::CreateDecoderFromStream [4]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint*, int>)Vtbl(factory, 4))(
                factory, stream, null, 0, &decoder), "无法解码图像格式。");

            // IWICBitmapDecoder::GetFrame [13]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(decoder, 13))(
                decoder, 0, &frame), "无法读取图像帧。");

            return ConvertSourceToNativeBitmap(factory, frame);
        }
        finally
        {
            Release(converter);
            Release(frame);
            Release(decoder);
            Release(stream);
            Release(factory);
        }
    }

    public static (int Width, int Height, byte[] Pixels) DecodeScaledPbgra(ReadOnlySpan<byte> data, int maxWidth, int maxHeight)
    {
        if (data.IsEmpty) throw new InvalidDataException("图像数据为空。");
        using var scope = EnterCom();
        nint factory = CreateFactory();
        nint stream = 0, decoder = 0, frame = 0, scaler = 0, converter = 0;
        try
        {
            fixed (byte* pData = data)
            {
                stream = SHCreateMemStream(pData, (uint)data.Length);
                if (stream == 0) throw new OutOfMemoryException("无法创建内存图像流。");
            }

            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint*, int>)Vtbl(factory, 4))(
                factory, stream, null, 0, &decoder), "无法解码图像格式。");
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(decoder, 13))(
                decoder, 0, &frame), "无法读取图像帧。");

            uint w = 0, h = 0;
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)Vtbl(frame, 3))(frame, &w, &h), "无法读取图像宽高。");
            if (w == 0 || h == 0 || w > 32768 || h > 32768)
                throw new InvalidDataException($"图像尺寸无效：{w}x{h}。");

            nint source = frame;
            int outW = (int)w;
            int outH = (int)h;
            if (maxWidth > 0 && maxHeight > 0 && (outW > maxWidth || outH > maxHeight))
            {
                float ratio = Math.Min((float)maxWidth / outW, (float)maxHeight / outH);
                outW = Math.Max(1, (int)MathF.Round(outW * ratio));
                outH = Math.Max(1, (int)MathF.Round(outH * ratio));
                CheckHr(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(factory, 11))(factory, &scaler), "无法创建图像缩放器。");
                CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, int>)Vtbl(scaler, 8))(
                    scaler, frame, (uint)outW, (uint)outH, WICBitmapInterpolationModeHighQualityCubic), "无法初始化图像缩放器。");
                source = scaler;
            }

            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(factory, 10))(factory, &converter), "无法创建像素格式转换器。");
            Guid dstFmt = Format32bppPBGRA;
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint, double, uint, int>)Vtbl(converter, 8))(
                converter, source, &dstFmt, 0, 0, 0.0, 0), "无法转换图像为 32 位预乘格式。");

            int stride = checked(outW * 4);
            var pixels = new byte[checked(stride * outH)];
            fixed (byte* pDst = pixels)
            {
                CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, byte*, int>)Vtbl(converter, 7))(
                    converter, 0, (uint)stride, (uint)pixels.Length, pDst), "复制缩放像素失败。");
            }
            return (outW, outH, pixels);
        }
        finally
        {
            Release(converter);
            Release(scaler);
            Release(frame);
            Release(decoder);
            Release(stream);
            Release(factory);
        }
    }

    public static NativeBitmap? FromHIcon(nint hIcon)
    {
        if (hIcon == 0) return null;
        using var scope = EnterCom();
        nint factory = CreateFactory();
        nint wicBmp = 0;
        try
        {
            // IWICImagingFactory::CreateBitmapFromHICON [22]
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtbl(factory, 22))(factory, hIcon, &wicBmp);
            if (hr < 0 || wicBmp == 0) return null;
            return ConvertSourceToNativeBitmap(factory, wicBmp);
        }
        catch
        {
            return null;
        }
        finally
        {
            Release(wicBmp);
            Release(factory);
        }
    }

    public static NativeBitmap? FromHBitmap(nint hBitmap)
    {
        if (hBitmap == 0) return null;
        using var scope = EnterCom();
        nint factory = CreateFactory();
        nint wicBmp = 0, converter = 0;
        try
        {
            // IWICImagingFactory::CreateBitmapFromHBITMAP [21]
            int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, nint*, int>)Vtbl(factory, 21))(
                factory, hBitmap, 0, WICBitmapUseAlpha, &wicBmp);
            if (hr < 0 || wicBmp == 0) return null;

            uint w = 0, h = 0;
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)Vtbl(wicBmp, 3))(wicBmp, &w, &h), "GetSize");
            if (w == 0 || h == 0 || w > 32768 || h > 32768) return null;

            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(factory, 10))(factory, &converter), "CreateFormatConverter");
            Guid dstFmt = Format32bppBGRA;
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint, double, uint, int>)Vtbl(converter, 8))(
                converter, wicBmp, &dstFmt, 0, 0, 0.0, 0), "ConverterInit");

            var bmp = new NativeBitmap((int)w, (int)h);
            try
            {
                CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, byte*, int>)Vtbl(converter, 7))(
                    converter, 0, (uint)bmp.Stride, (uint)(bmp.Stride * bmp.Height), (byte*)bmp.Bits), "CopyPixels");

                // Legacy GDI 32bpp CF_BITMAP often leaves byte 3 (alpha) as 0 across the entire bitmap.
                // If every pixel has alpha == 0, promote to opaque; otherwise premultiply straight alpha!
                int total = bmp.Width * bmp.Height;
                uint* px = (uint*)bmp.Bits;
                bool anyAlpha = false;
                for (int i = 0; i < total; i++)
                {
                    if ((px[i] >> 24) != 0) { anyAlpha = true; break; }
                }
                if (!anyAlpha)
                {
                    bmp.ForceOpaqueAlpha();
                }
                else
                {
                    for (int i = 0; i < total; i++)
                    {
                        uint p = px[i];
                        uint a = p >> 24;
                        if (a is 0 or 255) continue;
                        uint r = (((p >> 16) & 0xFFu) * a + 127u) / 255u;
                        uint g = (((p >> 8) & 0xFFu) * a + 127u) / 255u;
                        uint b = ((p & 0xFFu) * a + 127u) / 255u;
                        px[i] = (a << 24) | (r << 16) | (g << 8) | b;
                    }
                }
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            Release(converter);
            Release(wicBmp);
            Release(factory);
        }
    }

    public static NativeBitmap Resize(NativeBitmap src, int newWidth, int newHeight, bool highQualityCubic)
    {
        if (src.Width == newWidth && src.Height == newHeight) return src.Clone();

        using var scope = EnterCom();
        nint factory = CreateFactory();
        nint wicSrc = 0, scaler = 0;
        try
        {
            Guid fmt = Format32bppPBGRA;
            // IWICImagingFactory::CreateBitmapFromMemory [20]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint, uint, Guid*, uint, uint, byte*, nint*, int>)Vtbl(factory, 20))(
                factory, (uint)src.Width, (uint)src.Height, &fmt, (uint)src.Stride, (uint)(src.Stride * src.Height), (byte*)src.Bits, &wicSrc), "无法包装源位图。");

            // IWICImagingFactory::CreateBitmapScaler [11]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(factory, 11))(factory, &scaler), "无法创建图像缩放器。");

            uint mode = highQualityCubic ? WICBitmapInterpolationModeHighQualityCubic : WICBitmapInterpolationModeLinear;
            // IWICBitmapScaler::Initialize [8]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, int>)Vtbl(scaler, 8))(
                scaler, wicSrc, (uint)newWidth, (uint)newHeight, mode), "无法初始化图像缩放器。");

            var dst = new NativeBitmap(newWidth, newHeight);
            try
            {
                // IWICBitmapSource::CopyPixels [7]
                CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, byte*, int>)Vtbl(scaler, 7))(
                    scaler, 0, (uint)dst.Stride, (uint)(dst.Stride * dst.Height), (byte*)dst.Bits), "图像缩放像素复制失败。");
                return dst;
            }
            catch
            {
                dst.Dispose();
                throw;
            }
        }
        finally
        {
            Release(scaler);
            Release(wicSrc);
            Release(factory);
        }
    }

    public static byte[] EncodePng(NativeBitmap src)
    {
        using var scope = EnterCom();
        nint factory = CreateFactory();
        nint stream = 0, encoder = 0, frame = 0, propBag = 0;
        byte[]? unpremul = null;
        try
        {
            CheckHr(CreateStreamOnHGlobal(0, true, out stream), "无法创建 PNG 输出流。");
            Guid container = GuidContainerPng;
            // IWICImagingFactory::CreateEncoder [8]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, nint*, int>)Vtbl(factory, 8))(
                factory, &container, null, &encoder), "无法创建 PNG 编码器。");

            // IWICBitmapEncoder::Initialize [3]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Vtbl(encoder, 3))(
                encoder, stream, WICBitmapEncoderNoCache), "无法初始化 PNG 编码器。");

            // IWICBitmapEncoder::CreateNewFrame [10]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint*, nint*, int>)Vtbl(encoder, 10))(
                encoder, &frame, &propBag), "无法创建 PNG 帧。");

            // IWICBitmapFrameEncode::Initialize [3]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(frame, 3))(frame, propBag), "无法初始化 PNG 帧。");

            // IWICBitmapFrameEncode::SetSize [4]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Vtbl(frame, 4))(
                frame, (uint)src.Width, (uint)src.Height), "无法设置 PNG 尺寸。");

            Guid pixFmt = Format32bppBGRA;
            // IWICBitmapFrameEncode::SetPixelFormat [6]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Vtbl(frame, 6))(frame, &pixFmt), "无法设置 PNG 像素格式。");

            // Convert premultiplied PBGRA -> straight BGRA only when semi-transparent pixels exist.
            int total = src.Width * src.Height;
            uint* srcPx = (uint*)src.Bits;
            bool hasPartialAlpha = false;
            for (int i = 0; i < total; i++)
            {
                uint a = srcPx[i] >> 24;
                if (a is > 0 and < 255) { hasPartialAlpha = true; break; }
            }

            if (hasPartialAlpha)
            {
                unpremul = new byte[src.Stride * src.Height];
                fixed (byte* pOut = unpremul)
                {
                    uint* dstPx = (uint*)pOut;
                    for (int i = 0; i < total; i++)
                    {
                        uint p = srcPx[i];
                        uint a = p >> 24;
                        if (a is 0 or 255) { dstPx[i] = p; continue; }
                        uint r = Math.Min(255u, (((p >> 16) & 0xFFu) * 255u + (a >> 1)) / a);
                        uint g = Math.Min(255u, (((p >> 8) & 0xFFu) * 255u + (a >> 1)) / a);
                        uint b = Math.Min(255u, ((p & 0xFFu) * 255u + (a >> 1)) / a);
                        dstPx[i] = (a << 24) | (r << 16) | (g << 8) | b;
                    }
                    // IWICBitmapFrameEncode::WritePixels [10]
                    CheckHr(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, byte*, int>)Vtbl(frame, 10))(
                        frame, (uint)src.Height, (uint)src.Stride, (uint)unpremul.Length, pOut), "写入 PNG 像素失败。");
                }
            }
            else
            {
                CheckHr(((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, byte*, int>)Vtbl(frame, 10))(
                    frame, (uint)src.Height, (uint)src.Stride, (uint)(src.Stride * src.Height), (byte*)src.Bits), "写入 PNG 像素失败。");
            }

            // IWICBitmapFrameEncode::Commit [12] & IWICBitmapEncoder::Commit [11]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(frame, 12))(frame), "提交 PNG 帧失败。");
            CheckHr(((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(encoder, 11))(encoder), "提交 PNG 编码失败。");

            return ReadStreamBytes(stream);
        }
        finally
        {
            Release(propBag);
            Release(frame);
            Release(encoder);
            Release(stream);
            Release(factory);
        }
    }

    public static byte[] EncodeJpeg(NativeBitmap src, float quality)
    {
        using var scope = EnterCom();
        nint factory = CreateFactory();
        nint stream = 0, encoder = 0, frame = 0, propBag = 0, wicSrc = 0;
        try
        {
            CheckHr(CreateStreamOnHGlobal(0, true, out stream), "无法创建 JPEG 输出流。");
            Guid container = GuidContainerJpeg;
            CheckHr(((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, nint*, int>)Vtbl(factory, 8))(
                factory, &container, null, &encoder), "无法创建 JPEG 编码器。");

            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, uint, int>)Vtbl(encoder, 3))(
                encoder, stream, WICBitmapEncoderNoCache), "无法初始化 JPEG 编码器。");

            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint*, nint*, int>)Vtbl(encoder, 10))(
                encoder, &frame, &propBag), "无法创建 JPEG 帧。");

            if (propBag != 0)
            {
                fixed (char* pName = "ImageQuality")
                {
                    var prop = new PROPBAG2 { pstrName = (nint)pName };
                    var val = new VARIANT_R4 { vt = 4 /* VT_R4 */, fltVal = Math.Clamp(quality, 0.1f, 1.0f) };
                    // IPropertyBag2::Write [4]
                    _ = ((delegate* unmanaged[Stdcall]<nint, uint, PROPBAG2*, VARIANT_R4*, int>)Vtbl(propBag, 4))(
                        propBag, 1, &prop, &val);
                }
            }

            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(frame, 3))(frame, propBag), "无法初始化 JPEG 帧。");
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Vtbl(frame, 4))(
                frame, (uint)src.Width, (uint)src.Height), "无法设置 JPEG 尺寸。");

            Guid dstFmt = Format24bppBGR;
            CheckHr(((delegate* unmanaged[Stdcall]<nint, Guid*, int>)Vtbl(frame, 6))(frame, &dstFmt), "无法设置 JPEG 像素格式。");

            Guid srcFmt = Format32bppBGRA;
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint, uint, Guid*, uint, uint, byte*, nint*, int>)Vtbl(factory, 20))(
                factory, (uint)src.Width, (uint)src.Height, &srcFmt, (uint)src.Stride, (uint)(src.Stride * src.Height), (byte*)src.Bits, &wicSrc), "无法包装 JPEG 源位图。");

            // IWICBitmapFrameEncode::WriteSource [11] converts 32bppBGRA -> 24bppBGR automatically
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)Vtbl(frame, 11))(frame, wicSrc, 0), "写入 JPEG 像素失败。");
            CheckHr(((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(frame, 12))(frame), "提交 JPEG 帧失败。");
            CheckHr(((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(encoder, 11))(encoder), "提交 JPEG 编码失败。");

            return ReadStreamBytes(stream);
        }
        finally
        {
            Release(wicSrc);
            Release(propBag);
            Release(frame);
            Release(encoder);
            Release(stream);
            Release(factory);
        }
    }

    private static NativeBitmap ConvertSourceToNativeBitmap(nint factory, nint bitmapSource)
    {
        nint converter = 0;
        try
        {
            uint w = 0, h = 0;
            // IWICBitmapSource::GetSize [3]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)Vtbl(bitmapSource, 3))(bitmapSource, &w, &h), "无法读取图像宽高。");
            if (w == 0 || h == 0 || w > 32768 || h > 32768)
                throw new InvalidDataException($"图像尺寸无效：{w}x{h}。");

            // IWICImagingFactory::CreateFormatConverter [10]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(factory, 10))(factory, &converter), "无法创建像素格式转换器。");

            Guid dstFmt = Format32bppPBGRA;
            // IWICFormatConverter::Initialize [8]
            CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, uint, nint, double, uint, int>)Vtbl(converter, 8))(
                converter, bitmapSource, &dstFmt, 0, 0, 0.0, 0), "无法转换图像为 32 位预乘格式。");

            var bmp = new NativeBitmap((int)w, (int)h);
            try
            {
                // IWICBitmapSource::CopyPixels [7]
                CheckHr(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, byte*, int>)Vtbl(converter, 7))(
                    converter, 0, (uint)bmp.Stride, (uint)(bmp.Stride * bmp.Height), (byte*)bmp.Bits), "复制解码像素失败。");
                return bmp;
            }
            catch
            {
                bmp.Dispose();
                throw;
            }
        }
        finally
        {
            Release(converter);
        }
    }

    private static byte[] ReadStreamBytes(nint stream)
    {
        ulong length = 0;
        // IStream::Seek [5] (dlibMove = 0, dwOrigin = STREAM_SEEK_END (2), plibNewPosition = &length)
        CheckHr(((delegate* unmanaged[Stdcall]<nint, long, uint, ulong*, int>)Vtbl(stream, 5))(stream, 0, 2, &length), "读取流长度失败。");
        if (length == 0) return [];
        if (length > int.MaxValue) throw new InvalidDataException("编码后的图像体积超出上限。");

        CheckHr(GetHGlobalFromStream(stream, out nint hGlobal), "读取内存句柄失败。");
        nint ptr = GlobalLock(hGlobal);
        if (ptr == 0) throw new InvalidOperationException("无法锁定编码流内存。");
        try
        {
            var result = new byte[(int)length];
            Marshal.Copy(ptr, result, 0, (int)length);
            return result;
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }
    }

    private static nint CreateFactory()
    {
        Guid clsid2 = ClsidWicFactory2, iid = IidWicFactory;
        int hr = CoCreateInstance(ref clsid2, 0, CLSCTX_INPROC_SERVER, ref iid, out nint factory);
        if (hr < 0 || factory == 0)
        {
            Guid clsid1 = ClsidWicFactory1;
            CheckHr(CoCreateInstance(ref clsid1, 0, CLSCTX_INPROC_SERVER, ref iid, out factory), "无法创建系统 WIC 图像工厂。");
        }
        return factory;
    }

    private static ComInitScope EnterCom()
    {
        int hr = CoInitializeEx(0, 0 /* COINIT_MULTITHREADED */);
        // S_OK (0) or S_FALSE (1) must be balanced with CoUninitialize; RPC_E_CHANGED_MODE (0x80010106) is already STA.
        return new ComInitScope(hr >= 0);
    }

    private readonly struct ComInitScope(bool uninit) : IDisposable
    {
        public void Dispose()
        {
            if (uninit) CoUninitialize();
        }
    }

    private static void CheckHr(int hr, string message)
    {
        if (hr < 0) throw new InvalidDataException($"{message} (0x{hr:X8})");
    }

    private static nint Vtbl(nint obj, int slot) => (*(nint**)obj)[slot];

    private static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Vtbl(obj, 2))(obj);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPBAG2
    {
        public uint dwType;
        public ushort vt;
        public ushort cfType;
        public uint dwHint;
        public nint pstrName;
        public Guid clsid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct VARIANT_R4
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public float fltVal;
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid, out nint ppv);
    [DllImport("ole32.dll")] private static extern int CreateStreamOnHGlobal(nint hGlobal, bool fDeleteOnRelease, out nint ppstm);
    [DllImport("ole32.dll")] private static extern int GetHGlobalFromStream(nint pstm, out nint phglobal);
    [DllImport("shlwapi.dll")] private static extern nint SHCreateMemStream(byte* pInit, uint cbInit);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint hMem);
}
