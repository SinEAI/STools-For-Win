namespace STools.Features.QrScan;

internal readonly record struct EcBlocks(int EcCodewordsPerBlock, int Group1Blocks, int Group1DataCodewords, int Group2Blocks = 0, int Group2DataCodewords = 0)
{
    public int TotalBlocks => Group1Blocks + Group2Blocks;
    public int TotalDataCodewords => Group1Blocks * Group1DataCodewords + Group2Blocks * Group2DataCodewords;
    public int TotalCodewords => TotalDataCodewords + TotalBlocks * EcCodewordsPerBlock;
}

/// <summary>
/// Pure-managed GF(256) Reed-Solomon decoder (ISO/IEC 18004 primitive polynomial 0x11D)
/// and complete Version 1-40 error-correction tables.
/// </summary>
internal static class QrReedSolomon
{
    private static readonly byte[] Exp = new byte[512];
    private static readonly byte[] Log = new byte[256];

    static QrReedSolomon()
    {
        int x = 1;
        for (int i = 0; i < 255; i++)
        {
            Exp[i] = (byte)x;
            Log[x] = (byte)i;
            x <<= 1;
            if ((x & 0x100) != 0) x ^= 0x11D;
        }
        for (int i = 255; i < 512; i++)
            Exp[i] = Exp[i - 255];
    }

    private static byte Mul(byte a, byte b) => (a == 0 || b == 0) ? (byte)0 : Exp[Log[a] + Log[b]];
    private static byte Inv(byte a) => Exp[255 - Log[a]];

    private static byte EvalPoly(ReadOnlySpan<byte> poly, byte x)
    {
        byte y = poly[0];
        for (int i = 1; i < poly.Length; i++)
            y = (byte)(Mul(y, x) ^ poly[i]);
        return y;
    }

    /// <summary>
    /// Decodes a single QR Reed-Solomon block in place.
    /// Returns true if valid (with 0..ecCount/2 byte errors corrected), false if uncorrectable.
    /// </summary>
    public static bool TryDecode(byte[] codeword, int ecCount)
    {
        int n = codeword.Length;
        if (ecCount <= 0 || ecCount >= n) return false;

        byte[] syndromes = new byte[ecCount];
        bool hasError = false;
        for (int i = 0; i < ecCount; i++)
        {
            byte s = EvalPoly(codeword, Exp[i]);
            syndromes[i] = s;
            if (s != 0) hasError = true;
        }
        if (!hasError) return true;

        // Berlekamp-Massey for error locator polynomial sigma(x) = 1 + sigma_1*x + ... + sigma_L*x^L
        byte[] sigma = new byte[ecCount + 1];
        byte[] prevSigma = new byte[ecCount + 1];
        byte[] temp = new byte[ecCount + 1];
        sigma[0] = 1;
        prevSigma[0] = 1;
        int L = 0;
        int m = 1;
        byte b = 1;

        for (int r = 0; r < ecCount; r++)
        {
            byte d = syndromes[r];
            for (int i = 1; i <= L; i++)
                d ^= Mul(sigma[i], syndromes[r - i]);

            if (d == 0)
            {
                m++;
            }
            else
            {
                Array.Copy(sigma, temp, ecCount + 1);
                byte coef = Mul(d, Inv(b));
                for (int i = 0; i <= ecCount - m; i++)
                {
                    if (prevSigma[i] != 0)
                        sigma[i + m] ^= Mul(coef, prevSigma[i]);
                }
                if (2 * L <= r)
                {
                    L = r + 1 - L;
                    Array.Copy(temp, prevSigma, ecCount + 1);
                    b = d;
                    m = 1;
                }
                else
                {
                    m++;
                }
            }
        }

        if (L == 0 || L * 2 > ecCount) return false;

        // Chien search: find roots X_k^{-1} of sigma(x)
        int[] errorPos = new int[L];
        byte[] xInv = new byte[L];
        int found = 0;
        for (int i = 0; i < n; i++)
        {
            // Position i corresponds to power (n - 1 - i); X_k = alpha^(n - 1 - i), X_k^-1 = alpha^(255 - (n - 1 - i))
            int power = n - 1 - i;
            byte xiInv = Exp[(255 - (power % 255)) % 255];
            byte val = sigma[0];
            byte xp = xiInv;
            for (int j = 1; j <= L; j++)
            {
                if (sigma[j] != 0) val ^= Mul(sigma[j], xp);
                xp = Mul(xp, xiInv);
            }
            if (val == 0)
            {
                if (found >= L) return false;
                errorPos[found] = i;
                xInv[found] = xiInv;
                found++;
            }
        }
        if (found != L) return false;

        // Error evaluator polynomial omega(x) = S(x) * sigma(x) mod x^ecCount
        byte[] omega = new byte[ecCount];
        for (int i = 0; i < ecCount; i++)
        {
            byte sum = 0;
            int maxJ = Math.Min(i, L);
            for (int j = 0; j <= maxJ; j++)
                sum ^= Mul(syndromes[i - j], sigma[j]);
            omega[i] = sum;
        }

        // Forney algorithm (first consecutive root = alpha^0 = 1 -> e_k = X_k * omega(X_k^-1) / sigma'(X_k^-1))
        for (int k = 0; k < L; k++)
        {
            byte xiInv = xInv[k];
            byte xi = Inv(xiInv);

            byte num = 0;
            byte xp = 1;
            for (int j = 0; j < ecCount; j++)
            {
                if (omega[j] != 0) num ^= Mul(omega[j], xp);
                xp = Mul(xp, xiInv);
            }

            // Formal derivative in GF(2^8): odd terms j = 1, 3, 5, ...
            byte den = 0;
            byte xiInv2 = Mul(xiInv, xiInv);
            xp = 1;
            for (int j = 1; j <= L; j += 2)
            {
                if (sigma[j] != 0) den ^= Mul(sigma[j], xp);
                xp = Mul(xp, xiInv2);
            }
            if (den == 0) return false;

            byte magnitude = Mul(xi, Mul(num, Inv(den)));
            codeword[errorPos[k]] ^= magnitude;
        }

        // Re-verify all syndromes are zero after correction
        for (int i = 0; i < ecCount; i++)
        {
            if (EvalPoly(codeword, Exp[i]) != 0)
                return false;
        }
        return true;
    }

    // Complete ISO/IEC 18004 Table 9: [version 1..40, ecLevel 0=L, 1=M, 2=Q, 3=H]
    internal static readonly EcBlocks[,] Table =
    {
        // v1
        { new(7,1,19), new(10,1,16), new(13,1,13), new(17,1,9) },
        // v2
        { new(10,1,34), new(16,1,28), new(22,1,22), new(28,1,16) },
        // v3
        { new(15,1,55), new(26,1,44), new(18,2,17), new(22,2,13) },
        // v4
        { new(20,1,80), new(18,2,32), new(26,2,24), new(16,4,9) },
        // v5
        { new(26,1,108), new(24,2,43), new(18,2,15,2,16), new(22,2,11,2,12) },
        // v6
        { new(18,2,68), new(16,4,27), new(24,4,19), new(28,4,15) },
        // v7
        { new(20,2,78), new(18,4,31), new(18,2,14,4,15), new(26,4,13,1,14) },
        // v8
        { new(24,2,97), new(22,2,38,2,39), new(22,4,18,2,19), new(26,4,14,2,15) },
        // v9
        { new(30,2,116), new(22,3,36,2,37), new(20,4,16,4,17), new(24,4,12,4,13) },
        // v10
        { new(18,2,68,2,69), new(26,4,43,1,44), new(24,6,19,2,20), new(28,6,15,2,16) },
        // v11
        { new(20,4,81), new(30,1,50,4,51), new(28,4,22,4,23), new(24,3,12,8,13) },
        // v12
        { new(24,2,92,2,93), new(22,6,36,2,37), new(26,4,20,6,21), new(28,7,14,4,15) },
        // v13
        { new(26,4,107), new(22,8,37,1,38), new(24,8,20,4,21), new(22,12,11,4,12) },
        // v14
        { new(30,3,115,1,116), new(24,4,40,5,41), new(20,11,16,5,17), new(24,11,12,5,13) },
        // v15
        { new(22,5,87,1,88), new(24,5,41,5,42), new(30,5,24,7,25), new(24,11,12,7,13) },
        // v16
        { new(24,5,98,1,99), new(28,7,45,3,46), new(24,15,19,2,20), new(30,3,15,13,16) },
        // v17
        { new(28,1,107,5,108), new(28,10,46,1,47), new(28,1,22,15,23), new(28,2,14,17,15) },
        // v18
        { new(30,5,120,1,121), new(26,9,43,4,44), new(28,17,22,1,23), new(28,2,14,19,15) },
        // v19
        { new(28,3,113,4,114), new(26,3,44,11,45), new(26,17,21,4,22), new(26,9,13,16,14) },
        // v20
        { new(28,3,107,5,108), new(26,3,41,13,42), new(30,15,24,5,25), new(28,15,15,10,16) },
        // v21
        { new(28,4,116,4,117), new(26,17,42), new(28,17,22,6,23), new(30,19,16,6,17) },
        // v22
        { new(28,2,111,7,112), new(28,17,46), new(30,7,24,16,25), new(24,34,13) },
        // v23
        { new(30,4,121,5,122), new(28,4,47,14,48), new(30,11,24,14,25), new(30,16,15,14,16) },
        // v24
        { new(30,6,117,4,118), new(28,6,45,14,46), new(30,11,24,16,25), new(30,30,16,2,17) },
        // v25
        { new(26,8,106,4,107), new(28,8,47,13,48), new(30,7,24,22,25), new(30,22,15,13,16) },
        // v26
        { new(28,10,114,2,115), new(28,19,46,4,47), new(28,28,22,6,23), new(30,33,16,4,17) },
        // v27
        { new(30,8,122,4,123), new(28,22,45,3,46), new(30,8,23,26,24), new(30,12,15,28,16) },
        // v28
        { new(30,3,117,10,118), new(28,3,45,23,46), new(30,4,24,31,25), new(30,11,15,31,16) },
        // v29
        { new(30,7,116,7,117), new(28,21,45,7,46), new(30,1,23,37,24), new(30,19,15,26,16) },
        // v30
        { new(30,5,115,10,116), new(28,19,47,10,48), new(30,15,24,25,25), new(30,23,15,25,16) },
        // v31
        { new(30,13,115,3,116), new(28,2,46,29,47), new(30,42,24,1,25), new(30,23,15,28,16) },
        // v32
        { new(30,17,115), new(28,10,46,23,47), new(30,10,24,35,25), new(30,19,15,35,16) },
        // v33
        { new(30,17,115,1,116), new(28,14,46,21,47), new(30,29,24,19,25), new(30,11,15,46,16) },
        // v34
        { new(30,13,115,6,116), new(28,14,46,23,47), new(30,44,24,7,25), new(30,59,16,1,17) },
        // v35
        { new(30,12,121,7,122), new(28,12,47,26,48), new(30,39,24,14,25), new(30,22,15,41,16) },
        // v36
        { new(30,6,121,14,122), new(28,6,47,34,48), new(30,46,24,10,25), new(30,2,15,64,16) },
        // v37
        { new(30,17,122,4,123), new(28,29,46,14,47), new(30,49,24,10,25), new(30,24,15,46,16) },
        // v38
        { new(30,4,122,18,123), new(28,13,46,32,47), new(30,48,24,14,25), new(30,42,15,32,16) },
        // v39
        { new(30,20,117,4,118), new(28,40,47,7,48), new(30,43,24,22,25), new(30,10,15,67,16) },
        // v40
        { new(30,19,118,6,119), new(28,18,47,31,48), new(30,34,24,34,25), new(30,20,15,61,16) }
    };

    // ISO/IEC 18004 Annex E alignment pattern center coordinates for versions 1..40
    internal static readonly int[][] AlignmentCenters =
    [
        [],
        [6, 18], [6, 22], [6, 26], [6, 30], [6, 34],
        [6, 22, 38], [6, 24, 42], [6, 26, 46], [6, 28, 50], [6, 30, 54],
        [6, 32, 58], [6, 34, 62], [6, 26, 46, 66], [6, 26, 48, 70], [6, 26, 50, 74],
        [6, 30, 54, 78], [6, 30, 56, 82], [6, 30, 58, 86], [6, 34, 62, 90],
        [6, 28, 50, 72, 94], [6, 26, 50, 74, 98], [6, 30, 54, 78, 102], [6, 28, 54, 80, 106], [6, 32, 58, 84, 110],
        [6, 30, 58, 86, 114], [6, 34, 62, 90, 118], [6, 26, 50, 74, 98, 122], [6, 30, 54, 78, 102, 126], [6, 26, 52, 78, 104, 130],
        [6, 30, 56, 82, 108, 134], [6, 34, 60, 86, 112, 138], [6, 30, 58, 86, 114, 142], [6, 34, 62, 90, 118, 146],
        [6, 30, 54, 78, 102, 126, 150], [6, 24, 50, 76, 102, 128, 154], [6, 28, 54, 80, 106, 132, 158],
        [6, 32, 58, 84, 110, 136, 162], [6, 26, 54, 82, 110, 138, 166], [6, 30, 58, 86, 114, 142, 170]
    ];
}
