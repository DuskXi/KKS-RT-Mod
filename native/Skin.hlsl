// KKS RT Bridge 0.9.0: GPU skinning (compute, cs_6_0). A character's skinned mesh posed from its bones: per vertex up to
// four bone slots with weights; per slot the mesh's bindpose (mesh space -> that bone's space) and the bone's place in
// the character's palette (the bones' world matrices this frame). The posed positions (world space) are the vertices
// its bottom-level acceleration structure is refitted from; the CPU only sends the bones' matrices each frame.

cbuffer SkinParams : register(b0)
{
    uint VertexCount;
    uint SlotCount;
    uint BoneCount; // the palette's
    uint HasNormals; // 0.9.52: Rest and Posed hold the vertex normals after the positions (float3 per vertex each)
    uint MorphShapes; // 2026-11-11: blend shape frames (0: none, the morph buffers are not read)
};

ByteAddressBuffer Rest : register(t0);       // float3 per vertex, mesh space (0.9.52: then the rest pose's smooth normals)
ByteAddressBuffer Influences : register(t1); // per vertex 24 bytes: two uints (four 16-bit slots), four float weights
ByteAddressBuffer Slots : register(t2);      // per slot 64 bytes: bindpose rows (3 x float4), palette index, 3 unused
ByteAddressBuffer Palette : register(t3);    // per bone 48 bytes: world matrix rows (3 x float4)
RWByteAddressBuffer Posed : register(u0);    // float3 per vertex, world space
// 2026-11-11: blend shapes on the GPU (applied to the rest pose before the bones, as Unity does): per vertex the first of its
// entries (VertexCount + 1 uints), per entry 7 uints (the shape frame, the position delta, the normal delta; mesh space), per
// shape frame its weight this frame
ByteAddressBuffer MorphOffsets : register(t4);
ByteAddressBuffer MorphEntries : register(t5);
ByteAddressBuffer MorphWeights : register(t6);

float3x4 LoadRows(ByteAddressBuffer buffer, uint offset)
{
    return float3x4(asfloat(buffer.Load4(offset)), asfloat(buffer.Load4(offset + 16u)), asfloat(buffer.Load4(offset + 32u)));
}

[numthreads(64, 1, 1)]
void SkinCS(uint3 id : SV_DispatchThreadID)
{
    uint v = id.x;
    if (v >= VertexCount)
        return;
    float4 rest = float4(asfloat(Rest.Load3(v * 12u)), 1.0);
    float3 restNormal = HasNormals != 0u ? asfloat(Rest.Load3(VertexCount * 12u + v * 12u)) : float3(0.0, 0.0, 0.0);
    if (MorphShapes > 0u)
    {
        uint first = MorphOffsets.Load(v * 4u), end = MorphOffsets.Load(v * 4u + 4u);
        for (uint e = first; e < end; e++)
        {
            uint shape = MorphEntries.Load(e * 28u);
            if (shape >= MorphShapes)
                continue;
            float w = asfloat(MorphWeights.Load(shape * 4u));
            if (w == 0.0)
                continue;
            rest.xyz += w * asfloat(MorphEntries.Load3(e * 28u + 4u));
            restNormal += w * asfloat(MorphEntries.Load3(e * 28u + 16u));
        }
    }
    uint2 packed = Influences.Load2(v * 24u);
    float4 weights = asfloat(Influences.Load4(v * 24u + 8u));
    uint4 slots = uint4(packed.x & 0xFFFFu, packed.x >> 16, packed.y & 0xFFFFu, packed.y >> 16);
    float3 posed = float3(0.0, 0.0, 0.0);
    float3 normal = float3(0.0, 0.0, 0.0);
    float total = 0.0;
    [unroll]
    for (uint i = 0; i < 4u; i++)
    {
        // the plugin checked every slot and palette index; checked again here, the buffers have no bounds of their own
        if (weights[i] <= 0.0 || slots[i] >= SlotCount)
            continue;
        uint slot = slots[i] * 64u;
        uint bone = Slots.Load(slot + 48u);
        if (bone >= BoneCount)
            continue;
        float3x4 bind = LoadRows(Slots, slot);
        float3x4 world = LoadRows(Palette, bone * 48u);
        float3 local = mul(bind, rest);
        posed += weights[i] * mul(world, float4(local, 1.0));
        // 0.9.52: the normal turned as the bone turns it (the rotation and scale part; Koikatsu's bones scale evenly)
        normal += weights[i] * mul((float3x3)world, mul((float3x3)bind, restNormal));
        total += weights[i];
    }
    // a vertex no bone holds (none in Koikatsu's meshes) stays where its first bone's slot puts it unweighted
    float3 result = total > 0.0 ? posed / total : rest.xyz;
    // 0.9.3: never a NaN / infinite / absurd position into the acceleration structure (traversal of such a box hangs the GPU)
    if (!all(isfinite(result)) || any(abs(result) > 100000.0))
        result = float3(0.0, 0.0, 0.0);
    Posed.Store3(v * 12u, asuint(result));
    if (HasNormals != 0u)
    {
        // zero where it cannot be made (the hit then takes the triangle's own normal)
        float len2 = dot(normal, normal);
        float3 n = len2 > 1e-20 && isfinite(len2) ? normal * rsqrt(len2) : float3(0.0, 0.0, 0.0);
        Posed.Store3(VertexCount * 12u + v * 12u, asuint(n));
    }
}
