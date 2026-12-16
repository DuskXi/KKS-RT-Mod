#ifndef KKSU_CLOTH_INC
#define KKSU_CLOTH_INC

// Stage 2, clothes (the main line; skin is KKSUSkin.cginc, hair Hair/KKSUHairStrands.cginc). Included by KKSUnified.cginc.

// 0.10.59: sheer fabric (stockings, tights, voile: the sheer class). A knit of fine yarn lets through what passes between
// its yarns: seen square on, the skin under a pair of stockings shows through the gaps (the card's alpha there is the yarns'
// cover, 1 - the open share); seen at a slant the ray crosses more yarn (the layer's path grows as 1 / cos), so the stocking
// darkens towards the leg's sides and turns opaque at its outline (the "denier" look). The open share at an angle:
// open0 ^ (1 / cos), as light through a thin absorbing layer (Beer-Lambert). Off the physical path (Koikatsu's own shading)
// the alpha stays as the card drew it.
// 0.10.75: the light that gets through a sheer layer coming in at cosine nl (the same path: open0^(1/cos)); and from all
// round, cosine-weighted as a diffuse surface takes it (2 E3(-ln open0), 4-point Gauss-Legendre over the cosine)
float KKSU_SheerThrough(float open0, float nl)
{
    return pow(saturate(open0), 1.0 / max(saturate(nl), 0.08));
}

float KKSU_SheerThroughDiffuse(float open0)
{
    const float4 mu = float4(0.0694318, 0.3300095, 0.6699905, 0.9305682);
    const float4 w = float4(0.1739274, 0.3260726, 0.3260726, 0.1739274);
    float k = log(max(open0, 1e-4));
    return saturate(2.0 * dot(w * mu, exp(k / mu)));
}

float KKSU_SheerAlpha(float alpha, float3 n, float3 v)
{
    float open0 = saturate(1.0 - alpha);
    if (open0 <= 0.0 || open0 >= 1.0)
        return alpha;
    float cosView = max(abs(dot(n, v)), 0.08);
    return 1.0 - pow(open0, 1.0 / cosView);
}

// 0.10.59: cloth's fibre sheen. The fibres standing out of a woven or knitted cloth (cotton, wool, the school uniforms'
// blends) send light back at grazing angles: a soft light rim along folds and outlines against the light, the velvety
// look a plain diffuse surface lacks. The same lobe as the room's soft furnishings (RoomStandard.shader, 0.10.0): Charlie
// distribution (Estevez & Kulla 2017) with Neubelt's visibility. Weight and roughness per material from the rule packs
// (sheenColor / sheenRoughness, as for the map's fabrics), sent as _KKSU_Sheen.
float KKSU_ClothSheen(float3 n, float3 v, float3 l, float alpha)
{
    float3 h = normalize(l + v);
    float nl = saturate(dot(n, l)), nv = saturate(dot(n, v)), nh = saturate(dot(n, h));
    float inv = 1.0 / max(alpha, 0.05);
    float d = (2.0 + inv) * pow(max(1.0 - nh * nh, 1e-4), inv * 0.5) / (2.0 * UNITY_PI);
    float vis = 1.0 / (4.0 * (nl + nv - nl * nv) + 1e-4);
    return d * vis * UNITY_PI * nl;
}

// what the sheen sends back of the light around (its directional albedo: about 5 % head-on, 40 % at grazing), and what
// the cloth beneath does not get: the room's fit, so a cushion and a skirt of one cloth match
float KKSU_ClothSheenAlbedo(float nv)
{
    return 0.05 + 0.35 * pow(1.0 - saturate(nv), 4.0);
}

#endif
