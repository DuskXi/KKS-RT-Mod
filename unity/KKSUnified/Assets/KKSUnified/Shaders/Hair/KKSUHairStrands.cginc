#ifndef KKSU_HAIR_STRANDS_INC
#define KKSU_HAIR_STRANDS_INC

// 0.10.58 (stage 2, hair): strands on hair drawn as one block (a mesh whose texture holds little or no strand detail:
// 2026-11-02, some hair is one block, and wants more than a strand texture on its surface). Real hair is locks of fibres lying over one another:
// each lock round in section (its light falls off across it), the gaps between locks deeper and darker, the locks under
// them showing through the gaps and sliding as the view turns, every lock's fibres at a slightly different angle (the
// highlight breaks into strands), and the outline frayed into tips. Made here per pixel along the card's fibre direction
// (the bitangent, as Koikatsu's own gloss band), across it in the texture's u:
// - two layers of locks: the top one, and one under it at about half a lock's width deeper, offset by parallax (the view's
//   tilt across the fibres), seen through the top layer's gaps, darker by the gap's occlusion;
// - in each lock a round section (the normal tilted across it), its own small tilt of the fibres (the highlight's shift),
//   its own shade of the colour; finer strands inside it the same, weaker;
// - at the outline (the surface turned away from the view) lock tips cut out.
// Faded out where a lock gets narrower than about a pixel and a half (no shimmer far off), and where the texture already
// has strand detail of its own (its fine contrast against a blurred mip), so drawn hair keeps its look.
// _KKSU_HairStrands: the strength (0 off), set by the plugin.

float _KKSU_HairStrands;

// 0.10.82: which way the fibres run in the texture, texture island by texture island (the plugin, HairFibres.cs: each
// island's own painted lines and the angel ring's coordinates uv1, both read from the card's own mesh and texture), on each
// vertex in uv3: a unit vector along the fibres in uv0's space, (0, 0) where no way is known. 0.10.79 - 0.10.81 took one way
// for a whole material, u or v: an atlas with some locks packed turned (黍's) had no one way and lost its strands, and a
// lock at a slant drew stripes across itself. Out: the pattern's coordinates (x across the fibres, y along them) and the
// fibres' world direction (the mesh's tangent frame turned to that way); unknown: v and the bitangent, Koikatsu's own
// convention for its highlight, and no strands (the caller passes them no strength)
bool KKSU_FibreWay(float2 fibre, float2 uv, float3 tanWS, float3 bitanWS, out float2 patternUV, out float3 fibreWS)
{
    bool known = dot(fibre, fibre) > 0.25;
    float2 d = known ? normalize(fibre) : float2(0.0, 1.0);
    patternUV = float2(d.y * uv.x - d.x * uv.y, dot(uv, d));
    fibreWS = normalize(tanWS * d.x + bitanWS * d.y);
    return known;
}

// the plugin's way from a mesh's uv3: only where z carries its mark (0.6180339; HairFibres.Mark), else none. A mesh may have a
// uv3 of its own (cf_hair_f_303_00: some other data), left as it is by the plugin: read as a way it drew strands at any angle
float2 KKSU_FibreFromUv3(float4 uv3)
{
    return abs(uv3.z - 0.6180339) < 1e-4 ? uv3.xy : float2(0.0, 0.0);
}

// debug view 21: the way per pixel, red along u, green along v, between them yellow; blue none
float3 KKSU_FibreDebug(float2 fibre)
{
    return dot(fibre, fibre) > 0.25 ? float3(abs(normalize(fibre)), 0.05) : float3(0.05, 0.1, 1.0);
}

float KKSU_StrandHash(float x)
{
    return frac(sin(x * 12.9898 + 78.233) * 43758.5453);
}

float KKSU_StrandNoise(float x)
{
    float i = floor(x), f = frac(x);
    float u = f * f * (3.0 - 2.0 * f);
    return lerp(KKSU_StrandHash(i), KKSU_StrandHash(i + 1.0), u);
}

// one layer of locks at coordinate w (locks wide 1): the position across the lock (0..1), its id, how much of it is there
// (thin at its sides, some locks thinner than others)
void KKSU_StrandLayer(float w, float seed, out float across, out float id, out float cover)
{
    id = floor(w) + seed;
    across = frac(w);
    float width = 0.75 + 0.25 * KKSU_StrandHash(id * 1.37); // some locks narrower than their cell
    float side = abs(across - 0.5) * 2.0;                     // 0 in the middle, 1 at the cell's edges
    cover = 1.0 - smoothstep(width - 0.25, width, side);
}

// uv: the hair's texture coordinates; nShade: the normal-mapped normal; nGeom: the mesh normal; T: the fibres' direction;
// v: towards the camera; detail: the texture's own fine contrast (0 none). Out: the normal and fibre direction to shade
// with, the occlusion of the light around in the gaps, a multiplier on the colour, and clip < 0 where a tip is cut away
void KKSU_HairStrands(float2 uv, float3 nShade, float3 nGeom, float3 T, float3 v, float detail,
                      out float3 nOut, out float3 tOut, out float occlusion, out float tint, out float clipValue)
{
    nOut = nShade;
    tOut = T;
    occlusion = 1.0;
    tint = 1.0;
    clipValue = 1.0;
    float strength = saturate(_KKSU_HairStrands) * saturate(1.0 - detail * 5.0);
    if (strength <= 0.001)
        return;
    float3 across3 = cross(nGeom, T);
    float al = dot(across3, across3);
    if (al < 1e-6)
        return;
    across3 *= rsqrt(al);

    const float locks = 70.0, strands = 330.0; // per unit of u
    // the locks wander a little along their length
    float drift = (KKSU_StrandNoise(uv.y * 3.0 + uv.x * 5.0) - 0.5) * 0.8;
    float wBase = (uv.x + drift / locks) * locks;
    // locks of uneven width: the coordinate warped by a slower noise across them (a regular spacing read as stripes)
    float wTop = wBase + (KKSU_StrandNoise(wBase * 0.29 + 3.7) - 0.5) * 1.6;
    // parallax: the layer under shifts across by the view's tilt across the fibres times its depth (half a lock)
    float vn = max(dot(v, nGeom), 0.25);
    float tilt = clamp(dot(v, across3) / vn, -3.0, 3.0);
    float wUnder = wBase + 0.5 + tilt * 0.5 + (KKSU_StrandNoise(wBase * 0.23 + 41.0) - 0.5) * 1.6 +
                   (KKSU_StrandNoise(uv.y * 2.0 + 17.0) - 0.5) * 0.5;

    // too fine to draw: fade out (about 1.5 pixels a lock)
    float footprint = fwidth(wTop);
    float lockFade = saturate(1.0 - (footprint - 0.35) / 0.35);
    if (lockFade <= 0.0)
        return;
    strength *= lockFade;

    float aTop, idTop, coverTop, aUnder, idUnder, coverUnder;
    KKSU_StrandLayer(wTop, 0.0, aTop, idTop, coverTop);
    KKSU_StrandLayer(wUnder, 913.0, aUnder, idUnder, coverUnder);
    // what is seen: the top lock, or through its gap the one under it, or the gap's shadow
    float seenTop = coverTop;
    float seenUnder = (1.0 - coverTop) * coverUnder;
    float gap = (1.0 - coverTop) * (1.0 - coverUnder);
    float a = seenTop > seenUnder ? aTop : aUnder;
    float id = seenTop > seenUnder ? idTop : idUnder;
    // the lock's round section: the normal turned across it (about +-15 degrees at its sides: more read as ribbing)
    float roundness = (a - 0.5) * 0.55;
    // finer strands inside the lock: a smooth noise across them, not a period (a period read as pinstripes)
    float wFine = (uv.x + drift / locks * 0.5) * strands + KKSU_StrandNoise(uv.y * 9.0 + id) * 0.7;
    float fineFade = saturate(1.0 - (fwidth(wFine) - 0.35) / 0.35);
    float fine = KKSU_StrandNoise(wFine) - 0.5;
    float fineId = floor(wFine);
    roundness += (KKSU_StrandNoise(wFine + 0.5) - KKSU_StrandNoise(wFine - 0.5)) * 0.25 * fineFade;
    nOut = normalize(nShade + across3 * roundness * strength);
    // each lock's (and strand's) fibres at their own slight angle: the highlight breaks along the strands
    float jitter = (KKSU_StrandHash(id * 3.11) - 0.5) * 0.16 + (KKSU_StrandHash(fineId * 1.93) - 0.5) * 0.08 * fineFade;
    tOut = normalize(T + nShade * jitter * strength);
    // the light around: full on a top lock, less on the one under it, least in a gap; a groove between fine strands
    float under = seenUnder + gap;
    occlusion = lerp(1.0, 1.0 - 0.35 * seenUnder - 0.65 * gap - 0.15 * fineFade * saturate(-fine * 2.0), strength);
    // each lock its own shade of the colour, the one under a little darker
    float shade = 1.0 + (KKSU_StrandHash(id * 7.77) - 0.5) * 0.22 + fine * 0.14 * fineFade;
    tint = lerp(1.0, shade * (1.0 - 0.15 * under), strength);
    // the outline frayed: where the surface turns away, lock tips (and some strands) cut out
    float edge = 1.0 - saturate(abs(dot(nGeom, v)) / 0.3);
    if (edge > 0.0)
    {
        float tipLength = 0.35 + 0.65 * KKSU_StrandHash(id * 2.71) * (0.6 + 0.4 * KKSU_StrandHash(fineId * 4.13));
        clipValue = tipLength - edge * strength * (gap + 0.6 * (1.0 - coverTop) + 0.45);
    }
}

// ---- 0.10.76 (stage 2, hair): the strands in depth (2026-11-03: strands, not a block with a few lines drawn on it,
// and with depth - an optical distance between the strands - without the load on the renderer that leaves are).
// The card is taken as a slab about a lock wide in depth: three layers of locks over the bulk of the hair. The view goes
// into it and meets the layers at its own slant (parallax: they slide across one another as the view turns); what it sees
// of each layer is its cover times what the layers above left open. Each layer is lit through the layers above it on the
// way to each light (KKSU_HairSlabLight, in KKSU_ShadePhysical's light loop: a layer under a lock is in that lock's
// shadow, coloured by the fibres the light passed), and gets the light around through the layers straight above it. No
// geometry: the rays see the card as before (its share of the light, HairTransmission), so nothing is added to the scene's
// acceleration structure or its any-hit work. Depths in lock widths; across in lock widths too (the pattern's own unit),
// the slant of a direction d across the fibres being (d . across) / (d . n).
// _KKSU_HairDepth: 1 on (the plugin: Hair strands in depth); 0 = 0.10.58's two layers on the surface.
float _KKSU_HairDepth;

static const float4 kKKSU_SlabDepth = float4(0.0, 0.35, 0.7, 1.0); // top, two under it, the bulk

// layer k of the slab at across position x: its cover, where across its lock it is (0..1), the lock's id. Layer 3 is
// the bulk (all cover). The top layer sparser than the ones under it (the surface's locks lie apart, the hair fills in
// below): mean cover about 0.55, 0.7, 0.8. Each lock of its own finer strands with narrow gaps between them (the next
// layer down seen through them: the fibres' own optical depth). fineFw: how much the fine strands' coordinate changes
// across a pixel; as they get finer than about two pixels their gaps are taken at their mean (no shimmer)
static const float kKKSU_FinePerLock = 330.0 / 70.0;

float KKSU_SlabLayer(int k, float x, float fineFw, out float across, out float id)
{
    across = 0.5;
    id = 0.0;
    if (k >= 3)
        return 1.0;
    float seed = k == 0 ? 0.0 : (k == 1 ? 913.0 : 1777.0);
    float offset = k == 0 ? 0.0 : (k == 1 ? 0.5 : 0.25);
    float narrow = k == 0 ? 0.55 : (k == 1 ? 0.7 : 0.8);
    float w = x + offset + (KKSU_StrandNoise(x * 0.29 + 3.7 + seed * 0.013) - 0.5) * 1.6;
    id = floor(w) + seed;
    across = frac(w);
    float width = narrow + (1.0 - narrow) * KKSU_StrandHash(id * 1.37);
    float side = abs(across - 0.5) * 2.0;
    // the lock's edge at least a pixel wide (side changes by twice the lock coordinate per pixel)
    float lockFw = 2.0 * fineFw / kKKSU_FinePerLock;
    float cover = 1.0 - smoothstep(width - 0.2 - lockFw, width + lockFw, side);
    // 0.10.79: the fine strands' gaps (15 % of their pitch), edges a pixel wide; their mean (0.15) once a gap is under
    // half a pixel (0.15 of a pitch that is fineFw per pixel); half open (stray fibres cross them)
    float wf = x * kKKSU_FinePerLock + KKSU_StrandNoise(x * 0.9 + seed * 0.07) * 0.7 + seed * 0.37;
    float sideF = abs(frac(wf) - 0.5) * 2.0;
    float edgeF = 2.0 * fineFw;
    float gap = saturate((sideF - (0.85 - edgeF)) / max(2.0 * edgeF, 1e-3));
    gap = lerp(gap, 0.15, saturate((fineFw - 0.15) / 0.15));
    return cover * (1.0 - 0.5 * gap);
}

float KKSU_SlabCover(int k, float x, float fineFw)
{
    float a, id;
    return KKSU_SlabLayer(k, x, fineFw, a, id);
}

// 0.10.79: what one layer of locks lets through, from the fibres: one passes straight through about 0.91 x the square
// root of its albedo (Fresnel in and out, its colour once: KKSU_HairSpecular's TT at h = 0); a layer crosses about two.
// Blonde (luminance 0.5) about 0.41, platinum 0.66, brown 0.12, black nearly nothing: the gaps between locks darker,
// golden in blonde hair. (0.10.76 took the rays' share of a whole card, cube-rooted: 0.53 - 0.82, the shade between
// strands hardly showed; four fibres a layer made the gaps ink lines, 20261103_145058)
static const float kKKSU_FibresPerLayer = 2.0;

float3 KKSU_HairLayerThroughRGB(float3 albedo)
{
    return pow(0.909 * sqrt(saturate(albedo)), kKKSU_FibresPerLayer);
}

float KKSU_HairLayerThrough(float3 albedo)
{
    return dot(KKSU_HairLayerThroughRGB(albedo), float3(0.2126, 0.7152, 0.0722));
}



// as KKSU_HairStrands, in depth. posWS: the fragment's world position (with uv, the direction the texture's u runs in the
// world, to put the slants in the pattern's own direction); layerThrough: KKSU_HairLayerThrough. Out besides: slabX where
// the view meets each layer (across), slabW each layer's share of what is seen times its shade over their sum, across
// (signed, the pattern's direction) for the light loop
void KKSU_HairStrandsDepth(float2 uv, float3 nShade, float3 nGeom, float3 T, float3 v, float detail, float3 posWS,
                           float layerThrough, out float3 nOut, out float3 tOut, out float occlusion, out float tint,
                           out float clipValue, out float4 slabX, out float4 slabW, out float3 acrossOut, out float fineFwOut)
{
    fineFwOut = 1.0;
    nOut = nShade;
    tOut = T;
    occlusion = 1.0;
    tint = 1.0;
    clipValue = 1.0;
    slabX = float4(0.0, 0.0, 0.0, 0.0);
    slabW = float4(1.0, 0.0, 0.0, 0.0);
    acrossOut = float3(0.0, 0.0, 0.0);
    float strength = saturate(_KKSU_HairStrands) * saturate(1.0 - detail * 5.0);
    if (strength <= 0.001)
        return;
    float3 across3 = cross(nGeom, T);
    float al = dot(across3, across3);
    if (al < 1e-6)
        return;
    across3 *= rsqrt(al);
    // the world direction of the texture's u (screen derivatives): the pattern runs along +u, across3 may point either way
    float3 dpx = ddx(posWS), dpy = ddy(posWS);
    float2 dux = ddx(uv), duy = ddy(uv);
    float det = dux.x * duy.y - duy.x * dux.y;
    float3 dPdu = (dpx * duy.y - dpy * dux.y) * (det >= 0.0 ? 1.0 : -1.0);
    across3 *= dot(across3, dPdu) >= 0.0 ? 1.0 : -1.0;

    const float locks = 70.0, strands = 330.0; // per unit of u
    float drift = (KKSU_StrandNoise(uv.y * 3.0 + uv.x * 5.0) - 0.5) * 0.8;
    float x0 = (uv.x + drift / locks) * locks;
    float footprint = fwidth(x0);
    float lockFade = saturate(1.0 - (footprint - 0.35) / 0.35);
    if (lockFade <= 0.0)
        return;
    strength *= lockFade;
    acrossOut = across3;
    float fineFw = fwidth(x0 * kKKSU_FinePerLock);
    fineFwOut = fineFw;

    // the view into the slab: down along -v, across by -(v . across) / (v . n) per unit of depth
    float vn = max(dot(v, nGeom), 0.25);
    float tiltV = clamp(dot(v, across3) / vn, -3.0, 3.0);
    float open = 1.0, sum = 0.0, occ = 0.0, best = -1.0;
    float bestAcross = 0.5, bestId = 0.0, bestX = x0;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        float x = x0 - tiltV * kKKSU_SlabDepth[k];
        float a, id;
        float cover = KKSU_SlabLayer(k, x, fineFw, a, id);
        float seen = open * cover;
        open *= 1.0 - cover;
        // each lock its own shade of the colour
        float shade = k < 3 ? 1.0 + (KKSU_StrandHash(id * 7.77) - 0.5) * 0.22 : 1.0;
        // the light around through the layers above, straight up and 45 degrees to either side across the fibres (a gap
        // open above lets the sky in at a slant too; straight up alone left gaps seen at a slant black)
        float around = 0.0;
        [unroll]
        for (int d = -1; d <= 1; d++)
        {
            float reach = 1.0;
            [unroll]
            for (int j = 0; j < 3; j++)
                if (j < k)
                    reach *= 1.0 - KKSU_SlabCover(j, x + float(d) * (kKKSU_SlabDepth[k] - kKKSU_SlabDepth[j]), fineFw) * (1.0 - layerThrough);
            around += reach / 3.0;
        }
        slabX[k] = x;
        slabW[k] = seen * shade;
        sum += seen * shade;
        occ += seen * shade * around;
        if (seen > best)
        {
            best = seen;
            bestAcross = a;
            bestId = id;
            bestX = x;
        }
    }
    slabW /= max(sum, 1e-4);
    tint = lerp(1.0, sum, strength);
    occlusion = lerp(1.0, occ / max(sum, 1e-4), strength);
    // blend the slab's light towards none as the locks get too fine to draw (the light loop reads slabW)
    slabW = lerp(float4(1.0, 0.0, 0.0, 0.0), slabW, strength);

    // the lock seen most: its round section and its fibres' own slight angle; finer strands in it (they slide with it)
    float roundness = (bestAcross - 0.5) * 0.55;
    float wFine = bestX * (strands / locks) + KKSU_StrandNoise(uv.y * 9.0 + bestId) * 0.7;
    float fineFade = saturate(1.0 - (fwidth(wFine) - 0.35) / 0.35);
    float fine = KKSU_StrandNoise(wFine) - 0.5;
    float fineId = floor(wFine);
    roundness += (KKSU_StrandNoise(wFine + 0.5) - KKSU_StrandNoise(wFine - 0.5)) * 0.25 * fineFade;
    nOut = normalize(nShade + across3 * roundness * strength);
    float jitter = (KKSU_StrandHash(bestId * 3.11) - 0.5) * 0.16 + (KKSU_StrandHash(fineId * 1.93) - 0.5) * 0.08 * fineFade;
    tOut = normalize(T + nShade * jitter * strength);
    occlusion *= lerp(1.0, 1.0 - 0.15 * fineFade * saturate(-fine * 2.0), strength);
    tint *= lerp(1.0, 1.0 + fine * 0.14 * fineFade, strength);
    // the outline frayed: where the surface turns away, the slab's locks end in tips (the bulk is cut where only it shows)
    float edge = 1.0 - saturate(abs(dot(nGeom, v)) / 0.3);
    if (edge > 0.0)
    {
        float tipLength = 0.35 + 0.65 * KKSU_StrandHash(bestId * 2.71) * (0.6 + 0.4 * KKSU_StrandHash(fineId * 4.13));
        clipValue = tipLength - edge * strength * (slabW.w * 1.5 + 0.6 * (1.0 - KKSU_SlabCover(0, x0, fineFw)) + 0.45);
    }
}

// the light that reaches the seen layers from direction l (towards the light), through the layers above each on the way:
// a lock passes layerThrough of it, coloured by the fibres (their colour over its luminance, square-rooted: one pass).
// Light from behind the card (l . n <= 0) comes through the hair the rays already took (and the TT lobe): 1 here
float3 KKSU_HairSlabLight(float4 slabX, float4 slabW, float3 across, float3 nGeom, float3 l, float3 albedo, float fineFw)
{
    float ln = dot(l, nGeom);
    if (ln <= 0.02)
        return float3(1.0, 1.0, 1.0);
    float tiltL = clamp(dot(l, across) / ln, -6.0, 6.0);
    float3 through = KKSU_HairLayerThroughRGB(albedo);
    float3 light = slabW.xxx;
    [unroll]
    for (int k = 1; k < 4; k++)
    {
        float3 reach = float3(1.0, 1.0, 1.0);
        [unroll]
        for (int j = 0; j < 3; j++)
            if (j < k)
                reach *= 1.0 - KKSU_SlabCover(j, slabX[k] + tiltL * (kKKSU_SlabDepth[k] - kKKSU_SlabDepth[j]), fineFw) * (1.0 - through);
        light += slabW[k] * reach;
    }
    return light;
}

#endif
