// KKS RT Bridge, milestone 3: merges the ray-traced shadow mask into Unity's screen-space shadow mask (D3D11, compiled
// offline with fxc by build.ps1). Drawn by the native bridge inside the key light's LightEvent.AfterScreenspaceMask
// command buffer, where Unity's mask is the bound render target. One full-screen triangle; the blend state does the
// merge (MIN keeps Unity's shadows and adds the ray-traced ones, or a plain copy replaces them).
// Our mask has the same size and row order as the depth texture it was traced from, which Unity renders the same way
// as its shadow mask, so texel (x, y) of ours goes to pixel (x, y) of Unity's.

Texture2D<float> RayTracedMask : register(t0);

cbuffer CompositeParams : register(b0)
{
    float2 Scale; // our mask size / render target size
    float2 Pad;
};

float4 VSMain(uint id : SV_VertexID) : SV_Position
{
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * 2.0 - 1.0, 0.0, 1.0);
}

float4 PSMain(float4 position : SV_Position) : SV_Target
{
    float m = RayTracedMask.Load(int3(int2(position.xy * Scale), 0));
    return float4(m, m, m, m);
}
