// KKS RT Bridge 0.6.6: colour and lightmap copies for the ray tracing (D3D11, fxc), drawn by the native bridge into a
// new shared texture with the composite vertex shader, same UV mapping as the source (row 0 = v 0 in both). Mode 0:
// colour, into an sRGB target (the source is read through an sRGB view: linear in, encoded out, read linear by the
// rays); 1: a lightmap as stored (HDR); 2: an RGBM lightmap decoded (rgb * x * a^y, Unity's unity_Lightmap_HDR).

// 0.8.6: mode 3, a character's colour as Koikatsu's shaders make it: the main texture times the blend over white of
// _Color (where the colour mask is red), _Color2 (green), _Color3 (blue), in the game's own values; into an sRGB target.

Texture2D Source : register(t0);
Texture2D Mask : register(t1); // 0.8.6: the colour mask (none bound: reads 0, white)
SamplerState Linear : register(s0);

cbuffer CopyParams : register(b0)
{
    float2 TexelSize; // 1 / target size
    float Mode;
    float Pad0;
    float2 Decode;
    float2 Pad1;
    float4 Color1;    // 0.8.6: _Color, _Color2, _Color3
    float4 Color2;
    float4 Color3;
    float4 MainST;    // the main texture's _MainTex_ST (the copy is in its texture space)
    float4 MaskST;    // the mask's _ColorMask_ST
};

float4 CopyPS(float4 position : SV_Position) : SV_Target
{
    float2 uv = position.xy * TexelSize;
    float4 c = Source.Sample(Linear, uv); // the target is smaller: the mip that fits it
    if (Mode < 0.5)
        return c;
    if (Mode > 2.5)
    {
        // back to the mesh's uv, then into the mask's
        float2 scale = float2(abs(MainST.x) > 1e-4 ? MainST.x : 1.0, abs(MainST.y) > 1e-4 ? MainST.y : 1.0);
        float2 maskUv = (uv - MainST.zw) / scale * MaskST.xy + MaskST.zw;
        float4 m = Mask.Sample(Linear, maskUv);
        float3 tint = m.r * (Color1.rgb - 1.0) + 1.0;
        tint = m.g * (Color2.rgb - tint) + tint;
        tint = m.b * (Color3.rgb - tint) + tint;
        // the source reads linear (sRGB view): back to stored values, times the blend, out linear again (the sRGB target
        // stores it as the game would)
        // 2026-11-12 (creator tools, rules' baseColor): the unified shaders' colour multiplier _KKSU_BaseTint, in the game's own
        // values, rides in the three colours' alpha (1 when unset): the rays see the colour the picture shows
        float3 baseTint = saturate(float3(Color1.a, Color2.a, Color3.a));
        float3 stored = pow(saturate(c.rgb), 1.0 / 2.2) * saturate(tint) * baseTint;
        return float4(pow(stored, 2.2), c.a);
    }
    if (Mode < 1.5)
        return float4(c.rgb, 1.0);
    return float4(c.rgb * Decode.x * pow(max(c.a, 0.0), Decode.y), 1.0);
}
