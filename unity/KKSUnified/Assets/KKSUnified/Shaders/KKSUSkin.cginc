#ifndef KKSU_SKIN_INC
#define KKSU_SKIN_INC
// KKS RT Bridge, stage 2 (the skin line): the skin's subsurface scattering and reflectance. Included by KKSUnified.cginc
// right before KKSU_ShadePhysical (it uses the helpers above it). Design: docs/skin/设计提案.md.
//
// Subsurface scattering, screen space (milestone 1): a pre-pass (SkinPlus's "KKSUSKINIRRADIANCE" pass, drawn by
// SkinScattering.cs before the opaque objects) writes the skin's diffuse irradiance - the lights (Lambert x ray-traced
// visibility x contact) and the light around, without the albedo - into a full-size buffer; KKSUnified/SkinDiffusion spreads
// it with the Christensen-Burley normalized diffusion profile (per channel, in millimetres on the skin), two separable
// passes of fixed taps (no noise); the Forward pass then takes albedo x that light in place of its own diffuse.

float4 _KKSU_SkinSSS;      // x 1: the scattered light is there this frame, y the scattering distance's scale, z debug view
                           // (1 the scattered light, 2 where it is), w 1: the skin's two-lobe specular
float4 _KKSU_SkinProfile;  // xyz the Burley shape distance d per channel (mm, scaled), w how far the kernel reaches (mm)
float4 _KKSU_SkinProj;     // x tan(half the vertical field of view), y the target's height (px)
Texture2D _KKSU_SkinIrradiance; // the scattered irradiance (rgb, exposed); a: the skin's view depth (m), 0 where no skin
// the skin's look (SkinScattering.cs; all 0 when it does not run): x the peach fuzz's weight (0 off), y 1: the light around
// scattered under the skin this frame (KKSU_SkinAroundScattered), z 1: the traced reflection gathered over a footprint as
// wide as rough skin's lobe (KKSU_SkinReflection), w the pores' depth (KKSU_SkinPoreOffset; 0 off, the default)
float4 _KKSU_SkinLook;

// the skin's diffuse irradiance from the lights at a point with the shading normal n: what KKSU_ShadePhysical's light loop
// gives skin before the albedo, without its stand-ins for scattering (the coloured wrap, the reddened shadow edge): plain
// Lambert x the ray-traced visibility, the diffusion does the rest. The lights only here; the light around has its own
// target (KKSU_SkinAroundAt). Exposed (x KKSU_UnifiedExposure()): the buffer is half floats
float3 KKSU_SkinIrradianceAt(KKSUSurface s, float3 n)
{
    float4 visibility = float4(1.0, 1.0, 1.0, 1.0);
    if (s.screenUVValid > 0.5)
        visibility = KKSU_SurfaceVisibility(s.screenUV, s.worldPos);
    float aoRaw = KKSU_SampleAO(s);
    float contact = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.y));
    float3 direct = float3(0.0, 0.0, 0.0);
    int lights = (int)_KKSU_LightParams.x;
    [loop]
    for (int j = 0; j < 8; j++)
    {
        if (j >= lights || (j >= 4 && _KKSU_Unified.x > 0.5))
            break;
        float3 toJ;
        float3 lj = KKSU_LightAt(j, s.worldPos, toJ);
        if (max(lj.r, max(lj.g, lj.b)) <= 0.0)
            continue;
        float vj = j < 4 ? dot(visibility, float4(j == 0 ? 1.0 : 0.0, j == 1 ? 1.0 : 0.0, j == 2 ? 1.0 : 0.0, j == 3 ? 1.0 : 0.0)) : 1.0;
        direct += lj * saturate(dot(n, toJ)) * vj * contact;
    }
    return direct * KKSU_UnifiedExposure();
}

// the light around at the skin (the ray-traced indirect light, the emitters and lights 4 - 15 with it), exposed, for the
// pre-pass's second target. Without its occlusion: that is geometry (creases, contact) and multiplies after the spreading, so
// spread with the red's distance it does not wash out the shade beside the nose (20261102_022655). It scatters under the skin as the lights' light does (2026-11-02: it went in per pixel
// and its sampling grain stayed on the skin as noise). Spread with the per-channel profile at full size its grain
// became coloured specks (blue stays sharpest, 20261101_174816); the red's distance for all three washed out real shade (beside
// the nose, 20261102_032110). So SkinDiffusion first averages it 4 x 4 (a quarter of the size, the same skin only), which takes
// the grain, then spreads it per channel as the lights' light; the Forward pass takes it back up by depth
Texture2D _KKSU_SkinAround; // the light around, scattered (rgb, exposed); a: the skin's view depth (m), 0 where no skin

float3 KKSU_SkinAroundAt(KKSUSurface s, float3 n)
{
    if (_KKSU_Unified.x < 0.5)
        return float3(0.0, 0.0, 0.0);
    float3 aroundR;
    float3 indirect = KKSU_SampleIndirectN(s.screenUV, s.screenUVValid, n, n, aroundR) * _KKSU_GI.x;
    return max(indirect, 0.0) * KKSU_UnifiedExposure();
}

// the scattered light around where this pixel's skin is (exposed; _KKSU_SkinLook.y 1 while it is spread)
bool KKSU_SkinAroundScattered(KKSUSurface s, out float3 around)
{
    around = float3(0.0, 0.0, 0.0);
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (_KKSU_SkinLook.y < 0.5)
        return false;
    // spread at a quarter of the size: back up by depth, bilinear among the four texels of this surface
    uint width, height;
    _KKSU_SkinAround.GetDimensions(width, height);
    float2 q = s.screenPixel * (float2(width, height) / max(_ScreenParams.xy, float2(1.0, 1.0))) - 0.5;
    int2 b = int2(floor(q));
    float2 f = q - float2(b);
    float eye = KKSU_EyeDepthOf(s.worldPos);
    float tolerance = 0.01 + 0.01 * eye;
    int2 last = int2(width, height) - 1;
    float3 sum = float3(0.0, 0.0, 0.0);
    float weights = 0.0;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        int2 o = int2(k & 1, k >> 1);
        float4 t = _KKSU_SkinAround.Load(int3(clamp(b + o, int2(0, 0), last), 0));
        float w = (o.x == 1 ? f.x : 1.0 - f.x) * (o.y == 1 ? f.y : 1.0 - f.y);
        if (t.a > 0.0 && abs(t.a - eye) < tolerance && all(isfinite(t.rgb)))
        {
            sum += w * max(t.rgb, 0.0);
            weights += w;
        }
    }
    if (weights < 1e-3)
        return false;
    around = sum / weights;
    return true;
#else
    return false;
#endif
}

// the normal maps' detail in the scattered light around. The pre-pass gathers the light around for the mesh's smooth normal,
// and SkinDiffusion averages it 4 x 4 (the rays' grain) and spreads it: alone that took every fold and pore of the normal maps
// out of the shade (16 full-size pixels near to: 2026-11-02, the shade side's light resolved little). The detail comes
// back per pixel as the ratio of what the normal-mapped and the smooth normal take of the same light (KKSU_TurnFor, the
// indirect light's direction data); its grain stays out, as the noisy direction meets only the small difference of the normals
float KKSU_SkinAroundDetail(KKSUSurface s, float3 n, bool face)
{
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (dot(s.normalSmooth, s.normalSmooth) < 0.5 || _KKSU_RTIndirectOn < 0.5 || s.screenUVValid < 0.5 || _KKSU_RTIndirectSize.x < 1.0 ||
        _KKSU_GIDir <= 0.0)
        return 1.0;
    KKSUSurface smooth = s;
    smooth.normal = s.normalSmooth;
    float3 n0 = KKSU_PhysicalNormal(smooth, face);
    int2 last = int2(_KKSU_RTIndirectSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(s.screenUV, _KKSU_RTIndirectSize.xy, b);
    float3 light = _KKSU_RTIndirect.Load(int3(clamp(b, int2(0, 0), last), 0)).rgb * w.x
                 + _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).rgb * w.y
                 + _KKSU_RTIndirect.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).rgb * w.z
                 + _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).rgb * w.w;
    float4 d = KKSU_IndirectDirection(_KKSU_RTIndirect, b, last, w);
    float luma = KKSU_Luma(max(light, 0.0));
    return clamp(KKSU_TurnFor(d, luma, n) / max(KKSU_TurnFor(d, luma, n0), 0.05), 0.25, 3.0);
#else
    return 1.0;
#endif
}

// the scattered irradiance where this pixel's skin is (exposed), when the pre-pass drew it: its texels at this pixel that hold
// this very surface (their depth agrees). The pre-pass may be drawn at half the size (video memory, docs/skin/显存.md L1): back
// up by depth, bilinear among the four texels of this surface (at the camera's size that is this pixel's own texel alone); only
// texels of other surfaces around (an edge): the nearest of this one's
bool KKSU_SkinScattered(KKSUSurface s, out float3 irradiance)
{
    irradiance = float3(0.0, 0.0, 0.0);
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (_KKSU_SkinSSS.x < 0.5 || _KKSU_Unified.x < 0.5)
        return false;
    uint width, height;
    _KKSU_SkinIrradiance.GetDimensions(width, height);
    float2 q = s.screenPixel * (float2(width, height) / max(_ScreenParams.xy, float2(1.0, 1.0))) - 0.5;
    int2 b = int2(floor(q));
    float2 f = q - float2(b);
    float eye = KKSU_EyeDepthOf(s.worldPos);
    float tolerance = 0.01 + 0.01 * eye;
    int2 last = int2(width, height) - 1;
    float3 sum = float3(0.0, 0.0, 0.0), nearest = float3(0.0, 0.0, 0.0);
    float weights = 0.0, nearestWeight = -1.0;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        int2 o = int2(k & 1, k >> 1);
        float4 t = _KKSU_SkinIrradiance.Load(int3(clamp(b + o, int2(0, 0), last), 0));
        float w = (o.x == 1 ? f.x : 1.0 - f.x) * (o.y == 1 ? f.y : 1.0 - f.y);
        if (w > 0.0 && t.a > 0.0 && abs(t.a - eye) < tolerance && all(isfinite(t.rgb)))
        {
            sum += w * max(t.rgb, 0.0);
            weights += w;
            if (w > nearestWeight)
            {
                nearestWeight = w;
                nearest = max(t.rgb, 0.0);
            }
        }
    }
    if (nearestWeight < 0.0)
        return false;
    irradiance = weights > 1e-3 ? sum / weights : nearest;
    return true;
#else
    return false;
#endif
}

// milestone 2: the light through thin skin, ray traced by the bridge at half size (SkinTransmissionRayGen, RtShaders.hlsl): rgb
// the light that crossed the character from lights 0 - 3 behind it (ears, fingers against the light), a 1 where the rays met a
// character (2026-11-13: 1 + F / 4 there, F the crease's enclosure: KKSU_SkinTransmissionCrease). Read as the other half-size
// textures are (bilinear, by depth), only its character texels counting - here by the alpha itself, as before: 1 where there is
// no crease, at most 1.25 in one (this function is in every unified Forward pass and stays as it was)
Texture2D _KKSU_RTSkinTrans;
float4 _KKSU_RTSkinTransSize; // xy its size, z 1 while it runs

// 2026-12-13 ([Skin] Subsurface scattering traced): the lights' irradiance as it comes back out of the skin, traced on the
// character's own mesh (the bridge's SkinScatterRayGen): rgb the lights' own values, a the distance from the camera (0: no skin
// found there). Read as the other half-size textures (by depth), its skin texels only; false where none: the caller's own stays
Texture2D _KKSU_RTSkinScatter;
float4 _KKSU_RTSkinScatterSize; // xy its size, z 1 while it runs

bool KKSU_SkinScatterTraced(float2 uv, float valid, out float3 irradiance)
{
    irradiance = float3(0.0, 0.0, 0.0);
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (_KKSU_RTSkinScatterSize.z < 0.5 || valid < 0.5 || _KKSU_Unified.x < 0.5)
        return false;
    int2 last = int2(_KKSU_RTSkinScatterSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTSkinScatterSize.xy, b);
    float4 t00 = _KKSU_RTSkinScatter.Load(int3(clamp(b, int2(0, 0), last), 0));
    float4 t10 = _KKSU_RTSkinScatter.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0));
    float4 t01 = _KKSU_RTSkinScatter.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0));
    float4 t11 = _KKSU_RTSkinScatter.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0));
    float4 m = w * step(1e-4, float4(t00.a, t10.a, t01.a, t11.a));
    float total = dot(m, float4(1.0, 1.0, 1.0, 1.0));
    if (total < 1e-4)
        return false;
    float3 e = (t00.rgb * m.x + t10.rgb * m.y + t01.rgb * m.z + t11.rgb * m.w) / total;
    if (!all(isfinite(e)))
        return false;
    irradiance = max(e, 0.0);
    return true;
#else
    return false;
#endif
}

// 2026-11-12: the light through thin skin comes in the hue of the tissue it crossed (the bridge: its measured optics'
// reflectance, SkinTransmissionRayGen), the card's paint giving only its lightness. Whatever multiplies it by the albedo
// afterwards (the scattered light's spreading, KKPSkinIrradiance.cginc) gets it divided by the paint's hue first: this factor,
// the paint's luminance over each channel (at most 4: a channel the paint all but lacks keeps a little of its colour rather
// than spiking where the spreading mixes it with its neighbours)
float3 KKSU_ThroughHueOff(float3 paint)
{
    float lum = dot(max(paint, 0.0), float3(0.2126, 0.7152, 0.0722));
    return min(lum / max(paint, 1e-3), 4.0);
}

float3 KKSU_SkinTransmission(float2 uv, float valid)
{
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (_KKSU_RTSkinTransSize.z < 0.5 || valid < 0.5 || _KKSU_Unified.x < 0.5)
        return float3(0.0, 0.0, 0.0);
    int2 last = int2(_KKSU_RTSkinTransSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTSkinTransSize.xy, b);
    float4 t00 = _KKSU_RTSkinTrans.Load(int3(clamp(b, int2(0, 0), last), 0));
    float4 t10 = _KKSU_RTSkinTrans.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0));
    float4 t01 = _KKSU_RTSkinTrans.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0));
    float4 t11 = _KKSU_RTSkinTrans.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0));
    float4 m = w * float4(t00.a, t10.a, t01.a, t11.a);
    float total = dot(m, float4(1.0, 1.0, 1.0, 1.0));
    if (total < 1e-4)
        return float3(0.0, 0.0, 0.0);
    float3 e = (t00.rgb * m.x + t10.rgb * m.y + t01.rgb * m.z + t11.rgb * m.w) / total;
    return all(isfinite(e)) ? max(e, 0.0) : float3(0.0, 0.0, 0.0);
#else
    return float3(0.0, 0.0, 0.0);
#endif
}

// 2026-11-13 (the intimate line: in the merged build the labia minora's inner sides chocolate brown, their chroma halved; skin
// debug view 1 all but black in the cleft): the skin pre-pass's own read of the same texture (Skin/KKPSkinIrradiance.cginc) - the
// light through as KKSU_SkinTransmission gives it, its texels weighted by whether the rays met a character, and F, the share of
// the hemisphere there that sees the same mesh within a few centimetres (SkinTransmissionRayGen: alpha 1 + F / 4 where the rays
// met a character), over the same texels and weights: by depth (KKSU_HalfSizeWeights), so F does not bleed across an outline.
// Only in the pre-pass: the Forward pass keeps KKSU_SkinTransmission as it was. 0 where it is not traced
float3 KKSU_SkinTransmissionCrease(float2 uv, float valid, out float crease)
{
    crease = 0.0;
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (_KKSU_RTSkinTransSize.z < 0.5 || valid < 0.5 || _KKSU_Unified.x < 0.5)
        return float3(0.0, 0.0, 0.0);
    int2 last = int2(_KKSU_RTSkinTransSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTSkinTransSize.xy, b);
    float4 t00 = _KKSU_RTSkinTrans.Load(int3(clamp(b, int2(0, 0), last), 0));
    float4 t10 = _KKSU_RTSkinTrans.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0));
    float4 t01 = _KKSU_RTSkinTrans.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0));
    float4 t11 = _KKSU_RTSkinTrans.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0));
    float4 a = float4(t00.a, t10.a, t01.a, t11.a);
    float4 m = w * step(0.5, a); // the texels where the rays met a character
    float total = dot(m, float4(1.0, 1.0, 1.0, 1.0));
    if (total < 1e-4)
        return float3(0.0, 0.0, 0.0);
    crease = saturate(dot(m, saturate((a - 1.0) * 4.0)) / total);
    float3 e = (t00.rgb * m.x + t10.rgb * m.y + t01.rgb * m.z + t11.rgb * m.w) / total;
    return all(isfinite(e)) ? max(e, 0.0) : float3(0.0, 0.0, 0.0);
#else
    return float3(0.0, 0.0, 0.0);
#endif
}


// the traced reflection as skin takes it. Skin's own lobe (alpha 0.30) is broad: the bridge's few rays per half-size texel
// for it came out as sandpaper grain over faces in the shade, strongest where Fresnel rises at the nose and cheeks
// (20261101_191808, debug view 4). What it mirrors is real light (a sunlit wall behind: without it the shaded face went
// dark brown, 20261101_192535; the light around in the reflection's direction is no stand-in), so it stays, gathered: the
// centre (bilinear, as everywhere) and 12 fixed points on two rings, each counted by how close its depth is to this surface
// (hair in front, the background: left out) and by how much reflection it holds. The rings' radius grows with the roughness:
// none up to alpha 0.08, 4 half-size texels from 0.25 (skin). No noise of its own: the same points every frame.
// roughness: the lobe the bridge TRACED with, not the one this pixel shades with (KKSUnified.cginc passes the larger): the
// bridge's rays take the material's smoothness (skin 0.45, alpha 0.30), so their grain is the broad lobe's wherever the shading
// is smoother. Gathered by the shading's lobe, sweat-wet skin (0.65, alpha 0.12: radius 1) showed the rough rays' grain as
// pale blotches over the face, a window's sparkles (skin_gloss_sweat1, 20261102_102232); nails and lips the same
// (noise is worse than a slightly broad reflection)
float4 KKSU_SkinReflection(float2 uv, float valid, float roughness)
{
    float4 centre = valid > 0.5 ? KKSU_RTReflection(uv) : float4(0.0, 0.0, 0.0, 0.0);
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    float radius = _KKSU_SkinLook.z > 0.5 ? 4.0 * saturate((roughness - 0.08) / 0.17) : 0.0;
    if (valid < 0.5 || radius < 0.5 || _KKSU_RTReflectionSize.z < 0.5 || _KKSU_RTReflectionSize.x < 1.0 ||
        kksu_EyeDepth <= 0.0 || _KKSU_LightMaskSize.x < 1.0)
        return centre;
    int2 last = int2(_KKSU_RTReflectionSize.xy) - 1;
    int2 lastFull = int2(_KKSU_LightMaskSize.xy) - 1;
    float tolerance = 0.03 + 0.02 * kksu_EyeDepth;
    float2 p = saturate(uv) * _KKSU_RTReflectionSize.xy - 0.5;
    float3 sum = centre.rgb * centre.a;
    float total = centre.a;
    [unroll]
    for (int k = 0; k < 12; k++)
    {
        // 4 at half the radius (diagonals), 8 at the radius
        float angle = k < 4 ? (k + 0.5) * (UNITY_PI * 0.5) : (k - 4) * (UNITY_PI * 0.25);
        float r = k < 4 ? 0.5 * radius : radius;
        int2 t = clamp(int2(floor(p + r * float2(cos(angle), sin(angle)) + 0.5)), int2(0, 0), last);
        float4 a = _KKSU_RTReflection.Load(int3(t, 0));
        float d = LinearEyeDepth(KKSU_SceneDepthRaw(clamp(KKSU_HalfToFull(t), int2(0, 0), lastFull))); // the depth copy may be supersampled (KKSULights.cginc)
        float w = exp(-abs(d - kksu_EyeDepth) / tolerance) * saturate(a.a);
        sum += a.rgb * w;
        total += w;
    }
    if (total < 1e-3 || !all(isfinite(sum)))
        return centre;
    return float4(max(sum / total, 0.0), centre.a);
#else
    return centre;
#endif
}

// the character's sweat, 0..1 (ChaFileStatus.skinTuyaRate, set on each body and face by SkinBodyMask.cs; KKSU_SkinSmoothness)
float _KKSU_SkinSweat;

// the fuzz's weight where it is: the region's vellus hair (skin regions: cheeks and forearms most, palms, soles and the
// mouth none), none on nails, lips and under a wet film (no vellus hair there, or flattened: sweat too lays the hairs down on
// the skin)
float KKSU_SkinFuzzWeight(KKSUSurface s, bool face)
{
    float4 r = saturate(s.skinRegion);
    float bare = max(max(max(r.x, r.y), r.w), s.skinGloss.w > 0.5 ? saturate(_KKSU_SkinSweat) : 0.0);
    return saturate(saturate(_KKSU_SkinLook.x) * max(s.skinArea.y, 0.0)) * (1.0 - bare);
}

// the fuzz's colour: colourless hairs lit through the skin's colour, half and half
float3 KKSU_SkinFuzzTint(KKSUSurface s)
{
    return lerp(float3(1.0, 1.0, 1.0), saturate(s.albedo), 0.5);
}

// peach fuzz: the fine vellus hairs on cheeks and forearms send light back at grazing angles, a soft sheen along the silhouette
// and the terminator (Charlie distribution, Neubelt visibility: as the room's cloth sheen, RoomStandard.shader). Colourless
// hairs over the skin: half white, half the skin's colour
float KKSU_SkinFuzz(float3 n, float3 v, float3 l)
{
    const float alpha = 0.5;
    float3 h = normalize(l + v);
    float nl = saturate(dot(n, l)), nv = saturate(dot(n, v)), nh = saturate(dot(n, h));
    float inv = 1.0 / alpha;
    float d = (2.0 + inv) * pow(max(1.0 - nh * nh, 1e-4), inv * 0.5) / (2.0 * UNITY_PI);
    float vis = 1.0 / (4.0 * (nl + nv - nl * nv) + 1e-4);
    return d * vis * UNITY_PI * nl;
}

// how much of the light around the fuzz sends back: its directional albedo, the lobe above integrated over the hemisphere
// (0.083 head-on, 0.45 at n.v 0.2, 0.62 at 0.05; this fit within 0.005)
float KKSU_SkinFuzzAlbedo(float nv)
{
    float x = 1.0 - saturate(nv);
    float x2 = x * x;
    return 0.083 + 0.293 * x + 0.135 * x2 + 0.187 * x2 * x2 * x2;
}

// the face's T-zone in Koikatsu's face texture coordinates (one layout for every head; skin debug view 6, 20261101_195138:
// u 0.5 down the middle of the nose, v 0.5 at the eyes, the nose's tip near v 0.38, the mouth 0.29, the chin 0.18 - 0.25,
// the forehead from 0.55 up): the forehead, the nose and its bridge, the chin, with soft edges (no seam in the highlight)
float KKSU_FaceOil(float2 uv)
{
    float2 p = frac(uv);
    float across = abs(p.x - 0.5);
    float forehead = smoothstep(0.53, 0.60, p.y) * (1.0 - smoothstep(0.16, 0.26, across));
    float nose = (1.0 - smoothstep(0.035, 0.075, across)) * smoothstep(0.33, 0.37, p.y) * (1.0 - smoothstep(0.55, 0.60, p.y));
    float chin = (1.0 - smoothstep(0.06, 0.12, across)) * (1.0 - smoothstep(0.21, 0.26, p.y));
    return saturate(max(max(forehead, nose), 0.7 * chin));
}

// 皮肤部位图（SkinBodyMask.cs：按 KKS 网格的骨骼分区，规则包 profiles.skinRegions；身体、脸各一张，512 x 512）。
// RGBA8：R 表面的膜（0..1 = -1..2：皮脂 -1..1，2 黏膜的黏液水膜），G 绒毛（0..1 = 0..2 倍），B 毛孔网格每格有毛孔的概率，A 毛孔半径（格，x2）。
// 用 Load 手动双线性读：皮肤主通道的 16 个采样器已用满
Texture2D _KKSU_SkinRegionBody;
Texture2D _KKSU_SkinRegionFace;
float4 _KKSU_SkinRegionOn; // x 身体图在，y 脸部图在，z 身体静脉图在，w 脸部静脉图在
// 2026-11-12: millimetres a unit of uv0 over the texture (SkinBodyMask.cs ScaleTexels: R8, (log2 - 4) / 12, 128 square, grown and
// smoothed), with the region maps: what is sized in millimetres on the skin keeps its size where the texture is stretched and on
// any mesh (the sweat's beads, KKPNormals.cginc KKSU_SweatBeads)
Texture2D _KKSU_SkinScaleBody;
Texture2D _KKSU_SkinScaleFace;

// bilinear by hand (Load: no sampler needed), wrapping; face and body fallbacks where the map is not there (about 0.3 m and 1.5 m
// a unit of the vanilla meshes' coordinates)
// the scale map (SkinBodyMask.cs), bilinear across its wrap: x (log2 of the millimetres a texture unit - 4) / 12, y (2026-11-12)
// the dermis's blood against skin.default's, (log2 + 1) / 2
float2 KKSU_SkinScaleMap(float2 uv, bool face)
{
    float2 p = frac(uv) * 128.0 - 0.5;
    int2 i = (int2)floor(p);
    float2 f = p - floor(p);
    int2 i0 = int2(uint2(i + 128) & 127u), i1 = int2(uint2(i + 129) & 127u); // 128 a power of two: a mask, not a modulus
    float2 a, b, c, d;
    if (face)
    {
        a = _KKSU_SkinScaleFace.Load(int3(i0.x, i0.y, 0)).rg; b = _KKSU_SkinScaleFace.Load(int3(i1.x, i0.y, 0)).rg;
        c = _KKSU_SkinScaleFace.Load(int3(i0.x, i1.y, 0)).rg; d = _KKSU_SkinScaleFace.Load(int3(i1.x, i1.y, 0)).rg;
    }
    else
    {
        a = _KKSU_SkinScaleBody.Load(int3(i0.x, i0.y, 0)).rg; b = _KKSU_SkinScaleBody.Load(int3(i1.x, i0.y, 0)).rg;
        c = _KKSU_SkinScaleBody.Load(int3(i0.x, i1.y, 0)).rg; d = _KKSU_SkinScaleBody.Load(int3(i1.x, i1.y, 0)).rg;
    }
    return lerp(lerp(a, b, f.x), lerp(c, d, f.x), f.y);
}

float KKSU_SkinMmPerUv(float2 uv, bool face)
{
    if (face ? _KKSU_SkinRegionOn.y < 0.5 : _KKSU_SkinRegionOn.x < 0.5)
        return face ? 300.0 : 1500.0;
    return exp2(4.0 + 12.0 * KKSU_SkinScaleMap(uv, face).x);
}

// 2026-11-12 (the face a hollow plastic shell, no flesh; no blood colour on the cheeks or ears): the skin's
// flush by region - the rule packs' skinRegions blood, the dermis's blood there against the body's skin, in the scale map (smooth
// across the regions, about a centimetre). Its colour: per channel 2^(log2 of the blood x the colour's log2 per doubling of it),
// the doubling's from skin.default's blood by the dipole the mucosa's hyperemia uses (TissueFlush.SkinBloodPerDoubling; x 0.83 /
// 0.63 / 0.60 for twice the blood). On the card's colour where it is skin (not the lips' or mucosa's own: they have theirs)
float4 _KKSU_SkinBlood; // xyz log2 of the colour per doubling of the blood, w 1 on ([Skin] Blood colour by region)
float3 KKSU_SkinBloodColour(float2 uv, bool face)
{
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    // not in the realistic style as the realistic line has it (v1, b846559)
    if (KKSU_REALISTIC_V1 || _KKSU_SkinBlood.w < 0.5 || (face ? _KKSU_SkinRegionOn.y < 0.5 : _KKSU_SkinRegionOn.x < 0.5))
        return float3(1.0, 1.0, 1.0);
    float doublings = KKSU_SkinScaleMap(uv, face).y * 2.0 - 1.0;
    return exp2(doublings * _KKSU_SkinBlood.xyz);
#else
    return float3(1.0, 1.0, 1.0);
#endif
}
Texture2D _KKSU_SkinRegionColorsBody; // 调试视图 7：每个部位一种颜色（SkinBodyMask.cs）
Texture2D _KKSU_SkinRegionColorsFace;

float4 KKSU_RegionLoad(Texture2D map, float2 uv)
{
    // by the map's own size (SkinBodyMask.cs: 1024, the vein maps 512 on the Low video memory tier), wrapped
    uint w, h;
    map.GetDimensions(w, h);
    int2 size = int2(max(w, 1u), max(h, 1u));
    float2 p = frac(uv) * float2(size) - 0.5;
    int2 b = int2(floor(p));
    float2 f = p - float2(b);
    float4 m00 = map.Load(int3((b + size) % size, 0));
    float4 m10 = map.Load(int3((b + int2(1, 0) + size) % size, 0));
    float4 m01 = map.Load(int3((b + int2(0, 1) + size) % size, 0));
    float4 m11 = map.Load(int3((b + int2(1, 1) + size) % size, 0));
    return lerp(lerp(m00, m10, f.x), lerp(m01, m11, f.x), f.y);
}

// 2026-11-03：黏膜的细节图（SkinBodyMask.cs BuildRegions）：黏膜所在的那一小块纹理坐标单独画一张 512 x 512，比整张身体图细几倍
// （SAC 私处网格上 1.84 mm 一个纹素时，小阴唇、前庭几毫米宽的黏膜只剩两三个纹素，被平均成皮肤）。xy 矩形的角，zw 大小；0 没有
Texture2D _KKSU_SkinRegionBodyDetail;
float4 _KKSU_SkinRegionBodyDetailRect;

// 矩形里的细节图（双线性，边上夹住不绕回），q 是矩形里的坐标 0..1
float4 KKSU_RegionLoadClamped(Texture2D map, float2 q)
{
    uint w, h;
    map.GetDimensions(w, h);
    int2 last = int2(max(w, 1u), max(h, 1u)) - 1;
    float2 p = saturate(q) * float2(last + 1) - 0.5;
    int2 b = int2(floor(p));
    float2 f = p - float2(b);
    float4 m00 = map.Load(int3(clamp(b, int2(0, 0), last), 0));
    float4 m10 = map.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0));
    float4 m01 = map.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0));
    float4 m11 = map.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0));
    return lerp(lerp(m00, m10, f.x), lerp(m01, m11, f.x), f.y);
}

// 这一处皮肤的部位性质：x 表面的膜（皮脂 -1..1，2 黏膜的黏液水膜），y 绒毛倍数 0..2，z 毛孔每格概率，w 毛孔半径（格）。
// 没有部位图时：脸按 UV 里的 T 区，毛孔不画；身体全按默认
float4 KKSU_SkinArea(float2 uv, bool face)
{
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (face && _KKSU_SkinRegionOn.y > 0.5)
    {
        float4 m = KKSU_RegionLoad(_KKSU_SkinRegionFace, uv);
        return float4(m.r * 3.0 - 1.0, m.g * 2.0, m.b, m.a * 0.5);
    }
    if (!face && _KKSU_SkinRegionOn.x > 0.5)
    {
        float4 m = KKSU_RegionLoad(_KKSU_SkinRegionBody, uv);
        // 黏膜细节图的矩形里读它，矩形外沿的 1/16 里过渡回整张图（两张图在那里画的是同样的顶点，只是粗细不同）
        float4 rect = _KKSU_SkinRegionBodyDetailRect;
        if (rect.z > 0.0 && rect.w > 0.0)
        {
            float2 q = (frac(uv) - rect.xy) / rect.zw;
            if (all(q > 0.0) && all(q < 1.0))
            {
                float inner = saturate(min(min(q.x, q.y), min(1.0 - q.x, 1.0 - q.y)) * 16.0);
                m = lerp(m, KKSU_RegionLoadClamped(_KKSU_SkinRegionBodyDetail, q), inner);
            }
        }
        return float4(m.r * 3.0 - 1.0, m.g * 2.0, m.b, m.a * 0.5);
    }
#endif
    return float4(face ? KKSU_FaceOil(uv) : 0.0, 1.0, 0.0, 0.0);
}

// 皮下浅静脉（可选，"Visible veins"，默认关；SkinBodyMask.cs BuildVeins，规则包 profiles.skinVeins + skinRegions 的 veins）。
// 静脉图（身体）RG：R 强度（到静脉线的距离按高斯衰减）x 部位可见度，G 静脉中心的深度（mm / 4）。
// 血液什么颜色都吸收，但只有红光能在皮肤里走到静脉的深度（蓝绿光在浅层就被吸收、散射回来了）：静脉上方的皮肤少反射红光，
// 看起来偏青蓝。每种颜色扣除 = 强度 x 光下到静脉再回来的比例 e^(-2 深度 / δ)（扩散近似，Jensen et al. 2001）：
// _KKSU_SkinVeinReach 已是 δ / 2（SkinScattering.cs 按东亚年轻女性的人体实测标定：深于约 1.9 mm 的静脉看不见）。黑色素在表皮就吸收了一部分：深肤色的反差更小
Texture2D _KKSU_SkinVeinsBody;
Texture2D _KKSU_SkinVeinsFace; // the face's (temples, lower eyelids); _KKSU_SkinRegionOn.w
float4 _KKSU_SkinVein;      // x 静脉正上方最多扣掉的比例（强度 x 体质 x 0.6），0 关；y 深度倍数（体质：偏胖更深）
float4 _KKSU_SkinVeinReach; // xyz 每种颜色往返衰减的长度 δ / 2（mm）

float2 KKSU_SkinVeinAt(float2 uv, bool face)
{
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (!face && _KKSU_SkinRegionOn.z > 0.5)
    {
        float4 m = KKSU_RegionLoad(_KKSU_SkinVeinsBody, uv);
        return float2(m.r, m.g * 4.0);
    }
    if (face && _KKSU_SkinRegionOn.w > 0.5)
    {
        float4 m = KKSU_RegionLoad(_KKSU_SkinVeinsFace, uv);
        return float2(m.r, m.g * 4.0);
    }
#endif
    return 0;
}

// 静脉上方漫反射保留的比例（每种颜色）。
// 红光按标定的距离（深于约 1.9 mm 看不见）；绿光、蓝光按扩散近似里各自的往返衰减相对红光的比例 e^(-2 深度 (1/ℓ - 1/ℓ红))
// （ℓ = 每种颜色的扩散平均自由程 = 4 x _KKSU_SkinVeinReach，Jensen et al. 2001）：1 mm 深时绿光约为红光的 0.4、蓝光约 0.1。
// 之前三种颜色各用自己的标定距离，绿光只有红光的约 5 %：静脉上只少了红，在暖光下亮的皮肤上成了浅薄荷色的线，像一道单独的
// 高光（2026-11-02）。强度只决定到达静脉深度的光被吸收多少（最多全部）：极端强度下也不会比光能到达的更多（之前红光
// 可以被扣光，整条成了青色）
float3 KKSU_SkinVeinTint(float2 vein, float3 albedo)
{
    if (_KKSU_SkinVein.x <= 0.0 || vein.x <= 0.0)
        return 1.0;
    float depth = vein.y * _KKSU_SkinVein.y;
    float3 reachLength = max(_KKSU_SkinVeinReach.xyz, 0.05);
    float red = exp(-depth / reachLength.x);
    float3 reach = red * exp(-0.5 * depth * (1.0 / reachLength - 1.0 / reachLength.x));
    float fair = saturate(dot(albedo, float3(0.2126, 0.7152, 0.0722)) / 0.35);
    return 1.0 - saturate(_KKSU_SkinVein.x * vein.x * fair) * reach;
}

// 毛孔（可选，"Pore detail"，_KKSU_SkinLook.w，默认 0）：毛囊开口处的小凹坑。网格在皮肤贴图坐标里固定（脸 400 格 / 单位、
// 身体 2000 格 / 单位，SkinBodyMask.cs 同值；随皮肤一起动，图案不错位），每格按部位图的概率有没有毛孔、按真实毫米尺寸定半径
// （部位图里已按每个三角形的实际面积换算：胸部贴图被拉伸也不放大）。只倾斜高光的法线：次表面散射把毛孔从漫反射里抹平。
// 一个毛孔在画面上跨不到约 3 个像素就不画（比像素还细的图案会闪；它对高光的平均影响已经包含在实测的粗糙度里）。
// 画的是看得见的（撑大的）毛孔：东亚女性脸颊约 0.3 mm、每平方厘米十几到二十个（人体实测）；4K 全脸特写里约
// 2.5–3 像素，开始看得见，镜头更近时清楚。身体的毛孔开口约 0.06–0.1 mm，任何机位都小于一个像素（和真实一样看不见）。
// 第一版按贴图坐标定尺寸、身体每 1.5 mm 一个：胸部贴图拉伸，夜里灯光高光里成了一层橘皮纹理（20261101_223218）
float2 KKSU_PoreHash(float2 p)
{
    float3 p3 = frac(p.xyx * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

float3 KKSU_SkinPoreOffset(float2 uv, float3 tangent, float3 bitangent, bool face, float4 area, float4 region, out float cavity)
{
    cavity = 1.0;
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    // 没有毛孔或被盖住的地方：指甲（甲板）、嘴唇（无毛皮肤）、湿的地方（水膜填平毛孔）不画；乳晕减弱（乳头无毛囊，乳晕边缘少量）
    float4 r = saturate(region);
    float strength = saturate(_KKSU_SkinLook.w) * (1.0 - max(max(r.x, r.y), r.w)) * (1.0 - 0.7 * r.z);
    float chance = saturate(area.z);
    float radius = clamp(area.w, 0.0, 0.45);
    if (strength <= 0.0 || chance <= 0.0 || radius <= 0.001)
        return float3(0.0, 0.0, 0.0);
    float2 p = frac(uv) * (face ? 400.0 : 2000.0);
    float footprint = max(length(ddx(p)), length(ddy(p))); // cells a pixel
    float fade = smoothstep(2.0, 4.0, 2.0 * radius / max(footprint, 1e-6)); // the pore's width in pixels
    if (fade <= 0.0)
        return float3(0.0, 0.0, 0.0);
    float2 cell = floor(p);
    float2 f = p - cell;
    float best = 1e9, bestRadius = radius;
    float2 toPore = float2(0.0, 0.0);
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            float2 o = float2(x, y);
            float2 h = KKSU_PoreHash(cell + o + 17.31);
            if (h.x >= chance)
                continue; // no follicle in this cell
            // each pore its own size (0.6 - 1.4 x): all of one size read as stubble (20261102)
            float r = radius * (0.6 + 0.8 * h.y);
            float2 d = f - (o + r + (1.0 - 2.0 * r) * KKSU_PoreHash(cell + o));
            float dd = dot(d, d) / (r * r); // the nearest in its own size
            if (dd < best)
            {
                best = dd;
                bestRadius = r;
                toPore = d;
            }
        }
    }
    if (best > 1e8)
        return float3(0.0, 0.0, 0.0);
    // a dimple of this radius round the nearest pore: height -exp(-d^2 / r^2); its slope, at most 0.35 x strength (the slope
    // peaks at 0.858 / r)
    float r2 = bestRadius * bestRadius;
    float dimple = exp(-best);
    float2 slope = (2.0 * toPore / r2) * dimple * (bestRadius / 0.858) * 0.35 * strength * fade;
    // its funnel hides a little of the light around from its floor (at most 8 % at the centre; the light under the skin fills
    // the rest in). A quarter made dark dots that read as stubble on a woman's face (20261102)
    cavity = 1.0 - 0.08 * strength * fade * dimple;
    return -(slope.x * normalize(tangent) + slope.y * normalize(bitangent));
#else
    return float3(0.0, 0.0, 0.0);
#endif
}

// 2026-11-11, the realistic style (the realistic line: the realistic skin looked plastic; the reference to follow - a
// broad faint sheen with a fine scatter of tiny bright points over the lit skin, no glaze). The skin's oily film is not one
// sheet: sebum and sweat lie on the horny layer as droplets and islands round the follicles' and sweat glands' openings.
// Each droplet is a small smooth dome, and somewhere on a dome the normal mirrors the light into the eye: every droplet
// glints. A continuous film of one smoothness (the semi-gloss lobe mixed evenly over the skin) mirrors the light and the room
// as a glaze - the plastic look. Here, by how large a droplet is on the screen:
//   near (a droplet two pixels across and more): the droplets themselves, at most one a cell of the pores' grid
//     (KKSU_SkinPoreOffset: about a millimetre on the body - the follicles' and sweat glands' spacing, 实测 100 - 200 a square
//     centimetre), anywhere in it, where there is one (6 in 10 cells) a dome of the film's own surface (alpha 0.03, a liquid's: near a mirror) whose normal
//     turns outwards towards its rim, up to the contact angle (30 degrees: sebum wets the horny layer well; an estimate)
//   far (smaller): the many droplets a pixel holds give the film's lobe the spread of their domes' normals - alpha^2 the
//     domes' mean squared slope, for a spherical cap of contact angle t (-ln(1 - sin^2 t) - sin^2 t) / sin^2 t: 0.151 at 30
//     degrees, alpha 0.39 - a broad, faint sheen; and a pixel holds as many droplets as chance gives it (Poisson about the
//     mean, at the pixel's own scale: the glint), so the lit skin glitters, finer and evener the further off.
// How much of the skin they cover is the film's coverage (KKSU_SkinOilFilm: [Skin] Skin surface film, more on the T-zone);
// each droplet its own size (0.6 - 1.4 x), as the pores. Fixed in the skin's texture coordinates: the glitter stays on the skin.
// Returns x the coverage here, y the film lobe's alpha^2, z the glint (1 on average); tilt: the film normal's turn here
static const float KKSU_DropChance = 0.6;
static const float KKSU_DropSinContact = 0.5;  // sin 30 degrees
static const float KKSU_DropDomeAlpha2 = 0.151;
static const float KKSU_DropSurfaceAlpha = 0.03;

// the droplets a group of cells 2^level a side holds against the mean (Poisson; its normal approximation from 12 on)
float KKSU_DropCount(float2 p, float level)
{
    float side = exp2(level);
    float mean = KKSU_DropChance * side * side;
    float u = KKSU_PoreHash(floor(p / side) + level * 37.13 + 91.7).x;
    if (mean > 12.0)
    {
        float z = log(max(u, 1e-4) / max(1.0 - u, 1e-4)) / 1.702; // the logistic fit of the normal's quantile
        return max(1.0 + z / sqrt(mean), 0.0);
    }
    float pk = exp(-mean), sum = pk, k = 0.0;
    [loop]
    for (int j = 1; j < 48; j++)
    {
        if (u <= sum)
            break;
        pk *= mean / j;
        sum += pk;
        k = j;
    }
    return k / max(mean, 1e-4);
}

float3 KKSU_SkinDroplets(float2 uv, float3 tangent, float3 bitangent, bool face, float cover, out float3 tilt)
{
    tilt = float3(0.0, 0.0, 0.0);
    float wide = KKSU_DropDomeAlpha2 + KKSU_DropSurfaceAlpha * KKSU_DropSurfaceAlpha;
    float3 result = float3(saturate(cover), wide, 1.0);
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    float2 p = frac(uv) * (face ? 400.0 : 2000.0);
    float footprint = max(max(length(ddx(p)), length(ddy(p))), 1e-5); // cells a pixel
    if (cover <= 1e-4)
        return result;
    // in cells: placed anywhere in their cell (they may overlap: 1 - exp(-chance pi r^2) of the skin covered); held within the
    // nine cells searched. At most one a cell kept within it, a droplet a third of a cell wide stood in a grid
    float radius = min(sqrt(-log(1.0 - min(saturate(cover), 0.95)) / (UNITY_PI * KKSU_DropChance)), 0.7);
    float near = smoothstep(1.0, 2.0, 2.0 * radius / footprint); // a droplet's width in pixels
    if (near < 1.0)
    {
        float level = log2(footprint);
        float l0 = floor(level);
        result.z = lerp(KKSU_DropCount(p, l0), KKSU_DropCount(p, l0 + 1.0), level - l0);
    }
    if (near > 0.0)
    {
        float2 cell = floor(p);
        float2 f = p - cell;
        float best = 1e9, bestRadius = radius;
        float2 toDrop = float2(0.0, 0.0);
        [unroll]
        for (int y = -1; y <= 1; y++)
        {
            [unroll]
            for (int x = -1; x <= 1; x++)
            {
                float2 o = float2(x, y);
                float2 h = KKSU_PoreHash(cell + o + 53.71);
                if (h.x >= KKSU_DropChance)
                    continue;
                float r = min(radius * (0.6 + 0.8 * h.y), 0.95);
                float2 d = f - (o + KKSU_PoreHash(cell + o + 7.31));
                float dd = dot(d, d) / (r * r);
                if (dd < best)
                {
                    best = dd;
                    bestRadius = r;
                    toDrop = d;
                }
            }
        }
        float inside = 0.0;
        float3 domeTilt = float3(0.0, 0.0, 0.0);
        if (best < 4.0)
        {
            float aa = footprint / bestRadius; // a pixel in the droplet's radii
            float dist = sqrt(best);
            inside = 1.0 - smoothstep(1.0 - aa, 1.0 + aa, dist);
            float2 q = toDrop / bestRadius * min(dist, 1.0) / max(dist, 1e-4); // within the dome, 0 at its top, 1 at its rim
            float sinT = KKSU_DropSinContact * length(q);
            float2 slope = q * KKSU_DropSinContact / sqrt(max(1.0 - sinT * sinT, 1e-3)); // outwards, tan of the turn
            domeTilt = slope.x * normalize(tangent) + slope.y * normalize(bitangent);
        }
        result = lerp(result, float3(inside, KKSU_DropSurfaceAlpha * KKSU_DropSurfaceAlpha, 1.0), near);
        tilt = domeTilt * inside * near;
    }
#endif
    return result;
}

// how smooth the skin is where it is (s.skinRegion, Koikatsu's own masks; KKPSkinFrag.cginc): nails a hard polished keratin
// plate (0.75), lips moist (0.62), nipples and areolae the skin's own, liquid on the skin a wet film (0.9). The face
// (unless the card brings its own smoothness): as measured faces (Weyrich et al. 2006, per-region Torrance-Sparrow fits) the
// cheeks rougher (0.40, alpha 0.36), the oilier T-zone sharper (0.47, alpha 0.28), between them a soft gradient; the body the
// class's 0.45. The skin regions' sebum (s.skinArea.x, -1..1) moves it: +0.07 at the T-zone's +1, -0.10 at the palms' and
// soles' -1 (no oil glands, a thick horny layer: 0.35, alpha 0.42). Mucosa (the mouth's lining, the genital mucosa: skinArea.x
// 2) has no horny layer and a continuous film of saliva or mucus over it: 0.85 (alpha 0.02), near standing liquid (0.90) and
// smoother than the tongue (0.65: its papillae). 0.70 at first was hardly told from skin (2026-11-02); an estimate
float KKSU_SkinMucus(KKSUSurface s)
{
    return saturate(s.skinArea.x - 1.0);
}

// stage 2 (2026-11-12, docs/skin/私处与乳房.md; [Skin] Breast and vulva arousal response): her congestion per character (TissueFlush.cs,
// set on the body's renderer only): x 0 at rest .. 1 at full arousal's, y 1 on (0: as before)
float4 _KKSU_Intimate; // z: [Skin] Labia pigmentation (0..1)
// 2026-11-12: the body's millimetres a texture unit over the vulva's mucosa and cleft skin (SkinBodyMask.cs; 0: none), the cleft
// skin's rugae's scale (KKPNormals.cginc KKSU_CleftRugae)
float _KKSU_VulvaScale;

// 2026-11-12 (docs/skin/私处与乳房.md 2.6): the vulva's cleft skin (the labia minora's outer faces, the labia majora's inner
// faces: SkinBodyMask.cs MucosaByShape), 0..1, from the body map's alpha where it holds no pores (its blue 0); the body only,
// with [Skin] Breast and vulva arousal response
// 2026-11-12 (2.12): the body map's alpha where it holds no pores is 0.35 x the vulva's skin around it + 0.65 x its cleft skin
// (SkinBodyMask.cs Encode; the cleft skin lies within the other, so the code rises with each)
float KKSU_SkinCleft(float4 area, bool face)
{
    if (face || _KKSU_Intimate.y < 0.5)
        return 0.0;
    float code = saturate(area.w * 2.0) * saturate(1.0 - area.z * 255.0); // only where the texel has no pores at all (SkinBodyMask.cs Encode: skin with pores has at least 2 / 255)
    return saturate((code - 0.35) * 1.538462) * (1.0 - saturate(area.x - 1.0));
}

// 2.12: the vulva's skin around the cleft - the labia majora, the perineum - darker than the thigh too: 2 % more of the epidermis
// in melanosomes at the setting's 0 (estimate: no measurement against the thigh, only "sometimes a little darker"), 0.4 of the
// setting's added melanin with it, where the cleft skin is not (the cleft's own: KKSU_TissueFlush). Its own factor on the
// drawn colour, apart from KKSU_TissueFlush: worked out inside that function, the d3d11 shader compiler process crashed on every
// skin shader's forward fragment program (three ways of writing it)
// 2026-11-12 (docs/skin/私处与乳房.md 2.17): where the skin is around the vulva, by the pixel's own distance from the vulva's centre
// bone (_KKSU_VulvaCentre: xyz its position in the world, w millimetres a world unit; SkinBodyMask.cs, each frame), all of it
// within 22 mm, none from 45 mm - the same rule the mesh's analysis used, now per pixel. It was read from the region map, which
// holds it only in texels without pores (texels of about 1 mm, laid as the texture's coordinates lie): with the pores' test
// made exact (the fingers, 2026-11-12) it ended in a hard, jagged edge on one side of the vulva (s7: it read as a stain)
float4 _KKSU_VulvaCentre;

float3 KKSU_VulvaPigment(float4 area, bool face, float3 posWS)
{
    if (face || _KKSU_Intimate.y < 0.5 || _KKSU_VulvaCentre.w <= 0.0 || KKSU_REALISTIC_V1) // not in the realistic style as the realistic line has it (v1, b846559)
        return float3(1.0, 1.0, 1.0);
    float code = saturate(area.w * 2.0) * saturate(1.0 - area.z * 255.0); // only where the texel has no pores at all (SkinBodyMask.cs Encode: skin with pores has at least 2 / 255)
    float cleft = saturate((code - 0.35) * 1.538462);
    float distMm = length(posWS - _KKSU_VulvaCentre.xyz) * _KKSU_VulvaCentre.w;
    float around = (1.0 - smoothstep(22.0, 45.0, distMm)) * (1.0 - cleft) * (1.0 - saturate(area.x - 1.0));
    // 2026-11-12 (2.19): none by default - the 2 % more melanosomes at [Skin] Labia pigmentation 0 was an estimate (no measurement
    // against the thigh) and read as a cream-yellow mons on the pale anime skin (the realistic line's A/B, 霍尔海雅); with the
    // setting only
    return exp2(-0.4 * saturate(_KKSU_Intimate.z) * around * float3(0.48993, 0.85868, 1.67236)); // 0.012 x (28.3, 49.6, 96.6) / ln 2
}

// how much of the surface the mucus film covers - wider than the mucosa itself on the body (the vulva). The film is a liquid: it
// spreads past the epithelium's edge onto the skin it touches (the labia's inner faces lie on one another) and stays there, so the
// moist zone runs a little beyond the tissue's boundary; with arousal the vaginal transudate (lubrication within 10 - 30 s of
// stimulation, 转引) wets the vestibule and the labia's inner faces further. Within the mucosa's shape-found band only (its share
// above 0: never on skin the shape test left alone): the share x 2 at rest (all of it wet from a share of 1/2), x 4 at full
// arousal (from 1/4); estimates. The mouth as before (saliva covers its mucosa already)
float KKSU_MucusFilm(KKSUSurface s, bool face)
{
    float mucus = KKSU_SkinMucus(s);
    if (face || _KKSU_Intimate.y < 0.5 || KKSU_REALISTIC_V1) // the mucosa's own in the realistic style as the realistic line has it (v1, b846559)
        return mucus;
    return saturate(mucus * lerp(2.0, 4.0, saturate(_KKSU_Intimate.x)));
}

// how much of the skin a water film covers: liquid on it (Koikatsu's mask), sweat (2026-11-02). It reflects as water (F0 0.02,
// KKSU_SkinF0), and under it the horny layer reflects next to nothing (skin 1.4 against water 1.33: F0 about 0.0007), so the
// broad lobe goes (KKSU_SkinSpecular's region.w). The mucus over mucosa and the saliva on the lips are their own lobe since
// 2026-11-03 (KKSU_SkinFilm)
// 2026-11-12: sweat is not a continuous film on skin: water on the horny layer's sebum stands in beads (a contact angle near
// 75 - 90 degrees on skin, more where it is oily; estimates), between them the skin and its oily film stay as they were. The
// beads are KKPNormals.cginc KKSU_SweatBeads (s.skinBead): under one the skin is covered, as under the game's liquid
float KKSU_SkinWetFilm(KKSUSurface s)
{
    return max(saturate(s.skinRegion.w), saturate(s.skinBead.x));
}

// the skin's own surface film (2026-11-03: the skin read as dry, not tender as young skin is). The sebum the glands spread
// over the horny layer, with the water the layer holds, fills its finest furrows and levels the surface between them; where it
// levels it, it gives a sharp lobe of its own beside the horny layer's broad ones - the dewy core of young skin's highlight -
// mixed by how much of the surface it covers, as the mucus and the saliva below. The film's own colour and its light under the
// skin are those of the skin: only the surface changes. How much it covers follows the regions' sebum (s.skinArea.x): twice the
// base at the T-zone's +1, none on the palms' and soles' -1 (measured surface lipids run 100 - 200 ug/cm^2 on the forehead, under
// 10 on the limbs: a film of 1 - 2 um against 0.1). None on nails, on the lips' vermilion (no oil glands; their saliva is
// KKSU_SkinFilm's) and on mucosa, none under standing water (liquid, sweat: their own smooth surface), none on a PBR card (its
// smoothness stands for its skin). _KKSU_SkinFilmSkin: x the coverage at sebum 0 ([Skin] Skin surface film; 0 off), y the
// film's smoothness, z its F0 (sebum's index about 1.47 from the squalene, triglycerides and wax esters it is made of: 0.036;
// estimates)
float4 _KKSU_SkinFilmSkin;

// the sweat's beads' share of the surface here (s.skinBead.x; none on nails, lips, mucosa or under the game's liquid)
float KKSU_SkinBeadCover(KKSUSurface s)
{
    float4 r = saturate(s.skinRegion);
    return saturate(s.skinBead.x) * (1.0 - max(r.x, r.y)) * (1.0 - KKSU_SkinMucus(s));
}

float KKSU_SkinOilFilm(KKSUSurface s, bool face)
{
    if (_KKSU_SkinFilmSkin.x <= 0.0 || _KKSU_Pbr > 0.5)
        return 0.0;
    float4 r = saturate(s.skinRegion);
    float sebum = clamp(s.skinArea.x, -1.0, 1.0);
    float bare = max(r.x, face ? r.y : 0.0);
    return saturate(_KKSU_SkinFilmSkin.x * (1.0 + sebum)) * (1.0 - bare) * (1.0 - KKSU_SkinWetFilm(s)) * (1.0 - KKSU_SkinMucus(s));
}

// the film of saliva or mucus over the lips and mucosa (docs/skin/黏膜.md): x how much of the surface it covers, y its smoothness.
// It is its own lobe beside the tissue's, mixed by that coverage - not a smoothness between the two: a part covered and a part
// bare give two highlights, a sharp and a broad, not one of middling width, and under the film the tissue reflects next to
// nothing (n 1.40 against 1.335: F0 about 0.0006). The film's surface tension levels the tissue's sub-millimetre relief within
// milliseconds, so its lobe is near a mirror.
//   mucosa: always covered (measured saliva films 44 um inside the cheek, 69 um on the tongue; the vaginal film thicker):
//     smoothness 0.85 (alpha 0.0225; a continuous film 0.02 - 0.05), water's F0 0.02 (n 1.335)
//   lips: no oil glands, wetted by saliva that dries in minutes and stays last in the furrows. Bare lips (the game's default gloss
//     0) partly covered (0.3); the card's lip gloss raises it to all of the lips at 1 (a glossed or freshly licked lip):
//     smoothness 0.80 (alpha 0.04, a thinner film)
//   skin: its own oily film (KKSU_SkinOilFilm above), wherever the water films leave it: its smoothness and F0
// z: the films' F0, water's 0.02 and the oily film's, by their shares
// how much of the surface the water films (mucus, saliva) cover: KKSU_SkinFilm's water part; their lobe takes the film's levelled
// surface (s.skinFilmNormal, KKPNormals.cginc KKSU_FilmNormal), the skin's oily film the skin's own (1 um of sebum fills nothing)
float KKSU_SkinWaterFilm(KKSUSurface s, bool face)
{
    float mucus = KKSU_MucusFilm(s, face);
    float lipGloss = face && s.skinGloss.w > 0.5 ? saturate(s.skinGloss.y) : 0.0;
    float lips = face ? saturate(s.skinRegion.y) * lerp(0.3, 1.0, lipGloss) * (1.0 - mucus) : 0.0;
    // 2026-11-12: the sweat's beads are water too, on their own round surface (KKPNormals.cginc KKSU_SweatBeads: the film's
    // normal there)
    // (the realistic style as the realistic line has it has no beads)
    float water = saturate(mucus + lips + (KKSU_REALISTIC_CHARA ? 0.0 : KKSU_SkinBeadCover(s)));
    // 2026-11-11: an applied oil is tens of micrometres thick where it lies, enough to level the relief as the water films do
    return saturate(water + saturate(s.skinOil) * (1.0 - water));
}

float3 KKSU_SkinFilm(KKSUSurface s, bool face)
{
    float mucus = KKSU_MucusFilm(s, face);
    float lipGloss = face && s.skinGloss.w > 0.5 ? saturate(s.skinGloss.y) : 0.0;
    float lips = face ? saturate(s.skinRegion.y) * lerp(0.3, 1.0, lipGloss) * (1.0 - mucus) : 0.0;
    // the realistic style as the realistic line has it: its sebum as droplets,
    // no sweat beads, the mucus film at 0.85; the beads and the mucus film's spread are the anime style's (the skin line's)
    bool droplets = KKSU_REALISTIC_CHARA;
    float beads = droplets ? 0.0 : KKSU_SkinBeadCover(s) * (1.0 - saturate(mucus + lips));
    float water = saturate(mucus + lips + beads);
    float sebum = KKSU_SkinOilFilm(s, face) * (1.0 - water);
    // 2026-11-11, the realistic style: the oily film as droplets (KKSU_SkinDroplets): their coverage here and their lobe; without
    // them worked out (the irradiance pre-pass) their mean coverage and the broad lobe of their domes
    float dropAlpha2 = KKSU_DropDomeAlpha2 + KKSU_DropSurfaceAlpha * KKSU_DropSurfaceAlpha;
    if (s.skinDrop.w > 0.5)
    {
        sebum = saturate(s.skinDrop.x) * (1.0 - water);
        dropAlpha2 = s.skinDrop.y;
    }
    // 2026-11-11: an applied oil ([Skin] Applied oil, KKPNormals.cginc KKSU_AppliedOil) where it lies: thick enough to level the
    // skin's relief, smoothness 0.88 (alpha 0.014; estimate, near a water film's 0.85 - 0.90). Sweat does not wash it off: water
    // beads on oil, the two do not mix
    float applied = saturate(s.skinOil) * (1.0 - water);
    float oil = max(sebum, applied);
    float cover = saturate(water + oil);
    if (cover <= 1e-4)
        return float3(0.0, 0.85, 0.02);
    float sebumSmooth = droplets ? 1.0 - sqrt(sqrt(max(dropAlpha2, 1e-6))) : saturate(_KKSU_SkinFilmSkin.y);
    // 2026-12-15: 0.88 was a mirror - a face under a tree showed the sky between the leaves as hard-edged white patches (a frost).
    // Tens of micrometres of oil level only what is finer than themselves: the skin's furrows (tenths of a millimetre apart,
    // slopes about 0.2) stay in its surface and, finer than the pixel, spread its normals as the mucosa's folds do the mucus
    // film's. At their 0.65 the oil's bright bars in the sun were gone with the frost (实测 2026-12-15), so between the two:
    // 0.78 (alpha 0.05; an estimate, the middle taken - no measured smoothness of oiled skin at hand)
    float oilSmooth = lerp(sebumSmooth, 0.78, saturate(applied / max(oil, 1e-4)));
    // 2026-11-12: a bead's water surface is a mirror (surface tension; 0.95) where the bead is resolved and its round surface
    // is the film's normal; beads finer than the pixel are a spread of cap normals from the skin's up to the contact angle - in
    // all, a broad lobe (0.55; an estimate of the caps' normal spread, as the pores' and the drops' are filtered)
    float beadSmooth = lerp(0.55, 0.95, saturate(s.skinBead.y));
    // 2026-11-12 (docs/skin/私处与乳房.md 2.18): the mucus film follows the mucosa's millimetre folds (tens of micrometres of film
    // level only what is finer than itself); where the folds are finer than the pixel their slopes (about 0.2) are a spread of
    // the film's normals: 0.65 (alpha 0.12; estimate)
    float mucusSmooth = droplets ? 0.85 : lerp(0.85, 0.65, saturate(s.skinFilmSpread));
    float smoothness = (mucusSmooth * mucus + 0.80 * lips + beadSmooth * beads + oilSmooth * oil) / (mucus + lips + beads + oil);
    float f0 = (0.02 * (mucus + lips + beads) + _KKSU_SkinFilmSkin.z * oil) / (mucus + lips + beads + oil);
    return float3(cover, smoothness, f0);
}

// stage 2 (2026-11-11, docs/skin/黏膜.md 9): hyperemia - the lips and the genital mucosa as arousal congests them with blood, per
// character (TissueFlush.cs, set with the skin's maps in SkinBodyMask.cs): rgb the factor on the tissue's drawn colour (the ratio
// of its diffuse reflectance with the blood it has now to that at rest), w 1 where set (0: never set, no change). The face's
// mucosa (the mouth) is not set: it does not take part
float4 _KKSU_LipsFlush;
float4 _KKSU_MucosaFlush;
// 2026-11-12 (docs/skin/私处与乳房.md): the areolae and nipples as their blood is now (the areola swells with arousal), the same
// ratio over the skin's scattering (rule packs: skin.areola), on the body's renderer; w 1 where set
float4 _KKSU_AreolaFlush;
// stage 2 (2026-11-11): the change of the drawn skin colour per unit of luminance (SkinColour.cs: real skin's gamut in the
// realistic style, a look's saturation and hue in anime-plus; w 1 set, 0 as drawn)
float4 _KKSU_SkinGain;
// 2026-11-11: the change per texel in CIELAB, not one offset per unit of luminance for the whole skin. The offset added the
// same colour vector times each texel's luminance: a texel a little lighter took more of it, so the texture's lightness steps
// became hue steps - a card's faint drawn tan line (vanilla dE 1.4 - 2.5) came out a hard red edge across the thighs (a* step
// x3 - 5). Here each texel keeps its own lightness, and its chroma and hue change by the same rule as every other
// texel: the drawn differences keep their size. _KKSU_SkinGain (SkinColour.cs, per character): x 1 a look (anime-plus: y the
// chroma added to every texel, z the hue's turn in radians), 2 real skin's gamut (the realistic style: _KKSU_SkinGamut*), w 1 set.
// The gamut (rule packs skin.default realColour; measured): L the lightness points, C real skin's chroma at them, H x/y the
// hue range (degrees), z its fade, w the strength. A texel of hardly any chroma (C* under 6: its hue means nothing, a white
// drawn skin) is skin all the same, fading to the hue rule by C* 12; a clear fantasy hue (blue, green) beyond the fade stays
float4 _KKSU_SkinGamutL, _KKSU_SkinGamutC, _KKSU_SkinGamutH;

float3 KKSU_LinearToLab(float3 c)
{
    float3 xyz = float3(dot(c, float3(0.4124, 0.3576, 0.1805)) / 0.95047, dot(c, float3(0.2126, 0.7152, 0.0722)),
                        dot(c, float3(0.0193, 0.1192, 0.9505)) / 1.08883);
    float3 f = xyz > 0.008856 ? pow(max(xyz, 1e-6), 1.0 / 3.0) : 7.787 * xyz + 16.0 / 116.0;
    return float3(116.0 * f.y - 16.0, 500.0 * (f.x - f.y), 200.0 * (f.y - f.z));
}

float3 KKSU_LabToLinear(float3 lab)
{
    float fy = (lab.x + 16.0) / 116.0;
    float3 f = float3(fy + lab.y / 500.0, fy, fy - lab.z / 200.0);
    float3 xyz = f > 0.2069 ? f * f * f : (f - 16.0 / 116.0) / 7.787;
    xyz *= float3(0.95047, 1.0, 1.08883);
    return float3(dot(xyz, float3(3.2406, -1.5372, -0.4986)), dot(xyz, float3(-0.9689, 1.8758, 0.0415)), dot(xyz, float3(0.0557, -0.2040, 1.0570)));
}

float KKSU_SkinGamutChroma(float L)
{
    float4 l = _KKSU_SkinGamutL, c = _KKSU_SkinGamutC;
    if (L <= l.y)
        return lerp(c.x, c.y, (L - l.x) / max(l.y - l.x, 1e-3)); // and below the first point, extended
    if (L <= l.z)
        return lerp(c.y, c.z, (L - l.y) / max(l.z - l.y, 1e-3));
    return lerp(c.z, c.w, (L - l.z) / max(l.w - l.z, 1e-3)); // and beyond the last, extended
}

float3 KKSU_SkinColourChange(float3 rgb)
{
    // one a*/b* step for every texel (SkinColour.cs: the median's way to the look's or to real skin's), its lightness kept
    float3 lab = KKSU_LinearToLab(max(rgb, 0.0));
    lab.yz += _KKSU_SkinGain.yz;
    return max(KKSU_LabToLinear(lab), 0.0);
}
// stage 2 (2026-11-11, anime-plus): x how far the shade takes the card's drawn shade colour ([Skin] Drawn shade colour; 0 physical)
float4 _KKSU_SkinShade;

// the card's drawn shade colour as a tint of the light around, its luminance 1: Koikatsu's toon shade - the skin colour's own hue
// at its saturation (MapValuesMain's second output) times the card's shadow colour (_ShadowColor, by its alpha) - as the
// original shading puts it on the skin's shaded side
float3 KKSU_SkinShadeTint(float3 toonShade, float4 shadowColour)
{
    if (KKSU_REALISTIC_CHARA)
        return float3(1.0, 1.0, 1.0); // the realistic style: the shade as the light makes it
    float k = clamp(_KKSU_SkinShade.x, 0.0, 3.0);
    if (k <= 0.0)
        return float3(1.0, 1.0, 1.0);
    float3 tint = saturate(toonShade) * lerp(float3(1.0, 1.0, 1.0), shadowColour.rgb, 1.0 - saturate(shadowColour.a));
    float luma = dot(tint, float3(0.2126, 0.7152, 0.0722));
    tint = luma > 1e-3 ? tint / luma : float3(1.0, 1.0, 1.0);
    // k: 1 the card's own shade, below it part of the way, above it its hue more saturated (a pale card's shade is nearly grey)
    tint = pow(max(tint, 1e-3), k);
    luma = dot(tint, float3(0.2126, 0.7152, 0.0722));
    return luma > 1e-4 ? tint / luma : float3(1.0, 1.0, 1.0);
}

// stage 2 (2026-11-11, docs/skin/黏膜.md 7): the lip lines - the vermilion's furrows, running across the lips from the mouth towards
// the border, about 1.25 mm apart (0.5 - 2 mm), some tens of micrometres deep and a few tenths of a millimetre wide (估计: the
// spacing as lip prints show it, depth and width without a measurement). They break the tissue's highlight and hold a little of
// the light around; the saliva fills them (its own lobe keeps the film's levelled surface), so they show where the lips are dry.
// In the face's texture the mouth runs along u, so the furrows run along v, slanting a little each. Scale: the face mesh's own
// millimetres a texture unit round the mouth (SkinBodyMask.cs, per face renderer; 0: off). Faded out as a furrow narrows below
// two pixels (noise is worse than blur). Returns the highlight normal's tilt (world space, as KKSU_SkinPoreOffset's), and in
// cavity what of the light around a furrow's floor keeps
float _KKSU_LipScale;

float KKSU_LipHash(float n)
{
    return frac(sin(n * 12.9898 + 4.1414) * 43758.5453);
}

float3 KKSU_LipLines(float2 uv, float3 tangentWS, float3 bitangentWS, float lips, out float cavity)
{
    cavity = 1.0;
    const float spacing = 1.25, sigma = 0.08, depthMean = 0.04; // mm (估计)
    // millimetres from the mouth's middle (v 0.29 in the face's texture), the pixel's size in them: before any branch (derivatives)
    float2 mm = (frac(uv) - float2(0.0, 0.29)) * _KKSU_LipScale;
    float pixelMm = max(length(ddx(mm)), length(ddy(mm)));
    float fade = saturate(2.0 - pixelMm / sigma) * saturate(lips);
    if (_KKSU_LipScale <= 0.0 || fade <= 0.0)
        return float3(0.0, 0.0, 0.0);
    float cell = floor(mm.x / spacing);
    float slopeU = 0.0, slopeV = 0.0;
    // the cells either side as far as a furrow's slant can carry it here (about 1.5 mm over the lips' height)
    for (int k = -2; k <= 2; k++)
    {
        float c = cell + k;
        float slant = (KKSU_LipHash(c + 41.7) - 0.5) * 0.2; // its drift across per mm along
        float centre = (c + 0.2 + 0.6 * KKSU_LipHash(c)) * spacing + slant * mm.y;
        float depth = depthMean * (0.5 + KKSU_LipHash(c + 17.3));
        float d = mm.x - centre;
        float g = exp(-0.5 * d * d / (sigma * sigma));
        // the height -depth g: its slope across the furrow, and along it through the slant
        float s = depth * d / (sigma * sigma) * g;
        slopeU += s;
        slopeV -= s * slant;
        // the floor sees the sky between its walls (walls of slope depth / sigma): cos of their angle, cosine-weighted
        cavity *= 1.0 - (1.0 - rsqrt(1.0 + (depth / sigma) * (depth / sigma))) * g;
    }
    cavity = lerp(1.0, cavity, fade);
    float3 t = normalize(tangentWS), b = normalize(bitangentWS);
    return -(slopeU * t + slopeV * b) * fade;
}

// the factor on the colour where this is lips or mucosa, by the same shares as KKSU_SkinTissue below (region: KKSU_SkinRegions,
// area: KKSU_SkinArea); 2026-11-12: and the nipples and areolae (region.z: the nipple overlay's paint, as the game draws them).
// 2026-11-12 (docs/skin/私处与乳房.md 2.4, 2.14; [Skin] Breast and vulva arousal response): the body's mucosa and the vulva's cleft
// skin in their own measured colour at rest, whatever the card paints there (most bodies paint the vulva's inner surfaces in the
// skin's colour) - below. Drawn: the colour as drawn (before the flush)
// 2026-11-12 (docs/skin/私处与乳房.md 2.19): the skin's drawn colour (SkinColour.cs DrawnOf, the body texture's median; linear, w 1
// set), what the vulva's measured colours are relative to
float4 _KKSU_SkinDrawn;

// skinRef: that colour as this pass makes the skin's (KKPNormals.cginc KKSU_IntimateColour; 0: not known, the card's paint taken)
float3 KKSU_TissueFlush(float4 region, float4 area, bool face, float3 drawn, float vessels, float3 skinRef)
{
    float mucosa = saturate(area.x - 1.0);
    // the realistic style as the realistic line has it (v1, b846559): the lips' and the mucosa's
    // flush alone. The measured vulva colour, the labia's melanin and flush and the areolae's are the anime style's (the
    // intimate line's batches after v1; in the realistic style's A/B, renders/20261112_225253_vulva_ab_realistic against
    // 20261112_153251, they drew a dark red rim round the labia minora and the clitoral hood where v1 was pale and soft)
    if (KKSU_REALISTIC_V1)
    {
        float lipsV1 = face ? saturate(region.y) * (1.0 - mucosa) : 0.0;
        float3 lipsFlushV1 = _KKSU_LipsFlush.w > 0.5 ? max(_KKSU_LipsFlush.rgb, 0.0) : float3(1.0, 1.0, 1.0);
        float3 mucosaFlushV1 = _KKSU_MucosaFlush.w > 0.5 ? max(_KKSU_MucosaFlush.rgb, 0.0) : float3(1.0, 1.0, 1.0);
        return lerp(float3(1.0, 1.0, 1.0), lipsFlushV1, lipsV1) * lerp(float3(1.0, 1.0, 1.0), mucosaFlushV1, mucosa);
    }
    float3 own = float3(1.0, 1.0, 1.0);
    float cleft = KKSU_SkinCleft(area, face);
    if (!face && _KKSU_Intimate.y > 0.5)
    {
        // batch 8 (docs/skin/私处与乳房.md 2.14): the vestibule's mucosa and the labia in their measured colour against the vulva's
        // skin - CIE L* a* b* of the external genital mucosa (the posterior fourchette) against the vulvar epidermis in the same
        // women, medians 53.1 / 35.4 / 24.8 against 75.1 / 19.3 / 20.2 (实测, the light-skinned group): in linear RGB x 0.659 /
        // 0.315 / 0.311 (luminance x 0.41). The labia measured the same as that mucosa in another series (L* and a* against the
        // vaginal wall alike, 实测): the cleft skin takes the same colour, by its share (the labia minora deep in the cleft all of
        // it, the labia majora's inner slopes less). It was the dipole calibrated to the lips (mucosa x 1.09 / 0.61 / 0.74) and
        // the lips' colour against the cheek's (cleft x 0.76 / 0.66 / 0.76), both far weaker than measured. Where the card has
        // painted it as red already (green over red near the measured 0.38 against a skin's 0.79) only what is left of the way
        const float3 measured = float3(0.659, 0.315, 0.311);
        // 2026-11-12 (2.18): the blood here more or less than the mean by the capillary net's mottle (KKPNormals.cginc
        // KKSU_MucosaVessels): its absorption scaled, so the ratio to that power
        float3 measuredHere = pow(measured, vessels);
        // 2026-11-12 (2.19; the realistic line's A/B: the vestibule dark red, a bruise-like strip either side of a closed
        // cleft): the measured colour is the mucosa's against the same woman's skin, so it is taken against this character's skin
        // (skinRef), not multiplied into what the card paints there - a card that paints the labia red already went darker with
        // each, and an orange paint stayed orange. The card's own shading kept, its lightness against the skin's within 0.75 - 1.1;
        // its hue not. And only the labia minora take it, the deeper half of the cleft band: the labia majora's inner faces are the
        // vulvar skin the measurement is against (2.6 gave the whole band the mucosa's colour)
        float labiaMinora = smoothstep(0.5, 1.0, cleft);
        float3 ownFull;
        if (skinRef.r > 0.0)
        {
            const float3 lumW = float3(0.2126, 0.7152, 0.0722);
            float detail = clamp(dot(drawn, lumW) / max(dot(skinRef, lumW), 1e-4), 0.75, 1.1);
            ownFull = clamp(skinRef * measuredHere * detail / max(drawn, 1e-3), 0.0, 3.0);
        }
        else
        {
            // not known: as batch 8, the card's paint taken, where it has painted it red already only what is left of the way
            float gr = drawn.g / max(drawn.r, 1e-4);
            ownFull = lerp(float3(1.0, 1.0, 1.0), measuredHere, saturate((gr - 0.38) / 0.41));
        }
        own = lerp(float3(1.0, 1.0, 1.0), ownFull, saturate(max(mucosa, labiaMinora)));
        // 2.8 / 2.14: the labia's melanin beyond that median ([Skin] Labia pigmentation: 0 the measured median as it is, 1 a tenth
        // more of the epidermis in melanosomes - browner). Not below it: the labia measured as the mucosa does, which has no
        // melanin, so there is none to take away (batch 8: "less" than the median turned them magenta, the blue raised most).
        // Light crosses the epidermis (about 0.06 mm) twice: exp(-2 x 0.06 x df x mu_mel), melanin's absorption mu_mel = 6.6e11
        // lambda^-3.33 /cm (实测), at 650 / 550 / 450 nm 28.3 / 49.6 / 96.6 /mm; the mucosa has none
        float3 melanin = exp(-0.012 * saturate(_KKSU_Intimate.z) * float3(28.3, 49.6, 96.6));
        own *= lerp(float3(1.0, 1.0, 1.0), melanin, cleft);
    }
    float lips = face ? saturate(region.y) * (1.0 - mucosa) : 0.0;
    float areola = face ? 0.0 : saturate(region.z) * (1.0 - mucosa);
    float3 lipsFlush = _KKSU_LipsFlush.w > 0.5 ? max(_KKSU_LipsFlush.rgb, 0.0) : float3(1.0, 1.0, 1.0);
    float3 mucosaFlush = _KKSU_MucosaFlush.w > 0.5 ? max(_KKSU_MucosaFlush.rgb, 0.0) : float3(1.0, 1.0, 1.0);
    float3 areolaFlush = _KKSU_AreolaFlush.w > 0.5 ? max(_KKSU_AreolaFlush.rgb, 0.0) : float3(1.0, 1.0, 1.0);
    // the labia minora swell and darken as a whole with arousal, their outer faces too (转引): they take the mucosa's flush at 0.6
    // (estimate; 2.19: the labia minora, the deeper half of the cleft band, not the labia majora's inner faces)
    float labiaFlush = face ? 0.0 : 0.6 * smoothstep(0.5, 1.0, cleft);
    return lerp(float3(1.0, 1.0, 1.0), lipsFlush, lips) * lerp(float3(1.0, 1.0, 1.0), mucosaFlush, max(mucosa, labiaFlush)) *
           lerp(float3(1.0, 1.0, 1.0), areolaFlush, areola) * own;
}

// the tissue under the surface, for its scattering profile (docs/skin/黏膜.md): x the lips' vermilion, y mucosa (0..1, the rest
// skin). The pre-pass hands it to SkinDiffusion (KKPSkinIrradiance.cginc)
float2 KKSU_SkinTissue(KKSUSurface s, bool face)
{
    float mucosa = KKSU_SkinMucus(s);
    // 2026-11-12: on the body the vulva's cleft skin scatters as the lips' transitional tissue (docs/skin/私处与乳房.md 2.6)
    float lips = face ? saturate(s.skinRegion.y) * (1.0 - mucosa) : KKSU_REALISTIC_V1 ? 0.0 : KKSU_SkinCleft(s.skinArea, face); // the cleft skin: not in v1
    return float2(lips, mucosa);
}

//
// The card's gloss sliders (s.skinGloss, as the game sets them on the skin material) read as what they are on real skin, the
// game's default giving the values above (most cards keep it: skin 0.2 on 56 % of a library of 1924 cards, nails 0.5 on 78 %,
// nipples 0.5 on 56 %, lips 0 on 46 %, cheeks 0 on 65 %):
//   skin (body): above the default 0.2 a film of oil or sweat, to 0.65 at 1. An H scene raises it towards 1 as she sweats
//     (the game's skinTuyaRate): sweat-wet skin
//   cheeks (face): an oilier, dewy face, to 0.58 at 1
//   nails: 0.75 at the default 0.5, a polish's top coat 0.90 at 1
//   lips (2026-11-03): how much of them their saliva film covers, 0.3 at the default 0 to all of them at 1 (KKSU_SkinFilm)
//   nipples and areolae: the skin's own at the default 0.5 (2026-11-03: they were 0.50 against the body's 0.45, smoother on no
//     measurement, and with the skin's oily film over that the nipple shone more than the breast - the nipple should
//     not be oilier than the skin. The areola's Montgomery glands and the nipple's are sebaceous: no drier than the skin either,
//     so the same surface and the same film, KKSU_SkinOilFilm). The card's nipple gloss slider is left out: in the game it whitens
//     the overlay's painted glint (Vulpisfoglia's at 2), a toon highlight the bridge takes out ([Skin] Nipple painted light
//     off), not a surface; read as gloss it made her nipples shine more than her breasts
// Only above the game's default: a card's slider set low turns the toon shading's drawn highlight off, it does not ask for dry
// skin. Read as dryness (skin -0.05 at 0, nails and nipples rougher), Vulpisfoglia's skin -1 and the body's 0.40 together
// left her body at 0.35, the skin dry, no longer tender (2026-11-02)
// The sliders go past 0..1 on many cards (-1 .. 2: Vulpisfoglia's skin -1, 庄方宜's lips 2): held to 0..1. A PBR card's own
// smoothness stands for its skin; the regions above still follow their sliders.
// Sweat (_KKSU_SkinSweat, the character's skinTuyaRate, SkinBodyMask.cs): the game raises only the body material's gloss with
// it (ChangeSettingSkinGlossPower), so the face would stay dry above a sweat-wet neck; here both the face and the body take the
// sweat's film (0.65 at 1), PBR cards' skin too
float KKSU_SkinSmoothness(KKSUSurface s, float smooth, bool face)
{
    float4 r = saturate(s.skinRegion);
    float4 g = saturate(s.skinGloss);
    bool sliders = g.w > 0.5;
    float sweat = sliders ? saturate(_KKSU_SkinSweat) : 0.0;
    float sebum = clamp(s.skinArea.x, -1.0, 1.0);
    // the body keeps the class's 0.45 (2026-11-02: 0.40 as the cheeks for an afternoon - with the low-gloss "dryness" it took
    // the skin's tender look)
    if (face && _KKSU_Pbr < 0.5)
        smooth = 0.40;
    smooth += 0.07 * max(sebum, 0.0) - 0.10 * max(-sebum, 0.0);
    float film = sweat;
    if (sliders && _KKSU_Pbr < 0.5)
    {
        if (face)
            smooth = lerp(smooth, 0.58, g.x);
        else
            film = max(film, saturate((g.x - 0.2) / 0.8)); // the body's gloss holds the sweat already
    }
    smooth = lerp(smooth, 0.65, film);
    float nails = sliders && !face ? lerp(0.75, 0.90, saturate((g.y - 0.5) / 0.5)) : 0.75;
    float nipples = smooth; // the card's nipple gloss slider left out (below)
    smooth = lerp(smooth, nails, r.x);
    // the lips' own surface, bare of saliva (its film: KKSU_SkinFilm): measured faces (Weyrich et al. 2006) give the vermilion
    // about the cheeks' roughness (m 0.28 against 0.27) with a stronger highlight (KKSU_SkinF0) and no oil film: 0.47 (alpha 0.28).
    // It was 0.62 - 0.82 by the lip gloss, one lobe standing for the bare lip and its saliva together
    smooth = lerp(smooth, 0.47, r.y);
    smooth = lerp(smooth, nipples, r.z);
    return lerp(smooth, 0.90, r.w);
}

// the skin's reflectance at normal incidence: skin 0.028 (index of refraction 1.4), keratin 0.04 (nails), the bare vermilion 0.04
// (its parakeratinised surface, n about 1.5 dry: measured faces give the lips about 1.4 x the cheeks' specular, Weyrich et al.
// 2006), water 0.02 (a wet film: liquid, sweat; the mucus and the lips' saliva are KKSU_SkinFilm's own lobe)
float KKSU_SkinF0(KKSUSurface s)
{
    float4 r = saturate(s.skinRegion);
    // 2026-11-12: under a sweat bead the tissue's own lobe goes (n 1.4 under 1.33: F0 about 0.0007); the bead's water surface
    // is the film's lobe (KKSU_SkinFilm)
    float f0 = lerp(lerp(0.028, 0.04, max(r.x, r.y)), 0.02, saturate(r.w));
    return lerp(f0, 0.0007, KKSU_SkinBeadCover(s) * (1.0 - saturate(r.w)));
}

// geometric specular antialiasing (Kaplanyan, Hill, Patney, Lefohn 2016, "Filtering distributions of normals for shading
// antialiasing"; the screen-space form of Tokuyoshi & Kaplanyan 2019): the shading normal's change across the pixel (its
// screen derivatives) widens the GGX lobe by that variance, alpha^2 + min(2 sigma^2, 0.18). Normal-map detail, pores and
// liquid bumps finer than a pixel then give a slightly broader highlight instead of a static sparkling grain under a lamp near
// to (skin_grain: every light term smooth, the grain left in the highlight, 2026-11-02). x: 1 on; y: [Skin]
// Nipple relief (KKPNormals.cginc), z: [Skin] Nipple painted light off (KKPDiffuse.cginc), w: 1 where the bridge traces the
// skin's reflections with its own smoothness (KKSU_SkinShadeSmoothness, below)
float4 _KKSU_SkinSpecAA;

// the smoothness a skin pixel shades its highlights with (KKSU_ShadePhysical): the class's (a PBR card's), then the skin's own -
// its regions and the card's gloss sliders, sweat, liquid (KKSU_SkinSmoothness) - and a rule's own surface. The irradiance
// pre-pass hands it to the bridge (KKPSkinIrradiance.cginc: RTB_SetCharacterSmoothness), whose reflection rays for that pixel
// are then traced with it: the mucosa's (0.85), the lips', a wet film's mirror, not the material's 0.45 blur
float KKSU_SkinShadeSmoothness(KKSUSurface s, int c, bool face)
{
    float smooth = KKSU_ClassSmoothness(c);
    smooth = _KKSU_Pbr > 0.5 ? s.metalSmooth : lerp(smooth, s.metalSmooth, saturate(max(s.metal, s.sheen)));
    if (_KKSU_SkinSSS.w > 0.5)
    {
        smooth = KKSU_SkinSmoothness(s, smooth, face);
        // the rays take one lobe a pixel: the film's where it covers (KKSU_SkinFilm), the tissue's elsewhere, between them mixed
        float3 film = KKSU_SkinFilm(s, face);
        smooth = lerp(smooth, film.y, film.x);
    }
    if (_KKSU_Surface.x > 0.5)
        smooth = lerp(saturate(_KKSU_Surface.y), 0.85, saturate(_KKSU_Surface.w)); // and its film (the tongue's saliva)
    return smooth;
}

float KKSU_SkinSpecularAA(float3 nSpec, float alpha)
{
    if (_KKSU_SkinSpecAA.x < 0.5)
        return alpha;
    float3 dx = ddx(nSpec), dy = ddy(nSpec);
    float variance = 0.25 * (dot(dx, dx) + dot(dy, dy));
    return sqrt(saturate(alpha * alpha + min(2.0 * variance, 0.18)));
}

// 2026-11-11 the light bouncing between the skin's walls in a crease ([Skin] Skin inter-reflection in creases: x 1 on): the
// occlusion v with the light the occluding surfaces send back, as Jimenez et al. 2016 fit it against ray-traced references
// of many bounces (GTAO's multi-bounce: a cubic in v per albedo), here per channel with the skin's albedo - its red near 0.7
// keeps most of the light, its blue near 0.3 little, so a crease deepens towards the skin's own red instead of grey
float4 _KKSU_SkinBounce;

float3 KKSU_SkinMultiBounce(float v, float3 albedo)
{
    if (_KKSU_SkinBounce.x < 0.5)
        return v.xxx;
    float3 a = saturate(albedo);
    float3 ca = 2.0404 * a - 0.3324;
    float3 cb = -4.7951 * a + 0.6417;
    float3 cc = 2.7552 * a + 0.6903;
    return max(v.xxx, ((v * ca + cb) * v + cc) * v);
}

// 2026-11-13 (the intimate line: the labia's cleft chocolate brown on the merged build, its chroma halved, skin debug view 1 all
// but black there): the light that comes into a narrow crease bounces between its walls - the same tissue on both sides - and
// each bounce keeps the tissue's albedo rho of it on the share F of the hemisphere that sees a wall (KKSU_SkinTransmissionCrease):
// the light there is what comes in times 1 + rho F + (rho F)^2 + ... = 1 / (1 - rho F), per channel - the red most, so a red
// crease is redder and brighter than its opening's light, as it is. Not rho alone: a half-open crease or the groin would go too
// red (the intimate line).
// 2026-11-13 (it48: the armpit, where the arm and the chest are the same mesh a few centimetres apart, came out a salmon patch):
// the whole series would be right only if the light around held the light that comes in and nothing more. It holds one bounce off
// the walls already (RtShaders.hlsl HitRadiance: the wall's own light, its probes standing in for what reaches it), about
// 1 + rho F of what comes in. So the part still missing is the ratio of the two: 1 / (1 - rho F) / (1 + rho F) = 1 / (1 - (rho F)^2).
// Red rho 0.44 in a closed cleft (F 1) is x 1.24 and blue x 1.01 - the cleft redder than its opening without lighting it up.
// At most x 3. [Skin] Skin inter-reflection in creases
// 2026-11-14 (the skin line's r4 against the reference path tracer, renders/20261114_065753_crease_ref_r4): the deep cleft (F over
// 0.85) against the open skin beside it 0.06 here, 0.065 in the reference with 1 bounce, 0.22 with 5 - the light around in a
// crease holds about one bounce of what comes in (its walls' light read from probes that cannot resolve a crease a few
// centimetres wide), not their bounces between each other. _KKSU_SkinBounce.y 1: the whole series 1 / (1 - rho F) - r5
// (renders/20261114_085322_crease_ref_r5, two cards, the armpit and the vulva) found it nearer the 5-bounce reference in all eight
// comparisons and still below it, so it is the default; [Skin] Crease bounce squared series (debug) gives the earlier form
float3 KKSU_SkinCreaseSeries(float3 albedo, float enclosure)
{
    // the realistic style: its skin stays v1's. 2026-11-17: the photoreal style takes the series - the
    // light in a crease bounced between the skin's own walls, towards the skin's colour (its creases came out grey: renders/
    // 20261117_024133_freeh_ab_diag, the light around in the belly's grooves, under the breasts, the groin)
    if (KKSU_REALISTIC_V1)
        return float3(1.0, 1.0, 1.0);
    if (_KKSU_SkinBounce.x < 0.5 || enclosure <= 1e-3)
        return float3(1.0, 1.0, 1.0);
    // 2026-12-14 (the skin line's f19: the lower cleavage of a pale anime card an orange, blotchy patch in a sunlit room, L 61
    // against 56 without the bounce and a* 15 against 9 beside it): the walls' albedo was the card's paint - 0.85 and more in
    // the red on a pale drawn skin at the anime reflectance 0.9, so the series gave the red x 3 (its cap) beside the blue's
    // x 1.3. The walls are skin: they keep no more of the light than skin does. Fair skin's measured reflectance is about 0.65
    // in the red, 0.42 in the green and 0.33 in the blue at most; a paint lighter than that is the drawing's lightness, not the
    // tissue's. A closed cleft (F 1) is then x 1.7 / 1.2 / 1.1 at the lightest: warmer than its opening, not lit up
    // _KKSU_SkinBounce.z 0: the frozen photoreal style, the paint as it was
    float3 rf = min(saturate(albedo), _KKSU_SkinBounce.z > 0.5 ? float3(0.65, 0.42, 0.33) : float3(1.0, 1.0, 1.0)) * saturate(enclosure);
    return 1.0 / max(1.0 - (_KKSU_SkinBounce.y > 0.5 ? rf : rf * rf), 1.0 / 3.0);
}

// 2026-11-11 the skin's broad lobe ([Skin] Skin highlight haze; the highlight plastic, not creamy): x its share of what
// the skin mirrors, y its width as a multiple of the sharp lobe's alpha, w 1 set (0: 0.15 and 2, as before)
float4 _KKSU_SkinHaze;

// x the broad lobe's share where the skin is (none on nails, region.x, and under a water film, region.w: one smooth surface
// there), y its alpha for the sharp lobe's alpha
float2 KKSU_SkinHazeLobe(float roughness, float4 region)
{
    float share = _KKSU_SkinHaze.w > 0.5 ? saturate(_KKSU_SkinHaze.x) : 0.15;
    float width = _KKSU_SkinHaze.w > 0.5 ? max(_KKSU_SkinHaze.y, 1.0) : 2.0;
    return float2(share * (1.0 - saturate(max(region.x, region.w))), min(roughness * width, 1.0));
}

// skin's specular: two GGX lobes (a sharp one and a broad one from the rough horny layer's coarser relief, mixed 0.85 / 0.15 by
// default, as Kelemen / Szirmay-Kalos and the games since; [Skin] Skin highlight haze sets the share and width). Each lobe is a
// normalised GGX, so the shares move light between them and keep the total (a hazy gloss as Barla et al. 2018's: a wide halo
// around the core at the same reflectance). roughness: the sharp lobe's (alpha)
float3 KKSU_SkinSpecular(float3 n, float3 v, float3 l, float roughness, float3 f0, float4 region)
{
    float2 haze = KKSU_SkinHazeLobe(roughness, region);
    return (1.0 - haze.x) * KKSU_SpecularGGX(n, v, l, roughness, f0) + haze.x * KKSU_SpecularGGX(n, v, l, haze.y, f0);
}

#endif
