using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using SnappyPdfViewer.Models;
using SnappyPdfViewer.Services;

namespace SnappyPdfViewer.Effects;

/// <summary>
/// "Soft Paper" light-mode reading shader.
/// <para>
/// Warms the page stock toward a low-chroma 4500K-ish paper white, caps peak luminance so large
/// white areas stop glaring, lifts ink off pure black, adds very low-amplitude paper grain, and
/// can optionally dim everything outside a soft horizontal focus band. Chroma is preserved so
/// charts, links and images keep their colour.
/// </para>
/// <para>
/// Runs as a single ps_2_0 pass on the canvas. It is a pure display effect: page bitmaps and the
/// render cache are untouched, so toggling or dragging sliders costs no PDFium re-rasterization
/// and never invalidates cached pages.
/// </para>
/// </summary>
public sealed class SoftPaperEffect : ShaderEffect
{
    private const string ShaderSource = """
        sampler2D input : register(s0);
        sampler2D grainTex : register(s1);

        float Warmth    : register(c0);
        float PeakWhite : register(c1);
        float Grain     : register(c2);
        float Focus     : register(c3);
        float FocusY    : register(c4);
        float Strength  : register(c5);

        float4 main(float2 uv : TEXCOORD) : COLOR
        {
            float4 c = tex2D(input, uv);

            // HSL lightness, mirroring the dark-mode CPU filter so both modes agree on tone.
            float hi = max(c.r, max(c.g, c.b));
            float lo = min(c.r, min(c.g, c.b));
            float l  = (hi + lo) * 0.5;

            // Warm paper stock and lifted ink, dialed by Warmth (0 = neutral, 1 = warm amber).
            float3 paper = lerp(float3(0.975, 0.968, 0.955), float3(0.957, 0.930, 0.876), Warmth) * PeakWhite;
            float3 ink   = lerp(float3(0.145, 0.150, 0.160), float3(0.125, 0.112, 0.098), Warmth);

            // Soft tonal remap: paper stays paper, ink stays ink, nothing hard-clips.
            float t = saturate((l - 0.02) * 1.06383);
            float3 mapped = lerp(ink, paper, t);

            // Preserve chroma around the mapped lightness so links, charts and images keep hue.
            float3 rgb = mapped + (c.rgb - l) * 0.85;

            // Tiled paper texture: fine tooth plus faint laid fibres. The tile stores a z-score
            // (128 = zero, 50 levels per sigma). Weighting by tonal lightness keeps ink, dark
            // images and photos clean while giving large paper areas a natural, even tooth.
            float z = tex2D(grainTex, uv).r * 5.1 - 2.56;
            rgb += z * 0.022 * Grain * (0.32 + 0.68 * t);

            // Optional reading spotlight: dim outside a soft horizontal band.
            float band = 1.0 - smoothstep(0.10, 0.42, abs(uv.y - FocusY));
            rgb *= lerp(1.0, 0.72 + 0.28 * band, Focus);

            rgb = lerp(c.rgb, rgb, Strength);
            return float4(saturate(rgb), c.a);
        }
        """;

    private static readonly PixelShader? SharedShader =
        ShaderCompiler.Compile("SoftPaper.ps_2_0", ShaderSource);

    private static readonly ImageBrush? SharedGrainBrush =
        SharedShader is null ? null : PaperGrainTexture.CreateBrush();

    /// <summary>True when the shader compiled and WPF can run custom effects on this machine.</summary>
    public static bool IsAvailable => SharedShader is not null;

    /// <summary>True when the effect can actually run: shader compiled and rendering is hardware-backed.</summary>
    public static bool CanRenderHere =>
        SharedShader is not null
        && RenderOptions.ProcessRenderMode != RenderMode.SoftwareOnly
        && (RenderCapability.Tier >> 16) > 0;

    public static readonly DependencyProperty WarmthProperty = DependencyProperty.Register(
        nameof(Warmth), typeof(double), typeof(SoftPaperEffect),
        new PropertyMetadata(0.55, PixelShaderConstantCallback(0)));

    public static readonly DependencyProperty PeakWhiteProperty = DependencyProperty.Register(
        nameof(PeakWhite), typeof(double), typeof(SoftPaperEffect),
        new PropertyMetadata(0.91, PixelShaderConstantCallback(1)));

    public static readonly DependencyProperty GrainProperty = DependencyProperty.Register(
        nameof(Grain), typeof(double), typeof(SoftPaperEffect),
        new PropertyMetadata(0.35, PixelShaderConstantCallback(2)));

    public static readonly DependencyProperty FocusProperty = DependencyProperty.Register(
        nameof(Focus), typeof(double), typeof(SoftPaperEffect),
        new PropertyMetadata(0.0, PixelShaderConstantCallback(3)));

    public static readonly DependencyProperty FocusYProperty = DependencyProperty.Register(
        nameof(FocusY), typeof(double), typeof(SoftPaperEffect),
        new PropertyMetadata(0.5, PixelShaderConstantCallback(4)));

    public static readonly DependencyProperty StrengthProperty = DependencyProperty.Register(
        nameof(Strength), typeof(double), typeof(SoftPaperEffect),
        new PropertyMetadata(1.0, PixelShaderConstantCallback(5)));

    public static readonly DependencyProperty InputProperty = RegisterPixelShaderSamplerProperty(
        nameof(Input), typeof(SoftPaperEffect), 0);

    public static readonly DependencyProperty GrainTextureProperty = RegisterPixelShaderSamplerProperty(
        nameof(GrainTexture), typeof(SoftPaperEffect), 1);

    public SoftPaperEffect()
    {
        if (SharedShader is null || SharedGrainBrush is null)
            throw new NotSupportedException("The Soft Paper shader is not available on this machine.");

        PixelShader = SharedShader;
        SetValue(GrainTextureProperty, SharedGrainBrush);
        UpdateShaderValue(InputProperty);
        UpdateShaderValue(GrainTextureProperty);
        UpdateShaderValue(WarmthProperty);
        UpdateShaderValue(PeakWhiteProperty);
        UpdateShaderValue(GrainProperty);
        UpdateShaderValue(FocusProperty);
        UpdateShaderValue(FocusYProperty);
        UpdateShaderValue(StrengthProperty);
    }

    /// <summary>0 = neutral stock, 1 = warm amber stock.</summary>
    public double Warmth
    {
        get => (double)GetValue(WarmthProperty);
        set => SetValue(WarmthProperty, value);
    }

    /// <summary>Peak paper luminance cap (0.86..0.96).</summary>
    public double PeakWhite
    {
        get => (double)GetValue(PeakWhiteProperty);
        set => SetValue(PeakWhiteProperty, value);
    }

    /// <summary>Paper grain amplitude (0..1).</summary>
    public double Grain
    {
        get => (double)GetValue(GrainProperty);
        set => SetValue(GrainProperty, value);
    }

    /// <summary>Reading spotlight strength (0..1).</summary>
    public double Focus
    {
        get => (double)GetValue(FocusProperty);
        set => SetValue(FocusProperty, value);
    }

    /// <summary>Vertical centre of the spotlight band, normalised 0..1 over the viewport.</summary>
    public double FocusY
    {
        get => (double)GetValue(FocusYProperty);
        set => SetValue(FocusYProperty, value);
    }

    /// <summary>Master blend between the original page (0) and the Soft Paper look (1).</summary>
    public double Strength
    {
        get => (double)GetValue(StrengthProperty);
        set => SetValue(StrengthProperty, value);
    }

    public Brush? Input
    {
        get => (Brush?)GetValue(InputProperty);
        set => SetValue(InputProperty, value);
    }

    /// <summary>Tiled 256x256 paper-grain texture sampled at 1 texel per DIP.</summary>
    public Brush? GrainTexture
    {
        get => (Brush?)GetValue(GrainTextureProperty);
        set => SetValue(GrainTextureProperty, value);
    }

    public void ApplySettings(SoftPaperSettings settings)
    {
        Warmth = Math.Clamp(settings.Warmth, 0.0, 1.0);
        PeakWhite = Math.Clamp(settings.PaperLevelPercent, 86, 96) / 100.0;
        Grain = Math.Clamp(settings.Grain, 0.0, 1.0);
        Focus = Math.Clamp(settings.Focus, 0.0, 1.0);
        Strength = Math.Clamp(settings.Strength, 0.0, 1.0);
    }
}
