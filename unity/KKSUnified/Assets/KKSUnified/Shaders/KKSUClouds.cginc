// KKS Unified, 0.10.16: fair-weather cumulus, shared by the visible sky (Room/PhysicalSky.shader) and the rays' sky
// (native/RtShaders.hlsl includes this file): the clouds drawn, the sky light the rays bring from them, and their shadows on
// the ground (the sun's light through them) all come from one field. Plain HLSL, no globals: the callers pass the
// parameters (Unity's from _KKSU_Clouds / _KKSU_CloudShape, the rays' from their constants), the same values from the bridge.
//   clouds: x coverage (0 none .. 1 overcast), y the cloud base's height (m), zw the wind's drift (m, added to x / z)
//   shape:  x the clouds' size (m: the field's largest features), y the tallest clouds' depth above their base (m),
//           z the shadows (1 on), w 1 on
// The clouds are columns over a flat base (cumulus: flat grey bottoms, rounded tops): a fractal value-noise field over the
// ground, cut at the level that leaves `coverage` of the sky covered, says how tall the column over each point is. Seen along
// a view ray, eight steps through the layer (jittered): extinction inside, sunlight reaching a point through the cloud above
// it (bright tops and sunlit flanks, grey bases), forward scattering round the sun (silver linings), the clear sky's light
// on them; far towards the horizon they fade into the haze. The shadows: how much cloud stands over the point the sun's ray
// crosses the base at.
#ifndef KKSU_CLOUDS_INCLUDED
#define KKSU_CLOUDS_INCLUDED

static const float KKSU_CloudExtinction = 0.012; // per metre inside a cumulus (1 km of it is opaque, its thin tops are not)

float KKSU_CloudHash(int2 c)
{
    uint h = uint(c.x) * 0x8DA6B343u ^ uint(c.y) * 0xD8163841u;
    h ^= h >> 16;
    h *= 0x7FEB352Du;
    h ^= h >> 15;
    h *= 0x846CA68Bu;
    h ^= h >> 16;
    return float(h & 0xFFFFu) / 65535.0;
}

float KKSU_CloudValueNoise(float2 p)
{
    float2 i = floor(p);
    float2 f = p - i;
    float2 u = f * f * f * (f * (f * 6.0 - 15.0) + 10.0);
    int2 c = int2(i);
    float a = KKSU_CloudHash(c);
    float b = KKSU_CloudHash(c + int2(1, 0));
    float d = KKSU_CloudHash(c + int2(0, 1));
    float e = KKSU_CloudHash(c + int2(1, 1));
    return lerp(lerp(a, b, u.x), lerp(d, e, u.x), u.y);
}

// 0 .. 1, mean 0.5 (four octaves: a fifth, 125 m across, stood out as vertical combs down the clouds' flanks)
float KKSU_CloudFbm(float2 p)
{
    float sum = 0.0, amplitude = 0.5, norm = 0.0;
    [unroll]
    for (int o = 0; o < 4; o++)
    {
        sum += amplitude * KKSU_CloudValueNoise(p);
        norm += amplitude;
        p = float2(0.8 * p.x - 0.6 * p.y, 0.6 * p.x + 0.8 * p.y) * 2.03 + float2(17.1, 3.7);
        amplitude *= 0.5;
    }
    return sum / norm;
}

// how much cloud stands over the point xz of the base (0 clear .. 1 the tallest)
float KKSU_CloudDensity(float2 xz, float4 clouds, float4 shape)
{
    if (shape.w < 0.5 || clouds.x <= 0.0)
        return 0.0;
    float2 p = (xz + clouds.zw) / max(shape.x, 1.0);
    // a broad warp: the clouds bunch and stretch instead of lying on the noise's grid
    p += 0.35 * float2(KKSU_CloudValueNoise(p * 0.5 + float2(5.2, 1.3)), KKSU_CloudValueNoise(p * 0.5 + float2(1.7, 9.2))) - 0.175;
    float n = KKSU_CloudFbm(p);
    // the cut that leaves `coverage` of the field covered (the fractal noise is about normal round 0.5)
    float cut = 0.5 + (0.5 - saturate(clouds.x)) * 0.33;
    // 0.10.84: over a quarter of the noise's range above the cut (0.12 before): inside a cloud the noise rarely reaches the
    // top of the ramp, so the tops follow it - domes and towers - where 0.12 left most of a cloud at 1: flat-topped mesas
    // with straight walls, row behind row towards the horizon like steps (the beach by day, 20261104_043954)
    return saturate((n - cut) / 0.25);
}

// the column's top over its base (m): rounded (a cumulus's dome over its flat bottom). 0.10.84: density^0.7 (the square
// root before rose so fast from the edge that the domes stood on vertical walls)
float KKSU_CloudTop(float density, float4 shape)
{
    return pow(max(density, 0.0), 0.7) * shape.y;
}

// a cumulus's lumpy surface: noise that changes with the height as well (a plane slanting through the layer), so the
// columns' walls are not straight extrusions of the field's edge
float KKSU_CloudLumps(float3 p, float h)
{
    return KKSU_CloudValueNoise(float2(p.x + 0.6 * h, p.z - 0.8 * h) / 160.0);
}

// the sunlight at a point `above` metres (along the sun's ray) inside the cloud: the direct light falling off, and the
// light scattered on through the cloud falling off far slower (multiple scattering as octaves, Wrenninge's
// approximation: a cumulus is bright deep inside, its base grey, not black)
float KKSU_CloudSunlight(float above)
{
    float d = KKSU_CloudExtinction * min(above, 4000.0);
    return exp(-0.35 * d) + 0.5 * exp(-0.09 * d) + 0.25 * exp(-0.023 * d);
}

float KKSU_CloudPhase(float cosAngle, float g)
{
    float g2 = g * g;
    return (1.0 - g2) / pow(max(1.0 + g2 - 2.0 * g * cosAngle, 1e-4), 1.5); // x 4 pi: 1 for even scattering
}

// the sky seen along d from `from` with the clouds in front: sky the clear sky (with the sun's disc), sun the direction
// towards the sun, sunLight its light (as a Unity light colour: irradiance over pi), zenith the clear sky's radiance
// straight up (the light on the clouds' shaded parts), jitter 0..1 per pixel (the steps' offset)
// 0.10.18: the layer alone along d: rgb the light it sends towards `from`, a how much of the sky behind gets through
// (the rays look this up from a small map built once a frame: marching the layer for every ray that left cost 27 ms in the
// forest)
float4 KKSU_CloudLayer(float3 d, float3 from, float3 sun, float3 sunLight, float3 zenith, float4 clouds, float4 shape, float jitter, int steps)
{
    if (shape.w < 0.5 || clouds.x <= 0.0 || d.y <= 0.01)
        return float4(0.0, 0.0, 0.0, 1.0);
    float base = clouds.y;
    float roof = base + max(shape.y, 1.0);
    if (from.y >= base)
        return float4(0.0, 0.0, 0.0, 1.0);
    float t0 = (base - from.y) / d.y;
    float t1 = min((roof - from.y) / d.y, t0 + 6000.0);
    // 0.10.84: a step every 100 m along the ray, the caller's count the least and 64 the most (towards the horizon the ray
    // crosses up to 6 km of the layer: 24 steps were 250 m apart, the clouds' edges came out as the steps and the per-pixel
    // offsets as a hatch over them)
    steps = clamp(int((t1 - t0) / 100.0), steps, 64);
    float dt = (t1 - t0) / float(steps);
    float through = 1.0;
    float3 light = float3(0.0, 0.0, 0.0);
    float phase = lerp(1.0, KKSU_CloudPhase(dot(d, sun), 0.6), 0.5);
    float sunUp = max(sun.y, 0.08);
    // the sunlit ground under the clouds lights their bases (a fifth of the sun's light sent back up)
    float3 ground = sunLight * saturate(sun.y) * 0.2;
    [loop]
    for (int s = 0; s < steps; s++)
    {
        float t = t0 + (float(s) + jitter) * dt;
        float3 p = from + d * t;
        float h = p.y - base;
        float density = KKSU_CloudDensity(p.xz, clouds, shape);
        if (density <= 0.0)
            continue;
        float top = KKSU_CloudTop(density, shape) * (0.7 + 0.6 * KKSU_CloudLumps(p, h));
        // soft tops and a slightly soft base; the thin edges thin out instead of standing as walls
        float inside = saturate((top - h) / 120.0) * saturate(h / 30.0 + 0.3) * saturate(density / 0.3);
        if (inside <= 0.0)
            continue;
        float a = 1.0 - exp(-KKSU_CloudExtinction * inside * dt);
        // the sunlight here: through the cloud above it towards the sun (from this column's top)
        float above = max(top - h, 0.0) / sunUp;
        float lit = KKSU_CloudSunlight(above) / 1.75;
        float low = 1.0 - saturate(h / max(top, 1.0));
        float3 source = sunLight * 0.9 * lit * phase * (sun.y > 0.0 ? 1.0 : 0.0) + zenith * (0.6 + 0.4 * (1.0 - low)) + ground * low;
        light += through * a * source;
        through *= 1.0 - a;
        if (through < 0.02)
            break;
    }
    // far along the horizon the clouds fade into the haze. 0.10.84: by Koschmieder's law, contrast exp(-3.912 d / V), for a
    // clear day's 40 km visibility: 1 / 10.2 km (30 km before left the clouds 20 km out at half their contrast, where the air
    // leaves a seventh: the rows of flat bases towards the horizon stood out as stacked slabs)
    // (all the way: at most 0.85 before, the rows 50 km and more out kept a sixth of their contrast, thin strips along the
    // horizon)
    float haze = 1.0 - exp(-t0 / 10200.0);
    light *= 1.0 - haze;
    through = lerp(through, 1.0, haze);
    return float4(light, through);
}

float3 KKSU_CloudySky(float3 sky, float3 d, float3 from, float3 sun, float3 sunLight, float3 zenith, float4 clouds, float4 shape, float jitter,
                      int steps)
{
    float4 layer = KKSU_CloudLayer(d, from, sun, sunLight, zenith, clouds, shape, jitter, steps);
    return sky * layer.a + layer.rgb;
}

// the sun's light through a column of this density
float KKSU_CloudShadowOf(float density, float4 shape)
{
    // the thin edges thin out as they do in the sky (they cast as little shadow as they show: 0.10.16's first shadows
    // came from every wisp, and the sun stood behind a cloud in most of the shots)
    float depth = KKSU_CloudExtinction * KKSU_CloudTop(density, shape) * 0.5 * saturate(density / 0.3);
    return lerp(1.0, 0.1, 1.0 - exp(-depth));
}

// where the sun's ray from p crosses the middle of the layer
float2 KKSU_CloudShadowPoint(float3 p, float3 sun, float4 clouds, float4 shape)
{
    return p.xz + sun.xz * ((clouds.y + 0.3 * shape.y - p.y) / max(sun.y, 0.02));
}

// the sun's light through the clouds at a world point (1 clear, about a tenth under a tall cloud)
float KKSU_CloudShadow(float3 p, float3 sun, float4 clouds, float4 shape)
{
    if (shape.w < 0.5 || shape.z < 0.5 || clouds.x <= 0.0 || sun.y <= 0.02 || p.y >= clouds.y)
        return 1.0;
    return KKSU_CloudShadowOf(KKSU_CloudDensity(KKSU_CloudShadowPoint(p, sun, clouds, shape), clouds, shape), shape);
}

#endif
