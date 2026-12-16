#ifndef KKSU_CLOTH_WET_INC
#define KKSU_CLOTH_WET_INC

// KKS RT Bridge, stage 2 (the main line: clothes and hair): what the liquid on and in a cloth or a lock of hair does to its
// look, read from the liquid line's wetness atlas (KKSULiquid.cginc). Until 0.10.81 only the skin read it: clothes
// showed the particle surface alone (drops in flight or standing), never what had spread over or soaked into the fabric (a
// live test of plan A, 2026-11-03: semen on clothes looked far too thin). Per pixel:
// - soaked fabric (b, 0..1) and a clear film (r, micrometres): darker and deeper in colour, the liquid's index against the
//   fibres' (Lekner & Dorf 1988, as Jensen, Legakis & Dorsey 1999 use it: KKSU_WetAlbedo); the profile's measured
//   wetDarkening in place of it when it has one;
// - a turbid film (g, micrometres: semen's coagulum, milky liquids): a Kubelka-Munk layer over the fibres as seen in the
//   liquid, under the liquid's surface, with the liquid's own sigma_s' and sigma_a from the rule packs (KKSULiquidOptics.cginc,
//   the same optics as the skin and LiquidSurface; the order of the layers: below);
// - either film: its own smooth specular lobe over the cloth's (KKSUSurface.liquidFilm, the film lobe of KKSU_ShadePhysical:
//   water's F0, the profile's filmRoughness), where it is thick enough to cover the yarn's relief (KKSU_FilmCover);
// - dried residue (a, micrometres of dry matter): the film's own scatterers left on the fibres (below);
// - a sheer cloth soaked lets more through (the profile's wetTransparency): KKSU_WetSeeThrough for the alpha shaders.
// _KKSU_WetLook, per material from its wetting profile (ClothWet.cs): x wetTransparency, y filmRoughness (perceptual),
// z measured wetDarkening (< 0: none, worked out), w its profile was found (0: the defaults below).
float4 _KKSU_WetLook;

// how high a woven fabric's yarn crowns stand over its hollows, micrometres: a film thinner than this only fills the hollows
static const float KKSU_CLOTH_RELIEF_UM = 40.0;
// hair: a film between and over the fibres (about one fibre's diameter)
static const float KKSU_HAIR_RELIEF_UM = 70.0;

// The order of the layers (cloth-wet2, the skin line's note, as their skin under a liquid: KKPNormals.cginc KKSU_SkinUnderLiquid).
// From the fibres up: the fibres as seen from inside the liquid (the ground), the turbid layer over them (Kubelka-Munk), the
// liquid's surface to the air once, on top of everything. cloth-wet fe2fff8 put that surface under the turbid layer (it was inside
// KKSU_WetAlbedo, and the turbid layer went over its result).
// The ground: Lekner & Dorf 1988 take a rough surface's albedo A as the same in air and in a liquid (a fibre surface: its own
// A); with a measured wetDarkening, the ground that gives the measured colour through the liquid's surface (its inverse).
// The liquid's surface: diffuse light coming up is turned back ri of it (total internal reflection beyond the critical angle)
// for another bounce on the ground: R_seen = (1 - ri) R / (1 - ri R), each bounce taking the colour again (darker, more
// saturated). ri from the diffuse Fresnel fit (Egan & Hilgeman 1979, as Jensen et al. 2001 give it): 0.475 for water (1.333),
// 0.485 for semen (1.344). The surface and its ri: KKSU_LiquidTopInterface / KKSU_DiffuseInternalReflectance
// (KKSULiquidOptics.cginc, shared with the skin, skin line eee1a69).
// The way in: light from all around loses Fd at the liquid's surface, its hemispherical average reflectance, Fd = 1 -
// (1 - ri) n^2 (0.065 for water, 0.070 for semen): Lekner & Dorf's own (1 - Fd). The film lobe of KKSU_ShadePhysical takes
// its Fresnel at the view's angle (about 0.02 head-on) off the diffuse, which is not this (2026-11-03, the skin line's
// correction, skin-liquid fb0ca2b: without (1 - Fd) a thin film came out about 5 % lighter than the dry surface around it,
// pale stains on the belly; soaked white cotton 0.673 for 0.627). Overlap with the view's Fresnel: about 2 % head-on

// what the light that went in through the liquid's surface and came back up through it leaves of a layer's reflectance from
// inside (R, its ground with it)
float3 KKSU_WetThroughSurface(float3 R, float n)
{
    n = max(n, 1.0001);
    float fd = saturate(1.0 - (1.0 - KKSU_DiffuseInternalReflectance(n)) * n * n);
    return (1.0 - fd) * KKSU_LiquidTopInterface(R, n);
}

// its inverse: the reflectance from inside the liquid that is `seen` from the air
float3 KKSU_WetUnderSurface(float3 seen, float n)
{
    n = max(n, 1.0001);
    float ri = KKSU_DiffuseInternalReflectance(n);
    float fd = saturate(1.0 - (1.0 - ri) * n * n);
    seen = saturate(seen / max(1.0 - fd, 1e-3));
    return seen / max(1.0 - ri + ri * seen, 1e-3);
}

// Lekner & Dorf: a rough surface of albedo A soaked or under a clear liquid of index n, as seen from the air
float3 KKSU_WetAlbedo(float3 A, float n)
{
    return KKSU_WetThroughSurface(A, n);
}

// the cloth's (or hair's) colour, film and see-through share from the liquid at uv0. relief: the surface's relief in
// micrometres. Returns how soaked it is (0..1)
float KKSU_ApplyWetness(inout KKSUSurface s, float2 uv0, float relief)
{
    float2 wet;
    KKSUWetness w = KKSU_SampleWetnessEdges(uv0, uv0, wet);
    // 2026-11-04: the films' and the residue's edges as contours (KKSU_FilmEdgeInside), taken here in uniform control flow;
    // each film's cover inside them from its share of the thickness (a one-texel drop was a square plateau). 2026-11-14: that
    // thickness the meniscus's, thinning to nothing at the contour (KKSU_SampleWetnessEdges), the colour's too
    float filmHere = w.clearFilm + w.turbidFilm;
    float filmInside = KKSU_FilmEdgeInside(wet.x);
    float filmThickness = filmHere;
    float residueInside = KKSU_FilmEdgeInside(wet.y);
    // (derivatives: here, in uniform control flow) the dried trace's thickness as the texels blend it, its slope over the
    // surface (micrometres per metre) and a pixel's size
    float residueSmooth = w.residueFiltered;
    float2 residueSlope = float2(ddx(residueSmooth) / max(length(ddx(s.worldPos)), 1e-7), ddy(residueSmooth) / max(length(ddy(s.worldPos)), 1e-7));
    float pixelMm = 0.5 * (length(ddx(s.worldPos)) + length(ddy(s.worldPos))) * 1000.0;
    float residueThickness = w.residue;
    if (w.clearFilm <= 0.1 && w.turbidFilm <= 0.1 && w.soaked <= 0.001 && w.residue <= 0.1 && residueSmooth <= 0.05)
        return 0.0;
    float turbidShare = filmHere > 0.0 ? w.turbidFilm / filmHere : 0.0;
    float3 dry = s.albedo;
    // soaked, or under a clear film over the relief: the liquid against the fibres. Its index: the turbid liquid's at this
    // texel when the atlas says which (KKSULiquidOptics.cginc), else the clear liquid's as the bridge hands it over, else water's
    float clearCover = filmInside * KKSU_FilmCover(filmThickness * (1.0 - turbidShare), relief);
    float wetness = max(w.soaked, clearCover);
    int turbidType = KKSU_WetTurbidType(uv0, uv0);
    KKSULiquidOptics turbid = KKSU_TurbidOptics(turbidType);
    float n = turbidType >= 0 ? turbid.ior : _KKSU_WetFilmClear.w > 1.0 ? _KKSU_WetFilmClear.w : 1.333;
    // the fibres as seen from inside the liquid (the ground: above)
    bool measured = _KKSU_WetLook.z >= 0.0 && _KKSU_WetLook.w > 0.5;
    float3 ground = measured ? KKSU_WetUnderSurface(dry * saturate(_KKSU_WetLook.z), n) : saturate(dry);
    s.albedo = lerp(dry, KKSU_WetThroughSurface(ground, n), saturate(wetness));
    // a turbid film over it, as it covers the relief: Kubelka-Munk with the liquid's own coefficients over the ground in the
    // liquid (a film on the fibres wets the fibres it lies on), then the liquid's surface (its own index)
    float turbidCover = filmInside * KKSU_FilmCover(filmThickness * turbidShare, relief);
    if (w.turbidFilm > 0.1)
    {
        float3 groundInTurbid = measured ? KKSU_WetUnderSurface(dry * saturate(_KKSU_WetLook.z), turbid.ior) : saturate(dry);
        float3 seen = KKSU_WetThroughSurface(KKSU_TurbidFilmAlbedo(groundInTurbid, w.turbidFilm, turbid), turbid.ior);
        s.albedo = lerp(s.albedo, seen, turbidCover);
    }
    // dried residue. 2026-12-14, as the real thing on fabric is described: a patch dries to an even change of colour inside,
    // concentric lines at its outer edge only, and no strong white - semen liquefies and loses its white before it is dry.
    // - inside: the dry film (proteins, sugars; n about 1.5, estimated) coats the fibres as a varnish does, as far as it
    //   fills the relief: the fibres seen through it (KKSU_WetThroughSurface), darker and deeper in colour, not whiter;
    // - what still scatters is the liquefied liquid's (the pack's semen.thin against semen: 0.042 of the coagulum's
    //   sigma_s'), and drying carries it to the contact line (the coffee-ring flow; the line recedes in jumps: a few
    //   lines). There the patch's scatterers stand about ten times as dense (a 10 mm patch into a rim 0.25 mm wide;
    //   estimated), fading inwards over the edge band the atlas resolves (half a texel).
    // Before: the coagulum's own Kubelka-Munk layer over the whole patch (white squares on her belt, renders
    // 20261214_113041); until then a fixed matte colour (0.78, 0.76, 0.68) at 0.8, earth-grey on a grey skirt
    // 2026-12-14, later: as a varnish it darkened the cloth and read as a water mark (a water
    // stain, renders 20261214_115242). Dry, the film is not a liquid on the fibres: without its water it stands
    // against air (n 1.5 to 1, not to 1.33), cracked and grainy, and scatters as a thin pale veil - the fibres are not
    // seen deeper through it. Its reduced scattering per mm of dry matter: 8.5 (estimated: a veil of about 0.1 over a
    // dark cloth at the 22 um a held film leaves; no measurement found), white (grains far over the wavelength), the
    // liquid's own absorption at its solids' density. At the contact line up to five times as thick, in lines (above)
    // 2026-12-14, the lines again: measured from the texels' contact line they were straight bars along the texels' edges
    // (her belt, renders 20261214_131538). A trace is written back smooth (LiquidTraces: a binomial filter), so its
    // thickness as the texels blend it falls to nothing over a texel or two in round contours: the veil is that thickness
    // (no cut at a contact line), and a point's distance inside the edge is its thickness over its slope. A line every
    // 0.6 mm fading over 0.7 mm (estimated from a description of the real thing), each as thick as the trace is a millimetre in
    // (the slope x 1 mm, 40 um at most); their mean where a pixel cannot hold one
    float residueCover = residueInside * KKSU_FilmCover(residueThickness, relief);
    if (residueSmooth > 0.05)
    {
        float perMm = length(residueSlope) * 0.001; // micrometres per millimetre
        float insideMm = residueSmooth / max(perMm, 1e-3);
        float banded = pow(0.5 + 0.5 * cos(6.2832 * insideMm / 0.6), 4.0);
        float lines = lerp(banded, 0.2734, saturate(pixelMm / 0.3)) * exp(-insideMm / 0.7);
        float dryUm = residueSmooth + lines * min(perMm, 40.0);
        KKSULiquidOptics crust = turbid;
        crust.sigmaS = float3(8.5, 8.5, 8.5);
        crust.sigmaA = turbid.sigmaA / 0.055;
        s.albedo = KKSU_TurbidFilmAlbedo(s.albedo, dryUm, crust);
    }
    // the film's own lobe: where a film covers the relief, over the cloth's (the profile's film roughness; 0.05 unset)
    float filmCover = max(clearCover, turbidCover) * (1.0 - residueCover);
    float filmRough = _KKSU_WetLook.w > 0.5 ? saturate(_KKSU_WetLook.y) : 0.05;
    if (filmCover > s.liquidFilm.x)
        s.liquidFilm = float2(filmCover, 1.0 - filmRough);
    return saturate(w.soaked);
}

// a sheer cloth's cover (alpha) as it soaks: the profile's wetTransparency of what was opaque gets through when saturated
float KKSU_WetSeeThrough(float alpha, float soaked)
{
    float through = _KKSU_WetLook.w > 0.5 ? saturate(_KKSU_WetLook.x) : 0.0;
    return alpha * (1.0 - through * saturate(soaked));
}

#endif
