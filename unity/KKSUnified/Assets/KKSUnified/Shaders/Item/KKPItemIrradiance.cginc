#ifndef KKP_ITEMIRRADIANCE_INC
#define KKP_ITEMIRRADIANCE_INC
// KKS RT Bridge, stage 2 (the skin line): the scattering pre-pass for a skin-class part the item shader draws - the mouth's tongue
// (cf_m_tang; docs/skin/黏膜.md). As KKPSkinIrradiance.cginc for the face and the body: the lights' irradiance without the albedo
// and the view depth, the light around, the tissue (the tongue is mucosa all over: its profile in SkinDiffusion) and the
// smoothness it shades with. Drawn only by SkinScattering.cs (the character's tongue), never by the camera. Without it the tongue
// took plain Lambert (KKSU_SkinScattered found nothing): no light under its surface at all

struct KKSUItemIrradianceOut
{
    float4 lights : SV_Target0;
    float4 around : SV_Target1;
    float4 tissue : SV_Target2;
    float4 smoothness : SV_Target3;
};

KKSUItemIrradianceOut fragItemIrradiance(Varyings i)
{
    float4 mainTex = tex2D(_MainTex, i.uv0 * _MainTex_ST.xy + _MainTex_ST.zw);
    AlphaClip(i.uv0, mainTex.a);
    KKSUSurface s = KKSU_NewSurface();
    s.normal = NormalAdjust(i, GetNormal(i), 1);
    s.normalSmooth = normalize(i.normalWS);
    s.viewDir = normalize(_WorldSpaceCameraPos.xyz - i.posWS.xyz);
    s.worldPos = i.posWS.xyz;
    s.screenPixel = i.posCS.xy;
    KKSU_PhysicalScreen(s);

    // covered by something the rays saw in front of it (the teeth, the lips)
    if (_KKSU_LightMaskSize.x >= 1.0)
    {
        int2 last = int2(_KKSU_LightMaskSize.xy) - 1;
        int2 texel = clamp(int2(saturate(s.screenUV) * _KKSU_LightMaskSize.xy), int2(0, 0), last);
        float sceneEye = LinearEyeDepth(KKSU_SceneDepthRaw(texel));
        if (sceneEye < kksu_EyeDepth - (0.01 + 0.01 * kksu_EyeDepth))
            discard;
    }

    float3 irradiance = KKSU_SkinIrradianceAt(s, KKSU_PhysicalNormal(s, false));
    // 2026-11-12: the light through it in the tissue's hue, the paint's lightness (KKSU_ThroughHueOff; the main texture as its paint)
    irradiance += KKSU_SkinTransmission(s.screenUV, s.screenUVValid) * KKSU_UnifiedExposure() * KKSU_ThroughHueOff(mainTex.rgb);
    if (!all(isfinite(irradiance)))
        irradiance = float3(0.0, 0.0, 0.0);
    KKSUSurface smooth = s;
    smooth.normal = s.normalSmooth;
    float3 around = KKSU_SkinAroundAt(s, KKSU_PhysicalNormal(smooth, false));
    if (!all(isfinite(around)))
        around = float3(0.0, 0.0, 0.0);
    float smoothness = KKSU_SkinShadeSmoothness(s, (int)clamp(_KKSU_Class, 0.0, 7.0), false);

    KKSUItemIrradianceOut o;
    o.lights = float4(irradiance, kksu_EyeDepth);
    o.around = float4(around, kksu_EyeDepth);
    o.tissue = float4(0.0, 1.0, 0.0, 0.0);
    // zw (2026-11-12) the tissue for the bridge's light through thin skin, as KKPSkinIrradiance.cginc: mucosa all over
    o.smoothness = float4(isfinite(smoothness) ? saturate(smoothness) : 0.0, length(i.posWS.xyz - _WorldSpaceCameraPos.xyz), 0.0, 1.0);
    return o;
}

#endif
