using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using STools.Platform.Windows;

namespace STools.Features.QrScan;

public sealed record QrDecodeResult(string RawText, QrPayload Payload, int Version);

/// <summary>
/// Zero-dependency ISO/IEC 18004 QR Code decoder optimized for NativeAOT desktop screen capture.
/// Handles Versions 1-40, all 4 EC levels, all 8 masks, inverted dark-mode QR codes,
/// arbitrary rotation/perspective via alignment-pattern homography, and Reed-Solomon error correction.
/// </summary>
public static class QrDecoder
{
    private const string AlphanumericTable = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";

    // Valid 15-bit BCH(15,5) format codewords after XOR 0x5412, indexed by 5-bit data (2-bit EC + 3-bit mask)
    private static readonly int[] FormatCodewords = BuildFormatTable();
    // Valid 18-bit BCH(18,6) version codewords for versions 7..40
    private static readonly int[] VersionCodewords = BuildVersionTable();

    private static int[] BuildFormatTable()
    {
        int[] table = new int[32];
        for (int data = 0; data < 32; data++)
        {
            int rem = data << 10;
            for (int bit = 14; bit >= 10; bit--)
                if (((rem >> bit) & 1) != 0) rem ^= 0x537 << (bit - 10);
            table[data] = ((data << 10) | rem) ^ 0x5412;
        }
        return table;
    }

    private static int[] BuildVersionTable()
    {
        int[] table = new int[41];
        for (int v = 7; v <= 40; v++)
        {
            int rem = v << 12;
            for (int bit = 17; bit >= 12; bit--)
                if (((rem >> bit) & 1) != 0) rem ^= 0x1F25 << (bit - 12);
            table[v] = (v << 12) | rem;
        }
        return table;
    }

    public static unsafe QrDecodeResult? Decode(NativeBitmap bitmap)
    {
        if (bitmap is null || bitmap.IsDisposed || bitmap.Width < 21 || bitmap.Height < 21)
            return null;
        var span = new ReadOnlySpan<byte>((byte*)bitmap.Bits, bitmap.Stride * bitmap.Height);
        return DecodeBgra(span, bitmap.Width, bitmap.Height, bitmap.Stride);
    }

    public static QrDecodeResult? DecodeBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width < 21 || height < 21 || stride < width * 4 || bgra.Length < stride * height)
            return null;

        byte[] gray = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int rowSrc = y * stride;
            int rowDst = y * width;
            for (int x = 0; x < width; x++)
            {
                int i = rowSrc + x * 4;
                gray[rowDst + x] = (byte)((77 * bgra[i + 2] + 150 * bgra[i + 1] + 29 * bgra[i]) >> 8);
            }
        }
        return DecodeGrayscale(gray, width, height);
    }

    public static QrDecodeResult? DecodeGrayscale(byte[] gray, int width, int height)
    {
        if (width < 21 || height < 21 || gray.Length < width * height)
            return null;

        // Try direct resolution first; for tiny QR crops (<180px), also try 2x upscaled pass for crisp 1:1:3:1:1 runs
        if (TryDecodeGrayscalePass(gray, width, height) is { } direct)
            return direct;

        if (Math.Min(width, height) < 180)
        {
            int w2 = width * 2, h2 = height * 2;
            byte[] up = new byte[w2 * h2];
            for (int y = 0; y < height; y++)
            {
                int sy = y * width;
                int dy0 = (y * 2) * w2;
                int dy1 = dy0 + w2;
                for (int x = 0; x < width; x++)
                {
                    byte v = gray[sy + x];
                    up[dy0 + x * 2] = v;
                    up[dy0 + x * 2 + 1] = v;
                    up[dy1 + x * 2] = v;
                    up[dy1 + x * 2 + 1] = v;
                }
            }
            if (TryDecodeGrayscalePass(up, w2, h2) is { } upscaled)
                return upscaled;
        }
        return null;
    }

    private static QrDecodeResult? TryDecodeGrayscalePass(byte[] gray, int w, int h)
    {
        byte[] bin = new byte[w * h];
        long[] integral = BuildIntegral(gray, w, h);

        // Pass 1: Local adaptive mean threshold (normal dark-on-light)
        int block = Math.Clamp(Math.Min(w, h) / 6, 15, 129) | 1;
        BinarizeAdaptive(gray, integral, bin, w, h, block, invert: false, bias: 6);
        if (TryDecodeBinary(bin, w, h) is { } r1) return r1;

        // Pass 2: Global Otsu threshold (normal dark-on-light)
        int otsu = ComputeOtsuThreshold(gray);
        BinarizeGlobal(gray, bin, otsu, invert: false);
        if (TryDecodeBinary(bin, w, h) is { } r2) return r2;

        // Pass 3: Inverted adaptive (light modules on dark background)
        BinarizeAdaptive(gray, integral, bin, w, h, block, invert: true, bias: 6);
        if (TryDecodeBinary(bin, w, h) is { } r3) return r3;

        // Pass 4: Inverted Otsu
        BinarizeGlobal(gray, bin, otsu, invert: true);
        if (TryDecodeBinary(bin, w, h) is { } r4) return r4;

        return null;
    }

    private static long[] BuildIntegral(byte[] gray, int w, int h)
    {
        int stride = w + 1;
        long[] integral = new long[stride * (h + 1)];
        for (int y = 0; y < h; y++)
        {
            long rowSum = 0;
            int src = y * w;
            int cur = (y + 1) * stride;
            int prev = y * stride;
            for (int x = 0; x < w; x++)
            {
                rowSum += gray[src + x];
                integral[cur + x + 1] = integral[prev + x + 1] + rowSum;
            }
        }
        return integral;
    }

    private static void BinarizeAdaptive(byte[] gray, long[] integral, byte[] bin, int w, int h, int block, bool invert, int bias)
    {
        int half = block / 2;
        int stride = w + 1;
        for (int y = 0; y < h; y++)
        {
            int y0 = Math.Max(0, y - half);
            int y1 = Math.Min(h, y + half + 1);
            int r0 = y0 * stride;
            int r1 = y1 * stride;
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int x0 = Math.Max(0, x - half);
                int x1 = Math.Min(w, x + half + 1);
                long sum = integral[r1 + x1] - integral[r0 + x1] - integral[r1 + x0] + integral[r0 + x0];
                int area = (x1 - x0) * (y1 - y0);
                int mean = (int)(sum / area);
                byte px = gray[row + x];
                bool dark = invert ? px > mean + bias : px < mean - bias;
                bin[row + x] = dark ? (byte)1 : (byte)0;
            }
        }
    }

    private static int ComputeOtsuThreshold(byte[] gray)
    {
        int[] hist = new int[256];
        foreach (byte v in gray) hist[v]++;
        int total = gray.Length;
        double sum = 0;
        for (int i = 0; i < 256; i++) sum += i * (double)hist[i];

        double sumB = 0;
        int wB = 0;
        double bestVar = -1;
        int bestT = 128;
        for (int t = 0; t < 256; t++)
        {
            wB += hist[t];
            if (wB == 0) continue;
            int wF = total - wB;
            if (wF == 0) break;
            sumB += t * (double)hist[t];
            double mB = sumB / wB;
            double mF = (sum - sumB) / wF;
            double diff = mB - mF;
            double varBetween = (double)wB * wF * diff * diff;
            if (varBetween > bestVar) { bestVar = varBetween; bestT = t; }
        }
        return bestT;
    }

    private static void BinarizeGlobal(byte[] gray, byte[] bin, int threshold, bool invert)
    {
        for (int i = 0; i < gray.Length; i++)
        {
            bool dark = invert ? gray[i] > threshold : gray[i] <= threshold;
            bin[i] = dark ? (byte)1 : (byte)0;
        }
    }

    private sealed class FinderCandidate
    {
        public double X;
        public double Y;
        public double ModuleSize;
        public int Count;
    }

    private static QrDecodeResult? TryDecodeBinary(byte[] bin, int w, int h)
    {
        var finders = FindFinderPatterns(bin, w, h);
        if (finders.Count < 3) return null;

        // Sort strongest candidates first and cap combinatorial triplet checks
        finders.Sort((a, b) => b.Count.CompareTo(a.Count));
        int limit = Math.Min(finders.Count, 12);

        for (int i = 0; i < limit - 2; i++)
        {
            for (int j = i + 1; j < limit - 1; j++)
            {
                for (int k = j + 1; k < limit; k++)
                {
                    var a = finders[i];
                    var b = finders[j];
                    var c = finders[k];
                    double avgMod = (a.ModuleSize + b.ModuleSize + c.ModuleSize) / 3.0;
                    if (Math.Abs(a.ModuleSize - avgMod) > avgMod * 0.45 ||
                        Math.Abs(b.ModuleSize - avgMod) > avgMod * 0.45 ||
                        Math.Abs(c.ModuleSize - avgMod) > avgMod * 0.45)
                        continue;

                    if (!TryOrderTriplet(a, b, c, out var tl, out var tr, out var bl))
                        continue;

                    if (TrySampleAndDecode(bin, w, h, tl, tr, bl) is { } decoded)
                        return decoded;
                }
            }
        }
        return null;
    }

    private static List<FinderCandidate> FindFinderPatterns(byte[] bin, int w, int h)
    {
        var list = new List<FinderCandidate>();
        int stepY = Math.Max(1, Math.Min(h / 180, 3));
        Span<int> counts = stackalloc int[5];

        for (int y = 0; y < h; y += stepY)
        {
            counts.Clear();
            int state = 0;
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                bool dark = bin[row + x] != 0;
                if (dark)
                {
                    if ((state & 1) == 1) state++;
                    counts[state]++;
                }
                else
                {
                    if ((state & 1) == 0)
                    {
                        if (state == 4)
                        {
                            if (CheckRatio(counts))
                                HandlePossibleFinder(bin, w, h, counts, y, x, list);
                            counts[0] = counts[2];
                            counts[1] = counts[3];
                            counts[2] = counts[4];
                            counts[3] = 1;
                            counts[4] = 0;
                            state = 3;
                        }
                        else
                        {
                            state++;
                            counts[state]++;
                        }
                    }
                    else
                    {
                        counts[state]++;
                    }
                }
            }
            if (state == 4 && CheckRatio(counts))
                HandlePossibleFinder(bin, w, h, counts, y, w, list);
        }
        return list;
    }

    private static bool CheckRatio(ReadOnlySpan<int> c)
    {
        int total = c[0] + c[1] + c[2] + c[3] + c[4];
        if (total < 7) return false;
        double mod = total / 7.0;
        double tol = mod * 0.6;
        return Math.Abs(mod - c[0]) <= tol &&
               Math.Abs(mod - c[1]) <= tol &&
               Math.Abs(3.0 * mod - c[2]) <= 3.0 * tol &&
               Math.Abs(mod - c[3]) <= tol &&
               Math.Abs(mod - c[4]) <= tol;
    }

    private static void HandlePossibleFinder(byte[] bin, int w, int h, ReadOnlySpan<int> counts, int y, int xEnd, List<FinderCandidate> list)
    {
        int total = counts[0] + counts[1] + counts[2] + counts[3] + counts[4];
        double cx = (xEnd - counts[4] - counts[3]) - counts[2] * 0.5;
        int ix = (int)Math.Clamp(Math.Round(cx), 0, w - 1);

        double cy = CrossCheckVertical(bin, w, h, y, ix, counts[2], total);
        if (double.IsNaN(cy)) return;
        int iy = (int)Math.Clamp(Math.Round(cy), 0, h - 1);

        cx = CrossCheckHorizontal(bin, w, h, ix, iy, counts[2], total);
        if (double.IsNaN(cx)) return;

        if (!CrossCheckDiagonal(bin, w, h, (int)Math.Round(cy), (int)Math.Round(cx)))
            return;

        double mod = total / 7.0;
        foreach (var existing in list)
        {
            double dist = Math.Max(Math.Abs(existing.X - cx), Math.Abs(existing.Y - cy));
            if (dist <= mod * 1.5 && Math.Abs(existing.ModuleSize - mod) <= Math.Max(1.0, existing.ModuleSize * 0.5))
            {
                int n = existing.Count + 1;
                existing.X = (existing.X * existing.Count + cx) / n;
                existing.Y = (existing.Y * existing.Count + cy) / n;
                existing.ModuleSize = (existing.ModuleSize * existing.Count + mod) / n;
                existing.Count = n;
                return;
            }
        }
        list.Add(new FinderCandidate { X = cx, Y = cy, ModuleSize = mod, Count = 1 });
    }

    private static double CrossCheckVertical(byte[] bin, int w, int h, int startY, int cx, int maxCount, int origTotal)
    {
        Span<int> c = stackalloc int[5];
        int y = startY;
        while (y >= 0 && bin[y * w + cx] != 0) { c[2]++; y--; }
        if (y < 0) return double.NaN;
        while (y >= 0 && bin[y * w + cx] == 0 && c[1] <= maxCount) { c[1]++; y--; }
        if (y < 0 || c[1] > maxCount) return double.NaN;
        while (y >= 0 && bin[y * w + cx] != 0 && c[0] <= maxCount) { c[0]++; y--; }
        if (c[0] > maxCount) return double.NaN;

        y = startY + 1;
        while (y < h && bin[y * w + cx] != 0) { c[2]++; y++; }
        if (y >= h) return double.NaN;
        while (y < h && bin[y * w + cx] == 0 && c[3] <= maxCount) { c[3]++; y++; }
        if (y >= h || c[3] > maxCount) return double.NaN;
        while (y < h && bin[y * w + cx] != 0 && c[4] <= maxCount) { c[4]++; y++; }
        if (c[4] > maxCount) return double.NaN;

        int total = c[0] + c[1] + c[2] + c[3] + c[4];
        if (Math.Abs(total - origTotal) * 5 >= origTotal * 2) return double.NaN;
        return CheckRatio(c) ? (y - c[4] - c[3]) - c[2] * 0.5 : double.NaN;
    }

    private static double CrossCheckHorizontal(byte[] bin, int w, int h, int startX, int cy, int maxCount, int origTotal)
    {
        Span<int> c = stackalloc int[5];
        int row = cy * w;
        int x = startX;
        while (x >= 0 && bin[row + x] != 0) { c[2]++; x--; }
        if (x < 0) return double.NaN;
        while (x >= 0 && bin[row + x] == 0 && c[1] <= maxCount) { c[1]++; x--; }
        if (x < 0 || c[1] > maxCount) return double.NaN;
        while (x >= 0 && bin[row + x] != 0 && c[0] <= maxCount) { c[0]++; x--; }
        if (c[0] > maxCount) return double.NaN;

        x = startX + 1;
        while (x < w && bin[row + x] != 0) { c[2]++; x++; }
        if (x >= w) return double.NaN;
        while (x < w && bin[row + x] == 0 && c[3] <= maxCount) { c[3]++; x++; }
        if (x >= w || c[3] > maxCount) return double.NaN;
        while (x < w && bin[row + x] != 0 && c[4] <= maxCount) { c[4]++; x++; }
        if (c[4] > maxCount) return double.NaN;

        int total = c[0] + c[1] + c[2] + c[3] + c[4];
        if (Math.Abs(total - origTotal) * 5 >= origTotal * 2) return double.NaN;
        return CheckRatio(c) ? (x - c[4] - c[3]) - c[2] * 0.5 : double.NaN;
    }

    private static bool CrossCheckDiagonal(byte[] bin, int w, int h, int cy, int cx)
    {
        Span<int> c = stackalloc int[5];
        int i = 0;
        while (cy >= i && cx >= i && bin[(cy - i) * w + (cx - i)] != 0) { c[2]++; i++; }
        if (c[2] == 0) return false;
        while (cy >= i && cx >= i && bin[(cy - i) * w + (cx - i)] == 0) { c[1]++; i++; }
        if (c[1] == 0) return false;
        while (cy >= i && cx >= i && bin[(cy - i) * w + (cx - i)] != 0) { c[0]++; i++; }
        if (c[0] == 0) return false;

        i = 1;
        while (cy + i < h && cx + i < w && bin[(cy + i) * w + (cx + i)] != 0) { c[2]++; i++; }
        while (cy + i < h && cx + i < w && bin[(cy + i) * w + (cx + i)] == 0) { c[3]++; i++; }
        if (c[3] == 0) return false;
        while (cy + i < h && cx + i < w && bin[(cy + i) * w + (cx + i)] != 0) { c[4]++; i++; }
        if (c[4] == 0) return false;

        int total = c[0] + c[1] + c[2] + c[3] + c[4];
        if (total < 7) return false;
        double mod = total / 7.0;
        double tol = mod * 0.8;
        return Math.Abs(mod - c[0]) <= tol &&
               Math.Abs(mod - c[1]) <= tol &&
               Math.Abs(3.0 * mod - c[2]) <= 3.0 * tol &&
               Math.Abs(mod - c[3]) <= tol &&
               Math.Abs(mod - c[4]) <= tol;
    }

    private static bool TryOrderTriplet(FinderCandidate a, FinderCandidate b, FinderCandidate c,
        out FinderCandidate tl, out FinderCandidate tr, out FinderCandidate bl)
    {
        double dab = Dist(a, b);
        double dbc = Dist(b, c);
        double dca = Dist(c, a);

        FinderCandidate p1, p2;
        if (dbc >= dab && dbc >= dca) { tl = a; p1 = b; p2 = c; }
        else if (dca >= dab && dca >= dbc) { tl = b; p1 = a; p2 = c; }
        else { tl = c; p1 = a; p2 = b; }

        double leg1 = Dist(tl, p1);
        double leg2 = Dist(tl, p2);
        double hyp = Dist(p1, p2);
        if (leg1 < 10 || leg2 < 10) { tr = bl = tl; return false; }

        // Legs should be roughly equal and form ~90 deg angle (allow moderate perspective skew)
        double ratio = leg1 / leg2;
        if (ratio < 0.7 || ratio > 1.43) { tr = bl = tl; return false; }
        double cosAngle = ((p1.X - tl.X) * (p2.X - tl.X) + (p1.Y - tl.Y) * (p2.Y - tl.Y)) / (leg1 * leg2);
        if (Math.Abs(cosAngle) > 0.35 || hyp < Math.Max(leg1, leg2)) { tr = bl = tl; return false; }

        // In screen coordinates (Y down), cross((TR - TL), (BL - TL)) = (tr.X - tl.X)*(bl.Y - tl.Y) - (tr.Y - tl.Y)*(bl.X - tl.X) > 0
        double cross = (p1.X - tl.X) * (p2.Y - tl.Y) - (p1.Y - tl.Y) * (p2.X - tl.X);
        if (cross > 0) { tr = p1; bl = p2; }
        else { tr = p2; bl = p1; }
        return true;
    }

    private static double Dist(FinderCandidate a, FinderCandidate b) => double.Hypot(a.X - b.X, a.Y - b.Y);

    private static QrDecodeResult? TrySampleAndDecode(byte[] bin, int w, int h,
        FinderCandidate tl, FinderCandidate tr, FinderCandidate bl)
    {
        double mod = (tl.ModuleSize + tr.ModuleSize + bl.ModuleSize) / 3.0;
        double dTop = Dist(tl, tr);
        double dLeft = Dist(tl, bl);
        int estDim = (int)Math.Round(((dTop + dLeft) * 0.5) / mod) + 7;
        int baseDim = Math.Clamp(((estDim - 17 + 2) / 4) * 4 + 17, 21, 177);

        // Try exact estimated dimension first, then ±4 in case module size estimation drifted slightly
        ReadOnlySpan<int> offsets = [0, 4, -4];
        foreach (int delta in offsets)
        {
            int dim = baseDim + delta;
            if (dim < 21 || dim > 177) continue;

            // Default 4th point via parallelogram (exact for axis-aligned desktop screenshots!)
            double brX = tr.X + bl.X - tl.X;
            double brY = tr.Y + bl.Y - tl.Y;
            double brModule = dim - 3.5;

            // 1. Try refined alignment pattern homography for Version >= 2
            if (dim >= 25)
            {
                double alignTarget = dim - 6.5;
                double frac = (alignTarget - 3.5) / (dim - 7.0);
                double predX = tl.X + (tr.X - tl.X) * frac + (bl.X - tl.X) * frac;
                double predY = tl.Y + (tr.Y - tl.Y) * frac + (bl.Y - tl.Y) * frac;
                if (TryFindAlignmentCenter(bin, w, h, predX, predY, mod, out double ax, out double ay))
                {
                    var hom = ProjectiveTransform.FromQuad(
                        3.5, 3.5, dim - 3.5, 3.5, alignTarget, alignTarget, 3.5, dim - 3.5,
                        tl.X, tl.Y, tr.X, tr.Y, ax, ay, bl.X, bl.Y);
                    if (TryDecodeGrid(SampleGrid(bin, w, h, dim, hom)) is { } resHom)
                        return resHom;
                }
            }

            // 2. Direct affine parallelogram transform (immune to logos obscuring bottom-right alignment pattern)
            var affine = ProjectiveTransform.FromQuad(
                3.5, 3.5, brModule, 3.5, brModule, brModule, 3.5, brModule,
                tl.X, tl.Y, tr.X, tr.Y, brX, brY, bl.X, bl.Y);
            if (TryDecodeGrid(SampleGrid(bin, w, h, dim, affine)) is { } resAff)
                return resAff;
        }
        return null;
    }

    private static bool TryFindAlignmentCenter(byte[] bin, int w, int h, double predX, double predY, double mod, out double ax, out double ay)
    {
        ax = predX;
        ay = predY;
        int radius = (int)Math.Ceiling(mod * 4.5);
        int xMin = Math.Max(0, (int)predX - radius);
        int xMax = Math.Min(w - 1, (int)predX + radius);
        int yMin = Math.Max(0, (int)predY - radius);
        int yMax = Math.Min(h - 1, (int)predY + radius);
        if (xMin >= xMax || yMin >= yMax) return false;

        double bestDist = double.MaxValue;
        bool found = false;
        Span<int> c = stackalloc int[3];
        for (int y = yMin; y <= yMax; y++)
        {
            int row = y * w;
            c.Clear();
            int state = 0;
            for (int x = xMin; x <= xMax; x++)
            {
                bool dark = bin[row + x] != 0;
                if (state == 0)
                {
                    if (!dark) c[0]++;
                    else if (c[0] > 0) { state = 1; c[1] = 1; }
                }
                else if (state == 1)
                {
                    if (dark) c[1]++;
                    else { state = 2; c[2] = 1; }
                }
                else
                {
                    if (!dark) c[2]++;
                    else
                    {
                        if (CheckAlignmentRatio(c, mod))
                        {
                            double cx = x - c[2] - c[1] * 0.5;
                            double cy = CrossCheckAlignVertical(bin, w, h, y, (int)Math.Round(cx), mod);
                            if (!double.IsNaN(cy))
                            {
                                double d = double.Hypot(cx - predX, cy - predY);
                                if (d < bestDist) { bestDist = d; ax = cx; ay = cy; found = true; }
                            }
                        }
                        c[0] = c[2]; c[1] = 1; c[2] = 0; state = 1;
                    }
                }
            }
        }
        return found;
    }

    private static bool CheckAlignmentRatio(ReadOnlySpan<int> c, double mod)
    {
        double tol = Math.Max(1.2, mod * 0.7);
        return Math.Abs(c[0] - mod) <= tol && Math.Abs(c[1] - mod) <= tol && Math.Abs(c[2] - mod) <= tol;
    }

    private static double CrossCheckAlignVertical(byte[] bin, int w, int h, int startY, int cx, double mod)
    {
        if (cx < 0 || cx >= w || bin[startY * w + cx] == 0) return double.NaN;
        int maxRun = (int)Math.Ceiling(mod * 2.5);
        int upDark = 0, downDark = 0, upLight = 0, downLight = 0;
        int y = startY;
        while (y >= 0 && bin[y * w + cx] != 0 && upDark <= maxRun) { upDark++; y--; }
        while (y >= 0 && bin[y * w + cx] == 0 && upLight <= maxRun) { upLight++; y--; }
        y = startY + 1;
        while (y < h && bin[y * w + cx] != 0 && downDark <= maxRun) { downDark++; y++; }
        int darkEnd = y;
        while (y < h && bin[y * w + cx] == 0 && downLight <= maxRun) { downLight++; y++; }

        int darkTotal = upDark + downDark;
        if (upLight == 0 || downLight == 0) return double.NaN;
        double tol = Math.Max(1.2, mod * 0.7);
        if (Math.Abs(darkTotal - mod) > tol || Math.Abs(upLight - mod) > tol || Math.Abs(downLight - mod) > tol)
            return double.NaN;
        return darkEnd - darkTotal * 0.5;
    }

    private static bool[,] SampleGrid(byte[] bin, int w, int h, int dim, ProjectiveTransform transform)
    {
        var grid = new bool[dim, dim];
        for (int y = 0; y < dim; y++)
        {
            double my = y + 0.5;
            for (int x = 0; x < dim; x++)
            {
                transform.Transform(x + 0.5, my, out double px, out double py);
                int ix = (int)Math.Floor(px);
                int iy = (int)Math.Floor(py);
                if (ix >= 0 && ix < w && iy >= 0 && iy < h)
                    grid[y, x] = bin[iy * w + ix] != 0;
            }
        }
        return grid;
    }

    internal static QrDecodeResult? TryDecodeGrid(bool[,] grid)
    {
        int dim = grid.GetLength(0);
        if (dim < 21 || dim > 177 || (dim - 17) % 4 != 0) return null;

        int version = (dim - 17) / 4;
        if (version >= 7)
        {
            int decodedVer = DecodeVersionInfo(grid, dim);
            if (decodedVer >= 7 && decodedVer <= 40 && decodedVer != version)
            {
                // Grid dimension must match the decoded version
                return null;
            }
        }

        if (!TryDecodeFormatInfo(grid, dim, out int ecLevel, out int mask))
            return null;

        bool[,] functionMask = BuildFunctionMask(version, dim);
        var ecSpec = QrReedSolomon.Table[version - 1, ecLevel];
        byte[] rawCodewords = ReadCodewords(grid, functionMask, dim, mask, ecSpec.TotalCodewords);
        if (rawCodewords.Length != ecSpec.TotalCodewords) return null;

        // De-interleave & Reed-Solomon correct each block
        byte[][] blocks = Deinterleave(rawCodewords, ecSpec);
        int totalData = ecSpec.TotalDataCodewords;
        byte[] dataBytes = new byte[totalData];
        int dataPos = 0;
        for (int b = 0; b < blocks.Length; b++)
        {
            if (!QrReedSolomon.TryDecode(blocks[b], ecSpec.EcCodewordsPerBlock))
                return null;
            int dataLen = blocks[b].Length - ecSpec.EcCodewordsPerBlock;
            Buffer.BlockCopy(blocks[b], 0, dataBytes, dataPos, dataLen);
            dataPos += dataLen;
        }

        if (!TryDecodeBitStream(dataBytes, version, out string text))
            return null;
        if (string.IsNullOrEmpty(text))
            return null;

        return new QrDecodeResult(text, QrPayloadParser.Parse(text), version);
    }

    private static bool TryDecodeFormatInfo(bool[,] grid, int dim, out int ecLevel, out int mask)
    {
        // Primary copy around top-left finder
        int bits1 = 0;
        ReadOnlySpan<(int y, int x)> primary =
        [
            (8, 0), (8, 1), (8, 2), (8, 3), (8, 4), (8, 5), (8, 7), (8, 8),
            (7, 8), (5, 8), (4, 8), (3, 8), (2, 8), (1, 8), (0, 8)
        ];
        foreach (var (y, x) in primary)
            bits1 = (bits1 << 1) | (grid[y, x] ? 1 : 0);

        // Secondary copy split across bottom-left and top-right
        int bits2 = 0;
        for (int y = dim - 1; y >= dim - 7; y--)
            bits2 = (bits2 << 1) | (grid[y, 8] ? 1 : 0);
        for (int x = dim - 8; x < dim; x++)
            bits2 = (bits2 << 1) | (grid[8, x] ? 1 : 0);

        int bestDist = int.MaxValue;
        int bestData = -1;
        for (int data = 0; data < 32; data++)
        {
            int cw = FormatCodewords[data];
            int d1 = BitOperations.PopCount((uint)(cw ^ bits1));
            int d2 = BitOperations.PopCount((uint)(cw ^ bits2));
            int d = Math.Min(d1, d2);
            if (d < bestDist) { bestDist = d; bestData = data; }
        }
        if (bestDist > 3 || bestData < 0)
        {
            ecLevel = mask = 0;
            return false;
        }

        // Format 2-bit EC indicator: 01=L(0), 00=M(1), 11=Q(2), 10=H(3)
        int ecBits = (bestData >> 3) & 3;
        ecLevel = ecBits switch { 1 => 0, 0 => 1, 3 => 2, _ => 3 };
        mask = bestData & 7;
        return true;
    }

    private static int DecodeVersionInfo(bool[,] grid, int dim)
    {
        int bits1 = 0;
        for (int y = 5; y >= 0; y--)
            for (int x = dim - 9; x >= dim - 11; x--)
                bits1 = (bits1 << 1) | (grid[y, x] ? 1 : 0);

        int bits2 = 0;
        for (int x = 5; x >= 0; x--)
            for (int y = dim - 9; y >= dim - 11; y--)
                bits2 = (bits2 << 1) | (grid[y, x] ? 1 : 0);

        int bestDist = int.MaxValue;
        int bestVer = -1;
        for (int v = 7; v <= 40; v++)
        {
            int cw = VersionCodewords[v];
            int d = Math.Min(BitOperations.PopCount((uint)(cw ^ bits1)), BitOperations.PopCount((uint)(cw ^ bits2)));
            if (d < bestDist) { bestDist = d; bestVer = v; }
        }
        return bestDist <= 3 ? bestVer : -1;
    }

    internal static bool[,] BuildFunctionMask(int version, int dim)
    {
        var f = new bool[dim, dim];

        // 3 finder patterns + separators + format strips
        FillRect(f, 0, 0, 9, 9);
        FillRect(f, 0, dim - 8, 9, 8);
        FillRect(f, dim - 8, 0, 8, 9);

        // Timing patterns
        for (int i = 0; i < dim; i++) { f[6, i] = true; f[i, 6] = true; }

        // Alignment patterns
        int[] centers = QrReedSolomon.AlignmentCenters[version - 1];
        foreach (int cy in centers)
        {
            foreach (int cx in centers)
            {
                if ((cy <= 8 && cx <= 8) || (cy <= 8 && cx >= dim - 9) || (cy >= dim - 9 && cx <= 8))
                    continue;
                FillRect(f, cy - 2, cx - 2, 5, 5);
            }
        }

        // Version info strips for V7..V40
        if (version >= 7)
        {
            FillRect(f, 0, dim - 11, 6, 3);
            FillRect(f, dim - 11, 0, 3, 6);
        }
        return f;
    }

    private static void FillRect(bool[,] f, int y0, int x0, int h, int w)
    {
        for (int y = y0; y < y0 + h; y++)
            for (int x = x0; x < x0 + w; x++)
                f[y, x] = true;
    }

    private static bool MaskBit(int mask, int r, int c) => mask switch
    {
        0 => ((r + c) & 1) == 0,
        1 => (r & 1) == 0,
        2 => (c % 3) == 0,
        3 => ((r + c) % 3) == 0,
        4 => (((r / 2) + (c / 3)) & 1) == 0,
        5 => ((r * c) % 2 + (r * c) % 3) == 0,
        6 => (((r * c) % 2 + (r * c) % 3) & 1) == 0,
        _ => (((r + c) % 2 + (r * c) % 3) & 1) == 0
    };

    private static byte[] ReadCodewords(bool[,] grid, bool[,] fn, int dim, int mask, int totalCodewords)
    {
        byte[] result = new byte[totalCodewords];
        int byteIdx = 0;
        int curByte = 0;
        int bitCount = 0;
        bool goingUp = true;

        for (int right = dim - 1; right > 0; right -= 2)
        {
            if (right == 6) right--; // Skip vertical timing column
            for (int step = 0; step < dim; step++)
            {
                int y = goingUp ? dim - 1 - step : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int x = right - dx;
                    if (fn[y, x]) continue;
                    bool bit = grid[y, x] ^ MaskBit(mask, y, x);
                    curByte = (curByte << 1) | (bit ? 1 : 0);
                    bitCount++;
                    if (bitCount == 8)
                    {
                        if (byteIdx < totalCodewords) result[byteIdx++] = (byte)curByte;
                        curByte = 0;
                        bitCount = 0;
                    }
                }
            }
            goingUp = !goingUp;
        }
        return result;
    }

    private static byte[][] Deinterleave(byte[] raw, EcBlocks spec)
    {
        int totalBlocks = spec.TotalBlocks;
        byte[][] blocks = new byte[totalBlocks][];
        for (int i = 0; i < spec.Group1Blocks; i++)
            blocks[i] = new byte[spec.Group1DataCodewords + spec.EcCodewordsPerBlock];
        for (int i = 0; i < spec.Group2Blocks; i++)
            blocks[spec.Group1Blocks + i] = new byte[spec.Group2DataCodewords + spec.EcCodewordsPerBlock];

        int maxData = Math.Max(spec.Group1DataCodewords, spec.Group2DataCodewords);
        int rawIdx = 0;
        for (int col = 0; col < maxData; col++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                int dataLen = blocks[b].Length - spec.EcCodewordsPerBlock;
                if (col < dataLen)
                    blocks[b][col] = raw[rawIdx++];
            }
        }
        for (int col = 0; col < spec.EcCodewordsPerBlock; col++)
        {
            for (int b = 0; b < totalBlocks; b++)
            {
                int dataLen = blocks[b].Length - spec.EcCodewordsPerBlock;
                blocks[b][dataLen + col] = raw[rawIdx++];
            }
        }
        return blocks;
    }

    private static bool TryDecodeBitStream(byte[] data, int version, out string text)
    {
        text = "";
        var reader = new BitReader(data);
        var sb = new StringBuilder();
        int eci = -1;

        while (reader.Remaining >= 4)
        {
            int mode = reader.ReadBits(4);
            if (mode == 0) break; // Terminator

            if (mode == 7) // ECI
            {
                if (reader.Remaining < 8) return false;
                int b1 = reader.ReadBits(8);
                if ((b1 & 0x80) == 0) eci = b1 & 0x7F;
                else if ((b1 & 0xC0) == 0x80 && reader.Remaining >= 8) eci = ((b1 & 0x3F) << 8) | reader.ReadBits(8);
                else if ((b1 & 0xE0) == 0xC0 && reader.Remaining >= 16) eci = ((b1 & 0x1F) << 16) | reader.ReadBits(16);
                else return false;
                continue;
            }

            if (mode is 5 or 9) // FNC1 first/second position
                continue;

            if (mode == 3) // Structured append (skip 16-bit header)
            {
                if (reader.Remaining < 16) return false;
                reader.ReadBits(16);
                continue;
            }

            int countBits = CharCountBits(mode, version);
            if (countBits <= 0 || reader.Remaining < countBits) return false;
            int count = reader.ReadBits(countBits);

            switch (mode)
            {
                case 1: // Numeric
                {
                    int rem = count;
                    while (rem >= 3)
                    {
                        if (reader.Remaining < 10) return false;
                        int val = reader.ReadBits(10);
                        if (val >= 1000) return false;
                        sb.Append((char)('0' + val / 100));
                        sb.Append((char)('0' + (val / 10) % 10));
                        sb.Append((char)('0' + val % 10));
                        rem -= 3;
                    }
                    if (rem == 2)
                    {
                        if (reader.Remaining < 7) return false;
                        int val = reader.ReadBits(7);
                        if (val >= 100) return false;
                        sb.Append((char)('0' + val / 10));
                        sb.Append((char)('0' + val % 10));
                    }
                    else if (rem == 1)
                    {
                        if (reader.Remaining < 4) return false;
                        int val = reader.ReadBits(4);
                        if (val >= 10) return false;
                        sb.Append((char)('0' + val));
                    }
                    break;
                }
                case 2: // Alphanumeric
                {
                    int rem = count;
                    while (rem >= 2)
                    {
                        if (reader.Remaining < 11) return false;
                        int val = reader.ReadBits(11);
                        if (val >= 45 * 45) return false;
                        sb.Append(AlphanumericTable[val / 45]);
                        sb.Append(AlphanumericTable[val % 45]);
                        rem -= 2;
                    }
                    if (rem == 1)
                    {
                        if (reader.Remaining < 6) return false;
                        int val = reader.ReadBits(6);
                        if (val >= 45) return false;
                        sb.Append(AlphanumericTable[val]);
                    }
                    break;
                }
                case 4: // Byte
                {
                    if (reader.Remaining < count * 8) return false;
                    byte[] bytes = new byte[count];
                    for (int i = 0; i < count; i++)
                        bytes[i] = (byte)reader.ReadBits(8);
                    sb.Append(DecodeBytes(bytes, eci));
                    break;
                }
                case 8: // Kanji (13-bit Shift-JIS pairs)
                {
                    if (reader.Remaining < count * 13) return false;
                    byte[] sjis = new byte[count * 2];
                    for (int i = 0; i < count; i++)
                    {
                        int v = reader.ReadBits(13);
                        int assembled = ((v / 0xC0) << 8) | (v % 0xC0);
                        assembled += assembled < 0x1F00 ? 0x8140 : 0xC140;
                        sjis[i * 2] = (byte)(assembled >> 8);
                        sjis[i * 2 + 1] = (byte)(assembled & 0xFF);
                    }
                    sb.Append(DecodeWindowsCodePage(932, sjis) ?? Encoding.UTF8.GetString(sjis));
                    break;
                }
                default:
                    return false;
            }
        }

        text = sb.ToString();
        return true;
    }

    private static string DecodeBytes(byte[] bytes, int eci)
    {
        if (eci == 26) return Encoding.UTF8.GetString(bytes);
        if (eci == 3) return Encoding.Latin1.GetString(bytes);
        if (eci == 29 && DecodeWindowsCodePage(936, bytes) is { } gbk) return gbk;
        // Default: strict UTF-8 first, fallback to Windows GBK (CP936) then Latin1
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return DecodeWindowsCodePage(936, bytes) ?? Encoding.Latin1.GetString(bytes);
        }
    }

    private static string? DecodeWindowsCodePage(uint codePage, byte[] bytes)
    {
        if (bytes.Length == 0) return "";
        int chars = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, null, 0);
        if (chars <= 0) return null;
        char[] buf = new char[chars];
        int written = MultiByteToWideChar(codePage, 0, bytes, bytes.Length, buf, chars);
        return written > 0 ? new string(buf, 0, written) : null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int MultiByteToWideChar(uint codePage, uint flags, byte[] multiByteStr, int cbMultiByte, [Out] char[]? wideCharStr, int cchWideChar);

    private static int CharCountBits(int mode, int version)
    {
        int tier = version <= 9 ? 0 : version <= 26 ? 1 : 2;
        return mode switch
        {
            1 => tier switch { 0 => 10, 1 => 12, _ => 14 },
            2 => tier switch { 0 => 9, 1 => 11, _ => 13 },
            4 => tier == 0 ? 8 : 16,
            8 => tier switch { 0 => 8, 1 => 10, _ => 12 },
            _ => 0
        };
    }

    private ref struct BitReader(byte[] data)
    {
        private readonly byte[] _data = data;
        private int _bitPos = 0;

        public int Remaining => _data.Length * 8 - _bitPos;

        public int ReadBits(int count)
        {
            int val = 0;
            for (int i = 0; i < count; i++)
            {
                int byteIdx = _bitPos >> 3;
                int bitIdx = 7 - (_bitPos & 7);
                val = (val << 1) | ((_data[byteIdx] >> bitIdx) & 1);
                _bitPos++;
            }
            return val;
        }
    }

    private readonly record struct ProjectiveTransform(
        double a11, double a12, double a13,
        double a21, double a22, double a23,
        double a31, double a32, double a33)
    {
        public void Transform(double x, double y, out double tx, out double ty)
        {
            double den = a13 * x + a23 * y + a33;
            tx = (a11 * x + a21 * y + a31) / den;
            ty = (a12 * x + a22 * y + a32) / den;
        }

        public static ProjectiveTransform FromQuad(
            double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3,
            double x0p, double y0p, double x1p, double y1p, double x2p, double y2p, double x3p, double y3p)
        {
            var sToQ = SquareToQuad(x0, y0, x1, y1, x2, y2, x3, y3);
            var qToS = sToQ.Adjoint();
            var sToD = SquareToQuad(x0p, y0p, x1p, y1p, x2p, y2p, x3p, y3p);
            return sToD.Multiply(qToS);
        }

        private static ProjectiveTransform SquareToQuad(double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3)
        {
            double dx3 = x0 - x1 + x2 - x3;
            double dy3 = y0 - y1 + y2 - y3;
            if (Math.Abs(dx3) < 1e-9 && Math.Abs(dy3) < 1e-9)
                return new(x1 - x0, y1 - y0, 0, x2 - x1, y2 - y1, 0, x0, y0, 1);

            double dx1 = x1 - x2, dx2 = x3 - x2;
            double dy1 = y1 - y2, dy2 = y3 - y2;
            double den = dx1 * dy2 - dx2 * dy1;
            double a13 = (dx3 * dy2 - dx2 * dy3) / den;
            double a23 = (dx1 * dy3 - dx3 * dy1) / den;
            return new(
                x1 - x0 + a13 * x1, y1 - y0 + a13 * y1, a13,
                x3 - x0 + a23 * x3, y3 - y0 + a23 * y3, a23,
                x0, y0, 1);
        }

        private ProjectiveTransform Adjoint() => new(
            a22 * a33 - a23 * a32, a13 * a32 - a12 * a33, a12 * a23 - a13 * a22,
            a23 * a31 - a21 * a33, a11 * a33 - a13 * a31, a13 * a21 - a11 * a23,
            a21 * a32 - a22 * a31, a12 * a31 - a11 * a32, a11 * a22 - a12 * a21);

        private ProjectiveTransform Multiply(ProjectiveTransform o) => new(
            a11 * o.a11 + a21 * o.a12 + a31 * o.a13,
            a12 * o.a11 + a22 * o.a12 + a32 * o.a13,
            a13 * o.a11 + a23 * o.a12 + a33 * o.a13,
            a11 * o.a21 + a21 * o.a22 + a31 * o.a23,
            a12 * o.a21 + a22 * o.a22 + a32 * o.a23,
            a13 * o.a21 + a23 * o.a22 + a33 * o.a23,
            a11 * o.a31 + a21 * o.a32 + a31 * o.a33,
            a12 * o.a31 + a22 * o.a32 + a32 * o.a33,
            a13 * o.a31 + a23 * o.a32 + a33 * o.a33);
    }
}
