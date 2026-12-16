#ifndef KKSU_INC
#define KKSU_INC
#include "KKSULights.cginc"
// KKS Unified (U2a): one set of lighting controls for every character material (skin, hair, clothes), set every frame
// by the KKS RT Bridge plugin (UnifiedShading.cs) as global shader values, tuned live from its config. When the plugin
// does not set them they are all 0 and _KKSU_Active is 0: every helper then returns what plain Vanilla Plus would.

float _KKSU_Active;         // 1 = the values below are set
float _KKSU_FaceNormal;     // 0..1: bend face normals towards the camera inside the face mask's G (KK's _FaceNormalG)
float _KKSU_FaceShadow;     // 0..1: keep cast shadows off the face inside the face mask's B (KK's _FaceShadowG)
float _KKSU_ShadowSkin;     // 0..1: how much of the cast (ray-traced) shadow skin shows
float _KKSU_ShadowHair;     // 0..1: same for hair
float _KKSU_ShadowClothes;  // 0..1: same for clothes and accessories
float _KKSU_NormalStrength; // normal map strength multiplier (1 = the card's own)
float _KKSU_Specular;       // specular multiplier
float _KKSU_Rim;            // rim light multiplier

// per material, set by the plugin on face materials only (0 elsewhere)
float _KKSU_IsFace;

// stage 2 (the skin line), per material: a rule's own surface for it (kksrt.surfaceForShading, MaterialHooks.ApplyOwnSurface):
// x 1 on, y smoothness, z F0, in place of its class's (the mouth's tongue and teeth); w how much of it a film of saliva covers
// (the rule's clearcoat: its own lobe, smoothness 0.85, water's F0); 0 elsewhere
float4 _KKSU_Surface;
// stage 2 (the skin line, 2026-11-12), with it: x the drawn colour's scale to the material's measured reflectance (rule packs
// kksrt.reflectanceScale: the teeth's enamel); 0 when the plugin never set it (taken as 1)
float4 _KKSU_SurfaceColour;

// 0.10.59 (stage 2, clothes), per material: the cloth's fibre sheen from the rule packs (sheenColor, sheenRoughness, as the
// map's fabrics; MaterialHooks.ApplyOwnSurface): x its weight, y its roughness; 0 = none (KKSUCloth.cginc)
float4 _KKSU_Sheen;

// 2026-11-11 the realistic style, per material: the measured albedo range of what it is made of (the rule packs' kksrt.albedoMin /
// albedoMax by class, MaterialHooks.ApplyOwnSurface: cloth 0.03 - 0.8, hair 0.02 - 0.6, leather 0.03 - 0.4): x min, y max
// (linear luminance), w 1 given
float4 _KKSU_Measured;

// the realistic style: a card's colour as a real material of its range reflects. The cards paint white as 1.0 - brighter than
// any cloth (white cotton, paper, white paint about 0.8, measured) - and black as 0; under real light the one glowed and the
// other was a hole. The luminance eased into the range from three quarters of its top (the drawn colours below that as they
// are) and lifted to its bottom; the hue and chroma kept
float3 KKSU_MeasuredAlbedo(float3 albedo, float2 range)
{
    float l = dot(albedo, float3(0.2126, 0.7152, 0.0722));
    float top = max(range.y, 1e-3), knee = 0.75 * top;
    float eased = l <= knee ? l : knee + (top - knee) * (1.0 - exp(-(l - knee) / (top - knee)));
    eased = sqrt(eased * eased + range.x * range.x); // the bottom approached smoothly (the mid-tones next to unchanged)
    return l > 1e-4 ? albedo * (eased / l) : range.x.xxx;
}

// 0.10.66: 1 = hair with its fibres' direction mirrors the light around along its fibres (KKSU_ShadePhysical)
float _KKSU_HairEnvFibre;
float _KKSU_SpecAA; // 0.10.72: KKSU_SpecularAA on (RtBridgePlugin: Highlights filtered over the pixel)

// 0.10.75 (stage 2, clothes): sheer fabric (KKSU_CLASS_SHEER with KKSUSurface.sheerOpen): of the light that reaches this
// surface, the share that gets through the yarn to the skin beneath, set by KKSU_ShadePhysical for the sheer shader's
// blend (MainItemAlphaPlus); 1 elsewhere
static float kksuSheerThrough = 1.0;
float _KKSU_SheerIn; // 0.10.75: 1 = that on (RtBridgePlugin: Light through sheer cloth to the skin)

// 0.9.10: the ray-traced reflections (the bridge's, as the room reads them): rgb, a = how much of it there is
Texture2D _KKSU_RTReflection;
float4 _KKSU_RTReflectionSize;

float4 KKSU_RTReflection(float2 uv)
{
    if (_KKSU_RTReflectionSize.z < 0.5 || _KKSU_RTReflectionSize.x < 1.0)
        return float4(0.0, 0.0, 0.0, 0.0);
    int2 last = int2(_KKSU_RTReflectionSize.xy) - 1;
    int2 b;
    float4 wd = KKSU_HalfSizeWeights(uv, _KKSU_RTReflectionSize.xy, b); // 0.9.59: by depth too (rims)
    float4 a00 = _KKSU_RTReflection.Load(int3(clamp(b, int2(0, 0), last), 0));
    float4 a10 = _KKSU_RTReflection.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0));
    float4 a01 = _KKSU_RTReflection.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0));
    float4 a11 = _KKSU_RTReflection.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0));
    float w00 = wd.x * a00.a, w10 = wd.y * a10.a;
    float w01 = wd.z * a01.a, w11 = wd.w * a11.a;
    float total = w00 + w10 + w01 + w11;
    if (total < 1e-3)
        return float4(0.0, 0.0, 0.0, 0.0);
    return float4(max((a00.rgb * w00 + a10.rgb * w10 + a01.rgb * w01 + a11.rgb * w11) / total, 0.0), saturate(total * 1.5));
}

float KKSU_Or(float value, float fallback)
{
    return _KKSU_Active > 0.5 ? value : fallback;
}

// a shadow term (1 lit, 0 in shadow) with only `strength` of its darkening kept
float KKSU_CastShadow(float attenuation, float strength)
{
    return _KKSU_Active > 0.5 ? lerp(1.0, attenuation, saturate(strength)) : attenuation;
}

// ---------------------------------------------------------------------------------------------------------------------
// U2b: style slots. _KKSU_Style picks the lighting model every family uses; 0 = Vanilla Plus as forked (Koikatsu's own
// look), 1 = modern anime (KKSU_ShadeAnime below). A new style = a new number, a new function, a branch in the three
// fragment shaders (KKSU_UseStyle) and a preset in the plugin; nothing else changes.
float _KKSU_Style;

bool KKSU_UseStyle(float style)
{
    return _KKSU_Active > 0.5 && abs(_KKSU_Style - style) < 0.5;
}

// Material class slots: the plugin tags every material it switches (_KKSU_Class) and sends one row of parameters per
// class (set from the active preset). Up to 8 classes; free rows can take new ones without touching the shaders.
#define KKSU_CLASS_CLOTH   0
#define KKSU_CLASS_SKIN    1
#define KKSU_CLASS_FACE    2
#define KKSU_CLASS_HAIR    3
#define KKSU_CLASS_LEATHER 4
#define KKSU_CLASS_METAL   5
#define KKSU_CLASS_GEM     6
#define KKSU_CLASS_SHEER   7
// x terminator position on half-Lambert (N.L * 0.5 + 0.5): 0.5 = where the geometry turns from the light (N.L = 0), lower =
// more of the surface lit (the panel shows it as an offset from 0.5); y terminator softness; z shadow-side brightness;
// w cast shadow strength
float4 _KKSU_ClassA[8];
float4 _KKSU_ClassB[8]; // x highlight strength, y highlight tightness (exponent), z rim strength, w rim width (fresnel exponent)
float4 _KKSU_ClassC[8]; // rgb shadow-side tint, w shadow-side saturation boost
float4 _KKSU_ClassD[8]; // 0.5.2: x lit-side gradient (0 = the whole lit side at full light, 0.3 = it falls to 0.7 at the
                        // terminator, as Koikatsu's ramp does), yzw free slots
float _KKSU_Class;      // per material

// 0.5.2, per preset: x exposure (1 = Koikatsu's own light), y highlight knee: above it the brightest channel rolls off
// towards 1 instead of clipping to flat white (>= 1 = off), zw free
float4 _KKSU_Tone;

// 0.5.2, per face material: where the head faces (world), w = 1 once the plugin has measured it. Face normals bend
// towards it, not towards the camera: the face's light no longer moves when the camera does.
float4 _KKSU_HeadForward;
float4 _KKSU_HeadCenter; // 2026-11-11: the head's centre (w 1 when known): faces flattened towards the head as a ball

// 0.5.4, per material: 1 on materials the plugin translated from a PBR shader (Az/Standard*); _KKSU_Tint is their _Color,
// which Unity Standard multiplies into the albedo everywhere (Koikatsu only through the colour mask)
float _KKSU_Pbr;
float4 _KKSU_Tint;
// 0.9.46, per PBR material: the card's own metallic (-1: per texel from _KKSU_MetalMap, Standard's _MetallicGlossMap: red
// metallic, alpha smoothness x _KKSU_GlossScale) and smoothness
float4 _KKSU_RoomAO; // 0.9.49: the room's occlusion strengths (x light around, y contact), for the characters too
float _KKSU_PbrMetal;
float _KKSU_PbrSmooth;
float _KKSU_GlossScale;
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
Texture2D _KKSU_MetalMap;
#endif
float4 _KKSU_MetalMap_TexelSize;

// 0.6.3: strength of the eye catchlight that follows the key light (EyePlus), 0 = none
float _KKSU_EyeGlint;
// 2026-12-12 (the eyes took no part in the unified shading): the eyes and the layers over the face on the face's own scale
// ([Skin] Eyes lit as the face, managed/SkinScattering.cs): the skin's reflectance in the style in use, 0 off. The card draws the
// eye white, the iris, the lines and the skin as colours of one picture; with the skin alone scaled down to a reflectance (0.5 - 0.9)
// the eyes stood out of the face, the more the darker the light. Above 0 an iris's emission is a drawn colour too (EyePlus.shader)
float _KKSU_EyesAsFace;

// Ambient: a sky / ground hemisphere until the bridge provides ray-traced light. RT input slots (screen space, written by
// the bridge): occlusion (r) and indirect light (rgb); each is only read when its flag is 1.
float4 _KKSU_AmbientSky;    // rgb, a = strength
float4 _KKSU_AmbientGround; // rgb
float _KKSU_RTAOOn, _KKSU_RTIndirectOn;
// 0.6.0: the occlusion texture's size (xy texels); it covers the screen as Unity's shadow mask does (half its size)
float4 _KKSU_RTAOSize;
// 0.6.0, per preset: how much of the ray-traced occlusion darkens x the shadow side (light from the room), y the lit side
float4 _KKSU_AO;
// read per pixel with Load: no sampler (Vanilla Plus already uses nearly all 16 sampler slots of a D3D11 pixel shader)
Texture2D _KKSU_RTAO;
Texture2D _KKSU_RTIndirect;
// 0.7.0: the ray-traced indirect light (rgb, laid out as the occlusion) and its size; _KKSU_GI x how far it replaces
// Koikatsu's flat ambient (0 not, 1 fully, more exaggerates), y the light that counts as neutral (open air: the look stays
// Koikatsu's), z 1 in gamma colour space (the rays work in linear light, the shaders here in gamma)
float4 _KKSU_RTIndirectSize;
float4 _KKSU_GI;

struct KKSUSurface
{
    float3 albedo;      // the material's colour after Koikatsu's colour masks and overlays
    float3 normal;      // world normal, normal-mapped
    float3 normalSmooth; // stage 2 (skin): the mesh's own normal, without the normal maps (0: not given)
    float3 viewDir;
    float3 lightDir;    // towards the key light
    float3 lightColor;  // _LightColor0
    float3 ambientLight; // 0.7.0: the part of lightColor that is Koikatsu's flat ambient (_CustomAmbient), 0 if unknown
    float3 worldPos;    // 0.8.0: where the surface is (the room's lights reach it by distance)
    float castShadow;   // the key light's screen-space mask (ray-traced shadows), 1 lit
    float drawnShadow;  // the card's hand-drawn shadow areas, 1 none
    // 2026-11-11: the part of drawnShadow that is no drawing but geometry the shader works out (hair's strands occluding one
    // another, KKSUHairStrands.cginc): the realistic style takes the drawing out and keeps this; 1 none
    float geomShadow;
    float specMask;     // where highlights may appear (the material's own specular strength and maps)
    float rimMask;
    float gloss;        // an extra highlight the material draws itself (hair gloss band), 0..1
    float3 glossColor;
    float lines;        // multiplier from Koikatsu's drawn lines, 1 none
    float faceMaskG;    // faces: Koikatsu's face mask (G: flatten, B: keep cast shadows off), 0 elsewhere
    float faceMaskB;
    float2 screenPixel; // SV_Position.xy: the pixel, for the RT inputs
    float2 screenUV;    // 0.6.0: where Unity reads the screen-space shadow mask (0..1); the occlusion lines up with it
    float screenUVValid;
    // 0.9.45: metal here (0..1: a metal has no diffuse colour, it mirrors what is around it in its own colour), and
    // Koikatsu's "KK metal" mask (the line mask's red: the cards use it for satin, latex and lacquer sheen, a glossy
    // dielectric, not chrome), with how smooth either is
    float metal;
    float sheen;
    float metalSmooth;
    // stage 2 (the skin line): where on the skin, from Koikatsu's own masks (KKPSkinFrag.cginc): x nails, y lips, z nipples and
    // areolae, w liquid on it; 0 elsewhere and on everything that is not skin
    float4 skinRegion;
    // stage 2: the face's T-zone (forehead, nose, chin: oilier, a sharper highlight; KKSUSkin.cginc), on the body the palms
    // and soles; 0 elsewhere
    float4 skinArea; // x the surface film: sebum -1..1, 2 mucus (mucosa); y vellus 0..2, z pore chance, w pore radius (cells): KKSU_SkinArea
    // stage 2: the pores' tilt of the normal for the highlight (world space, KKSU_SkinPoreOffset); 0 when off
    float3 skinPore;
    // stage 2: how much of the light around a pore's cavity leaves its floor (1 outside pores; KKSU_SkinPoreOffset)
    float skinCavity;
    // stage 2 (2026-11-11): the water film's own levelled surface over the lips and mucosa (world space, KKPNormals.cginc
    // KKSU_FilmNormal): its lobe's normal where mucus or saliva covers; 0 when not given (the highlight's normal then)
    float3 skinFilmNormal;
    float skinOil; // stage 2 (2026-11-11): how much of the skin here an applied oil covers (KKPNormals.cginc KKSU_AppliedOil)
    // stage 2 (2026-11-12): the sweat's beads here (KKPNormals.cginc KKSU_SweatBeads): x how much of the skin they cover (a bead's
    // own pixels 1, its edge between; where they are under a few pixels wide, their mean share), y how much of that is resolved
    // (1: the bead's own surface is in skinFilmNormal; 0: beads finer than the pixel, their caps' spread of normals a broad lobe)
    float2 skinBead;
    // stage 2 (2026-11-12, docs/skin/私处与乳房.md 2.18): how much of the mucosa's relief under its film is finer than the pixel
    // (KKPNormals.cginc KKSU_MucosaRelief): its folds then a spread of the film's normals - a broader lobe (KKSU_SkinFilm); 0 elsewhere
    float skinFilmSpread;
    // 2026-11-11, the realistic style: the skin's oily film as droplets (KKSUSkin.cginc KKSU_SkinDroplets): x how much of the skin
    // here they cover, y their lobe's alpha squared, z the glint (the droplets the pixel holds against the mean), w 1 set; and
    // the tilt a droplet's dome gives the film's normal here (world, in the skin's plane)
    float4 skinDrop;
    float3 skinDropTilt;
    // stage 2 (2026-11-11, anime-plus): the tint on the light around (the shade) on skin - the card's own drawn shade colour,
    // its luminance taken out ([Skin] Drawn shade colour, KKPSkinFrag.cginc); 1 when not given (physical)
    float3 skinShadeTint;
    // stage 2: a superficial vein under the body's skin (KKSU_SkinVeinAt): x its strength, y its depth (mm); 0 when off
    float2 skinVein;
    // stage 2: the card's gloss sliders as the skin material holds them (KKSU_SkinSmoothness): body x the skin's
    // (_SpecularPower: skinGlossPower, raised towards 1 by the sweat of an H scene, skinTuyaRate), y the nails'
    // (_SpecularPowerNail), z the nipples' (_nip_specular); face x the cheeks' (_SpecularPower), y the lips' (_SpecularPowerNail);
    // w 1 where the skin shader set them
    float4 skinGloss;
    // 0.10.58 (stage 2, hair): the fibres' direction on a hair card (world, along the strands); 0 when not hair
    float3 hairTangent;
    // 0.10.75 (stage 2, clothes): sheer fabric's open share seen head-on (1 - its alpha there); 0 when not sheer
    float sheerOpen;
    // 0.10.76 (stage 2, hair): the strands in depth (Hair/KKSUHairStrands.cginc): where the view meets each layer of
    // locks (across) and each layer's share of what is seen; across the fibres (signed; 0 when off); the mesh normal
    float4 hairSlabX;
    float4 hairSlabW;
    float3 hairAcross;
    float3 hairGeomN;
    float hairFineFw; // 0.10.79: how much the fine strands' coordinate changes across a pixel (their gaps' anti-aliasing)
    // cloth-wet (stage 2, the main line): a liquid film over a surface other than skin, for the film lobe (x how much of it it
    // covers, y the film's smoothness): KKSUClothWet.cginc
    float2 liquidFilm;
};

// 0.9.46: a PBR card's metal and smoothness at uv (its main texture's): a metal mirrors in its own colour as the card
// set it (no brightening: a PBR albedo is a real reflectance), a smooth dielectric gets a sheen
void KKSU_ApplyPbrMetal(inout KKSUSurface s, float2 uv)
{
    if (_KKSU_Pbr < 0.5)
        return;
    float metal = _KKSU_PbrMetal;
    float smooth = _KKSU_PbrSmooth;
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (_KKSU_PbrMetal < 0.0 && _KKSU_MetalMap_TexelSize.z > 0.5)
    {
        int2 t = int2(frac(uv) * _KKSU_MetalMap_TexelSize.zw);
        float4 m = _KKSU_MetalMap.Load(int3(t, 0));
        metal = m.r;
        smooth = m.a * (_KKSU_GlossScale > 0.0 ? _KKSU_GlossScale : 1.0);
    }
#endif
    metal = saturate(metal);
    s.metal = max(s.metal, metal);
    s.sheen = max(s.sheen, (1.0 - metal) * saturate((smooth - 0.4) / 0.3));
    s.metalSmooth = saturate(smooth);
}

KKSUSurface KKSU_NewSurface()
{
    KKSUSurface s;
    s.albedo = 0;
    s.normal = float3(0, 1, 0);
    s.viewDir = float3(0, 0, 1);
    s.lightDir = float3(0, 1, 0);
    s.lightColor = 1;
    s.ambientLight = 0;
    s.worldPos = 0;
    s.castShadow = 1;
    s.drawnShadow = 1;
    s.geomShadow = 1;
    s.specMask = 0;
    s.rimMask = 1;
    s.gloss = 0;
    s.glossColor = 0;
    s.lines = 1;
    s.faceMaskG = 0;
    s.faceMaskB = 0;
    s.screenPixel = 0;
    s.screenUV = 0;
    s.screenUVValid = 0;
    s.metal = 0;
    s.sheen = 0;
    s.metalSmooth = 0.8;
    s.skinRegion = float4(0.0, 0.0, 0.0, 0.0);
    s.skinArea = float4(0.0, 1.0, 0.0, 0.0);
    s.skinPore = float3(0.0, 0.0, 0.0);
    s.skinCavity = 1.0;
    s.skinFilmNormal = float3(0.0, 0.0, 0.0);
    s.skinOil = 0.0;
    s.skinBead = float2(0.0, 0.0);
    s.skinFilmSpread = 0.0;
    s.skinDrop = float4(0.0, 0.0, 1.0, 0.0);
    s.skinDropTilt = float3(0.0, 0.0, 0.0);
    s.skinShadeTint = float3(1.0, 1.0, 1.0);
    s.skinVein = float2(0.0, 0.0);
    s.skinGloss = float4(0.0, 0.0, 0.0, 0.0);
    s.normalSmooth = float3(0.0, 0.0, 0.0);
    s.hairTangent = float3(0.0, 0.0, 0.0);
    s.sheerOpen = 0.0;
    s.hairSlabX = float4(0.0, 0.0, 0.0, 0.0);
    s.hairSlabW = float4(1.0, 0.0, 0.0, 0.0);
    s.hairAcross = float3(0.0, 0.0, 0.0);
    s.hairGeomN = float3(0.0, 1.0, 0.0);
    s.hairFineFw = 1.0;
    s.liquidFilm = float2(0.0, 0.85);
    return s;
}

// 0.6.0: the ray-traced occlusion here (1 open, 0 enclosed), bilinear from its four nearest texels (Load: no sampler
// slot left), 1 while there is none
float KKSU_SampleAO(KKSUSurface s)
{
    if (_KKSU_RTAOOn < 0.5 || s.screenUVValid < 0.5 || _KKSU_RTAOSize.x < 1.0)
        return 1.0;
    int2 last = int2(_KKSU_RTAOSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(s.screenUV, _KKSU_RTAOSize.xy, b); // 0.9.59: by depth too
    float a00 = _KKSU_RTAO.Load(int3(clamp(b, int2(0, 0), last), 0)).r;
    float a10 = _KKSU_RTAO.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).r;
    float a01 = _KKSU_RTAO.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).r;
    float a11 = _KKSU_RTAO.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).r;
    return dot(w, float4(a00, a10, a01, a11));
}

// 0.7.0: screen position (0..1, as Unity reads the screen-space shadow mask) of a world position, for shaders without
// shadow coordinates (the eyes)
float2 KKSU_ScreenUVOf(float3 posWS)
{
    float4 clip = mul(UNITY_MATRIX_VP, float4(posWS, 1.0));
    float2 uv = clip.xy / max(abs(clip.w), 1e-5);
    uv.y *= _ProjectionParams.x;
    return uv * 0.5 + 0.5;
}

// 0.9.1: under unified lighting, the characters' key light of the scene (one of the list, _KKSU_CharaKey) at a point: its
// light (Koikatsu's x 0.6) times its ray-traced visibility there, and the direction towards it; returns 0 when Koikatsu's
// own light applies, 1 otherwise
float KKSU_SceneKey(float3 position, out float3 light, out float3 toLight)
{
    light = float3(0.0, 0.0, 0.0);
    toLight = float3(0.0, 1.0, 0.0);
    if (_KKSU_Unified.x < 0.5 || _KKSU_CharaKey < 0.5)
        return 0.0;
    float k = floor(_KKSU_CharaKey - 0.5);
    light = KKSU_LightAt((int)k, position, toLight) * 0.600000024;
    float4 pick = float4(k == 0.0 ? 1.0 : 0.0, k == 1.0 ? 1.0 : 0.0, k == 2.0 ? 1.0 : 0.0, k == 3.0 ? 1.0 : 0.0);
    float4 v = KKSU_SurfaceVisibility(KKSU_ScreenUVOf(position), position);
    light *= k < 4.0 ? dot(v, pick) : 1.0;
    return 1.0;
}

// 0.7.0: how the ray-traced indirect light here scales Koikatsu's flat ambient, per channel: 1 in open air (or with no
// indirect light), lower in enclosed and dark places, tinted near coloured walls. Bilinear from the four nearest texels.
float3 KKSU_IndirectScale(float2 uv, float valid)
{
    if (_KKSU_RTIndirectOn < 0.5 || valid < 0.5 || _KKSU_RTIndirectSize.x < 1.0 || _KKSU_GI.x <= 0.0)
        return 1.0;
    int2 last = int2(_KKSU_RTIndirectSize.xy) - 1;
    float2 p = saturate(uv) * _KKSU_RTIndirectSize.xy - 0.5;
    int2 b = int2(floor(p));
    float2 f = p - float2(b);
    float3 a00 = _KKSU_RTIndirect.Load(int3(clamp(b, int2(0, 0), last), 0)).rgb;
    float3 a10 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).rgb;
    float3 a01 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).rgb;
    float3 a11 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).rgb;
    float3 indirect = max(lerp(lerp(a00, a10, f.x), lerp(a01, a11, f.x), f.y), 0.0);
    float3 ratio = indirect / max(_KKSU_GI.y, 0.01);
    if (_KKSU_GI.z > 0.5)
        ratio = pow(ratio, 1.0 / 2.2);
    return clamp(lerp(1.0, ratio, _KKSU_GI.x), 0.1, 3.0);
}

// 0.8.0: the ray-traced indirect light here (rgb), bilinear from the four nearest texels; 0 while there is none
float3 KKSU_SampleIndirect(float2 uv, float valid)
{
    if (_KKSU_RTIndirectOn < 0.5 || valid < 0.5 || _KKSU_RTIndirectSize.x < 1.0)
        return float3(0.0, 0.0, 0.0);
    int2 last = int2(_KKSU_RTIndirectSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTIndirectSize.xy, b); // 0.9.59: by depth too (outlines took the wall's light)
    float3 a00 = _KKSU_RTIndirect.Load(int3(clamp(b, int2(0, 0), last), 0)).rgb;
    float3 a10 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).rgb;
    float3 a01 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).rgb;
    float3 a11 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).rgb;
    // 0.10.29: and lights 4 - 15, direct (before: inside the indirect light)
    float3 manyDir;
    float manyFacing;
    return max(a00 * w.x + a10 * w.y + a01 * w.z + a11 * w.w, 0.0) + KKSU_ManyLight(uv, manyDir, manyFacing);
}

// 0.9.60: as KKSU_SampleIndirect, for a surface's own normal n (directional indirect light, KKSU_IndirectTurn); 0.9.61:
// and in aroundR the light around a rough reflection's dominant direction r (what such a surface mirrors where no traced
// reflection reaches it: sky-coloured from above, ground-coloured from below, not the light its normal gets)
// 2026-11-11: and the light around two more directions (r1, r2: the skin's other reflection lobes), from the same loads
float3 KKSU_SampleIndirectN3(float2 uv, float valid, float3 n, float3 r, float3 r1, float3 r2, out float3 aroundR, out float3 around1,
                             out float3 around2)
{
    aroundR = float3(0.0, 0.0, 0.0);
    around1 = float3(0.0, 0.0, 0.0);
    around2 = float3(0.0, 0.0, 0.0);
    if (_KKSU_RTIndirectOn < 0.5 || valid < 0.5 || _KKSU_RTIndirectSize.x < 1.0)
        return float3(0.0, 0.0, 0.0);
    int2 last = int2(_KKSU_RTIndirectSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTIndirectSize.xy, b);
    float3 a00 = _KKSU_RTIndirect.Load(int3(clamp(b, int2(0, 0), last), 0)).rgb;
    float3 a10 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).rgb;
    float3 a01 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).rgb;
    float3 a11 = _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).rgb;
    float3 light = max(a00 * w.x + a10 * w.y + a01 * w.z + a11 * w.w, 0.0);
    float4 d = KKSU_IndirectDirection(_KKSU_RTIndirect, b, last, w);
    float luma = KKSU_Luma(light);
    aroundR = light * KKSU_TurnFor(d, luma, r);
    around1 = light * KKSU_TurnFor(d, luma, r1);
    around2 = light * KKSU_TurnFor(d, luma, r2);
    return light * KKSU_TurnFor(d, luma, n) + KKSU_ManyLightN(uv, n); // 0.10.29: and lights 4 - 15, direct
}

float3 KKSU_SampleIndirectN(float2 uv, float valid, float3 n, float3 r, out float3 aroundR)
{
    float3 unused1, unused2;
    return KKSU_SampleIndirectN3(uv, valid, n, r, r, r, aroundR, unused1, unused2);
}

// 0.8.0: the part of a character's light that is not the key light. Unified lighting: the ray-traced indirect light itself
// (what the lights' light bounces off, no fixed ambient; Koikatsu's flat ambient only while the rays are not running);
// otherwise Koikatsu's flat ambient scaled by it (0.7.0)
float3 KKSU_AmbientFor(float2 uv, float valid, float3 kkAmbient)
{
    float3 ambient = kkAmbient;
    if (_KKSU_Unified.x > 0.5)
    {
        if (_KKSU_RTIndirectOn > 0.5 && valid > 0.5)
            ambient = KKSU_SampleIndirect(uv, valid) * _KKSU_GI.x;
    }
    else
        ambient = kkAmbient * KKSU_IndirectScale(uv, valid);
    return ambient;
}

// 0.10.64: the light around for a part shaded on its own (the eyes, the face's overlays) as the face takes it: for a
// normal (where the head faces) and with lights 4 - 15 turned to it (KKSU_SampleIndirectN), the light around a reflection's
// direction in aroundR. They took the plain average (KKSU_AmbientFor: every direction, and the glows' full light whichever
// way they faced): with the face turned from a lit shoji, the eye whites kept its light and shone against the face
float3 KKSU_AroundFor(float2 uv, float valid, float3 n, float3 r, out float3 aroundR)
{
    if (_KKSU_Unified.x > 0.5 && _KKSU_RTIndirectOn > 0.5 && valid > 0.5)
    {
        float3 light = KKSU_SampleIndirectN(uv, valid, n, r, aroundR) * _KKSU_GI.x;
        aroundR *= _KKSU_GI.x;
        return light;
    }
    float3 plain = KKSU_AmbientFor(uv, valid, float3(0.0, 0.0, 0.0));
    aroundR = plain;
    return plain;
}


// Bright colours roll off towards 1 above the preset's knee instead of clipping: pale skin in strong light keeps its
// shape and tint rather than turning into a flat white patch. Scaled by the brightest channel, so the hue stays.
// 0.9.12: measured after the camera's exposure (the picture's brightness), not before it
float3 KKSU_Highlights(float3 color)
{
    float knee = _KKSU_Tone.y;
    if (_KKSU_CameraTonemap > 0.5)
        return color;
    float e = KKSU_CameraExposure();
    float peak = max(color.r, max(color.g, color.b)) * e;
    if (knee >= 0.999 || peak <= knee)
        return color;
    float range = 1.0 - knee;
    float rolled = knee + range * (1.0 - exp(-(peak - knee) / range));
    return color * (rolled / peak);
}

// ---- 0.9.48: characters shaded as the room is (one shader for both, no minimum brightness, lit only by the
// scene's light field: in the shade the light bounced off what is around, glossy reflections, Fresnel, light under the
// skin and through thin parts; a character is not a photo set in space)

float _KKSU_PhysicalChara; // set by the plugin: 1 = KKSU_ShadePhysical under unified lighting
// release prep (2026-11-10, docs/release/发布计划.md §6): the realistic style, the physical one without what anime drawing puts
// in place of light: the face's normals as the mesh has them (not bent towards the view), no drawn shadows or drawn lines
// (the ray-traced occlusion and light around are that), no outlines, hair's light scattered many times through the lock,
// the iris seen through the cornea. Set by the plugin ([Unified lighting] Realistic characters) only with _KKSU_PhysicalChara
float _KKSU_Realistic;
float _KKSU_IrisDepth; // realistic: how deep the iris lies under the cornea, in the iris texture's coordinates

// 0.10.81: is this character drawn with KKSU_ShadePhysical. A shader that defines KKSU_STYLE_VARIANTS and declares
// "#pragma multi_compile _ KKSU_CHARA_PHYSICAL" gets one program per style: the plugin sets the global keyword
// KKSU_CHARA_PHYSICAL exactly when _KKSU_Unified.x and _KKSU_PhysicalChara are both on (RtBridgePlugin.SyncStyleKeyword).
// A program that held the physical, the anime and Koikatsu's own shading at once took fxc 67 s to compile (MainItemPlus,
// 10650 instructions; fxc's time grows faster than the program): the physical style alone 5 s, the anime alone 2.5 s, and
// fewer registers in the GPU's program too. Without KKSU_STYLE_VARIANTS: the runtime test, as before
// 2026-11-10: a third program, KKSU_CHARA_REALISTIC ("#pragma multi_compile _ KKSU_CHARA_PHYSICAL KKSU_CHARA_REALISTIC"):
// the physical style with KKSU_REALISTIC_CHARA true; the plugin sets one of the two keywords at a time (SyncStyleKeyword)
#if defined(KKSU_STYLE_VARIANTS)
#if defined(KKSU_CHARA_PHYSICAL) || defined(KKSU_CHARA_REALISTIC)
#define KKSU_PHYSICAL_CHARA true
#else
#define KKSU_PHYSICAL_CHARA false
#endif
#if defined(KKSU_CHARA_REALISTIC)
#define KKSU_REALISTIC_CHARA true
#else
#define KKSU_REALISTIC_CHARA false
#endif
#else
#define KKSU_PHYSICAL_CHARA (_KKSU_Unified.x > 0.5 && _KKSU_PhysicalChara > 0.5)
#define KKSU_REALISTIC_CHARA (KKSU_PHYSICAL_CHARA && _KKSU_Realistic > 0.5)
#endif

// 2026-11-13 (the photoreal shader as it stands, its intimate parts above all, is the base later work builds on): the photoreal style
// borrows the realistic program (KKSU_REALISTIC_CHARA) with its own camera, and its skin stays as it was then - with the
// skin and intimate lines' batches after realistic v1. The realistic style's return to v1's skin (2026-11-12:
// what belongs to the realistic line follows the realistic line's version) is the realistic style's alone: KKSU_REALISTIC_V1. _KKSU_Photoreal 1 in the photoreal style
// (RtBridgePlugin: PhotorealStyle)
float _KKSU_Photoreal;
#define KKSU_REALISTIC_V1 (KKSU_REALISTIC_CHARA && _KKSU_Photoreal < 0.5)

// what each class is to the light: its smoothness (cloth 0.3: cotton, wool; skin 0.45: its oil; hair 0.5; sheer 0.35;
// leather 0.6; metal 0.75; gems 0.9), as the plugin sends it to the rays
float KKSU_ClassSmoothness(int c)
{
    return c == KKSU_CLASS_CLOTH ? 0.3 : (c == KKSU_CLASS_SKIN || c == KKSU_CLASS_FACE) ? 0.45 : c == KKSU_CLASS_HAIR ? 0.5 :
           c == KKSU_CLASS_LEATHER ? 0.6 : c == KKSU_CLASS_METAL ? 0.75 : c == 6 ? 0.9 : 0.35;
}

// Unity's BRDF1 specular (GGX, Smith joint visibility, Schlick Fresnel), x pi as its lights are (the room's RoomStandard
// uses BRDF1_Unity_PBS: the same terms)
// 0.10.49: the split-sum environment BRDF of GGX with Schlick's Fresnel and Smith masking, as Karis' analytic fit
// ("Physically Based Shading on Mobile", 2014): the reflected light around is weighted by F0 A + B. perceptual: 1 - smoothness
float2 KKSU_EnvAB(float perceptual, float nv)
{
    const float4 c0 = float4(-1.0, -0.0275, -0.572, 0.022);
    const float4 c1 = float4(1.0, 0.0425, 1.04, -0.04);
    float4 r = perceptual * c0 + c1;
    float a004 = min(r.x * r.x, exp2(-9.28 * nv)) * r.x + r.y;
    return float2(-1.04, 1.04) * a004 + r.zw;
}

// 0.10.72: a highlight's roughness (alpha) widened by how much its normal turns within the pixel (Kaplanyan, Hill, Patney,
// Lefohn 2016, "Stable Specular Highlights"; Tokuyoshi, Kaplanyan 2019): a camera's pixel averages every facet it covers, the
// shader took one normal a pixel, and a fine normal map lit single pixels of a gold swimsuit and left the next dark (sparkle
// that the reflection's filters never saw: metal_grain3, 20261103_052726). The skin line's KKSU_SkinSpecularAA is the same for
// skin. Taken outside any loop (derivatives)
// 2026-12-12: sweat-wet skin's highlight on the millimetre's normal (SkinScattering.cs): x 1 on ([Skin] Sweat-wet skin levels its
// normal map), y the smoothness it starts from (full 0.05 above)
// 2026-12-16: z the anime styles' optional stylised gloss ([Skin] Stylised gloss): how many times more than real the skin's
// highlights and what it mirrors of the room are shown (0: as real)
float4 _KKSU_SkinGlossLevel;
float KKSU_SpecularAA(float3 nSpec, float alpha)
{
    if (_KKSU_SpecAA < 0.5)
        return alpha;
    float3 dx = ddx(nSpec), dy = ddy(nSpec);
    float variance = 0.25 * (dot(dx, dx) + dot(dy, dy));
    return sqrt(saturate(alpha * alpha + min(2.0 * variance, 0.18)));
}

float3 KKSU_SpecularGGX(float3 n, float3 v, float3 l, float roughness, float3 f0)
{
    float3 h = normalize(l + v);
    float nl = saturate(dot(n, l));
    float nv = max(saturate(dot(n, v)), 1e-4);
    float nh = saturate(dot(n, h));
    float lh = saturate(dot(l, h));
    float a = max(roughness, 0.002);
    float a2 = a * a;
    float d = nh * nh * (a2 - 1.0) + 1.0;
    float D = a2 / (UNITY_PI * d * d + 1e-7);
    float V = 0.5 / (nl * (nv * (1.0 - a) + a) + nv * (nl * (1.0 - a) + a) + 1e-5);
    float3 F = f0 + (1.0 - f0) * pow(1.0 - lh, 5.0);
    return max(D * V * UNITY_PI * nl, 0.0) * F;
}

// 0.10.58 (stage 2): light scattered by hair fibres (Marschner, Jensen, Cammarano, Worley, Hanrahan 2003, "Light
// Scattering from Human Hair Fibers": the reflection off the cuticle R, white; the light through the fibre TT, and back out
// after one inside reflection TRT, tinted by the hair's own colour; each lobe a Gaussian over the longitudinal half angle,
// shifted by the cuticle scales' tilt, times an azimuthal term), with the azimuthal and transmission approximations Karis
// gave for real time (SIGGRAPH 2016 course, "Physically Based Hair Shading in Unreal"; written from the talk). T: the
// fibres' direction, n: the card's normal (only to keep T in its plane), beta the R lobe's longitudinal width (rad).
// Returns the scattered light per unit of the light's colour, as KKSU_SpecularGGX (x pi, x the longitudinal cosine)
float KKSU_HairFresnel(float cosTheta)
{
    const float f0 = 0.0465; // the cuticle's index 1.55
    return f0 + (1.0 - f0) * pow(1.0 - saturate(cosTheta), 5.0);
}

float KKSU_HairGauss(float beta, float x)
{
    return exp(-0.5 * x * x / (beta * beta)) / (2.5066283 * beta);
}

// lockThrough (0.10.61): what of the light the TT lobe sends forward gets out of the lock this card stands for. A
// Koikatsu hair card is a lock of many fibres, not one: the light one fibre passes forward still has the rest of the
// lock to cross (the rays take the same share for each card they pass, HairTransmission). At one fibre's strength a
// sheet of blonde hair against a low sun shone at three times a sunlit white wall, flat white (renders\20261102_120353)
float3 KKSU_HairSpecular(float3 T, float3 n, float3 v, float3 l, float3 albedo, float beta, float lockThrough)
{
    T = T - n * dot(n, T);
    float tl = dot(T, T);
    if (tl < 1e-6)
        return float3(0.0, 0.0, 0.0);
    T *= rsqrt(tl);
    float sinI = clamp(dot(l, T), -1.0, 1.0), sinV = clamp(dot(v, T), -1.0, 1.0);
    float thetaI = asin(sinI), thetaV = asin(sinV);
    float thetaH = 0.5 * (thetaI + thetaV);
    float cosD = cos(0.5 * (thetaV - thetaI));
    float cosI = sqrt(saturate(1.0 - sinI * sinI));
    float3 lp = l - T * sinI, vp = v - T * sinV;
    float cosPhi = dot(lp, vp) * rsqrt(max(dot(lp, lp) * dot(vp, vp), 1e-8));
    float cosHalfPhi = sqrt(saturate(0.5 + 0.5 * cosPhi));
    // the cuticle's tilt (about 3 - 5 degrees in hair): R shifted towards the root by twice it, TT forward by half, TRT
    // towards the tip by three halves (Marschner's table)
    const float alphaR = -0.10, alphaTT = 0.05, alphaTRT = 0.15;
    // R: off the surface, white
    float3 s = (KKSU_HairGauss(beta, thetaH - alphaR) * 0.25 * cosHalfPhi *
                KKSU_HairFresnel(sqrt(saturate(0.5 + 0.5 * dot(l, v))))).xxx;
    // TT: through the fibre, forward (strong with the light behind the hair), coloured by two passes through it
    const float eta = 1.55;
    float etaP = sqrt(max(eta * eta - 1.0 + cosD * cosD, 1e-4)) / max(cosD, 1e-3); // Bravais' index for the inclined ray
    float a = 1.0 / etaP;
    float h = cosHalfPhi * (1.0 + a * (0.6 - 0.8 * cosPhi));
    float fTT = KKSU_HairFresnel(cosD * sqrt(saturate(1.0 - h * h)));
    float3 tTT = pow(max(albedo, 1e-3), 0.5 * sqrt(saturate(1.0 - h * h * a * a)) / max(cosD, 1e-3));
    s += KKSU_HairGauss(0.5 * beta, thetaH - alphaTT) * exp(-3.65 * cosPhi - 3.98) * (1.0 - fTT) * (1.0 - fTT) * tTT * lockThrough;
    // TRT: back out after one reflection inside, coloured, wider
    float fTRT = KKSU_HairFresnel(0.5 * cosD);
    float3 tTRT = pow(max(albedo, 1e-3), 0.8 / max(cosD, 1e-3));
    s += KKSU_HairGauss(2.0 * beta, thetaH - alphaTRT) * exp(17.0 * cosPhi - 16.78) * (1.0 - fTRT) * (1.0 - fTRT) * fTRT * tTRT;
    return max(s, 0.0) * UNITY_PI * cosI;
}

// realistic (2026-11-10): the light a lock of hair sends back after scattering many times between its fibres, after Karis
// 2016 ("Physically Based Hair Shading in Unreal", SIGGRAPH course): about the normal that faces the view across the fibre a
// cosine wrapped all round, a third of it Kajiya-Kay's sine of the light to the fibre, its hue deepened where the lock's own
// shade (lit: how much of the light reaches here, 1 in full light) leaves the light that went furthest through it. In the
// lights' convention (x pi, as KKSU_HairSpecular).
// 2026-11-11 (the realistic hair came out pale: black hair grey, blond hair white): the lock's colour is the card's colour as
// it is, not its square root. Karis's sqrt belongs to Unreal's hair base colour, the fibre's absorption colour its single
// scattering lobes are made of; a card's hair colour is what the lock looks like, its diffuse reflectance, as the light
// around takes it (diffColor x the light around in KKSU_ShadePhysical): black hair 0.03 had come out 0.17, blond lost its
// saturation. And the lobe holds Lambert's energy: over light from every direction its mean is Lambert's (a quarter of the
// sphere), so under an even light all round the lock shows its own colour from the lights as from the light around. The
// shape's mean over the sphere: the wrapped cosine 1/4, the sine of the angle to the fibre pi/4; a third of the latter 0.4268
float3 KKSU_HairScatter(float3 T, float3 v, float3 l, float3 albedo, float lit)
{
    float tl = dot(T, T);
    if (tl < 1e-6)
        return float3(0.0, 0.0, 0.0);
    T *= rsqrt(max(tl, 1e-6)); // max: where the tangent folds to 0 at compile time fxc warned of a division by zero
    float3 across = v - T * dot(v, T);
    across = dot(across, across) > 1e-6 ? normalize(across) : v;
    float wrapped = saturate((dot(across, l) + 1.0) * 0.25);
    float kajiya = sqrt(saturate(1.0 - dot(T, l) * dot(T, l)));
    float scatter = lerp(wrapped, kajiya, 0.33) * (0.25 / 0.4268);
    float3 colour = max(albedo, 1e-4);
    float luma = max(dot(colour, float3(0.2126, 0.7152, 0.0722)), 1e-4);
    float3 tint = pow(colour / luma, 1.0 - saturate(lit));
    return colour * scatter * tint;
}

// the normal KKSU_ShadePhysical shades with (stage 2: a function of its own, the skin's irradiance pre-pass takes the same)
// 2026-11-11 (black and ghost-grey faces in the studio): anime flattening that never darkens. A face's normals bent
// towards the head's front lose the face's relief to the light, as anime faces have none - and where the key light is not in
// front of the face (beside it, above a bowed head) they turn the whole face away from it: black, while the body and the mouth
// stayed lit. Bent only where that does not take the key light the face's own normal has (where it would, not bent).
float3 KKSU_FlattenFace(float3 n, float3 toward, float amount, float3 worldPos)
{
    // 2026-11-12 (generality review): the characters' key light wherever it sits in the list (_KKSU_CharaKey), not light 0 (a
    // studio's three lights or a map's sun first: the faces turned from the light that lit them)
    int key = _KKSU_CharaKey > 0.5 ? clamp((int)floor(_KKSU_CharaKey - 0.5), 0, 7) : 0;
    float4 lp = _KKSU_LightPos[key];
    float3 l = lp.w < 1.5 ? lp.xyz : lp.xyz - worldPos;
    l = dot(l, l) > 1e-12 ? normalize(l) : toward;
    float3 bent = normalize(lerp(n, toward, amount));
    float loss = dot(n, l) - dot(bent, l); // > 0: the bend turns this point away from the key light
    // (a twentieth of n.l lost is all it may cost: wider, a face lit from the side came out a shade darker than its own normal)
    return normalize(lerp(n, toward, amount * saturate(1.0 - 20.0 * loss)));
}

// 2026-11-11: what a face's normal is flattened towards: the head as a ball (from its centre through the point: the face keeps
// the head's own light and shade, lit side and shadow side, without the nose's and cheeks' relief), else its front
float3 KKSU_FaceToward(float3 worldPos)
{
    if (_KKSU_HeadCenter.w > 0.5)
    {
        float3 d = worldPos - _KKSU_HeadCenter.xyz;
        if (dot(d, d) > 1e-8)
            return normalize(d);
    }
    return normalize(_KKSU_HeadForward.xyz);
}

// an eye's (or a face overlay's) light from one direction: the mean over the front half of an eyeball facing n - all of it
// lit from the front, half from the side, none from behind (n.l alone made eyes black with any light beside the face)
float KKSU_EyeHemisphere(float3 n, float3 l)
{
    return saturate((1.0 + dot(n, l)) * 0.5);
}

float3 KKSU_PhysicalNormal(KKSUSurface s, bool face)
{
    float3 n = s.normal;
    // 0.9.60: a back face (two-sided cloth: a coat's lining, a skirt's inside; Koikatsu's shaders leave it the outer side's
    // normal, VFACE is wrong in mirror cameras) shaded as the side the camera sees: the normal mirrored through the surface.
    // Which side is seen comes from the surface itself (its screen derivatives, turned towards the camera). The directional
    // indirect light made it show: linings went dark in the shade (their normal faced away from where the light came from)
    float3 facet = cross(ddy(s.worldPos), ddx(s.worldPos));
    if (dot(facet, facet) > 1e-16)
    {
        facet = normalize(facet);
        facet = dot(facet, s.viewDir) < 0.0 ? -facet : facet;
        float behind = dot(n, facet);
        if (behind < 0.0)
            n = normalize(n - 2.0 * behind * facet);
    }
    // anime face meshes: their normals bent towards where the head faces (no cheek / nose relief to light), as before;
    // realistic: as the mesh and its normal map have them
    // (unknown head: not bent at all - towards the camera, as before, it took the light's side from the camera's)
    if (face && !KKSU_REALISTIC_CHARA && _KKSU_HeadForward.w > 0.5)
        n = KKSU_FlattenFace(n, KKSU_FaceToward(s.worldPos), saturate(_KKSU_FaceNormal * max(s.faceMaskG, 0.5)), s.worldPos);
    return n;
}

// 0.9.58: the screen position from the world position where Unity gave none (it comes with Unity's screen-space shadows: a
// draw without them - a character light casting no shadow, a mesh outside the characters' layer - read no ray-traced light at
// all: no light around, no shadows, no reflections; the twin grey ball in Free H burnt white)
void KKSU_PhysicalScreen(inout KKSUSurface s)
{
    if (s.screenUVValid < 0.5)
    {
        s.screenUV = KKSU_ScreenUVOf(s.worldPos);
        s.screenUVValid = all(s.screenUV >= 0.0) && all(s.screenUV <= 1.0) ? 1.0 : 0.0;
    }
    kksu_EyeDepth = KKSU_EyeDepthOf(s.worldPos); // 0.9.59: the half-size ray-traced textures read by depth
}

#include "KKSUSkin.cginc"
#include "KKSUCloth.cginc" // stage 2: clothes (the main line)
#include "Hair/KKSUHairStrands.cginc" // stage 2: hair's strands (the main line; 0.10.76: their light in the light loop)
#include "KKSULiquidOptics.cginc" // the liquid line's wetness atlas (KKSULiquid.cginc) and each liquid's optics per texel (the skin line)
#include "KKSUClothWet.cginc" // stage 2: the liquid on clothes and hair (the main line, cloth-wet)

float3 KKSU_ShadePhysical(KKSUSurface s, int c, bool face)
{
    s.albedo = KKSU_BaseTint(s.albedo);
    KKSU_PhysicalScreen(s);
    // realistic: no drawn shadows (the artist's occlusion: the ray-traced occlusion and light around are the real one) and no
    // drawn lines (folds and seams drawn as ink). 2026-11-11: what of it the shader works out from geometry stays (hair's
    // strands in one another's way, s.geomShadow): taking it out with the drawing left the realistic hair flat and pale in
    // the shade, a lock's inner strands as lit by the light around as its outer ones
    if (KKSU_REALISTIC_CHARA)
    {
        s.drawnShadow = s.geomShadow;
        s.lines = 1.0;
    }
    float3 n = KKSU_PhysicalNormal(s, face);
    float3 v = s.viewDir;
    bool skin = c == KKSU_CLASS_SKIN || face;
    // 2026-11-11 the realistic style: the card's colour brought into the measured albedo range of what it is (KKSU_MeasuredAlbedo;
    // skin has its own, the skin line's real skin gamut)
    if (KKSU_REALISTIC_CHARA && !skin && _KKSU_Measured.w > 0.5)
        s.albedo = KKSU_MeasuredAlbedo(s.albedo, _KKSU_Measured.xy);
    // what it is: metal (the class, KK's reflective metal, a PBR card's metallic), its smoothness (the class's, or the
    // card's own for metal, sheen and PBR parts)
    float metal = max(saturate(s.metal), c == KKSU_CLASS_METAL ? 1.0 : 0.0);
    float smooth = KKSU_ClassSmoothness(c);
    smooth = _KKSU_Pbr > 0.5 ? s.metalSmooth : lerp(smooth, s.metalSmooth, saturate(max(s.metal, s.sheen)));
    float peak = max(s.albedo.r, max(s.albedo.g, s.albedo.b));
    float3 metalF0 = _KKSU_Pbr > 0.5 ? s.albedo : s.albedo / max(peak, 1e-3) * max(peak, 0.55);
    float3 f0 = lerp(float3(0.04, 0.04, 0.04), metalF0, metal);
    // stage 2 (skin line): the skin's light scattered under it (KKSUSkin.cginc) and its two-lobe specular, F0 0.028
    float3 skinLight = float3(0.0, 0.0, 0.0);
    bool scattered = skin && KKSU_SkinScattered(s, skinLight);
    bool skinSpecular = skin && _KKSU_SkinSSS.w > 0.5;
    float tracedSmooth = smooth; // the material's: what the bridge's reflection rays were traced with (KKSU_SkinReflection)
    if (skinSpecular)
    {
        smooth = KKSU_SkinSmoothness(s, smooth, face); // the face's T-zone, nails, lips, areolae, liquid (KKSUSkin.cginc)
        f0 = lerp(KKSU_SkinF0(s).xxx, metalF0, metal);
    }
    // stage 2: a rule's own surface for this material (the tongue's wet mucosa, the teeth's enamel): its smoothness and F0
    bool ownSurface = _KKSU_Surface.x > 0.5;
    if (ownSurface)
    {
        smooth = saturate(_KKSU_Surface.y);
        f0 = lerp(saturate(_KKSU_Surface.z).xxx, metalF0, metal);
    }
    // stage 2 (2026-11-03): the film of saliva or mucus over the lips and mucosa, its own lobe beside the tissue's, mixed by how
    // much of the surface it covers (KKSU_SkinFilm, docs/skin/黏膜.md): x the coverage, y its smoothness; water's F0 0.02
    // a rule's own surface takes its film from the rule (_KKSU_Surface.w: its clearcoat; the tongue's saliva between its papillae)
    // cloth-wet: on clothes and hair, the liquid's film from the wetness atlas (KKSUClothWet.cginc) takes the same lobe (water's F0)
    // z: the film's F0 (water's 0.02; the skin's own oily film, KKSU_SkinOilFilm, its own)
    float3 skinFilm = !skinSpecular ? float3(saturate(s.liquidFilm.x), s.liquidFilm.y, 0.02) : ownSurface ? float3(saturate(_KKSU_Surface.w), 0.85, 0.02) : KKSU_SkinFilm(s, face);
    // 2026-11-11, the realistic style's droplets (KKSU_SkinDroplets): the lights see each droplet here, its dome's glint
    // (lightFilm); what the skin mirrors of the room sees their mean, the spread of their domes' normals (skinFilm). A droplet
    // as one flat mirror of the room came out a dark dot wherever the mirror looked at the ground: a grid of dots
    float3 lightFilm = skinFilm;
    if (skinSpecular && !ownSurface && s.skinDrop.w > 0.5)
    {
        KKSUSurface sMean = s;
        sMean.skinDrop.w = 0.0;
        skinFilm = KKSU_SkinFilm(sMean, face);
    }
    float filmPerceptual = 1.0 - saturate(skinFilm.y);
    float filmRoughness = max(filmPerceptual * filmPerceptual, 0.002);
    float lightFilmPerceptual = 1.0 - saturate(lightFilm.y);
    float lightFilmRoughness = max(lightFilmPerceptual * lightFilmPerceptual, 0.002);
    // stage 2: where the bridge traced a skin pixel's reflection with the skin's own smoothness (the irradiance pre-pass hands it
    // over, KKSU_SkinShadeSmoothness; never below the material's: RtShaders.hlsl CharacterSmoothnessAt), it is gathered with that
    // lobe too
    if (skin && _KKSU_SkinSpecAA.w > 0.5)
        tracedSmooth = max(tracedSmooth, lerp(smooth, skinFilm.y, skinFilm.x));
    // 0.9.57: as the room's BRDF1 (Unity's DiffuseAndSpecularFromMetallic): the diffuse is what the specular leaves (x 0.96
    // for a dielectric)
    float oneMinusReflectivity = (1.0 - metal) * 0.96;
    // stage 2 (2026-11-12): a rule's own surface takes the drawn colour to its measured reflectance (the teeth: a card paints them
    // near white, about 0.9; enamel measures L* 70 - 80, about 0.5 - rule packs kksrt.reflectanceScale)
    if (ownSurface)
        s.albedo *= _KKSU_SurfaceColour.x > 0.0 ? saturate(_KKSU_SurfaceColour.x) : 1.0;
    float3 diffColor = s.albedo * oneMinusReflectivity;
    // stage 2: over a vein the skin gives back less red (KKSU_SkinVeinTint; off by default): the direct, scattered, through
    // and indirect light alike, as it is the skin's own colour there
    if (skin && !ownSurface)
        diffColor *= KKSU_SkinVeinTint(s.skinVein, s.albedo);
    float perceptual = 1.0 - saturate(smooth);
    float roughness = max(perceptual * perceptual, 0.002);
    float nvRaw = abs(dot(n, v));

    float4 visibility = float4(1.0, 1.0, 1.0, 1.0);
    if (s.screenUVValid > 0.5)
        visibility = KKSU_SurfaceVisibility(s.screenUV, s.worldPos);
    // 0.9.49: the occlusion as the room takes it (_KKSU_RoomAO: x on the light around, y on the lights' contact shading)
    float aoRaw = KKSU_SampleAO(s);
    float ao = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.x));
    float contact = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.y));
    // stage 2: a pore's funnel hides part of the light around from its floor (micro-occlusion): pores show as fine dark
    // dots in the shade too, not only as breaks in a highlight
    if (skin)
        ao *= s.skinCavity;
    // stage 2 (2026-11-11: blood colour in the creases): what the occlusion takes from skin in a crease, a fold or
    // where two parts touch is partly given back by the light bouncing between the skin's own walls there, once more of the
    // skin's colour each time: per channel by the skin's albedo (KKSU_SkinMultiBounce), the red most. The traced light around
    // has the bounces it resolves; this occlusion is the short-range detail it blurs (half strength), and so is its light
    float3 aroundOcclusion = skin && skinSpecular && !ownSurface ? KKSU_SkinMultiBounce(ao, s.albedo) : ao.xxx;

    // every light of the scene, with its ray-traced visibility (the first four), Lambert (skin: the light under it reaches
    // past the terminator and into the edge of a cast shadow, red furthest), GGX highlights; thin parts (hair, sheer cloth)
    // pass some of the light from behind
    float3 direct = float3(0.0, 0.0, 0.0), highlight = float3(0.0, 0.0, 0.0);
    // stage 2: the skin's peach fuzz (KKSUSkin.cginc), its weight here
    // (2026-12-15: an applied oil lays the vellus hair flat into the layer: none of its sheen where the oil fills the relief)
    float fuzzWeight = skin && !ownSurface ? KKSU_SkinFuzzWeight(s, face) * (1.0 - saturate(s.skinOil)) : 0.0; // no vellus hair in the mouth
    // stage 2: the pores tilt the highlight's normal only (the light under the skin blurs them out of the diffuse)
    float3 nSpec = n;
    // stage 2: the skin's masks for its two-lobe specular, w: the water film over it (liquid, mucus, sweat: KKSU_SkinWetFilm)
    float4 skinSpecRegion = float4(s.skinRegion.xyz, skin ? KKSU_SkinWetFilm(s) : 0.0);
    if (skin && dot(s.skinPore, s.skinPore) > 1e-8)
        nSpec = normalize(n + s.skinPore - n * dot(n, s.skinPore));
    // 2026-12-12 (the main line; sweat_beads_h sw2 - sw8): skin wet with sweat (the game's sweat gloss: its smoothness up to 0.65,
    // KKSU_SkinSmoothness; without sweat 0.58 at most) has a water film that levels its relief finer than about a millimetre.
    // Its highlight's normal there is the film's, the normal maps read at the millimetre's mip (KKPNormals.cginc
    // KKSU_FilmNormal): a card's normal map upscaled from a coarse one showed its texels as squares in a lamp's highlight.
    // The anime styles only (the realistic style and photoreal as they are); _KKSU_SkinGlossLevel (above)
    if (skin && !ownSurface && !KKSU_REALISTIC_CHARA && _KKSU_SkinGlossLevel.x > 0.5 && dot(s.skinFilmNormal, s.skinFilmNormal) > 0.5)
        nSpec = normalize(lerp(nSpec, s.skinFilmNormal, smoothstep(_KKSU_SkinGlossLevel.y, _KKSU_SkinGlossLevel.y + 0.05, smooth)));
    // stage 2: the skin's highlight lobe widened by how much its normal changes within the pixel (KKSU_SkinSpecularAA; the
    // main line's KKSU_SpecularAA is the same for everything else, its specRoughness)
    float skinSpecRoughness = skinSpecular ? KKSU_SkinSpecularAA(nSpec, roughness) : roughness;
    // stage 2 (2026-11-11, docs/skin/黏膜.md 7): the water film's lobe on its own levelled surface (no pores, furrows or fine
    // normal-map detail under tens of micrometres of saliva or mucus), the skin's oily film on the skin's: by their shares of the
    // film (KKSU_SkinWaterFilm)
    bool filmSurface = skinSpecular && !ownSurface && dot(s.skinFilmNormal, s.skinFilmNormal) > 0.5;
    float filmWater = filmSurface ? saturate(KKSU_SkinWaterFilm(s, face) / max(lightFilm.x, 1e-4)) : 0.0;
    // 2026-12-15: an applied oil tens of micrometres deep levels the relief as the water film does (s.skinOil: what it fills)
    float3 nFilm = normalize(lerp(nSpec, filmSurface ? s.skinFilmNormal : nSpec, max(filmWater, filmSurface ? saturate(s.skinOil) : 0.0)));
    // 2026-11-11, the realistic style: the oily film as droplets (KKSU_SkinDroplets): a droplet's dome turns the film's normal
    // where it is (each droplet glints somewhere on its dome), and a pixel holding more droplets than the mean glints more
    float dropOil = skinSpecular && !ownSurface && s.skinDrop.w > 0.5 ? 1.0 - filmWater : 0.0;
    nFilm = normalize(nFilm + s.skinDropTilt * dropOil);
    float filmGlint = lerp(1.0, s.skinDrop.z, dropOil);
    // the film's near-mirror lobe needs it most (alpha 0.02 - 0.04: a sparkling grain otherwise)
    float filmSpecRoughness = lightFilm.x > 0.0 ? KKSU_SkinSpecularAA(nFilm, lightFilmRoughness) : lightFilmRoughness;
    float3 fuzz = float3(0.0, 0.0, 0.0);
    // 0.10.58: hair whose fibres' direction is known; the R lobe's longitudinal width from its smoothness (0.5: about 10
    // degrees, Marschner's measured 5 - 10)
    bool hairFibres = c == KKSU_CLASS_HAIR && dot(s.hairTangent, s.hairTangent) > 0.25;
    float hairBeta = lerp(0.04, 0.30, perceptual);
    // 0.10.61: how much of the light a lock lets through (as the rays take it per card, RtBridgePlugin.HairTransmission)
    float hairLock = clamp(0.15 + 0.45 * dot(saturate(s.albedo), float3(0.2126, 0.7152, 0.0722)), 0.15, 0.55);
    // 0.10.59: cloth's fibre sheen (KKSUCloth.cginc), as the rule packs give it; none where the card draws a glossy finish
    // (KK metal: satin, latex) or metal
    float clothSheen = !skin && c != KKSU_CLASS_HAIR ? saturate(_KKSU_Sheen.x) * (1.0 - saturate(max(metal, s.sheen))) : 0.0;
    float3 sheenLight = float3(0.0, 0.0, 0.0);
    // 0.10.75: sheer fabric: the lights' light at it and what of it gets through the yarn (kksuSheerThrough)
    bool sheer = c == KKSU_CLASS_SHEER && s.sheerOpen > 0.0 && s.sheerOpen < 1.0;
    float sheerLit = 0.0, sheerPassed = 0.0;
    // 0.10.72: the highlight of everything but skin and fibred hair filtered over the pixel (KKSU_SpecularAA)
    float specRoughness = skinSpecular || hairFibres ? roughness : KKSU_SpecularAA(nSpec, roughness);
    int lights = (int)_KKSU_LightParams.x;
    [loop]
    for (int j = 0; j < 8; j++)
    {
        if (j >= lights || (j >= 4 && _KKSU_Unified.x > 0.5)) // 0.9.48: lights 4 - 7 come with the ray-traced indirect light
            break;
        float3 toJ;
        float3 lj = KKSU_LightAt(j, s.worldPos, toJ);
        if (max(lj.r, max(lj.g, lj.b)) <= 0.0)
            continue;
        float vj = j < 4 ? dot(visibility, float4(j == 0 ? 1.0 : 0.0, j == 1 ? 1.0 : 0.0, j == 2 ? 1.0 : 0.0, j == 3 ? 1.0 : 0.0)) : 1.0;
        float nl = dot(n, toJ);
        // skin (stage 2): plain Lambert where its scattered light is missing (scattering off, or a pixel the pre-pass has not):
        // the fixed red wrap and penumbra it had (0.3 / 0.12 / 0.06, pow 0.6 / 1 / 1.1) stood in for the light under the skin
        // whatever the skin's colour - blue and green cards went pink in dappled shade (skin_tone_group, 20261102_102232)
        float3 wrap = c == KKSU_CLASS_HAIR ? float3(0.15, 0.15, 0.15) : float3(0.0, 0.0, 0.0);
        float3 lambert = saturate((nl + wrap) / (1.0 + wrap));
        // 0.9.57: everything but skin and hair (their light under the surface stays for stage 2) with the room's diffuse:
        // Unity BRDF1's Disney term (a rough surface a little brighter towards the edges, a smooth one a little darker)
        if (!skin && c != KKSU_CLASS_HAIR)
        {
            float snl = saturate(nl);
            float lh = saturate(dot(toJ, normalize(toJ + v)));
            float fd90 = 0.5 + 2.0 * lh * lh * perceptual;
            float disney = (1.0 + (fd90 - 1.0) * pow(1.0 - snl, 5.0)) * (1.0 + (fd90 - 1.0) * pow(1.0 - nvRaw, 5.0));
            lambert = (snl * disney).xxx;
        }
        float3 shadowed = vj.xxx;
        // 0.10.76: hair's strands in depth: the seen layers lit through the locks above them (KKSUHairStrands.cginc)
        float3 slabLight = hairFibres && dot(s.hairAcross, s.hairAcross) > 0.25 ?
                           KKSU_HairSlabLight(s.hairSlabX, s.hairSlabW, s.hairAcross, s.hairGeomN, toJ, s.albedo, s.hairFineFw) : float3(1.0, 1.0, 1.0);
        shadowed *= slabLight;
        // realistic: hair's diffuse is the light scattered many times through the lock (Karis 2016, "Physically Based Hair
        // Shading in Unreal": a wrapped cosine about the normal facing the view across the fibre, a third Kajiya-Kay's sine,
        // the square root of the hair's colour, more saturated the deeper in the shade), not a card's Lambert
        if (KKSU_REALISTIC_CHARA && hairFibres)
            highlight += lj * contact * shadowed * KKSU_HairScatter(s.hairTangent, v, toJ, s.albedo, vj);
        else if (!scattered) // stage 2: the scattered skin light holds the lights' diffuse already
            direct += lj * lambert * shadowed * contact;
        // 0.10.61: none for hair with its fibres' direction: the TT lobe is that light (this was its stand-in, both counted)
        float through = c == KKSU_CLASS_HAIR ? (hairFibres ? 0.0 : 0.2) : c == KKSU_CLASS_SHEER ? 0.35 : 0.0;
        direct += lj * saturate(-nl) * through * vj;
        // 0.10.58: hair with its fibres' direction scatters as fibres do (KKSU_HairSpecular), not as a smooth plastic card
        if (hairFibres)
            highlight += lj * vj * slabLight * KKSU_HairSpecular(s.hairTangent, n, v, toJ, s.albedo, hairBeta, hairLock);
        else
        {
            // 2026-12-13 (oiled skin looked like a changed reflectance, not a film of oil; docs/skin/皮肤观感.md §5: the
            // references' highlights are broad soft patches, ours 3 - 7 times sharper at the edge): a lamp is a shade some
            // decimetres across, not a point. Its image in the film widens the lobe: alpha'^2 = alpha^2 + (t / 2)^2, t its angular
            // radius, the energy kept (as the room's, RoomStandard's lights 4 - 15; Karis 2013's widening in the same limit)
            float lampAlpha2 = 0.0;
            if (skinSpecular && _KKSU_LightSize[j] > 0.0 && _KKSU_LightPos[j].w > 1.5)
            {
                float3 lampAt = _KKSU_LightPos[j].xyz - s.worldPos;
                lampAlpha2 = 0.25 * _KKSU_LightSize[j] * _KKSU_LightSize[j] / max(dot(lampAt, lampAt), 0.01);
            }
            float3 lobe = skinSpecular ? KKSU_SkinSpecular(nSpec, v, toJ, sqrt(skinSpecRoughness * skinSpecRoughness + lampAlpha2), f0, skinSpecRegion) :
                                         KKSU_SpecularGGX(nSpec, v, toJ, specRoughness, f0);
            if (lightFilm.x > 0.0)
                lobe = lerp(lobe, KKSU_SpecularGGX(nFilm, v, toJ, sqrt(filmSpecRoughness * filmSpecRoughness + lampAlpha2), lightFilm.zzz) * filmGlint, lightFilm.x);
            highlight += lj * vj * lobe;
        }
        if (fuzzWeight > 0.0)
            fuzz += lj * vj * contact * KKSU_SkinFuzz(n, v, toJ);
        if (clothSheen > 0.0)
            sheenLight += lj * vj * contact * KKSU_ClothSheen(n, v, toJ, _KKSU_Sheen.y);
        if (sheer)
        {
            float e = dot(lj, float3(0.2126, 0.7152, 0.0722)) * saturate(nl) * vj;
            sheerLit += e;
            sheerPassed += e * KKSU_SheerThrough(s.sheerOpen, nl);
        }
    }

    // the light around (the ray-traced bounces at this pixel), its occlusion, and what the surface mirrors: the traced
    // reflection where there is one, the light around elsewhere, Fresnel-weighted as Unity's BRDF1 (no floor)
    // 0.9.60: for this surface's own normal (directional indirect light: folds and normal maps in the shade)
    // 0.9.61: and what a rough surface mirrors where no traced reflection reaches it: the light around its reflection's
    // dominant direction (it was the light its normal gets)
    float3 aroundR;
    // stage 2: where a film of saliva or mucus covers the skin, what it mirrors is mostly the film's near-mirror image
    float envRoughness = lerp(roughness, filmRoughness, skinFilm.x);
    // 2026-11-11 (the skin's highlight plastic, not creamy): skin's tissue mirrors with its own lobes beside the film's,
    // not with one lobe of a roughness between them. Under a soft light (an overcast sky, a large lamp) the highlight is all
    // what the skin mirrors; with one lobe a film over most of the skin (looks 1 and 3) mirrored the sky near-sharp everywhere,
    // a hard-edged glassy sheet, and the horny layer's broad sheen was gone. Each lobe gathers the light around its own dominant
    // direction (a broad one leans towards the normal) and is weighted by its own split-sum terms: the film's (its F0), the
    // tissue's sharp one and its broad one ([Skin] Skin highlight haze: KKSU_SkinHazeLobe)
    bool skinLobes = skinSpecular && !ownSurface;
    float2 hazeLobe = skinLobes ? KKSU_SkinHazeLobe(roughness, skinSpecRegion) : float2(0.0, roughness);
    float3 rDominant = KKSU_DominantReflection(n, reflect(-v, n), skinLobes ? roughness : envRoughness);
    float3 rFilm = KKSU_DominantReflection(n, reflect(-v, n), filmRoughness);
    float3 rHaze = KKSU_DominantReflection(n, reflect(-v, n), hazeLobe.y);
    float3 aroundFilm, aroundHaze;
    float3 indirect = _KKSU_Unified.x > 0.5 ? KKSU_SampleIndirectN3(s.screenUV, s.screenUVValid, n, rDominant, rFilm, rHaze, aroundR, aroundFilm, aroundHaze) * _KKSU_GI.x : float3(0.0, 0.0, 0.0);
    float aroundScale = _KKSU_Unified.x > 0.5 ? _KKSU_GI.x : 0.0;
    aroundR *= aroundScale;
    aroundFilm *= aroundScale;
    aroundHaze *= aroundScale;
    // stage 2: skin gathers it over its rough lobe's footprint (KKSUSkin.cginc)
    float tracedPerceptual = 1.0 - saturate(tracedSmooth);
    float tracedRoughness = tracedPerceptual * tracedPerceptual;
    float4 mirrored = skin ? KKSU_SkinReflection(s.screenUV, s.screenUVValid, max(skinLobes ? roughness : envRoughness, tracedRoughness)) :
                      s.screenUVValid > 0.5 ? KKSU_RTReflection(s.screenUV) : float4(0.0, 0.0, 0.0, 0.0);
    float3 environment = lerp(aroundR, mirrored.rgb, saturate(mirrored.a));
    float nv = max(saturate(dot(n, v)), 0.25); // the cloth normal maps' grazing normals (0.9.46): not to full Fresnel
    // 0.10.49: what the surface mirrors weighted by the split-sum GGX terms (Karis' fit: F0 A + B, as the room since 0.10.45
    // and as the reference path tracer reflects), not BRDF1's lerp towards a grazing term (smoothness + reflectivity) under
    // its surface reduction: a rough skin's or cloth's outline at a grazing angle mirrored about twice what GGX does
    float2 envAB = KKSU_EnvAB(perceptual, nv);
    float3 fresnelEnv = f0 * envAB.x + envAB.y;
    const float surfaceReduction = 1.0; // in the fit
    if (skinLobes && hazeLobe.x > 0.0)
    {
        // the tissue's broad lobe: too wide for the traced reflection (one sharper ray a pixel), the light around its direction
        float2 hazeAB = KKSU_EnvAB(sqrt(hazeLobe.y), nv);
        float3 fresnelHaze = f0 * hazeAB.x + hazeAB.y;
        float3 tissue = lerp(fresnelEnv, fresnelHaze, hazeLobe.x);
        environment = (environment * fresnelEnv * (1.0 - hazeLobe.x) + aroundHaze * fresnelHaze * hazeLobe.x) / max(tissue, 1e-5);
        fresnelEnv = tissue;
    }
    // stage 2 (2026-11-03): the film's share mirrors as the film does (its own lobe's split-sum terms, water's F0), and what it
    // mirrors does not go into the tissue beneath it (the diffuse x 1 - its Fresnel, below). It does not darken the tissue
    // otherwise: water over tissue changes the internal reflection at the boundary by a few percent (n 1.335 against 1.40)
    float filmFresnel = 0.0;
    if (skinFilm.x > 0.0)
    {
        // 2026-12-12: a sweat bead's (KKSU_SweatBeads, where drawn one by one) at its cap's own angle to the eye, not the skin's:
        // the steep rim mirrors the room more and keeps that from the skin under it - the bead's outline, its body. Other films
        // (and the realistic style: no beads) as before
        float filmNv = lerp(nv, max(saturate(dot(nFilm, v)), 0.1), saturate(s.skinBead.x) * s.skinBead.y);
        float2 filmAB = KKSU_EnvAB(filmPerceptual, filmNv);
        float filmEnv = skinFilm.z * filmAB.x + filmAB.y; // the film's F0 (water's, or the skin's oily film's)
        if (skinLobes)
        {
            // the film's own lobe: the traced reflection at its own (sharper) footprint, the light around its own direction
            float4 mirroredFilm = KKSU_SkinReflection(s.screenUV, s.screenUVValid, max(filmRoughness, tracedRoughness));
            float3 filmEnvironment = lerp(aroundFilm, mirroredFilm.rgb, saturate(mirroredFilm.a));
            float3 both = lerp(fresnelEnv, filmEnv.xxx, skinFilm.x);
            environment = (environment * fresnelEnv * (1.0 - skinFilm.x) + filmEnvironment * filmEnv * skinFilm.x) / max(both, 1e-5);
            mirrored = lerp(mirrored, mirroredFilm, skinFilm.x); // what the wet surface below falls back to
        }
        fresnelEnv = lerp(fresnelEnv, filmEnv.xxx, skinFilm.x);
        filmFresnel = skinFilm.x * saturate(filmEnv);
    }
    // stage 2: a liquid's or sweat's surface (skinSpecRegion.w: the water film) mirrors the room along its own normal - the
    // liquid's ripples, a bead's dome and edges (nSpec: KKPNormals.cginc KKSU_SkinLiquidSurface) - not along the skin's under
    // it. Along the mesh's normal (the traced reflection's) a streak of liquid mirrored one even sheet, a cold grey over all of
    // it at a grazing angle and no break where the liquid rises (2026-11-02: changed, not more real). Where its surface
    // tilts from the mesh's by more than about 10 degrees the traced reflection is not its own: the light around in its own
    // direction instead. Its Fresnel by its own facing (to the same 0.25 floor: lower, a sweat film would sheen over every
    // silhouette), and the light into the layer what that leaves (the diffuse x 1 - F, below: a bead's rim darker, as real
    // drops' are)
    float wetSurface = skin ? saturate(skinSpecRegion.w) : 0.0;
    float wetFresnel = 0.0;
    if (wetSurface > 0.001 && _KKSU_Unified.x > 0.5)
    {
        float3 nEnv = normalize(lerp(n, nSpec, wetSurface));
        float3 aroundEnv;
        KKSU_SampleIndirectN(s.screenUV, s.screenUVValid, n, KKSU_DominantReflection(nEnv, reflect(-v, nEnv), roughness), aroundEnv);
        aroundEnv *= _KKSU_GI.x;
        float own = saturate(1.0 - length(nEnv - n) * 6.0);
        environment = lerp(environment, lerp(aroundEnv, mirrored.rgb, saturate(mirrored.a) * own), wetSurface);
        float2 wetAB = KKSU_EnvAB(perceptual, max(saturate(dot(nEnv, v)), 0.25));
        float3 wetFresnelEnv = f0 * wetAB.x + wetAB.y;
        fresnelEnv = lerp(fresnelEnv, wetFresnelEnv, wetSurface);
        wetFresnel = wetSurface * saturate(dot(wetFresnelEnv, float3(0.3333, 0.3333, 0.3334)));
    }
    // stage 2: the light around on skin's own albedo, as on everything else. 0.9.13 deepened it (^1.35, a stand-in for
    // scattering); with the real scattering of the lights the shade came out more saturated and darker than the lit skin, and
    // scattering does not change the colour of evenly lit skin (the albedo texture is its diffuse colour): the
    // physical one is used (2026-11-01)
    float3 indirectAlbedo = diffColor;

    // 0.9.57: the card's drawn shadow (folds, under the collar: the artist's occlusion) darkens the light around only, as the
    // room's occlusion map does; the lights reach by geometry (their ray-traced visibility). 0.9.48 - 0.9.56 took it off
    // the direct light too: a drawn fold stayed dark in full sun
    // stage 2: on skin the light around scattered under it as well (KKSU_SkinAroundAt: one kernel, the red's distance), its
    // occlusion (with the pores' cavities) and the drawn shadows after it
    float3 lightAround = indirect * aroundOcclusion;
    // 0.10.75: the skin under a stocking is lit through it as it is seen through it: each light by its own slant through the
    // yarn, the light around by the cosine-weighted mean (KKSUCloth.cginc). Before, it took all the light and was covered
    // once on the way out: black tights looked half bare (庄方宜, cf_m_bodytights.004, alpha 0.49)
    if (sheer)
    {
        float around = dot(lightAround, float3(0.2126, 0.7152, 0.0722));
        float diffuseThrough = KKSU_SheerThroughDiffuse(s.sheerOpen);
        kksuSheerThrough = sheerLit + around > 1e-6 ? (sheerPassed + around * diffuseThrough) / (sheerLit + around) : diffuseThrough;
    }
    float3 aroundScattered;
    if (scattered && KKSU_SkinAroundScattered(s, aroundScattered))
        lightAround = aroundScattered / KKSU_UnifiedExposure() * aroundOcclusion * KKSU_SkinAroundDetail(s, n, face);
    // stage 2 (2026-11-11, anime-plus): the shade in the card's own drawn shade colour, its brightness the physical one
    if (skin)
        lightAround *= s.skinShadeTint;
    float3 color = diffColor * direct + indirectAlbedo * lightAround * s.drawnShadow;
    // stage 2: skin with its scattered light: the albedo times the lights' light that reached it under the surface (the light
    // around as before)
    if (scattered)
        color += diffColor * (skinLight / KKSU_UnifiedExposure());
    // stage 2, milestone 2: the light through thin skin (ears, fingers against the light), ray traced by the bridge
    float3 skinThrough = skin ? KKSU_SkinTransmission(s.screenUV, s.screenUVValid) : float3(0.0, 0.0, 0.0);
    // (2026-11-02) where the skin's light is scattered it holds this already, spread under the skin (KKPSkinIrradiance.cginc)
    if (!scattered)
        // 2026-11-12: its hue the tissue's, the paint's lightness (KKSU_ThroughHueOff). In every style: the rays' light through
        // thin skin carries the tissue's hue since c79cab1 (RtShaders.hlsl throughHue), so v1's paint colour here would tint it
        // twice (2026-11-13, the realistic style back to v1: the inner thighs came out a* +1.5 redder than with this)
        color += dot(diffColor, float3(0.2126, 0.7152, 0.0722)) * skinThrough;
    // stage 2: the peach fuzz over it: what it sends back of the lights and of the light around, and what it takes from the
    // skin's diffuse beneath (its albedo at this angle)
    float3 fuzzAdded = float3(0.0, 0.0, 0.0);
    if (fuzzWeight > 0.0)
    {
        float fuzzAlbedo = KKSU_SkinFuzzAlbedo(nvRaw);
        color *= 1.0 - fuzzWeight * fuzzAlbedo;
        fuzzAdded = KKSU_SkinFuzzTint(s) * fuzzWeight * (fuzz + lightAround * s.drawnShadow * fuzzAlbedo);
    }
    // stage 2: skin debug view 10, the specular's smoothness as it shades (grey: black 0.3, white 0.9)
    if (skin && _KKSU_SkinSSS.z > 9.5 && _KKSU_SkinSSS.z < 10.5)
        return saturate((lerp(smooth, skinFilm.y, skinFilm.x) - 0.3) / 0.6).xxx / KKSU_CameraExposure();
    // stage 2: skin debug view 11, the lights' highlight alone (exposed as the picture)
    if (skin && _KKSU_SkinSSS.z > 10.5 && _KKSU_SkinSSS.z < 11.5)
        return highlight * KKSU_UnifiedExposure();
    // stage 2: skin debug view 12, the highlight's normal against the mesh's (its tilt in the view's plane, x red, y green, about a
    // mid grey; the normal map, the nipple relief, pores and the liquid's surface show, the mesh's own curvature not)
    if (skin && _KKSU_SkinSSS.z > 11.5 && _KKSU_SkinSSS.z < 12.5)
    {
        float3 smoothN = dot(s.normalSmooth, s.normalSmooth) > 1e-8 ? normalize(s.normalSmooth) : n;
        float3 tilt = nSpec - smoothN * dot(nSpec, smoothN);
        float3 right = normalize(cross(float3(0.0, 1.0, 0.0), v));
        float3 up = cross(v, right);
        return float3(saturate(0.5 + 2.0 * dot(tilt, right)), saturate(0.5 + 2.0 * dot(tilt, up)), 0.5) / KKSU_CameraExposure();
    }
    // stage 2: skin debug view 13, the colour the skin shades with, unlit (s.albedo: the liquid's layer over it, the sweat drops'
    // paint taken out); 14 (below) what it mirrors of the room alone
    if (skin && _KKSU_SkinSSS.z > 12.5 && _KKSU_SkinSSS.z < 13.5)
        return saturate(s.albedo) / KKSU_CameraExposure();
    // 20: the same at half its value and with the camera's white balance taken out, to be read as a number off the picture
    // (view 13 of a pale skin sat at the tonemap's clip under a warm lamp's white balance: 0.92 in every channel)
    if (skin && _KKSU_SkinSSS.z > 19.5 && _KKSU_SkinSSS.z < 20.5)
        return 0.5 * saturate(s.albedo) / max(_KKSU_CameraWhite.a > 0.5 ? _KKSU_CameraWhite.rgb : float3(1.0, 1.0, 1.0), 1e-3) /
               KKSU_CameraExposure();
    if (skin && _KKSU_SkinSSS.z > 4.5 && _KKSU_SkinSSS.z < 5.5)
        return fuzzAdded * KKSU_UnifiedExposure();
    if (skin && _KKSU_SkinSSS.z > 3.5 && _KKSU_SkinSSS.z < 4.5)
        return skinThrough * KKSU_UnifiedExposure();
    if (skin && _KKSU_SkinSSS.z > 0.5 && _KKSU_SkinSSS.z < 1.5)
        return scattered ? skinLight : float3(0.0, 0.0, 0.0);
    if (skin && _KKSU_SkinSSS.z > 1.5 && _KKSU_SkinSSS.z < 2.5)
        return (scattered ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0)) / KKSU_CameraExposure();
    // stage 2: 3 where on the skin (red nails, green lips, blue nipples / areolae, white liquid, yellow the face's T-zone, magenta
    // mucosa) over the skin in grey
    if (skin && _KKSU_SkinSSS.z > 2.5 && _KKSU_SkinSSS.z < 3.5)
    {
        float4 r = saturate(s.skinRegion);
        float mucus = KKSU_SkinMucus(s);
        return (lerp(float3(0.25, 0.25, 0.25), float3(1.0, 0.1, 0.1), r.x) * (1.0 - r.y) + float3(0.1, 1.0, 0.1) * r.y +
                float3(0.1, 0.2, 1.0) * r.z + r.w + float3(0.6, 0.5, 0.0) * saturate(s.skinArea.x) * (1.0 - mucus) +
                float3(0.9, 0.0, 0.9) * mucus + float3(0.0, 0.4, 0.5) * saturate(-s.skinArea.x)) / KKSU_CameraExposure();
    }
    // 0.10.59: the cloth's fibre sheen over it: the lights' and the light around at grazing angles, in the fibres' own colour
    // (lighter: the square root of the albedo, as the room's); what it sends back the cloth beneath does not get
    if (clothSheen > 0.0)
    {
        float sheenAlbedo = KKSU_ClothSheenAlbedo(nvRaw);
        color = color * (1.0 - clothSheen * sheenAlbedo) +
                sqrt(saturate(s.albedo)) * clothSheen * (sheenLight + lightAround * s.drawnShadow * sheenAlbedo);
    }
    color *= (1.0 - wetFresnel) * (1.0 - filmFresnel); // stage 2: what a wet surface mirrors does not go into the skin under it (above)
    float skinGloss = skin && !KKSU_REALISTIC_CHARA ? 1.0 + _KKSU_SkinGlossLevel.z : 1.0; // 2026-12-16: [Skin] Stylised gloss
    color += highlight * skinGloss;
    // stage 2: the peach fuzz's own light (fuzzAdded above). Never added from the first version (36c53d9) to 2026-11-02 - only
    // debug view 5 showed it - while the skin beneath lost its share all along: the fuzz only darkened the silhouettes (main
    // line noticed)
    color += fuzzAdded;
    float3 reflectionAdded = surfaceReduction * environment * fresnelEnv * ao * skinGloss;
    // stage 2: skin debug view 14, what the skin mirrors of the room alone (the traced reflection or the light around, by its
    // Fresnel), exposed as the picture: a liquid's or sweat's cold sheen at a grazing angle shows here, not in the colour (view 13)
    if (skin && _KKSU_SkinSSS.z > 13.5 && _KKSU_SkinSSS.z < 14.5)
        return reflectionAdded * KKSU_UnifiedExposure();
    // 0.10.66: hair with its fibres' direction mirrors the light around along a cone round each fibre, not about the card's
    // normal: of what a fibre sends back to the eye, Marschner's R lobe at its strongest comes from v mirrored through the
    // plane across the fibre (the view's own side of the cone). There the light around (the directional indirect light),
    // by the cuticle's Fresnel, and the TRT that comes back out coloured by the hair (as KKSU_HairSpecular takes them for the
    // lights). Over a head the sky lands on the fibres whose cone looks up: a band across the hair (the ring under daylight)
    // instead of the card's broad sheen; the traced reflection (along the card's normal) is not a fibre's and is left out
    if (hairFibres && _KKSU_HairEnvFibre > 0.5)
    {
        float3 T = s.hairTangent - n * dot(n, s.hairTangent);
        T = dot(T, T) > 1e-6 ? normalize(T) : float3(0.0, 1.0, 0.0);
        float3 rHair = normalize(v - 2.0 * dot(v, T) * T);
        float3 aroundHair;
        KKSU_SampleIndirectN(s.screenUV, s.screenUVValid, n, rHair, aroundHair);
        aroundHair *= _KKSU_Unified.x > 0.5 ? _KKSU_GI.x : 0.0;
        float cosHalf = sqrt(saturate(0.5 + 0.5 * dot(rHair, v)));
        float fR = KKSU_HairFresnel(cosHalf);
        float fTRT = KKSU_HairFresnel(0.5 * cosHalf);
        float3 trt = (1.0 - fTRT) * (1.0 - fTRT) * fTRT * pow(max(s.albedo, 1e-3), 0.8 / max(cosHalf, 0.2));
        reflectionAdded = aroundHair * (fR + trt) * ao;
    }
    color += reflectionAdded;

    if (_KKSU_RoomDebug.x > 3.5 && _KKSU_RoomDebug.x < 4.5)
        return reflectionAdded * KKSU_UnifiedExposure();
    if (_KKSU_RoomDebug.x > 4.5 && _KKSU_RoomDebug.x < 5.5)
        return float3(metal, saturate(s.sheen), c / 7.0) / KKSU_CameraExposure();
    // 0.10.73: 20 what the card says of the surface: red the strength of its drawn highlight (s.specMask: _SpecularPower x 4,
    // its specular map, KK metal, the leather ramp), green the smoothness the light here takes, blue the class / 7
    if (_KKSU_RoomDebug.x > 19.5 && _KKSU_RoomDebug.x < 20.5)
        return float3(saturate(s.specMask), saturate(smooth), c / 7.0) / KKSU_CameraExposure();
    if (_KKSU_RoomDebug.x > 5.5 && _KKSU_RoomDebug.x < 13.5)
        return mirrored.rgb * mirrored.a * KKSU_UnifiedExposure();
    if (_KKSU_RoomDebug.x > 0.5 && _KKSU_RoomDebug.x < 1.5)
        return indirect * KKSU_UnifiedExposure();
    // 0.9.58: 2 the occlusion; 3 the first light: red its ray-traced visibility here, green n.l, blue 1 where the screen
    // position (from the shadow coordinates) is valid (the twin grey ball: the characters' shader in full sun came out dark)
    if (_KKSU_RoomDebug.x > 1.5 && _KKSU_RoomDebug.x < 2.5)
        return aoRaw.xxx / KKSU_CameraExposure();
    if (_KKSU_RoomDebug.x > 2.5 && _KKSU_RoomDebug.x < 3.5)
    {
        float3 to0;
        KKSU_LightAt(0, s.worldPos, to0);
        return float3(visibility.x, saturate(dot(n, to0)), s.screenUVValid) / KKSU_CameraExposure();
    }
    // 0.9.59: 14 the diffuse colour; 15 red the drawn shadow, green the drawn lines, blue the occlusion (the Free H twin came
    // out black with its light, visibility and normal all there)
    if (_KKSU_RoomDebug.x > 13.5 && _KKSU_RoomDebug.x < 14.5)
        return diffColor / KKSU_CameraExposure();
    if (_KKSU_RoomDebug.x > 14.5 && _KKSU_RoomDebug.x < 15.5)
        return float3(saturate(s.drawnShadow), saturate(s.lines), ao) / KKSU_CameraExposure();
    // 0.9.64: 17 the ray-traced visibility of lights 1, 2, 3 (red, green, blue; light 0 is view 3's red)
    if (_KKSU_RoomDebug.x > 16.5 && _KKSU_RoomDebug.x < 17.5)
        return visibility.yzw / KKSU_CameraExposure();
    // 0.10.36: 18 lights 4 - 15 and the glowing pieces, direct, as this surface takes them (KKSU_ManyLightN), exposed
    if (_KKSU_RoomDebug.x > 17.5 && _KKSU_RoomDebug.x < 18.5)
        return KKSU_ManyLightN(s.screenUV, n) * KKSU_UnifiedExposure();
    // 0.9.60: 16 the directional indirect light's factor for this normal (grey 0.5 = 1, as the room)
    if (_KKSU_RoomDebug.x > 15.5 && _KKSU_RoomDebug.x < 16.5)
    {
        float plain = dot(KKSU_SampleIndirect(s.screenUV, s.screenUVValid), float3(0.2126, 0.7152, 0.0722));
        float3 unusedR;
        float turned = dot(KKSU_SampleIndirectN(s.screenUV, s.screenUVValid, n, n, unusedR), float3(0.2126, 0.7152, 0.0722));
        return (0.5 * turned / max(plain, 1e-6)).xxx / KKSU_CameraExposure();
    }
    color *= KKSU_UnifiedExposure();
    return KKSU_Highlights(color) * s.lines;
}

// 0.9.63: the light Koikatsu's outline passes draw their line with. Under unified lighting with the characters shaded as the
// room: what the surface beside the line gets (the first four lights with their ray-traced visibility, Lambert, and the
// light around), times the exposure, as the surface itself is shaded; otherwise Koikatsu's own (kkLight). Before: Koikatsu's
// key light x 0.6 + its ambient (skin, hair) or no light at all (clothes): a light of the characters' own, and at night,
// where the scene lights the body to a tenth of that, a white line round every character (忍冬 in Free H)
float3 KKSU_OutlineLight(float3 kkLight, float3 worldPos, float3 normal)
{
    if (!KKSU_PHYSICAL_CHARA)
        return kkLight;
    // realistic (2026-11-10): no outline (an ink line round the silhouette is drawing, not light). Every outline pass calls
    // this from its fragment program: nothing of it is drawn
    if (KKSU_REALISTIC_CHARA)
        clip(-1.0);
    float3 n = dot(normal, normal) > 0.25 ? normalize(normal) : normalize(_WorldSpaceCameraPos.xyz - worldPos);
    float2 uv = KKSU_ScreenUVOf(worldPos);
    float valid = all(uv >= 0.0) && all(uv <= 1.0) ? 1.0 : 0.0;
    kksu_EyeDepth = KKSU_EyeDepthOf(worldPos);
    float4 visibility = valid > 0.5 ? KKSU_SurfaceVisibility(uv, worldPos) : float4(1.0, 1.0, 1.0, 1.0);
    float3 direct = float3(0.0, 0.0, 0.0);
    int lights = (int)_KKSU_LightParams.x;
    [loop]
    for (int j = 0; j < 4; j++)
    {
        if (j >= lights)
            break;
        float3 toJ;
        float3 lj = KKSU_LightAt(j, worldPos, toJ);
        float vj = dot(visibility, float4(j == 0 ? 1.0 : 0.0, j == 1 ? 1.0 : 0.0, j == 2 ? 1.0 : 0.0, j == 3 ? 1.0 : 0.0));
        direct += lj * saturate(dot(n, toJ)) * vj;
    }
    float3 unusedR;
    float3 indirect = KKSU_SampleIndirectN(uv, valid, n, n, unusedR) * _KKSU_GI.x;
    // 0.10.62: with the occlusion the surface beside it has (the light around and the lights' contact shading, as
    // KKSU_ShadePhysical takes them). Without it the line along a deep crease (under a breast) took the full light around
    // while the skin there was darkened by its occlusion: a light, grainy pink line on the shadow side (the skin line's report)
    KKSUSurface s = KKSU_NewSurface();
    s.worldPos = worldPos;
    s.screenUV = uv;
    s.screenUVValid = valid;
    float aoRaw = KKSU_SampleAO(s);
    float ao = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.x));
    float contact = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.y));
    return (direct * contact + indirect * ao) * KKSU_UnifiedExposure();
}

// 2026-12-12, an option of the anime styles ([Skin] Anime face light colour even, managed/SkinScattering.cs; off by default): the
// light around on a face keeps its brightness here, its colour is the mean of what comes in over 5 cm round this point. The
// coloured light is real: in the sunlit street the ground's yellow comes up at the chin and the sky's blue down on the nose (chin
// less nose b* +14 in the light, +4 in the card's paint, +3 - 5 in the game's own picture). The anime styles flatten a face's
// relief for the lights ([Unified shading] Face normal); this does the same for the colour. Twelve reads of the half-size light on
// a spiral, by depth; the colour as a factor, so lamps taken in with it (lights 4 - 15) keep theirs. The realistic program never:
// its light stays as it comes. Not called by the skin's Forward pass (its compiler's stack limit)
float _KKSU_FaceLightEven;

float3 KKSU_FaceLightEven(float3 light, float2 uv, float valid)
{
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (_KKSU_FaceLightEven <= 0.0 || KKSU_REALISTIC_CHARA || valid < 0.5 || _KKSU_RTIndirectOn < 0.5 || _KKSU_RTIndirectSize.x < 1.0 || kksu_EyeDepth <= 0.0 || _KKSU_LightMaskSize.x < 1.0)
        return light;
    float reach = 0.05 * abs(UNITY_MATRIX_P._m11) * 0.5 * _KKSU_RTIndirectSize.y / kksu_EyeDepth; // half-size texels
    int2 last = int2(_KKSU_RTIndirectSize.xy) - 1;
    int2 lastFull = int2(_KKSU_LightMaskSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTIndirectSize.xy, b);
    float3 here = _KKSU_RTIndirect.Load(int3(clamp(b, int2(0, 0), last), 0)).rgb * w.x
                + _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last), 0)).rgb * w.y
                + _KKSU_RTIndirect.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last), 0)).rgb * w.z
                + _KKSU_RTIndirect.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last), 0)).rgb * w.w;
    float3 sum = here * 0.05; // never empty
    float2 centre = saturate(uv) * _KKSU_RTIndirectSize.xy;
    [unroll]
    for (int k = 0; k < 12; k++)
    {
        float turn = (float)k * 2.399963;
        int2 t = clamp(int2(centre + float2(cos(turn), sin(turn)) * (reach * sqrt(((float)k + 0.5) / 12.0))), int2(0, 0), last);
        float d = LinearEyeDepth(KKSU_SceneDepthRaw(clamp(KKSU_HalfToFull(t), int2(0, 0), lastFull)));
        sum += _KKSU_RTIndirect.Load(int3(t, 0)).rgb * exp(-abs(d - kksu_EyeDepth) / 0.04);
    }
    float around = KKSU_Luma(max(sum, 0.0)), own = KKSU_Luma(max(here, 0.0));
    if (around <= 1e-7 || own <= 1e-7)
        return light;
    float3 even = light * clamp((max(sum, 0.0) / around) / max(max(here, 0.0) / own, 0.05), 0.25, 4.0);
    even *= KKSU_Luma(light) / max(KKSU_Luma(even), 1e-7);
    return lerp(light, even, saturate(_KKSU_FaceLightEven));
#else
    return light;
#endif
}

// 0.9.50: an eye under the room's light (characters shaded as the room). The iris and the white take the light the face
// around them takes: every light of the scene with its ray-traced visibility, turned to where the head faces, its contact
// occlusion, and the light around with its occlusion; no key light alone, no lift for the drawn highlights (the eyes looked
// pasted on: a face in the room's light, eyes in one key light). Over them the wet cornea (IOR 1.376: f0 0.025): each
// lamp's small sharp highlight on its dome (GGX, roughness 0.05: a lamp's size) and the surroundings, Fresnel-weighted.
// dome: the cornea's normal there (the mesh normal where there is no dome). Returns the picture's colour.
float3 KKSU_ShadeEyePhysical(float3 albedo, float3 posWS, float3 viewDir, float3 dome)
{
    albedo = KKSU_BaseTint(albedo) * (_KKSU_EyesAsFace > 0.0 ? _KKSU_EyesAsFace : 1.0);
    float2 uv = KKSU_ScreenUVOf(posWS);
    float valid = all(uv >= 0.0) && all(uv <= 1.0) ? 1.0 : 0.0;
    kksu_EyeDepth = KKSU_EyeDepthOf(posWS); // 0.9.59
    KKSUSurface s = KKSU_NewSurface();
    s.worldPos = posWS;
    s.screenUV = uv;
    s.screenUVValid = valid;
    float3 n = _KKSU_HeadForward.w > 0.5 ? normalize(_KKSU_HeadForward.xyz) : dome; // unknown head: the eyeball's own normal
    float4 visibility = valid > 0.5 ? KKSU_SurfaceVisibility(uv, posWS) : float4(1.0, 1.0, 1.0, 1.0);
    float aoRaw = KKSU_SampleAO(s);
    float ao = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.x));
    float contact = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.y));
    // 2026-12-14 (Shu's eyes unlike Vulpisfoglia's from light to light; the hotel room, anime): the eye whites at
    // half the cheek's brightness (0.56 - 0.63; the game's own drawing 0.85 - 0.98), a pale iris gone grey. The drawn colours
    // are level (the white 0.98 - 1.01 of the cheek, room debug view 14); the eye lies behind the lids, so its ray-traced
    // light around is already 0.69 - 0.73 of the cheek's (view 1) and the screen-space occlusion took 0.69 - 0.72 again
    // (view 2): the lids' shade counted twice. The anime style: the rays' share alone (the realistic styles as they were)
    if (!KKSU_REALISTIC_CHARA)
    {
        ao = 1.0;
        contact = 1.0;
    }
    float3 direct = float3(0.0, 0.0, 0.0), glint = float3(0.0, 0.0, 0.0);
    int lights = (int)_KKSU_LightParams.x;
    [loop]
    for (int j = 0; j < 4; j++) // lights 4 - 7 come with the ray-traced indirect light, as for the face
    {
        if (j >= lights)
            break;
        float3 toJ;
        float3 lj = KKSU_LightAt(j, posWS, toJ);
        if (max(lj.r, max(lj.g, lj.b)) <= 0.0)
            continue;
        float vj = dot(visibility, float4(j == 0 ? 1.0 : 0.0, j == 1 ? 1.0 : 0.0, j == 2 ? 1.0 : 0.0, j == 3 ? 1.0 : 0.0));
        direct += lj * KKSU_EyeHemisphere(n, toJ) * vj * contact;
        glint += lj * vj * KKSU_SpecularGGX(dome, viewDir, toJ, 0.05, float3(0.025, 0.025, 0.025));
    }
    float3 aroundR;
    float3 indirect = KKSU_FaceLightEven(KKSU_AroundFor(uv, valid, n, reflect(-viewDir, dome), aroundR), uv, valid); // 0.10.64: as the face takes it
    float4 mirrored = valid > 0.5 ? KKSU_RTReflection(uv) : float4(0.0, 0.0, 0.0, 0.0);
    float3 environment = lerp(aroundR, mirrored.rgb, saturate(mirrored.a));
    float fresnel = 0.025 + 0.975 * pow(1.0 - saturate(dot(dome, viewDir)), 5.0);
    float3 color = albedo * (direct + indirect * ao) * (1.0 - fresnel);
    float3 cornea = glint * (_KKSU_EyeGlint / 0.8) + environment * fresnel * ao;
    color += cornea;
    if (_KKSU_RoomDebug.x > 0.5 && _KKSU_RoomDebug.x < 1.5)
        return indirect * KKSU_UnifiedExposure();
    // 2026-12-13: what the wet cornea gives back (4) and the drawn colour as it is lit (14), as the other surfaces show them
    if (_KKSU_RoomDebug.x > 3.5 && _KKSU_RoomDebug.x < 4.5)
        return cornea * KKSU_UnifiedExposure();
    if (_KKSU_RoomDebug.x > 13.5 && _KKSU_RoomDebug.x < 14.5)
        return albedo / KKSU_CameraExposure();
    // 0.10.64: the occlusion (2) and the first light (3: red its visibility, green n.l, blue a valid screen position) on the
    // eyes too, as on the face
    if (_KKSU_RoomDebug.x > 1.5 && _KKSU_RoomDebug.x < 2.5)
        return aoRaw.xxx / KKSU_CameraExposure();
    if (_KKSU_RoomDebug.x > 2.5 && _KKSU_RoomDebug.x < 3.5)
    {
        float3 to0;
        KKSU_LightAt(0, posWS, to0);
        return float3(visibility.x, saturate(dot(n, to0)), valid) / KKSU_CameraExposure();
    }
    return KKSU_Highlights(color * KKSU_UnifiedExposure());
}

// 0.10.35: a face overlay (eyelines, eyebrows, the eyeline's shadow: FaceOverlayPlus) under the room's light: the light the
// face takes at this point as the eye takes it above (every light with its ray-traced visibility, turned to where the head
// faces, its contact occlusion, and the light around with its occlusion), without the eye's wet cornea. On the game's
// shader the lines kept the game's own light and the night's exposure turned them white. Returns the picture's colour.
float3 KKSU_ShadeOverlayPhysical(float3 albedo, float3 posWS)
{
    albedo = KKSU_BaseTint(albedo) * (_KKSU_EyesAsFace > 0.0 ? _KKSU_EyesAsFace : 1.0);
    float2 uv = KKSU_ScreenUVOf(posWS);
    float valid = all(uv >= 0.0) && all(uv <= 1.0) ? 1.0 : 0.0;
    kksu_EyeDepth = KKSU_EyeDepthOf(posWS);
    KKSUSurface s = KKSU_NewSurface();
    s.worldPos = posWS;
    s.screenUV = uv;
    s.screenUVValid = valid;
    float3 viewDir = normalize(_WorldSpaceCameraPos.xyz - posWS);
    float3 n = _KKSU_HeadForward.w > 0.5 ? normalize(_KKSU_HeadForward.xyz) : viewDir;
    float4 visibility = valid > 0.5 ? KKSU_SurfaceVisibility(uv, posWS) : float4(1.0, 1.0, 1.0, 1.0);
    float aoRaw = KKSU_SampleAO(s);
    float ao = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.x));
    float contact = lerp(1.0, aoRaw, saturate(_KKSU_RoomAO.y));
    float3 direct = float3(0.0, 0.0, 0.0);
    int lights = (int)_KKSU_LightParams.x;
    [loop]
    for (int j = 0; j < 4; j++)
    {
        if (j >= lights)
            break;
        float3 toJ;
        float3 lj = KKSU_LightAt(j, posWS, toJ);
        if (max(lj.r, max(lj.g, lj.b)) <= 0.0)
            continue;
        float vj = dot(visibility, float4(j == 0 ? 1.0 : 0.0, j == 1 ? 1.0 : 0.0, j == 2 ? 1.0 : 0.0, j == 3 ? 1.0 : 0.0));
        direct += lj * KKSU_EyeHemisphere(n, toJ) * vj * contact;
    }
    float3 unusedR;
    float3 indirect = KKSU_FaceLightEven(KKSU_AroundFor(uv, valid, n, n, unusedR), uv, valid); // 0.10.64: as the face takes it
    float3 color = albedo * (direct + indirect * ao);
    if (_KKSU_RoomDebug.x > 0.5 && _KKSU_RoomDebug.x < 1.5)
        return indirect * KKSU_UnifiedExposure();
    return KKSU_Highlights(color * KKSU_UnifiedExposure());
}

// Modern anime (style 1): a two-tone shade with a soft terminator, the ray-traced shadow folded into the same terminator,
// a gentle gradient across the lit side, a darker and more saturated shadow side tinted per class (skin warm), faces
// flattened towards where the head faces (no realistic nose / cheek relief) with most cast shadow kept off by
// Koikatsu's face mask, a soft-edged stylised highlight, the material's own gloss band, a rim on the light side, ambient
// light (hemisphere now, ray-traced when it arrives), then exposure and the highlight roll-off.
float3 KKSU_ShadeAnime(KKSUSurface s)
{
    s.albedo = KKSU_BaseTint(s.albedo);
    int c = (int)clamp(_KKSU_Class, 0.0, 7.0);
    bool face = c == KKSU_CLASS_FACE;
    // 0.9.48: characters shaded as the room under unified lighting
    if (KKSU_PHYSICAL_CHARA)
        return KKSU_ShadePhysical(s, c, face);
    // the face takes the skin's row: one set of values for head and body, no seam at the neck (the face row stays free
    // as a slot). Face-only: the flattening and the cast-shadow mask below.
    int row = face ? KKSU_CLASS_SKIN : c;
    float4 A = _KKSU_ClassA[row];
    float4 B = _KKSU_ClassB[row];
    float4 C = _KKSU_ClassC[row];
    float4 D = _KKSU_ClassD[row];

    float3 n = s.normal;
    if (face)
    {
        // towards the head's forward, never darker than the face's own normal (KKSU_FlattenFace); unknown head: not bent
        if (_KKSU_HeadForward.w > 0.5)
            n = KKSU_FlattenFace(n, KKSU_FaceToward(s.worldPos), saturate(_KKSU_FaceNormal * max(s.faceMaskG, 0.5)), s.worldPos);
    }
    // 0.8.7: geometric light rules: the key light is a light of the scene, the one reaching the characters most
    // (_KKSU_CharaKey), with its ray-traced visibility; Koikatsu's x 0.6 as for its own light. Unity's key light (the
    // camera's studio light) only while there is none.
    float3 L = s.lightDir;
    float castShadow = s.castShadow;
    float3 keyLight = max(s.lightColor - s.ambientLight, 0.0);
    int charaKey = -1;
    float4 visibility = float4(1.0, 1.0, 1.0, 1.0);
    if (_KKSU_Unified.x > 0.5 && s.screenUVValid > 0.5)
        visibility = KKSU_SurfaceVisibility(s.screenUV, s.worldPos);
    if (_KKSU_Unified.x > 0.5 && _KKSU_CharaKey > 0.5)
    {
        charaKey = (int)(_KKSU_CharaKey - 0.5);
        float3 toKey;
        keyLight = KKSU_LightAt(charaKey, s.worldPos, toKey) * 0.600000024;
        L = toKey;
        castShadow = charaKey < 4 ? dot(visibility, float4(charaKey == 0 ? 1.0 : 0.0, charaKey == 1 ? 1.0 : 0.0, charaKey == 2 ? 1.0 : 0.0,
                                                           charaKey == 3 ? 1.0 : 0.0)) : 1.0;
    }
    float ndl = dot(n, L);
    float halfLambert = ndl * 0.5 + 0.5;
    float terminator = smoothstep(A.x - A.y, A.x + A.y, halfLambert);
    float cast = lerp(1.0, castShadow, saturate(A.w));
    if (face)
    {
        // 0.9.9: where the face mask keeps cast shadows off (hair, nose: anime faces have none), the face takes how much of the
        // light reaches the head (the head probe) instead of full light: in a building's shade the face is in shade too
        // (0.9.8 and before: a sunlit face on a shaded body)
        float headKey = charaKey >= 0 && charaKey < 4 && _KKSU_HeadReachOn > 0.5 ? _KKSU_HeadReach[charaKey] : 1.0;
        cast = lerp(cast, headKey, saturate(_KKSU_FaceShadow * max(s.faceMaskB, 0.6)));
    }
    float lit = min(terminator, cast) * s.drawnShadow;

    // the lit side is not one flat value: full light where the surface faces the light, 1 - D.x at the terminator
    float towardLight = saturate((halfLambert - A.x) / max(1.0 - A.x, 0.01));
    float litShade = lerp(1.0 - saturate(D.x), 1.0, towardLight);

    // 0.6.0: ray-traced ambient occlusion. Occlusion blocks light from the room, not the key light: mostly the shadow
    // side (lit by the room alone), a little of the lit side (Koikatsu's light carries its ambient). Faces keep it off
    // where they keep cast shadows off (the face mask), or the bangs would grey the forehead.
    float occlusion = KKSU_SampleAO(s);
    if (face)
        occlusion = lerp(occlusion, 1.0, saturate(_KKSU_FaceShadow * max(s.faceMaskB, 0.6)));
    float aoShadow = lerp(1.0, occlusion, saturate(_KKSU_AO.x));
    float aoLit = lerp(1.0, occlusion, saturate(_KKSU_AO.y));

    float luma = dot(s.albedo, float3(0.299, 0.587, 0.114));
    float3 shadowSide = saturate(luma + (s.albedo - luma) * (1.0 + C.w)) * C.rgb * A.z;
    // 0.7.0: Koikatsu's flat ambient (part of its light colour) scaled by what the rays see of the room here; 0.8.0 unified
    // lighting: the key light and the ray-traced indirect light, no flat ambient
    float3 indirectLight = KKSU_AmbientFor(s.screenUV, s.screenUVValid, s.ambientLight);
    float3 color;
    if (_KKSU_Unified.x > 0.5)
    {
        // 0.9.0: the scattered light lights the surface in its own colour on both sides of the terminator. 0.9.1: only light
        // that is there: the key light where it reaches, the scattered light (what the lights' light bounces off) everywhere;
        // no shade tone lit by a key light that does not reach (Koikatsu's shade is its light at a lower level: a base
        // brightness where no light comes). Skin scatters light under its surface: at the terminator and at the edge of a
        // cast shadow red reaches further into the shade than green, green than blue.
        bool skinLike = c == KKSU_CLASS_SKIN || face;
        // 0.9.13: skin under scattered light (sky, bounces: light from every side) takes the colour light gets after going
        // deeper under the surface: absorbed more, warmer and deeper than the albedo (multiple scattering), so a face in the
        // shade is no longer a flat near-white (Koikatsu's skin albedo is nearly white)
        float3 indirectAlbedo = skinLike ? pow(saturate(s.albedo), 1.35) : s.albedo;
        if (_KKSU_CharaKey > 0.5)
        {
            // 0.9.1: every light of the scene lights the character through its own terminator and its own ray-traced
            // visibility (the first four; the others unshadowed), summed. 0.8.7 - 0.9.0 lit it by one key light, chosen by
            // what reached the character: standing in a building's shadow the sun did not, another light became the key and
            // lit it unshadowed (the character looked sunlit in the shade, without its own shadows)
            float3 direct = float3(0.0, 0.0, 0.0);
            int lights = (int)_KKSU_LightParams.x;
            [loop]
            for (int j = 0; j < 8; j++)
            {
                if (j >= lights || (j >= 4 && _KKSU_Unified.x > 0.5)) // 0.9.48: lights 4 - 7 come with the ray-traced indirect light
                    break;
                float3 toJ;
                float3 lj = KKSU_LightAt(j, s.worldPos, toJ) * 0.600000024;
                if (max(lj.r, max(lj.g, lj.b)) <= 0.0)
                    continue;
                float hj = dot(n, toJ) * 0.5 + 0.5;
                float vj = j < 4 ? dot(visibility, float4(j == 0 ? 1.0 : 0.0, j == 1 ? 1.0 : 0.0, j == 2 ? 1.0 : 0.0, j == 3 ? 1.0 : 0.0)) : 1.0;
                float castJ = lerp(1.0, vj, saturate(A.w));
                if (face)
                {
                    // 0.9.9: the head's reach of this light where the face mask keeps cast shadows off (see above)
                    float headJ = j < 4 && _KKSU_HeadReachOn > 0.5 ? _KKSU_HeadReach[j] : 1.0;
                    castJ = lerp(castJ, headJ, saturate(_KKSU_FaceShadow * max(s.faceMaskB, 0.6)));
                }
                float3 termJ = skinLike ? float3(smoothstep(A.x - A.y - 0.14, A.x + A.y, hj), smoothstep(A.x - A.y - 0.05, A.x + A.y, hj),
                                                 smoothstep(A.x - A.y - 0.02, A.x + A.y, hj))
                                        : smoothstep(A.x - A.y, A.x + A.y, hj).xxx;
                float3 castRGB = skinLike ? pow(saturate(castJ), float3(0.55, 1.0, 1.15)) : castJ.xxx;
                float shadeJ = lerp(1.0 - saturate(D.x), 1.0, saturate((hj - A.x) / max(1.0 - A.x, 0.01)));
                direct += lj * min(termJ, castRGB) * shadeJ;
            }
            color = s.albedo * aoLit * direct * s.drawnShadow + indirectAlbedo * indirectLight * aoShadow;
        }
        else
        {
            float3 litRGB = lit.xxx;
            if (skinLike)
            {
                float3 terminatorRGB = float3(smoothstep(A.x - A.y - 0.14, A.x + A.y, halfLambert), smoothstep(A.x - A.y - 0.05, A.x + A.y, halfLambert),
                                              smoothstep(A.x - A.y - 0.02, A.x + A.y, halfLambert));
                float3 castRGB = pow(saturate(cast), float3(0.55, 1.0, 1.15));
                litRGB = min(terminatorRGB, castRGB) * s.drawnShadow;
            }
            color = s.albedo * litShade * aoLit * keyLight * litRGB + indirectAlbedo * indirectLight * aoShadow;
        }
    }
    else
        color = lerp(shadowSide * aoShadow, s.albedo * litShade * aoLit, lit) * (keyLight + indirectLight);

    // 0.8.0: unified lighting: the room's lights light the characters too, with their ray-traced visibility, each through
    // the same soft terminator, lit side only (the key light keeps drawing the two-tone shade); Koikatsu's x 0.6 as the key
    // (0.9.1: not when every light already lit it above)
    if (_KKSU_Unified.x > 0.5 && _KKSU_LightParams.w > 0.0 && s.screenUVValid > 0.5 && _KKSU_CharaKey < 0.5)
    {
        int count = (int)_KKSU_LightParams.x;
        int first = _KKSU_LightParams.y > 0.5 ? 1 : 0;
        float3 roomLight = float3(0.0, 0.0, 0.0);
        [loop]
        for (int k = 0; k < 8; k++)
        {
            if (k >= count || (k >= 4 && _KKSU_Unified.x > 0.5)) // 0.9.48: as above
                break;
            if (k < first || k == charaKey)
                continue;
            float3 toLight;
            float3 lc = KKSU_LightAt(k, s.worldPos, toLight);
            if (k < 4)
                lc *= visibility[k];
            roomLight += lc * smoothstep(A.x - A.y, A.x + A.y, dot(n, toLight) * 0.5 + 0.5);
        }
        color += s.albedo * litShade * aoLit * roomLight * (0.600000024 * _KKSU_LightParams.w);
    }
    // 0.9.45: metal (the class, or Koikatsu's metal mask per texel): little diffuse light of its own (a fifth of it kept: the
    // cards paint part of the metal's shading into the texture); the mirrored light below is its look
    float metal = _KKSU_Unified.x > 0.5 ? max(saturate(s.metal), c == KKSU_CLASS_METAL ? 1.0 : 0.0) : 0.0;
    color *= 1.0 - 0.8 * metal;
    float3 highlightLight = _KKSU_Unified.x > 0.5 ? keyLight : s.lightColor;

    // the style's hemisphere ambient: not under unified lighting (0.9.1: no light that is not there)
    if (_KKSU_Unified.x < 0.5)
    {
        float up = n.y * 0.5 + 0.5;
        float3 ambient = lerp(_KKSU_AmbientGround.rgb, _KKSU_AmbientSky.rgb, up) * _KKSU_AmbientSky.a;
        color += s.albedo * ambient * occlusion;
    }

    float3 h = normalize(L + s.viewDir);
    float spec = pow(saturate(dot(n, h)), max(B.y, 1.0));
    spec = smoothstep(0.35, 0.65, spec) * B.x * s.specMask * lit * KKSU_Or(_KKSU_Specular, 1.0);
    color += spec * highlightLight;
    // 0.9.1: under unified lighting the gloss and the rim are the key light's, only where it reaches
    color += s.gloss * s.glossColor * highlightLight * (_KKSU_Unified.x > 0.5 ? lit : lerp(0.35, 1.0, lit));

    float fresnel = pow(1.0 - saturate(dot(n, s.viewDir)), max(B.w, 0.5));
    float rim = smoothstep(0.45, 0.75, fresnel) * B.z * s.rimMask * saturate(ndl + 0.3) * KKSU_Or(_KKSU_Rim, 1.0);
    color += rim * highlightLight * lerp(s.albedo, 1.0, 0.5) * (_KKSU_Unified.x > 0.5 ? lit : 1.0);

    // 0.9.6: under unified lighting a surface also mirrors the light around it, not only the key light: Fresnel reflection
    // of the ray-traced light reaching it (sky, walls, ground; F0 0.04 for cloth, skin and hair, rising towards the edges),
    // and the material's gloss band lit by that light as well (dimmer than in the sun, not gone). Light that is there, so
    // characters in shade keep their edges and sheen
    float3 reflectionAdded = float3(0.0, 0.0, 0.0); // 0.9.46: for the debug view
    if (_KKSU_Unified.x > 0.5 && s.screenUVValid > 0.5)
    {
        // 0.9.46: at least 0.25 (75 degrees) for the Fresnel terms: the cards' cloth normal maps tip most of a garment's
        // normals towards or past the edge, and Fresnel there rose to the full grazing reflection over whole garments
        // (庄方宜's satin top and boots read as chrome)
        float nv = max(saturate(dot(n, s.viewDir)), 0.25);
        float schlick = 0.04 + 0.96 * pow(1.0 - nv, 5.0);
        // 0.9.7: weighted by the material's gloss (0.9.6's 0.5 - 1 laid a pale veil over matte cloth and dark leather in a
        // bright room), and the gloss band only on hair (Koikatsu's clothes gloss covers whole garments).
        // 0.9.10: leather, metal and gems mirror the ray-traced reflection itself (what is above, beside and below them:
        // sky bright, ground dark), Fresnel with F0 0.04 (metal: its own colour); the others the light around as before
        bool glossy = c == KKSU_CLASS_LEATHER || c == KKSU_CLASS_METAL || c == 6 || metal > 0.01 || s.sheen > 0.01;
        float4 mirrored = glossy ? KKSU_RTReflection(s.screenUV) : float4(0.0, 0.0, 0.0, 0.0);
        // 0.9.45: a metal reflects in its own colour, as bright as a metal is (gold, brass, steel reflect 50 - 95 %): the
        // card's colour is a toon albedo, two to three times darker; its hue kept, its brightness raised to at least 0.55
        float peak = max(s.albedo.r, max(s.albedo.g, s.albedo.b));
        // (0.9.46: not a PBR card's: its albedo is a real reflectance)
        float3 metalF0 = _KKSU_Pbr > 0.5 ? s.albedo : s.albedo / max(peak, 1e-3) * max(peak, 0.55);
        // where no traced reflection is there (yet), a metal mirrors the light around it in its colour
        reflectionAdded = indirectLight * metalF0 * metal * (1.0 - saturate(mirrored.a)) * aoShadow;
        color += reflectionAdded;
        if (mirrored.a > 0.01)
        {
            float3 f0 = lerp(float3(0.04, 0.04, 0.04), metalF0, metal);
            // 0.9.13: Fresnel with roughness (Schlick-roughness): a rough surface's grazing reflection rises only to its
            // smoothness (leather 0.6, metal 0.75, gems 0.9, as the plugin sends them to the rays), not to 1 (0.9.10 laid a
            // grey sky veil over black leather coats, whose curved sides face the camera at grazing angles)
            float smooth = c == KKSU_CLASS_LEATHER ? 0.6 : c == KKSU_CLASS_METAL ? 0.75 : 0.9; // 0.9.45: as sent to the rays again (leather 0.6, metal 0.75)
            smooth = lerp(smooth, s.metalSmooth, saturate(max(s.metal, s.sheen)));
            float3 fresnelRGB = f0 + (max(float3(smooth, smooth, smooth), f0) - f0) * pow(1.0 - nv, 5.0);
            float3 mirror = lerp(indirectLight * schlick * (1.0 - metal), mirrored.rgb * fresnelRGB, mirrored.a) * aoShadow;
            reflectionAdded += mirror;
            color += mirror;
        }
        else
        {
            // 0.9.19: hair cards stand at grazing angles everywhere (a card's normal is not the fibres'): their Fresnel
            // veil whitened dark hair once the shade was exposed right; hair keeps a third of it
            float veil = c == KKSU_CLASS_HAIR ? 0.3 : 1.0;
            color += indirectLight * schlick * (0.15 + 0.6 * saturate(s.specMask)) * aoShadow * veil;
        }
        if (c == KKSU_CLASS_HAIR)
            color += s.gloss * s.glossColor * indirectLight * 0.1 * aoShadow;
    }

    // 0.9.46: debug views (the render bot's diagnosis): 4 what the surface mirrors alone, 5 what it is (red metal, green
    // sheen, blue its class / 7)
    if (_KKSU_RoomDebug.x > 3.5 && _KKSU_RoomDebug.x < 4.5)
        return reflectionAdded * KKSU_UnifiedExposure();
    if (_KKSU_RoomDebug.x > 4.5 && _KKSU_RoomDebug.x < 5.5)
        return float3(metal, saturate(s.sheen), c / 7.0) / KKSU_CameraExposure();
    // 6: the raw traced reflection buffer here (rgb x its coverage), whatever the material
    if (_KKSU_RoomDebug.x > 5.5 && _KKSU_RoomDebug.x < 13.5)
    {
        float4 raw = s.screenUVValid > 0.5 ? KKSU_RTReflection(s.screenUV) : float4(1.0, 0.0, 1.0, 1.0);
        return raw.rgb * raw.a * KKSU_UnifiedExposure();
    }
    color *= (_KKSU_Tone.x > 0.0 ? _KKSU_Tone.x : 1.0) * KKSU_UnifiedExposure();
    return KKSU_Highlights(color) * s.lines;
}

#endif
