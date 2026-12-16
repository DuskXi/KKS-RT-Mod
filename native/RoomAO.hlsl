// KKS RT Bridge 0.6.3: multiplies the room's ray-traced occlusion into the camera's image (D3D11, fxc, drawn by the native
// bridge at the camera's BeforeForwardAlpha with the blend state image * ours). The texture is half the depth's size, rows
// as the depth texture's (same as the shadow mask, which Unity's render targets share), 1 on characters (their shaders
// apply their own) and where nothing is. Uses the composite vertex shader (Composite.hlsl).

Texture2D<float2> RoomOcclusion : register(t0); // x occlusion, y the characters' shadow (0.6.4), 1 = nothing
SamplerState Linear : register(s0);

cbuffer RoomParams : register(b0)
{
    float2 Scale;    // occlusion texture size / render target size
    float Strength;  // occlusion, 0..1
    float ShadowStrength; // 0.6.4: the characters' shadow on the room, 0..1
};

float4 RoomAOPS(float4 position : SV_Position) : SV_Target
{
    uint width, height;
    RoomOcclusion.GetDimensions(width, height);
    float2 uv = position.xy * Scale / float2(width, height);
    float2 room = RoomOcclusion.SampleLevel(Linear, uv, 0.0);
    float factor = lerp(1.0, room.x, Strength) * lerp(1.0, room.y, ShadowStrength);
    return float4(factor, factor, factor, 1.0);
}
