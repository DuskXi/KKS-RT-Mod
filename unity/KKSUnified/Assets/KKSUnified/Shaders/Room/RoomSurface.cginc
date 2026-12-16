// KKS Unified: the room's surfaces, drawn (RoomStandard.shader's forward pass until 2026-12-12). RoomStandard draws the solid
// ones with it; RoomBlend.shader (KKSU_ROOM_BLEND defined) the lit see-through ones - glass, curtains, a mod's blended props -
// in the same light: see-through, they are not in the camera's depth, so what the rays traced at their pixels (the reflection,
// the occlusion) belongs to what stands behind them and is not taken; they mirror the light around (not the reflection probe:
// it holds Unity's light, not the scene's).

#include "UnityCG.cginc"
#include "../KKSUMipBias.cginc" // 2026-11-13: tex2D with the super resolution mip bias
#include "UnityPBSLighting.cginc"
#include "../KKSULights.cginc"

sampler2D _MainTex;
sampler2D _ColorMask;        // 2026-11-11: Koikatsu's colour mask protocol
float4 _ColorMask_ST;
float4 _KKSU_MaskColor1, _Color2, _Color3;
// 2026-12-12: the studio items' patterns (main_item_studio): each of the mask's three colours with a second one, drawn by a
// pattern: white the first colour, black the second. Where it is sampled, measured on Koikatsu's own shader: the mesh's uv moved
// by xy, turned about the middle by the rotator (x pi), scaled about the middle by zw, kept to the texture where it clamps
sampler2D _PatternMask1, _PatternMask2, _PatternMask3;
float4 _Color1_2, _Color2_2, _Color3_2, _Patternuv1, _Patternuv2, _Patternuv3;
float _patternrotator1, _patternrotator2, _patternrotator3, _patternclamp1, _patternclamp2, _patternclamp3;
float _KKSU_RoomPatterns;

float3 PatternColour(sampler2D pattern, float2 uv0, float3 first, float3 second, float4 place, float turn, float clamped)
{
    float2 p = uv0 - 0.5 + place.xy;
    float s, c;
    sincos(turn * 3.14159265, s, c);
    p = float2(p.x * c + p.y * s, p.y * c - p.x * s) * place.zw + 0.5;
    float4 t = tex2D(pattern, clamped > 0.5 ? saturate(p) : p);
    return lerp(second, first, 1.0 - t.a * (1.0 - t.r));
}
float _KKSU_RoomColorMask;
float4 _MainTex_TexelSize; // 0.10.17
float _KKSU_GlossVary;     // 0.10.17: how far the smoothness follows the texture (0 not at all)
float4 _MainTex_ST;
sampler2D _MetallicGlossMap;
sampler2D _BumpMap;
sampler2D _OcclusionMap;
sampler2D _EmissionMap;
fixed4 _Color;
half _Glossiness;
half _GlossMapScale;
half _Metallic;
half _BumpScale;
half _OcclusionStrength;
half4 _EmissionColor;
float _EmissionPower;
float4 _KKSU_RoomFlags;
#if defined(KKSU_ROOM_BLEND)
float _KKSU_BlendFade;  // 1: the whole surface fades with its alpha; 0: its highlights and mirroring stay (glass)
float _KKSU_BlendAlpha; // a factor on its alpha
float _KKSU_BlendMatte;  // 1: no highlights, no mirroring (a toon prop that says nothing of a gloss)
#endif
float _KKSU_RoomRealistic; // 2026-11-11: the realistic style (global, the plugin; docs/release/写实风格.md)
float4 _KKSU_Measured;     // 2026-11-11: the measured albedo range and relief (above)
float4 _KKSU_MicroRelief;  // 2026-11-17: x the cap on the micro relief's tilt (its tangent; 0: uncapped, as before)
float4 _BumpMap_ST;         // 2026-11-17: the normal map's own tiling (used where _KKSU_BumpOwnST)
float _KKSU_BumpOwnST;
float _KKSU_RoomBumpAsBefore; // 2026-11-17: global, [Debug] Room normal maps by the main tiling (1: as before)
float _KKSU_RoomMnmAsBefore;  // 2026-11-17: global, [Debug] Room normal maps without microfacet shading (1: as before)
half _Cutoff;
float _KKSU_RoomCutout;
float _KKSU_GlowScale;
float4 _KKSU_Optics;
float _KKSU_ReflLeast;
// 0.10.0: a clear coat over the material (paint, varnish, gloss coat: the plugin's optics class): x its weight,
// y its smoothness. A second, smooth dielectric layer (F0 0.04) over the base: the sharp reflection of a painted
// sign or a surfboard over its rough base
float4 _KKSU_Coat;
// 0.10.0: cloth (curtains, cushions, bedding, canvas): x the sheen's weight, y its roughness. The fibres standing out of
// the weave send light back at grazing angles: a soft rim along the folds (Charlie distribution, Neubelt visibility)
float4 _KKSU_Sheen;

float SheenSpecular(float3 n, float3 v, float3 l, float alpha)
{
    float3 h = normalize(l + v);
    float nl = saturate(dot(n, l)), nv = saturate(dot(n, v)), nh = saturate(dot(n, h));
    float inv = 1.0 / max(alpha, 0.05);
    float d = (2.0 + inv) * pow(max(1.0 - nh * nh, 1e-4), inv * 0.5) / (2.0 * UNITY_PI);
    float vis = 1.0 / (4.0 * (nl + nv - nl * nv) + 1e-4);
    return d * vis * UNITY_PI * nl;
}

// 0.10.0: the split-sum environment terms (Karis's fit): F0 x a + b
float2 EnvAB(float roughness, float nv)
{
    const float4 c0 = float4(-1.0, -0.0275, -0.572, 0.022);
    const float4 c1 = float4(1.0, 0.0425, 1.04, -0.04);
    float4 r = roughness * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * nv)) * r.x + r.y;
    return float2(-1.04, 1.04) * a004 + r.zw;
}

float CoatEnv(float roughness, float nv)
{
    float2 ab = EnvAB(roughness, nv);
    return 0.04 * ab.x + ab.y;
}

// the coat's highlight from one light (GGX, height-correlated Smith, Schlick at 0.04), in Unity's convention (pi in)
float CoatSpecular(float3 n, float3 v, float3 l, float alpha)
{
    float3 h = normalize(l + v);
    float nl = saturate(dot(n, l)), nv = saturate(dot(n, v)) + 1e-4, nh = saturate(dot(n, h));
    float a2 = alpha * alpha;
    float d = a2 / (UNITY_PI * pow(nh * nh * (a2 - 1.0) + 1.0, 2.0) + 1e-7);
    float vis = 0.5 / (nl * sqrt(nv * nv * (1.0 - a2) + a2) + nv * sqrt(nl * nl * (1.0 - a2) + a2) + 1e-5);
    float f = 0.04 + 0.96 * pow(1.0 - saturate(dot(l, h)), 5.0);
    return d * vis * UNITY_PI * f * nl;
}
// 2026-11-17: microfacet-based normal mapping (Schuessler, Hanika, Jung, Dachsbacher 2017, "Microfacet-based Normal
// Mapping for Robust Monte Carlo Path Tracing"). A shading normal wp tilted off the geometric normal ng (a normal map,
// the relief below) stands for a microsurface of two facets: the tilted one (wp) and a tangent facet standing upright
// on the surface (wt: its normal in the surface's plane, away from wp's tilt), a perfect mirror. Seen from the eye the
// tilted facet takes the share lambdaP of the projected area, the tangent facet the rest; light reaches the tilted
// facet unless the tangent facet is in the way (G1), and what the tangent facet mirrors lands on the tilted one. A
// texel its normal map turns away from a grazing light no longer goes black while the surface itself faces the light
// (studio cs0006226's floors in a low sun: blocks of black and white): the tangent facet beside it catches that light
// and mirrors it onto it. The paper's explicit evaluation (paths eye - p - light, eye - p - t - light, eye - t - p -
// light); a flat normal gives plain shading back. Every light, the bounce light's direction factor and the direction
// of what the surface mirrors go through it. The rays do not read normal maps (their hits take the mesh's smooth
// normal; the bounce light and the reflections are traced from the depth's normal)
struct MnmSurface
{
    float3 ng, wp, wt;
    float cosP, tanP;  // wp against ng
    float lambdaP;     // the eye's share on the tilted facet
    float3 viewT;      // the eye mirrored by the tangent facet (the tilted facet seen in it)
    bool on;
};

// the facets' area seen from w, per unit area of the surface
float MnmProjected(MnmSurface s, float3 w)
{
    return saturate(dot(w, s.wp)) / s.cosP + saturate(dot(w, s.wt)) * s.tanP;
}

// the tilted facet seen from w, not hidden by the tangent facet
float MnmG1(MnmSurface s, float3 w)
{
    if (dot(w, s.wp) <= 0.0)
        return 0.0;
    return min(1.0, saturate(dot(w, s.ng)) / max(MnmProjected(s, w), 1e-5));
}

MnmSurface MnmSetUp(float3 ng, float3 wp, float3 view, bool on)
{
    MnmSurface s;
    s.ng = ng;
    s.wp = wp;
    s.wt = float3(0.0, 0.0, 0.0);
    s.cosP = 1.0;
    s.tanP = 0.0;
    s.lambdaP = 1.0;
    s.viewT = view;
    s.on = false;
    float c = dot(wp, ng);
    float3 side = wp - ng * c;
    float sinP = length(side);
    if (!on || sinP < 1e-3 || c < 0.02 || dot(view, ng) < 1e-3)
        return s;
    s.on = true;
    s.cosP = c;
    s.tanP = sinP / c;
    s.wt = -side / sinP;
    float ap = saturate(dot(view, wp)) / c;
    float at = saturate(dot(view, s.wt)) * s.tanP;
    s.lambdaP = ap / max(ap + at, 1e-5);
    s.viewT = reflect(view, s.wt);
    return s;
}

// one light's light sent to the eye (BRDF1: Unity's convention, the light's colour and n.l in)
half3 MnmLight(MnmSurface s, half3 diffColor, half3 specColor, half oneMinusReflectivity, half smoothness,
               float3 view, float3 toLight, float3 lightColor)
{
    UnityIndirect none;
    none.diffuse = 0;
    none.specular = 0;
    UnityLight light;
    light.color = lightColor;
    light.dir = toLight;
    light.ndotl = saturate(dot(s.wp, toLight));
    if (!s.on)
        return BRDF1_Unity_PBS(diffColor, specColor, oneMinusReflectivity, smoothness, s.wp, view, light, none).rgb;
    half3 sum = half3(0.0, 0.0, 0.0);
    if (dot(toLight, s.ng) <= 0.0)
        return sum;
    float g = MnmG1(s, toLight);
    [branch]
    if (g > 0.0)
    {
        sum += s.lambdaP * g * BRDF1_Unity_PBS(diffColor, specColor, oneMinusReflectivity, smoothness, s.wp, view, light, none).rgb;
        [branch]
        if (s.lambdaP < 0.999)
            sum += (1.0 - s.lambdaP) * g * BRDF1_Unity_PBS(diffColor, specColor, oneMinusReflectivity, smoothness, s.wp, s.viewT, light, none).rgb;
    }
    [branch]
    if (dot(toLight, s.wt) > 0.0)
    {
        float3 mirrored = reflect(toLight, s.wt);
        float gm = MnmG1(s, mirrored);
        [branch]
        if (dot(mirrored, s.wp) > 0.0 && gm < 0.999)
        {
            light.dir = mirrored;
            light.ndotl = saturate(dot(s.wp, mirrored));
            sum += s.lambdaP * (1.0 - gm) * BRDF1_Unity_PBS(diffColor, specColor, oneMinusReflectivity, smoothness, s.wp, view, light, none).rgb;
        }
    }
    return sum;
}

// a diffuse surface's response to light from w, in units of a flat surface's n.w (the bounce light's direction)
float MnmDiffuse(MnmSurface s, float3 w)
{
    if (!s.on)
        return saturate(dot(w, s.wp));
    if (dot(w, s.ng) <= 0.0)
        return 0.0;
    float r = saturate(dot(w, s.wp)) * MnmG1(s, w);
    if (dot(w, s.wt) > 0.0)
    {
        float3 mirrored = reflect(w, s.wt);
        r += s.lambdaP * saturate(dot(mirrored, s.wp)) * (1.0 - MnmG1(s, mirrored));
    }
    return r;
}

// the bounce light's direction factor (KKSU_TurnFor: (1 + k n.d) / (1 + k d.n0)) with the microsurface's response
// to the light's mean direction in place of n.d (n.d = n.u+ - n.(-u)+ for the flat surface)
float MnmTurn(MnmSurface s, float4 d, float luma)
{
    if (!s.on)
        return KKSU_TurnFor(d, luma, s.wp);
    if (_KKSU_GIDir <= 0.0 || luma <= 1e-6)
        return 1.0;
    float len = length(d.xyz);
    float along = 0.0;
    if (len > 1e-6)
    {
        float3 u = d.xyz / len;
        along = len * (MnmDiffuse(s, u) - MnmDiffuse(s, -u));
    }
    float k = _KKSU_GIDir;
    return clamp((1.0 + k * along / luma) / max(1.0 + k * d.w / luma, 0.25), 0.0, 3.0);
}

// where the surface mirrors the eye: the tilted facet's mirror direction, mirrored again by the tangent facet where
// it runs into it; through the tangent facet first, the mirrored eye's; kept above the surface (a further bounce)
float3 MnmReflect(MnmSurface s, float3 view)
{
    float3 r1 = reflect(-view, s.wp);
    if (!s.on)
        return r1;
    float g1 = MnmG1(s, r1);
    float3 r = s.lambdaP * (g1 * r1 + (1.0 - g1) * reflect(r1, s.wt)) + (1.0 - s.lambdaP) * reflect(-s.viewT, s.wp);
    r -= 2.0 * min(dot(r, s.ng), 0.0) * s.ng;
    return normalize(r + s.ng * 1e-4);
}

// 0.9.45: the material's parts (an atlas of several materials; the plugin's OpticParts, the rays have the same):
// per part a texture rect, a colour range (sRGB luminance, blue minus red), its optics (smoothness on the side the
// mesh's normal faces, metallic or -1, transmission, smoothness on the back or -1)
float4 _KKSU_Parts[45];
float _KKSU_PartCount;

// 0.9.41: a surface's micro relief where the material has no normal map: value noise in world space (stable as
// the camera moves), its gradient by finite differences
float MicroHash(float3 p)
{
    p = frac(p * 0.3183099 + 0.1);
    p *= 17.0;
    return frac(p.x * p.y * p.z * (p.x + p.y + p.z));
}

float MicroNoise(float3 x)
{
    float3 c = floor(x);
    float3 f = frac(x);
    f = f * f * (3.0 - 2.0 * f);
    return lerp(lerp(lerp(MicroHash(c), MicroHash(c + float3(1, 0, 0)), f.x),
                     lerp(MicroHash(c + float3(0, 1, 0)), MicroHash(c + float3(1, 1, 0)), f.x), f.y),
                lerp(lerp(MicroHash(c + float3(0, 0, 1)), MicroHash(c + float3(1, 0, 1)), f.x),
                     lerp(MicroHash(c + float3(0, 1, 1)), MicroHash(c + float3(1, 1, 1)), f.x), f.y), f.z);
}

float3 MicroGradient(float3 p)
{
    const float e = 0.2;
    float c = MicroNoise(p);
    return float3(MicroNoise(p + float3(e, 0, 0)) - c, MicroNoise(p + float3(0, e, 0)) - c, MicroNoise(p + float3(0, 0, e)) - c) / e;
}

// 2026-11-11: a texture colour's lightness as seen (the sRGB-encoded luminance), the realistic relief's height
float SeenLightness(float3 c)
{
    c = saturate(c);
    #ifndef UNITY_COLORSPACE_GAMMA
    c = LinearToGammaSpace(c);
    #endif
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

// set by the bridge: _KKSU_RoomGI x 1 while the ray-traced indirect light is running; _KKSU_RoomAO x how much the
// ray-traced occlusion darkens the indirect light, y the lights (contact shadows); _KKSU_Tone y the highlight knee
float4 _KKSU_RoomGI;
float4 _KKSU_RoomAO;
float4 _KKSU_Tone;
float4 _KKSU_RTIndirectSize;
float4 _KKSU_RTAOSize;
Texture2D _KKSU_RTIndirect;
Texture2D _KKSU_RTAO;
// 0.9.1: the ray-traced reflections (xy size, z 1 while they run; a 1 where a texel has one)
float4 _KKSU_RTReflectionSize;
Texture2D _KKSU_RTReflection;

struct appdata
{
    float4 vertex : POSITION;
    float3 normal : NORMAL;
    float4 tangent : TANGENT;
    float2 uv : TEXCOORD0;
};

struct v2f
{
    float4 pos : SV_POSITION;
    float2 uv : TEXCOORD0;
    float3 worldPos : TEXCOORD1;
    float3 worldNormal : TEXCOORD2;
    float4 worldTangent : TEXCOORD3;
    float4 screenPos : TEXCOORD4;
};

v2f vert(appdata v)
{
    v2f o;
    o.pos = UnityObjectToClipPos(v.vertex);
    o.uv = TRANSFORM_TEX(v.uv, _MainTex);
    o.worldPos = mul(unity_ObjectToWorld, v.vertex).xyz;
    o.worldNormal = UnityObjectToWorldNormal(v.normal);
    // not normalised here: meshes without tangents give 0 (no normal map then)
    o.worldTangent = float4(mul((float3x3)unity_ObjectToWorld, v.tangent.xyz), v.tangent.w * unity_WorldTransformParams.w);
    o.screenPos = ComputeScreenPos(o.pos);
    return o;
}

// bilinear from the four nearest texels (Load: textures without samplers)
// 0.9.60: for the surface's own normal n (directional indirect light: the normal maps and the micro relief in the
// shade); turn: that factor alone. 0.9.61: turnR the factor for a rough reflection's dominant direction r
float3 RoomIndirect(float2 uv, MnmSurface s, float3 r, out float turn, out float turnR)
{
    turn = 1.0;
    turnR = 1.0;
    if (_KKSU_RoomGI.x < 0.5 || _KKSU_RTIndirectSize.x < 1.0)
        return float3(0.0, 0.0, 0.0);
    int2 last = int2(_KKSU_RTIndirectSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTIndirectSize.xy, b); // 0.9.59: by depth too (silhouettes)
    float3 a00 = _KKSU_RTIndirect.Load(int3(clamp(b, int2(0, 0), last), 0)).rgb;
    float3 a10 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).rgb;
    float3 a01 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).rgb;
    float3 a11 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).rgb;
    float3 light = max(a00 * w.x + a10 * w.y + a01 * w.z + a11 * w.w, 0.0);
    float4 d = KKSU_IndirectDirection(_KKSU_RTIndirect, b, last, w);
    float luma = KKSU_Luma(light);
    turn = MnmTurn(s, d, luma); // 2026-11-17: the microsurface's (plain KKSU_TurnFor for a flat normal)
    turnR = KKSU_TurnFor(d, luma, r);
    return light * turn;
}

// 0.9.1: the ray-traced reflection, bilinear over the texels that have one; a: how much of it there is
float4 RoomReflection(float2 uv)
{
    if (_KKSU_RTReflectionSize.z < 0.5 || _KKSU_RTReflectionSize.x < 1.0)
        return float4(0.0, 0.0, 0.0, 0.0);
    int2 last = int2(_KKSU_RTReflectionSize.xy) - 1;
    int2 b;
    float4 wd = KKSU_HalfSizeWeights(uv, _KKSU_RTReflectionSize.xy, b); // 0.9.59: by depth too (a chrome ball's rim)
    float4 a00 = _KKSU_RTReflection.Load(int3(clamp(b, int2(0, 0), last), 0));
    float4 a10 = _KKSU_RTReflection.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0));
    float4 a01 = _KKSU_RTReflection.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0));
    float4 a11 = _KKSU_RTReflection.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0));
    float w00 = wd.x * a00.a, w10 = wd.y * a10.a;
    float w01 = wd.z * a01.a, w11 = wd.w * a11.a;
    float total = w00 + w10 + w01 + w11;
    if (total < 1e-3)
        return float4(0.0, 0.0, 0.0, 0.0);
    float3 rgb = (a00.rgb * w00 + a10.rgb * w10 + a01.rgb * w01 + a11.rgb * w11) / total;
    return float4(max(rgb, 0.0), saturate(total * 1.5));
}

float RoomOcclusion(float2 uv)
{
    if (_KKSU_RTAOSize.x < 1.0)
        return 1.0;
    int2 last = int2(_KKSU_RTAOSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTAOSize.xy, b); // 0.9.59: by depth too
    float a00 = _KKSU_RTAO.Load(int3(clamp(b, int2(0, 0), last), 0)).r;
    float a10 = _KKSU_RTAO.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).r;
    float a01 = _KKSU_RTAO.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).r;
    float a11 = _KKSU_RTAO.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).r;
    return saturate(dot(w, float4(a00, a10, a01, a11)));
}

// as the characters: bright colours roll off towards 1 above the knee (the window light's spot on the futon)
// 0.9.12: measured after the camera's exposure (the picture's brightness), not before it
float3 RoomHighlights(float3 color)
{
    float knee = _KKSU_Tone.y > 0.0 ? _KKSU_Tone.y : 1.0;
    if (_KKSU_CameraTonemap > 0.5)
        return color;
    float peak = max(color.r, max(color.g, color.b)) * KKSU_CameraExposure();
    if (knee >= 0.999 || peak <= knee)
        return color;
    float range = 1.0 - knee;
    float rolled = knee + range * (1.0 - exp(-(peak - knee) / range));
    return color * (rolled / peak);
}

float4 frag(v2f i) : SV_Target
{
    float4 albedoTex = tex2D(_MainTex, i.uv);
    if (_KKSU_RoomCutout > 0.5)
        clip(albedoTex.a * _Color.a - _Cutoff);
    float3 tint = _Color.rgb;
    if (_KKSU_RoomColorMask > 0.5)
    {
        // the mesh's own uv (the main texture's transform undone), as Koikatsu samples the mask
        float2 st = abs(_MainTex_ST.xy) > 1e-5 ? _MainTex_ST.xy : float2(1.0, 1.0);
        float2 uv0 = (i.uv - _MainTex_ST.zw) / st;
        float4 colorMask = tex2D(_ColorMask, uv0 * _ColorMask_ST.xy + _ColorMask_ST.zw);
        // (_Color itself, 2026-12-12: the copy made at the switch did not follow the studio's colour sliders)
        float3 colour1 = _Color.rgb, colour2 = _Color2.rgb, colour3 = _Color3.rgb;
        [branch]
        if (_KKSU_RoomPatterns > 0.5)
        {
            colour1 = PatternColour(_PatternMask1, uv0, colour1, _Color1_2.rgb, _Patternuv1, _patternrotator1, _patternclamp1);
            colour2 = PatternColour(_PatternMask2, uv0, colour2, _Color2_2.rgb, _Patternuv2, _patternrotator2, _patternclamp2);
            colour3 = PatternColour(_PatternMask3, uv0, colour3, _Color3_2.rgb, _Patternuv3, _patternrotator3, _patternclamp3);
        }
        tint = colorMask.r * (colour1 - 1.0) + 1.0;
        tint = colorMask.g * (colour2 - tint) + tint;
        tint = colorMask.b * (colour3 - tint) + tint;
    }
    float3 albedo = KKSU_BaseTint(albedoTex.rgb * tint);
    float3 n = normalize(i.worldNormal);
    if (_KKSU_RoomFlags.x > 0.5 && dot(i.worldTangent.xyz, i.worldTangent.xyz) > 1e-8)
    {
        float3 t = normalize(i.worldTangent.xyz);
        float3 bt = cross(n, t) * (i.worldTangent.w < 0.0 ? -1.0 : 1.0);
        // 2026-11-17 (studio cs0006226: the floors' normal maps, main_StandardMDK_studio, came out as blocks a
        // palm wide): a material taken by its properties samples its normal map by the normal map's own tiling,
        // as its own shader did; Standard's by the main texture's
        float2 bumpUV = i.uv;
        if (_KKSU_BumpOwnST > 0.5 && _KKSU_RoomBumpAsBefore < 0.5)
        {
            float2 mainST = abs(_MainTex_ST.xy) > 1e-5 ? _MainTex_ST.xy : float2(1.0, 1.0);
            bumpUV = (i.uv - _MainTex_ST.zw) / mainST * _BumpMap_ST.xy + _BumpMap_ST.zw;
        }
        float3 tn = UnpackScaleNormal(tex2D(_BumpMap, bumpUV), _BumpScale);
        n = normalize(t * tn.x + bt * tn.y + n * tn.z);
    }
    half2 metalGloss;
    if (_KKSU_RoomFlags.y > 0.5)
    {
        metalGloss = tex2D(_MetallicGlossMap, i.uv).ra;
        if (_KKSU_RoomFlags.w > 0.5)
            metalGloss.y = albedoTex.a;
        metalGloss.y *= _GlossMapScale;
    }
    else
        metalGloss = half2(_Metallic, _KKSU_RoomFlags.w > 0.5 ? albedoTex.a * _GlossMapScale : _Glossiness);
    float occlusionMap = LerpOneTo(tex2D(_OcclusionMap, i.uv).g, _OcclusionStrength);
    half3 emission = _KKSU_RoomFlags.z > 0.5 ? tex2D(_EmissionMap, i.uv).rgb * _EmissionColor.rgb * max(_EmissionPower, 0.0) : half3(0.0, 0.0, 0.0);

    // 0.9.27: under unified lighting the maps' metallic 0.1 - 0.6 on wood, plaster, stone, brick and roof tiles is
    // read as what it is, a dielectric (the artists used it as "shininess" for Unity's ambient): wood lost a third of
    // its diffuse light and mirrored its surroundings tinted by its own colour, like painted plastic metal. Only
    // real metals (0.7 and up) stay metal
    if (_KKSU_Unified.x > 0.5 && metalGloss.x < 0.7)
        metalGloss.x = 0.0;
    // 0.10.4: how much light the material lets through (its optics class; the parts below may say otherwise)
    float passes = _KKSU_Unified.x > 0.5 && _KKSU_Optics.w > 0.5 ? _KKSU_Optics.z : 0.0;
    // 0.9.35: what the material is (the plugin's class: stone, plaster, painted wood, plastic, tile...)
    if (_KKSU_Unified.x > 0.5 && _KKSU_Optics.w > 0.5)
    {
        metalGloss.y = _KKSU_Optics.x;
        if (_KKSU_Optics.y >= 0.0 && metalGloss.x < 0.7)
            metalGloss.x = _KKSU_Optics.y;
    }
    // 0.9.45: the part of an atlas this texel is (the minshuku's door glass, sign board, mailbox, planks), and
    // which side of it the camera sees (frosted glass: smooth outside, frosted inside)
    if (_KKSU_Unified.x > 0.5 && _KKSU_PartCount > 0.5)
    {
        float3 painted = saturate(albedo);
        #ifndef UNITY_COLORSPACE_GAMMA
        painted = LinearToGammaSpace(painted);
        #endif
        float l = dot(painted, float3(0.2126, 0.7152, 0.0722));
        float br = painted.b - painted.r;
        float2 uvPart = frac(i.uv);
        bool front = dot(i.worldNormal, _WorldSpaceCameraPos.xyz - i.worldPos) >= 0.0;
        int parts = (int)_KKSU_PartCount;
        [loop]
        for (int p = 0; p < 15; p++)
        {
            if (p >= parts)
                break;
            float4 rect = _KKSU_Parts[p * 3];
            float4 range = _KKSU_Parts[p * 3 + 1];
            float4 optics = _KKSU_Parts[p * 3 + 2];
            if (uvPart.x < rect.x || uvPart.y < rect.y || uvPart.x > rect.z || uvPart.y > rect.w)
                continue;
            if (l < range.x || l > range.y || br < range.z || br > range.w)
                continue;
            metalGloss.y = (front || optics.w < 0.0) ? optics.x : optics.w;
            if (optics.y >= 0.0 && metalGloss.x < 0.7)
                metalGloss.x = optics.y;
            passes = optics.z;
            break;
        }
    }
    // 0.10.17: the smoothness varies over the surface with its texture: darker than the surface's average there (dirt,
    // grout, cracks, the dark of wood grain) rougher, lighter (worn, polished) smoother. A class gives a material one
    // smoothness all over; real floors and boards shine in patches. The average: the texture 16 x 16 texels to its
    // width (a fixed mip, the same at any distance). Not on glass (light passing) or maps with their own gloss
    if (_KKSU_Unified.x > 0.5 && _KKSU_GlossVary > 0.0 && _KKSU_RoomFlags.y < 0.5 && _KKSU_RoomFlags.w < 0.5 && passes < 0.01)
    {
        float texSize = max(_MainTex_TexelSize.z, _MainTex_TexelSize.w);
        float level = max(log2(max(texSize, 1.0)) - 4.0, 0.0);
        float3 around = tex2Dlod(_MainTex, float4(i.uv, 0.0, level)).rgb;
        float lt = dot(albedoTex.rgb, float3(0.2126, 0.7152, 0.0722));
        float lm = dot(around, float3(0.2126, 0.7152, 0.0722));
        float vary = clamp(pow((lt + 0.03) / (lm + 0.03), 0.7), 0.5, 1.3);
        metalGloss.y = saturate(metalGloss.y * lerp(1.0, vary, saturate(_KKSU_GlossVary)));
    }
    // 0.10.0: the coat lies smooth over the base's micro relief
    float coat = _KKSU_Unified.x > 0.5 ? saturate(_KKSU_Coat.x) : 0.0;
    float3 nCoat = n;
    // 0.9.41: no normal map: a micro relief by its roughness (8 cm and 3 cm), none on smooth surfaces. A rough
    // surface drawn perfectly flat catches grazing light and reflections like plastic
    // 2026-11-17 (the realistic / photoreal line's studio check, cs0006226: its 100 m floor in 8 cm blocks of light and
    // dark under a low key light - the relief tilted the normal up to about 8 degrees): _KKSU_MicroRelief x the cap on
    // the tilt's tangent (0: as before, uncapped); the realistic styles none at all (a rough surface's look is its
    // BRDF's roughness, not random bumps 8 cm wide), the anime style at most 1.5 degrees
    bool reliefCapped = _KKSU_MicroRelief.x > 0.0;
    if (_KKSU_Unified.x > 0.5 && _KKSU_RoomFlags.x < 0.5 && !(reliefCapped && _KKSU_RoomRealistic > 0.5))
    {
        float relief = saturate(1.0 - metalGloss.y) * 0.12;
        float3 grad = MicroGradient(i.worldPos * 12.0) + 0.5 * MicroGradient(i.worldPos * 33.0);
        grad -= n * dot(grad, n);
        float3 tilt = grad * relief;
        if (reliefCapped)
            tilt *= min(1.0, _KKSU_MicroRelief.x / max(length(tilt), 1e-6));
        n = normalize(n - tilt);
    }
    // 2026-11-11, the realistic style: a rough surface without a normal map in relief by its own texture - its dark
    // parts lower (grout, cracks, the dark of wood grain, a weave's gaps), its light parts higher - so the light
    // grazing a wall or a floor picks out what the texture draws. The texture's lightness (as seen, 0 - 1) is the
    // height over the depth the material's relief measures (the rule packs' kksrt.relief: stone 4 mm, brick 2, wood
    // 0.5; paint, paper, glazes, plastic 0 - a poster's print is not embossed; unknown materials none); not on metal
    // or what passes light. Its slope from the
    // texture read a step either side, the step a texel or the pixel's footprint if larger (the texture's own
    // filtering: far away the relief averages out instead of sparkling), carried onto the surface by the
    // texture coordinates' gradients (Mikkelsen 2010, "Bump Mapping Unparametrized Surfaces on the GPU": exact
    // on a triangle, no tangents needed)
    // (the screen derivatives outside the branch: they need the whole pixel quad)
    float3 dpdx = ddx(i.worldPos), dpdy = ddy(i.worldPos);
    float2 uvx = ddx(i.uv), uvy = ddy(i.uv);
    if (_KKSU_Unified.x > 0.5 && _KKSU_RoomRealistic > 0.5 && _KKSU_RoomFlags.x < 0.5 && passes < 0.01 && metalGloss.x < 0.5)
    {
        float depth = _KKSU_Measured.w > 0.5 ? 0.001 * _KKSU_Measured.z : 0.0; // the rule packs' kksrt.relief (mm)
        float3 nGeom = normalize(i.worldNormal);
        float3 r1 = cross(dpdy, nGeom), r2 = cross(nGeom, dpdx);
        float det = dot(dpdx, r1);
        if (depth > 0.0 && abs(det) > 1e-14)
        {
            float2 stepUV = max(_MainTex_TexelSize.xy, float2(length(float2(uvx.x, uvy.x)), length(float2(uvx.y, uvy.y))));
            float hu1 = SeenLightness((tex2Dgrad(_MainTex, i.uv + float2(stepUV.x, 0.0), uvx, uvy).rgb));
            float hu0 = SeenLightness((tex2Dgrad(_MainTex, i.uv - float2(stepUV.x, 0.0), uvx, uvy).rgb));
            float hv1 = SeenLightness((tex2Dgrad(_MainTex, i.uv + float2(0.0, stepUV.y), uvx, uvy).rgb));
            float hv0 = SeenLightness((tex2Dgrad(_MainTex, i.uv - float2(0.0, stepUV.y), uvx, uvy).rgb));
            float dhdu = (hu1 - hu0) / (2.0 * stepUV.x) * depth;
            float dhdv = (hv1 - hv0) / (2.0 * stepUV.y) * depth;
            // the surface gradients of u and v (metres of u per metre along the surface), the height's from them
            float3 gradU = (r1 * uvx.x + r2 * uvy.x) / det;
            float3 gradV = (r1 * uvx.y + r2 * uvy.y) / det;
            float3 slope = dhdu * gradU + dhdv * gradV;
            slope -= n * dot(slope, n);
            n = normalize(n - slope);
        }
    }
    // 2026-11-11, the realistic style: the albedo as what the material is made of measures. The maps' textures are
    // painted in an anime palette - leaves a light lime, walls and wood light and clean - and a surface lit by real
    // light shows its albedo: the texture's mean round here (8 x 8 of them across the texture: the region it paints)
    // brought into the measured range of what it is (the rule packs' kksrt.albedoMin / albedoMax; unknown materials:
    // the range every real diffuse surface lies in, 0.03 - 0.9), the drawn variation round it kept; a dark material's
    // reflections then stand out of it as on the real one. Not on metal or what passes light
    if (_KKSU_Unified.x > 0.5 && _KKSU_RoomRealistic > 0.5 && metalGloss.x < 0.5 && passes < 0.01)
    {
        const float3 lw = float3(0.2126, 0.7152, 0.0722);
        float2 range = _KKSU_Measured.w > 0.5 ? _KKSU_Measured.xy : float2(0.03, 0.9);
        float texSize = max(_MainTex_TexelSize.z, _MainTex_TexelSize.w);
        float3 around = tex2Dlod(_MainTex, float4(i.uv, 0.0, max(log2(max(texSize, 1.0)) - 3.0, 0.0))).rgb;
        // the colour masks and _Color here; a rule's colour multiplier (KKSU_BaseTint) not: it stays on top of the
        // measured albedo, as on the foliage and in the rays (RtBridgePlugin.RoomMaterial)
        float tintLum = dot(albedoTex.rgb * tint, lw) / max(dot(albedoTex.rgb, lw), 1e-4);
        float mean = max(dot(around, lw) * tintLum, 1e-4);
        albedo *= clamp(mean, range.x, range.y) / mean;
        float here = dot(albedo, lw);
        albedo *= here > 0.9 ? 0.9 / here : 1.0; // no diffuse surface brighter than fresh snow or white gypsum
    }
    half3 specColor;
    half oneMinusReflectivity;
    half3 diffColor = DiffuseAndSpecularFromMetallic(albedo, metalGloss.x, specColor, oneMinusReflectivity);
#if defined(KKSU_ROOM_BLEND)
    half blendAlpha = saturate(albedoTex.a * _Color.a * _KKSU_BlendAlpha), blendOut = blendAlpha;
    if (_KKSU_BlendMatte > 0.5)
    {
        // (a water's body laid out as a tinted box, seen along its top against the light, shone white by a rough surface's grazing
        // highlight)
        diffColor = albedo;
        specColor = 0.0;
        oneMinusReflectivity = 1.0;
    }
    if (_KKSU_BlendFade < 0.5)
    {
        // as Unity's transparent mode: the diffuse light goes with the alpha, what the surface mirrors does not
        diffColor *= blendAlpha;
        blendOut = 1.0 - oneMinusReflectivity + blendAlpha * oneMinusReflectivity;
    }
#endif
    float3 view = normalize(_WorldSpaceCameraPos.xyz - i.worldPos);
    // 2026-11-17: the shading normal as a microsurface (above); [Debug] ... without microfacet shading: as before
    MnmSurface mnm = MnmSetUp(normalize(i.worldNormal), n, view, _KKSU_Unified.x > 0.5 && _KKSU_RoomMnmAsBefore < 0.5);
    float2 screenUV = i.screenPos.xy / max(i.screenPos.w, 1e-5);
    kksu_EyeDepth = KKSU_EyeDepthOf(i.worldPos); // 0.9.59: the half-size ray-traced textures read by depth
    float4 visibility = KKSU_LightVisibility(screenUV);
#if defined(KKSU_ROOM_BLEND)
    float occlusion = 1.0;
#else
    float occlusion = RoomOcclusion(screenUV);
#endif
    float contact = lerp(1.0, occlusion, saturate(_KKSU_RoomAO.y));

    UnityIndirect none;
    none.diffuse = 0;
    none.specular = 0;
    float3 color = float3(0.0, 0.0, 0.0);
    float3 coatColor = float3(0.0, 0.0, 0.0);
    float sheen = _KKSU_Unified.x > 0.5 ? saturate(_KKSU_Sheen.x) : 0.0;
    float3 sheenColor = sqrt(saturate(albedo)) * sheen; // the fibres' own colour, lighter
    float3 sheenLight = float3(0.0, 0.0, 0.0);
    float coatAlpha = max((1.0 - _KKSU_Coat.y) * (1.0 - _KKSU_Coat.y), 0.002);
    int count = (int)_KKSU_LightParams.x;
    [loop]
    for (int k = 0; k < 8; k++)
    {
        // 0.9.48: lights 4 - 7 come with the ray-traced indirect light (their own shadow rays), not here
        if (k >= count || (k >= 4 && _KKSU_Unified.x > 0.5))
            break;
        float3 toLight;
        float3 c = KKSU_LightAt(k, i.worldPos, toLight);
        if (k == 0 && _KKSU_LightParams.y > 0.5)
            c *= _KKSU_LightParams.z;
        // 0.10.1: the sun mirrored up by a pool's rippled surface (its own way: not the sun's shadow here), the
        // ray-traced occlusion standing in for what blocks it in corners and under deep eaves
        if (_KKSU_Unified.x > 0.5 && _KKSU_LightPos[k].w < 1.5)
        {
            float3 toWater;
            float mirrored = KKSU_WaterMirrored(i.worldPos, toLight, toWater);
            if (mirrored > 0.0)
            {
                color += MnmLight(mnm, diffColor, specColor, oneMinusReflectivity, metalGloss.y, view, toWater, c * mirrored * occlusion);
            }
        }
        if (k < 4)
            c *= visibility[k];
        if (max(c.r, max(c.g, c.b)) <= 0.0)
            continue;
        UnityLight light;
        light.color = c * contact;
        light.dir = toLight;
        light.ndotl = saturate(dot(n, toLight));
        color += MnmLight(mnm, diffColor, specColor, oneMinusReflectivity, metalGloss.y, view, toLight, light.color);
        // 0.10.4: a thin sheet that scatters what it lets through (paper doors, canvas, grass and petals: 0 < passes
        // <= 0.4; clear glass passes light straight on, lamp glass glows by its own emission): a light behind it
        // shows on this side, spread. The rays' visibility already holds the sheet's share (the shadow ray from this
        // side crosses it)
        if (passes > 0.0 && passes <= 0.4 && k < 4)
            color += diffColor * c * contact * saturate(-dot(n, toLight));
        if (coat > 0.0)
            coatColor += light.color * CoatSpecular(nCoat, view, toLight, coatAlpha);
        if (sheen > 0.0)
            sheenLight += light.color * SheenSpecular(n, view, toLight, max(_KKSU_Sheen.y, 0.05));
    }

    // 0.10.29: lights 4 - 15, direct (the bridge's ManyLightRayGen: their light and shadows per texel), drawn as one
    // more light from where their light mostly comes from: the diffuse by the normal map's n.l, the GGX highlight
    // the highlight only as far as the light comes from that one direction (one lamp beside the wall: all of it;
    // a dozen round the room: next to none, their mean direction's highlight would be grain on the floor; 0.10.53:
    // widened by the light's spread instead, below)
    float3 manyDir;
    float manyFacing, manySingle;
    float3 many = KKSU_ManyLightD(screenUV, manyDir, manyFacing, manySingle);
    float3 manyDrawn = float3(0.0, 0.0, 0.0), manySpecular = float3(0.0, 0.0, 0.0); // debug views 18, 19
    if (max(many.r, max(many.g, many.b)) > 0.0)
    {
        UnityLight manyLight;
        manyLight.dir = manyDir;
        manyLight.ndotl = saturate(dot(n, manyDir));
        manyLight.color = many * contact / max(manyFacing, 0.33);
        manyDrawn = MnmLight(mnm, diffColor, float3(0.0, 0.0, 0.0), 1.0, metalGloss.y, view, manyDir, manyLight.color);
        // 0.10.53: the highlight of light that arrives from a spread of directions (a 2 m sunlit shoji, lamps round
        // the room): GGX with its roughness widened by the light's own spread. The light as a von Mises-Fisher lobe
        // round its mean direction, fitted to how much of it comes from that direction (r = 'single': kappa =
        // r (3 - r^2) / (1 - r^2), Banerjee, Dhillon, Ghosh, Sra 2005); GGX's distribution near its peak a spherical
        // Gaussian of sharpness 4 / alpha^2 over the half vector (its curvature there), where the light's lobe is
        // 4 kappa sharp (the half vector turns half as far as the light): the two convolved, alpha'^2 = alpha^2 +
        // 1 / kappa (the energy stays: the wider lobe is lower). A small disc of angular radius t: alpha' = t / 2,
        // as Karis 2013's widening for sphere lights in the same limit. One lamp: unchanged;
        // lamps all round: a broad, faint sheen. 0.10.29 - 0.10.52 scaled the highlight by r^4: a shoji and a
        // lamp-lit wall seen from two sides lost nearly all of it (the noon room's beam facing down at the shoji,
        // seen at a grazing angle, came out 1.4 stops darker than the reference path tracer's)
        float spreadR = saturate(manySingle);
        float kappa = spreadR * (3.0 - spreadR * spreadR) / max(1.0 - spreadR * spreadR, 1e-4);
        float alphaMany = (1.0 - metalGloss.y) * (1.0 - metalGloss.y);
        float alphaWide = sqrt(alphaMany * alphaMany + 1.0 / max(kappa, 1e-4));
        float smoothWide = saturate(1.0 - sqrt(alphaWide));
        manySpecular = MnmLight(mnm, float3(0.0, 0.0, 0.0), specColor, oneMinusReflectivity, smoothWide, view, manyDir, manyLight.color);
        manyDrawn += manySpecular;
        color += manyDrawn;
    }

    // the bounce light (the only indirect light), darkened by the material's own occlusion and the ray-traced one
    float turn, turnR;
    float perceptualRough = 1.0 - metalGloss.y;
    float3 rDominant = KKSU_DominantReflection(n, MnmReflect(mnm, view), perceptualRough * perceptualRough);
    float3 indirect = RoomIndirect(screenUV, mnm, rDominant, turn, turnR) * _KKSU_Unified.z * occlusionMap * lerp(1.0, occlusion, saturate(_KKSU_RoomAO.x));
    UnityLight dark;
    dark.color = 0;
    dark.dir = n;
    dark.ndotl = 0;
    UnityIndirect gi;
    gi.diffuse = indirect;
    // 0.9.1: what the surface mirrors: the ray-traced reflection (its roughness drawn by the rays), else the light
    // around, as a rough surface would mirror it
#if defined(KKSU_ROOM_BLEND)
    float4 reflection = float4(0.0, 0.0, 0.0, 0.0); // none traced for it: the light around, below
#else
    float4 reflection = RoomReflection(screenUV);
#endif
    // 0.9.41: the traced reflection only on surfaces smooth enough for it (a neighbouring smooth surface's texel
    // must not lend its mirror image to a rough one); 0.10.0: with a coat, the coat's (the rays trace at its smoothness)
    // 0.10.17: eased over 0.1 below the threshold (the smoothness now varies across a surface: a hard cut spotted it)
    reflection.a *= smoothstep(_KKSU_ReflLeast - 0.1, _KKSU_ReflLeast, coat > 0.0 ? _KKSU_Coat.y : metalGloss.y);
    // 0.9.61: where no traced reflection reaches, the light around the reflection's dominant direction
    float3 aroundR = indirect * (turnR / max(turn, 1e-4));
    // 0.10.0: under a coat the base's rough reflection is the light around; the traced one is the coat's
    gi.specular = coat > 0.0 ? aroundR : lerp(aroundR, reflection.rgb, reflection.a);
    // 0.10.45: what it mirrors weighted by the split-sum GGX terms (EnvAB: F0 A + B, Karis' fit of GGX with Schlick
    // Fresnel and Smith masking, as the reference path tracer reflects), not BRDF1's lerp towards a grazing term
    // (smoothness + reflectivity) under its surface reduction: a rough surface seen at a grazing angle mirrored
    // about twice what GGX does (the lobby's floor, smoothness 0.25, far off: 0.09 against 0.05; the hybrid's far
    // floor 0.43 stops brighter than the reference's, its near floor 0.30). The diffuse part is BRDF1's
    float2 envAB = EnvAB(1.0 - metalGloss.y, saturate(dot(n, view)));
    // 2026-11-17: on the microsurface the eye meets the tilted facet directly (lambdaP) or in the tangent facet
    if (mnm.on)
        envAB = mnm.lambdaP * envAB + (1.0 - mnm.lambdaP) * EnvAB(1.0 - metalGloss.y, saturate(dot(n, mnm.viewT)));
    float3 envSpecular = gi.specular * (specColor * envAB.x + envAB.y);
#if defined(KKSU_ROOM_BLEND)
    envSpecular *= 1.0 - _KKSU_BlendMatte;
#endif
    color += diffColor * gi.diffuse + envSpecular;
    // 0.10.0: the light a rough metal's microfacets pass on among themselves (multiple scattering), which the
    // single-scattering GGX loses: rough metal came out dark and grey. Fdez-Aguera: x (1 + F0 (1 / Ess - 1)), Ess the
    // single-scattering albedo (the split-sum terms with F0 = 1). Metals only (a dielectric's F0 0.04 makes it nil)
    if (_KKSU_Unified.x > 0.5 && metalGloss.x > 0.5)
    {
        float2 ab = EnvAB(1.0 - metalGloss.y, saturate(dot(n, view)));
        float ess = max(ab.x + ab.y, 0.2);
        color *= 1.0 + specColor * (1.0 / ess - 1.0);
    }
    // 0.10.0: cloth's sheen: the lights' (above) and the light around at grazing angles (its directional albedo,
    // about 5 % head-on to 40 % at grazing for a mid roughness); what the sheen sends back the base does not
    if (sheen > 0.0)
    {
        float nvSheen = saturate(dot(n, view));
        float sheenAlbedo = 0.05 + 0.35 * pow(1.0 - nvSheen, 4.0);
        color = color * (1.0 - sheen * sheenAlbedo) + sheenColor * (sheenLight + indirect * sheenAlbedo);
    }
    if (coat > 0.0)
    {
        float nvCoat = saturate(dot(nCoat, view));
        float coatEnv = CoatEnv(1.0 - _KKSU_Coat.y, nvCoat);
        coatColor += lerp(aroundR, reflection.rgb, reflection.a) * coatEnv;
        // what the coat reflects does not reach the base
        float fv = 0.04 + 0.96 * pow(1.0 - nvCoat, 5.0);
        color = color * (1.0 - coat * fv) + coatColor * coat;
    }
    // 0.9.31: the glow as bright as set (lit windows, lamp shades: the lamps' light scattered out)
    color += emission * (_KKSU_GlowScale > 0.0 ? _KKSU_GlowScale : 1.0);
    color *= KKSU_UnifiedExposure();
    // 0.9.12: debug views (the render bot's diagnosis): the indirect light alone (as on white), the occlusion,
    // the first light's visibility
    if (_KKSU_RoomDebug.x > 0.5)
    {
        // 0.9.46: 4 what the surface mirrors (the traced reflection where it has one, weighted as drawn: the
        // specular part alone), 5 what it is (red metallic, green smoothness)
        if (_KKSU_RoomDebug.x > 3.5 && _KKSU_RoomDebug.x < 4.5)
        {
            return float4(envSpecular * KKSU_UnifiedExposure(), 1.0); // 0.10.45: as drawn above
        }
        // 0.9.64: 17 the visibility of lights 1, 2, 3 (red, green, blue)
        if (_KKSU_RoomDebug.x > 16.5 && _KKSU_RoomDebug.x < 17.5)
            return float4(visibility.yzw / KKSU_CameraExposure(), 1.0);
        // 0.9.60: 16 the directional indirect light's factor (grey 0.5 = 1)
        if (_KKSU_RoomDebug.x > 15.5 && _KKSU_RoomDebug.x < 16.5)
            return float4((0.5 * turn).xxx / KKSU_CameraExposure(), 1.0);
        // 0.10.53: 18 lights 4 - 15 and the glowing pieces as drawn here (diffuse and highlight), 19 their highlight
        if (_KKSU_RoomDebug.x > 17.5 && _KKSU_RoomDebug.x < 18.5)
            return float4(manyDrawn * KKSU_UnifiedExposure(), 1.0);
        if (_KKSU_RoomDebug.x > 18.5 && _KKSU_RoomDebug.x < 19.5)
            return float4(manySpecular * KKSU_UnifiedExposure(), 1.0);
        // 2026-11-12: 14 the diffuse colour (its texture through Koikatsu's colour mask), as the characters' view 14
        // (a studio bike red in the studio came out pink: its colour or its light?)
        if (_KKSU_RoomDebug.x > 13.5 && _KKSU_RoomDebug.x < 14.5)
            return float4(albedo / KKSU_CameraExposure(), 1.0);
        if (_KKSU_RoomDebug.x > 5.5)
        {
            float4 raw = RoomReflection(screenUV);
            return float4(raw.rgb * raw.a * KKSU_UnifiedExposure(), 1.0);
        }
        if (_KKSU_RoomDebug.x > 4.5)
            return float4(float3(metalGloss.x, metalGloss.y, 0.0) / KKSU_CameraExposure(), 1.0);
        float3 d = _KKSU_RoomDebug.x < 1.5 ? indirect : _KKSU_RoomDebug.x < 2.5 ? occlusion.xxx : visibility.xxx;
        return float4(d / KKSU_CameraExposure(), 1.0);
    }
#if defined(KKSU_ROOM_BLEND)
    return float4(RoomHighlights(color) * (_KKSU_BlendFade > 0.5 ? blendAlpha : 1.0), blendOut); // premultiplied
#else
    return float4(RoomHighlights(color), 1.0);
#endif
}
