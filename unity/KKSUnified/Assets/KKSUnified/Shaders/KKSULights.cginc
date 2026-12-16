#ifndef KKSU_LIGHTS_INC
#define KKSU_LIGHTS_INC

// 2026-11-12 (creator tools, rules' baseColor; managed/Creator/ExtraParams.cs): a colour multiplier on the albedo of every
// unified shader, characters and rooms alike. w 1 when set; never set it is (0, 0, 0, 0) and nothing changes, so no shader needs
// a default for it (Koikatsu's plain clothes have their dye baked into the texture and no colour of their own to change).
float4 _KKSU_BaseTint;
float3 KKSU_BaseTint(float3 albedo) { return _KKSU_BaseTint.w > 0.5 ? albedo * _KKSU_BaseTint.rgb : albedo; }
// KKS Unified, 0.8.0: unified ray-traced lighting. One list of lights for the room and the characters (set every frame
// by the KKS RT Bridge plugin, the same list the bridge traces, with the same falloff as RoomLight in RtShaders.hlsl),
// each light's per-pixel visibility from the rays, and the ray-traced indirect light. No fixed ambient: what is not lit
// by a light is lit only by what the lights' light bounces off; the overall brightness is one exposure at the end.

float4 _KKSU_LightPos[8];   // xyz position (directional: the direction towards it), w type: 1 directional, 2 point, 3 spot
float4 _KKSU_LightColor[8]; // rgb colour x intensity (linear, as Unity's forward passes use it), w range
float4 _KKSU_LightSpot[8];  // xyz the spot's forward, w cosine of half its angle
// 2026-12-13: the lamps' radius in metres, as their shadow rays take it (RtShaders.hlsl lampRadius: half the fixture's, 6 - 15 cm,
// x the shadow softness); 0 the sun, or off ([Skin] Highlights by the lamps' size)
float _KKSU_LightSize[8];
// x lights, y 1 = light 0 is the characters' key light, z how much the key light lights the room, w how much the room's
// lights light the characters
float4 _KKSU_LightParams;
// 0.8.7: geometric light rules: 1 + the light of the list that is the characters' key light (the scene light reaching them
// most; it draws their two-tone shade and its ray-traced shadow), 0: Unity's own key light
float _KKSU_CharaKey;
float4 _KKSU_LightMaskSize; // xy the visibility texture's size (the depth's)
// x 1 = unified lighting running, y exposure (one brightness for everything), z the bounce light's strength on the room
float4 _KKSU_Unified;

#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
Texture2D _KKSU_LightMask;  // rgba: lights 0 - 3, 1 lit (the rows of Unity's screen-space shadow mask)
#endif

// 0.9.71: sunlight under water (the pool's floor and walls, legs in the water): the light comes down through the rippling
// surface, each ray bent by (1 - 1/1.33) of the surface's slope, so a crest gathers it and a trough spreads it: the floor's
// moving bright net (caustics), and the water takes red first on the way down. The bridge sends the water surfaces (rects
// and heights, as the rays get them) and their ripples (the water material's own: texture, size, strength, drift; the same
// two drifting layers RoomWater draws). x of _KKSU_WaterRipple the ripple size (m), y strength, z 1 = a ripple texture,
// w how many surfaces
float4 _KKSU_WaterRects[4];   // x min x, y min z, z max x, w max z
float4 _KKSU_WaterHeights;    // their heights (world y)
float4 _KKSU_WaterRipple;
float4 _KKSU_WaterDrift;      // the two layers' drift (m/s), as RoomWater's _RippleSpeed
float4 _KKSU_WaterAbsorption; // per metre (rgb), as RoomWater's _Absorption
// 0.9.99: x the focusing's strength (1 as the ripples draw it), y the ripple map's mip level (its texel about the finite step),
// zw that mip's size; the bridge sends all of this now (0.9.71 - 0.9.98 had the shader side only: nothing called it, nothing
// was sent). Read without a sampler (Load, bilinear and wrapped by hand): the skin shaders have all 16 in use
float4 _KKSU_WaterCaustic;
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
Texture2D _KKSU_WaterRipples;
#endif

float2 KKSU_RippleXY(float2 uv)
{
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    int2 size = int2(max(_KKSU_WaterCaustic.zw, float2(1.0, 1.0)));
    int lod = (int)_KKSU_WaterCaustic.y;
    float2 p = uv * float2(size) - 0.5;
    int2 c = int2(floor(p));
    float2 f = p - floor(p);
    int2 c0 = ((c % size) + size) % size;
    int2 c1 = (((c + 1) % size) + size) % size;
    float2 a = UnpackNormal(_KKSU_WaterRipples.Load(int3(c0.x, c0.y, lod))).xy;
    float2 b = UnpackNormal(_KKSU_WaterRipples.Load(int3(c1.x, c0.y, lod))).xy;
    float2 d = UnpackNormal(_KKSU_WaterRipples.Load(int3(c0.x, c1.y, lod))).xy;
    float2 e = UnpackNormal(_KKSU_WaterRipples.Load(int3(c1.x, c1.y, lod))).xy;
    return lerp(lerp(a, b, f.x), lerp(d, e, f.x), f.y);
#else
    return float2(0.0, 0.0);
#endif
}

float2 KKSU_WaterSlope(float2 xz)
{
    float2 w = xz / max(_KKSU_WaterRipple.x, 0.1);
    if (_KKSU_WaterRipple.z > 0.5)
    {
        float2 n1 = KKSU_RippleXY(w + _Time.y * _KKSU_WaterDrift.xy);
        float2 n2 = KKSU_RippleXY(w * 1.73 + _Time.y * _KKSU_WaterDrift.zw);
        return (n1 + n2) * 0.5 * _KKSU_WaterRipple.y;
    }
    return float2(sin(w.x * 6.28 + _Time.y * 1.3) + sin(w.y * 4.1 - _Time.y), cos(w.y * 5.3 + _Time.y * 1.1)) * 0.04 * _KKSU_WaterRipple.y;
}

// the factor on a light (direction toSun, its height lightY: a lamp under the surface sends no light through it) reaching
// worldPos: 1 above water
float3 KKSU_WaterCaustics(float3 worldPos, float3 toSun, float lightY)
{
    int count = (int)_KKSU_WaterRipple.w;
    [loop]
    for (int i = 0; i < 4; i++)
    {
        if (i >= count)
            break;
        float4 r = _KKSU_WaterRects[i];
        float height = _KKSU_WaterHeights[i];
        float depth = height - worldPos.y;
        if (worldPos.x < r.x || worldPos.x > r.z || worldPos.z < r.y || worldPos.z > r.w || depth <= 0.0)
            continue;
        if (toSun.y <= 0.02 || lightY < height)
            return float3(1.0, 1.0, 1.0);
        // the sun's way down in the water (Snell, 1.33) and where it came through the surface
        float sinI = sqrt(saturate(1.0 - toSun.y * toSun.y));
        float sinT = sinI / 1.33;
        float cosT = sqrt(saturate(1.0 - sinT * sinT));
        float2 flat = sinI > 1e-4 ? toSun.xz / sinI : float2(0.0, 0.0);
        float path = depth / cosT;
        float2 entry = worldPos.xz + flat * sinT * path;
        // how the ripples there gather or spread the rays: the spread of the slope (central differences, 2 cm)
        float e = max(_KKSU_WaterRipple.x / 96.0, 0.01);
        float div = (KKSU_WaterSlope(entry + float2(e, 0.0)).x - KKSU_WaterSlope(entry - float2(e, 0.0)).x +
                     KKSU_WaterSlope(entry + float2(0.0, e)).y - KKSU_WaterSlope(entry - float2(0.0, e)).y) / (2.0 * e);
        // 0.9.99: past the focal depth the Jacobian turns negative (the rays crossed): its size, not its sign; and the net
        // fades with depth (the sun's disc and the water's haze blur it out over metres)
        float gather = 1.0 / max(abs(1.0 - _KKSU_WaterCaustic.x * 0.248 * path * div), 0.2);
        gather = lerp(1.0, min(gather, 5.0), exp(-path / 6.0));
        // the light lost on the way down (the water's absorption, red first)
        float3 kept = exp(-_KKSU_WaterAbsorption.rgb * path);
        return gather * kept;
    }
    return float3(1.0, 1.0, 1.0);
}

// 0.10.1: sunlight a pool's surface mirrors onto what is near it above the water (its walls and coping, the walls round
// it): the ripples focus it into moving bright lines (twice the slope's bend: a mirror). toSun the direction to the sun;
// toWater the direction the mirrored light comes from (down to the water). Small waters only (a sea's plane runs on
// under the island: no telling where it is open water); the factor on the sun's light: the water's Fresnel x the focusing
float KKSU_WaterMirrored(float3 worldPos, float3 toSun, out float3 toWater)
{
    toWater = float3(toSun.x, -toSun.y, toSun.z);
    int count = (int)_KKSU_WaterRipple.w;
    if (count < 1 || toSun.y <= 0.05)
        return 0.0;
    [loop]
    for (int i = 0; i < 4; i++)
    {
        if (i >= count)
            break;
        float4 r = _KKSU_WaterRects[i];
        if (r.z - r.x > 60.0 || r.w - r.y > 60.0)
            continue;
        float up = worldPos.y - _KKSU_WaterHeights[i];
        if (up <= 0.01 || up > 5.0)
            continue;
        float t = up / toSun.y;
        float2 at = worldPos.xz + toSun.xz * t;
        if (at.x < r.x || at.x > r.z || at.y < r.y || at.y > r.w)
            continue;
        float e = max(_KKSU_WaterRipple.x / 96.0, 0.01);
        float div = (KKSU_WaterSlope(at + float2(e, 0.0)).x - KKSU_WaterSlope(at - float2(e, 0.0)).x +
                     KKSU_WaterSlope(at + float2(0.0, e)).y - KKSU_WaterSlope(at - float2(0.0, e)).y) / (2.0 * e);
        float gather = 1.0 / max(abs(1.0 - _KKSU_WaterCaustic.x * 2.0 * t * div), 0.2);
        gather = lerp(1.0, min(gather, 5.0), exp(-t / 4.0));
        float fresnel = 0.02 + 0.98 * pow(1.0 - toSun.y, 5.0);
        return fresnel * gather;
    }
    return 0.0;
}

// what light i sends to a point, before the angle to the surface (colour x falloff), and the direction towards it
float3 KKSU_LightAtDry(int i, float3 position, out float3 toLight)
{
    float4 a = _KKSU_LightPos[i];
    float4 b = _KKSU_LightColor[i];
    float4 c = _KKSU_LightSpot[i];
    if (a.w < 1.5)
    {
        toLight = normalize(a.xyz);
        return b.rgb;
    }
    float3 d = a.xyz - position;
    float distance2 = dot(d, d);
    toLight = d * rsqrt(max(distance2, 1e-8));
    float q = distance2 / max(b.w * b.w, 1e-6);
    if (q >= 1.0)
        return float3(0.0, 0.0, 0.0);
    // Unity's built-in falloff, faded out at the range; 0.9.46: a physical lamp (type 2.25 / 3.25, its colour its luminous
    // intensity) with the square of the distance from a bulb 5 cm across (as LightFalloff in RtShaders.hlsl)
    float fade = saturate(1.0 - q * q);
    float attenuation = frac(a.w) > 0.1 ? fade * fade / (distance2 + 0.0025) : 1.0 / (1.0 + 25.0 * q) * saturate((1.0 - q) * 5.0);
    if (a.w > 2.5)
    {
        // the spot: Unity's default cookie, soft towards the cone's edge
        float cosAngle = dot(-toLight, normalize(c.xyz));
        if (cosAngle <= c.w)
            return float3(0.0, 0.0, 0.0);
        float tanAngle = sqrt(saturate(1.0 - cosAngle * cosAngle)) / max(cosAngle, 1e-4);
        float tanEdge = sqrt(saturate(1.0 - c.w * c.w)) / max(c.w, 1e-4);
        float r = saturate(tanAngle / max(tanEdge, 1e-4));
        float edge = saturate(1.0 - r * r);
        attenuation *= edge * edge;
    }
    return b.rgb * attenuation;
}

// 0.9.99: and under water through its surface (caustics, absorption) for every shader that lights by the list
float3 KKSU_LightAt(int i, float3 position, out float3 toLight)
{
    float3 c = KKSU_LightAtDry(i, position, toLight);
    if (_KKSU_WaterRipple.w > 0.5 && max(c.r, max(c.g, c.b)) > 0.0)
        c *= KKSU_WaterCaustics(position, toLight, _KKSU_LightPos[i].w < 1.5 ? 1e6 : _KKSU_LightPos[i].y);
    return c;
}

// 0.9.2: the depth the rays were traced from (raw, the light mask's rows), and per character material how much of lights
// 0 - 3 reaches the character's head (_KKSU_HeadReachOn 1 when known)
Texture2D _KKSU_SceneDepth;
float4 _KKSU_HeadReach;
float _KKSU_HeadReachOn;

// 0.9.59: the view depth of the surface being shaded, set by a shader before it reads the half-size ray-traced textures
// (0: unknown, plain bilinear)
static float kksu_EyeDepth = 0.0;

float KKSU_EyeDepthOf(float3 worldPos)
{
    return -mul(UNITY_MATRIX_V, float4(worldPos, 1.0)).z;
}

// 2026-11-11 (M1): the ray tracing's reduced size against the screen (2 half, 3 a third, 4 a quarter: [Performance] Ray tracing
// resolution), and the screen pixel a reduced-size texel was traced at (the centre of the pixels it covers; half size: 2t)
float _KKSU_RTScale;

int KKSU_RTScale()
{
    return _KKSU_RTScale > 1.5 ? (int)(_KKSU_RTScale + 0.5) : 2;
}

int2 KKSU_HalfToFull(int2 t)
{
    int s = KKSU_RTScale();
    return t * s + (s - 1) / 2;
}

// 2026-11-12 (the look line: a Screencap supersampled shot renders the camera once at 7680x4320 - the depth copy is that size,
// the light mask and the half-size ray-traced textures stay the screen's; read at screen pixels, the depth came from its top
// left corner): the scene's raw depth at a pixel given in the light mask's (the screen's) pixels, read at the same place on the
// depth copy whatever its size. The same texel when the sizes agree.
// Its size comes from the plugin with the texture (_KKSU_SceneDepthSize, set when the copy is made), not GetDimensions per read
float4 _KKSU_SceneDepthSize;

float KKSU_SceneDepthRaw(int2 pixel)
{
    int2 p = pixel;
    if (_KKSU_SceneDepthSize.x >= 1.0 && _KKSU_LightMaskSize.x >= 1.0 && any(_KKSU_SceneDepthSize.xy != _KKSU_LightMaskSize.xy))
        p = clamp(int2((float2(pixel) + 0.5) * _KKSU_SceneDepthSize.xy / _KKSU_LightMaskSize.xy), int2(0, 0), int2(_KKSU_SceneDepthSize.xy) - 1);
    return _KKSU_SceneDepth.Load(int3(p, 0)).r;
}

// 0.9.59: the weights of the four half-size texels round uv (b: the first of them) for the surface being shaded: bilinear,
// times how close the depth each texel was traced at lies to this surface's (a texel of what is behind a silhouette counts
// for next to nothing: a chrome ball's rim mirrored the wall behind it, black; a character's outline took the light of the
// wall behind). Half-size texel t was traced at the depth's texel 2t.
float4 KKSU_HalfSizeWeights(float2 uv, float2 halfSize, out int2 b)
{
    float2 p = saturate(uv) * halfSize - 0.5;
    b = int2(floor(p));
    float2 f = p - float2(b);
    float4 w = float4((1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y);
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (kksu_EyeDepth > 0.0 && _KKSU_LightMaskSize.x >= 1.0)
    {
        int2 last = int2(_KKSU_LightMaskSize.xy) - 1;
        float tolerance = 0.03 + 0.02 * kksu_EyeDepth;
        float4 near;
        [unroll]
        for (int k = 0; k < 4; k++)
        {
            int2 t = clamp(b + int2(k & 1, k >> 1), int2(0, 0), int2(halfSize) - 1);
            int2 full = clamp(KKSU_HalfToFull(t), int2(0, 0), last);
            float d = LinearEyeDepth(KKSU_SceneDepthRaw(full));
            near[k] = exp(-abs(d - kksu_EyeDepth) / tolerance);
        }
        // where no texel lies on this surface (a thin strand), plain bilinear rather than nothing. 2026-11-12: a search outwards
        // for texels on this surface (2 - 32 texels, 8 ways) was tried for Vulpisfoglia's fringe: no change there, and the main
        // game's crowded scenes 7 - 20 % slower (it ran in every read of every strand) - taken out
        if (dot(w, near) > 1e-3)
            w *= near;
    }
#endif
    return w / max(dot(w, float4(1.0, 1.0, 1.0, 1.0)), 1e-6);
}

// 0.9.60: directional indirect light. The ray-traced indirect light is gathered over the hemisphere of the depth's normal
// at half size; the right half of its texture holds where that light came from (xyz: the rays' directions summed by their
// luminance, w: that sum along the depth's normal; RtShaders.hlsl). What a surface with its own normal n (a normal map,
// cloth folds, a character's smooth normals) gets of it, as a factor on the bilinear light: (1 + k n.d) / (1 + k d.n0),
// d = xyz / luminance; k 1.5 gives a surface tilted by a under an evenly bright sky the (1 + cos a) / 2 it really gets.
// 1 where the texture has no right half (it reads 0 there) or k is 0
float _KKSU_GIDir;

float KKSU_Luma(float3 c)
{
    return dot(c, float3(0.2126, 0.7152, 0.0722));
}

// the factor for a direction n from the bilinear direction data d and the light's luminance
float KKSU_TurnFor(float4 d, float luma, float3 n)
{
    if (_KKSU_GIDir <= 0.0 || luma <= 1e-6)
        return 1.0;
    float k = _KKSU_GIDir;
    float turn = (1.0 + k * dot(n, d.xyz) / luma) / max(1.0 + k * d.w / luma, 0.25);
    return clamp(turn, 0.0, 3.0);
}

// 0.9.61: where a rough surface's reflection mostly looks (Frostbite's dominant direction): its mirror direction r on a
// smooth surface, towards its normal as it gets rough (roughness: GGX alpha)
float3 KKSU_DominantReflection(float3 n, float3 r, float roughness)
{
    float s = 1.0 - saturate(roughness);
    return normalize(lerp(n, r, s * (sqrt(s) + roughness)));
}

#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
// the right half's direction data, bilinear with the same weights as the light
float4 KKSU_IndirectDirection(Texture2D gi, int2 b, int2 last, float4 w)
{
    if (_KKSU_GIDir <= 0.0)
        return float4(0.0, 0.0, 0.0, 0.0);
    int2 right = int2(last.x + 1, 0);
    return gi.Load(int3(clamp(b, int2(0, 0), last) + right, 0)) * w.x
         + gi.Load(int3(clamp(b + int2(1, 0), int2(0, 0), last) + right, 0)) * w.y
         + gi.Load(int3(clamp(b + int2(0, 1), int2(0, 0), last) + right, 0)) * w.z
         + gi.Load(int3(clamp(b + int2(1, 1), int2(0, 0), last) + right, 0)) * w.w;
}

float KKSU_IndirectTurn(Texture2D gi, int2 b, int2 last, float4 w, float3 light, float3 n)
{
    return KKSU_TurnFor(KKSU_IndirectDirection(gi, b, last, w), KKSU_Luma(light), n);
}
#endif

// 0.10.29: lights 4 - 15, direct. The bridge traces them per half-size texel (ManyLightRayGen: one picked by the light it
// brings, its shadow ray, a history of its own, no filter); before they came with the indirect light, whose filters
// flattened a sconce's bright pool on the wall beside it. Left half: the light arriving (colour x falloff x n.l x shadow,
// summed, for the depth's normal); right half: where it comes from (xyz the lights' directions by their luminance, w that
// along the depth's normal). xy of the size the left half's, z 1 while it runs
float4 _KKSU_RTManyLightSize;
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
Texture2D _KKSU_RTManyLight;
#endif

// the light from lights 4 - 15 here (bilinear by depth, as the indirect light), the direction it mostly comes from, how
// squarely the traced surface faced it (n.l of the depth's normal) and how much of it comes from that one direction (1: one
// lamp; low: several from all round, where one direction's highlight would be wrong); 0 while it is off
float3 KKSU_ManyLightD(float2 uv, out float3 dir, out float facing, out float single)
{
    dir = float3(0.0, 1.0, 0.0);
    facing = 1.0;
    single = 0.0;
#if defined(SHADER_TARGET_SURFACE_ANALYSIS)
    return float3(0.0, 0.0, 0.0);
#else
    if (_KKSU_RTManyLightSize.z < 0.5 || _KKSU_RTManyLightSize.x < 1.0)
        return float3(0.0, 0.0, 0.0);
    int2 last = int2(_KKSU_RTManyLightSize.xy) - 1;
    int2 b;
    float4 w = KKSU_HalfSizeWeights(uv, _KKSU_RTManyLightSize.xy, b);
    int2 right = int2(last.x + 1, 0);
    float3 light = float3(0.0, 0.0, 0.0);
    float4 toward = float4(0.0, 0.0, 0.0, 0.0);
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        int2 t = clamp(b + int2(k & 1, k >> 1), int2(0, 0), last);
        light += _KKSU_RTManyLight.Load(int3(t, 0)).rgb * w[k];
        toward += _KKSU_RTManyLight.Load(int3(t + right, 0)) * w[k];
    }
    float len = length(toward.xyz);
    if (len > 1e-6)
    {
        dir = toward.xyz / len;
        facing = saturate(toward.w / len);
        single = saturate(len / max(KKSU_Luma(light), 1e-6));
    }
    return max(light, 0.0);
#endif
}

float3 KKSU_ManyLight(float2 uv, out float3 dir, out float facing)
{
    float single;
    return KKSU_ManyLightD(uv, dir, facing, single);
}

// 0.10.36: the same over the 4 x 4 half-size texels round uv (a tent two texels wide, each by its depth as
// KKSU_HalfSizeWeights weighs them). On a character the depth's normals change from texel to texel, ManyFilterRayGen's
// plane weights find little to average, and a large glowing piece close by (Free H's noon room: two sunlit shoji) left the
// skin mottled white and grey; the light of a large source is soft anyway. Characters only (KKSU_ManyLightN)
float3 KKSU_ManyLightWide(float2 uv, out float3 dir, out float facing)
{
    dir = float3(0.0, 1.0, 0.0);
    facing = 1.0;
#if defined(SHADER_TARGET_SURFACE_ANALYSIS)
    return float3(0.0, 0.0, 0.0);
#else
    if (_KKSU_RTManyLightSize.z < 0.5 || _KKSU_RTManyLightSize.x < 1.0)
        return float3(0.0, 0.0, 0.0);
    float2 size = _KKSU_RTManyLightSize.xy;
    int2 last = int2(size) - 1;
    float2 p = saturate(uv) * size - 0.5;
    int2 b = int2(floor(p));
    bool byDepth = kksu_EyeDepth > 0.0 && _KKSU_LightMaskSize.x >= 1.0;
    int2 lastFull = int2(_KKSU_LightMaskSize.xy) - 1;
    float tolerance = 0.03 + 0.02 * kksu_EyeDepth;
    int2 right = int2(last.x + 1, 0);
    float3 light = float3(0.0, 0.0, 0.0);
    float4 toward = float4(0.0, 0.0, 0.0, 0.0);
    float weights = 0.0;
    [unroll]
    for (int k = 0; k < 16; k++)
    {
        int2 o = int2((k & 3) - 1, (k >> 2) - 1);
        int2 t = clamp(b + o, int2(0, 0), last);
        float w = saturate(1.0 - length(p - float2(b + o)) * 0.5);
        if (byDepth)
        {
            int2 full = clamp(KKSU_HalfToFull(t), int2(0, 0), lastFull);
            float d = LinearEyeDepth(KKSU_SceneDepthRaw(full));
            w *= exp(-abs(d - kksu_EyeDepth) / tolerance);
        }
        light += _KKSU_RTManyLight.Load(int3(t, 0)).rgb * w;
        toward += _KKSU_RTManyLight.Load(int3(t + right, 0)) * w;
        weights += w;
    }
    // no texel on this surface (a thin strand): the plain bilinear reading
    if (weights < 1e-3)
        return KKSU_ManyLight(uv, dir, facing);
    light /= weights;
    toward /= weights;
    float len = length(toward.xyz);
    if (len > 1e-6)
    {
        dir = toward.xyz / len;
        facing = saturate(toward.w / len);
    }
    return max(light, 0.0);
#endif
}

// the same for a surface's own normal n (a normal map, a character's smooth normals): its n.l against the traced one's.
// 0.10.36: read wide (KKSU_ManyLightWide), and at most twice the traced light (0.10.29: three times; a depth normal turned
// away from a large source made white speckles where the smooth normal faced it)
float3 KKSU_ManyLightN(float2 uv, float3 n)
{
    float3 dir;
    float facing;
    float3 light = KKSU_ManyLightWide(uv, dir, facing);
    return light * saturate(dot(n, dir)) / max(facing, 0.5);
}

// the first four lights' ray-traced visibility at a screen position (0..1, as the shadow mask), 1 while there is none.
// 0.9.63: the 3 x 3 texels round it, each counted by how close its traced depth lies to this surface's (kksu_EyeDepth, when
// set). The penumbra's few shadow rays turn by interleaved gradient noise, made to be averaged over 3 x 3; 0.8.2's centre and
// four diagonals left its diagonal structure: stripes across every soft shadow edge (忍冬's chest under her hair's shadow)
float4 KKSU_LightVisibility(float2 uv)
{
#if defined(SHADER_TARGET_SURFACE_ANALYSIS)
    return float4(1.0, 1.0, 1.0, 1.0);
#else
    if (_KKSU_Unified.x < 0.5 || _KKSU_LightMaskSize.x < 1.0)
        return float4(1.0, 1.0, 1.0, 1.0);
    int2 last = int2(_KKSU_LightMaskSize.xy) - 1;
    int2 texel = clamp(int2(saturate(uv) * _KKSU_LightMaskSize.xy), int2(0, 0), last);
    bool byDepth = kksu_EyeDepth > 0.0;
    float tolerance = 0.03 + 0.02 * kksu_EyeDepth;
    float4 sum = float4(0.0, 0.0, 0.0, 0.0);
    float weights = 0.0;
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 t = clamp(texel + int2(x, y), int2(0, 0), last);
            float w = (x == 0 && y == 0) ? 1.0 : 0.75;
            if (byDepth)
                w *= exp(-abs(LinearEyeDepth(KKSU_SceneDepthRaw(t)) - kksu_EyeDepth) / tolerance);
            sum += _KKSU_LightMask.Load(int3(t, 0)) * w;
            weights += w;
        }
    }
    // 0.9.64: in a penumbra (some light, not all) the ring round it too, 5 x 5 in all: a lamp's penumbra is tens of pixels
    // wide at 4K and its few rays per pixel left a grain the 3 x 3 did not smooth (忍冬's chest by the lantern)
    float4 mean3 = sum / max(weights, 1e-6);
    if (weights >= 1e-3 && any(mean3 > 0.02 && mean3 < 0.98))
    {
        [unroll]
        for (int ry = -2; ry <= 2; ry++)
        {
            [unroll]
            for (int rx = -2; rx <= 2; rx++)
            {
                if (abs(rx) < 2 && abs(ry) < 2)
                    continue;
                int2 t = clamp(texel + int2(rx, ry), int2(0, 0), last);
                float w = 0.5;
                if (byDepth)
                    w *= exp(-abs(LinearEyeDepth(KKSU_SceneDepthRaw(t)) - kksu_EyeDepth) / tolerance);
                sum += _KKSU_LightMask.Load(int3(t, 0)) * w;
                weights += w;
            }
        }
    }
    // where no texel lies on this surface (a strand in front of what the depth holds), the plain average
    if (weights < 1e-3)
    {
        sum = float4(0.0, 0.0, 0.0, 0.0);
        [unroll]
        for (int yy = -1; yy <= 1; yy++)
        {
            [unroll]
            for (int xx = -1; xx <= 1; xx++)
                sum += _KKSU_LightMask.Load(int3(clamp(texel + int2(xx, yy), int2(0, 0), last), 0));
        }
        return sum / 9.0;
    }
    return sum / weights;
#endif
}

// 0.9.2: the visibility of lights 0 - 3 for a surface point: the light mask where this surface is the one the traced depth
// holds; a surface in front of it (front hair, drawn after the depth: it read the visibility of what is behind it, and
// stayed sunlit in a building's shadow) takes what reaches the character's head
float4 KKSU_SurfaceVisibility(float2 uv, float3 worldPos)
{
    float4 v = KKSU_LightVisibility(uv);
#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
    if (_KKSU_Unified.x > 0.5 && _KKSU_LightMaskSize.x >= 1.0 && _KKSU_HeadReachOn > 0.5)
    {
        int2 last = int2(_KKSU_LightMaskSize.xy) - 1;
        int2 texel = clamp(int2(saturate(uv) * _KKSU_LightMaskSize.xy), int2(0, 0), last);
        float sceneEye = LinearEyeDepth(KKSU_SceneDepthRaw(texel));
        float fragmentEye = -mul(UNITY_MATRIX_V, float4(worldPos, 1.0)).z;
        if (sceneEye > fragmentEye + 0.03 + 0.01 * fragmentEye)
            v = _KKSU_HeadReach;
    }
#endif
    return v;
}

// 0.9.12: the camera's exposure the plugin applies later to the whole picture (1 when it does not): highlights roll off
// where the picture will be bright, not where the surface is before the exposure (0.9.11's noon room never reached white:
// rolled off towards 1, then exposed by 0.47)
float _KKSU_CameraExposure;
float4 _KKSU_CameraWhite; // the camera's white balance the plugin applies later (rgb gains, a 1 when set; Room/CameraExposure.shader)
float4 _KKSU_RoomDebug; // 0.9.12: x 1 the room shows its indirect light only, 2 its occlusion, 3 the first light's visibility
// 0.9.14: 1 while the camera's own film curve (the game's colour grading turned into a filmic tone map) rolls the highlights
// off: the shaders' own highlight roll-off then stays out of its way
float _KKSU_CameraTonemap;

float KKSU_CameraExposure()
{
    return _KKSU_CameraExposure > 0.0 ? _KKSU_CameraExposure : 1.0;
}

// the exposure unified lighting adds (1 otherwise)
float KKSU_UnifiedExposure()
{
    return _KKSU_Unified.x > 0.5 && _KKSU_Unified.y > 0.0 ? _KKSU_Unified.y : 1.0;
}

#endif
