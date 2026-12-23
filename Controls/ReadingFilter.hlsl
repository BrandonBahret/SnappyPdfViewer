sampler2D implicitInput : register(s0);
sampler2D GrainSampler : register(s1);

float FilterMode : register(c0);
float DarkBackground : register(c1);
float DarkText : register(c2);
float DarkContrast : register(c3);
float DarkWarmth : register(c4);
float DarkGrayscale : register(c5);
float SoftStrength : register(c6);
float SoftWarmth : register(c7);
float SoftPaperLevel : register(c8);
float SoftGrain : register(c9);

float MapDark(float v, float minOut, float range, float contrast)
{
    float inv = (255.0 - v) / 255.0;
    float co = (inv - 0.5) * contrast + 0.5;
    co = clamp(co, 0.0, 1.0);
    return minOut + co * range;
}

float3 ApplyDark(float3 rgb)
{
    float r = rgb.r * 255.0;
    float g = rgb.g * 255.0;
    float b = rgb.b * 255.0;

    float minOut = clamp(DarkBackground, 0.0, 80.0);
    float maxOut = clamp(DarkText, max(minOut + 40.0, 150.0), 255.0);
    float range = maxOut - minOut;
    float contrast = clamp(DarkContrast, 0.6, 1.6);
    float warmth = clamp(DarkWarmth, 0.0, 1.0);
    float3 mul = float3(1.0 + warmth * 0.12, 1.0 - warmth * 0.02, 1.0 - warmth * 0.30);

    if (DarkGrayscale > 0.5)
    {
        float luma = floor((r * 77.0 + g * 150.0 + b * 29.0) / 256.0);
        float mapped = MapDark(luma, minOut, range, contrast);
        return saturate((mapped * mul) / 255.0);
    }

    float maxC = max(max(r, g), b);
    float minC = min(min(r, g), b);
    float sum = maxC + minC;
    float l = floor(sum * 0.5);
    float mapped = MapDark(l, minOut, range, contrast);

    if (maxC - minC <= 6.0)
    {
        return saturate((mapped * mul) / 255.0);
    }

    float f = 255.0 - abs(2.0 * mapped - 255.0);
    float den = 255.0 - abs(sum - 255.0);
    float scale = den > 0.0001 ? f / (2.0 * den) : 0.0;
    float3 delta = (2.0 * float3(r, g, b) - sum) * scale;
    return saturate(((mapped + delta) * mul) / 255.0);
}

float GrainZ(float2 uv)
{
    // The GrainSampler brush is tiled at 256x256 device pixels, matching the
    // deterministic grain tile used by SoftPaperProcessor.
    float zByte = tex2D(GrainSampler, uv).r * 255.0;
    return clamp((zByte - 128.0) / 50.0, -2.56, 2.56);
}

float3 ApplySoft(float3 rgb, float2 uv)
{
    float strength = clamp(SoftStrength, 0.0, 1.0);
    float warmth = clamp(SoftWarmth, 0.0, 1.0);
    float peak = clamp(SoftPaperLevel, 86.0, 96.0) / 100.0;
    float grain = clamp(SoftGrain, 0.0, 1.0);

    float paperR = lerp(0.975, 0.957, warmth) * peak * 255.0;
    float paperG = lerp(0.968, 0.930, warmth) * peak * 255.0;
    float paperB = lerp(0.955, 0.876, warmth) * peak * 255.0;
    float inkR = lerp(0.145, 0.125, warmth) * 255.0;
    float inkG = lerp(0.150, 0.112, warmth) * 255.0;
    float inkB = lerp(0.160, 0.098, warmth) * 255.0;

    float r = rgb.r * 255.0;
    float g = rgb.g * 255.0;
    float b = rgb.b * 255.0;

    float hi = max(max(r, g), b);
    float lo = min(min(r, g), b);
    float sum = hi + lo;
    float lByte = sum * 0.5;
    float lIdx = floor(lByte);
    float t = clamp((lIdx / 255.0 - 0.02) * 1.06383, 0.0, 1.0);

    float mapR = inkR + (paperR - inkR) * t;
    float mapG = inkG + (paperG - inkG) * t;
    float mapB = inkB + (paperB - inkB) * t;

    float3 mapped = float3(
        mapR + (r - lByte) * 0.85,
        mapG + (g - lByte) * 0.85,
        mapB + (b - lByte) * 0.85);

    float grainDelta = GrainZ(uv) * 0.022 * 255.0 * grain * (0.32 + 0.68 * t);
    mapped += grainDelta;

    return saturate(lerp(rgb, mapped / 255.0, strength));
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float4 src = tex2D(implicitInput, uv);
    if (src.a <= 0.0001)
        return src;

    float3 rgb = src.rgb / src.a;
    if (FilterMode < 0.5)
        return src;

    float3 outputColor = FilterMode < 1.5 ? ApplyDark(rgb) : ApplySoft(rgb, uv);
    return float4(saturate(outputColor) * src.a, src.a);
}
