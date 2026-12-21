using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SnappyPdfViewer.Effects;

/// <summary>
/// Builds the seamless paper-grain tile used by <see cref="SoftPaperEffect"/>.
/// <para>
/// The tile combines a fine, slightly softened paper tooth (the crisp grain of an uncoated
/// sheet), a touch of medium tooth, and faint horizontal laid-paper fibres. The layers are
/// generated with wrap-around Gaussian filtering so the 256x256 tile repeats without seams,
/// and the texture is encoded as a z-score (128 = zero, 50 levels per standard deviation) so
/// the shader can scale one unitless grain value.
/// </para>
/// </summary>
internal static class PaperGrainTexture
{
    private const int Size = 256;
    private const int Seed = 0x5EED;
    private const double FineWeight = 0.88;
    private const double ToothWeight = 0.16;
    private const double FibreWeight = 0.28;
    private const double LevelsPerSigma = 50.0;

    /// <summary>
    /// Creates a frozen tiled <see cref="ImageBrush"/> whose 256x256 DIP viewport places one
    /// texel per DIP, keeping the grain a fixed physical scale while the canvas resizes.
    /// </summary>
    public static ImageBrush CreateBrush()
    {
        var rng = new Random(Seed);

        double[,] fine = GaussianBlur(WhiteNoise(rng), 0.62, 0.62);
        double[,] tooth = GaussianBlur(WhiteNoise(rng), 1.50, 1.50);
        double[,] fibre = GaussianBlur(WhiteNoise(rng), 4.20, 0.45);
        Normalize(fine);
        Normalize(tooth);
        Normalize(fibre);

        var mix = new double[Size, Size];
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                mix[x, y] = FineWeight * fine[x, y] + ToothWeight * tooth[x, y] + FibreWeight * fibre[x, y];
        Normalize(mix);

        const double clamp = 2.56;
        var pixels = new byte[Size * Size * 4];
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                double z = Math.Clamp(mix[x, y], -clamp, clamp);
                byte v = (byte)Math.Clamp((int)Math.Round(128.0 + z * LevelsPerSigma), 0, 255);
                int i = (y * Size + x) * 4;
                pixels[i] = v;
                pixels[i + 1] = v;
                pixels[i + 2] = v;
                pixels[i + 3] = 255;
            }
        }

        var bitmap = BitmapSource.Create(
            Size, Size, 96, 96, PixelFormats.Bgra32, null, pixels, Size * 4);
        bitmap.Freeze();

        var brush = new ImageBrush(bitmap)
        {
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, Size, Size),
            Stretch = Stretch.Fill,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top
        };
        brush.Freeze();
        return brush;
    }

    private static double[,] WhiteNoise(Random rng)
    {
        var noise = new double[Size, Size];
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                // Box-Muller: yields a bell curve so the grain clumps and thins naturally.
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
        var temp = new double[Size, Size];
        var result = new double[Size, Size];

        int rx = kx.Length / 2;
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                double sum = 0;
                for (int k = -rx; k <= rx; k++)
                    sum += source[(x + k + Size * 8) % Size, y] * kx[k + rx];
                temp[x, y] = sum;
            }
        }

        int ry = ky.Length / 2;
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                double sum = 0;
                for (int k = -ry; k <= ry; k++)
                    sum += temp[x, (y + k + Size * 8) % Size] * ky[k + ry];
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
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                mean += values[x, y];
        mean /= Size * Size;

        double variance = 0;
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                double d = values[x, y] - mean;
                variance += d * d;
            }
        }

        double std = Math.Sqrt(variance / (Size * Size));
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
                values[x, y] = (values[x, y] - mean) / std;
    }
}
