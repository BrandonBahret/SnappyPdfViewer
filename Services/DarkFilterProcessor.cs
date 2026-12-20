using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>
/// CPU-side dark reading mode color transform. Kept separate from PDFium rasterization so a
/// previously rendered raw page can be re-toned for a new slider value without re-rasterizing.
/// </summary>
internal static class DarkFilterProcessor
{
    private static readonly Vector256<byte> ChannelBMask = CreateChannelMask(0);
    private static readonly Vector256<byte> ChannelGMask = CreateChannelMask(1);
    private static readonly Vector256<byte> ChannelRMask = CreateChannelMask(2);
    private static readonly Vector256<byte> PackBgraMask = CreatePackMask();

    private static Vector256<byte> CreateChannelMask(int channel)
    {
        Span<byte> mask = stackalloc byte[32];
        for (int pixel = 0; pixel < 8; pixel++)
        {
            int o = pixel * 4;
            // PSHUFB indices are relative to each 128-bit lane, so pixels 4..7 reuse 0..15.
            mask[o] = (byte)(((pixel & 3) * 4) + channel);
            mask[o + 1] = 0x80;
            mask[o + 2] = 0x80;
            mask[o + 3] = 0x80;
        }
        return Vector256.LoadUnsafe(ref mask[0]);
    }

    private static Vector256<byte> CreatePackMask()
    {
        // PackUnsignedSaturate leaves each 128-bit lane grouped as B[0..3], G[0..3],
        // R[0..3], A[0..3]. Transpose those four byte groups into interleaved BGRA pixels.
        ReadOnlySpan<byte> mask = stackalloc byte[32]
        {
            0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15,
            0, 4, 8, 12, 1, 5, 9, 13, 2, 6, 10, 14, 3, 7, 11, 15
        };
        return Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(mask));
    }

    private static void StorePackedBgra(
        ref byte destination,
        Vector256<int> b,
        Vector256<int> g,
        Vector256<int> r,
        Vector256<int> alpha)
    {
        Vector256<ushort> bg = Avx2.PackUnsignedSaturate(b, g);
        Vector256<ushort> ra = Avx2.PackUnsignedSaturate(r, alpha);
        // Values are 0..255, so reinterpreting as signed words is exact before the 16->8 pack.
        Vector256<byte> packed = Avx2.PackUnsignedSaturate(bg.AsInt16(), ra.AsInt16());
        Vector256.StoreUnsafe(Avx2.Shuffle(packed, PackBgraMask), ref destination);
    }

    /// <summary>
    /// Applies the dark filter from <paramref name="source"/> into <paramref name="destination"/>.
    /// Both buffers may be the same array (in-place transform). Pixels are BGRA32.
    /// </summary>
    internal static void Apply(
        byte[] source,
        byte[] destination,
        int byteLength,
        DarkFilterSettings? settings)
    {
        var filter = settings ?? DarkFilterSettings.PresetGraphite();
        int minOut = Math.Clamp(filter.BackgroundLevel, 0, 80);
        int maxOut = Math.Clamp(filter.TextLevel, Math.Max(minOut + 40, 150), 255);
        double range = maxOut - minOut;
        double contrast = Math.Clamp(filter.Contrast, 0.6, 1.6);
        double warmth = Math.Clamp(filter.Warmth, 0.0, 1.0);
        bool grayscale = filter.Grayscale;

        // Luminance mapping table, shared by neutral and chromatic pixels.
        var lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            double inv = (255 - v) / 255.0;
            double contrasted = ((inv - 0.5) * contrast) + 0.5;
            if (contrasted < 0) contrasted = 0;
            else if (contrasted > 1) contrasted = 1;
            lut[v] = (byte)Math.Round(minOut + contrasted * range);
        }

        // Integer fixed-point warmth multipliers avoid floating point in the pixel loop.
        // Neutral (no warmth) uses 256 so the same shift path is exact with no branch.
        bool applyWarmth = warmth > 0.001;
        int rMul = applyWarmth ? (int)Math.Round((1.0 + warmth * 0.12) * 256.0) : 256;
        int gMul = applyWarmth ? (int)Math.Round((1.0 - warmth * 0.02) * 256.0) : 256;
        int bMul = applyWarmth ? (int)Math.Round((1.0 - warmth * 0.30) * 256.0) : 256;

        // For chromatic pixels, the original HSL-style transform simplifies exactly to:
        //   out = lut[L] + (2*c - sum) * f(L) / (2 * (255 - |sum - 255|)),  sum = max + min
        // Precompute a fixed-point multiplier per possible sum (0..510) so the pixel loop
        // needs no divisions, only a multiply and shift.
        var chromaScale = new int[511];
        for (int sum = 0; sum <= 510; sum++)
        {
            int l = sum >> 1;
            int m = lut[l];
            int f = 255 - Math.Abs(2 * m - 255);
            int den = 255 - Math.Abs(sum - 255);
            chromaScale[sum] = den > 0 ? (f << 16) / (2 * den) : 0;
        }

        int limit = Math.Min(byteLength, Math.Min(source.Length, destination.Length));
        limit &= ~3; // whole BGRA pixels only

        if (Avx2.IsSupported)
        {
            int vectorLimit = limit & ~31; // eight pixels per 256-bit vector
            if (grayscale)
            {
                if (vectorLimit > 0)
                    ApplyGrayscaleAvx2(source, destination, vectorLimit, lut, rMul, gMul, bMul);
                if (vectorLimit < limit)
                    ApplyGrayscaleScalar(source, destination, vectorLimit, limit, lut, rMul, gMul, bMul);
            }
            else
            {
                if (vectorLimit > 0)
                    ApplyColorAvx2(source, destination, vectorLimit, lut, chromaScale, rMul, gMul, bMul);
                if (vectorLimit < limit)
                    ApplyColorScalar(source, destination, vectorLimit, limit, lut, chromaScale, rMul, gMul, bMul);
            }
            return;
        }

        if (grayscale)
            ApplyGrayscaleScalar(source, destination, 0, limit, lut, rMul, gMul, bMul);
        else
            ApplyColorScalar(source, destination, 0, limit, lut, chromaScale, rMul, gMul, bMul);
    }

    private static void ApplyGrayscaleAvx2(
        byte[] source,
        byte[] destination,
        int limit,
        byte[] lut,
        int rMul,
        int gMul,
        int bMul)
    {
        var v77 = Vector256.Create(77);
        var v150 = Vector256.Create(150);
        var v29 = Vector256.Create(29);
        var vRMul = Vector256.Create(rMul);
        var vGMul = Vector256.Create(gMul);
        var vBMul = Vector256.Create(bMul);
        var v255 = Vector256.Create(255);
        Span<int> idx = stackalloc int[8];

        for (int i = 0; i < limit; i += 32)
        {
            Vector256<byte> pixels = Vector256.LoadUnsafe(ref source[i]);
            Vector256<int> b = Avx2.Shuffle(pixels, ChannelBMask).AsInt32();
            Vector256<int> g = Avx2.Shuffle(pixels, ChannelGMask).AsInt32();
            Vector256<int> r = Avx2.Shuffle(pixels, ChannelRMask).AsInt32();

            Vector256<int> luma = Avx2.ShiftRightLogical(
                Avx2.Add(
                    Avx2.Add(Avx2.MultiplyLow(r, v77), Avx2.MultiplyLow(g, v150)),
                    Avx2.MultiplyLow(b, v29)),
                8);
            Vector256.StoreUnsafe(luma, ref idx[0]);
            Vector256<int> mapped = Vector256.Create(
                lut[idx[0]], lut[idx[1]], lut[idx[2]], lut[idx[3]],
                lut[idx[4]], lut[idx[5]], lut[idx[6]], lut[idx[7]]);

            Vector256<int> rOut = Avx2.Min(v255, Avx2.ShiftRightLogical(Avx2.MultiplyLow(mapped, vRMul), 8));
            Vector256<int> gOut = Avx2.Min(v255, Avx2.ShiftRightLogical(Avx2.MultiplyLow(mapped, vGMul), 8));
            Vector256<int> bOut = Avx2.Min(v255, Avx2.ShiftRightLogical(Avx2.MultiplyLow(mapped, vBMul), 8));
            StorePackedBgra(ref destination[i], bOut, gOut, rOut, v255);
        }
    }

    private static void ApplyGrayscaleScalar(
        byte[] source,
        byte[] destination,
        int start,
        int limit,
        byte[] lut,
        int rMul,
        int gMul,
        int bMul)
    {
        var grayR = new byte[256];
        var grayG = new byte[256];
        var grayB = new byte[256];
        for (int l = 0; l < 256; l++)
        {
            int mapped = lut[l];
            grayR[l] = ClampToByte((mapped * rMul) >> 8);
            grayG[l] = ClampToByte((mapped * gMul) >> 8);
            grayB[l] = ClampToByte((mapped * bMul) >> 8);
        }

        for (int i = start; i < limit; i += 4)
        {
            int b = source[i];
            int g = source[i + 1];
            int r = source[i + 2];
            int luma = (r * 77 + g * 150 + b * 29) >> 8;
            destination[i] = grayB[luma];
            destination[i + 1] = grayG[luma];
            destination[i + 2] = grayR[luma];
            destination[i + 3] = 255;
        }
    }

    private static void ApplyColorAvx2(
        byte[] source,
        byte[] destination,
        int limit,
        byte[] lut,
        int[] chromaScale,
        int rMul,
        int gMul,
        int bMul)
    {
        var vRMul = Vector256.Create(rMul);
        var vGMul = Vector256.Create(gMul);
        var vBMul = Vector256.Create(bMul);
        var vHalf = Vector256.Create(1 << 15);
        var vSix = Vector256.Create(6);
        var vZero = Vector256<int>.Zero;
        var v255 = Vector256.Create(255);

        Span<int> sumBuf = stackalloc int[8];
        Span<int> lBuf = stackalloc int[8];

        for (int i = 0; i < limit; i += 32)
        {
            Vector256<byte> pixels = Vector256.LoadUnsafe(ref source[i]);
            Vector256<int> b = Avx2.Shuffle(pixels, ChannelBMask).AsInt32();
            Vector256<int> g = Avx2.Shuffle(pixels, ChannelGMask).AsInt32();
            Vector256<int> r = Avx2.Shuffle(pixels, ChannelRMask).AsInt32();

            Vector256<int> maxC = Avx2.Max(Avx2.Max(r, g), b);
            Vector256<int> minC = Avx2.Min(Avx2.Min(r, g), b);
            Vector256<int> sum = Avx2.Add(maxC, minC);
            Vector256<int> delta = Avx2.Subtract(maxC, minC);
            Vector256<int> l = Avx2.ShiftRightLogical(sum, 1);

            Vector256.StoreUnsafe(sum, ref sumBuf[0]);
            Vector256.StoreUnsafe(l, ref lBuf[0]);

            Vector256<int> mapped = Vector256.Create(
                lut[lBuf[0]], lut[lBuf[1]], lut[lBuf[2]], lut[lBuf[3]],
                lut[lBuf[4]], lut[lBuf[5]], lut[lBuf[6]], lut[lBuf[7]]);
            Vector256<int> scale = Vector256.Create(
                chromaScale[sumBuf[0]], chromaScale[sumBuf[1]], chromaScale[sumBuf[2]], chromaScale[sumBuf[3]],
                chromaScale[sumBuf[4]], chromaScale[sumBuf[5]], chromaScale[sumBuf[6]], chromaScale[sumBuf[7]]);

            // Neutral pixels (paper, text, anti-aliasing): mapped luminance plus warmth.
            Vector256<int> grayR = Avx2.Min(v255, Avx2.ShiftRightLogical(Avx2.MultiplyLow(mapped, vRMul), 8));
            Vector256<int> grayG = Avx2.Min(v255, Avx2.ShiftRightLogical(Avx2.MultiplyLow(mapped, vGMul), 8));
            Vector256<int> grayB = Avx2.Min(v255, Avx2.ShiftRightLogical(Avx2.MultiplyLow(mapped, vBMul), 8));

            // Chromatic pixels: preserve saturation around the mapped luminance.
            Vector256<int> rn = Avx2.MultiplyLow(Avx2.Subtract(Avx2.Add(r, r), sum), scale);
            Vector256<int> gn = Avx2.MultiplyLow(Avx2.Subtract(Avx2.Add(g, g), sum), scale);
            Vector256<int> bn = Avx2.MultiplyLow(Avx2.Subtract(Avx2.Add(b, b), sum), scale);
            Vector256<int> dr = Avx2.ShiftRightArithmetic(Avx2.Add(rn, vHalf), 16);
            Vector256<int> dg = Avx2.ShiftRightArithmetic(Avx2.Add(gn, vHalf), 16);
            Vector256<int> db = Avx2.ShiftRightArithmetic(Avx2.Add(bn, vHalf), 16);

            Vector256<int> chromaR = Avx2.Max(vZero, Avx2.Min(v255,
                Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(Avx2.Add(mapped, dr), vRMul), 8)));
            Vector256<int> chromaG = Avx2.Max(vZero, Avx2.Min(v255,
                Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(Avx2.Add(mapped, dg), vGMul), 8)));
            Vector256<int> chromaB = Avx2.Max(vZero, Avx2.Min(v255,
                Avx2.ShiftRightArithmetic(Avx2.MultiplyLow(Avx2.Add(mapped, db), vBMul), 8)));

            Vector256<int> chromaMask = Avx2.CompareGreaterThan(delta, vSix);
            Vector256<int> outRVec = Vector256.ConditionalSelect(chromaMask, chromaR, grayR);
            Vector256<int> outGVec = Vector256.ConditionalSelect(chromaMask, chromaG, grayG);
            Vector256<int> outBVec = Vector256.ConditionalSelect(chromaMask, chromaB, grayB);
            StorePackedBgra(ref destination[i], outBVec, outGVec, outRVec, v255);
        }
    }

    private static void ApplyColorScalar(
        byte[] source,
        byte[] destination,
        int start,
        int limit,
        byte[] lut,
        int[] chromaScale,
        int rMul,
        int gMul,
        int bMul)
    {
        var grayR = new byte[256];
        var grayG = new byte[256];
        var grayB = new byte[256];
        var lutR = new int[256];
        var lutG = new int[256];
        var lutB = new int[256];
        for (int l = 0; l < 256; l++)
        {
            int mapped = lut[l];
            int lr = mapped * rMul;
            int lg = mapped * gMul;
            int lb = mapped * bMul;
            lutR[l] = lr;
            lutG[l] = lg;
            lutB[l] = lb;
            grayR[l] = ClampToByte(lr >> 8);
            grayG[l] = ClampToByte(lg >> 8);
            grayB[l] = ClampToByte(lb >> 8);
        }

        const int Half = 1 << 15;
        for (int i = start; i < limit; i += 4)
        {
            int b = source[i];
            int g = source[i + 1];
            int r = source[i + 2];

            if (r == g && g == b)
            {
                destination[i] = grayB[r];
                destination[i + 1] = grayG[r];
                destination[i + 2] = grayR[r];
                destination[i + 3] = 255;
                continue;
            }

            int maxC = r > g ? (r > b ? r : b) : (g > b ? g : b);
            int minC = r < g ? (r < b ? r : b) : (g < b ? g : b);
            int sum = maxC + minC;
            int delta = maxC - minC;
            int l = sum >> 1;

            if (delta <= 6)
            {
                destination[i] = grayB[l];
                destination[i + 1] = grayG[l];
                destination[i + 2] = grayR[l];
                destination[i + 3] = 255;
                continue;
            }

            int sc = chromaScale[sum];
            int rn = (2 * r - sum) * sc;
            int gn = (2 * g - sum) * sc;
            int bn = (2 * b - sum) * sc;
            int dr = (rn + Half) >> 16;
            int dg = (gn + Half) >> 16;
            int db = (bn + Half) >> 16;

            r = (lutR[l] + dr * rMul) >> 8;
            g = (lutG[l] + dg * gMul) >> 8;
            b = (lutB[l] + db * bMul) >> 8;

            destination[i] = ClampToByte(b);
            destination[i + 1] = ClampToByte(g);
            destination[i + 2] = ClampToByte(r);
            destination[i + 3] = 255;
        }
    }

    private static byte ClampToByte(int value) => (byte)(value < 0 ? 0 : (value > 255 ? 255 : value));
}
