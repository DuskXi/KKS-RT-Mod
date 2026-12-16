#ifndef KKP_SKINIRRADIANCE_INC
#define KKP_SKINIRRADIANCE_INC
// KKS RT Bridge, stage 2 (the skin line): the skin's irradiance pre-pass (the "KKSUSKINIRRADIANCE" pass of the SkinPlus
// shaders), drawn only by SkinScattering.cs (CommandBuffer.DrawRenderer with this pass) into its own buffer before the opaque
// objects. The surface as the Forward pass builds it (KKPSkinFrag.cginc: normal map, drawn shadows, face mask), its
// diffuse irradiance without the albedo (KKSU_SkinIrradianceAt, KKSUSkin.cginc) and in alpha its view depth (m), which
// KKSUnified/SkinDiffusion spreads. A pixel something else covers (hair, clothes: the traced depth lies in front) is left out.
// Second target (2026-11-02): the light around it (the ray-traced indirect light x its occlusion, KKSU_SkinAroundAt), which
// SkinDiffusion spreads with one kernel for all three channels.

// Third target (2026-11-03, docs/skin/黏膜.md): the tissue (KKSU_SkinTissue: r the lips' vermilion, g mucosa), by which
// SkinDiffusion mixes their scattering profiles with skin's.
// Fourth target (2026-11-02): the smoothness the pixel shades with (KKSU_SkinShadeSmoothness) and its distance from the camera,
// for the bridge's reflection rays (SkinScattering.cs hands it over: RTB_SetCharacterSmoothness). Last, as it is not always
// bound (the Low video memory tier)

struct KKSUSkinIrradianceOut
{
    float4 lights : SV_Target0;
    float4 around : SV_Target1;
    float4 tissue : SV_Target2;
    float4 smoothness : SV_Target3;
};

KKSUSkinIrradianceOut fragIrradiance(Varyings i)
{
    AlphaClip(i.uv0, 1);
    float3 viewDir = normalize(_WorldSpaceCameraPos.xyz - i.posWS.xyz);
    // the skin's own normal: liquid on it tilts its highlight only (KKPSkinFrag.cginc), the skin under it is lit by its own facing;
    // the nipple type's painted relief as the Forward pass bends it (KKSU_NippleRelief)
    float3 normal = NormalAdjust(i, KKSU_ScatterNormal(i)); // 2026-12-12: smooth (KKPNormals.cginc)
    float2 nippleUV = KKSU_NippleUV(i);
    float nippleCavity;
    normal = KKSU_NippleRelief(i, normal, nippleUV, ddx(nippleUV), ddy(nippleUV), ddx(i.posWS.xyz), ddy(i.posWS.xyz),
                               (int)clamp(_KKSU_Class, 0.0, 7.0) == KKSU_CLASS_FACE, nippleCavity);

    // the card's drawn shadows (detail mask G, line mask), as KKPSkinFrag.cginc reads them
    float2 detailMaskUV = i.uv0 * _DetailMask_ST.xy + _DetailMask_ST.zw;
    float4 detailMask = tex2D(_DetailMask, detailMaskUV);
    float detailR = detailMask.r; // the cheeks' specular map (below)
    detailMask.xyz = 1 - detailMask.ywz;
    float2 lineMaskUV = i.uv0 * _LineMask_ST.xy + _LineMask_ST.zw;
    float4 lineMask = tex2D(_LineMask, lineMaskUV);
    lineMask.xz = -lineMask.zx * _DetailNormalMapScale + 1;
    float shadowExtend = _ShadowExtend * -1.20000005 + 1.0;
    float drawnShadows = min(detailMask.x, lineMask.x);
    shadowExtend = drawnShadows * (1 - shadowExtend) + shadowExtend;

    KKSUSurface s = KKSU_NewSurface();
    s.normal = normal;
    s.normalSmooth = normalize(i.normalWS);
    s.viewDir = viewDir;
    s.worldPos = i.posWS.xyz;
    s.drawnShadow = shadowExtend;
    float3 faceMask = tex2D(_NormalMask, i.uv0 * _NormalMask_ST.xy + _NormalMask_ST.zw).rgb;
    s.faceMaskG = faceMask.g * _KKSU_IsFace;
    s.faceMaskB = faceMask.b * _KKSU_IsFace;
    s.screenPixel = i.posCS.xy;
    bool face = (int)clamp(_KKSU_Class, 0.0, 7.0) == KKSU_CLASS_FACE;
    KKSU_PhysicalScreen(s);

    // covered by something the rays saw in front of it
    if (_KKSU_LightMaskSize.x >= 1.0)
    {
        int2 last = int2(_KKSU_LightMaskSize.xy) - 1;
        int2 texel = clamp(int2(saturate(s.screenUV) * _KKSU_LightMaskSize.xy), int2(0, 0), last);
        float sceneEye = LinearEyeDepth(KKSU_SceneDepthRaw(texel)); // the depth copy may be supersampled (KKSULights.cginc)
        if (sceneEye < kksu_EyeDepth - (0.01 + 0.01 * kksu_EyeDepth))
            discard;
    }

    float3 n = KKSU_PhysicalNormal(s, face);
    float3 irradiance = KKSU_SkinIrradianceAt(s, n);
    // 2026-12-13 ([Skin] Subsurface scattering traced): the lights' part as the rays found it under the skin, on the mesh
    // itself (the spread that follows only smooths it: its profile is narrowed, SkinScattering.cs)
    float3 traced;
    if (KKSU_SkinScatterTraced(s.screenUV, s.screenUVValid, traced))
        irradiance = traced * KKSU_UnifiedExposure();
    // the light through thin skin (ears, fingers against the light) spreads under the skin as the lights' light does: inside the
    // slab it diffuses sideways by about its thickness, so a shadow on the far side comes through soft-edged. Added per pixel
    // after the spreading, a hair tie's sharp shadow on the back of an elf ear came through the ear as a hard straight line
    // (skin_backlit_ears, 20261102_110030). The Forward pass adds it itself only where this buffer has no skin
    // (added below, once the regions are known: its hue the tissue's, the paint's lightness)
    // 2026-11-13: and F, the crease's enclosure, off the same texels (KKSU_SkinTransmissionCrease: this pass's own read; the
    // Forward pass keeps KKSU_SkinTransmission)
    float crease;
    float3 through = KKSU_SkinTransmissionCrease(s.screenUV, s.screenUVValid, crease) * KKSU_UnifiedExposure();
    // the light around for the mesh's smooth normal: averaged and spread smooth, its normal-map detail put back per pixel in the
    // Forward pass (KKSU_SkinAroundDetail)
    KKSUSurface smooth = s;
    smooth.normal = s.normalSmooth;
    float3 around = KKSU_SkinAroundAt(s, KKSU_PhysicalNormal(smooth, face));
    if (face)
        around = KKSU_FaceLightEven(around, s.screenUV, s.screenUVValid); // 2026-12-12: its colour even over the face
    if (!all(isfinite(around)))
        around = float3(0.0, 0.0, 0.0);
    // the smoothness the Forward pass shades this pixel's highlights with: its regions (nails, lips, nipples, liquid), the
    // skin's areas (sebum, mucosa), the card's gloss sliders as KKPSkinFrag.cginc reads them
    float liquidMask;
    float3 liquidNormal;
    GetCumVals(i.uv0, liquidMask, liquidNormal);
    s.skinRegion = KKSU_SkinRegions(i, detailMask.a, KKSU_SkinWet(i.uv0, liquidMask)); // w: the liquid, sweat drops
    s.skinArea = KKSU_SkinArea(i.uv0, face);
    float specularMap = _UseDetailRAsSpecularMap ? detailR : 1.0;
    s.skinGloss = float4(_SpecularPower * specularMap * KKSU_Or(_KKSU_Specular, 1.0), _SpecularPowerNail, _nip_specular, 1.0);
    s.skinOil = KKSU_AppliedOil(i.uv0); // 2026-11-11: the reflection rays traced with the applied oil's smoothness too
    float3 kksuBeadTilt;
    if (!KKSU_REALISTIC_CHARA) // the realistic style has no sweat beads (KKPSkinFrag.cginc)
        s.skinBead = KKSU_SweatBeads(i.uv0, face, s.skinArea.x, kksuBeadTilt); // 2026-11-12: and with the sweat beads' (KKSU_SkinFilm)
    // 2026-11-12 (docs/skin/私处与乳房.md 2.18): and with the mucosa's folds finer than the pixel as the Forward pass has them
    float mucosaSpread;
    KKSU_MucosaRelief(i.uv0, face ? 0.0 : KKSU_SkinMucus(s), i.tanWS.xyz, i.bitanWS, mucosaSpread);
    s.skinFilmSpread = mucosaSpread;
    float smoothness = KKSU_SkinShadeSmoothness(s, (int)clamp(_KKSU_Class, 0.0, 7.0), face);
    // 2026-11-12: the light through thin skin in its tissue's hue (KKSU_ThroughHueOff): the paint as the Forward pass makes the
    // skin's colour (KKPSkinFrag.cginc: the drawn colour, the look's colour change, the hyperemia, the vulva's pigment; the
    // liquid layers over it left out), its hue taken off here since the spread light is multiplied by it there
    // in every style: the rays' light carries the tissue's hue since c79cab1 (KKSUnified.cginc); in the realistic style the
    // paint below is v1's (KKSU_IntimateColour, KKSU_SkinBloodColour gate themselves). 2026-11-13: only where one of them reads
    // it - the light through, or a crease below (F is 0 in the realistic style: the bridge traces no enclosure there; 2026-11-17 the
    // photoreal style has it)
    if (any(through > 0.0) || crease > 1e-3)
    {
        float3 paint = GetDiffuse(i);
        if (_KKSU_SkinGain.w > 0.5)
            paint = KKSU_SkinColourChange(paint);
        paint *= KKSU_IntimateColour(i, s.skinRegion, s.skinArea, face, paint); // as the Forward pass makes it (KKPDiffuse.cginc)
        paint *= KKSU_SkinBloodColour(i.uv0, face); // and the flush by region
        if (any(through > 0.0))
            irradiance += through * KKSU_ThroughHueOff(paint);
        // 2026-11-13 (the intimate line: the labia's cleft chocolate brown on the merged build): the light around in a narrow
        // crease with the bounces between the walls that the traced light does not already carry, 1 / (1 - (albedo F)^2) per
        // channel (KKSUSkin.cginc KKSU_SkinCreaseSeries; F above), before it is spread under the skin. Here, not in the Forward
        // pass: that fragment program (about 540 KB of bytecode) sits at the edge of Unity's shader compiler's stack, and the same
        // few lines there overflowed it (0xc00000fd, every unified shader's Forward pass). With the skin's scattering off a crease
        // keeps the occlusion's multi-bounce only. The albedo as the Forward pass takes it: the paint at the skin's reflectance
        // ([Skin] Skin reflectance scale)
        if (crease > 1e-3)
            around *= KKSU_SkinCreaseSeries(paint * (_KKSU_SkinAlbedo.x > 0.0 ? _KKSU_SkinAlbedo.x : 1.0), crease);
    }
    if (!all(isfinite(irradiance)))
        irradiance = float3(0.0, 0.0, 0.0);
    KKSUSkinIrradianceOut o;
    o.lights = float4(irradiance, kksu_EyeDepth);
    o.around = float4(around, kksu_EyeDepth);
    o.tissue = float4(KKSU_SkinTissue(s, face), 0.0, 0.0);
    // 2026-11-12: zw the tissue (the lips' or the vulva's cleft skin, mucosa) for the bridge's light through thin skin: its own
    // slab optics there (RtShaders.hlsl SkinTransmissionRayGen; the labia minora took skin's and glowed amber)
    float2 tissueHere = KKSU_REALISTIC_V1 ? float2(0.0, 0.0) : KKSU_SkinTissue(s, face); // v1 handed no tissue to the rays
    o.smoothness = float4(isfinite(smoothness) ? saturate(smoothness) : 0.0, length(i.posWS.xyz - _WorldSpaceCameraPos.xyz),
                          saturate(tissueHere.x), saturate(tissueHere.y));
    return o;
}

#endif
