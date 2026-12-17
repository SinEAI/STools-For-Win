#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;

namespace STools.Features.Translation;

/// <summary>
/// Pure C# NativeAOT PP-OCRv5 Mobile CPU inference pipeline (det + optional cls + rec + CTC decode),
/// aligned algorithmically with SWork's swork-pdf/src/ocr implementation and SinE shared PP-OCRv5 assets.
/// </summary>
internal sealed class PpOcrV5Engine : IDisposable
{
    private const int MaxSideLen = 2048;
    private const int DetLimitSideLen = 2048;
    private const float DetThresh = 0.3f;
    private const float DetBoxThresh = 0.5f;
    private const float DetUnclipRatio = 1.6f;
    private const bool DetUseDilation = true;
    private const int DetMaxCandidates = 1000;
    private const float ClsThresh = 0.85f;
    private const int ClsBatchSize = 6;
    private const int RecBatchSize = 6;
    private const float TextScoreThresh = 0.5f;
    // Same tight-glyph shrink ratio used by STools Renderer / StripIcons
    internal const float BoxShrink = 0.27f;

    private readonly OnnxRuntimeNative.OrtSessionHandle _detSession;
    private readonly OnnxRuntimeNative.OrtSessionHandle? _clsSession;
    private readonly OnnxRuntimeNative.OrtSessionHandle _recSession;
    private readonly CtcDecoder _ctc;
    private readonly bool _useCls;
    private bool _disposed;

    public PpOcrV5Engine(string modelDir, string ortDllPath, bool useCls = false, int intraThreads = 0)
    {
        if (!PaddleOcrPackageManager.VerifyModelDirectory(modelDir, out var err))
            throw new InvalidDataException(err ?? "PP-OCRv5 模型校验失败。");
        if (!PaddleOcrPackageManager.VerifyOrtDll(ortDllPath))
            throw new InvalidDataException("onnxruntime.dll SHA-256 校验失败。");

        OnnxRuntimeNative.EnsureInitialized(ortDllPath);
        int threads = intraThreads > 0 ? intraThreads : Math.Clamp(Environment.ProcessorCount, 1, 4);

        string detPath = Path.Combine(modelDir, PaddleOcrPackageManager.DetFileName);
        string clsPath = Path.Combine(modelDir, PaddleOcrPackageManager.ClsFileName);
        string recPath = Path.Combine(modelDir, PaddleOcrPackageManager.RecFileName);
        string dictPath = Path.Combine(modelDir, PaddleOcrPackageManager.DictFileName);

        _useCls = useCls;
        _detSession = OnnxRuntimeNative.CreateCpuSession(detPath, threads);
        try
        {
            _clsSession = useCls ? OnnxRuntimeNative.CreateCpuSession(clsPath, threads) : null;
            _recSession = OnnxRuntimeNative.CreateCpuSession(recPath, threads);
            _ctc = CtcDecoder.FromDictFile(dictPath);
        }
        catch
        {
            _clsSession?.Dispose();
            _detSession.Dispose();
            throw;
        }
    }

    public List<OLine> RecognizeBgra(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(PpOcrV5Engine));
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "图像尺寸无效。");
        int expectedBytes = checked(width * height * 4);
        if (bgra.Length < expectedBytes)
            throw new ArgumentException("图像字节长度不足。", nameof(bgra));

        var origBgr = BgrImage.FromBgra(width, height, bgra);
        var (workImg, scaleBackX, scaleBackY) = CapResolution(origBgr, MaxSideLen);

        var detBoxes = RunDet(workImg);
        if (detBoxes.Count == 0) return [];

        var crops = new List<BgrImage>(detBoxes.Count);
        var keptQuads = new List<PointF[]>(detBoxes.Count);
        foreach (var (quad, _) in detBoxes)
        {
            var crop = WarpPerspectiveCrop(workImg, quad);
            if (crop != null)
            {
                crops.Add(crop);
                keptQuads.Add(quad);
            }
        }
        if (crops.Count == 0) return [];

        if (_useCls && _clsSession != null)
        {
            bool[] flips = RunCls(crops);
            for (int i = 0; i < flips.Length; i++)
            {
                if (flips[i]) crops[i] = crops[i].Rotate180();
            }
        }

        var recResults = RunRec(crops);
        var lines = new List<OLine>(recResults.Length);
        for (int i = 0; i < recResults.Length; i++)
        {
            var (rawText, score) = recResults[i];
            if (score < TextScoreThresh) continue;
            string text = EnFix.Clean(rawText, true);
            if (text.Length == 0) continue;

            PointF[] q = keptQuads[i];
            float l = float.MaxValue, t = float.MaxValue, r = float.MinValue, b = float.MinValue;
            for (int k = 0; k < 4; k++)
            {
                float ox = Math.Clamp(q[k].X * scaleBackX, 0f, width);
                float oy = Math.Clamp(q[k].Y * scaleBackY, 0f, height);
                if (ox < l) l = ox;
                if (oy < t) t = oy;
                if (ox > r) r = ox;
                if (oy > b) b = oy;
            }
            float h = b - t;
            if (h <= 0f || r - l <= 0f) continue;
            float shrink = h * BoxShrink;
            lines.Add(new OLine
            {
                R = new RectangleF(l, t + shrink / 2f, r - l, h - shrink),
                Box = new RectangleF(l, t, r - l, h),
                Text = text
            });
        }
        return lines;
    }

    private List<(PointF[] Quad, float Score)> RunDet(BgrImage img)
    {
        float h = img.Height;
        float w = img.Width;
        float maxSide = Math.Max(w, h);
        float ratio = maxSide > DetLimitSideLen ? DetLimitSideLen / maxSide : 1f;
        int resizeW = Math.Max(32, (int)MathF.Round(w * ratio / 32f) * 32);
        int resizeH = Math.Max(32, (int)MathF.Round(h * ratio / 32f) * 32);
        BgrImage resized = img.ResizeBilinear(resizeW, resizeH);

        int plane = resizeW * resizeH;
        float[] input = new float[3 * plane];
        byte[] data = resized.Data;
        const float inv1275 = 1f / 127.5f;
        for (int idx = 0; idx < plane; idx++)
        {
            int src = idx * 3;
            input[idx] = data[src] * inv1275 - 1f;
            input[plane + idx] = data[src + 1] * inv1275 - 1f;
            input[2 * plane + idx] = data[src + 2] * inv1275 - 1f;
        }

        ReadOnlySpan<long> shape = [1, 3, resizeH, resizeW];
        float[] prob = _detSession.RunFloatTensor(input, shape, out long[] outShape);
        if (outShape.Length < 4)
            throw new InvalidOperationException("PP-OCRv5 检测模型输出维度异常。");
        int mapH = (int)outShape[^2];
        int mapW = (int)outShape[^1];

        return DbBoxesFromProbMap(
            prob, mapW, mapH, img.Width, img.Height,
            DetThresh, DetBoxThresh, DetUnclipRatio, DetUseDilation, DetMaxCandidates);
    }

    private bool[] RunCls(List<BgrImage> crops)
    {
        const int clsH = 80;
        const int clsW = 160;
        bool[] flips = new bool[crops.Count];
        if (_clsSession == null) return flips;

        const float inv1275 = 1f / 127.5f;
        for (int start = 0; start < crops.Count; start += ClsBatchSize)
        {
            int b = Math.Min(ClsBatchSize, crops.Count - start);
            int plane = clsH * clsW;
            float[] batchData = new float[b * 3 * plane];

            for (int bi = 0; bi < b; bi++)
            {
                BgrImage crop = crops[start + bi];
                float ratio = (float)crop.Width / Math.Max(1, crop.Height);
                int resizedW = Math.Clamp((int)MathF.Ceiling(clsH * ratio), 1, clsW);
                BgrImage resized = crop.ResizeBilinear(resizedW, clsH);
                int baseOff = bi * 3 * plane;
                byte[] srcData = resized.Data;
                for (int y = 0; y < clsH; y++)
                {
                    for (int x = 0; x < resizedW; x++)
                    {
                        int src = (y * resizedW + x) * 3;
                        int dst = y * clsW + x;
                        batchData[baseOff + dst] = srcData[src] * inv1275 - 1f;
                        batchData[baseOff + plane + dst] = srcData[src + 1] * inv1275 - 1f;
                        batchData[baseOff + 2 * plane + dst] = srcData[src + 2] * inv1275 - 1f;
                    }
                }
            }

            ReadOnlySpan<long> shape = [b, 3, clsH, clsW];
            float[] outData = _clsSession.RunFloatTensor(batchData, shape, out long[] outShape);
            int classes = outShape.Length > 0 ? Math.Max(2, (int)outShape[^1]) : 2;
            for (int bi = 0; bi < b; bi++)
            {
                int rowOff = bi * classes;
                var (p0, p180) = TwoClassProbs(outData[rowOff], outData[rowOff + 1]);
                if (p180 > p0 && p180 >= ClsThresh)
                    flips[start + bi] = true;
            }
        }
        return flips;
    }

    private (string Text, float Score)[] RunRec(List<BgrImage> crops)
    {
        const int recH = 48;
        const int recMinW = 320;
        const int recMaxW = 2048;
        const float inv1275 = 1f / 127.5f;

        int[] order = Enumerable.Range(0, crops.Count).ToArray();
        Array.Sort(order, (a, b) =>
        {
            float ra = (float)crops[a].Width / Math.Max(1, crops[a].Height);
            float rb = (float)crops[b].Width / Math.Max(1, crops[b].Height);
            return ra.CompareTo(rb);
        });

        var results = new (string Text, float Score)[crops.Count];
        for (int chunkStart = 0; chunkStart < order.Length; chunkStart += RecBatchSize)
        {
            int b = Math.Min(RecBatchSize, order.Length - chunkStart);
            float maxRatio = (float)recMinW / recH;
            for (int bi = 0; bi < b; bi++)
            {
                BgrImage c = crops[order[chunkStart + bi]];
                float r = (float)c.Width / Math.Max(1, c.Height);
                if (r > maxRatio) maxRatio = r;
            }
            int imgW = Math.Clamp((int)MathF.Ceiling(recH * maxRatio), recMinW, recMaxW);
            int plane = recH * imgW;
            float[] batchData = new float[b * 3 * plane];

            for (int bi = 0; bi < b; bi++)
            {
                BgrImage crop = crops[order[chunkStart + bi]];
                float ratio = (float)crop.Width / Math.Max(1, crop.Height);
                int resizedW = Math.Clamp((int)MathF.Ceiling(recH * ratio), 1, imgW);
                BgrImage resized = crop.ResizeBilinear(resizedW, recH);
                int baseOff = bi * 3 * plane;
                byte[] srcData = resized.Data;
                for (int y = 0; y < recH; y++)
                {
                    for (int x = 0; x < resizedW; x++)
                    {
                        int src = (y * resizedW + x) * 3;
                        int dst = y * imgW + x;
                        batchData[baseOff + dst] = srcData[src] * inv1275 - 1f;
                        batchData[baseOff + plane + dst] = srcData[src + 1] * inv1275 - 1f;
                        batchData[baseOff + 2 * plane + dst] = srcData[src + 2] * inv1275 - 1f;
                    }
                }
            }

            ReadOnlySpan<long> shape = [b, 3, recH, imgW];
            float[] outData = _recSession.RunFloatTensor(batchData, shape, out long[] outShape);
            if (outShape.Length != 3)
                throw new InvalidOperationException("PP-OCRv5 识别模型输出维度异常。");

            int steps = (int)outShape[1];
            int vocab = (int)outShape[2];
            var decoded = _ctc.DecodeBatch(outData, b, steps, vocab);
            for (int bi = 0; bi < b; bi++)
            {
                results[order[chunkStart + bi]] = decoded[bi];
            }
        }
        return results;
    }

    private static (BgrImage Image, float ScaleBackX, float ScaleBackY) CapResolution(BgrImage img, int maxSideLen)
    {
        int maxDim = Math.Max(img.Width, img.Height);
        if (maxSideLen <= 0 || maxDim <= maxSideLen)
            return (img, 1f, 1f);
        float ratio = (float)maxSideLen / maxDim;
        int newW = Math.Max(32, (int)MathF.Round(img.Width * ratio));
        int newH = Math.Max(32, (int)MathF.Round(img.Height * ratio));
        return (img.ResizeBilinear(newW, newH), (float)img.Width / newW, (float)img.Height / newH);
    }

    private static (float P0, float P180) TwoClassProbs(float a, float b)
    {
        if (a >= -1e-3f && b >= -1e-3f && MathF.Abs(a + b - 1f) <= 0.08f)
            return (a, b);
        float m = MathF.Max(a, b);
        float ea = MathF.Exp(a - m);
        float eb = MathF.Exp(b - m);
        float s = ea + eb;
        return (ea / s, eb / s);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _detSession.Dispose();
        _clsSession?.Dispose();
        _recSession.Dispose();
    }

    // ─── Geometry & Image Primitives (ported 1:1 from swork-pdf/src/ocr/geometry.rs) ───

    internal sealed class BgrImage
    {
        public int Width { get; }
        public int Height { get; }
        public byte[] Data { get; }

        public BgrImage(int width, int height, byte[] data)
        {
            Width = width;
            Height = height;
            Data = data;
        }

        public static BgrImage FromBgra(int width, int height, ReadOnlySpan<byte> bgra)
        {
            int pixels = width * height;
            byte[] data = new byte[pixels * 3];
            for (int i = 0; i < pixels; i++)
            {
                int s = i * 4;
                int d = i * 3;
                data[d] = bgra[s];
                data[d + 1] = bgra[s + 1];
                data[d + 2] = bgra[s + 2];
            }
            return new BgrImage(width, height, data);
        }

        public BgrImage ResizeBilinear(int dstW, int dstH)
        {
            dstW = Math.Max(1, dstW);
            dstH = Math.Max(1, dstH);
            if (Width == dstW && Height == dstH)
                return new BgrImage(Width, Height, (byte[])Data.Clone());

            int sw = Width, sh = Height;
            byte[] src = Data;
            byte[] dst = new byte[dstW * dstH * 3];
            float scaleX = (float)sw / dstW;
            float scaleY = (float)sh / dstH;

            for (int y = 0; y < dstH; y++)
            {
                float fy = Math.Clamp((y + 0.5f) * scaleY - 0.5f, 0f, sh - 1);
                int y0 = (int)MathF.Floor(fy);
                int y1 = Math.Min(y0 + 1, sh - 1);
                float wy = fy - y0;
                float invWy = 1f - wy;

                for (int x = 0; x < dstW; x++)
                {
                    float fx = Math.Clamp((x + 0.5f) * scaleX - 0.5f, 0f, sw - 1);
                    int x0 = (int)MathF.Floor(fx);
                    int x1 = Math.Min(x0 + 1, sw - 1);
                    float wx = fx - x0;
                    float invWx = 1f - wx;

                    int i00 = (y0 * sw + x0) * 3;
                    int i10 = (y0 * sw + x1) * 3;
                    int i01 = (y1 * sw + x0) * 3;
                    int i11 = (y1 * sw + x1) * 3;
                    int d = (y * dstW + x) * 3;

                    for (int c = 0; c < 3; c++)
                    {
                        float top = src[i00 + c] * invWx + src[i10 + c] * wx;
                        float bot = src[i01 + c] * invWx + src[i11 + c] * wx;
                        dst[d + c] = (byte)Math.Clamp((int)MathF.Round(top * invWy + bot * wy), 0, 255);
                    }
                }
            }
            return new BgrImage(dstW, dstH, dst);
        }

        public BgrImage Rotate90Ccw()
        {
            int w = Width, h = Height;
            byte[] outData = new byte[w * h * 3];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int src = (y * w + x) * 3;
                    int nx = y;
                    int ny = w - 1 - x;
                    int dst = (ny * h + nx) * 3;
                    outData[dst] = Data[src];
                    outData[dst + 1] = Data[src + 1];
                    outData[dst + 2] = Data[src + 2];
                }
            }
            return new BgrImage(h, w, outData);
        }

        public BgrImage Rotate180()
        {
            int w = Width, h = Height;
            byte[] outData = new byte[w * h * 3];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int src = (y * w + x) * 3;
                    int dst = ((h - 1 - y) * w + (w - 1 - x)) * 3;
                    outData[dst] = Data[src];
                    outData[dst + 1] = Data[src + 1];
                    outData[dst + 2] = Data[src + 2];
                }
            }
            return new BgrImage(w, h, outData);
        }

        public void SampleBilinear(float x, float y, out byte b, out byte g, out byte r)
        {
            int w = Width, h = Height;
            float fx = Math.Clamp(x, 0f, w - 1);
            float fy = Math.Clamp(y, 0f, h - 1);
            int x0 = (int)MathF.Floor(fx);
            int y0 = (int)MathF.Floor(fy);
            int x1 = Math.Min(x0 + 1, w - 1);
            int y1 = Math.Min(y0 + 1, h - 1);
            float wx = fx - x0;
            float wy = fy - y0;
            float invWx = 1f - wx;
            float invWy = 1f - wy;

            int i00 = (y0 * w + x0) * 3;
            int i10 = (y0 * w + x1) * 3;
            int i01 = (y1 * w + x0) * 3;
            int i11 = (y1 * w + x1) * 3;

            b = (byte)Math.Clamp((int)MathF.Round((Data[i00] * invWx + Data[i10] * wx) * invWy + (Data[i01] * invWx + Data[i11] * wx) * wy), 0, 255);
            g = (byte)Math.Clamp((int)MathF.Round((Data[i00 + 1] * invWx + Data[i10 + 1] * wx) * invWy + (Data[i01 + 1] * invWx + Data[i11 + 1] * wx) * wy), 0, 255);
            r = (byte)Math.Clamp((int)MathF.Round((Data[i00 + 2] * invWx + Data[i10 + 2] * wx) * invWy + (Data[i01 + 2] * invWx + Data[i11 + 2] * wx) * wy), 0, 255);
        }
    }

    private static float Hypot(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);

    internal static BgrImage? WarpPerspectiveCrop(BgrImage img, PointF[] quad)
    {
        static float Dist(PointF a, PointF b) => Hypot(a.X - b.X, a.Y - b.Y);
        int cropW = (int)MathF.Round(MathF.Max(Dist(quad[0], quad[1]), Dist(quad[2], quad[3])));
        int cropH = (int)MathF.Round(MathF.Max(Dist(quad[0], quad[3]), Dist(quad[1], quad[2])));
        if (cropW < 2 || cropH < 2) return null;

        PointF[] dstPts =
        [
            new(0f, 0f),
            new(cropW - 1f, 0f),
            new(cropW - 1f, cropH - 1f),
            new(0f, cropH - 1f)
        ];
        float[]? hMat = SolveHomography(dstPts, quad);
        if (hMat == null) return null;

        byte[] data = new byte[cropW * cropH * 3];
        for (int y = 0; y < cropH; y++)
        {
            float fy = y;
            for (int x = 0; x < cropW; x++)
            {
                float fx = x;
                float denom = hMat[6] * fx + hMat[7] * fy + 1f;
                if (MathF.Abs(denom) < 1e-6f) continue;
                float sx = (hMat[0] * fx + hMat[1] * fy + hMat[2]) / denom;
                float sy = (hMat[3] * fx + hMat[4] * fy + hMat[5]) / denom;
                img.SampleBilinear(sx, sy, out byte b, out byte g, out byte r);
                int idx = (y * cropW + x) * 3;
                data[idx] = b;
                data[idx + 1] = g;
                data[idx + 2] = r;
            }
        }

        var crop = new BgrImage(cropW, cropH, data);
        return (float)cropH / cropW >= 1.5f ? crop.Rotate90Ccw() : crop;
    }

    private static float[]? SolveHomography(PointF[] src, PointF[] dst)
    {
        double[,] a = new double[8, 9];
        for (int i = 0; i < 4; i++)
        {
            double sx = src[i].X, sy = src[i].Y;
            double dx = dst[i].X, dy = dst[i].Y;
            int r0 = 2 * i, r1 = r0 + 1;
            a[r0, 0] = sx; a[r0, 1] = sy; a[r0, 2] = 1; a[r0, 6] = -dx * sx; a[r0, 7] = -dx * sy; a[r0, 8] = dx;
            a[r1, 3] = sx; a[r1, 4] = sy; a[r1, 5] = 1; a[r1, 6] = -dy * sx; a[r1, 7] = -dy * sy; a[r1, 8] = dy;
        }

        for (int col = 0; col < 8; col++)
        {
            int pivotRow = col;
            double maxAbs = Math.Abs(a[col, col]);
            for (int r = col + 1; r < 8; r++)
            {
                double v = Math.Abs(a[r, col]);
                if (v > maxAbs) { maxAbs = v; pivotRow = r; }
            }
            if (maxAbs < 1e-12) return null;
            if (pivotRow != col)
            {
                for (int c = col; c < 9; c++)
                    (a[col, c], a[pivotRow, c]) = (a[pivotRow, c], a[col, c]);
            }
            double pivot = a[col, col];
            for (int c = col; c < 9; c++) a[col, c] /= pivot;
            for (int r = 0; r < 8; r++)
            {
                if (r == col) continue;
                double factor = a[r, col];
                if (Math.Abs(factor) > 0.0)
                {
                    for (int c = col; c < 9; c++)
                        a[r, c] -= factor * a[col, c];
                }
            }
        }

        float[] outMat = new float[8];
        for (int i = 0; i < 8; i++) outMat[i] = (float)a[i, 8];
        return outMat;
    }

    internal static List<(PointF[] Quad, float Score)> DbBoxesFromProbMap(
        float[] prob,
        int mapW,
        int mapH,
        float destW,
        float destH,
        float thresh = 0.3f,
        float boxThresh = 0.5f,
        float unclipRatio = 1.6f,
        bool useDilation = true,
        int maxCandidates = 1000)
    {
        var results = new List<(PointF[] Quad, float Score)>();
        if (mapW <= 0 || mapH <= 0 || prob.Length < mapW * mapH) return results;

        int total = mapW * mapH;
        byte[] mask = new byte[total];
        for (int i = 0; i < total; i++)
            if (prob[i] > thresh) mask[i] = 1;
        if (useDilation) mask = Dilate2x2(mask, mapW, mapH);

        byte[] visited = new byte[total];
        var queue = new Queue<(int X, int Y)>();
        const float minSize = 3f;
        float sx = destW / mapW;
        float sy = destH / mapH;

        for (int startY = 0; startY < mapH; startY++)
        {
            for (int startX = 0; startX < mapW; startX++)
            {
                int idx = startY * mapW + startX;
                if (mask[idx] == 0 || visited[idx] != 0) continue;
                if (results.Count >= maxCandidates) break;

                visited[idx] = 1;
                queue.Clear();
                queue.Enqueue((startX, startY));

                var boundary = new List<PointF>();
                int minX = startX, maxX = startX, minY = startY, maxY = startY;

                while (queue.Count > 0)
                {
                    var (cx, cy) = queue.Dequeue();
                    if (cx < minX) minX = cx;
                    if (cx > maxX) maxX = cx;
                    if (cy < minY) minY = cy;
                    if (cy > maxY) maxY = cy;

                    bool isBorder = cx == 0 || cy == 0 || cx + 1 == mapW || cy + 1 == mapH
                        || mask[cy * mapW + (cx - 1)] == 0
                        || mask[cy * mapW + (cx + 1)] == 0
                        || mask[(cy - 1) * mapW + cx] == 0
                        || mask[(cy + 1) * mapW + cx] == 0;
                    if (isBorder) boundary.Add(new PointF(cx, cy));

                    int yLo = Math.Max(0, cy - 1);
                    int yHi = Math.Min(mapH - 1, cy + 1);
                    int xLo = Math.Max(0, cx - 1);
                    int xHi = Math.Min(mapW - 1, cx + 1);
                    for (int ny = yLo; ny <= yHi; ny++)
                    {
                        for (int nx = xLo; nx <= xHi; nx++)
                        {
                            int nIdx = ny * mapW + nx;
                            if (mask[nIdx] != 0 && visited[nIdx] == 0)
                            {
                                visited[nIdx] = 1;
                                queue.Enqueue((nx, ny));
                            }
                        }
                    }
                }

                if (boundary.Count < 4 || ((maxX - minX) < 2 && (maxY - minY) < 2)) continue;

                var hull = ConvexHull(boundary);
                var rectOpt = MinAreaRect(hull);
                if (rectOpt is not { } rect) continue;
                if (MathF.Min(rect.W, rect.H) < minSize) continue;

                float score = BoxScoreFast(prob, mapW, mapH, rect.Corners());
                if (score < boxThresh) continue;

                float area = rect.W * rect.H;
                float perimeter = 2f * (rect.W + rect.H);
                if (perimeter <= 1e-4f) continue;

                float dist = area * unclipRatio / perimeter;
                var expanded = new OrientedRect(rect.Cx, rect.Cy, rect.Ux, rect.Uy, rect.W + 2f * dist, rect.H + 2f * dist);
                if (MathF.Min(expanded.W, expanded.H) < minSize + 2f) continue;

                PointF[] corners = OrderPointsClockwise(expanded.Corners());
                for (int k = 0; k < 4; k++)
                    corners[k] = new PointF(Math.Clamp(corners[k].X * sx, 0f, destW), Math.Clamp(corners[k].Y * sy, 0f, destH));

                float boxW = MathF.Max(
                    Hypot(corners[1].X - corners[0].X, corners[1].Y - corners[0].Y),
                    Hypot(corners[2].X - corners[3].X, corners[2].Y - corners[3].Y));
                float boxH = MathF.Max(
                    Hypot(corners[3].X - corners[0].X, corners[3].Y - corners[0].Y),
                    Hypot(corners[2].X - corners[1].X, corners[2].Y - corners[1].Y));
                if (boxW <= 3f || boxH <= 3f) continue;

                results.Add((corners, score));
            }
        }

        SortBoxesReadingOrder(results);
        return results;
    }

    private static byte[] Dilate2x2(byte[] mask, int w, int h)
    {
        byte[] output = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            int y1 = Math.Min(y + 1, h - 1);
            for (int x = 0; x < w; x++)
            {
                int x1 = Math.Min(x + 1, w - 1);
                if (mask[y * w + x] != 0 || mask[y * w + x1] != 0 || mask[y1 * w + x] != 0 || mask[y1 * w + x1] != 0)
                    output[y * w + x] = 1;
            }
        }
        return output;
    }

    private static List<PointF> ConvexHull(List<PointF> points)
    {
        if (points.Count <= 2) return [.. points];
        var pts = new List<PointF>(points);
        pts.Sort((a, b) =>
        {
            int cmp = a.X.CompareTo(b.X);
            return cmp != 0 ? cmp : a.Y.CompareTo(b.Y);
        });

        var dedup = new List<PointF>(pts.Count);
        foreach (var p in pts)
        {
            if (dedup.Count == 0 || MathF.Abs(dedup[^1].X - p.X) >= 1e-4f || MathF.Abs(dedup[^1].Y - p.Y) >= 1e-4f)
                dedup.Add(p);
        }
        if (dedup.Count <= 2) return dedup;

        static float Cross(PointF o, PointF a, PointF b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

        var lower = new List<PointF>();
        foreach (var p in dedup)
        {
            while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0f)
                lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }

        var upper = new List<PointF>();
        for (int i = dedup.Count - 1; i >= 0; i--)
        {
            var p = dedup[i];
            while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0f)
                upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }

        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    private readonly record struct OrientedRect(float Cx, float Cy, float Ux, float Uy, float W, float H)
    {
        public PointF[] Corners()
        {
            float vx = -Uy, vy = Ux;
            float hw = W * 0.5f, hh = H * 0.5f;
            return
            [
                new(Cx - Ux * hw - vx * hh, Cy - Uy * hw - vy * hh),
                new(Cx + Ux * hw - vx * hh, Cy + Uy * hw - vy * hh),
                new(Cx + Ux * hw + vx * hh, Cy + Uy * hw + vy * hh),
                new(Cx - Ux * hw + vx * hh, Cy - Uy * hw + vy * hh)
            ];
        }
    }

    private static OrientedRect? MinAreaRect(List<PointF> hull)
    {
        if (hull.Count == 0) return null;
        if (hull.Count < 3)
        {
            float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
            float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
            foreach (var p in hull)
            {
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.Y > maxY) maxY = p.Y;
            }
            return new OrientedRect((minX + maxX) * 0.5f, (minY + maxY) * 0.5f, 1f, 0f, MathF.Max(1f, maxX - minX), MathF.Max(1f, maxY - minY));
        }

        float bestArea = float.PositiveInfinity;
        OrientedRect? best = null;
        int n = hull.Count;
        for (int i = 0; i < n; i++)
        {
            var p0 = hull[i];
            var p1 = hull[(i + 1) % n];
            float dx = p1.X - p0.X, dy = p1.Y - p0.Y;
            float len = Hypot(dx, dy);
            if (len < 1e-5f) continue;

            float ux = dx / len, uy = dy / len;
            float vx = -uy, vy = ux;
            float minU = float.PositiveInfinity, maxU = float.NegativeInfinity;
            float minV = float.PositiveInfinity, maxV = float.NegativeInfinity;
            foreach (var p in hull)
            {
                float u = p.X * ux + p.Y * uy;
                float v = p.X * vx + p.Y * vy;
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }

            float w = MathF.Max(1f, maxU - minU);
            float h = MathF.Max(1f, maxV - minV);
            float area = w * h;
            if (area < bestArea)
            {
                bestArea = area;
                float cu = (minU + maxU) * 0.5f;
                float cv = (minV + maxV) * 0.5f;
                best = new OrientedRect(cu * ux + cv * vx, cu * uy + cv * vy, ux, uy, w, h);
            }
        }
        return best;
    }

    private static float BoxScoreFast(float[] prob, int w, int h, PointF[] poly)
    {
        float xmin = float.PositiveInfinity, xmax = float.NegativeInfinity;
        float ymin = float.PositiveInfinity, ymax = float.NegativeInfinity;
        foreach (var p in poly)
        {
            if (p.X < xmin) xmin = p.X;
            if (p.X > xmax) xmax = p.X;
            if (p.Y < ymin) ymin = p.Y;
            if (p.Y > ymax) ymax = p.Y;
        }
        int x0 = Math.Clamp((int)MathF.Floor(xmin), 0, w - 1);
        int x1 = Math.Clamp((int)MathF.Ceiling(xmax), 0, w - 1);
        int y0 = Math.Clamp((int)MathF.Floor(ymin), 0, h - 1);
        int y1 = Math.Clamp((int)MathF.Ceiling(ymax), 0, h - 1);

        float sum = 0f;
        int count = 0;
        for (int y = y0; y <= y1; y++)
        {
            float py = y + 0.5f;
            for (int x = x0; x <= x1; x++)
            {
                if (PointInQuad(x + 0.5f, py, poly))
                {
                    sum += prob[y * w + x];
                    count++;
                }
            }
        }
        if (count == 0)
        {
            float fbSum = 0f;
            int fbCnt = 0;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    fbSum += prob[y * w + x];
                    fbCnt++;
                }
            return fbCnt == 0 ? 0f : fbSum / fbCnt;
        }
        return sum / count;
    }

    private static bool PointInQuad(float px, float py, PointF[] q)
    {
        int pos = 0, neg = 0;
        for (int i = 0; i < 4; i++)
        {
            var a = q[i];
            var b = q[(i + 1) % 4];
            float cross = (b.X - a.X) * (py - a.Y) - (b.Y - a.Y) * (px - a.X);
            if (cross > 0f) pos++;
            else if (cross < 0f) neg++;
        }
        return pos == 0 || neg == 0;
    }

    private static PointF[] OrderPointsClockwise(PointF[] pts)
    {
        var sorted = (PointF[])pts.Clone();
        Array.Sort(sorted, (a, b) =>
        {
            int cmp = a.X.CompareTo(b.X);
            return cmp != 0 ? cmp : a.Y.CompareTo(b.Y);
        });
        var (tl, bl) = sorted[0].Y <= sorted[1].Y ? (sorted[0], sorted[1]) : (sorted[1], sorted[0]);
        var (tr, br) = sorted[2].Y <= sorted[3].Y ? (sorted[2], sorted[3]) : (sorted[3], sorted[2]);
        return [tl, tr, br, bl];
    }

    private static void SortBoxesReadingOrder(List<(PointF[] Quad, float Score)> boxes)
    {
        boxes.Sort((a, b) =>
        {
            int cmp = a.Quad[0].Y.CompareTo(b.Quad[0].Y);
            return cmp != 0 ? cmp : a.Quad[0].X.CompareTo(b.Quad[0].X);
        });
        for (int i = 0; i < boxes.Count - 1; i++)
        {
            for (int j = i; j >= 0; j--)
            {
                if (MathF.Abs(boxes[j + 1].Quad[0].Y - boxes[j].Quad[0].Y) < 10f &&
                    boxes[j + 1].Quad[0].X < boxes[j].Quad[0].X)
                {
                    (boxes[j], boxes[j + 1]) = (boxes[j + 1], boxes[j]);
                }
                else break;
            }
        }
    }

    // ─── CTC Decoder (ported 1:1 from swork-pdf/src/ocr/ctc.rs) ───

    internal sealed class CtcDecoder
    {
        private readonly List<string> _tokens;

        private CtcDecoder(List<string> tokens) => _tokens = tokens;

        public int VocabLength => _tokens.Count;

        public static CtcDecoder FromDictFile(string path) => FromDictString(File.ReadAllText(path, Encoding.UTF8));

        public static CtcDecoder FromDictString(string raw)
        {
            var tokens = new List<string>(18500) { "" }; // index 0 = CTC blank
            foreach (string line in raw.Split('\n'))
                tokens.Add(line.TrimEnd('\r'));
            while (tokens.Count > 1 && tokens[^1].Length == 0)
                tokens.RemoveAt(tokens.Count - 1);
            tokens.Add(" "); // use_space_char = true
            return new CtcDecoder(tokens);
        }

        public (string Text, float Confidence)[] DecodeBatch(float[] data, int batch, int steps, int vocab)
        {
            var output = new (string Text, float Confidence)[batch];
            int strideB = steps * vocab;
            var sb = new StringBuilder();

            for (int b = 0; b < batch; b++)
            {
                sb.Clear();
                int baseB = b * strideB;
                float confSum = 0f;
                int confCnt = 0;
                int prevIdx = 0;

                for (int t = 0; t < steps; t++)
                {
                    int rowStart = baseB + t * vocab;
                    var (bestIdx, bestProb) = ArgmaxAndProb(data, rowStart, vocab);
                    if (bestIdx != 0 && bestIdx != prevIdx && bestIdx < _tokens.Count)
                    {
                        sb.Append(_tokens[bestIdx]);
                        confSum += bestProb;
                        confCnt++;
                    }
                    prevIdx = bestIdx;
                }

                float meanConf = confCnt == 0 ? 0f : confSum / confCnt;
                output[b] = (sb.ToString(), meanConf);
            }
            return output;
        }

        private static (int BestIdx, float BestProb) ArgmaxAndProb(float[] data, int start, int length)
        {
            int bestIdx = 0;
            float bestVal = float.NegativeInfinity;
            float minVal = float.PositiveInfinity;
            float sum = 0f;

            for (int i = 0; i < length; i++)
            {
                float v = data[start + i];
                if (v > bestVal) { bestVal = v; bestIdx = i; }
                if (v < minVal) minVal = v;
                sum += v;
            }

            if (minVal >= -1e-3f && bestVal <= 1f + 1e-3f && MathF.Abs(sum - 1f) <= 0.15f)
                return (bestIdx, Math.Clamp(bestVal, 0f, 1f));

            float expSum = 0f;
            for (int i = 0; i < length; i++)
                expSum += MathF.Exp(data[start + i] - bestVal);
            float prob = expSum > 0f ? 1f / expSum : 0f;
            return (bestIdx, Math.Clamp(prob, 0f, 1f));
        }
    }
}
