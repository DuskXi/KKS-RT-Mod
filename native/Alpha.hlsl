// KKS RT Bridge: copies the alpha of a Unity texture (any format: BC1/3/7, RGBA8, a render texture...) into a small
// R8 texture shared with D3D12, which the any-hit shader reads to let light through hair cards, lace and cut-outs.
// Drawn once per texture by the native bridge with D3D11 (fxc, ps_5_0), with the full-screen triangle of
// Composite.hlsl. Texel (x, y) of the copy samples the source at the same UV (row 0 = v 0 in both), so Unity's mesh UVs
// address the copy exactly like the original; Sample() picks the mip that matches the copy's smaller size.
// Mode 0: the texture's alpha (hair, lace, alpha clothes).
// Mode 1 (0.4.1): Koikatsu's body mask (_AlphaMask with _alpha_a / _alpha_b, as AlphaClip in the skin shader): the body
// under the clothes is hidden, so it must not cast the ray-traced shadows either (0.4.0: it poked through tight clothes
// and threw flickering dark patches on them). Visible where min(max(1 - a, R), max(1 - b, G)) >= 0.5.

Texture2D<float4> AlphaSource : register(t0);
SamplerState AlphaSampler : register(s0);

cbuffer AlphaParams : register(b0)
{
    float2 InverseSize; // 1 / size of the copy
    float Mode;         // 0 texture alpha, 1 Koikatsu body mask
    float Pad;
    float4 Params;      // mode 1: x = _alpha_a, y = _alpha_b
};

float4 AlphaPS(float4 position : SV_Position) : SV_Target
{
    float4 s = AlphaSource.Sample(AlphaSampler, position.xy * InverseSize);
    float a = Mode < 0.5 ? s.a : min(max(1.0 - Params.x, s.r), max(1.0 - Params.y, s.g));
    return float4(a, a, a, a);
}
