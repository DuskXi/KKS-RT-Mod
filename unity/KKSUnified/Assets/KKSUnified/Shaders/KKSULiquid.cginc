// KKS RT Bridge, the liquid line: how a shader reads the liquid lying on its surface (docs/liquid, the interface: the shader side).
//
// The wetness atlas (P1; while there is none _KKSU_WetAtlasOn is 0 and everything here reads dry): one texture the bridge
// writes on the GPU (the same one the ray-traced hits read), every participating mesh owning one rectangle of it, addressed
// by the mesh's own texture coordinates: uv0 for the characters, uv1 (the lightmap's, unique) for the room's meshes that have it:
//   r  clear film thickness on the surface, micrometres (water, oil, clear liquids)
//   g  turbid film thickness on the surface, micrometres (milky, opaque liquids: the type's film: turbid)
//   b  how soaked the material is, 0 dry .. 1 saturated (its wetting profile's capacity)
//   a  dried residue, micrometres of dry matter (what a turbid film leaves as it evaporates: its liquid's solids, the
//      non-volatile volume fraction, times the film dried)
// The atlas is half floats on the high tier, 8 bits on the others (the films and the residue log2-encoded: um = 2^(10 v) - 1,
// up to ~1 mm):
// _KKSU_WetAtlasEncoding says which; KKSU_SampleWetness decodes both.
// Per renderer (its MaterialPropertyBlock, set by the bridge): _KKSU_WetRect xy scale, zw offset (atlas uv = frac(uv) * xy + zw;
// xy = 0: no rectangle, dry) and _KKSU_WetUV (0 uv0, 1 uv1).
// What a shader does with it (darkening, a film's specular, thin cloth turning see-through) is the shader's own: the
// wetting profiles in the rule packs (wetTransparency, filmRoughness, an optional measured wetDarkening; the liquid type's ior) say how each material class
// behaves; Jensen, Legakis & Dorsey 1999 and Lekner & Dorf 1988 give the physics of the darkening.
#ifndef KKSU_LIQUID_INCLUDED
#define KKSU_LIQUID_INCLUDED

Texture2D _KKSU_WetAtlas;
float4 _KKSU_WetAtlasSize;    // x width, y height, z 1 / width, w 1 / height
float _KKSU_WetAtlasOn;       // 1 while the bridge writes it
float _KKSU_WetAtlasEncoding; // 0 half floats (micrometres), 1 8 bits (films log2-encoded)
float4 _KKSU_WetRect;         // per renderer: xy scale, zw offset in the atlas (xy 0: none)
float _KKSU_WetUV;            // per renderer: 0 uv0, 1 uv1

struct KKSUWetness
{
    float clearFilm;  // micrometres
    float turbidFilm; // micrometres
    float soaked;     // 0..1
    float residue;    // micrometres of dry matter
    float residueFiltered; // the same as the texels blend it, without the contact line's cut (a trace written back is smooth)
};

// micrometres (a value that is not finite: none; the host keeps none in the atlas, this guards what reads it)
float KKSU_WetFilm(float v)
{
    float um = _KKSU_WetAtlasEncoding > 0.5 ? exp2(v * 10.0) - 1.0 : max(v, 0.0);
    return isfinite(um) ? um : 0.0;
}

// the liquid at this point of the surface (uv0, uv1: the mesh's first and second texture coordinates as the vertex has them;
// the renderer's _KKSU_WetUV picks); wet: how far inside the films' (x) and the residue's (y) contact lines, the bilinear
// weight of their wet texels (over 1 um; for the edges, KKSU_FilmEdgeInside). The films' and the residue's thickness are their
// meniscus's: the filtered thickness times saturate(2 wet - 1), 0 at the contact line (wet 1/2), rising over half a texel to the
// texels' own (the skin's KKSU_SkinFilmWet, Skin/KKPNormals.cginc: the atlas cannot resolve the edge's shape, it is rebuilt)
KKSUWetness KKSU_SampleWetnessEdges(float2 uv0, float2 uv1, out float2 wet)
{
    KKSUWetness w;
    w.clearFilm = 0.0;
    w.turbidFilm = 0.0;
    w.soaked = 0.0;
    w.residue = 0.0;
    w.residueFiltered = 0.0;
    wet = float2(0.0, 0.0);
    if (_KKSU_WetAtlasOn < 0.5 || _KKSU_WetRect.x <= 0.0 || _KKSU_WetRect.y <= 0.0)
        return w;
    float2 uv = _KKSU_WetUV > 0.5 ? uv1 : uv0;
    // half a texel in from the rectangle's edges: the neighbours' rectangles never bleed in
    float2 inner = frac(uv) * (_KKSU_WetRect.xy - _KKSU_WetAtlasSize.zw) + _KKSU_WetRect.zw + 0.5 * _KKSU_WetAtlasSize.zw;
    float2 p = inner * _KKSU_WetAtlasSize.xy - 0.5;
    int2 p0 = int2(floor(p)); float2 f = p - floor(p); int2 last = int2(_KKSU_WetAtlasSize.xy) - 1;
    float4 t00 = _KKSU_WetAtlas.Load(int3(clamp(p0, int2(0, 0), last), 0));
    float4 t10 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(1, 0), int2(0, 0), last), 0));
    float4 t01 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(0, 1), int2(0, 0), last), 0));
    float4 t11 = _KKSU_WetAtlas.Load(int3(clamp(p0 + int2(1, 1), int2(0, 0), last), 0));
    float4 t = lerp(lerp(t00, t10, f.x), lerp(t01, t11, f.x), f.y);
    float4 films = step(1.0, float4(KKSU_WetFilm(t00.r) + KKSU_WetFilm(t00.g), KKSU_WetFilm(t10.r) + KKSU_WetFilm(t10.g),
                                    KKSU_WetFilm(t01.r) + KKSU_WetFilm(t01.g), KKSU_WetFilm(t11.r) + KKSU_WetFilm(t11.g)));
    float4 residues = step(1.0, float4(KKSU_WetFilm(t00.a), KKSU_WetFilm(t10.a), KKSU_WetFilm(t01.a), KKSU_WetFilm(t11.a)));
    wet = float2(lerp(lerp(films.x, films.y, f.x), lerp(films.z, films.w, f.x), f.y),
                 lerp(lerp(residues.x, residues.y, f.x), lerp(residues.z, residues.w, f.x), f.y));
    float2 meniscus = saturate(2.0 * wet - 1.0);
    w.clearFilm = KKSU_WetFilm(t.r) * meniscus.x;
    w.turbidFilm = KKSU_WetFilm(t.g) * meniscus.x;
    w.soaked = saturate(t.b);
    w.residue = KKSU_WetFilm(t.a) * meniscus.y;
    w.residueFiltered = KKSU_WetFilm(t.a);
    return w;
}

KKSUWetness KKSU_SampleWetness(float2 uv0, float2 uv1)
{
    float2 wet;
    return KKSU_SampleWetnessEdges(uv0, uv1, wet);
}

// the characters (uv0 only)
KKSUWetness KKSU_SampleWetness(float2 uv0)
{
    return KKSU_SampleWetness(uv0, uv0);
}

// how much of a surface a film of this thickness covers, against the surface's own roughness height (micrometres): a film
// thinner than the bumps only fills the hollows
float KKSU_FilmCover(float filmMicrometres, float roughnessMicrometres)
{
    return saturate(filmMicrometres / max(roughnessMicrometres, 1e-3));
}

// how much of the pixel is inside a film or a residue, from how far inside its contact line (wet, KKSU_SampleWetnessEdges): the
// contour at wet 1/2, antialiased over the pixel; within a layer 1. The skin's KKSU_SkinFilmEdge (skin line, Skin/KKPNormals.cginc),
// here for the clothes and hair (the main line, cloth-wet, 2026-11-04: a one-texel drop's bilinear pyramid against a thin relief
// was a white square a texel across). Its thickness up to the contour is the meniscus's (the samples' own): it thins to nothing
// there (2026-11-14; at least half the thickest texel's before, a milky layer all but opaque at its edge - white stickers).
// Uniform control flow (fwidth)
float KKSU_FilmEdgeInside(float wet)
{
    return saturate((wet - 0.5) / max(fwidth(wet), 1e-3) + 0.5);
}

// moved here from Skin/KKPNormals.cginc unchanged (the main line, cloth-wet: clothes and hair read the same film as the skin)
// a Kubelka-Munk slab (S, K per mm) thicknessMm thick over a ground of albedo `under`
// the slab alone: its reflectance R and transmittance T for diffuse light
void KKSU_KubelkaMunkSlab(float thicknessMm, float3 S, float3 K, out float3 R, out float3 T)
{
    S = max(S, 1e-6);
    K = max(K, 1e-7); // a = 1 + K / S > 1: b and T stay finite
    float3 a = 1.0 + K / S;
    float3 b = sqrt(a * a - 1.0);
    float3 x = b * S * thicknessMm;
    float3 denom = a * sinh(x) + b * cosh(x);
    R = sinh(x) / denom;
    T = b / denom;
}

float3 KKSU_KubelkaMunkLayer(float3 under, float thicknessMm, float3 S, float3 K)
{
    float3 R, T;
    KKSU_KubelkaMunkSlab(thicknessMm, S, K, R, T);
    float3 rg = saturate(under);
    return R + T * T * rg / max(1.0 - R * rg, 1e-3);
}

// the turbid film's optics, the liquid's in the rule packs as the liquid line hands them over for the atlas's turbid liquid:
// xyz sigma_a (per mm), w its index; and xyz sigma_s'. Unset (0): semen's coagulum (rules/kksrt-default/body-fluids.yaml)
float4 _KKSU_WetFilmTurbid;
float4 _KKSU_WetFilmTurbidScatter;

// a surface's colour under the turbid film turbidMicrometres thick (Kubelka-Munk over it: K = 2 sigma_a, S = 3/4 sigma_s' -
// 1/4 sigma_a, as LiquidSurface.shader); the skin's KKSU_SkinFilmAlbedo and the clothes' and hair's KKSU_ApplyWetness
float3 KKSU_LiquidLayer(float3 under, float turbidMicrometres)
{
    if (turbidMicrometres <= 0.1)
        return under;
    float3 sa = _KKSU_WetFilmTurbid.xyz, ss = _KKSU_WetFilmTurbidScatter.xyz;
    if (dot(ss, float3(1.0, 1.0, 1.0)) <= 0.0)
    {
        sa = float3(0.00034, 0.00006, 0.00076);
        ss = float3(1.10, 1.20, 1.32); // semen's coagulum (rules/kksrt-default/body-fluids.yaml, the top of the estimate's range, 2026-11-04)
    }
    return KKSU_KubelkaMunkLayer(under, turbidMicrometres * 0.001, 0.75 * ss - 0.25 * sa, 2.0 * sa);
}

#endif
