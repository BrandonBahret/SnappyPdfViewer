using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using SnappyPdfViewer.Services;

namespace SnappyPdfViewer.Controls;

/// <summary>
/// Pixel shader that applies the reader's page filters (Dark Reading Mode or Soft Paper)
/// to embedded video frames so video content stays consistent with the surrounding page.
/// Mirrors the CPU transforms in <c>DarkFilterProcessor</c> and <c>SoftPaperProcessor</c>.
/// </summary>
public sealed class ReadingFilterEffect : ShaderEffect
{
    // 0 = off, 1 = Dark Reading Mode, 2 = Soft Paper.
    public static readonly DependencyProperty FilterModeProperty = DependencyProperty.Register(
        nameof(FilterMode), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(0.0, PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty DarkBackgroundProperty = DependencyProperty.Register(
        nameof(DarkBackground), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(24.0, PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty DarkTextProperty = DependencyProperty.Register(
        nameof(DarkText), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(228.0, PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty DarkContrastProperty = DependencyProperty.Register(
        nameof(DarkContrast), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(1.0, PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty DarkWarmthProperty = DependencyProperty.Register(
        nameof(DarkWarmth), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(0.25, PixelShaderConstantCallback(4)));

    public static readonly DependencyProperty DarkGrayscaleProperty = DependencyProperty.Register(
        nameof(DarkGrayscale), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(0.0, PixelShaderConstantCallback(5)));

    public static readonly DependencyProperty SoftStrengthProperty = DependencyProperty.Register(
        nameof(SoftStrength), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(1.0, PixelShaderConstantCallback(6)));

    public static readonly DependencyProperty SoftWarmthProperty = DependencyProperty.Register(
        nameof(SoftWarmth), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(0.55, PixelShaderConstantCallback(7)));

    public static readonly DependencyProperty SoftPaperLevelProperty = DependencyProperty.Register(
        nameof(SoftPaperLevel), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(91.0, PixelShaderConstantCallback(8)));

    public static readonly DependencyProperty SoftGrainProperty = DependencyProperty.Register(
        nameof(SoftGrain), typeof(double), typeof(ReadingFilterEffect),
        new UIPropertyMetadata(0.35, PixelShaderConstantCallback(9)));

    public static readonly DependencyProperty InputProperty =
        RegisterPixelShaderSamplerProperty(nameof(Input), typeof(ReadingFilterEffect), 0);

    public static readonly DependencyProperty GrainSamplerProperty =
        RegisterPixelShaderSamplerProperty(nameof(GrainSampler), typeof(ReadingFilterEffect), 1);

    private static readonly Lazy<BitmapSource> GrainBitmap = new(CreateGrainBitmap);
    private double _grainScale = 1.0;

    public ReadingFilterEffect()
    {
        PixelShader = new PixelShader
        {
            UriSource = new Uri("pack://application:,,,/SnappyPdfViewer;component/Controls/ReadingFilter.ps")
        };
        GrainSampler = CreateGrainBrush(_grainScale);

        // WPF does not reliably upload the metadata default values of shader constants
        // until a property changes; push every register explicitly so the first frame
        // is filtered with the correct settings. The Input sampler must also be
        // registered at s0 so the implicit element content is bound to the shader.
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(GrainSamplerProperty);
        UpdateShaderValue(FilterModeProperty);
        UpdateShaderValue(DarkBackgroundProperty);
        UpdateShaderValue(DarkTextProperty);
        UpdateShaderValue(DarkContrastProperty);
        UpdateShaderValue(DarkWarmthProperty);
        UpdateShaderValue(DarkGrayscaleProperty);
        UpdateShaderValue(SoftStrengthProperty);
        UpdateShaderValue(SoftWarmthProperty);
        UpdateShaderValue(SoftPaperLevelProperty);
        UpdateShaderValue(SoftGrainProperty);
    }

    /// <summary>
    /// Keeps the grain tile at 256 device pixels regardless of display DPI, matching the
    /// page raster grain size used by <c>SoftPaperProcessor</c>.
    /// </summary>
    public void SetGrainScale(double dpiScale)
    {
        dpiScale = Math.Max(1.0, dpiScale);
        if (Math.Abs(dpiScale - _grainScale) < 0.001) return;
        _grainScale = dpiScale;
        GrainSampler = CreateGrainBrush(dpiScale);
    }

    public double FilterMode
    {
        get => (double)GetValue(FilterModeProperty);
        set => SetValue(FilterModeProperty, value);
    }

    public double DarkBackground
    {
        get => (double)GetValue(DarkBackgroundProperty);
        set => SetValue(DarkBackgroundProperty, value);
    }

    public double DarkText
    {
        get => (double)GetValue(DarkTextProperty);
        set => SetValue(DarkTextProperty, value);
    }

    public double DarkContrast
    {
        get => (double)GetValue(DarkContrastProperty);
        set => SetValue(DarkContrastProperty, value);
    }

    public double DarkWarmth
    {
        get => (double)GetValue(DarkWarmthProperty);
        set => SetValue(DarkWarmthProperty, value);
    }

    public double DarkGrayscale
    {
        get => (double)GetValue(DarkGrayscaleProperty);
        set => SetValue(DarkGrayscaleProperty, value);
    }

    public double SoftStrength
    {
        get => (double)GetValue(SoftStrengthProperty);
        set => SetValue(SoftStrengthProperty, value);
    }

    public double SoftWarmth
    {
        get => (double)GetValue(SoftWarmthProperty);
        set => SetValue(SoftWarmthProperty, value);
    }

    public double SoftPaperLevel
    {
        get => (double)GetValue(SoftPaperLevelProperty);
        set => SetValue(SoftPaperLevelProperty, value);
    }

    public double SoftGrain
    {
        get => (double)GetValue(SoftGrainProperty);
        set => SetValue(SoftGrainProperty, value);
    }

    public Brush Input
    {
        get => (Brush)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    public Brush GrainSampler
    {
        get => (Brush)GetValue(GrainSamplerProperty);
        set => SetValue(GrainSamplerProperty, value);
    }

    private static BitmapSource CreateGrainBitmap()
    {
        const int size = 256;
        var tile = SoftPaperProcessor.GrainTileData;
        var pixels = new byte[size * size * 4];
        for (int i = 0; i < size * size; i++)
        {
            byte v = tile[i];
            int o = i * 4;
            pixels[o] = v;
            pixels[o + 1] = v;
            pixels[o + 2] = v;
            pixels[o + 3] = 255;
        }

        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private static Brush CreateGrainBrush(double dpiScale)
    {
        const int size = 256;
        double tileSize = size / Math.Max(1.0, dpiScale);
        var brush = new ImageBrush(GrainBitmap.Value)
        {
            Stretch = Stretch.Fill,
            TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(0, 0, tileSize, tileSize)
        };
        brush.Freeze();
        return brush;
    }
}

