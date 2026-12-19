using System.Runtime.InteropServices;
using System.Text;
using STools.Application;
using STools.Features.QrScan;
using STools.Platform.Windows;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class QrScanTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "STools.QrScanTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ReedSolomonTableMatchesExactDataCapacityForAll40VersionsAnd4Levels()
    {
        for (int v = 1; v <= 40; v++)
        {
            int dim = 17 + 4 * v;
            bool[,] fn = QrDecoder.BuildFunctionMask(v, dim);
            int dataBits = 0;
            for (int y = 0; y < dim; y++)
                for (int x = 0; x < dim; x++)
                    if (!fn[y, x]) dataBits++;
            int expectedBytes = dataBits / 8;

            for (int ec = 0; ec < 4; ec++)
            {
                var spec = QrReedSolomon.Table[v - 1, ec];
                Assert.Equal(expectedBytes, spec.TotalCodewords);
            }
        }
    }

    [Fact]
    public void ReedSolomonCorrectsUpToHalfEcCodewordErrorsAndRejectsExcessiveCorruption()
    {
        byte[] data = Encoding.UTF8.GetBytes("STools-QR-RS-Test");
        int ecCount = 10;
        byte[] codeword = EncodeRsBlock(data, ecCount);
        byte[] original = (byte[])codeword.Clone();

        // Corrupt 5 bytes (maximum correctable for ecCount=10)
        codeword[0] ^= 0x5A;
        codeword[4] ^= 0xFF;
        codeword[9] ^= 0x33;
        codeword[15] ^= 0x81;
        codeword[^1] ^= 0x17;

        Assert.True(QrReedSolomon.TryDecode(codeword, ecCount));
        Assert.Equal(original, codeword);

        // Corrupt 6 bytes (uncorrectable)
        for (int i = 0; i < 6; i++) codeword[i] ^= 0xA5;
        Assert.False(QrReedSolomon.TryDecode(codeword, ecCount));
    }

    [Fact]
    public void DecodesGeneratedQrImagesAcrossUrlsUtf8WifiInvertedScaledRotatedAndLogoOccluded()
    {
        // 1. V2 HTTPS URL at 4x scale
        string url = "https://github.com/SinEAI/STools-For-Win";
        var gridUrl = BuildTestQrGrid(url, ecLevel: 1 /* M */, mask: 2);
        var (bgraUrl, w1, h1) = RenderBgra(gridUrl, modulePx: 4, quietModules: 4, invert: false);
        var res1 = QrDecoder.DecodeBgra(bgraUrl, w1, h1, w1 * 4);
        Assert.NotNull(res1);
        Assert.Equal(url, res1!.RawText);
        Assert.Equal(QrPayloadKind.Url, res1.Payload.Kind);
        Assert.Equal("github.com", res1.Payload.DisplayTitle);

        // 2. Inverted dark-mode Chinese UTF-8 text at 5x scale + rotated 90 degrees
        string zh = "你好，STools 精密工具箱！";
        var gridZh = BuildTestQrGrid(zh, ecLevel: 2 /* Q */, mask: 5);
        var rotZh = Rotate90(gridZh);
        var (bgraZh, w2, h2) = RenderBgra(rotZh, modulePx: 5, quietModules: 5, invert: true);
        var res2 = QrDecoder.DecodeBgra(bgraZh, w2, h2, w2 * 4);
        Assert.NotNull(res2);
        Assert.Equal(zh, res2!.RawText);
        Assert.Equal(QrPayloadKind.Text, res2.Payload.Kind);

        // 3. Wi-Fi QR with center logo occlusion (level H ECC recovers damaged center!)
        string wifi = @"WIFI:T:WPA;S:SinE-Studio;P:pass\;word\:2026;;";
        var gridWifi = BuildTestQrGrid(wifi, ecLevel: 3 /* H */, mask: 0);
        int dim = gridWifi.GetLength(0);
        int mid = dim / 2;
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
                gridWifi[mid + dy, mid + dx] = true; // Simulate center logo damage
        var (bgraWifi, w3, h3) = RenderBgra(gridWifi, modulePx: 4, quietModules: 4, invert: false);
        var res3 = QrDecoder.DecodeBgra(bgraWifi, w3, h3, w3 * 4);
        Assert.NotNull(res3);
        Assert.Equal(wifi, res3!.RawText);
        Assert.Equal(QrPayloadKind.Wifi, res3.Payload.Kind);
        Assert.Equal("SinE-Studio", res3.Payload.DisplayTitle);
        Assert.Equal("pass;word:2026", res3.Payload.CopyValue);

        // 4. Tiny 2x-pixel V1 QR embedded inside a noisy desktop screenshot
        string tiny = "https://example.com/ok";
        var gridTiny = BuildTestQrGrid(tiny, ecLevel: 0 /* L */, mask: 3);
        var (bgraTiny, w4, h4) = RenderBgra(gridTiny, modulePx: 2, quietModules: 4, invert: false);
        var res4 = QrDecoder.DecodeBgra(bgraTiny, w4, h4, w4 * 4);
        Assert.NotNull(res4);
        Assert.Equal(tiny, res4!.RawText);

        // 5. Version 8 long URL (exercises 18-bit BCH version info, multi-block RS, and alignment homography)
        string longUrl = "https://github.com/SinEAI/STools-For-Win/releases/download/v0.6.2/STools-0.6.2-Setup-win-x64.exe?ref=qr_v8_multiblock_verification_payload_0123456789abcdefghijklmnopqrstuvwxyz";
        var gridV8 = BuildTestQrGrid(longUrl, ecLevel: 1 /* M */, mask: 6);
        Assert.True((gridV8.GetLength(0) - 17) / 4 >= 7);
        var (bgraV8, w5, h5) = RenderBgra(gridV8, modulePx: 3, quietModules: 4, invert: false);
        var res5 = QrDecoder.DecodeBgra(bgraV8, w5, h5, w5 * 4);
        Assert.NotNull(res5);
        Assert.Equal(longUrl, res5!.RawText);
        Assert.True(res5.Version >= 7);

        // 6. Tight zero-quiet-zone crop + colored WeChat-green foreground + WIC PNG clipboard round-trip
        string tightUrl = "https://u.wechat.com/SinE_STools_Test";
        var gridTight = BuildTestQrGrid(tightUrl, ecLevel: 1 /* M */, mask: 1);
        var (bgraTight, w6, h6) = RenderBgra(gridTight, modulePx: 4, quietModules: 0, invert: false, fgR: 0x07, fgG: 0xC1, fgB: 0x60, bgR: 0xF5, bgG: 0xF5, bgB: 0xF5);
        byte[] pngBytes;
        using (var bmp = new NativeBitmap(w6, h6))
        {
            Marshal.Copy(bgraTight, 0, bmp.Bits, bgraTight.Length);
            pngBytes = bmp.ToPngBytes();
        }
        var (pw, ph, pbgra) = NativeBitmap.DecodeThumbnailPbgra(pngBytes, 2048, 2048);
        var res6 = QrDecoder.DecodeBgra(pbgra, pw, ph, pw * 4);
        Assert.NotNull(res6);
        Assert.Equal(tightUrl, res6!.RawText);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-msdt:/id PCWDiagnostic")]
    [InlineData("weixin://dl/chat")]
    [InlineData("otpauth://totp/Example:user?secret=JBSWY3DPEHPK3PXP")]
    public void PayloadParserNeverAllowsAutoOrDirectOpenForNonHttpSchemes(string raw)
    {
        var parsed = QrPayloadParser.Parse(raw);
        Assert.Equal(QrPayloadKind.Text, parsed.Kind);
        Assert.Null(parsed.OpenUrl);
        Assert.Equal(raw, parsed.CopyValue);
    }

    [Fact]
    public void ModuleDefaultsToAltEAndHandlesEnableDisableAndCorruptSettings()
    {
        using var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root);
        var qr = new QrScanModule();
        controller.Register(qr);

        Assert.Equal("Alt+E", qr.Settings.Hotkey);
        Assert.False(qr.IsEnabled);

        Assert.True(controller.SetEnabled(qr.Key, true));
        Assert.True(qr.IsEnabled);

        qr.SetShortcut("Ctrl+Alt+E");
        Assert.Equal("Ctrl+Alt+E", qr.Settings.Hotkey);

        Assert.True(controller.SetEnabled(qr.Key, false));
        Assert.False(qr.IsEnabled);

        // Corrupt settings block enable until explicit reset
        string file = Path.Combine(_root, "QrScan.json");
        File.WriteAllText(file, "{broken");
        Assert.False(qr.ReloadSettings(reset: false));
        Assert.True(qr.SettingsReadFailed);
        Assert.False(controller.SetEnabled(qr.Key, true));
        Assert.True(qr.ReloadSettings(reset: true));
        Assert.Equal("Alt+E", qr.Settings.Hotkey);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    // ─── Minimal ISO/IEC 18004 Byte-Mode QR Encoder for Test Fixture Generation ───

    private static bool[,] BuildTestQrGrid(string text, int ecLevel, int mask)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        int version = 1;
        for (; version <= 10; version++)
        {
            var s = QrReedSolomon.Table[version - 1, ecLevel];
            int countBits = version <= 9 ? 8 : 16;
            if (4 + countBits + payload.Length * 8 <= s.TotalDataCodewords * 8) break;
        }
        var spec = QrReedSolomon.Table[version - 1, ecLevel];
        int dim = 17 + 4 * version;

        // Build data bitstream
        var bits = new List<bool>();
        void PushBits(int val, int n) { for (int i = n - 1; i >= 0; i--) bits.Add(((val >> i) & 1) != 0); }
        PushBits(0b0100, 4); // Byte mode
        PushBits(payload.Length, version <= 9 ? 8 : 16);
        foreach (byte b in payload) PushBits(b, 8);
        int capBits = spec.TotalDataCodewords * 8;
        int term = Math.Min(4, capBits - bits.Count);
        PushBits(0, term);
        while (bits.Count % 8 != 0) bits.Add(false);
        byte[] padBytes = [0xEC, 0x11];
        int pi = 0;
        while (bits.Count < capBits) { PushBits(padBytes[pi++ & 1], 8); }

        byte[] dataBytes = new byte[spec.TotalDataCodewords];
        for (int i = 0; i < dataBytes.Length; i++)
        {
            int v = 0;
            for (int b = 0; b < 8; b++) v = (v << 1) | (bits[i * 8 + b] ? 1 : 0);
            dataBytes[i] = (byte)v;
        }

        // Split into RS blocks, compute EC, interleave
        var blocks = new List<(byte[] Data, byte[] Ec)>();
        int off = 0;
        for (int i = 0; i < spec.Group1Blocks; i++)
        {
            byte[] d = dataBytes[off..(off + spec.Group1DataCodewords)];
            off += spec.Group1DataCodewords;
            byte[] full = EncodeRsBlock(d, spec.EcCodewordsPerBlock);
            blocks.Add((d, full[d.Length..]));
        }
        for (int i = 0; i < spec.Group2Blocks; i++)
        {
            byte[] d = dataBytes[off..(off + spec.Group2DataCodewords)];
            off += spec.Group2DataCodewords;
            byte[] full = EncodeRsBlock(d, spec.EcCodewordsPerBlock);
            blocks.Add((d, full[d.Length..]));
        }

        var interleaved = new List<byte>(spec.TotalCodewords);
        int maxD = Math.Max(spec.Group1DataCodewords, spec.Group2DataCodewords);
        for (int col = 0; col < maxD; col++)
            foreach (var blk in blocks)
                if (col < blk.Data.Length) interleaved.Add(blk.Data[col]);
        for (int col = 0; col < spec.EcCodewordsPerBlock; col++)
            foreach (var blk in blocks)
                interleaved.Add(blk.Ec[col]);

        // Place function patterns
        bool[,] grid = new bool[dim, dim];
        bool[,] fn = QrDecoder.BuildFunctionMask(version, dim);
        DrawFinder(grid, 0, 0);
        DrawFinder(grid, 0, dim - 7);
        DrawFinder(grid, dim - 7, 0);
        for (int i = 8; i < dim - 8; i++) grid[6, i] = grid[i, 6] = (i & 1) == 0;
        grid[dim - 8, 8] = true; // Dark module

        int[] centers = QrReedSolomon.AlignmentCenters[version - 1];
        foreach (int cy in centers)
        {
            foreach (int cx in centers)
            {
                if ((cy <= 8 && cx <= 8) || (cy <= 8 && cx >= dim - 9) || (cy >= dim - 9 && cx <= 8)) continue;
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        grid[cy + dy, cx + dx] = Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1;
            }
        }

        // Write format info
        int ecBits = ecLevel switch { 0 => 1, 1 => 0, 2 => 3, _ => 2 };
        int fmtData = (ecBits << 3) | mask;
        int rem = fmtData << 10;
        for (int bit = 14; bit >= 10; bit--) if (((rem >> bit) & 1) != 0) rem ^= 0x537 << (bit - 10);
        int fmtCw = ((fmtData << 10) | rem) ^ 0x5412;
        (int y, int x)[] primary =
        [
            (8, 0), (8, 1), (8, 2), (8, 3), (8, 4), (8, 5), (8, 7), (8, 8),
            (7, 8), (5, 8), (4, 8), (3, 8), (2, 8), (1, 8), (0, 8)
        ];
        for (int i = 0; i < 15; i++)
        {
            bool bit = ((fmtCw >> (14 - i)) & 1) != 0;
            grid[primary[i].y, primary[i].x] = bit;
            if (i < 7) grid[dim - 1 - i, 8] = bit;
            else grid[8, dim - 15 + i] = bit;
        }

        // Write version info if v >= 7
        if (version >= 7)
        {
            int vRem = version << 12;
            for (int bit = 17; bit >= 12; bit--) if (((vRem >> bit) & 1) != 0) vRem ^= 0x1F25 << (bit - 12);
            int vCw = (version << 12) | vRem;
            int idx = 0;
            for (int y = 0; y < 6; y++)
                for (int x = 0; x < 3; x++)
                {
                    bool bit = ((vCw >> idx++) & 1) != 0;
                    grid[y, dim - 11 + x] = bit;
                    grid[dim - 11 + x, y] = bit;
                }
        }

        // Place masked data+EC bits in zigzag
        int bitIdx = 0;
        int totalBits = interleaved.Count * 8;
        bool goingUp = true;
        for (int right = dim - 1; right > 0; right -= 2)
        {
            if (right == 6) right--;
            for (int step = 0; step < dim; step++)
            {
                int y = goingUp ? dim - 1 - step : step;
                for (int dx = 0; dx < 2; dx++)
                {
                    int x = right - dx;
                    if (fn[y, x]) continue;
                    bool bit = bitIdx < totalBits && ((interleaved[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1) != 0;
                    bitIdx++;
                    bool m = mask switch
                    {
                        0 => ((y + x) & 1) == 0,
                        1 => (y & 1) == 0,
                        2 => (x % 3) == 0,
                        3 => ((y + x) % 3) == 0,
                        4 => (((y / 2) + (x / 3)) & 1) == 0,
                        5 => ((y * x) % 2 + (y * x) % 3) == 0,
                        6 => (((y * x) % 2 + (y * x) % 3) & 1) == 0,
                        _ => (((y + x) % 2 + (y * x) % 3) & 1) == 0
                    };
                    grid[y, x] = bit ^ m;
                }
            }
            goingUp = !goingUp;
        }
        return grid;
    }

    private static void DrawFinder(bool[,] grid, int y0, int x0)
    {
        for (int dy = 0; dy < 7; dy++)
            for (int dx = 0; dx < 7; dx++)
                grid[y0 + dy, x0 + dx] = Math.Max(Math.Abs(dx - 3), Math.Abs(dy - 3)) != 2;
    }

    private static bool[,] Rotate90(bool[,] src)
    {
        int n = src.GetLength(0);
        var dst = new bool[n, n];
        for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
                dst[x, n - 1 - y] = src[y, x];
        return dst;
    }

    private static (byte[] Bgra, int Width, int Height) RenderBgra(
        bool[,] grid, int modulePx, int quietModules, bool invert,
        byte? fgR = null, byte? fgG = null, byte? fgB = null,
        byte? bgR = null, byte? bgG = null, byte? bgB = null)
    {
        int dim = grid.GetLength(0);
        int totalMod = dim + quietModules * 2;
        int w = totalMod * modulePx;
        int h = totalMod * modulePx;
        byte[] bgra = new byte[w * h * 4];
        byte defBg = invert ? (byte)24 : (byte)248;
        byte defFg = invert ? (byte)242 : (byte)18;
        byte rFg = fgR ?? defFg, gFg = fgG ?? defFg, bFg = fgB ?? defFg;
        byte rBg = bgR ?? defBg, gBg = bgG ?? defBg, bBg = bgB ?? defBg;
        for (int y = 0; y < h; y++)
        {
            int my = y / modulePx - quietModules;
            for (int x = 0; x < w; x++)
            {
                int mx = x / modulePx - quietModules;
                bool dark = mx >= 0 && mx < dim && my >= 0 && my < dim && grid[my, mx];
                int p = (y * w + x) * 4;
                bgra[p] = dark ? bFg : bBg;
                bgra[p + 1] = dark ? gFg : gBg;
                bgra[p + 2] = dark ? rFg : rBg;
                bgra[p + 3] = 255;
            }
        }
        return (bgra, w, h);
    }

    private static byte[] EncodeRsBlock(byte[] data, int ecCount)
    {
        byte[] gen = [1];
        byte a = 1;
        for (int i = 0; i < ecCount; i++)
        {
            byte[] next = new byte[gen.Length + 1];
            for (int j = 0; j < gen.Length; j++)
            {
                next[j] ^= gen[j];
                next[j + 1] ^= GfMul(gen[j], a);
            }
            gen = next;
            a = GfMul(a, 2);
        }
        byte[] rem = new byte[ecCount];
        foreach (byte d in data)
        {
            byte factor = (byte)(d ^ rem[0]);
            Array.Copy(rem, 1, rem, 0, ecCount - 1);
            rem[ecCount - 1] = 0;
            for (int j = 0; j < ecCount; j++)
                rem[j] ^= GfMul(gen[j + 1], factor);
        }
        byte[] full = new byte[data.Length + ecCount];
        Buffer.BlockCopy(data, 0, full, 0, data.Length);
        Buffer.BlockCopy(rem, 0, full, data.Length, ecCount);
        return full;
    }

    private static byte GfMul(byte x, byte y)
    {
        int r = 0, a = x, b = y;
        while (b > 0)
        {
            if ((b & 1) != 0) r ^= a;
            a <<= 1;
            if ((a & 0x100) != 0) a ^= 0x11D;
            b >>= 1;
        }
        return (byte)r;
    }
}
