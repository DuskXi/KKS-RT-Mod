// KKS RT Bridge, the skin line (2026-11-03): a turbid liquid film's colour over a surface, one copy for every shader that draws
// the liquid lying on it: the skin (Skin/KKPNormals.cginc) and the main line's clothes and hair (stage 2). Changing a liquid's
// optics in the rule packs changes all of them at once.
//
// The film is a layer that scatters and absorbs over the surface's own albedo (Kubelka-Munk, as computer graphics uses it for
// layered paint: Haase & Meyer, "Modeling Pigmented Materials for Realistic Image Synthesis", 1992). A slab d thick with
// scattering S and absorption K reflects R and lets T through; over a ground of albedo Rg: R + T^2 Rg / (1 - R Rg). From the
// liquid's reduced scattering sigma_s' and absorption sigma_a (per mm, rules/kksrt-default/body-fluids.yaml), for diffuse light
// (its attenuation set equal to diffusion theory's): K = 2 sigma_a, S = 3/4 sigma_s' - 1/4 sigma_a, as the liquid line's
// LiquidSurface.shader. A thin film is all but clear, a thick one whiter; never more for being seen (the rule: real values).
//
// Which liquid: the wetness atlas's per-texel type (_KKSU_WetAtlasTypes g: the turbid film's liquid type + 1, point-sampled; liquid
// line a397356), its optics from the per-type arrays _KKSU_LiquidOptics / _KKSU_LiquidScatter when the bridge sets them globally;
// otherwise the one turbid liquid the bridge hands over (_KKSU_WetFilmTurbid / _KKSU_WetFilmTurbidScatter); otherwise semen's
// coagulum as the rule pack gives it.
//
// Use: #include "KKSULiquidOptics.cginc" (it includes KKSULiquid.cginc), then
//   KKSUWetness w = KKSU_SampleWetness(uv0);
//   albedo = KKSU_TurbidFilmAlbedoAt(albedo, uv0, w.turbidFilm);
// and KKSU_TurbidOpticsAt(uv0).ior for the film's own specular.
#ifndef KKSU_LIQUID_OPTICS_INCLUDED
#define KKSU_LIQUID_OPTICS_INCLUDED

#include "KKSULiquid.cginc"

Texture2D _KKSU_WetAtlasTypes;   // r: the clear film's liquid type + 1, g: the turbid film's (x 255; 0 none), point-sampled
float _KKSU_WetAtlasTypesOn;
float4 _KKSU_LiquidOptics[16];   // per liquid type: xyz sigma_a (per mm), w index of refraction (0: unset)
float4 _KKSU_LiquidScatter[16];  // per liquid type: xyz reduced scattering sigma_s' (per mm)
float4 _KKSU_WetFilmClear;       // the clear film's liquid: xyz sigma_a, w index
// _KKSU_WetFilmTurbid, _KKSU_WetFilmTurbidScatter and KKSU_KubelkaMunkLayer: KKSULiquid.cginc (the main line's cloth-wet moved
// them there; merged 2026-11-03)

struct KKSULiquidOptics
{
    float3 sigmaA; // per mm
    float3 sigmaS; // reduced scattering, per mm
    float ior;
};

// the turbid film's liquid type at this point (uv as KKSU_SampleWetness takes it; the renderer's _KKSU_WetUV picks uv0 or uv1):
// 0 - 15, or -1 when the atlas or its types are not there
int KKSU_WetTurbidType(float2 uv0, float2 uv1)
{
    if (_KKSU_WetAtlasOn < 0.5 || _KKSU_WetAtlasTypesOn < 0.5 || _KKSU_WetRect.x <= 0.0 || _KKSU_WetRect.y <= 0.0)
        return -1;
    float2 uv = _KKSU_WetUV > 0.5 ? uv1 : uv0;
    float2 inner = frac(uv) * (_KKSU_WetRect.xy - _KKSU_WetAtlasSize.zw) + _KKSU_WetRect.zw + 0.5 * _KKSU_WetAtlasSize.zw;
    float2 p = inner * _KKSU_WetAtlasSize.xy - 0.5;
    int2 last = int2(_KKSU_WetAtlasSize.xy) - 1;
    float g = _KKSU_WetAtlasTypes.Load(int3(clamp(int2(floor(p + 0.5)), int2(0, 0), last), 0)).g;
    return (int)round(g * 255.0) - 1;
}

// a turbid liquid's optics: its type's, else the one turbid liquid handed over, else semen's coagulum (rule pack, 2026-11-03)
KKSULiquidOptics KKSU_TurbidOptics(int type)
{
    KKSULiquidOptics o;
    if (type >= 0 && type < 16 && dot(_KKSU_LiquidScatter[type].xyz, float3(1.0, 1.0, 1.0)) > 0.0)
    {
        o.sigmaA = max(_KKSU_LiquidOptics[type].xyz, 0.0);
        o.sigmaS = max(_KKSU_LiquidScatter[type].xyz, 0.0);
        o.ior = _KKSU_LiquidOptics[type].w;
    }
    else if (dot(_KKSU_WetFilmTurbidScatter.xyz, float3(1.0, 1.0, 1.0)) > 0.0)
    {
        o.sigmaA = max(_KKSU_WetFilmTurbid.xyz, 0.0);
        o.sigmaS = max(_KKSU_WetFilmTurbidScatter.xyz, 0.0);
        o.ior = _KKSU_WetFilmTurbid.w;
    }
    else
    {
        o.sigmaA = float3(0.00034, 0.00006, 0.00076);
        o.sigmaS = float3(1.10, 1.20, 1.32); // as body-fluids.yaml semen (2026-11-04)
        o.ior = 1.344;
    }
    o.ior = o.ior > 1.0 ? o.ior : 1.344;
    return o;
}

KKSULiquidOptics KKSU_TurbidOpticsAt(float2 uv0, float2 uv1)
{
    return KKSU_TurbidOptics(KKSU_WetTurbidType(uv0, uv1));
}

KKSULiquidOptics KKSU_TurbidOpticsAt(float2 uv0)
{
    return KKSU_TurbidOptics(KKSU_WetTurbidType(uv0, uv0));
}

// the surface's colour under a turbid film this many micrometres thick
float3 KKSU_TurbidFilmAlbedo(float3 under, float turbidMicrometres, KKSULiquidOptics o)
{
    if (!(turbidMicrometres > 0.1))
        return under;
    return KKSU_KubelkaMunkLayer(under, turbidMicrometres * 0.001, 0.75 * o.sigmaS - 0.25 * o.sigmaA, 2.0 * o.sigmaA);
}

float3 KKSU_TurbidFilmAlbedoAt(float3 under, float2 uv0, float2 uv1, float turbidMicrometres)
{
    return KKSU_TurbidFilmAlbedo(under, turbidMicrometres, KKSU_TurbidOpticsAt(uv0, uv1));
}

float3 KKSU_TurbidFilmAlbedoAt(float3 under, float2 uv0, float turbidMicrometres)
{
    return KKSU_TurbidFilmAlbedo(under, turbidMicrometres, KKSU_TurbidOpticsAt(uv0));
}

// a boundary's diffuse internal reflectance for the relative index eta (the denser side's over the other's): the diffuse Fresnel
// fit as Jensen et al. 2001 give it. Through a boundary diffuse light keeps eta^2 (1 - ri)^2 of itself, in and out. Moved here from
// Skin/KKPNormals.cginc (2026-11-03) so the clothes and hair (KKSUClothWet.cginc) use the same one
float KKSU_DiffuseInternalReflectance(float eta)
{
	eta = max(eta, 1.0001);
	return saturate(-1.440 / (eta * eta) + 0.710 / eta + 0.668 + 0.0636 * eta);
}

// what of a layer's reflectance from inside (R, its ground with it) comes up through its surface to the air (the way in: the
// film lobe's Fresnel)
float3 KKSU_LiquidTopInterface(float3 R, float nLiquid)
{
	float ri = KKSU_DiffuseInternalReflectance(max(nLiquid, 1.0001));
	return (1.0 - ri) * saturate(R) / max(1.0 - ri * saturate(R), 1e-3);
}

// the skin under a liquid (the skin line, 2026-11-03; why: Skin/KKPNormals.cginc above KKSU_SkinUnderLiquid). Here, shared, so
// the films the skin pass draws and the liquid's own surface where it lies on the skin (Liquid/LiquidSurface.shader) use one
// optics, and the particle surface and the film it settles into agree in colour
#define KKSU_SKIN_INDEX 1.40
// the skin's surface relief a film has to fill before its surface is its own, smooth (micrometres; 实测: the skin's roughness
// Ra about 10 - 30 um on the body)
#define KKSU_SKIN_RELIEF_UM 20.0

// the skin's colour (as seen in air) as seen from inside a liquid of index nLiquid lying on it
float3 KKSU_SkinGroundInLiquid(float3 albedo, float nLiquid)
{
	float riAir = KKSU_DiffuseInternalReflectance(KKSU_SKIN_INDEX);
	float tAir = KKSU_SKIN_INDEX * KKSU_SKIN_INDEX * (1.0 - riAir) * (1.0 - riAir);
	// 2026-12-16 (the skin line, found on the applied oil: Skin/KKPNormals.cginc KKSU_SkinUnderOil): a drawn skin colour can be
	// brighter than the skin's own surface lets any colour out (white under it comes out as tAir / (1 - riAir), about 0.92).
	// Above that every colour gave one value: a pale card's red (0.95) came down more than its green and blue, and the skin
	// under a film went grey. So: the optics within that limit, and what is over it kept as a ratio - the channels keep their
	// order (nothing changes for a colour within the limit)
	float3 drawn = saturate(albedo);
	float3 within = clamp(drawn, 1e-3, 0.98 * tAir / (1.0 - riAir));
	float3 inner = within / (tAir + riAir * within); // under its own surface
	float eta = max(KKSU_SKIN_INDEX / max(nLiquid, 1.0), 1.0001);
	float riLiquid = KKSU_DiffuseInternalReflectance(eta);
	float tLiquid = eta * eta * (1.0 - riLiquid) * (1.0 - riLiquid);
	return min(tLiquid * inner / (1.0 - riLiquid * inner) * drawn / within, 1.0);
}

// a liquid layer (Kubelka-Munk reflectance R and transmittance T) lying on the skin (its colour as seen in air), as seen from the
// air: the skin from inside the liquid, the layer over it with the reflections between them, the liquid's surface on the way
// out (KKSU_LiquidTopInterface) and on the way in (its diffuse Fresnel Fd)
float3 KKSU_SkinUnderLayer(float3 skin, float3 R, float3 T, float nLiquid)
{
	float n = max(nLiquid, 1.0001);
	float3 ground = KKSU_SkinGroundInLiquid(skin, n);
	float3 inside = R + T * T * ground / max(1.0 - R * ground, 1e-3);
	float fdIn = saturate(1.0 - (1.0 - KKSU_DiffuseInternalReflectance(n)) * n * n);
	return KKSU_LiquidTopInterface(inside, n) * (1.0 - fdIn);
}

#endif
