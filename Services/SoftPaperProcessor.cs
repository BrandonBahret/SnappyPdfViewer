using SnappyPdfViewer.Models;

namespace SnappyPdfViewer.Services;

/// <summary>
/// CPU-side Soft Paper transform. Runs on the page-cache worker against cached raw PDFium
/// rasters, the same way dark reading mode does, so the viewport only ever composites ordinary
/// cached bitmaps. This avoids the stale-tile/black-seam artifacts that a whole-canvas GPU
/// <c>Effect</c> produced while scrolling.
/// </summary>
internal static class SoftPaperProcessor
{
    private const int TileSize = 256;
    private const double TileLevelsPerSigma = 50.0;
    private static readonly byte[] GrainTile = BuildGrainTile();

    /// <summary>
    /// The deterministic 256x256 grain tile (z-score bytes, 128 = zero) shared with the
    /// video pixel shader so embedded video gets the same paper tooth as the page.
    /// </summary>
    internal static ReadOnlySpan<byte> GrainTileData => GrainTile;

    /// <summary>Applies the Soft Paper look from <paramref name="source"/> into <paramref name="destination"/>.</summary>
    internal static void Apply(
        byte[] source,
        byte[] destination,
        int width,
        int height,
        int stride,
        SoftPaperSettings settings)
    {
        if (width <= 0 || height <= 0) return;

        double strength = Math.Clamp(settings.Strength, 0.0, 1.0);
        if (strength <= 0.0001)
        {
            int copyBytes = Math.Min(Math.Min(source.Length, destination.Length), stride * height);
            Buffer.BlockCopy(source, 0, destination, 0, copyBytes);
            return;
        }

        double warmth = Math.Clamp(settings.Warmth, 0.0, 1.0);
        double peak = Math.Clamp(settings.PaperLevelPercent, 86, 96) / 100.0;
        double grain = Math.Clamp(settings.Grain, 0.0, 1.0);

        // Shader-equivalent ink and paper endpoints, in 0..255 units.
        double paperR = Lerp(0.975, 0.957, warmth) * peak * 255.0;
        double paperG = Lerp(0.968, 0.930, warmth) * peak * 255.0;
        double paperB = Lerp(0.955, 0.876, warmth) * peak * 255.0;
        double inkR = Lerp(0.145, 0.125, warmth) * 255.0;
        double inkG = Lerp(0.150, 0.112, warmth) * 255.0;
        double inkB = Lerp(0.160, 0.098, warmth) * 255.0;

        // Tone mapping depends only on HSL lightness, so precompute it per 0..255 level.
        var mapR = new double[256];
        var mapG = new double[256];
        var mapB = new double[256];
        var grainScale = new double[256];
        for (int l = 0; l < 256; l++)
        {
            double lNorm = l / 255.0;
            double t = Math.Clamp((lNorm - 0.02) * 1.06383, 0.0, 1.0);
            mapR[l] = inkR + (paperR - inkR) * t;
            mapG[l] = inkG + (paperG - inkG) * t;
            mapB[l] = inkB + (paperB - inkB) * t;
            grainScale[l] = 0.022 * 255.0 * grain * (0.32 + 0.68 * t);
        }

        const double ChromaKeep = 0.85;
        var grainTile = GrainTile;

        Parallel.For(0, height, y =>
        {
            int src = y * stride;
            int dst = src;
            int tileRow = (y & (TileSize - 1)) * TileSize;
            for (int x = 0; x < width; x++, src += 4, dst += 4)
            {
                int b = source[src];
                int g = source[src + 1];
                int r = source[src + 2];

                int hi = r > g ? (r > b ? r : b) : (g > b ? g : b);
                int lo = r < g ? (r < b ? r : b) : (g < b ? g : b);
                int sum = hi + lo;
                int lIdx = sum >> 1;
                double lByte = sum * 0.5;

                double mappedR = mapR[lIdx];
                double mappedG = mapG[lIdx];
                double mappedB = mapB[lIdx];

                // Keep chroma around the mapped lightness so links, charts and images keep hue.
                double rgbR = mappedR + (r - lByte) * ChromaKeep;
                double rgbG = mappedG + (g - lByte) * ChromaKeep;
                double rgbB = mappedB + (b - lByte) * ChromaKeep;

                int zByte = grainTile[tileRow + (x & (TileSize - 1))];
                double z = (zByte - 128.0) / TileLevelsPerSigma;
                double grainDelta = z * grainScale[lIdx];
                rgbR += grainDelta;
                rgbG += grainDelta;
                rgbB += grainDelta;

                double outR = r + (rgbR - r) * strength;
                double outG = g + (rgbG - g) * strength;
                double outB = b + (rgbB - b) * strength;

                destination[dst] = ClampToByte(outB);
                destination[dst + 1] = ClampToByte(outG);
                destination[dst + 2] = ClampToByte(outR);
                destination[dst + 3] = 255;
            }
        });
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static byte ClampToByte(double value)
    {
        int rounded = (int)Math.Round(value);
        return (byte)(rounded < 0 ? 0 : rounded > 255 ? 255 : rounded);
    }

    /// <summary>
    /// Seamless 256x256 grain tile encoded as a z-score (128 = zero, 50 levels per sigma).
    /// Mirrors the previous GPU grain texture so the paper tooth stays visually identical.
    /// </summary>
    private static byte[] BuildGrainTile()
    {
        const int size = TileSize;
        var rng = new Random(0x5EED);

        double[,] fine = GaussianBlur(WhiteNoise(rng), 0.62, 0.62);
        double[,] tooth = GaussianBlur(WhiteNoise(rng), 1.50, 1.50);
        double[,] fibre = GaussianBlur(WhiteNoise(rng), 4.20, 0.45);
        Normalize(fine);
        Normalize(tooth);
        Normalize(fibre);

        var mix = new double[size, size];
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
                mix[x, y] = 0.88 * fine[x, y] + 0.16 * tooth[x, y] + 0.28 * fibre[x, y];
        Normalize(mix);

        var tile = new byte[size * size];
        const double clamp = 2.56;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                double z = Math.Clamp(mix[x, y], -clamp, clamp);
                tile[(y * size) + x] = (byte)Math.Clamp(
                    (int)Math.Round(128.0 + z * TileLevelsPerSigma), 0, 255);
            }
        }
        return tile;
    }

    private static double[,] WhiteNoise(Random rng)
    {
        var noise = new double[TileSize, TileSize];
        for (int y = 0; y < TileSize; y++)
        {
            for (int x = 0; x < TileSize; x++)
            {
                double u1 = 1.0 - rng.NextDouble();
                double u2 = 1.0 - rng.NextDouble();
                noise[x, y] = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            }
        }
        return noise;
    }

    private static double[,] GaussianBlur(double[,] source, double sigmaX, double sigmaY)
    {
        double[] kx = Kernel(sigmaX);
        double[] ky = Kernel(sigmaY);
        var temp = new double[TileSize, TileSize];
        var result = new double[TileSize, TileSize];

        int rx = kx.Length / 2;
        for (int y = 0; y < TileSize; y++)
        {
            for (int x = 0; x < TileSize; x++)
            {
                double sum = 0;
                for (int k = -rx; k <= rx; k++)
                    sum += source[(x + k + TileSize * 8) % TileSize, y] * kx[k + rx];
                temp[x, y] = sum;
            }
        }

        int ry = ky.Length / 2;
        for (int y = 0; y < TileSize; y++)
        {
            for (int x = 0; x < TileSize; x++)
            {
                double sum = 0;
                for (int k = -ry; k <= ry; k++)
                    sum += temp[x, (y + k + TileSize * 8) % TileSize] * ky[k + ry];
                result[x, y] = sum;
            }
        }
        return result;
    }

    private static double[] Kernel(double sigma)
    {
        int radius = Math.Max(1, (int)Math.Ceiling(sigma * 2.6));
        var kernel = new double[2 * radius + 1];
        double sum = 0;
        for (int i = -radius; i <= radius; i++)
        {
            kernel[i + radius] = Math.Exp(-(i * i) / (2.0 * sigma * sigma));
            sum += kernel[i + radius];
        }
        for (int i = 0; i < kernel.Length; i++)
            kernel[i] /= sum;
        return kernel;
    }

    private static void Normalize(double[,] values)
    {
        double mean = 0;
        for (int y = 0; y < TileSize; y++)
            for (int x = 0; x < TileSize; x++)
                mean += values[x, y];
        mean /= TileSize * TileSize;

        double variance = 0;
        for (int y = 0; y < TileSize; y++)
        {
            for (int x = 0; x < TileSize; x++)
            {
                double d = values[x, y] - mean;
                variance += d * d;
            }
        }

        double std = Math.Sqrt(variance / (TileSize * TileSize));
        for (int y = 0; y < TileSize; y++)
            for (int x = 0; x < TileSize; x++)
                values[x, y] = (values[x, y] - mean) / std;
    }
}
