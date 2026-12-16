// KKS RT Bridge ray tracing library (compiled offline to DXIL, lib_6_3, by build.ps1).
//
// RayGen, mode 0 (nothing sent yet): a spinning test triangle seen from a fixed camera, coloured by barycentrics.
// RayGen, mode 1 (milestone 2): the game camera's view of the characters (preview window): one colour per mesh, a shadow
// ray towards the character light from every hit.
// ShadowRayGen (milestone 3): for every pixel of the game's depth texture, the world position is rebuilt through the
// camera's GPU projection, a normal is taken from the neighbouring depth texels, and one shadow ray goes towards the
// light. The result (1 lit, 0 in shadow) is the ray-traced shadow mask the D3D11 side merges into Unity's screen-space
// shadow mask, so every character material gets it without a shader change. A sparse grid of pixels also checks which
// way up the depth texture is stored (primary rays for both readings, compared with the depth): the bridge counts the
// agreements and picks the orientation itself.
// BadgeRayGen: the small crystal pyramid in the bottom-right corner (mod loaded, RT cores working), tumbling about two
// axes; far from the scene and in its own instance-mask bit.
// Row 0 of every texture here is the top row of that texture (D3D); the C# side draws the previews with flipped UVs.

RaytracingAccelerationStructure Scene : register(t0);
Texture2D<float> SceneDepth : register(t1);
RWTexture2D<float4> Output : register(u0);
RWTexture2D<float4> Badge : register(u1);
RWTexture2D<float> ShadowMask : register(u2);
RWByteAddressBuffer Counters : register(u3); // 0: agree (row 0 = top), 4: agree (row 0 = bottom), 8: samples,
                                             // 16-24: the room's indirect light (rgb x 64), 28: room texels (0.7.2);
                                             // 0.8.7: 12 probes traced, 32-60 per light the probes that see it
// 0.6.0: ray-traced ambient occlusion, half the depth's size: what the rays saw, and after the depth-aware blur (shared
// with D3D11: the unified shaders read it as _KKSU_RTAO). Rows follow the depth texture, like the shadow mask.
RWTexture2D<float> AORaw : register(u4);
RWTexture2D<float> AOOut : register(u5);
// 0.6.1: occlusion history, read and written in turn (x occlusion, y distance from that frame's camera, z frames averaged)
RWTexture2D<float4> AOHistory0 : register(u6);
RWTexture2D<float4> AOHistory1 : register(u7);
// 0.6.3: the occlusion of the room's pixels (1 on characters and where nothing is), multiplied into the camera's image;
// 0.6.4: y the characters' shadow on the room from the key light (1 lit)
RWTexture2D<float2> RoomAO : register(u8);
// 0.6.6: indirect light (rgb): the rays' result, its history (w = frames averaged), after the blur (shared: _KKSU_RTIndirect)
RWTexture2D<float4> GIRaw : register(u9);
RWTexture2D<float4> GIHistory0 : register(u10);
RWTexture2D<float4> GIHistory1 : register(u11);
RWTexture2D<float4> GIOut : register(u12);
// 0.8.0: unified lighting: the main lights' visibility per depth texel (rgba = light 0 - 3, 1 lit), for Unity's shaders
RWTexture2D<float4> LightMask : register(u13);
// 0.9.1: ray-traced reflections, half the depth's size: the rays' result (a: the surface's roughness, < 0 none), its history
// (a: frames averaged), after the filter (shared: _KKSU_RTReflection; a 1 where there is one)
RWTexture2D<float4> ReflRaw : register(u14);
RWTexture2D<float4> ReflHistory0 : register(u15);
RWTexture2D<float4> ReflHistory1 : register(u16);
RWTexture2D<float4> ReflOut : register(u17);
// 0.9.2: the probe volume (DDGI, after Majercik et al. 2019): 16 x 8 x 16 probes on a world lattice (cell x spacing) round
// the characters, 64 rays each a frame. Per probe an 8 x 8 octahedral tile of the light arriving from each direction and a
// 16 x 16 tile of how far the surfaces are that way (mean and mean square, for visibility), both with one-texel borders,
// blended over frames. A ray's hit is lit by the lights and by the probes themselves (last frame's): every bounce
RWTexture2D<float4> ProbeRays : register(u18);       // x ray, y probe: rgb radiance, a hit distance (< 0: a back face)
RWTexture2D<float4> ProbeIrradiance : register(u19); // 10 x 10 tiles, 64 a row
RWTexture2D<float2> ProbeDistance : register(u20);   // 18 x 18 tiles, 64 a row
RWTexture2D<uint4> ProbeState : register(u21);
// 0.9.67: the lights' visibility as this frame's rays found it (u22), and its history (u23 / u24, alternating frames):
// LightTemporalRayGen blends them into LightMask
RWTexture2D<float4> FogHistory0 : register(u25); // 0.10.13: the air's light (rgb in-scattered, a transmittance), history
RWTexture2D<float4> FogHistory1 : register(u26);
RWTexture2D<float4> FogOut : register(u27);      // shared with Unity
RWTexture2D<float4> LightRaw : register(u22);
RWTexture2D<float4> LightHistory0 : register(u23);
RWTexture2D<float4> LightHistory1 : register(u24);       // x probe: the cell it holds (xyz), w bit 0 inside geometry, 1 new, 8+ a mark

// 0.3.3: see-through parts. Every submesh of a mesh is one geometry of its bottom-level structure; one record per
// geometry (an instance's InstanceID is the index of its first record, GeometryIndex() picks the submesh). Submeshes
// whose material cuts by texture alpha (hair cards, lace, cut-outs) are non-opaque geometry: SceneAnyHit samples that
// alpha at the hit and lets the ray through below the cutoff. Everything else stays opaque (no any-hit call at all).
struct GeometryRecord
{
    uint Texture;    // slot in AlphaTextures, NoTexture = opaque
    uint MeshSlot;   // slot of the mesh's index and UV buffers
    uint FirstIndex; // where this submesh's triangles start in the mesh's index buffer
    float Cutoff;    // alpha below this lets light through
    float AlphaScale;
    uint ColorTexture; // 0.6.6: slot of the colour copy in ColorTextures, NoTexture = none
    uint Lightmap;     // 0.6.6: slot of the lightmap copy in ColorTextures, NoTexture = none
    uint Kind;         // 0.6.6: bit 0 the room's, bit 1 the mesh has uv1 (MeshUV1s; else the lightmap uses uv0),
                       // 0.7.1: bit 2 positions in MeshPositions, bits 8-12 the Unity layer; 0.8.6: bit 3 a character's
                       // colour copy in ColorTexture
    float4 ST;       // Unity's _MainTex_ST: uv * xy + zw
    float4 Tint;       // 0.6.6: the material's _Color
    float4 LightmapST; // 0.6.6: the renderer's lightmapScaleOffset; 0.8.6: a character's: its colour copy's ST
    uint EmissionTexture; // 0.8.8: slot of the emission map's copy in ColorTextures, NoTexture = none
    float3 Emission;      // 0.8.8: what the surface gives off (Standard's emission colour, game space), 0 = nothing
    float Smoothness;     // 0.9.1: Standard's smoothness (reflections), 0 = matte
    float Metallic;
    float Transmission;   // 0.9.1: how much light passes the surface (glass, leaves), 0 = none
    uint Flags;
    // 0.10.42: its transform last frame (rows of the 3x4); Kind bit 4: MeshPrevPositions holds where its vertices were then
    float4 PrevRow0;
    float4 PrevRow1;
    float4 PrevRow2;
    // 0.10.48: its transform this frame (rows of the 3x4), for reading its vertices outside a hit shader
    float4 NowRow0;
    float4 NowRow1;
    float4 NowRow2;
    float GlowLightShare; // 2026-12-13: of its glow, the share that lights the scene (BounceGlow, EmitterGlow); seen whole
    float3 GlowPad;
};
static const uint NoTexture = 0xFFFFFFFFu;
StructuredBuffer<GeometryRecord> Geometries : register(t2);
Texture2D<float> AlphaTextures[1024] : register(t0, space1); // the materials' texture alpha (R8 copies), MaxAlphaTextures
ByteAddressBuffer MeshIndices[4096] : register(t0, space2);  // per mesh slot: uint indices, MaxMeshSlots
ByteAddressBuffer MeshUVs[4096] : register(t0, space3);      // per mesh slot: float2 uv0 per vertex
SamplerState AlphaSampler : register(s0);
// 0.6.6: the same texture slots as float4: colour copies (sRGB, read linear) and lightmap copies (RGBA16F), and uv1 per mesh slot
Texture2D<float4> ColorTextures[1024] : register(t0, space4);
ByteAddressBuffer MeshUV1s[4096] : register(t0, space6);
ByteAddressBuffer MeshPositions[4096] : register(t0, space7); // 0.7.1: float3 per vertex (room meshes), for the hit's normal
// 0.10.42: the motion. Per mesh slot where its vertices were last frame (the layout of MeshPositions); per half-size texel
// where its surface was last frame: xyz that point minus this one's, w 1 on a character (AORayGen writes it, every history
// after it reads it)
ByteAddressBuffer MeshPrevPositions[4096] : register(t0, space10);
RWTexture2D<float4> Motion : register(u0, space10);
// 0.10.43: per half-size texel the smooth normal (packed) where AORayGen's ray from the camera met a character, 0 elsewhere
// (u1 space10 is the skin line's)
RWTexture2D<uint> SurfaceNormals : register(u2, space10);
// 2026-11-11: super resolution's motion vectors at the depth's size (ScreenMotionRayGen): now minus then in screen UV, as Unity's
RWTexture2D<float2> ScreenMotion : register(u3, space10);
// stage 2 (the skin line): the characters' smoothness per pixel, as their skin's shader works it out (KKSU_SkinSmoothness: the
// face's T-zone, lips, nipples, mucosa, sweat, liquid), drawn by the skin's pre-pass last frame (after this frame's rays): R the
// smoothness, G the distance from the camera (m), 0 where no skin was drawn. Camera-sized; unbound: the materials' alone
Texture2D<float4> CharacterSmoothness : register(t0, space11); // x smoothness, y distance, zw (2026-11-12) the tissue: lips / cleft, mucosa

cbuffer Frame : register(b0)
{
    float4 CameraPos;     // xyz world position, w: time in seconds
    float4 InvViewProj0;  // rows of inverse(projection * worldToCamera), Unity / OpenGL clip space (z -1..1)
    float4 InvViewProj1;
    float4 InvViewProj2;
    float4 InvViewProj3;
    float4 LightDir;      // xyz towards the light, w: mode (0 test triangle, 1 game camera)
    float4 Params;        // x: preview brightness in shadow, y: max distance, z: preview ray offset, w: preview shows the shadow mask
    float4 BadgeCenter;   // xyz: where the badge pyramid floats (far from everything)
    float4 InvGpu0;       // rows of inverse(GPU projection * worldToCamera): depth-texture values -> world
    float4 InvGpu1;
    float4 InvGpu2;
    float4 InvGpu3;
    float4 ShadowParams;  // x: depth stored bottom-up (1) / top-down (0), y: normal offset (m per m of distance), z: shadow strength,
                          // w: contact gap (m)
    float4 AOParams;      // x: occlusion radius (m), y: rays per texel, z: traced this frame, w: frame number (0.6.1)
    float4 PrevVP0;       // 0.6.1: rows of the previous traced frame's GPU projection * worldToCamera
    float4 PrevVP1;
    float4 PrevVP2;
    float4 PrevVP3;
    float4 PrevCameraPos; // xyz that frame's camera, w: 1 when the history can be used
    float4 GIParams;      // 0.6.6: x traced this frame, y rays per texel, z ray length (m), w what a character returns
    float4 GIEnvironment; // 0.6.6: rgb what a ray that leaves returns; 0.8.3: w 1 = the indirect light's rays pass see-through geometry
    float4 RoomParams;    // 0.7.1: x the room's lights (0: rays see the room as its texture times its lightmap), y 1 = gamma space,
                          // 0.7.2: z what a character returns relative to the room's average
    float4 RoomAmbient[3]; // 0.7.1: Unity's ambient above, at the horizon, below
    // 0.7.1: per light 4 float4: (position or direction towards it, type 1 directional / 2 point / 3 spot),
    // (colour x intensity, range), (spot forward, cos of half its angle), (culling mask bits, casts shadows, -, -)
    float4 Lights[64]; // 0.9.88: 16 lights (was 8)
    float4 Bounce;        // 0.7.2: rgb the room's average indirect light (0: none yet), w how much feeds back (bounces after the first)
    float4 Unified;       // 0.8.0: x unified lighting, y the one reflectance every surface has for the rays, z the brightest a ray brings back
    float4 Material;      // 0.8.5: x 1 = the room's own colours for the bounces, y their scale; 0.8.7: z the key light's
                          // shadow-mask blockers (0: characters only), w probes
    float4 Probes[4];     // 0.8.7: points on the characters from which each light's reach is traced
    float4 EmissionParams; // 0.8.8: x how strongly glowing surfaces light their surroundings; 0.9.67: y 1 = the lights' visibility history can be used;
                           // 0.10.34: z 1 = a lamp's glass glows only; 2026-11-13: w 1 = the bounces' hits reflect with their highlight
    float4 Reflection;     // 0.9.1: x on, y the least smoothness traced, z the sky seen in reflections, w most frames averaged
    float4 ProbeVolume;    // 0.9.2: xyz the volume's first cell (world cell coordinates), w the spacing (m)
    float4 ProbeParams;    // 0.9.2: x on, y hysteresis; 0.9.85: z the lights' histories scaled by this (once, 1 otherwise); 0.9.87: w 1 = every probe afresh
    float4 ProbeRotation[3]; // 0.9.2: this frame's random turn of the probes' rays (rows)
    float4 WaterRects[4];  // 0.9.4: water surfaces seen from above: x min x, y min z, z max x, w max z
    float4 WaterHeights;   // 0.9.4: their heights (world y)
    float4 WaterParams;    // 0.9.4: x how many, y their smoothness; 2026-12-13: z the wind (m/s, 0: y for all)
    float4 SkySunHue;      // 0.9.74: rgb the sun's hue (luma 1), w 1 when set
    float4 IndoorCap;      // 0.9.86: x the roof's height, y the floor's, z 1 on an indoor map; 0.9.95: w the slit test's offset (m)
    float4 IndoorRect;     // 0.9.86: the building's footprint (min x, min z, max x, max z)
    float4 FogParams;      // 0.10.13: x on (2026-12-13: 2 the sky's light without its occlusion, as before), y the open air's scattering (1/m), z indoors' (dust), w the phase's anisotropy g
    float4 ReSTIRParams;   // 0.10.15: x 0 off / 1 on, no history yet / 2 on; y the history's cap (frames), z neighbours, w their reach (texels)
    float4 CloudParams;    // 0.10.16: the cloud layer (KKSUClouds.cginc): x coverage, y height (m), zw the wind's drift (m)
    float4 CloudShape;     // 0.10.16: x the clouds' size (m), y the clouds' depth over their base (m), z shadows on, w 1 on
    float4 CloudSun;       // 0.10.16: rgb the sun's light (a Unity light colour: irradiance over pi), w 1 when set
    float4 PerfParams;     // 0.10.18: x 1 = see-through surfaces (leaves, glass) let light through (0: they block, a measurement switch);
                           // 0.10.20: y the penumbra's extra shadow rays (0: 14)
    float4 EmitterParams;  // 0.10.21: x how many glowing ranges are listed (Emitters), y 1 on, z candidates per texel
    float4 SkinParams;     // stage 2 (the skin line): x the light through thin skin on, yzw the diffuse mean free path per channel (mm)
    float4 SkinSlab0;      // stage 2: xyz the depth of the first scattering z0 = 1 / sigma_t' per channel (mm)
    float4 SkinSlab1;      // stage 2: xyz the extrapolated boundary zb = 2 A D per channel (mm); 2026-11-13: w 1 = trace the crease's enclosure
    float4 DIParams;       // 0.10.53: ReSTIR DI for lights 4 - 15 and the glowing pieces: x 0 off / 1 on, no history yet / 2 on;
                           // y the history's cap (M), z neighbours, w their reach (texels)
    float4 ManyFilterParams; // 0.10.57: ManyFilterRayGen's radius (half-size texels): x on the room, y on a character;
                             // 2026-11-11: z the lights' size factor (soft shadows: RTB_SetLightSize), 0 read as 1;
                             // 2026-11-13: w bits: 1 ReSTIR DI's visibility reuse occluded-or-not, 2 the bounces' shadow rays
                             // pass glass, paper and leaves by their share
    float4 RTScaleParams;    // 2026-11-11: x the reduced-size steps' scale (2 half size, 3 a third, 4 a quarter; 0 read as 2),
                             // y GIRayGen's tiles; 2026-11-13: zw the jitter's change since the history camera (screen UV, y up)
    float4 SkinTissues[6];   // stage 2 (2026-11-12): the lips' (0 - 2) then the mucosa's (3 - 5) slab optics: mfp, z0, zb (mm), w 1 measured
    float4 WaterWave;        // 2026-12-13: x time (s), yz the wind's direction over the water (xz), w bits: 0 the reference ([Debug] Water reference
                             // by total slope), 1 - 4 which surfaces have the spectrum's waves (a map's own water)
    float4 SkinScatter;      // 2026-12-13 (the skin line): x the traced subsurface scattering on, yzw Burley's shape distance d per
                             // channel (mm on the skin)
};

// 2026-11-11 (M1): the reduced-size steps' texels against the screen's pixels: a texel covers HalfScale() x HalfScale() pixels
// and stands for the one at their centre (half size: the top-left of its 2 x 2, as before)
uint HalfScale()
{
    return RTScaleParams.x > 1.5 ? uint(RTScaleParams.x + 0.5) : 2u;
}

uint2 HalfToFull(uint2 index)
{
    uint s = HalfScale();
    return index * s + (s - 1u) / 2u;
}

// 0.10.16: the cloud layer, the same code the visible sky (PhysicalSky.shader) draws it with
#include "../unity/KKSUnified/Assets/KKSUnified/Shaders/KKSUClouds.cginc"

// 0.10.18: the clouds as two small maps built once a frame (CloudMapRayGen): the layer as seen from the camera's place
// (512 x 256 over the upper hemisphere: rgb its light, a what gets through) and its shadow round the camera (256 x 256
// cells of 16 m where the sun's rays cross the layer's middle). Marching the layer for every ray that left, and the field
// for every light evaluation, cost 27 ms in the forest (23 -> 50 ms for the indirect light)
RWStructuredBuffer<float4> CloudMaps : register(u30);
static const uint CloudSkyWidth = 512u, CloudSkyHeight = 256u, CloudShadowSize = 256u; // the sky map 512 x 256 (the water mirrors it)
static const float CloudShadowCell = 16.0;

float3 CloudSunToward()
{
    float2 sxz = float2(RoomAmbient[0].w, RoomAmbient[1].w);
    return float3(sxz.x, sqrt(saturate(1.0 - dot(sxz, sxz))), sxz.y);
}

// the shadow map's middle: where the sun's ray from the camera crosses the layer
float2 CloudShadowCentre()
{
    return KKSU_CloudShadowPoint(CameraPos.xyz, CloudSunToward(), CloudParams, CloudShape);
}

// the sun's light through the clouds at p (1 without them)
float CloudLight(float3 p, float3 toSun)
{
    if (CloudShape.w < 0.5 || CloudShape.z < 0.5 || toSun.y <= 0.02 || p.y >= CloudParams.y)
        return 1.0;
    // 2026-11-12 (generality review): only the sun's light (from where the sky's sun stands, within 5 degrees: its disc and
    // the soft shadows' spread) passes the clouds; a studio's own directional lights and the characters' light came under
    // drifting cloud shadows too, indoors as well
    if (dot(toSun, CloudSunToward()) < 0.996)
        return 1.0;
    float2 cell = (KKSU_CloudShadowPoint(p, toSun, CloudParams, CloudShape) - CloudShadowCentre()) / CloudShadowCell + float(CloudShadowSize) * 0.5 - 0.5;
    if (any(cell < 0.0) || any(cell > float(CloudShadowSize) - 1.0))
        return KKSU_CloudShadow(p, toSun, CloudParams, CloudShape);
    int2 c = int2(floor(cell));
    float2 f = cell - floor(cell);
    uint offset = CloudSkyWidth * CloudSkyHeight;
    uint2 c1 = uint2(min(c + 1, int(CloudShadowSize) - 1));
    float a = CloudMaps[offset + uint(c.y) * CloudShadowSize + uint(c.x)].x;
    float b = CloudMaps[offset + uint(c.y) * CloudShadowSize + c1.x].x;
    float d = CloudMaps[offset + c1.y * CloudShadowSize + uint(c.x)].x;
    float e = CloudMaps[offset + c1.y * CloudShadowSize + c1.x].x;
    return lerp(lerp(a, b, f.x), lerp(d, e, f.x), f.y);
}

// the layer along d from the camera's place, from the sky map (bilinear; around in azimuth)
float4 CloudSkyAt(float3 d)
{
    float elevation = asin(saturate(d.y));
    float azimuth = atan2(d.z, d.x);
    if (azimuth < 0.0)
        azimuth += 6.2831853;
    float2 p = float2(azimuth / 6.2831853 * float(CloudSkyWidth), elevation / 1.5707963 * float(CloudSkyHeight)) - 0.5;
    int2 c = int2(floor(p));
    float2 f = p - floor(p);
    uint x0 = uint((c.x + int(CloudSkyWidth)) % int(CloudSkyWidth)), x1 = (x0 + 1u) % CloudSkyWidth;
    uint y0 = uint(clamp(c.y, 0, int(CloudSkyHeight) - 1)), y1 = uint(clamp(c.y + 1, 0, int(CloudSkyHeight) - 1));
    float4 a = CloudMaps[y0 * CloudSkyWidth + x0], b = CloudMaps[y0 * CloudSkyWidth + x1];
    float4 g = CloudMaps[y1 * CloudSkyWidth + x0], h = CloudMaps[y1 * CloudSkyWidth + x1];
    return lerp(lerp(a, b, f.x), lerp(g, h, f.x), f.y);
}

struct Payload
{
    float T;        // hit distance, < 0 = miss
    uint Instance;  // InstanceIndex() of the hit; the badge's packed colour
    float2 Bary;    // barycentrics of the hit
    uint Record;    // 0.6.6: the hit geometry's record (InstanceID() + GeometryIndex())
    uint Primitive; // 0.6.6: the hit triangle
    uint Normal;    // 0.7.1: the room surface's normal facing the ray (octahedral 2 x 16 bits), 0 = not known
};

static const uint MissPrimary = 0;
static const uint MissShadow = 1;
static const uint MaskScene = 0x01;   // characters
static const uint MaskRoom = 0x04;    // 0.6.1: the room (occlusion and the preview see it; key-light shadows do not)
static const uint MaskRoomLit = 0x08; // 0.8.1: the room's meshes that cast no shadow or glow: seen, never blocking light
static const uint MaskSceneThin = 0x10; // 0.8.3: a character's mesh of see-through cards only (hair): seen by shadow rays
static const uint MaskCharacters = MaskScene | MaskSceneThin;
static const uint MaskRoomNoShadow = 0x20; // 0.8.5: casts no shadow in Unity: blocks lamps inside the room only
// 0.8.6: the room's shell round the characters (floor, walls, ceiling), casting shadows in Unity or not: lights casting
// no shadow (the map's sun) pass it, lamps inside the room do not
static const uint MaskRoomShell = 0x40;
static const uint MaskRoomShellNoShadow = 0x80;
static const uint MaskSeen = MaskCharacters | MaskRoom | MaskRoomLit | MaskRoomNoShadow | MaskRoomShell | MaskRoomShellNoShadow;
static const uint MaskBadge = 0x02;

float3 Transform(float4 r0, float4 r1, float4 r2, float4 r3, float4 v)
{
    float4 world = float4(dot(r0, v), dot(r1, v), dot(r2, v), dot(r3, v));
    return world.xyz / world.w;
}

// clip-space point -> world position through the game camera's own matrices (OpenGL clip space, z -1..1)
float3 Unproject(float2 ndc, float z)
{
    return Transform(InvViewProj0, InvViewProj1, InvViewProj2, InvViewProj3, float4(ndc, z, 1.0));
}

// a depth-texture value -> world position through the GPU projection (D3D: z 0..1, reversed: 1 at the near plane)
float3 FromDepth(float2 ndc, float depth)
{
    return Transform(InvGpu0, InvGpu1, InvGpu2, InvGpu3, float4(ndc, depth, 1.0));
}

float3 InstanceColor(uint index)
{
    uint h = (index + 1) * 2654435761u;
    return 0.45 + 0.55 * float3(float(h & 255u), float((h >> 8) & 255u), float((h >> 16) & 255u)) / 255.0;
}

// the game renders in linear colour space and Unity encodes to sRGB on output: store linear values
float3 ToLinear(float3 srgb)
{
    return pow(saturate(srgb), 2.2);
}

float4 ToOutput(float3 srgb)
{
    return float4(ToLinear(srgb), 1.0);
}

float3 Background(uint2 index, float2 size)
{
    float v = float(index.y) / size.y;
    return lerp(float3(0.20, 0.28, 0.40), float3(0.06, 0.08, 0.12), v);
}

uint PackColor(float3 c)
{
    uint3 q = uint3(saturate(c) * 1023.0 + 0.5);
    return q.r | (q.g << 10) | (q.b << 20);
}

float3 UnpackColor(uint p)
{
    return float3(float(p & 1023u), float((p >> 10) & 1023u), float((p >> 20) & 1023u)) / 1023.0;
}

Payload NewPayload(float t)
{
    Payload p;
    p.T = t;
    p.Instance = 0;
    p.Bary = float2(0.0, 0.0);
    p.Record = 0;
    p.Primitive = 0;
    p.Normal = 0;
    return p;
}

// how much of the light gets through between origin and the light (the instances in mask): 1 nothing in the way, 0 blocked.
// 0.9.1: surfaces that let light through (glass, leaves) pass part of it: SceneAnyHit multiplies it into the payload
float Transmittance(float3 origin, float3 direction, float tMin, float tMax, uint mask)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = tMin;
    ray.TMax = tMax;
    Payload p = NewPayload(1.0); // stays positive unless the shadow miss shader runs
    p.Bary = float2(1.0, 0.0);   // the light that is still going
    // not forced opaque (0.3.2 was): cut-out geometry goes through SceneAnyHit, the rest stays on the fast path
    TraceRay(Scene, RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_CLOSEST_HIT_SHADER, mask, 0, 0, MissShadow, ray, p);
    return p.T < 0.0 ? saturate(p.Bary.x) : 0.0;
}

// true when (nearly) nothing in the scene lies between origin and the light
bool Visible(float3 origin, float3 direction, float tMin, float tMax, uint mask)
{
    return Transmittance(origin, direction, tMin, tMax, mask) > 0.5;
}

// 0.8.1: defined further down, used by the preview
float3 UnpackNormal(uint v);
float3 RoomLight(uint i, float3 position, float3 n, out float3 toLight, out float lightDistance);
float LightShare(uint i);
float LightReach(uint i, float lightDistance);
uint LightBlockers(uint i);
float LightFalloff(float4 a, float4 b, float distance2);
float3 SurfaceAlbedo(Payload p);
float3 SurfaceEmission(Payload p);
float3 RoomAmbientAt(float3 n);
float3 ProbeIrradianceAt(float3 position, float3 normal, float3 incoming);
float3 ProbeIrradianceAtLive(float3 position, float3 normal, float3 incoming);
float3 ProbeIrradianceCover(float3 position, float3 normal, float3 incoming, out float covered, bool filtered = true);
uint HashTexel(uint2 p); // 0.10.54: HitInGap
uint KeyBlockers();
float3 HalfTexelWorld(uint2 index, out float distance, out uint2 texel, out uint2 depthDims); // 0.10.47: AOFilter4RayGen
float RoughnessOf(float smoothness); // 2026-11-13: BounceBrdf
float3 RefBrdf(float3 n, float3 v, float3 l, float3 diffColor, float3 f0, float alpha);

// 0.8.3: the indirect light's rays: through see-through geometry (hair cards, lace, a tail's spikes) without stopping at
// it. The indirect light is soft anyway; a ray inside a head of hair otherwise stops at every card to read its texture
// (0.8.1 / 0.8.2: 30+ ms for the occlusion and indirect step with a long-haired character).
uint IndirectRayFlags()
{
    // 0.9.2: the see-through geometry left as such (hair-only meshes are left out by IndirectMask) is met as solid, without
    // any-hit calls. 0.8.3 - 0.9.1 passed it (RAY_FLAG_CULL_NON_OPAQUE): once the trees' leaves were cut out (0.9.1) the rays
    // walked through whole canopies, 22 ms for the indirect light outdoors
    return GIEnvironment.w > 0.5 ? RAY_FLAG_FORCE_OPAQUE : RAY_FLAG_NONE;
}

// what they see: without the meshes made only of see-through cards while they pass them
uint IndirectMask(uint mask)
{
    return GIEnvironment.w > 0.5 ? (mask & ~MaskSceneThin) : mask;
}

// 0.9.22: whether a closest hit of a ray forced opaque fell in a gap of a cut-out part (a leaf atlas between its leaves,
// a fence, lace): there the ray should have gone on
bool HitInGap(Payload p)
{
    if (p.T < 0.0)
        return false;
    GeometryRecord g = Geometries[p.Record];
    // 0.10.54: a character's surface that lets light through (hair: its class, by its colour) lets the ray on by its share,
    // as the shadow rays pass it (PassesLight): one lock of hair dims, several overlapping darken. Decided per hit (where the
    // ray landed, the frame), averaged by the histories. Met as solid (0.9.2 - 0.10.53), a strand lying on the cheek cut a
    // black line into the occlusion and a dark patch into the indirect light beside it, and the skin's scattering filled it
    // red: streaks along the hair at the temples (the skin line's noon close-up, 2026-11-02)
    if ((g.Kind & 1u) == 0u && g.Transmission > 0.0 && PerfParams.x > 0.5)
    {
        uint h = HashTexel(uint2(asuint(p.T) ^ (p.Primitive * 0x9E3779B9u), asuint(p.Bary.x) ^ asuint(p.Bary.y) ^ (uint(AOParams.w) * 0x85EBCA6Bu)));
        if (float(h & 0xFFFFu) / 65536.0 < g.Transmission)
            return true;
    }
    if (g.Texture == NoTexture || g.MeshSlot == NoTexture)
        return false;
    uint3 corners = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + p.Primitive * 3u) * 4u);
    ByteAddressBuffer uvs = MeshUVs[NonUniformResourceIndex(g.MeshSlot)];
    float2 uv0 = asfloat(uvs.Load2(corners.x * 8u));
    float2 uv1 = asfloat(uvs.Load2(corners.y * 8u));
    float2 uv2 = asfloat(uvs.Load2(corners.z * 8u));
    float2 b = p.Bary;
    float2 uv = (uv0 * (1.0 - b.x - b.y) + uv1 * b.x + uv2 * b.y) * g.ST.xy + g.ST.zw;
    float alpha = AlphaTextures[NonUniformResourceIndex(g.Texture)].SampleLevel(AlphaSampler, uv, 0.0) * g.AlphaScale;
    return alpha < g.Cutoff;
}

// 0.9.22: the occlusion's, indirect light's and probes' rays through the gaps of cut-out parts. Forced opaque (one closest
// hit per trace, no any-hit calls: 0.8.3 - 0.9.1's any-hit walk through whole canopies cost 22 ms outdoors), and a hit in a
// gap carries the ray on from there, up to 4 traces (a canopy a few cards deep). 0.9.2 - 0.9.21 stopped at the first card:
// canopies were solid, black inside and under them, and the trees' shade as dark as a building's.
// steps: how many traces at most (the occlusion's short rays 2, the indirect light's first ray 3, its second bounce 2,
// the probes 3: 4 for all cost 8 - 13 ms for the indirect light and up to 10 ms for the occlusion with the camera in a bush)
void TraceThroughGaps(RayDesc ray, uint flags, uint mask, inout Payload p, uint steps)
{
    float travelled = 0.0;
    [loop]
    for (uint step = 0u; step < steps; step++)
    {
        p = NewPayload(-1.0);
        TraceRay(Scene, flags, mask, 0, 0, MissPrimary, ray, p);
        if (p.T < 0.0)
            return;
        if (step + 1u >= steps || !HitInGap(p))
        {
            p.T += travelled;
            return;
        }
        float advance = p.T + 0.002;
        travelled += advance;
        ray.Origin += ray.Direction * advance;
        ray.TMax -= advance;
        ray.TMin = 0.0;
        if (ray.TMax <= 0.001)
        {
            p.T = -1.0;
            return;
        }
    }
}

// 0.10.22: one TraceRay call for both kinds of ray. Every call of this function is inlined where it is used, and each
// TraceRay in a shader costs the driver's compiler (it splits the shader there): the two calls here (the forced-opaque walk
// through the gaps, the shadow ray through SceneAnyHit) made the indirect light's shader take 40 s to compile, the game
// "not responding" meanwhile after every changed DLL. Same rays and results as 0.9.22 - 0.10.21's two branches
// 2026-11-17: traces, how many at most through the gaps (forced opaque): 2 for the occlusion's short rays and the lights'
// shadows; the indirect light's spatial reuse asks for the candidates' own count (VisibleIndirect below)
float TransmittanceIndirect(float3 origin, float3 direction, float tMin, float tMax, uint mask, uint traces = 2u)
{
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = tMin;
    ray.TMax = tMax;
    // 0.9.22: forced opaque, through the gaps of cut-out parts (two traces at most); else the shadow ray, cut-out geometry
    // through SceneAnyHit (the light still going in Bary.x)
    bool opaque = GIEnvironment.w > 0.5;
    uint flags = opaque ? RAY_FLAG_FORCE_OPAQUE : (RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_CLOSEST_HIT_SHADER);
    uint miss = opaque ? MissPrimary : MissShadow;
    uint steps = opaque ? traces : 1u;
    uint rayMask = IndirectMask(mask);
    float carried = 1.0;
    [loop]
    for (uint step = 0u; step < steps; step++)
    {
        Payload p = NewPayload(opaque ? -1.0 : 1.0);
        p.Bary = opaque ? float2(0.0, 0.0) : float2(1.0, 0.0);
        TraceRay(Scene, flags, rayMask, 0, 0, miss, ray, p);
        if (!opaque)
            return p.T < 0.0 ? saturate(p.Bary.x) : 0.0;
        if (p.T < 0.0)
            return carried;
        if (step + 1u >= steps)
            return 0.0;
        if (!HitInGap(p))
        {
            // 2026-11-13: a room surface that lets light through (glass, paper, leaves) passes its share, as the lights' own
            // shadow rays and the reference path tracer pass it. Met as solid, what a lamp lit through a window, a shoji or a
            // plant's leaves was dark where the indirect light's rays landed on it, and its bounce was lost. One sheet (the
            // two traces)
            GeometryRecord g = Geometries[p.Record];
            if ((g.Kind & 1u) == 0u || !(g.Transmission > 0.0) || PerfParams.x < 0.5 || (uint(ManyFilterParams.w + 0.5) & 2u) == 0u)
                return 0.0;
            carried *= saturate(g.Transmission);
        }
        float advance = p.T + 0.002;
        ray.Origin += ray.Direction * advance;
        ray.TMax -= advance;
        ray.TMin = 0.0;
        if (ray.TMax <= 0.001)
            return carried;
    }
    return carried;
}

bool VisibleIndirect(float3 origin, float3 direction, float tMin, float tMax, uint mask, uint traces = 2u)
{
    return TransmittanceIndirect(origin, direction, tMin, tMax, mask, traces) > 0.5;
}

[shader("raygeneration")]
void RayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    float2 size = float2(DispatchRaysDimensions().xy);
    float2 ndc = (float2(index) + 0.5) / size * 2.0 - 1.0;
    ndc.y = -ndc.y;
    Payload payload = NewPayload(-1.0);

    if (LightDir.w < 0.5)
    {
        // milestone 1 test view
        RayDesc ray;
        ray.Origin = float3(0.0, 0.0, -2.5);
        ray.Direction = normalize(float3(ndc.x * size.x / size.y, ndc.y, 1.8));
        ray.TMin = 0.001;
        ray.TMax = 100.0;
        TraceRay(Scene, RAY_FLAG_NONE, MaskCharacters, 0, 0, MissPrimary, ray, payload);
        if (payload.T < 0.0)
        {
            Output[index] = ToOutput(Background(index, size));
            return;
        }
        float3 bary = float3(1.0 - payload.Bary.x - payload.Bary.y, payload.Bary.x, payload.Bary.y);
        Output[index] = ToOutput(bary * (0.8 + 0.2 * sin(CameraPos.w * 2.0)));
        return;
    }

    if (Params.w > 0.5 && Params.w < 1.5)
    {
        // the shadow mask traced this frame, exactly what goes into the game's screen-space shadow mask: grey where the
        // depth has a surface (white lit, dark in shadow), blue where it has none. Mask rows follow the depth texture's
        // row order; preview row 0 is the top of the screen.
        uint maskWidth, maskHeight;
        ShadowMask.GetDimensions(maskWidth, maskHeight);
        uint2 texel = uint2((float2(index) + 0.5) / size * float2(maskWidth, maskHeight));
        texel = min(texel, uint2(maskWidth - 1u, maskHeight - 1u));
        if (ShadowParams.x > 0.5)
            texel.y = maskHeight - 1u - texel.y;
        float m = ShadowMask[texel];
        float surface = SceneDepth[texel];
        Output[index] = surface > 0.0 ? ToOutput((0.12 + 0.88 * m).xxx) : ToOutput(float3(0.10, 0.14, 0.24));
        return;
    }

    // game camera view of the characters: from the near plane through the far plane of this pixel
    float3 nearPoint = Unproject(ndc, -1.0);
    float3 farPoint = Unproject(ndc, 1.0);
    RayDesc primary;
    primary.Origin = nearPoint;
    primary.Direction = normalize(farPoint - nearPoint);
    primary.TMin = 0.0;
    primary.TMax = Params.y;
    TraceRay(Scene, RAY_FLAG_NONE, MaskSeen, 0, 0, MissPrimary, primary, payload);
    if (payload.T < 0.0)
    {
        Output[index] = ToOutput(Background(index, size) * 0.6);
        return;
    }
    float3 hit = primary.Origin + primary.Direction * payload.T;
    // 0.8.1: unified lighting: the preview shows the rays' world as it is lit: every light with its shadow, the room's
    // colours (characters grey), no bounces; the exposure, then a soft roll-off. 0.8.2: its own preview mode (Params.w 2)
    if (Params.w > 1.5 && Unified.x > 0.5)
    {
        float3 pn = payload.Normal != 0u ? UnpackNormal(payload.Normal) : -primary.Direction;
        float3 lightSum = float3(0.0, 0.0, 0.0);
        uint lights = min(uint(RoomParams.x + 0.5), 16u);
        [loop]
        for (uint i = 0; i < lights; i++)
        {
            float3 toLight;
            float lightDistance;
            float3 c = RoomLight(i, hit, pn, toLight, lightDistance) * LightShare(i);
            if (max(c.r, max(c.g, c.b)) <= 0.0)
                continue;
            if (Visible(hit + pn * 0.01, toLight, 0.001, LightReach(i, lightDistance), LightBlockers(i)))
                lightSum += c;
        }
        float3 colour = (SurfaceAlbedo(payload) * lightSum + SurfaceEmission(payload)) * Unified.w;
        Output[index] = ToOutput(colour / (1.0 + colour));
        return;
    }
    bool lit = Visible(hit - primary.Direction * Params.z, normalize(LightDir.xyz), Params.z, Params.y, MaskCharacters);
    float shade = lit ? 1.0 : Params.x;
    // 0.8.3: unified lighting: every light's shadow, the room's objects' too (weighted by how much light each brings here)
    if (Unified.x > 0.5)
    {
        float3 sn = payload.Normal != 0u ? UnpackNormal(payload.Normal) : -primary.Direction;
        float total = 0.0, seen = 0.0;
        uint lights = min(uint(RoomParams.x + 0.5), 16u);
        [loop]
        for (uint i = 0; i < lights; i++)
        {
            float3 toLight;
            float lightDistance;
            float c = sqrt(max(dot(RoomLight(i, hit, sn, toLight, lightDistance), float3(0.299, 0.587, 0.114)), 0.0));
            if (c <= 0.0)
                continue;
            total += c;
            if (Visible(hit + sn * 0.01, toLight, 0.001, LightReach(i, lightDistance), LightBlockers(i)))
                seen += c;
        }
        shade = total > 0.0 ? lerp(Params.x, 1.0, seen / total) : Params.x;
    }
    float fade = saturate(1.15 - payload.T / max(Params.y, 0.001));
    Output[index] = ToOutput(InstanceColor(payload.Instance) * shade * fade);
}

// ---- milestone 3: the ray-traced shadow mask from the game's depth texture

float2 DepthNdc(uint2 texel, float2 size, bool bottomUp)
{
    float2 uv = (float2(texel) + 0.5) / size;
    // row 0 at the top of the screen: ndc.y = +1 there; stored bottom-up: -1
    return float2(uv.x * 2.0 - 1.0, bottomUp ? uv.y * 2.0 - 1.0 : 1.0 - uv.y * 2.0);
}

// 0.9.64: the soft shadows' penumbra rays: points of a unit disc on a golden-angle spiral (even over the disc), turned
// 0.10.20: how many (PerfParams.y; 14 when unset): with the lights' visibility blended over frames (0.9.67) fewer do
uint PenumbraCount()
{
    return PerfParams.y > 0.5 ? clamp(uint(PerfParams.y + 0.5), 2u, 30u) : 14u;
}
#define PenumbraRays PenumbraCount()

// each pixel's turn of the spiral: a hash with no structure (as HashTexel, defined further down)
float PenumbraTurn(uint2 p)
{
    uint h = p.x * 1973u + p.y * 9277u + 26699u;
    h = (h ^ (h >> 16)) * 0x7feb352du;
    h = (h ^ (h >> 15)) * 0x846ca68bu;
    h = h ^ (h >> 16);
    return float(h & 0xFFFFu) / 65536.0;
}

// 2026-11-11: the lights' size factor for the soft shadows (the panel's shadow softness, RTB_SetLightSize; 0, not set: 1)
float LightSizeFactor()
{
    return ManyFilterParams.z > 0.0 ? ManyFilterParams.z : 1.0;
}

float2 SpiralPoint(uint k, float turn)
{
    float r = sqrt((float(k) + 0.5) / float(PenumbraRays));
    float a = float(k) * 2.3999632 + turn;
    return float2(cos(a), sin(a)) * r;
}

// 0.10.72: n points spread over the unit disc by area on a golden-angle spiral, turned (SpiralPoint for any count)
float2 SpiralPointN(uint k, uint n, float turn)
{
    float r = sqrt((float(k) + 0.5) / float(n));
    float a = float(k) * 2.3999632 + turn;
    return float2(cos(a), sin(a)) * r;
}

// 0.10.72: how far from a light's disc centre (a share of its radius) a pixel's first two rays go this frame, drawn by area:
// the pixel's own start (a hash) stepped each frame along R2's second axis (0.7548777), so it does not line up with the
// golden-ratio turn. 0.9.27 - 0.10.71 kept the pair at 0.7 of the radius: through a leaf gap smaller than the pair's spread
// only a ring of the ground saw the sun, and the sun's pinhole images under trees came out as hollow circles
float PairRadius(uint2 index, float salt)
{
    float step = 0.7548777 * float(uint(AOParams.w) & 4095u);
    return sqrt(frac(PenumbraTurn(index.yx + uint2(7u, 13u)) + salt + step));
}

// 0.10.72: the lights' visibility after last frame's blend (LightTemporalRayGen), at this pixel, not reprojected: it only
// picks where more rays go, never the result. 0 where the histories are not there
float4 LastLightVisibility(uint2 index)
{
    if (EmissionParams.y < 0.5)
        return float4(0.0, 0.0, 0.0, 0.0);
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    return odd ? LightHistory0[index] : LightHistory1[index];
}

// 0.10.72: in between last frame (a dapple of sun through leaves, a penumbra): more rays whether or not this frame's pair
// agrees. A leaf gap lets a few hundredths of the disc through: over most of its pinhole image both rays of the pair are
// blocked, and adding rays only where they disagreed made the dapples a fraction as bright as they are and hollow. Picked by
// last frame, not by this frame's rays, so it does not bias what the rays find
// Half of those pixels a frame, in a checkerboard that swaps each frame (each frame stays unbiased, the history gathers both
// halves): the park seen from above cost 9.2 -> 11.7 ms of shadows with every one each frame (tm_dapple, 20261103)
bool PartialBefore(uint2 index, float last)
{
    bool turn = ((index.x + index.y + uint(AOParams.w)) & 1u) == 0u;
    return turn && last > 0.02 && last < 0.98;
}

// 0.10.48: the shadow terminator (Hanika 2021, "Hacking the Shadow Terminator", Ray Tracing Gems II, ch. 4). The shading
// takes the smooth vertex normals, the shadow rays leave the flat triangles: where the light grazes a coarse mesh (a sleeve's
// folds, a low-poly arm) a triangle's neighbours shadow it and the light ends in polygons along its edges (a white sleeve in
// the minshuku's evening sun). The rays' start is moved onto the smooth surface the vertex normals describe: per corner the
// point projected onto that corner's tangent plane where it lies below it, the three blended by the barycentrics. Characters
// only (their meshes are the coarse ones), where last frame's motion says this pixel showed one: one ray from the camera that
// sees only the characters, its triangle met at the depth's distance. Returns how far to move the rays' start
float3 TerminatorOffset(uint2 pixel, float2 size, bool bottomUp, float depthDistance)
{
    uint aoWidth, aoHeight;
    AOHistory0.GetDimensions(aoWidth, aoHeight);
    if (aoWidth == 0u || aoHeight == 0u || Motion[min(pixel / HalfScale(), uint2(aoWidth, aoHeight) - 1u)].w < 0.5)
        return float3(0.0, 0.0, 0.0);
    float2 ndc = DepthNdc(pixel, size, bottomUp);
    float3 nearPoint = Unproject(ndc, -1.0);
    RayDesc ray;
    ray.Origin = nearPoint;
    ray.Direction = normalize(Unproject(ndc, 1.0) - nearPoint);
    ray.TMin = 0.0;
    ray.TMax = Params.y;
    Payload p = NewPayload(-1.0);
    TraceRay(Scene, RAY_FLAG_NONE, MaskCharacters, 0, 0, MissPrimary, ray, p);
    if (p.T < 0.0)
        return float3(0.0, 0.0, 0.0);
    float3 hit = ray.Origin + ray.Direction * p.T;
    float hitDistance = length(hit - CameraPos.xyz);
    if (abs(hitDistance - depthDistance) > 0.03 + 0.01 * hitDistance)
        return float3(0.0, 0.0, 0.0); // not what the depth shows here
    GeometryRecord g = Geometries[p.Record];
    if ((g.Kind & 4u) == 0u || g.MeshSlot == NoTexture)
        return float3(0.0, 0.0, 0.0);
    uint3 c = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + p.Primitive * 3u) * 4u);
    ByteAddressBuffer positions = MeshPositions[NonUniformResourceIndex(g.MeshSlot)];
    uint bytes;
    positions.GetDimensions(bytes);
    uint normalsAt = bytes / 2u;
    if (normalsAt < (max(c.x, max(c.y, c.z)) + 1u) * 12u)
        return float3(0.0, 0.0, 0.0);
    float3x4 toWorld = float3x4(g.NowRow0, g.NowRow1, g.NowRow2);
    float3 v0 = mul(toWorld, float4(asfloat(positions.Load3(c.x * 12u)), 1.0));
    float3 v1 = mul(toWorld, float4(asfloat(positions.Load3(c.y * 12u)), 1.0));
    float3 v2 = mul(toWorld, float4(asfloat(positions.Load3(c.z * 12u)), 1.0));
    float3 n0 = mul((float3x3)toWorld, asfloat(positions.Load3(normalsAt + c.x * 12u)));
    float3 n1 = mul((float3x3)toWorld, asfloat(positions.Load3(normalsAt + c.y * 12u)));
    float3 n2 = mul((float3x3)toWorld, asfloat(positions.Load3(normalsAt + c.z * 12u)));
    float3 ng = cross(v1 - v0, v2 - v0);
    if (dot(ng, ng) < 1e-20 || dot(n0, n0) < 1e-12 || dot(n1, n1) < 1e-12 || dot(n2, n2) < 1e-12)
        return float3(0.0, 0.0, 0.0);
    // the side the camera sees (a sleeve's inside), the vertex normals on that side
    ng = normalize(ng);
    if (dot(ng, ray.Direction) > 0.0)
        ng = -ng;
    n0 = normalize(n0) * (dot(n0, ng) < 0.0 ? -1.0 : 1.0);
    n1 = normalize(n1) * (dot(n1, ng) < 0.0 ? -1.0 : 1.0);
    n2 = normalize(n2) * (dot(n2, ng) < 0.0 ? -1.0 : 1.0);
    float3 t0 = hit - v0, t1 = hit - v1, t2 = hit - v2;
    t0 -= min(dot(t0, n0), 0.0) * n0;
    t1 -= min(dot(t1, n1), 0.0) * n1;
    t2 -= min(dot(t2, n2), 0.0) * n2;
    float b1 = p.Bary.x, b2 = p.Bary.y, b0 = 1.0 - b1 - b2;
    float3 offset = b0 * (v0 + t0) + b1 * (v1 + t1) + b2 * (v2 + t2) - hit;
    // more than 2 cm: a skinned corner turned inside out, not a bulge
    if (!all(isfinite(offset)) || dot(offset, offset) > 4e-4)
        return float3(0.0, 0.0, 0.0);
    return offset;
}

[shader("raygeneration")]
void ShadowRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    float2 size = float2(dims);
    bool bottomUp = ShadowParams.x > 0.5;
    float depth = SceneDepth[index];
    float2 ndc = DepthNdc(index, size, bottomUp);
    float3 world = FromDepth(ndc, depth);
    float3 toCamera = CameraPos.xyz - world;
    float distance = length(toCamera);

    // sparse orientation check: which reading of the rows puts the depth where the rays find the characters
    if ((index.x & 7u) == 0u && (index.y & 7u) == 0u)
    {
        bool anyHit = false;
        [unroll]
        for (uint reading = 0; reading < 2; reading++)
        {
            float2 n = DepthNdc(index, size, reading == 1u);
            float3 nearPoint = Unproject(n, -1.0);
            RayDesc ray;
            ray.Origin = nearPoint;
            ray.Direction = normalize(Unproject(n, 1.0) - nearPoint);
            ray.TMin = 0.0;
            ray.TMax = Params.y;
            Payload p = NewPayload(-1.0);
            // 0.8.8: the room counts too (with the characters hidden, choosing an H position, the rows stayed undecided and
            // everything was traced the wrong way up); only character hits count as samples for judging the depth copy
            TraceRay(Scene, RAY_FLAG_NONE, MaskSeen, 0, 0, MissPrimary, ray, p);
            if (p.T >= 0.0)
            {
                if ((Geometries[p.Record].Kind & 1u) == 0u)
                    anyHit = true;
                float depthDistance = length(FromDepth(n, depth) - nearPoint);
                if (abs(depthDistance - p.T) < 0.03 + 0.01 * p.T)
                    Counters.InterlockedAdd(reading * 4u, 1u);
            }
        }
        if (anyHit)
            Counters.InterlockedAdd(8u, 1u);
    }

    // 0.8.7: how much of each light reaches the characters: one ray from each probe towards each light, characters left
    // out (the probe is inside one); the plugin picks the characters' key light with it
    if (index.x == 0u && index.y == 0u && Unified.x > 0.5)
    {
        uint probes = min(uint(Material.w + 0.5), 4u);
        uint lightCount = min(uint(RoomParams.x + 0.5), 8u);
        if (probes > 0u)
            Counters.InterlockedMax(12u, probes);
        for (uint pi = 0; pi < probes; pi++)
        {
            for (uint li = 0; li < lightCount; li++)
            {
                float4 la = Lights[li * 4u], lb = Lights[li * 4u + 1u];
                float3 probe = Probes[pi].xyz;
                float3 toward;
                float reach;
                if (la.w < 1.5)
                {
                    toward = normalize(la.xyz);
                    reach = Params.y;
                }
                else
                {
                    float3 d = la.xyz - probe;
                    float len = length(d);
                    if (len >= lb.w || len < 1e-3)
                        continue;
                    toward = d / len;
                    reach = LightReach(li, len);
                }
                // 2026-11-11: eight rays from points round the head (8 cm), towards the light within the sun's own size, averaged:
                // one ray gave 0 or 1, and a face the probe stands for went from lit to black as a shadow's edge crossed one point
                // (seen: faces black, the shade either on or off, nothing between)
                float through = 0.0;
                [unroll]
                for (uint k = 0u; k < 8u; k++)
                {
                    float3 o = float3((k & 1u) ? 0.08 : -0.08, (k & 2u) ? 0.08 : -0.08, (k & 4u) ? 0.08 : -0.08) * 0.577;
                    float3 t = toward;
                    if (la.w < 1.5)
                        t = normalize(toward + o * 0.06); // about half a degree each way: the sun's disc and a little more
                    through += Transmittance(probe + o, t, 0.02, reach, LightBlockers(li) & ~MaskCharacters);
                }
                through = through / 8.0 * (la.w < 1.5 ? CloudLight(probe, toward) : 1.0);
                if (through > 0.5)
                    Counters.InterlockedAdd(32u + li * 4u, 1u);
                // 0.9.2: per probe, how much of lights 0 - 3 reaches it (the front hair, drawn after the depth, takes it)
                if (li < 4u)
                    Counters.InterlockedAdd(64u + (pi * 4u + li) * 4u, uint(through * 255.0 + 0.5));
            }
            // 2026-11-12 (the realistic style's incident meter: a grey card on the subject facing the camera): the light around on
            // a surface 15 cm in front of the probe towards the camera, facing it, from the probe volume (as the indirect light
            // takes it); floats, one writer (this thread)
            // 2026-11-13 (the realistic line: the photoreal meter swung up to 3 stops within seconds in the H room - one point beside
            // the body read whichever nearby probes their visibility let through that frame): the card's centre and the four
            // corners of a 16 cm square round it, averaged (ReadCounters smooths it over frames too)
            float3 meterN = normalize(CameraPos.xyz - Probes[pi].xyz);
            float3 meterSide = normalize(cross(meterN, abs(meterN.y) < 0.9 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0)));
            float3 meterUp = cross(meterN, meterSide);
            float3 meterSum = float3(0.0, 0.0, 0.0);
            float meterCount = 0.0;
            [unroll]
            for (uint mk = 0u; mk < 5u; mk++)
            {
                float2 off = mk == 0u ? float2(0.0, 0.0) : float2((mk & 1u) ? 0.08 : -0.08, (mk & 2u) ? 0.08 : -0.08);
                float meterCovered;
                float3 meterAround = ProbeIrradianceCover(Probes[pi].xyz + meterN * 0.15 + meterSide * off.x + meterUp * off.y, meterN, -meterN,
                                                          meterCovered, true);
                if (all(isfinite(meterAround)) && meterCovered > 0.5)
                {
                    meterSum += max(meterAround, 0.0);
                    meterCount += 1.0;
                }
            }
            if (meterCount > 0.0)
                Counters.Store4(144u + pi * 16u, asuint(float4(meterSum / meterCount, 1.0)));
        }
        // 2026-12-15 (a live test: the exposure swung as the camera turned to the waterfall - the metering should go by the
        // scene, not by the camera's view alone): the light of the place the camera stands in, whichever way it looks: the probe volume's light on
        // six cards at the camera facing along the axes, averaged (208), and how much of lights 0 - 3 reaches the camera (224),
        // eight rays each as the characters' probes take them
        {
            // (the skin line, 2026-12-15: in the H room the camera's own place read 0.07 - 0.24 by day and 0.5 - 2.9 at night over
            // eight views of one girl - beside the window, under the lamp - and the exposure by it swung more than the view's
            // had: with a character, the place is hers, the nearest one's chest, the six cards 25 cm out of the body)
            bool placeHers = probes > 0u;
            float3 placeAt = placeHers ? Probes[0].xyz : CameraPos.xyz;
            float3 placeSum = float3(0.0, 0.0, 0.0);
            float placeMost = 0.0; // the brightest of the six cards (luminance): a skin there turned to the window or the lamp
            float placeCount = 0.0;
            [unroll]
            for (uint ak = 0u; ak < 6u; ak++)
            {
                float3 an = float3(ak == 0u ? 1.0 : ak == 1u ? -1.0 : 0.0, ak == 2u ? 1.0 : ak == 3u ? -1.0 : 0.0, ak == 4u ? 1.0 : ak == 5u ? -1.0 : 0.0);
                float placeCovered;
                float3 placeAround = ProbeIrradianceCover(placeAt + (placeHers ? an * 0.25 : float3(0.0, 0.0, 0.0)), an, -an, placeCovered, true);
                if (all(isfinite(placeAround)) && placeCovered > 0.5)
                {
                    placeSum += max(placeAround, 0.0);
                    placeMost = max(placeMost, dot(max(placeAround, 0.0), float3(0.2126, 0.7152, 0.0722)));
                    placeCount += 1.0;
                }
            }
            if (placeCount > 2.5)
                Counters.Store4(208u, asuint(float4(placeSum / placeCount, 1.0 + placeMost)));
            float4 placeReach = float4(0.0, 0.0, 0.0, 0.0);
            uint placeLights = min(uint(RoomParams.x + 0.5), 4u);
            for (uint pl = 0; pl < placeLights; pl++)
            {
                float4 la = Lights[pl * 4u], lb = Lights[pl * 4u + 1u];
                float3 toward;
                float reach;
                if (la.w < 1.5)
                {
                    toward = normalize(la.xyz);
                    reach = Params.y;
                }
                else
                {
                    float3 d = la.xyz - placeAt;
                    float len = length(d);
                    if (len >= lb.w || len < 1e-3)
                        continue;
                    toward = d / len;
                    reach = LightReach(pl, len);
                }
                float through = 0.0;
                [unroll]
                for (uint k = 0u; k < 8u; k++)
                {
                    float3 o = float3((k & 1u) ? 0.08 : -0.08, (k & 2u) ? 0.08 : -0.08, (k & 4u) ? 0.08 : -0.08) * 0.577;
                    float3 t = toward;
                    if (la.w < 1.5)
                        t = normalize(toward + o * 0.06);
                    through += Transmittance(placeAt + o, t, 0.02, reach, LightBlockers(pl) & ~MaskCharacters);
                }
                placeReach[pl] = through / 8.0 * (la.w < 1.5 ? CloudLight(placeAt, toward) : 1.0);
            }
            Counters.Store4(224u, asuint(placeReach));
        }
    }

    // nothing there (sky, beyond the far plane) or too far to matter: lit
    if (!(distance > 0.01 && distance < Params.y))
    {
        ShadowMask[index] = 1.0;
        LightRaw[index] = float4(1.0, 1.0, 1.0, 1.0);
        LightMask[index] = float4(1.0, 1.0, 1.0, 1.0);
        return;
    }

    // normal from the neighbouring texels (the nearer of the two sides each way, so silhouettes do not smear it)
    uint2 last = dims - 1u;
    uint2 right = uint2(min(index.x + 1u, last.x), index.y), left = uint2(index.x > 0u ? index.x - 1u : 0u, index.y);
    uint2 down = uint2(index.x, min(index.y + 1u, last.y)), up = uint2(index.x, index.y > 0u ? index.y - 1u : 0u);
    float3 pr = FromDepth(DepthNdc(right, size, bottomUp), SceneDepth[right]) - world;
    float3 pl = world - FromDepth(DepthNdc(left, size, bottomUp), SceneDepth[left]);
    float3 pd = FromDepth(DepthNdc(down, size, bottomUp), SceneDepth[down]) - world;
    float3 pu = world - FromDepth(DepthNdc(up, size, bottomUp), SceneDepth[up]);
    float3 dx = dot(pr, pr) < dot(pl, pl) ? pr : pl;
    float3 dy = dot(pd, pd) < dot(pu, pu) ? pd : pu;
    float3 normal = cross(dx, dy);
    float3 view = toCamera / distance;
    normal = dot(normal, normal) > 1e-12 ? normalize(normal) : view;
    if (dot(normal, view) < 0.0)
        normal = -normal;

    float3 light = normalize(LightDir.xyz);
    // offset along the normal grows with distance (depth precision and texel size grow with it)
    float offset = ShadowParams.y * distance + 0.002;
    // ShadowParams.w: contact gap, occluders closer than that along the ray do not count. 0.8.7: a light of the map (the
    // main game's sun) is blocked by everything, as every light is under the geometric rules; the studio light by characters
    uint keyBlockers = KeyBlockers();
    // 0.9.1: how much of it gets through (glass, leaves let part of it through)
    // 0.9.27: the sun is a disc (0.53 degrees across), not a point: two rays across the disc, and where they disagree (a
    // penumbra) four more; each pixel turns the pattern its own way (a fixed dither the shaders' visibility taps smooth).
    // Shadows soften with the distance to what casts them: a leaf 8 m up casts a soft dapple, a foot on the ground a sharp
    // edge. Before: one ray to a point, every tree shadow cut sharp
    // 0.10.48: on a character, onto the smooth surface its vertex normals describe (the shadow terminator)
    float3 terminator = TerminatorOffset(index, size, bottomUp, distance);
    float3 shadowOrigin = world + normal * offset + terminator;
    float shadowTMin = max(0.001, ShadowParams.w);
    float litThrough;
    {
        const float sunRadius = 0.00465 * LightSizeFactor(); // 2026-11-11: the panel's shadow softness
        float3 tA = normalize(abs(light.y) < 0.99 ? cross(light, float3(0.0, 1.0, 0.0)) : cross(light, float3(1.0, 0.0, 0.0)));
        float3 tB = cross(light, tA);
        // 0.9.64: each pixel's turn from a hash (no structure); interleaved gradient noise left its diagonal lines in every
        // penumbra (its error is as structured as it is)
        float turn = 6.2831853 * frac(PenumbraTurn(index) + 0.618034 * AOParams.w); // 0.9.67: a new turn each frame (blended over frames)
        float2 o1 = float2(cos(turn), sin(turn)) * (PairRadius(index, 0.0) * sunRadius); // 0.10.72: by area, not fixed at 0.7
        float t1 = Transmittance(shadowOrigin, normalize(light + tA * o1.x + tB * o1.y), shadowTMin, Params.y, keyBlockers);
        float t2 = Transmittance(shadowOrigin, normalize(light - tA * o1.x - tB * o1.y), shadowTMin, Params.y, keyBlockers);
        litThrough = 0.5 * (t1 + t2);
        if (abs(t1 - t2) <= 0.01 && PartialBefore(index, LastLightVisibility(index).x))
        {
            // 0.10.72: in between last frame: 6 more over the disc
            float sum = t1 + t2;
            [loop]
            for (uint k = 0u; k < 6u; k++)
            {
                float2 q = SpiralPointN(k, 6u, turn) * sunRadius;
                sum += Transmittance(shadowOrigin, normalize(light + tA * q.x + tB * q.y), shadowTMin, Params.y, keyBlockers);
            }
            litThrough = sum / 8.0;
        }
        else if (abs(t1 - t2) > 0.01)
        {
            // 0.9.64: in a penumbra 14 more over the disc on a golden-angle spiral, turned per pixel (0.9.27 - 0.9.63: four
            // more, the penumbra in stripes the shaders' 3 x 3 could not smooth)
            float sum = t1 + t2;
            [loop]
            for (uint k = 0u; k < PenumbraRays; k++)
            {
                float2 q = SpiralPoint(k, turn) * sunRadius;
                sum += Transmittance(shadowOrigin, normalize(light + tA * q.x + tB * q.y), shadowTMin, Params.y, keyBlockers);
            }
            litThrough = sum / float(PenumbraRays + 2u);
        }
    }
    // 0.10.16: and through the clouds (the clouds are on only under the physical day sky, where the key light is the sun)
    litThrough *= CloudLight(world, light);
    ShadowMask[index] = lerp(1.0 - ShadowParams.z, 1.0, litThrough);

    // 0.8.0: unified lighting: the first four lights of the list, one shadow ray each (what blocks each: Lights[].z; the
    // characters' key light only characters, the room's lamps everything). Out of a light's range or cone: lit (it adds
    // nothing there anyway).
    float4 visibility = float4(1.0, 1.0, 1.0, 1.0);
    if (Unified.x > 0.5)
    {
        uint count = min(uint(RoomParams.x + 0.5), 4u);
        // 0.8.6: off the surface mostly towards the camera (the depth's error lies along the view; the depth's normal changes
        // with the view, and 0.8.5's offset along it moved shadows on the comforter as the camera turned)
        float3 origin = world + view * (offset * 2.0) + normal * (offset * 0.5) + terminator; // 0.10.48
        float4 lastVisibility = LastLightVisibility(index); // 0.10.72
        [loop]
        for (uint i = 0; i < count; i++)
        {
            float4 a = Lights[i * 4u], b = Lights[i * 4u + 1u], c = Lights[i * 4u + 2u];
            float3 toLight;
            float reach;
            if (a.w < 1.5)
            {
                toLight = normalize(a.xyz);
                reach = Params.y;
            }
            else
            {
                float3 d = a.xyz - world;
                float length2 = dot(d, d);
                if (length2 >= b.w * b.w || length2 < 1e-6)
                    continue;
                float len = sqrt(length2);
                toLight = d / len;
                if (a.w > 2.5 && dot(-toLight, normalize(c.xyz)) <= c.w)
                    continue;
                // 0.8.2: too little of it reaches here to matter: lit, no ray (0.9.46: by its own falloff)
                if (max(b.r, max(b.g, b.b)) * LightFalloff(a, b, length2) < 0.004)
                    continue;
                reach = LightReach(i, len);
            }
            uint blockers = LightBlockers(i);
            // 0.8.1: the characters' key light: the shadow-mask ray above already answered it (0.8.7: or the map's sun)
            if (i == 0u && blockers == keyBlockers && a.w < 1.5)
            {
                visibility[0] = litThrough;
                continue;
            }
            // 0.8.6: no facing test (0.8.2 - 0.8.5 skipped surfaces whose depth normal faced away from the light: that normal
            // depends on the view, and the comforter's lighting changed as the camera turned). The shaders' own N.L darkens
            // what faces away.
            // 0.8.2: the room's lamps ignore what is within 1.5 cm (hair cards shadowing their neighbours in streaks)
            float tMin = blockers == MaskCharacters ? max(0.001, ShadowParams.w) : max(0.015, ShadowParams.w);
            if (a.w < 1.5)
            {
                // 2026-12-13: a directional light of the list (the map's sun beside the studio's character light) is a sun too: a
                // disc 0.53 degrees across, drawn as the key light's above (two rays, more in a penumbra or where it was one last
                // frame). One ray to a point cut the hotel room's lace curtain into the room like a knife once its window let the
                // sun in: hard white dots on skin, hair and table
                const float sunRadius = 0.00465 * LightSizeFactor();
                float3 sA = normalize(abs(toLight.y) < 0.99 ? cross(toLight, float3(0.0, 1.0, 0.0)) : cross(toLight, float3(1.0, 0.0, 0.0)));
                float3 sB = cross(toLight, sA);
                float sturn = 6.2831853 * frac(PenumbraTurn(index) + 0.37 * float(i) + 0.618034 * AOParams.w);
                float2 s1 = float2(cos(sturn), sin(sturn)) * (PairRadius(index, 0.37 * float(i)) * sunRadius);
                float u1 = Transmittance(origin, normalize(toLight + sA * s1.x + sB * s1.y), tMin, reach, blockers);
                float u2 = Transmittance(origin, normalize(toLight - sA * s1.x - sB * s1.y), tMin, reach, blockers);
                float sunSum = u1 + u2, sunCount = 2.0;
                if (abs(u1 - u2) > 0.01)
                {
                    [loop]
                    for (uint k = 0u; k < PenumbraRays; k++)
                    {
                        float2 q = SpiralPoint(k, sturn) * sunRadius;
                        sunSum += Transmittance(origin, normalize(toLight + sA * q.x + sB * q.y), tMin, reach, blockers);
                    }
                    sunCount += float(PenumbraRays);
                }
                else if (PartialBefore(index, lastVisibility[i]))
                {
                    [loop]
                    for (uint k = 0u; k < 6u; k++)
                    {
                        float2 q = SpiralPointN(k, 6u, sturn) * sunRadius;
                        sunSum += Transmittance(origin, normalize(toLight + sA * q.x + sB * q.y), tMin, reach, blockers);
                    }
                    sunCount += 6.0;
                }
                visibility[i] = sunSum / sunCount * CloudLight(world, toLight); // 0.10.16
            }
            else
            {
                // 0.9.37: a lamp is a bulb or a shade a few centimetres across, not a point: two rays to opposite points of
                // its disc as seen from here, four more where they disagree (a penumbra); the radius half the fixture's,
                // 2 - 15 cm. Shadows near a lamp now soften with distance as they do
                // 0.9.47: at least 6 cm (a street lamp's globe, a lantern): 2 cm cut lamp shadows like a knife
                float lampRadius = clamp(Lights[i * 4u + 3u].w * 0.5, 0.06, 0.15) * LightSizeFactor();
                float3 lampPos = a.xyz;
                float3 lA = normalize(abs(toLight.y) < 0.99 ? cross(toLight, float3(0.0, 1.0, 0.0)) : cross(toLight, float3(1.0, 0.0, 0.0)));
                float3 lB = cross(toLight, lA);
                float lturn = 6.2831853 * frac(PenumbraTurn(index) + 0.37 * float(i) + 0.618034 * AOParams.w); // 0.9.64: hash, as the sun
                float2 q1 = float2(cos(lturn), sin(lturn)) * (PairRadius(index, 0.37 * float(i)) * lampRadius); // 0.10.72: by area
                float3 d1 = lampPos + lA * q1.x + lB * q1.y - origin;
                float3 d2 = lampPos - lA * q1.x - lB * q1.y - origin;
                float l1 = length(d1), l2 = length(d2);
                float v1 = Transmittance(origin, d1 / l1, tMin, max(LightReach(i, l1), 0.002), blockers);
                float v2 = Transmittance(origin, d2 / l2, tMin, max(LightReach(i, l2), 0.002), blockers);
                float lit = 0.5 * (v1 + v2);
                if (abs(v1 - v2) <= 0.01 && PartialBefore(index, lastVisibility[i]))
                {
                    // 0.10.72: in between last frame: 6 more over the lamp's disc, as the sun
                    float sum = v1 + v2;
                    [loop]
                    for (uint k = 0u; k < 6u; k++)
                    {
                        float2 q = SpiralPointN(k, 6u, lturn) * lampRadius;
                        float3 dk = lampPos + lA * q.x + lB * q.y - origin;
                        float lk = length(dk);
                        sum += Transmittance(origin, dk / lk, tMin, max(LightReach(i, lk), 0.002), blockers);
                    }
                    lit = sum / 8.0;
                }
                else if (abs(v1 - v2) > 0.01)
                {
                    // 0.9.64: 14 more over the lamp's disc (golden-angle spiral, turned per pixel); 0.9.37 - 0.9.63 four more:
                    // the penumbra of a lamp beside a character came out in stripes (忍冬's chest under her hair's shadow)
                    float sum = v1 + v2;
                    [loop]
                    for (uint k = 0u; k < PenumbraRays; k++)
                    {
                        float2 q = SpiralPoint(k, lturn) * lampRadius;
                        float3 dk = lampPos + lA * q.x + lB * q.y - origin;
                        float lk = length(dk);
                        sum += Transmittance(origin, dk / lk, tMin, max(LightReach(i, lk), 0.002), blockers);
                    }
                    lit = sum / float(PenumbraRays + 2u);
                }
                visibility[i] = lit;
            }
        }
    }
    // 0.9.67: blended over frames by LightTemporalRayGen where its textures are (it then writes LightMask again)
    LightRaw[index] = visibility;
    LightMask[index] = visibility;
}

// ---- 0.6.0: ray-traced ambient occlusion
//
// One texel per 2x2 depth texels. From the surface the depth shows (position and normal rebuilt as for the shadow mask),
// a few short rays go out over the hemisphere (cosine-weighted, a golden-angle spiral turned per texel by a fixed hash,
// so the pattern does not crawl from frame to frame); the share that escapes within the radius is the openness (1 open,
// 0 enclosed). Cut-out geometry (hair cards, lace) lets them through as it does shadow rays. The blur then averages a
// 7x7 neighbourhood weighted by how close each neighbour's view distance is, so occlusion does not bleed across edges.

uint HashTexel(uint2 p)
{
    uint h = p.x * 1973u + p.y * 9277u + 26699u;
    h = (h ^ (h >> 16)) * 0x7feb352du;
    h = (h ^ (h >> 15)) * 0x846ca68bu;
    return h ^ (h >> 16);
}

// the depth texel's world position, and how far it is from the camera (< 0: nothing there)
float3 DepthWorld(uint2 texel, float2 size, bool bottomUp, out float distance)
{
    float3 world = FromDepth(DepthNdc(texel, size, bottomUp), SceneDepth[texel]);
    distance = length(CameraPos.xyz - world);
    if (!(distance > 0.01 && distance < Params.y))
        distance = -1.0;
    return world;
}

// the surface normal at a depth texel, from its neighbours (the nearer side each way), facing the camera
float3 DepthNormal(uint2 texel, uint2 dims, float2 size, bool bottomUp, float3 world)
{
    uint2 last = dims - 1u;
    uint2 right = uint2(min(texel.x + 1u, last.x), texel.y), left = uint2(texel.x > 0u ? texel.x - 1u : 0u, texel.y);
    uint2 down = uint2(texel.x, min(texel.y + 1u, last.y)), up = uint2(texel.x, texel.y > 0u ? texel.y - 1u : 0u);
    float3 pr = FromDepth(DepthNdc(right, size, bottomUp), SceneDepth[right]) - world;
    float3 pl = world - FromDepth(DepthNdc(left, size, bottomUp), SceneDepth[left]);
    float3 pd = FromDepth(DepthNdc(down, size, bottomUp), SceneDepth[down]) - world;
    float3 pu = world - FromDepth(DepthNdc(up, size, bottomUp), SceneDepth[up]);
    float3 dx = dot(pr, pr) < dot(pl, pl) ? pr : pl;
    float3 dy = dot(pd, pd) < dot(pu, pu) ? pd : pu;
    float3 view = normalize(CameraPos.xyz - world);
    float3 normal = cross(dx, dy);
    normal = dot(normal, normal) > 1e-12 ? normalize(normal) : view;
    return dot(normal, view) < 0.0 ? -normal : normal;
}

// ---- 0.6.6: what a ray sees where it lands. The room: its texture times its baked light (the lightmap), which is how
// the room looks; a room surface without a lightmap has its light in its texture. A character: no colour of its own here
// yet (GIParams.w).

float2 HitUV(ByteAddressBuffer uvs, uint3 corners, float3 w)
{
    return asfloat(uvs.Load2(corners.x * 8u)) * w.x + asfloat(uvs.Load2(corners.y * 8u)) * w.y + asfloat(uvs.Load2(corners.z * 8u)) * w.z;
}

// ---- the liquid line (P1): what lies on the surface a ray met (docs/liquid, the ray tracing reading the wetness atlas)
// the wetness atlas and, per geometry record, its mesh's rectangle in it (Liquid.h FillWetRecords: 2 float4 a record,
// (uv scale xy, offset zw), (uv set, encoding, wetting profile, 0)); heap slots HeapLiquid + 2 / + 3, null while there is none
Texture2D<float4> WetAtlas : register(t0, space12);
StructuredBuffer<float4> WetRecords : register(t1, space12);

// x clear film (micrometres), y turbid film (micrometres), z soaked (0..1), w dried residue (0..1); 0 where nothing is known.
// The rectangle is addressed by frac(uv): a mesh with mirrored or overlapping uvs shares one wetness on both sides (a known
// limit of P1). How a hit's shading uses it (a film's smoothness, soaked darkening) is the main line's
float4 HitWetness(uint record, uint3 corners, float3 w)
{
    uint count, stride, records, recordStride;
    WetRecords.GetDimensions(count, stride);
    Geometries.GetDimensions(records, recordStride);
    if (record * 2u + 1u >= count || record >= records)
        return float4(0.0, 0.0, 0.0, 0.0);
    float4 rect = WetRecords[record * 2u], info = WetRecords[record * 2u + 1u];
    GeometryRecord g = Geometries[record];
    if (!(rect.x > 0.0) || g.MeshSlot == NoTexture)
        return float4(0.0, 0.0, 0.0, 0.0);
    float2 uv = info.x > 0.5 ? HitUV(MeshUV1s[NonUniformResourceIndex(g.MeshSlot)], corners, w) : HitUV(MeshUVs[NonUniformResourceIndex(g.MeshSlot)], corners, w);
    uint aw, ah;
    WetAtlas.GetDimensions(aw, ah);
    if (aw == 0u || ah == 0u || !all(isfinite(uv)))
        return float4(0.0, 0.0, 0.0, 0.0);
    uint2 texel = min(uint2((frac(uv) * rect.xy + rect.zw) * float2(aw, ah)), uint2(aw, ah) - 1u);
    float4 t = WetAtlas.Load(int3(texel, 0));
    if (info.y > 0.5)
        t.xy = exp2(t.xy * 10.0) - 1.0; // 8 bits: the films log2-encoded
    return max(t, 0.0);
}

// 0.7.1: normals in the payload, octahedral
uint PackNormal(float3 n)
{
    n /= max(abs(n.x) + abs(n.y) + abs(n.z), 1e-6);
    float2 e = n.xy;
    if (n.z < 0.0)
        e = (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    uint2 q = uint2(round(saturate(e * 0.5 + 0.5) * 65535.0));
    return max(q.x, 1u) | (q.y << 16); // never 0 (= not known)
}

float3 UnpackNormal(uint v)
{
    float2 e = float2(float(v & 0xFFFFu), float(v >> 16)) / 65535.0 * 2.0 - 1.0;
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return normalize(n);
}

// 0.9.46: how much of a point or spot light (Lights[] a, b) reaches distance2 from it. A physical lamp (type 2.25 point,
// 3.25 spot: its colour is its luminous intensity) falls off with the square of the distance from a bulb 5 cm across,
// faded out towards its range; the maps' own lights (2, 3) by Unity's built-in falloff, gone at the range (a 10 000 lm
// street lamp lit 2 m around it)
float LightFalloff(float4 a, float4 b, float distance2)
{
    float q = distance2 / max(b.w * b.w, 1e-6);
    if (q >= 1.0)
        return 0.0;
    if (frac(a.w) > 0.1)
    {
        float fade = saturate(1.0 - q * q);
        return fade * fade / (distance2 + 0.0025);
    }
    return 1.0 / (1.0 + 25.0 * q) * saturate((1.0 - q) * 5.0);
}

// 0.7.1: what light i sends to a point with normal n (diffuse, as Unity's forward lights: the built-in falloff, the
// default spot cookie's soft edge), without shadows; also the direction and distance to it
float3 RoomLight(uint i, float3 position, float3 n, out float3 toLight, out float lightDistance)
{
    float4 a = Lights[i * 4u], b = Lights[i * 4u + 1u], c = Lights[i * 4u + 2u];
    if (a.w < 1.5)
    {
        toLight = normalize(a.xyz);
        lightDistance = 1e4;
        return b.rgb * saturate(dot(n, toLight)) * CloudLight(position, toLight); // 0.10.16: under a cloud's shadow
    }
    float3 d = a.xyz - position;
    float distance2 = dot(d, d);
    lightDistance = sqrt(distance2);
    toLight = d / max(lightDistance, 1e-4);
    float attenuation = LightFalloff(a, b, distance2);
    if (attenuation <= 0.0)
        return float3(0.0, 0.0, 0.0);
    if (a.w > 2.5)
    {
        float cosAngle = dot(-toLight, normalize(c.xyz));
        if (cosAngle <= c.w)
            return float3(0.0, 0.0, 0.0);
        float tanAngle = sqrt(saturate(1.0 - cosAngle * cosAngle)) / max(cosAngle, 1e-4);
        float tanEdge = sqrt(saturate(1.0 - c.w * c.w)) / max(c.w, 1e-4);
        float r = saturate(tanAngle / max(tanEdge, 1e-4));
        float edge = saturate(1.0 - r * r);
        attenuation *= edge * edge;
    }
    return b.rgb * attenuation * saturate(dot(n, toLight));
}

// 0.8.0 / 0.8.1: what blocks light i (Lights[].z, 0: everything that casts shadows), how far a shadow ray towards it goes
// (to its shadow near plane: a lamp's own shade around it does not shadow it, as in Unity), and how much of it lights a
// surface (light 0 blocked by characters only is the characters' key light: RoomParams.w of it, it follows the camera)
uint LightBlockers(uint i)
{
    uint blockers = uint(Lights[i * 4u + 3u].z + 0.5);
    blockers = blockers == 0u ? (MaskScene | MaskRoom | MaskRoomShell) : blockers;
    return (blockers & MaskScene) != 0u ? (blockers | MaskSceneThin) : blockers; // 0.8.3: hair meshes are characters' too
}

// 0.8.7: what blocks the key light's shadow-mask ray: characters (the studio light) or what Material.z names
uint KeyBlockers()
{
    uint m = uint(Material.z + 0.5);
    if (m == 0u)
        return MaskCharacters;
    return (m & MaskScene) != 0u ? (m | MaskSceneThin) : m;
}

// 0.8.7: the sky: what a ray that leaves the scene brings back under unified lighting (outdoors, through windows): the
// map's ambient colours in its direction (Unity's ambient probe) times GIEnvironment (the plugin's sky strength)
// 0.9.26: under the physical sky (RoomAmbient[2].w > 0) the sky's brightness by direction follows the CIE standard
// clear sky (ISO 15469 type 12): brightest round the sun (circumsolar, about 5x), the horizon brighter than the zenith,
// darkest about 90 degrees from the sun; the map's hues (up, horizon) by elevation, whiter near the sun (forward
// scattering). The sun: RoomAmbient[0].w, [1].w (x, z; above the horizon), [2].w the scale that keeps the cosine-weighted
// mean of the upper hemisphere what the plugin set. Before: three colours by elevation only, the same all round: shade
// facing the sun's side of the sky and shade facing away were lit alike, flat and without warm and cool
float CieClearSky(float cosTheta, float gamma, float cosGamma)
{
    float gradation = 1.0 - exp(-0.32 / max(cosTheta, 0.02));
    float indicatrix = 1.0 + 10.0 * (exp(-3.0 * gamma) - exp(-3.0 * 1.5707963)) + 0.45 * cosGamma * cosGamma;
    return gradation * indicatrix;
}

// 0.9.73: a clear sky's hue from the zenith to the horizon (Perez's chromaticity gradation, b = -0.2): most of the change
// below 20 degrees (a third of the way to the horizon's paler hue at 20, a fifth at 30). The straight blend by the sine
// (0.9.15 - 0.9.72) left the sky at 20 - 30 degrees half way to the horizon's hue: a pale grey-blue sky, and a whiter sky light
float SkyTowardHorizon(float y)
{
    return 1.0 - exp(-0.2 * (1.0 / max(y, 0.01) - 1.0));
}

// 0.9.74: how much of the sun's own hue the sky has in a direction: round the sun (aerosols scatter its light forward
// unchanged in colour; 0.9.26 - 0.9.73 whitened it there) and, with the sun low (below about 20 degrees), along the horizon
// on its side (the light scattered there crossed as much air as the sun's: a warm band at evening; the far side stays blue)
float SkySunTint(float3 direction, float3 sun, float gamma)
{
    float halo = 0.6 * exp(-2.5 * gamma);
    float low = saturate(1.0 - sun.y / 0.35);
    float across = length(direction.xz) * length(sun.xz);
    float side = across > 1e-4 ? saturate(0.5 + 0.5 * dot(direction.xz, sun.xz) / across) : 0.5;
    float band = 0.7 * SkyTowardHorizon(direction.y) * low * side * side;
    return max(halo, band);
}

float3 SkyRadianceClear(float3 direction)
{
    float3 base = RoomAmbientAt(direction) * GIEnvironment.rgb;
    float scale = RoomAmbient[2].w;
    if (scale <= 0.0 || direction.y <= 0.0)
        return base;
    base = lerp(RoomAmbient[0].rgb, RoomAmbient[1].rgb, SkyTowardHorizon(direction.y)) * GIEnvironment.rgb;
    float2 sxz = float2(RoomAmbient[0].w, RoomAmbient[1].w);
    float3 sun = float3(sxz.x, sqrt(saturate(1.0 - dot(sxz, sxz))), sxz.y);
    float cosGamma = clamp(dot(direction, sun), -1.0, 1.0);
    float gamma = acos(cosGamma);
    float luminance = CieClearSky(direction.y, gamma, cosGamma) * scale;
    float3 hue = base / max(dot(base, float3(0.2126, 0.7152, 0.0722)), 1e-5);
    hue = lerp(hue, SkySunHue.w > 0.5 ? SkySunHue.rgb : float3(1.0, 1.0, 1.0), SkySunTint(direction, sun, gamma));
    hue /= max(dot(hue, float3(0.2126, 0.7152, 0.0722)), 1e-5);
    return hue * luminance * dot(GIEnvironment.rgb, float3(0.2126, 0.7152, 0.0722));
}

// 0.10.16: the sky with the clouds in front of it (seen from the camera's place: the rays start near it), the clear sky
// straight up lighting their shaded bases
float3 SkyRadiance(float3 direction)
{
    float3 clear = SkyRadianceClear(direction);
    if (CloudShape.w < 0.5 || CloudSun.w < 0.5 || direction.y <= 0.01 || RoomAmbient[2].w <= 0.0)
        return clear;
    // 0.10.18: from the map CloudMapRayGen built this frame
    float4 layer = CloudSkyAt(direction);
    return clear * saturate(layer.a) + max(layer.rgb, 0.0);
}

// 0.10.18: the clouds' two maps (see CloudLight): rows 0 - 255 the sky (512 wide), 256 - 511 the shadow (256 wide)
[shader("raygeneration")]
void CloudMapRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    if (index.x >= CloudSkyWidth)
        return;
    float3 sun = CloudSunToward();
    if (index.y < CloudSkyHeight)
    {
        float azimuth = (float(index.x) + 0.5) / float(CloudSkyWidth) * 6.2831853;
        float elevation = (float(index.y) + 0.5) / float(CloudSkyHeight) * 1.5707963;
        float3 d = float3(cos(elevation) * cos(azimuth), sin(elevation), cos(elevation) * sin(azimuth));
        float jitter = float(HashTexel(index) & 0xFFFFu) / 65536.0;
        float4 layer = KKSU_CloudLayer(d, CameraPos.xyz, sun, CloudSun.rgb, SkyRadianceClear(float3(0.0, 1.0, 0.0)), CloudParams, CloudShape, jitter, 8);
        CloudMaps[index.y * CloudSkyWidth + index.x] = all(isfinite(layer)) ? layer : float4(0.0, 0.0, 0.0, 1.0);
    }
    else if (index.y < CloudSkyHeight + CloudShadowSize && index.x < CloudShadowSize)
    {
        uint2 c = uint2(index.x, index.y - CloudSkyHeight);
        float2 xz = CloudShadowCentre() + (float2(c) + 0.5 - float(CloudShadowSize) * 0.5) * CloudShadowCell;
        float shadow = KKSU_CloudShadowOf(KKSU_CloudDensity(xz, CloudParams, CloudShape), CloudShape);
        CloudMaps[CloudSkyWidth * CloudSkyHeight + c.y * CloudShadowSize + c.x] = float4(shadow, 0.0, 0.0, 0.0);
    }
}

float LightReach(uint i, float lightDistance)
{
    if (Lights[i * 4u].w < 1.5)
        return Params.y;
    return max(lightDistance - max(Lights[i * 4u + 3u].w, 0.02), 0.002);
}

float LightShare(uint i)
{
    return i == 0u && Unified.x > 0.5 && LightBlockers(0u) == MaskCharacters ? RoomParams.w : 1.0;
}

// 0.9.95: whether a ray that left an indoor map went out through a slit of its geometry: the same ray again beside itself,
// IndoorCap.w over (across the ray and up it, only to the side the surface faces: n, zero for a probe in the open), meets
// the room within half a metre. The maps' walls stand a centimetre or two off their floors, rails and posts off their
// walls: from the floor next to the wall the rays went out under it and brought the whole sky (90 times the room's light
// in the minshuku room by day): a blue-white band along every wall's foot, the rails' tops, the posts' edges. A window or a
// door is far wider than the offset: the rays beside go out the same way
bool LeftThroughSlit(float3 origin, float3 direction, float3 n)
{
    float width = IndoorCap.w;
    if (IndoorCap.z < 0.5 || width <= 0.0)
        return false;
    float3 side = normalize(cross(direction, abs(direction.y) < 0.95 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0)));
    float3 lift = cross(side, direction);
    const uint room = MaskSeen & ~MaskCharacters;
    // 0.10.22: a loop ([unroll] put four shadow rays into every shader that brings the sky's light: slow to compile)
    [loop]
    for (uint k = 0; k < 4u; k++)
    {
        float3 offset = (k < 2u ? lift : side) * ((k & 1u) == 0u ? width : -width);
        // not into the surface the ray left (from under the floor the ray beside would meet the floor's back)
        if (dot(offset, n) < -1e-4)
            continue;
        if (!VisibleIndirect(origin + offset, direction, 0.0, 0.5, room))
            return true;
    }
    return false;
}

// 0.9.86: a ray that left the traced world from origin along direction: the sky, unless the map is a building (indoors) and
// the ray reaches its roof's height (going up) or its floor's (going down) inside its footprint: the roof's underside,
// unlit (the seams round a ceiling with no roof over it let the sky in). 0.9.95: n the surface's normal the ray left (zero
// from a probe): no sky through a slit either
float3 EscapedSky(float3 origin, float3 direction, float3 n)
{
    // from outside the building: no sky (an indoor map has nothing lit outside it; its outside is the void)
    if (IndoorCap.z > 0.5 && (any(origin.xz < IndoorRect.xy) || any(origin.xz > IndoorRect.zw) || origin.y > IndoorCap.x))
        return float3(0.0, 0.0, 0.0);
    if (IndoorCap.z > 0.5 && abs(direction.y) > 1e-3)
    {
        float t = ((direction.y > 0.0 ? IndoorCap.x : IndoorCap.y) - origin.y) / direction.y;
        float2 xz = origin.xz + direction.xz * max(t, 0.0);
        if (all(xz >= IndoorRect.xy) && all(xz <= IndoorRect.zw))
            return float3(0.0, 0.0, 0.0);
    }
    // out through the building's sides within 0.6 m of its roof: over its ceiling, where the map's walls stop (the souvenir
    // shop's walls end at its ceiling: rays from under it went up through the seam and out sideways). The windows are lower
    if (IndoorCap.z > 0.5 && all(origin.xz >= IndoorRect.xy) && all(origin.xz <= IndoorRect.zw))
    {
        float tx = direction.x > 0.0 ? (IndoorRect.z - origin.x) / max(direction.x, 1e-6) : (origin.x - IndoorRect.x) / max(-direction.x, 1e-6);
        float tz = direction.z > 0.0 ? (IndoorRect.w - origin.z) / max(direction.z, 1e-6) : (origin.z - IndoorRect.y) / max(-direction.z, 1e-6);
        float yExit = origin.y + direction.y * min(tx, tz);
        if (yExit > IndoorCap.x - 0.6)
            return float3(0.0, 0.0, 0.0);
    }
    if (LeftThroughSlit(origin, direction, n))
        return float3(0.0, 0.0, 0.0);
    return SkyRadiance(direction);
}

float3 RoomAmbientAt(float3 n)
{
    return n.y >= 0.0 ? lerp(RoomAmbient[1].rgb, RoomAmbient[0].rgb, n.y) : lerp(RoomAmbient[1].rgb, RoomAmbient[2].rgb, -n.y);
}

// 0.7.1: the room's lights at a point on the room: all of them unshadowed, one (picked by its share, xi) with a shadow
// ray, weighted so the frames average to the shadowed sum. 0.8.4: no arrays (dynamically indexed arrays live in memory and
// must be kept across the shadow ray): one pass sums the shares, a second finds the picked light and recomputes it.
static const float EvenPick = 0.25;
// 2026-11-13: the direction to the light RoomDirect picked last (BounceBrdf's highlight towards it)
static float3 RoomDirectDir = float3(0.0, 1.0, 0.0);

// 0.9.68: the pick is 3/4 by share, 1/4 even among the lights that reach the point (a defensive mixture): a strong light
// the walls stop (Free H's daylight spot outside the window, left on at night: 1600 times the lantern) took nearly every
// pick, its shadow ray found the wall, and the lantern that does light the room was picked once in thousands: the room's
// bounce light came out half of what it is
float3 RoomDirect(float3 position, float3 n, uint layer, float xi)
{
    uint count = min(uint(RoomParams.x + 0.5), 16u); // 0.9.88: 16
    float total = 0.0;
    float reaching = 0.0;
    for (uint i = 0; i < count; i++)
    {
        if (((asuint(Lights[i * 4u + 3u].x) >> layer) & 1u) == 0u)
            continue;
        float3 toLight;
        float lightDistance;
        float share = dot(RoomLight(i, position, n, toLight, lightDistance) * LightShare(i), float3(0.299, 0.587, 0.114));
        total += share;
        reaching += share > 0.0 ? 1.0 : 0.0;
    }
    if (total <= 1e-5)
        return float3(0.0, 0.0, 0.0);
    bool byShare = xi >= EvenPick;
    float u = byShare ? (xi - EvenPick) / (1.0 - EvenPick) : xi / EvenPick;
    float pick = byShare ? u * total : u * reaching, running = 0.0;
    uint chosen = 0u;
    float chosenShare = 0.0;
    for (uint j = 0; j < count; j++)
    {
        if (((asuint(Lights[j * 4u + 3u].x) >> layer) & 1u) == 0u)
            continue;
        float3 toLight;
        float lightDistance;
        float share = dot(RoomLight(j, position, n, toLight, lightDistance) * LightShare(j), float3(0.299, 0.587, 0.114));
        if (share <= 0.0)
            continue;
        chosen = j;
        chosenShare = share;
        running += byShare ? share : 1.0;
        if (pick <= running)
            break;
    }
    float3 chosenDirection;
    float chosenDistance;
    float3 contribution = RoomLight(chosen, position, n, chosenDirection, chosenDistance) * LightShare(chosen);
    RoomDirectDir = chosenDirection;
    // the chance it was picked under the mixture
    float chance = (1.0 - EvenPick) * chosenShare / total + EvenPick / max(reaching, 1.0);
    float3 estimate = contribution / max(chance, 1e-5);
    // 0.9.1: what of it gets through (glass, leaves)
    if (Lights[chosen * 4u + 3u].y > 0.5)
        estimate *= TransmittanceIndirect(position + n * 0.01, chosenDirection, 0.001, LightReach(chosen, chosenDistance), LightBlockers(chosen));
    return estimate;
}

// 0.9.48: lights 4 - 7 (the shaders draw only the first four, with their per-pixel ray-traced visibility): their direct
// light at a visible surface, each with its shadow ray, carried in the indirect light the shaders multiply by the albedo
// (the extra street lamps, before: unshadowed in the shaders, through walls)
// 0.9.88: lights 8 - 15 (the list grew to 16: the hotel lobby's fixtures, 22 of them, mostly went without a lamp): one of them
// a call, picked by how much light it brings here, with its shadow ray, weighted by the chance (the frames average them)
// ---- 0.10.21: glowing surfaces as lights (next-event estimation). A glowing mesh piece of the room lit its surroundings
// only when an indirect ray happened to land on it: small and far glows (lamp shades, signs, vending machines, lit windows)
// were found by few rays, and the night was "a few lamps and black everything else" (UE5's MegaLights rejects lighting by
// hidden emissive meshes + GI for the same reason). The bridge lists the nearest glowing pieces each frame (their record,
// mesh and transform); EmitterPowerRayGen measures each one's power (area x luminance, its emission map at the triangles'
// centres), EmitterCdfRayGen sums them; the indirect light's pass picks points on them by power (several candidates,
// resampled by what they would give here) and traces one shadow ray to the one kept. The indirect rays that land on a
// listed piece then leave its glow out (it is counted here)
struct EmitterRange
{
    float4 Row0, Row1, Row2; // the piece's object-to-world transform (3 x 4)
    uint Record;             // its geometry record (emission, emission map, ST)
    uint MeshSlot;           // its index and position buffers
    uint FirstIndex;
    uint Triangles;
};
StructuredBuffer<EmitterRange> Emitters : register(t3);
RWStructuredBuffer<float> EmitterPower : register(u31); // [0, n) power, [n, 2n) the running sum (0..1), [2n] the total
static const uint EmitterFlag = 0x10000000u;            // a record's Flags: listed as an emitter

float3 EmitterVertex(EmitterRange e, uint vertex)
{
    float4 p = float4(asfloat(MeshPositions[NonUniformResourceIndex(e.MeshSlot)].Load3(vertex * 12u)), 1.0);
    return float3(dot(e.Row0, p), dot(e.Row1, p), dot(e.Row2, p));
}

void EmitterTriangle(EmitterRange e, uint tri, out float3 a, out float3 b, out float3 c)
{
    uint3 v = MeshIndices[NonUniformResourceIndex(e.MeshSlot)].Load3((e.FirstIndex + tri * 3u) * 4u);
    a = EmitterVertex(e, v.x);
    b = EmitterVertex(e, v.y);
    c = EmitterVertex(e, v.z);
}

// the glow at barycentrics (x the second corner's weight, y the third's) of a listed piece's triangle
float3 EmitterGlow(EmitterRange e, uint tri, float2 bary)
{
    Payload p = NewPayload(1.0);
    p.Record = e.Record;
    p.Primitive = tri;
    p.Bary = bary;
    return SurfaceEmission(p) * Geometries[e.Record].GlowLightShare; // 2026-12-13: as a light
}

[shader("raygeneration")]
void EmitterPowerRayGen()
{
    uint i = DispatchRaysIndex().x;
    uint count = uint(EmitterParams.x + 0.5);
    if (i >= count)
        return;
    EmitterRange e = Emitters[i];
    // 64 triangles at most, spread over the piece (the power only steers the picking; 1024 a piece cost 2.6 ms: 256
    // threads each walking their triangles one by one)
    // 2026-11-14: e.Triangles near 2^32 wrapped (e.Triangles + 63u) to a step of 1, and t += step could wrap too: 64 walks at
    // most, by a counter of their own
    uint step = max(1u, e.Triangles / 64u + ((e.Triangles % 64u) != 0u ? 1u : 0u));
    float power = 0.0;
    uint walked = 0u;
    [loop]
    for (uint t = 0u; t < e.Triangles && walked < 64u; t += step, walked++)
    {
        float3 a, b, c;
        EmitterTriangle(e, t, a, b, c);
        float area = 0.5 * length(cross(b - a, c - a));
        power += area * dot(EmitterGlow(e, t, float2(1.0 / 3.0, 1.0 / 3.0)), float3(0.2126, 0.7152, 0.0722)) * float(step);
    }
    EmitterPower[i] = isfinite(power) ? max(power, 0.0) : 0.0;
}

[shader("raygeneration")]
void EmitterCdfRayGen()
{
    uint count = uint(EmitterParams.x + 0.5);
    float total = 0.0;
    for (uint i = 0u; i < count; i++)
        total += EmitterPower[i];
    float running = 0.0;
    for (uint j = 0u; j < count; j++)
    {
        running += EmitterPower[j];
        EmitterPower[count + j] = total > 0.0 ? running / total : float(j + 1u) / float(count);
    }
    EmitterPower[2u * count] = total;
}

// a listed piece by its share of the power (u in 0..1); its probability
uint PickEmitter(float u, uint count, out float probability)
{
    uint lo = 0u, hi = count - 1u;
    [loop]
    while (lo < hi)
    {
        uint mid = (lo + hi) / 2u;
        if (u < EmitterPower[count + mid])
            hi = mid;
        else
            lo = mid + 1u;
    }
    float total = EmitterPower[2u * count];
    probability = total > 0.0 ? EmitterPower[lo] / total : 1.0 / float(count);
    return lo;
}

// 0.10.34: whether a glowing point is a lamp's own glass: within 1.5 m of a point or spot light of the list that is on. Only
// the lights the list holds (16): a fixture whose lamp did not make the list (the hotel lobby finds 26 for 16 places) lights
// the room by its glow alone, as before
bool NearListedLamp(float3 x)
{
    uint count = min(uint(RoomParams.x + 0.5), 16u);
    for (uint i = 0u; i < count; i++)
    {
        float4 a = Lights[i * 4u], b = Lights[i * 4u + 1u];
        // 0.10.50: lamps only (a physical lamp's type 2.25 / 3.25). The maps' daylight spots ('light_sun' / 'light_window':
        // the sun standing in a room through its window, type 3) are no fixture with glass: the noon Japanese room's sunlit
        // shoji, a metre from its 'light_sun', had its upper half cut out as that spot's glass, though it is the room's main
        // light (the reference's glossy paths still saw it: the room warmer and darker than the reference, the dark wood twice
        // as red; with it counted the two agree)
        if (a.w < 1.5 || frac(a.w) < 0.1 || max(b.r, max(b.g, b.b)) <= 0.0)
            continue;
        float3 d = a.xyz - x;
        if (dot(d, d) < 2.25)
            return true;
    }
    return false;
}

// what the listed glowing pieces send to a point with normal n (as the indirect light's units: irradiance over pi):
// candidates by power, resampled by what each would give here unshadowed, one shadow ray to the one kept
// 0.10.30: dir the direction to the point kept (n when none)
float3 EmitterDirect(float3 position, float3 n, uint seed, out float3 dir)
{
    dir = n;
    uint count = uint(EmitterParams.x + 0.5);
    if (EmitterParams.y < 0.5 || count == 0u || EmitterPower[2u * count] <= 0.0)
        return float3(0.0, 0.0, 0.0);
    uint candidates = clamp(uint(EmitterParams.z + 0.5), 1u, 32u);
    float wSum = 0.0, chosenTarget = 0.0;
    float3 chosenGlow = float3(0.0, 0.0, 0.0), chosenDirection = n;
    float chosenDistance = 0.0, chosenGeometry = 0.0;
    uint h = seed;
    [loop]
    for (uint k = 0u; k < candidates; k++)
    {
        h = HashTexel(uint2(h, k + 0x9E3779B9u));
        uint h2 = HashTexel(uint2(h, 0x85EBCA6Bu));
        float u1 = float(h & 0xFFFFu) / 65536.0, u2 = float(h >> 16) / 65536.0;
        float u3 = float(h2 & 0xFFFFu) / 65536.0, u4 = float(h2 >> 16) / 65536.0;
        float probability;
        uint i = PickEmitter(u1, count, probability);
        EmitterRange e = Emitters[i];
        if (e.Triangles == 0u || probability <= 0.0)
            continue;
        uint t = min(uint(u2 * float(e.Triangles)), e.Triangles - 1u);
        float3 a, b, c;
        EmitterTriangle(e, t, a, b, c);
        float3 cr = cross(b - a, c - a);
        float area = 0.5 * length(cr);
        if (!(area > 1e-8))
            continue;
        float su = sqrt(u3);
        float2 bary = float2(su * (1.0 - u4), su * u4);
        float3 q = a * (1.0 - su) + b * bary.x + c * bary.y;
        float3 d = q - position;
        float distance2 = max(dot(d, d), 0.01);
        float distance = sqrt(distance2);
        float3 direction = d / distance;
        float cosHere = dot(n, direction);
        float cosThere = abs(dot(cr / (2.0 * area), direction));
        if (cosHere <= 0.0 || cosThere <= 0.0)
            continue;
        float3 glow = EmitterGlow(e, t, bary);
        float geometry = cosHere * cosThere / distance2;
        float target = dot(glow, float3(0.2126, 0.7152, 0.0722)) * geometry;
        if (!(target > 0.0))
            continue;
        // the point's density over area: the piece's share, one triangle of its count, uniform over the triangle
        float pdfArea = probability / (float(e.Triangles) * area);
        float w = target / pdfArea;
        wSum += w;
        float pick = float(HashTexel(uint2(h2, 0x27D4EB2Fu)) & 0xFFFFu) / 65536.0;
        if (pick * wSum < w)
        {
            chosenTarget = target;
            chosenGlow = glow;
            chosenDirection = direction;
            chosenDistance = distance;
            chosenGeometry = geometry;
        }
    }
    // 0.10.34: a point kept on a lamp's own glass: its lamp is its light (the estimate stays unbiased for the rest)
    if (EmissionParams.z > 0.5 && chosenTarget > 0.0 && NearListedLamp(position + chosenDirection * chosenDistance))
        chosenTarget = 0.0;
    if (chosenTarget <= 0.0)
        return float3(0.0, 0.0, 0.0);
    float W = wSum / (float(candidates) * chosenTarget);
    float tMax = chosenDistance * 0.99 - 0.01;
    if (tMax <= 0.002 || !VisibleIndirect(position + n * 0.01, chosenDirection, 0.001, tMax, MaskSeen))
        return float3(0.0, 0.0, 0.0);
    dir = chosenDirection;
    float3 e = chosenGlow * chosenGeometry * W / 3.14159265;
    return all(isfinite(e)) ? min(e, Unified.z * 4.0) : float3(0.0, 0.0, 0.0);
}

// 0.10.34: a lamp's own glass or shade (a glowing piece within 1.5 m of a point or spot light, marked by the bridge): its
// glow is how the lamp looks, its light is the lamp's. The bounces (the indirect light's hits, the second bounce, the probes)
// leave that glow out, as the glowing pieces as lights (0.10.21) already did: the reference showed half to three quarters of
// the hotel lobby's indirect light coming back off the sconces' and downlights' glass, the lamps' light a second time.
// The camera, the reflections and the reference's mirror paths still see it. EmissionParams.z 1: on
static const uint LampGlassFlag = 0x20000000u;

// x the hit's position: the glow there counts unless a listed lamp sits within 1.5 m (NearListedLamp) or the bridge marked
// the piece (its object's origin within 1.5 m of one)
float3 BounceGlow(Payload p, float3 x)
{
    if (EmissionParams.z > 0.5 && (Geometries[p.Record].Flags & LampGlassFlag) != 0u)
        return float3(0.0, 0.0, 0.0);
    float3 glow = SurfaceEmission(p) * Geometries[p.Record].GlowLightShare; // 2026-12-13: as a light
    if (EmissionParams.z > 0.5 && max(glow.r, max(glow.g, glow.b)) > 0.0 && NearListedLamp(x))
        return float3(0.0, 0.0, 0.0);
    return glow;
}

float3 SecondaryDirect(float3 position, float3 n, float xi)
{
    uint count = min(uint(RoomParams.x + 0.5), 16u);
    float3 sum = float3(0.0, 0.0, 0.0);
    uint picked = 16u; // none
    float pickedScale = 0.0;
    if (count > 8u)
    {
        float total = 0.0;
        [loop]
        for (uint k = 8u; k < count; k++)
        {
            float3 toK;
            float distanceK;
            total += dot(RoomLight(k, position, n, toK, distanceK) * LightShare(k), float3(0.299, 0.587, 0.114));
        }
        if (total > 1e-6)
        {
            float pick = xi * total, running = 0.0;
            uint chosen = 8u;
            float chosenShare = 0.0;
            [loop]
            for (uint j = 8u; j < count; j++)
            {
                float3 toJ;
                float distanceJ;
                float share = dot(RoomLight(j, position, n, toJ, distanceJ) * LightShare(j), float3(0.299, 0.587, 0.114));
                if (share <= 0.0)
                    continue;
                chosen = j;
                chosenShare = share;
                running += share;
                if (pick <= running)
                    break;
            }
            // 0.10.22: its light and shadow ray in the loop below (one call of each: every call is inlined)
            if (chosenShare > 0.0)
            {
                picked = chosen;
                pickedScale = total / chosenShare;
            }
        }
        count = 8u;
    }
    // the picked one among 8 - 15 first (s 3, when there is one), then lights 4 - 7
    [loop]
    for (uint s = picked < 16u ? 3u : 4u; s < count; s++)
    {
        uint i = s == 3u ? picked : s;
        float3 toLight;
        float lightDistance;
        float3 c = RoomLight(i, position, n, toLight, lightDistance) * LightShare(i);
        if (max(c.r, max(c.g, c.b)) <= (s == 3u ? 1e-6 : 1e-5))
            continue;
        if (s == 3u)
            c *= pickedScale;
        if (Lights[i * 4u + 3u].y > 0.5)
            c *= TransmittanceIndirect(position + n * 0.01, toLight, 0.001, LightReach(i, lightDistance), LightBlockers(i));
        sum += c;
    }
    return sum;
}

// 0.9.85: the lights were scaled this frame (a room's calibration): their histories with them
float HistoryScale()
{
    return ProbeParams.z > 0.0 ? ProbeParams.z : 1.0;
}

// 0.8.3: how many frames the history of this point holds (0: none, it was not on screen or not this surface)
float HistoryFrames(float3 position, uint2 dims)
{
    if (PrevCameraPos.w < 0.5)
        return 0.0;
    float4 p = float4(position, 1.0);
    float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
    if (clip.w <= 1e-4)
        return 0.0;
    float2 ndc = clip.xy / clip.w;
    bool bottomUp = ShadowParams.x > 0.5;
    float2 uv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
    int2 texel = int2(floor(uv * float2(dims)));
    if (any(texel < int2(0, 0)) || any(texel >= int2(dims)))
        return 0.0;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 history = odd ? AOHistory0[texel] : AOHistory1[texel];
    float expected = length(PrevCameraPos.xyz - position);
    return history.z > 0.5 && abs(history.y - expected) < max(0.02 * expected, 0.02) ? history.z : 0.0;
}

// 2026-12-16: the history between texels. Every temporal step took last frame's nearest texel: with the camera moving the rounding
// jumps by a texel along lines that sweep over the picture (at 4K a texel is 3 x 3 pixels), and at an outline the one texel asked
// for is often the other surface's, so the history was dropped there. Here the 2 x 2 texels round the place, weighted
// bilinearly, each only where it saw this surface (its distance from that frame's camera; side: 1 the room, 0 a character, -1
// either). None of the four: the nearest of the 5 x 5 that did, its count held to 4 frames (a surface just uncovered borrows its
// neighbour's light instead of starting from one frame's rays). ManyFilterParams.w bit 4: on.
bool HistoryBetween()
{
    return (uint(ManyFilterParams.w + 0.5) & 16u) != 0u;
}

struct HistoryTaps
{
    int2 corner;  // the first of the 2 x 2
    float4 weight; // (0,0) (1,0) (0,1) (1,1), their sum 1
    float most;   // the most frames it may count for
};

bool HistorySaw(int2 texel, uint2 dims, float expected, float side)
{
    if (any(texel < int2(0, 0)) || any(texel >= int2(dims)))
        return false;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 seen;
    if (odd)
        seen = AOHistory0[texel];
    else
        seen = AOHistory1[texel];
    return seen.z > 0.5 && abs(seen.y - expected) < max(0.02 * expected, 0.02) && (side < 0.0 || (seen.w > 0.5) == (side > 0.5));
}

// where a point was on the previous traced frame's screen (uv, rows as the textures'); false: behind it, or no history
bool PreviousUv(float3 then, out float2 uv)
{
    uv = float2(0.0, 0.0);
    if (PrevCameraPos.w < 0.5)
        return false;
    float4 p = float4(then, 1.0);
    float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
    if (clip.w <= 1e-4)
        return false;
    float2 ndc = clip.xy / clip.w;
    uv = float2(ndc.x * 0.5 + 0.5, ShadowParams.x > 0.5 ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
    return true;
}

bool FindHistory(float3 then, uint2 dims, float side, out HistoryTaps taps)
{
    taps.corner = int2(0, 0);
    taps.weight = float4(0.0, 0.0, 0.0, 0.0);
    taps.most = 1000.0;
    float2 uv;
    if (!PreviousUv(then, uv))
        return false;
    // a texel stands for the pixel HalfToFull gives, not for its own centre
    float2 at = uv * float2(dims) - (float2(HalfToFull(uint2(0u, 0u))) + 0.5) / float(HalfScale());
    taps.corner = int2(floor(at));
    float2 f = at - floor(at);
    float expected = length(PrevCameraPos.xyz - then);
    float4 w = float4((1.0 - f.x) * (1.0 - f.y), f.x * (1.0 - f.y), (1.0 - f.x) * f.y, f.x * f.y);
    w.x = HistorySaw(taps.corner, dims, expected, side) ? w.x : 0.0;
    w.y = HistorySaw(taps.corner + int2(1, 0), dims, expected, side) ? w.y : 0.0;
    w.z = HistorySaw(taps.corner + int2(0, 1), dims, expected, side) ? w.z : 0.0;
    w.w = HistorySaw(taps.corner + int2(1, 1), dims, expected, side) ? w.w : 0.0;
    float sum = w.x + w.y + w.z + w.w;
    if (sum > 0.01)
    {
        taps.weight = w / sum;
        return true;
    }
    int2 centre = int2(floor(at + 0.5));
    if (any(centre < int2(-2, -2)) || any(centre >= int2(dims) + 2))
        return false;
    float nearest = 1e9;
    for (int y = -2; y <= 2; y++)
        for (int x = -2; x <= 2; x++)
        {
            float2 d = float2(centre + int2(x, y)) - at;
            if (dot(d, d) < nearest && HistorySaw(centre + int2(x, y), dims, expected, side))
            {
                nearest = dot(d, d);
                taps.corner = centre + int2(x, y);
            }
        }
    taps.weight = float4(1.0, 0.0, 0.0, 0.0);
    taps.most = 4.0;
    return nearest < 1e8;
}

// the four texels' weighted mean; counted: a holds the frames, a texel with none (no surface of this kind there) left out
float4 BlendHistory(RWTexture2D<float4> held, HistoryTaps taps, int2 shift, bool counted)
{
    float4 sum = float4(0.0, 0.0, 0.0, 0.0);
    float weights = 0.0;
    for (uint i = 0u; i < 4u; i++)
    {
        float w = taps.weight[i];
        if (w <= 0.0)
            continue;
        float4 v = held[taps.corner + int2(i & 1u, i >> 1u) + shift];
        if (!all(isfinite(v)) || (counted && v.a < 0.5))
            continue;
        sum += v * w;
        weights += w;
    }
    return weights > 1e-4 ? sum / weights : float4(0.0, 0.0, 0.0, 0.0);
}

// 0.7.3: the indirect light a room point received in the previous frame, where the camera saw it (the blurred result at
// its texel, if that texel saw this point); else the room's average. Fed back, the frames add one bounce each, and an
// enclosed point (inside a cabinet, under a table) keeps what little reached it: 0.7.2 fed the room's average back
// everywhere and lit those places as brightly as open floor.
float3 PreviousIndirect(float3 position, bool odd)
{
    if (PrevCameraPos.w > 0.5)
    {
        float4 p = float4(position, 1.0);
        float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
        if (clip.w > 1e-4)
        {
            float2 ndc = clip.xy / clip.w;
            bool bottomUp = ShadowParams.x > 0.5;
            float2 uv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
            uint2 dims = DispatchRaysDimensions().xy;
            int2 texel = int2(floor(uv * float2(dims)));
            if (all(texel >= int2(0, 0)) && all(texel < int2(dims)))
            {
                float4 history = odd ? AOHistory0[texel] : AOHistory1[texel];
                float expected = length(PrevCameraPos.xyz - position);
                if (history.z > 0.5 && abs(history.y - expected) < max(0.03 * expected, 0.05))
                    return GIOut[texel].rgb;
            }
        }
    }
    return Bounce.rgb;
}

// 0.8.1: a surface's colour as the rays have it: the room's texture copy times its tint; 0.8.6: a character's colour copy
// (its main texture times its colour mask's blend, as Koikatsu colours it); else grey (the one reflectance)
bool HasOwnColour(GeometryRecord g)
{
    return (g.Kind & 1u) != 0u || ((g.Kind & 8u) != 0u && g.ColorTexture != NoTexture && g.MeshSlot != NoTexture);
}

float3 SurfaceAlbedo(Payload p)
{
    GeometryRecord g = Geometries[p.Record];
    if (!HasOwnColour(g))
        return Unified.y.xxx;
    // 2026-11-12: the colour-mask copy (bit 8: its colours baked in, its ST in LightmapST) for a room mesh too (a studio prop
    // on Koikatsu's item protocol); the room's own copy x its tint otherwise
    bool baked = (g.Kind & 8u) != 0u;
    bool room = (g.Kind & 1u) != 0u && !baked;
    float3 albedo = room ? g.Tint.rgb : float3(1.0, 1.0, 1.0);
    if (g.MeshSlot != NoTexture && g.ColorTexture != NoTexture)
    {
        uint3 corners = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + p.Primitive * 3u) * 4u);
        float3 w = float3(1.0 - p.Bary.x - p.Bary.y, p.Bary.x, p.Bary.y);
        float2 uv = HitUV(MeshUVs[NonUniformResourceIndex(g.MeshSlot)], corners, w);
        float4 st = room ? g.ST : g.LightmapST;
        float3 texel = ColorTextures[NonUniformResourceIndex(g.ColorTexture)].SampleLevel(AlphaSampler, uv * st.xy + st.zw, 0.0).rgb;
        albedo *= RoomParams.y > 0.5 ? pow(max(texel, 0.0), 1.0 / 2.2) : texel;
    }
    return albedo;
}

// 0.8.8: what a surface gives off: its emission colour times its emission map's copy (lamp shades, lit paper doors,
// screens, signs), as Unity's Standard draws it; it lights what the rays bring it back to
float3 SurfaceEmission(Payload p)
{
    GeometryRecord g = Geometries[p.Record];
    if (EmissionParams.x <= 0.0 || max(g.Emission.r, max(g.Emission.g, g.Emission.b)) <= 0.0)
        return float3(0.0, 0.0, 0.0);
    float3 glow = g.Emission;
    if (g.MeshSlot != NoTexture && g.EmissionTexture != NoTexture)
    {
        uint3 corners = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + p.Primitive * 3u) * 4u);
        float3 w = float3(1.0 - p.Bary.x - p.Bary.y, p.Bary.x, p.Bary.y);
        float2 uv = HitUV(MeshUVs[NonUniformResourceIndex(g.MeshSlot)], corners, w);
        float3 texel = ColorTextures[NonUniformResourceIndex(g.EmissionTexture)].SampleLevel(AlphaSampler, uv * g.ST.xy + g.ST.zw, 0.0).rgb;
        glow *= RoomParams.y > 0.5 ? pow(max(texel, 0.0), 1.0 / 2.2) : texel;
    }
    return glow * EmissionParams.x;
}

// 0.9.45: a surface's smoothness where its material has parts (one atlas holding several materials: the minshuku's
// weathered planks, the frosted glass of its door, its varnished sign board, its red mailbox and the mailbox's window). A
// part: a rect of the texture (ST), a colour range in it (Tint: sRGB luminance min / max, blue minus red min / max), its
// optics (LightmapST: smoothness on the side the mesh's normal faces, metallic, transmission, smoothness on the back side,
// < 0 the same). Frosted glass: the smooth side outside, the frosted side in. First match wins; none: the material's own.
float SurfaceSmoothness(GeometryRecord g, Payload p, bool front)
{
    uint count = (g.Flags >> 24) & 15u;
    if (count == 0u || g.MeshSlot == NoTexture)
        return g.Smoothness;
    uint3 corners = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + p.Primitive * 3u) * 4u);
    float3 w = float3(1.0 - p.Bary.x - p.Bary.y, p.Bary.x, p.Bary.y);
    float2 uv = frac(HitUV(MeshUVs[NonUniformResourceIndex(g.MeshSlot)], corners, w) * g.ST.xy + g.ST.zw);
    float3 albedo = saturate(SurfaceAlbedo(p));
    // as the texture is painted (sRGB), whichever space the game draws in
    float3 painted = RoomParams.y > 0.5 ? albedo : pow(albedo, 1.0 / 2.2);
    float l = dot(painted, float3(0.2126, 0.7152, 0.0722));
    float br = painted.b - painted.r;
    uint first = g.Flags & 0xFFFFFFu;
    [loop]
    for (uint i = 0u; i < count; i++)
    {
        GeometryRecord q = Geometries[first + i];
        if (uv.x < q.ST.x || uv.y < q.ST.y || uv.x > q.ST.z || uv.y > q.ST.w)
            continue;
        if (l < q.Tint.x || l > q.Tint.y || br < q.Tint.z || br > q.Tint.w)
            continue;
        return (front || q.LightmapST.w < 0.0) ? q.LightmapST.x : q.LightmapST.w;
    }
    return g.Smoothness;
}

// 0.8.5: what a surface reflects for the bounces: its own colour (scaled) where asked for, else the one reflectance.
// 0.8.6: characters too (their colour copies)
float3 BounceAlbedo(Payload p)
{
    if (Material.x > 0.5 && HasOwnColour(Geometries[p.Record]))
        return saturate(SurfaceAlbedo(p) * Material.y);
    return Unified.y.xxx;
}

// 2026-11-13: what a bounce's hit sends back towards v of a light arriving from l (Unity's convention: times the light's colour
// x n.l, as RoomDirect returns it): its diffuse colour and, with EmissionParams.w, its GGX highlight, as the reference path
// tracer's RefBrdf takes it. The hits were diffuse only: a lamp's light grazing the rough ground and mirrored on towards a
// fence or a wall was missing (the night street's fence took half the reference's first bounce)
float3 BounceBrdf(Payload p, float3 n, float3 v, float3 l)
{
    float3 albedo = BounceAlbedo(p);
    if (EmissionParams.w < 0.5 || dot(n, v) <= 0.0 || dot(n, l) <= 0.0)
        return albedo;
    GeometryRecord g = Geometries[p.Record];
    float metallic = Material.x > 0.5 && HasOwnColour(g) ? saturate(g.Metallic) : 0.0;
    float alpha = RoughnessOf(SurfaceSmoothness(g, p, true));
    return RefBrdf(n, v, l, albedo * (1.0 - metallic), lerp(float3(0.04, 0.04, 0.04), albedo, metallic), alpha);
}

// where the ray came from and went (for the hit's position), xi a random number for the light it checks, odd the
// frame's parity (which history is last frame's)
float3 HitRadiance(Payload p, float3 origin, float3 direction, float xi, bool odd)
{
    GeometryRecord g = Geometries[p.Record];
    // 0.8.0: unified lighting: every surface the same (unpolished wood / paper, Unified.y), lit by the lights (one shadow
    // ray to one of them); no fixed ambient anywhere. Characters too (their normal: facing the ray, until they have position
    // buffers). 0.8.1: the bounces after this one are traced in AORayGen (0.8.0 took them from what the screen showed, and
    // the room's light changed with the camera)
    if (Unified.x > 0.5)
    {
        float3 un = p.Normal != 0u ? UnpackNormal(p.Normal) : -direction;
        float3 hitPosition = origin + direction * p.T;
        uint layer = (g.Kind >> 8) & 31u;
        // 0.9.2: and the light arriving there from everything else (the probes: every bounce after this one)
        float3 further = float3(0.0, 0.0, 0.0);
        // 0.10.22: where the extra ray below landed (its lights are summed in the loop further down)
        bool furtherLit = false;
        float3 furtherPosition = hitPosition, furtherNormal = un, furtherAlbedo = float3(0.0, 0.0, 0.0), furtherGlow = float3(0.0, 0.0, 0.0);
        // 0.10.32: ProbeParams.x 2 (probes from the third bounce): nothing here; SecondBounce traces the second bounce for the
        // point the reservoir keeps and takes the probes where that ray lands
        if (ProbeParams.x > 0.5 && ProbeParams.x < 1.5)
        {
            float covered;
            further = ProbeIrradianceCover(hitPosition, un, direction, covered) * Bounce.w;
            // 0.9.34: where no probe answers (beyond the volume, or new probes after the camera moved), the light arriving
            // there traced: one cosine ray from the hit, the sky in its direction if it leaves, else the lit surface it meets.
            // By the geometry around, never a uniform term
            if (covered < 0.5 && Bounce.w > 0.0)
            {
                float u1 = frac(xi * 7.1313 + 0.37), u2 = frac(xi * 13.917 + 0.71);
                float3 bt = normalize(abs(un.y) < 0.99 ? cross(un, float3(0.0, 1.0, 0.0)) : cross(un, float3(1.0, 0.0, 0.0)));
                float3 bb = cross(un, bt);
                float r = sqrt(u1), phi = u2 * 6.2831853;
                RayDesc extra;
                extra.Origin = hitPosition + un * 0.01;
                extra.Direction = normalize(bt * (r * cos(phi)) + bb * (r * sin(phi)) + un * sqrt(max(0.0, 1.0 - u1)));
                extra.TMin = 0.005;
                extra.TMax = GIParams.z;
                Payload e = NewPayload(-1.0);
                TraceThroughGaps(extra, IndirectRayFlags(), IndirectMask(MaskSeen), e, 2u);
                if (e.T < 0.0)
                    further = EscapedSky(extra.Origin, extra.Direction, un) * Bounce.w;
                else
                {
                    furtherLit = true;
                    furtherNormal = e.Normal != 0u ? UnpackNormal(e.Normal) : -extra.Direction;
                    furtherPosition = extra.Origin + extra.Direction * e.T;
                    furtherAlbedo = BounceAlbedo(e);
                    furtherGlow = BounceGlow(e, furtherPosition); // 0.10.34
                }
            }
        }
        // 0.9.32: a thin surface that lets light through (leaves 0.25, frosted glass) also passes on the light falling on its
        // other side: a canopy seen from below glows with the sun on top of it, as it does. Before: only the side the ray met
        bool thin = g.Transmission > 0.0 && g.Transmission < 0.85;
        // 0.10.22: the lights at up to three points in one loop, one RoomDirect call: here (k 0), this thin surface's other
        // side (k 1), where the extra ray landed (k 2). Three calls (0.9.32 - 0.10.21), each inlined with its shadow ray,
        // made the shaders that use this function slow to compile (the indirect light's 40 s). Same light, same order
        float3 direct = float3(0.0, 0.0, 0.0), through = float3(0.0, 0.0, 0.0);
        float3 directDir = un; // 2026-11-13: towards the light picked here (BounceBrdf)
        uint last = furtherLit ? 2u : thin ? 1u : 0u;
        [loop]
        for (uint k = 0u; k <= last; k++)
        {
            if (k == 1u && !thin)
                continue;
            float3 at = k == 0u ? hitPosition : k == 1u ? hitPosition - un * 0.01 : furtherPosition;
            float3 facing = k == 0u ? un : k == 1u ? -un : furtherNormal;
            float pickAt = k == 0u ? xi : k == 1u ? frac(xi + 0.5) : frac(xi + 0.25);
            float3 lit = RoomDirect(at, facing, k == 2u ? 0u : layer, pickAt);
            if (k == 0u)
            {
                direct = lit;
                directDir = RoomDirectDir;
            }
            else if (k == 1u)
                through = lit * g.Transmission;
            else
                further = (furtherAlbedo * lit + furtherGlow) * Bounce.w;
        }
        // 0.10.34: BounceGlow; 2026-11-13: the light picked here with the hit's highlight towards where the ray came from
        return min(BounceBrdf(p, un, -direction, directDir) * direct + BounceAlbedo(p) * (further + through) + BounceGlow(p, hitPosition),
                   Unified.z);
    }
    if ((g.Kind & 1u) == 0u)
    {
        // 0.7.2: a character (no colour of its own for the rays): lit like the room around it, on average
        if (dot(Bounce.rgb, float3(1.0, 1.0, 1.0)) > 1e-4)
            return Bounce.rgb * RoomParams.z;
        return GIParams.www;
    }
    float3 albedo = g.Tint.rgb;
    float3 light = float3(1.0, 1.0, 1.0);
    bool lightmapped = false;
    if (g.MeshSlot != NoTexture && (g.ColorTexture != NoTexture || g.Lightmap != NoTexture))
    {
        uint3 corners = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + p.Primitive * 3u) * 4u);
        float3 w = float3(1.0 - p.Bary.x - p.Bary.y, p.Bary.x, p.Bary.y);
        float2 uv = HitUV(MeshUVs[NonUniformResourceIndex(g.MeshSlot)], corners, w);
        if (g.ColorTexture != NoTexture)
        {
            float3 texel = ColorTextures[NonUniformResourceIndex(g.ColorTexture)].SampleLevel(AlphaSampler, uv * g.ST.xy + g.ST.zw, 0.0).rgb;
            // 0.7.1: the copy reads linear; a game drawing in gamma space multiplies gamma values
            albedo *= RoomParams.y > 0.5 ? pow(max(texel, 0.0), 1.0 / 2.2) : texel;
        }
        if (g.Lightmap != NoTexture)
        {
            float2 uvLight = (g.Kind & 2u) != 0u ? HitUV(MeshUV1s[NonUniformResourceIndex(g.MeshSlot)], corners, w) : uv;
            light = ColorTextures[NonUniformResourceIndex(g.Lightmap)].SampleLevel(AlphaSampler, uvLight * g.LightmapST.xy + g.LightmapST.zw, 0.0).rgb;
            lightmapped = true;
        }
    }
    // 0.7.1: lit by the room's own lights (and Unity's ambient where no lightmap holds the light)
    if (RoomParams.x > 0.5)
    {
        float3 n = p.Normal != 0u ? UnpackNormal(p.Normal) : -direction;
        float3 position = origin + direction * p.T;
        // 0.7.2: plus the indirect light reaching that point: the bounces after the first (0.7.3: what it received last frame)
        float3 further = Bounce.w > 0.0 ? PreviousIndirect(position, odd) * Bounce.w : float3(0.0, 0.0, 0.0);
        light = (lightmapped ? light : RoomAmbientAt(n) + further) + RoomDirect(position, n, (g.Kind >> 8) & 31u, xi);
    }
    // 0.7.2: a ray into the window light's spot (very bright in linear space) is a firefly the frames cannot average away
    return min(albedo * light, 8.0);
}

// 0.8.4: the surface a half-resolution texel stands for (from its top-left depth texel), its frame and texel hash, the
// origin rays leave it from; false: nothing there
bool HalfTexelSurface(uint2 index, out float3 origin, out float3 normal, out float3 tangent, out float3 bitangent, out uint hash)
{
    uint depthWidth, depthHeight;
    SceneDepth.GetDimensions(depthWidth, depthHeight);
    uint2 dims = uint2(depthWidth, depthHeight);
    float2 size = float2(dims);
    bool bottomUp = ShadowParams.x > 0.5;
    uint2 texel = min(HalfToFull(index), dims - 1u);
    float distance;
    float3 world = DepthWorld(texel, size, bottomUp, distance);
    origin = world;
    normal = float3(0.0, 1.0, 0.0);
    tangent = float3(1.0, 0.0, 0.0);
    bitangent = float3(0.0, 0.0, 1.0);
    hash = 0u;
    if (distance < 0.0)
        return false;
    normal = DepthNormal(texel, dims, size, bottomUp, world);
    // 0.10.43: on a character the smooth normal of its vertices where AORayGen's ray from the camera met it (SurfaceNormals),
    // not the depth's: the depth is made of flat triangles, and the occlusion and the indirect light (its rays' hemisphere,
    // its cosine, its direction) followed each one's facing: faint stripes along the mesh's triangles on arms and backs in
    // the shade (the skin line's high-pass of an arm under indirect light only, 2026-11-01)
    uint smooth = SurfaceNormals[index];
    if (smooth != 0u)
        normal = UnpackNormal(smooth);
    tangent = normalize(abs(normal.y) < 0.99 ? cross(normal, float3(0.0, 1.0, 0.0)) : cross(normal, float3(1.0, 0.0, 0.0)));
    bitangent = cross(normal, tangent);
    // 0.6.1: a new turn every frame (the history averages them), still a fixed pattern within the frame
    hash = HashTexel(index ^ (uint2(HashTexel(uint2(uint(AOParams.w), 7u)), HashTexel(uint2(13u, uint(AOParams.w)))) & 0xFFFFu));
    origin = world + normal * (ShadowParams.y * distance + 0.004);
    return true;
}

// ---- 0.9.67: the lights' visibility over frames. A penumbra gets 16 rays a pixel, turned anew each frame; blended with
// where this surface was last frame (its history, ~9 frames), the history held within what the rays find round the pixel
// now (a moving shadow does not trail), and only where the occlusion's history says the surface there is the same one
// (its distance from the last frame's camera agrees: a character that moved, a disocclusion, start afresh)
[shader("raygeneration")]
void LightTemporalRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 raw = LightRaw[index];
    float4 lo = raw, hi = raw;
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            float4 v = LightRaw[uint2(clamp(int2(index) + int2(x, y), int2(0, 0), int2(dims) - 1))];
            lo = min(lo, v);
            hi = max(hi, v);
        }
    }
    float4 result = raw;
    bool bottomUp = ShadowParams.x > 0.5;
    float distance;
    float3 world = DepthWorld(index, float2(dims), bottomUp, distance);
    if (distance > 0.0 && PrevCameraPos.w > 0.5 && EmissionParams.y > 0.5)
    {
        uint aoWidth, aoHeight;
        AOHistory0.GetDimensions(aoWidth, aoHeight);
        // 0.10.42: where this surface was last frame. This step runs before AORayGen writes this frame's motion: the motion
        // there holds last frame's, at this place on the screen about the same for a character moving on (a wrong guess
        // fails the distance check below and starts afresh, as before)
        float3 then = world + Motion[min(index / HalfScale(), uint2(aoWidth, aoHeight) - 1u)].xyz;
        float4 p = float4(then, 1.0);
        float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
        if (clip.w > 1e-4)
        {
            float2 ndc = clip.xy / clip.w;
            float2 uv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
            int2 previous = int2(floor(uv * float2(dims)));
            if (all(previous >= int2(0, 0)) && all(previous < int2(dims)))
            {
                uint2 previousHalf = min(uint2(previous) / HalfScale(), uint2(aoWidth, aoHeight) - 1u);
                float4 seen = odd ? AOHistory0[previousHalf] : AOHistory1[previousHalf];
                float expected = length(PrevCameraPos.xyz - then);
                if (seen.z > 0.5 && abs(seen.y - expected) < max(0.02 * expected, 0.02))
                {
                    float4 history = odd ? LightHistory0[uint2(previous)] : LightHistory1[uint2(previous)];
                    if (HistoryBetween())
                    {
                        float2 at = uv * float2(dims) - 0.5;
                        int2 corner = int2(floor(at));
                        float2 f = at - floor(at);
                        float4 sum = float4(0.0, 0.0, 0.0, 0.0);
                        float weights = 0.0;
                        for (uint i = 0u; i < 4u; i++)
                        {
                            int2 q = corner + int2(i & 1u, i >> 1u);
                            if (any(q < int2(0, 0)) || any(q >= int2(dims)))
                                continue;
                            if (!HistorySaw(int2(min(uint2(q) / HalfScale(), uint2(aoWidth, aoHeight) - 1u)), uint2(aoWidth, aoHeight), expected, -1.0))
                                continue;
                            float w = ((i & 1u) != 0u ? f.x : 1.0 - f.x) * ((i >> 1u) != 0u ? f.y : 1.0 - f.y);
                            float4 v;
                            if (odd)
                                v = LightHistory0[uint2(q)];
                            else
                                v = LightHistory1[uint2(q)];
                            sum += v * w;
                            weights += w;
                        }
                        if (weights > 0.01)
                            history = sum / weights;
                    }
                    history = clamp(history, lo - 0.05, hi + 0.05);
                    result = lerp(history, raw, 0.2);
                }
            }
        }
    }
    if (odd)
        LightHistory1[index] = result;
    else
        LightHistory0[index] = result;
    LightMask[index] = result;
}

// 0.10.42: where this half-size texel's surface was last frame, as its displacement since (xyz: then minus now), w 1 on a
// character. Every history (the indirect light's and its reservoirs, the occlusion, the reflections, lights 4 - 15) found
// its texel last frame by the camera alone and kept it only where the distance agreed: a character in motion (an H scene,
// breathing) lost it texel by texel and its light in the dark stayed at a frame or two (blotches). One ray from the camera
// that sees only the characters (as AOTemporalRayGen asks which side a texel is on): where it meets one at the depth's
// distance, the triangle it met in last frame's positions (same corners, same barycentrics) through last frame's transform
// 0.10.43: and in smooth the character's smooth normal there (packed; 0: none, or the room)
float4 SurfaceMotion(uint2 index, out uint smooth)
{
    smooth = 0u;
    uint depthWidth, depthHeight;
    SceneDepth.GetDimensions(depthWidth, depthHeight);
    float distance;
    float3 world = DepthWorld(min(HalfToFull(index), uint2(depthWidth, depthHeight) - 1u), float2(depthWidth, depthHeight), ShadowParams.x > 0.5, distance);
    if (!(distance > 0.0))
        return float4(0.0, 0.0, 0.0, 0.0);
    RayDesc ray;
    ray.Origin = CameraPos.xyz;
    ray.Direction = (world - CameraPos.xyz) / distance;
    ray.TMin = 0.0;
    ray.TMax = distance + 0.05;
    Payload p = NewPayload(-1.0);
    TraceRay(Scene, RAY_FLAG_NONE, MaskCharacters, 0, 0, MissPrimary, ray, p);
    if (!(p.T >= 0.0 && p.T > distance - (0.03 + 0.01 * distance)))
        return float4(0.0, 0.0, 0.0, 0.0); // the room here
    smooth = p.Normal; // 0.10.43: the hit's smooth normal (ClosestHit: the vertex normals interpolated, facing the camera)
    GeometryRecord g = Geometries[p.Record];
    const float4 unknown = float4(0.0, 0.0, 0.0, 1.0); // a character, its motion not known: by the camera as before
    if ((g.Kind & 20u) != 20u || g.MeshSlot == NoTexture) // its last positions (bit 4) and this frame's slot (bit 2)
        return unknown;
    uint3 corners = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + p.Primitive * 3u) * 4u);
    ByteAddressBuffer then = MeshPrevPositions[NonUniformResourceIndex(g.MeshSlot)];
    uint bytes;
    then.GetDimensions(bytes);
    if (bytes < (max(corners.x, max(corners.y, corners.z)) + 1u) * 12u)
        return unknown;
    float2 b = p.Bary;
    float3 local = asfloat(then.Load3(corners.x * 12u)) * (1.0 - b.x - b.y) + asfloat(then.Load3(corners.y * 12u)) * b.x +
                   asfloat(then.Load3(corners.z * 12u)) * b.y;
    float3 thenWorld = float3(dot(g.PrevRow0, float4(local, 1.0)), dot(g.PrevRow1, float4(local, 1.0)), dot(g.PrevRow2, float4(local, 1.0)));
    float3 d = thenWorld - (ray.Origin + ray.Direction * p.T);
    // more than a metre in a frame: not the same point (a pose snapped, a character placed anew)
    if (!all(isfinite(d)) || dot(d, d) > 1.0)
        return unknown;
    return float4(d, 1.0);
}

[shader("raygeneration")]
void AORayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    float3 origin, normal, tangent, bitangent;
    uint hash;
    uint smooth;
    Motion[index] = SurfaceMotion(index, smooth); // 0.10.42: first of the half-size steps; the others read it
    SurfaceNormals[index] = smooth;               // 0.10.43: HalfTexelSurface (just below, and later steps) takes it
    // 2026-11-10: AOParams.y below 0: the occlusion is off while the other half-size steps run (they need the motion and
    // the normals above): nothing occluded, no rays
    if (!HalfTexelSurface(index, origin, normal, tangent, bitangent, hash) || AOParams.y < 0.0)
    {
        AORaw[index] = 1.0;
        return;
    }
    float jitter = float(hash & 0xFFFFu) / 65536.0;
    float turn = float(hash >> 16) / 65536.0 * 6.2831853;
    uint rays = clamp(uint(AOParams.y + 0.5), 1u, 16u);
    float open = 0.0;
    for (uint i = 0; i < rays; i++)
    {
        float u = (float(i) + jitter) / float(rays);
        float phi = float(i) * 2.3999632 + turn;
        float r = sqrt(u);
        float3 direction = tangent * (r * cos(phi)) + bitangent * (r * sin(phi)) + normal * sqrt(max(0.0, 1.0 - u));
        // 0.8.3: through see-through parts as the indirect light's rays (a ray starting inside a head of hair stopped at every card)
        // 0.10.54: what gets through (a lock of hair passes part of it), not passed / blocked
        open += TransmittanceIndirect(origin, normalize(direction), 0.001, AOParams.x, MaskSeen);
    }
    AORaw[index] = open / float(rays);
}

// 0.9.60: directional indirect light. The rays gather the light over the hemisphere of the depth's normal, at half size;
// a surface's own normal (normal maps, cloth folds, a character's smooth normals, detail below the half-size texel) did not
// change what it got: in the shade everything looked flat. Beside the light (left half of the textures) the right half
// holds the luminance-weighted sum of the rays' directions (xyz, over the rays as the light is) and its part along the
// depth's normal (w); filtered in time and space with the same weights. The shaders take the irradiance for their normal
// n as (1 + k n.d) / (1 + k d.n0), d = xyz / luminance: k 1.5 gives a surface tilted by a under an evenly bright sky the
// (1 + cos a) / 2 it really gets.
static const float3 LumaWeights = float3(0.2126, 0.7152, 0.0722);

// 0.6.6: indirect light: the mean of what the rays see over the hemisphere (cosine-weighted, so the mean is the
// irradiance over pi: times the albedo it is the light the surface sends back). Another turn of the same spiral. 0.8.4: a
// ray generation shader of its own (timed apart from the occlusion)
// ---- 0.10.15: ReSTIR GI (Ouyang et al. 2021, "ReSTIR GI: Path Resampling for Real-Time Path Tracing"). Each half-size
// texel keeps a reservoir: one of the points its indirect light comes from (where a ray landed, or a direction to the sky),
// the light that point sends back, how many candidates the choice stands for (M) and its weight (W). Its own rays are the
// candidates (chosen among by their light: resampled importance), then last frame's reservoir where this surface was
// (temporal reuse, M held to a few frames' worth), then a few neighbours' (spatial reuse: the neighbour's point lit as
// seen from here, its solid angle converted by the Jacobian, a visibility ray when one is taken). The light this texel
// gets is that one chosen point's, by its weight: what many rays would have found, from a handful a texel, and each texel's
// own cosine and visibility (the 0.6.6 path's mean of four rays needed the heavy blur that flattened the shade).
// The target: the light's luminance times the cosine here; the candidates came by the cosine (pdf cos / pi).
struct GIReservoir
{
    float3 Position;     // the chosen point (world); for the sky the direction its ray left in
    uint Normal;         // that point's normal (packed), 0 for the sky
    uint2 Radiance;      // rgb (half floats) the light it sends back, and M (half) in the high bits of y
    float W;             // its weight (the unbiased contribution weight)
    uint Flags;          // bit 0: the sky
    float3 Receiver;     // the texel's surface point (the rays' origin)
    uint ReceiverNormal; // its normal (packed), 0: no surface here
};
RWStructuredBuffer<GIReservoir> GIReservoirs0 : register(u28);
RWStructuredBuffer<GIReservoir> GIReservoirs1 : register(u29);

uint ReservoirIndex(uint2 index)
{
    return index.y * DispatchRaysDimensions().x + index.x;
}

GIReservoir CurrentReservoir(uint i, bool odd)
{
    if (odd)
        return GIReservoirs1[i];
    return GIReservoirs0[i];
}

GIReservoir PreviousReservoir(uint i, bool odd)
{
    if (odd)
        return GIReservoirs0[i];
    return GIReservoirs1[i];
}

void StoreReservoir(uint i, GIReservoir r, bool odd)
{
    if (odd)
        GIReservoirs1[i] = r;
    else
        GIReservoirs0[i] = r;
}

float3 ReservoirRadiance(GIReservoir r)
{
    return float3(f16tof32(r.Radiance.x & 0xFFFFu), f16tof32(r.Radiance.x >> 16), f16tof32(r.Radiance.y & 0xFFFFu));
}

float ReservoirM(GIReservoir r)
{
    return f16tof32(r.Radiance.y >> 16);
}

void SetRadianceM(inout GIReservoir r, float3 light, float m)
{
    light = min(max(light, 0.0), 60000.0);
    r.Radiance = uint2(f32tof16(light.r) | (f32tof16(light.g) << 16), f32tof16(light.b) | (f32tof16(min(m, 60000.0)) << 16));
}

// towards the reservoir's point from x (distance < 0: the sky)
float3 ReservoirDirection(GIReservoir r, float3 x, out float distance)
{
    if ((r.Flags & 1u) != 0u)
    {
        distance = -1.0;
        return r.Position;
    }
    float3 d = r.Position - x;
    distance = length(d);
    return distance > 1e-5 ? d / distance : float3(0.0, 1.0, 0.0);
}

float GITarget(float3 light, float3 direction, float3 n)
{
    return dot(light, LumaWeights) * saturate(dot(n, direction));
}

// 0.8.1 (0.10.15: on its own): the second bounce from where a ray of the indirect light landed: one more ray (cosine), lit
// by the lights where it lands; the bounces after it a geometric series of the reflectance (Bounce.w: how much of all that)
float3 SecondBounce(Payload p, RayDesc ray, uint giHash, uint j)
{
    float3 hitPosition = ray.Origin + ray.Direction * p.T;
    float3 hn = p.Normal != 0u ? UnpackNormal(p.Normal) : -ray.Direction;
    uint h2 = HashTexel(uint2(giHash, 0x68E31DA4u + j));
    float u2 = float(h2 & 0xFFFFu) / 65536.0;
    float phi2 = float(h2 >> 16) / 65536.0 * 6.2831853;
    float3 t2 = normalize(abs(hn.y) < 0.99 ? cross(hn, float3(0.0, 1.0, 0.0)) : cross(hn, float3(1.0, 0.0, 0.0)));
    float3 b2 = cross(hn, t2);
    float r2 = sqrt(u2);
    RayDesc second;
    second.Origin = hitPosition + hn * 0.01;
    second.Direction = normalize(t2 * (r2 * cos(phi2)) + b2 * (r2 * sin(phi2)) + hn * sqrt(max(0.0, 1.0 - u2)));
    second.TMin = 0.005;
    second.TMax = GIParams.z;
    Payload q = NewPayload(-1.0);
    TraceThroughGaps(second, IndirectRayFlags(), IndirectMask(MaskSeen), q, 2u);
    float series = 1.0 / max(1.0 - Unified.y * Bounce.w * 0.5, 0.2);
    if (q.T >= 0.0)
    {
        float3 qn = q.Normal != 0u ? UnpackNormal(q.Normal) : -second.Direction;
        float xi2 = float(HashTexel(uint2(h2, 91u)) & 0xFFFFu) / 65536.0;
        float3 qPosition = second.Origin + second.Direction * q.T;
        float3 lit = RoomDirect(qPosition, qn, 0u, xi2);
        float3 litBrdf = BounceBrdf(q, qn, -second.Direction, RoomDirectDir); // 2026-11-13: with its highlight
        float3 aroundQ = float3(0.0, 0.0, 0.0);
        // 0.10.32: probes from the third bounce (ProbeParams.x 2): the light arriving where this ray landed from everything
        // else (the probes: the third bounce on), in place of the series. The probes' own errors (their light leaking under
        // a thin roof: the minshuku's eaves 5 times the reference's light) then reach the picture one reflectance weaker
        if (ProbeParams.x > 1.5)
        {
            float covered;
            float3 around = ProbeIrradianceCover(qPosition, qn, second.Direction, covered);
            if (covered > 0.5)
            {
                aroundQ = around * Bounce.w;
                series = 1.0;
            }
        }
        float3 further = litBrdf * lit + BounceAlbedo(q) * aroundQ + BounceGlow(q, qPosition); // 0.10.34: BounceGlow
        return min(BounceAlbedo(p) * further * series * Bounce.w, Unified.z);
    }
    // 0.8.7: the sky lighting what the first ray landed on (0.10.32: with the probes, nothing after it)
    if (ProbeParams.x > 1.5)
        series = 1.0;
    return min(BounceAlbedo(p) * EscapedSky(second.Origin, second.Direction, hn) * series * Bounce.w, Unified.z);
}

// 2026-11-11 (M1, the indirect light's new rays every other frame): whether last frame's reservoir where this surface was
// then holds a history worth carrying alone for a frame - the temporal reuse's own test (ReSTIRCandidates), and at least a
// frame's worth of candidates (nominal). Where it fails (a surface just uncovered, a cut), the texel traces as usual
bool GIHistoryHolds(uint2 index, float3 origin, float3 normal, bool odd, uint nominal)
{
    if (ReSTIRParams.x < 1.5 || PrevCameraPos.w < 0.5)
        return false;
    uint2 dims = DispatchRaysDimensions().xy;
    bool bottomUp = ShadowParams.x > 0.5;
    float3 thenOrigin = origin + Motion[index].xyz;
    float4 p = float4(thenOrigin, 1.0);
    float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
    if (clip.w <= 1e-4)
        return false;
    float2 ndc = clip.xy / clip.w;
    float2 uv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
    int2 previous = int2(floor(uv * float2(dims)));
    if (any(previous < int2(0, 0)) || any(previous >= int2(dims)))
        return false;
    GIReservoir prev = PreviousReservoir(ReservoirIndex(uint2(previous)), odd);
    float distance = length(origin - CameraPos.xyz);
    return prev.ReceiverNormal != 0u && all(isfinite(prev.Receiver)) && isfinite(prev.W) && prev.W >= 0.0 &&
           ReservoirM(prev) >= float(nominal) &&
           length(prev.Receiver - thenOrigin) < 0.02 + 0.02 * distance && dot(UnpackNormal(prev.ReceiverNormal), normal) > 0.9;
}

// the texel's candidates (its own rays) into a reservoir, then last frame's reservoir where this surface was
// 0.10.22: restir false: the rays' plain average into indirect / toward instead (0.8.1 - 0.10.21 a loop of its own in
// GIRayGen: two inlined copies of the rays' shading made the shader take 40 s to compile)
// 2026-11-11: giRays this frame's candidates (0 on a frame the texel carries its history alone), nominal the setting's count
// (the history's cap is counted in it, not in this frame's)
void ReSTIRCandidates(uint2 index, float3 origin, float3 normal, float3 tangent, float3 bitangent, uint giHash, float giJitter,
                      float giTurn, uint giRays, uint nominal, bool odd, bool restir, inout float3 indirect, inout float3 toward)
{
    GIReservoir r;
    r.Position = float3(0.0, 0.0, 0.0);
    r.Normal = 0u;
    r.Radiance = uint2(0u, 0u);
    r.W = 0.0;
    r.Flags = 0u;
    r.Receiver = origin;
    r.ReceiverNormal = PackNormal(normal);
    float3 chosenLight = float3(0.0, 0.0, 0.0);
    float chosenTarget = 0.0, wSum = 0.0;
    Payload chosen = NewPayload(-1.0);
    RayDesc chosenRay;
    chosenRay.Origin = origin;
    chosenRay.Direction = normal;
    chosenRay.TMin = 0.005;
    chosenRay.TMax = GIParams.z;
    uint chosenJ = 0u;
    for (uint j = 0; j < giRays; j++)
    {
        float u = (float(j) + giJitter) / float(giRays);
        float phi = float(j) * 2.3999632 + giTurn;
        float rad = sqrt(u);
        RayDesc ray;
        ray.Origin = origin;
        ray.Direction = normalize(tangent * (rad * cos(phi)) + bitangent * (rad * sin(phi)) + normal * sqrt(max(0.0, 1.0 - u)));
        ray.TMin = 0.005;
        ray.TMax = GIParams.z;
        Payload p = NewPayload(-1.0);
        TraceThroughGaps(ray, IndirectRayFlags(), IndirectMask(MaskSeen), p, 3u);
        float xi = float(HashTexel(uint2(giHash, j + 17u)) & 0xFFFFu) / 65536.0;
        // 0.8.7: unified lighting: a ray that leaves brings the sky's light (0.8.0 - 0.8.6: nothing; outdoors the shade was black)
        float3 light = p.T >= 0.0 ? HitRadiance(p, ray.Origin, ray.Direction, xi, odd) :
                       Unified.x > 0.5 ? EscapedSky(ray.Origin, ray.Direction, normal) : GIEnvironment.rgb;
        if (!restir)
        {
            indirect += light;
            toward += ray.Direction * dot(light, LumaWeights);
            // 0.8.1: unified lighting, the second bounce: from where this ray landed one more ray (cosine), lit by the lights
            // where it lands; one of the rays carries it each frame (weighted by their number; the history averages it). The
            // bounces after it: a geometric series of the reflectance (Bounce.w: how much of all that). Independent of what
            // the camera sees. Traced after the loop (one call)
            if (p.T >= 0.0 && j == uint(AOParams.w) % giRays)
            {
                chosen = p;
                chosenRay = ray;
                chosenJ = j;
            }
            continue;
        }
        // 0.10.21: a listed glowing piece's own light comes by EmitterDirect
        if (p.T >= 0.0 && EmitterParams.y > 0.5 && (Geometries[p.Record].Flags & EmitterFlag) != 0u)
            light -= BounceGlow(p, ray.Origin + ray.Direction * p.T); // 0.10.34: what HitRadiance put in
        // 0.10.40: the second bounce before the choice. 0.10.15 - 0.10.39 chose by the light the hit gets directly and added
        // the bounce to the chosen one only: a hit no lamp reaches (the upper walls, the ceiling, a shaded corner) was never
        // chosen and all the light bounced onto it was lost. The lobby's ceiling 0.41 stops darker than the reference, its
        // back wall 0.14; reuse off (where the bounce goes with every ray in turn): 0.05 / +0.10. One candidate a frame
        // carries it, times their number, the same one for every texel (the bounce for every candidate, or a different
        // one per texel: the lanes of a wave traced it in both turns of the loop, GI 5.0 -> 6.7 ms in the lobby)
        if (p.T >= 0.0 && (ProbeParams.x < 0.5 || ProbeParams.x > 1.5) && Bounce.w > 0.0 && j == uint(AOParams.w) % giRays)
            light += SecondBounce(p, ray, giHash, j) * float(giRays);
        light = all(isfinite(light)) ? max(light, 0.0) : float3(0.0, 0.0, 0.0);
        // the target over the source pdf: luminance x cos / (cos / pi)
        float w = 3.14159265 * dot(light, LumaWeights);
        wSum += w;
        float pick = float(HashTexel(uint2(giHash, j + 0x51ED27u)) & 0xFFFFu) / 65536.0;
        if (w > 0.0 && pick * wSum < w)
        {
            chosen = p;
            chosenRay = ray;
            chosenLight = light;
            chosenJ = j;
            chosenTarget = GITarget(light, ray.Direction, normal);
        }
    }
    if (!restir)
    {
        if (Unified.x > 0.5 && (ProbeParams.x < 0.5 || ProbeParams.x > 1.5) && Bounce.w > 0.0 && chosen.T >= 0.0)
        {
            float3 bounce = SecondBounce(chosen, chosenRay, giHash, chosenJ) * float(giRays);
            indirect += bounce;
            toward += chosenRay.Direction * dot(bounce, LumaWeights);
        }
        indirect /= float(giRays);
        toward /= float(giRays);
        return;
    }
    float m = float(giRays);
    if (chosenTarget > 0.0)
    {
        if (chosen.T >= 0.0)
        {
            r.Position = chosenRay.Origin + chosenRay.Direction * chosen.T;
            r.Normal = chosen.Normal != 0u ? chosen.Normal : PackNormal(-chosenRay.Direction);
            // (the second bounce is in chosenLight already: 0.10.40)
        }
        else
        {
            r.Position = chosenRay.Direction;
            r.Flags = 1u;
        }
        r.W = wSum / (m * chosenTarget);
    }
    // temporal reuse: last frame's reservoir where this surface was then (its point and normal agree)
    if (ReSTIRParams.x > 1.5 && PrevCameraPos.w > 0.5)
    {
        uint depthWidth, depthHeight;
        SceneDepth.GetDimensions(depthWidth, depthHeight);
        uint2 dims = DispatchRaysDimensions().xy;
        bool bottomUp = ShadowParams.x > 0.5;
        float3 thenOrigin = origin + Motion[index].xyz; // 0.10.42: where this surface was last frame
        float4 p = float4(thenOrigin, 1.0);
        float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
        if (clip.w > 1e-4)
        {
            float2 ndc = clip.xy / clip.w;
            float2 uv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
            int2 previous = int2(floor(uv * float2(dims)));
            if (all(previous >= int2(0, 0)) && all(previous < int2(dims)))
            {
                GIReservoir prev = PreviousReservoir(ReservoirIndex(uint2(previous)), odd);
                float distance = length(origin - CameraPos.xyz);
                // 0.10.54: a reservoir whose rays found no light (W 0) counts its candidates too (the 1/M weights; DI's
                // temporal step had the same flaw and doubled a wall's light beside door posts, 0.10.53): taking last frame's
                // only when it held light let a dark texel's rare bright find carry on undiluted
                if (prev.ReceiverNormal != 0u && all(isfinite(prev.Receiver)) && isfinite(prev.W) && prev.W >= 0.0 &&
                    ReservoirM(prev) > 0.0 &&
                    length(prev.Receiver - thenOrigin) < 0.02 + 0.02 * distance && dot(UnpackNormal(prev.ReceiverNormal), normal) > 0.9)
                {
                    float prevM = min(ReservoirM(prev), max(ReSTIRParams.y, 1.0) * float(nominal));
                    float pd;
                    float3 direction = ReservoirDirection(prev, origin, pd);
                    float3 prevLight = ReservoirRadiance(prev);
                    float target = prev.W > 0.0 ? GITarget(prevLight, direction, normal) : 0.0;
                    float wPrev = target * prev.W * prevM;
                    float total = wSum + wPrev;
                    float pick = float(HashTexel(uint2(giHash, 0x3C6EF372u)) & 0xFFFFu) / 65536.0;
                    if (wPrev > 0.0 && pick * total < wPrev)
                    {
                        r.Position = prev.Position;
                        r.Normal = prev.Normal;
                        r.Flags = prev.Flags;
                        chosenLight = prevLight;
                        chosenTarget = target;
                    }
                    m += prevM;
                    r.W = chosenTarget > 0.0 ? total / (m * chosenTarget) : 0.0;
                }
            }
        }
    }
    SetRadianceM(r, chosenLight, m);
    StoreReservoir(ReservoirIndex(index), r, odd);
}

// spatial reuse: a few neighbours' reservoirs (same surface: normal and plane agree) lit as seen from here, the chosen
// point's light into GIRaw on top of what GIRayGen left there (the lights beyond the shaders' four)
[shader("raygeneration")]
void GISpatialRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    uint2 toRight = uint2(dims.x, 0u);
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    GIReservoir r = CurrentReservoir(ReservoirIndex(index), odd);
    if (r.ReceiverNormal == 0u)
        return; // no surface: GIRayGen wrote nothing to add to
    float3 x = r.Receiver;
    float3 n = UnpackNormal(r.ReceiverNormal);
    float distance = length(x - CameraPos.xyz);
    float3 light = ReservoirRadiance(r);
    float m = ReservoirM(r);
    float pd;
    float3 direction = ReservoirDirection(r, x, pd);
    float chosenTarget = GITarget(light, direction, n);
    float wSum = isfinite(r.W) ? chosenTarget * r.W * m : 0.0;
    bool sky = (r.Flags & 1u) != 0u;
    bool reused = false;
    // 2026-11-17 (user_4, the dark blob under Vulpisfoglia's stacked hair caps): what becomes of a neighbour's point hidden
    // from here (ManyFilterParams.w bits 2 - 3, [Debug] Indirect reuse: hidden neighbours). 0: chosen as before and its light
    // lost (to 2026-11-16: where most neighbours' points are hidden - under overlapping cards, in a crease - the light came
    // out a fraction of what the candidates found); 1: this texel's own reservoir instead; 2: each neighbour's point checked
    // before the choice, a hidden one neither weighed nor counted; 3: checked, hidden ones counted (the 1/M weights)
    uint hiddenMode = (uint(ManyFilterParams.w + 0.5) >> 2) & 3u;
    float3 ownLight = light, ownDirection = direction;
    float ownW = isfinite(r.W) ? r.W : 0.0;
    uint h = HashTexel(index ^ uint2(HashTexel(uint2(uint(AOParams.w), 0x2F6Bu)), 0x9E37u));
    uint count = min(uint(ReSTIRParams.z + 0.5), 8u);
    float reach = max(ReSTIRParams.w, 1.5);
    float tolerance = 0.02 + 0.01 * distance;
    for (uint k = 0; k < count; k++)
    {
        h = HashTexel(uint2(h, k + 1u));
        float angle = float(h & 0xFFFFu) / 65536.0 * 6.2831853;
        float radius = max(sqrt(float(h >> 16) / 65536.0) * reach, 1.5);
        int2 q = int2(index) + int2(round(float2(cos(angle), sin(angle)) * radius));
        if (any(q < int2(0, 0)) || any(q >= int2(dims)))
            continue;
        GIReservoir nb = CurrentReservoir(ReservoirIndex(uint2(q)), odd);
        if (nb.ReceiverNormal == 0u || !isfinite(nb.W) || nb.W <= 0.0)
            continue;
        if (dot(UnpackNormal(nb.ReceiverNormal), n) < 0.9 || abs(dot(n, nb.Receiver - x)) > tolerance)
            continue;
        float nd;
        float3 nDirection = ReservoirDirection(nb, x, nd);
        float3 nLight = ReservoirRadiance(nb);
        float target = GITarget(nLight, nDirection, n);
        if (target <= 0.0)
        {
            // behind this surface: a candidate that brings nothing here, still counted (the 1/M weights; 0.10.15 left it
            // out and the reused light came out ~10 % bright)
            m += ReservoirM(nb);
            continue;
        }
        float jacobian = 1.0;
        if ((nb.Flags & 1u) == 0u)
        {
            // the neighbour's solid angle to this texel's: (cos at the point towards it / towards here) x (distance here /
            // distance there) squared (Ouyang et al., eq. 11); far off either way: not taken (fireflies)
            float3 yn = UnpackNormal(nb.Normal);
            float3 toHere = x - nb.Position, toThere = nb.Receiver - nb.Position;
            float lHere = dot(toHere, toHere), lThere = dot(toThere, toThere);
            float cHere = abs(dot(yn, toHere)) * rsqrt(max(lHere, 1e-8));
            float cThere = abs(dot(yn, toThere)) * rsqrt(max(lThere, 1e-8));
            jacobian = (cThere / max(cHere, 1e-4)) * (lHere / max(lThere, 1e-8));
            if (!(jacobian > 0.1 && jacobian < 10.0))
                continue;
        }
        if (hiddenMode >= 2u)
        {
            float nMax = (nb.Flags & 1u) != 0u ? GIParams.z : nd * 0.98 - 0.02;
            if (!(nMax > 0.01 && VisibleIndirect(x, nDirection, 0.005, nMax, MaskSeen, 3u)))
            {
                if (hiddenMode == 3u)
                    m += ReservoirM(nb);
                continue;
            }
        }
        float nM = ReservoirM(nb);
        float w = target / jacobian * nb.W * nM;
        wSum += w;
        m += nM;
        float pick = float(HashTexel(uint2(h, 0x77u)) & 0xFFFFu) / 65536.0;
        if (pick * wSum < w)
        {
            chosenTarget = target;
            light = nLight;
            direction = nDirection;
            pd = nd;
            sky = (nb.Flags & 1u) != 0u;
            reused = true;
        }
    }
    float W = chosenTarget > 0.0 && m > 0.0 ? wSum / (m * chosenTarget) : 0.0;
    float visible = 1.0;
    if (reused && W > 0.0)
    {
        // a neighbour's point: in sight from here? (a sky direction: does it leave from here, and the sky as seen from here)
        // 2026-11-17: through as many gaps as the candidates' own rays went (ReSTIRCandidates' TraceThroughGaps: 3 traces).
        // With the occlusion's 2 a ray met a second cut-out card and stopped there, where the candidates had passed both: under
        // two or three overlapping hair caps (Vulpisfoglia's fringe) every reused point came out hidden and the light there
        // black, a soft round blob after the filter (user_4, renders\20261117_023042_hair_blob: gone with the reuse off; the
        // occlusion, on 2 traces too, dark at the same spot). The reuse must judge by the same geometry its candidates saw
        float tMax = sky ? GIParams.z : pd * 0.98 - 0.02;
        visible = hiddenMode >= 2u || (tMax > 0.01 && VisibleIndirect(x, direction, 0.005, tMax, MaskSeen, 3u)) ? 1.0 : 0.0;
        if (sky && visible > 0.5)
            light = EscapedSky(x, direction, n);
        if (visible < 0.5 && hiddenMode == 1u)
        {
            // this texel's own reservoir: its point was found by its own rays (or carried from where it was last frame)
            light = ownLight;
            direction = ownDirection;
            W = ownW;
            visible = 1.0;
        }
    }
    float3 e = light * saturate(dot(n, direction)) * (W / 3.14159265) * visible;
    e = all(isfinite(e)) ? min(max(e, 0.0), Unified.z) : float3(0.0, 0.0, 0.0);
    float4 before = GIRaw[index];
    float4 beforeToward = GIRaw[index + toRight];
    float3 toward = beforeToward.xyz + direction * dot(e, LumaWeights);
    GIRaw[index] = float4(before.rgb + e, 1.0);
    GIRaw[index + toRight] = float4(toward, dot(toward, n));
}

[shader("raygeneration")]
void GIRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    float3 origin, normal, tangent, bitangent;
    uint hash;
    uint giRays = GIParams.x > 0.5 ? clamp(uint(GIParams.y + 0.5), 1u, 16u) : 0u;
    // 0.9.60: the textures are twice as wide: the right half holds where the light came from (DirectionHalf)
    uint2 toRight = uint2(DispatchRaysDimensions().x, 0u);
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    bool restir = ReSTIRParams.x > 0.5 && Unified.x > 0.5; // 0.10.15
    if (giRays == 0u || !HalfTexelSurface(index, origin, normal, tangent, bitangent, hash))
    {
        GIRaw[index] = float4(0.0, 0.0, 0.0, 0.0);
        GIRaw[index + toRight] = float4(0.0, 0.0, 0.0, 0.0);
        if (restir)
        {
            GIReservoir none;
            none.Position = float3(0.0, 0.0, 0.0);
            none.Normal = 0u;
            none.Radiance = uint2(0u, 0u);
            none.W = 0.0;
            none.Flags = 0u;
            none.Receiver = float3(0.0, 0.0, 0.0);
            none.ReceiverNormal = 0u;
            StoreReservoir(ReservoirIndex(index), none, odd);
        }
        return;
    }
    float3 indirect = float3(0.0, 0.0, 0.0);
    float3 toward = float3(0.0, 0.0, 0.0);
    uint giHash = HashTexel(uint2(hash, 0x2545F491u));
    float giJitter = float(giHash & 0xFFFFu) / 65536.0;
    float giTurn = float(giHash >> 16) / 65536.0 * 6.2831853;
    // 2026-11-11 (M1): new rays every other frame (RTScaleParams.y): tiles of 32 x 8 texels (whole waves however the driver
    // lays the lanes out: rows of 32 or blocks of 8 x 4) in a checkerboard that turns each frame; a tile off this frame
    // carries last frame's reservoir alone (no candidates, no second bounce), each texel whose history does not hold traces
    // anyway. The candidates per texel over two frames stay the setting's; the spatial reuse runs every frame
    uint newRays = giRays;
    if (restir && RTScaleParams.y > 0.5)
    {
        uint2 tile = index / uint2(32u, 8u);
        if (((tile.x + tile.y + uint(AOParams.w)) & 1u) != 0u && GIHistoryHolds(index, origin, normal, odd, giRays))
            newRays = 0u;
    }
    // ReSTIR (0.10.15): the candidates into the reservoir, indirect stays zero (GISpatialRayGen adds the reservoir's light);
    // else the rays' average
    ReSTIRCandidates(index, origin, normal, tangent, bitangent, giHash, giJitter, giTurn, newRays, giRays, odd, restir, indirect, toward);
    // 0.9.48: the lights beyond the shaders' four, direct, with their shadows (0.9.60: taken as coming from all round)
    if (Unified.x > 0.5)
    {
        // 0.10.29: with ManyLightRayGen on, lights 4 - 15 come from there (direct, unfiltered)
        float3 secondary = EmitterParams.w > 0.5 ? float3(0.0, 0.0, 0.0) :
                           SecondaryDirect(origin, normal, frac(giJitter + 0.618034 * float(uint(AOParams.w) & 1023u)));
        // 0.10.21; 0.10.30: with ManyLightRayGen on, the glowing pieces come from there too
        float3 emitterDir;
        if (restir && EmitterParams.w < 0.5)
            secondary += EmitterDirect(origin, normal, HashTexel(uint2(giHash, 0xE3779B97u)), emitterDir);
        indirect += secondary;
        toward += normal * (2.0 / 3.0) * dot(secondary, LumaWeights);
    }
    GIRaw[index] = float4(indirect, 1.0);
    GIRaw[index + toRight] = float4(toward, dot(toward, normal));
}

// 2026-11-11: super resolution's motion vectors, from the motion the occlusion rays found (AORayGen's Motion: per half-size
// texel where its surface was last frame, a character's from its triangle in last frame's positions) - Unity's own would draw
// every character again (5 ms of GPU with seventeen). Per pixel of the depth: of the four half-size texels round it the one
// whose own surface lies nearest this pixel's (by the depth), its displacement; none on this surface (a strand between them)
// or the room: no motion of its own. That point then through last frame's camera, the difference in screen UV (now minus then,
// Unity's convention: the upscalers are told the same scale as for Unity's). No rays of its own
[shader("raygeneration")]
void ScreenMotionRayGen()
{
    uint2 pixel = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    bool bottomUp = ShadowParams.x > 0.5;
    float distance;
    float3 world = DepthWorld(pixel, float2(dims), bottomUp, distance);
    if (!all(isfinite(world)))
    {
        ScreenMotion[pixel] = float2(0.0, 0.0);
        return;
    }
    float3 then = world;
    uint aoWidth, aoHeight;
    AOHistory0.GetDimensions(aoWidth, aoHeight);
    if (distance > 0.0 && aoWidth > 0u && aoHeight > 0u)
    {
        float s = float(HalfScale());
        int2 base = int2(floor((float2(pixel) + 0.5) / s - 0.5));
        int2 last = int2(aoWidth, aoHeight) - 1;
        float best = 1e30;
        float4 motion = float4(0.0, 0.0, 0.0, 0.0);
        [unroll]
        for (int k = 0; k < 4; k++)
        {
            uint2 t = uint2(clamp(base + int2(k & 1, k >> 1), int2(0, 0), last));
            float d;
            float3 w = DepthWorld(min(HalfToFull(t), dims - 1u), float2(dims), bottomUp, d);
            float gap = d > 0.0 ? length(w - world) : 1e30;
            if (gap < best)
            {
                best = gap;
                motion = Motion[t];
            }
        }
        if (best < 0.02 + 0.02 * distance && all(isfinite(motion.xyz)))
            then = world + motion.xyz;
    }
    float4 p = float4(then, 1.0);
    float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
    float2 result = float2(0.0, 0.0);
    if (clip.w > 1e-4 && PrevCameraPos.w > 0.5)
    {
        float2 ndc = clip.xy / clip.w;
        float2 thenUv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
        float2 nowUv = (float2(pixel) + 0.5) / float2(dims);
        // 2026-11-13: both cameras carry super resolution's jitter (the rays start where the jittered depth was drawn); the
        // upscalers want the surface's own motion: the jitter's change between the two frames taken back out (screen UV, y up)
        result = nowUv - thenUv - float2(RTScaleParams.z, bottomUp ? RTScaleParams.w : -RTScaleParams.w);
        if (!all(isfinite(result)) || any(abs(result) > 1.0))
            result = float2(0.0, 0.0);
    }
    ScreenMotion[pixel] = result;
}

// 0.6.1: this frame's rays blended into the history. Where the texel was in the previous frame comes from that frame's
// camera; the history counts if it saw the same surface there (its distance from that camera agrees). Up to 16 frames are
// averaged, so new rays still count for 1/16 at least (moving characters do not smear for long).
// The indirect light averaged over 64 frames (ManyFilterParams.w bit 6). The samples' reuse keeps a texel on one sample for several
// frames and shares it over a patch: 16 frames' average held two or three samples' worth, and what is lit by the indirect light
// alone swelled slowly by 4 - 5 %. The history is judged against 7 x 7 texels (every third), wider than a patch: over 3 x 3 a patch
// that errs together looks smooth and drew the history along
bool SteadyIndirect()
{
    return ((uint(ManyFilterParams.w + 0.5) >> 6) & 1u) != 0u;
}

[shader("raygeneration")]
void AOTemporalRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    uint depthWidth, depthHeight;
    SceneDepth.GetDimensions(depthWidth, depthHeight);
    float2 size = float2(depthWidth, depthHeight);
    bool bottomUp = ShadowParams.x > 0.5;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float distance;
    float3 world = DepthWorld(min(HalfToFull(index), uint2(depthWidth, depthHeight) - 1u), size, bottomUp, distance);
    float raw = AORaw[index];
    // 0.6.3: is the surface here the room's (no character at this distance along the camera ray)? w of the history
    float room = 0.0;
    if (distance >= 0.0)
    {
        RayDesc ray;
        ray.Origin = CameraPos.xyz;
        ray.Direction = (world - CameraPos.xyz) / distance;
        ray.TMin = 0.0;
        ray.TMax = distance + 0.05;
        Payload p = NewPayload(-1.0);
        TraceRay(Scene, RAY_FLAG_NONE, MaskCharacters, 0, 0, MissPrimary, ray, p);
        room = p.T >= 0.0 && p.T > distance - (0.03 + 0.01 * distance) ? 0.0 : 1.0;
    }
    // 0.6.4: on the room, the characters' shadow from the key light (the light the characters are lit by; the room's own
    // light is baked into it). Only characters cast it, and a surface facing away from the light is not darkened (the
    // room is not lit by that light). Kept in w: 0 not room, 1 + lit (1 in shadow, 2 lit).
    float roomLit = 1.0;
    if (room > 0.5 && LightDir.w > 0.5)
    {
        uint2 depthDims = uint2(depthWidth, depthHeight);
        uint2 texel = min(HalfToFull(index), depthDims - 1u);
        float3 normal = DepthNormal(texel, depthDims, size, bottomUp, world);
        float3 light = normalize(LightDir.xyz);
        if (dot(normal, light) > 0.0)
            roomLit = Visible(world + normal * (ShadowParams.y * distance + 0.004), light, max(0.001, ShadowParams.w), Params.y, MaskCharacters) ? 1.0 : 0.0;
    }
    float roomState = room > 0.5 ? 1.0 + roomLit : 0.0;
    float4 result = float4(raw, distance, 1.0, roomState);
    float3 giRaw = GIRaw[index].rgb;
    int2 toRight = int2(dims.x, 0); // 0.9.60: the direction half
    float4 dirRaw = GIRaw[uint2(int2(index) + toRight)];
    float4 dirMean = float4(0.0, 0.0, 0.0, 0.0), dirSquare = float4(0.0, 0.0, 0.0, 0.0);
    // 0.8.2: what this frame's rays found around here (3 x 3 mean and spread): the history is held within it, so what
    // was there before (a character that moved away) does not linger as a trail
    float3 giMean = float3(0.0, 0.0, 0.0), giSquare = float3(0.0, 0.0, 0.0);
    float aoMean = 0.0, aoSquare = 0.0;
    bool steady = SteadyIndirect();
    int giStep = steady ? 3 : 1;
    [unroll]
    for (int ny = -1; ny <= 1; ny++)
    {
        [unroll]
        for (int nx = -1; nx <= 1; nx++)
        {
            uint2 nq = uint2(clamp(int2(index) + int2(nx, ny), int2(0, 0), int2(dims) - 1));
            uint2 gq = uint2(clamp(int2(index) + int2(nx, ny) * giStep, int2(0, 0), int2(dims) - 1));
            float3 g = GIRaw[gq].rgb;
            float a = AORaw[nq];
            float4 dv = GIRaw[uint2(int2(gq) + toRight)];
            giMean += g;
            giSquare += g * g;
            dirMean += dv;
            dirSquare += dv * dv;
            aoMean += a;
            aoSquare += a * a;
        }
    }
    giMean /= 9.0;
    aoMean /= 9.0;
    float3 giSpread = sqrt(max(giSquare / 9.0 - giMean * giMean, 0.0));
    dirMean /= 9.0;
    float4 dirSpread = sqrt(max(dirSquare / 9.0 - dirMean * dirMean, 0.0));
    float4 dirResult = dirRaw;
    float aoSpread = sqrt(max(aoSquare / 9.0 - aoMean * aoMean, 0.0));
    // characters move: a shorter history and a tighter hold. 0.9.25: 12 frames and 1.75 (6 / 1.5 left 4 rays a texel
    // averaged over a few frames: blotches on dark clothes in the shade, the "ray-traced noise" on characters; the depth
    // check still drops the history where a character really moves)
    // 0.10.42: with the characters' motion (the history follows the surface) 20 frames and the room's hold
    float maxFrames = steady ? 64.0 : room > 0.5 ? 16.0 : 20.0;
    float hold = 2.0;
    // 0.10.39: sparse light (a night room lit by a lamp or two: few of a texel's rays find it). This frame's 3 x 3 spread
    // was as large as its mean, the hold kept the history inside this frame's noise and 16 frames were all it averaged:
    // coloured blotches that never settled. Where the spread is high against the mean (the colour channels together) the
    // history is held wider and kept longer (48 frames; 0.10.39 kept a character to 32 until it had its motion); where the light is plentiful
    // (a sunlit room) nothing changes. The measure, smoothed over frames, is kept in the history's w for the spatial
    // filter's last pass (AOFilter4RayGen: a wider reach there too)
    float giNoise = (giSpread.r + giSpread.g + giSpread.b) / max(giMean.r + giMean.g + giMean.b, 1e-4);
    float sparse = saturate((giNoise - 0.75) / 0.75);
    float4 giResult = float4(giRaw, sparse); // 0.6.6: the indirect light averaged with the same history decisions
    // 0.10.42: where this surface was last frame (a character in motion: its own displacement, AORayGen)
    float3 then = world + Motion[index].xyz;
    HistoryTaps taps;
    bool between = HistoryBetween();
    bool found = between && distance >= 0.0 && FindHistory(then, dims, room, taps);
    if (distance >= 0.0 && PrevCameraPos.w > 0.5 && (!between || found))
    {
        float4 p = float4(then, 1.0);
        float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
        if (clip.w > 1e-4)
        {
            float2 ndc = clip.xy / clip.w;
            float2 uv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
            int2 previous = between ? clamp(taps.corner, int2(0, 0), int2(dims) - 1) : int2(floor(uv * float2(dims)));
            if (all(previous >= int2(0, 0)) && all(previous < int2(dims)))
            {
                float4 history = odd ? AOHistory0[previous] : AOHistory1[previous];
                float expected = length(PrevCameraPos.xyz - then);
                if (found || (history.z > 0.5 && abs(history.y - expected) < max(0.02 * expected, 0.02) && (history.w > 0.5) == (room > 0.5)))
                {
                    float4 giHistory = odd ? GIHistory0[previous] : GIHistory1[previous];
                    float4 dirHistory = odd ? GIHistory0[previous + toRight] : GIHistory1[previous + toRight];
                    if (found)
                    {
                        if (odd)
                        {
                            history = BlendHistory(AOHistory0, taps, int2(0, 0), false);
                            giHistory = BlendHistory(GIHistory0, taps, int2(0, 0), false);
                            dirHistory = BlendHistory(GIHistory0, taps, toRight, false);
                        }
                        else
                        {
                            history = BlendHistory(AOHistory1, taps, int2(0, 0), false);
                            giHistory = BlendHistory(GIHistory1, taps, int2(0, 0), false);
                            dirHistory = BlendHistory(GIHistory1, taps, toRight, false);
                        }
                        history.z = min(history.z, taps.most);
                    }
                    // and from frame to frame: the samples' reuse among neighbours (ReSTIR GI) shares a ray over a patch,
                    // its noise comes as blotches wider than 3 x 3 that look smooth there (a character in a dark bedroom
                    // lit by one shelf lamp). How far this frame lies from the history, against the two together: 1 for
                    // a ray that found nothing or five times the light, about 0.1 for a sunlit room's
                    float rawSum = giRaw.r + giRaw.g + giRaw.b;
                    float heldSum = (giHistory.r + giHistory.g + giHistory.b) * HistoryScale();
                    float change = abs(rawSum - heldSum) / max(rawSum + heldSum, 1e-4);
                    sparse = lerp(saturate(giHistory.w), max(sparse, saturate((change - 0.2) / 0.3)), 0.2);
                    float frames = min(history.z + 1.0, lerp(maxFrames, max(maxFrames, 48.0), sparse));
                    float giHold = hold + sparse * 2.0 + (steady ? 2.0 : 0.0);
                    // 0.8.3: a room texel next to where a character was last frame refreshes fast (the trail a moving
                    // character left behind: its occlusion lingering on the floor and the walls)
                    if (room > 0.5)
                    {
                        bool nearCharacter = false;
                        [unroll]
                        for (int cy = -1; cy <= 1; cy++)
                        {
                            [unroll]
                            for (int cx = -1; cx <= 1; cx++)
                            {
                                int2 ct = clamp(previous + int2(cx, cy) * 2, int2(0, 0), int2(dims) - 1);
                                float4 ch = odd ? AOHistory0[ct] : AOHistory1[ct];
                                if (ch.z > 0.5 && ch.w < 0.5)
                                    nearCharacter = true;
                            }
                        }
                        if (nearCharacter)
                            frames = min(frames, 4.0);
                    }
                    float aoHistory = clamp(history.x, aoMean - hold * aoSpread - 0.03, aoMean + hold * aoSpread + 0.03);
                    result = float4(lerp(aoHistory, raw, 1.0 / frames), distance, frames, roomState);
                    float3 giHeld = clamp(giHistory.rgb * HistoryScale(), giMean - giHold * giSpread - 0.02, giMean + giHold * giSpread + 0.02);
                    giResult = float4(lerp(giHeld, giRaw, 1.0 / frames), sparse);
                    float4 dirHeld = clamp(dirHistory, dirMean - giHold * dirSpread - 0.02, dirMean + giHold * dirSpread + 0.02);
                    dirResult = lerp(dirHeld, dirRaw, 1.0 / frames);
                }
            }
        }
    }
    if (odd)
    {
        AOHistory1[index] = result;
        GIHistory1[index] = giResult;
        GIHistory1[uint2(int2(index) + toRight)] = dirResult;
    }
    else
    {
        AOHistory0[index] = result;
        GIHistory0[index] = giResult;
        GIHistory0[uint2(int2(index) + toRight)] = dirResult;
    }
}

// 0.8.2: the spatial filter, an a-trous wavelet in three passes (steps 1, 2, 4 texels, 5 x 5 taps each: together a
// reach of 14 texels each way), weighted by how far a neighbour lies off the centre's surface plane (it does not cross
// onto another surface: wall to floor, a character's arm to the futon) and kept to one side of room / character (the
// room's light never bleeds onto a character or back). Pass 1 reads the history and writes the outputs, pass 2 the raw
// textures (free once the history is written), pass 3 the outputs again. The occlusion keeps its detail where its
// history is long (only the first pass, or two); the indirect light always takes all three.
static const float AtrousWeights[3] = {0.375, 0.25, 0.0625};

bool AtrousFilter(int2 index, int step, uint source, out float ao, out float3 gi, out float4 dir, out float roomState, out float frames)
{
    ao = 1.0;
    gi = float3(0.0, 0.0, 0.0);
    dir = float4(0.0, 0.0, 0.0, 0.0);
    roomState = 0.0;
    frames = 0.0;
    int2 dims = int2(DispatchRaysDimensions().xy);
    int2 toRight = int2(dims.x, 0); // 0.9.60: the direction half, filtered with the same weights
    uint depthWidth, depthHeight;
    SceneDepth.GetDimensions(depthWidth, depthHeight);
    uint2 depthDims = uint2(depthWidth, depthHeight);
    uint2 depthLast = depthDims - 1u;
    float2 size = float2(depthWidth, depthHeight);
    bool bottomUp = ShadowParams.x > 0.5;
    float centre;
    uint2 centreTexel = min(HalfToFull(uint2(index)), depthLast);
    float3 world = DepthWorld(centreTexel, size, bottomUp, centre);
    if (centre < 0.0)
        return false;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 centreHistory = odd ? AOHistory1[index] : AOHistory0[index];
    roomState = centreHistory.w;
    frames = centreHistory.z;
    bool centreRoom = roomState > 0.5;
    float3 normal = DepthNormal(centreTexel, depthDims, size, bottomUp, world);
    // 0.10.49: on a character the plane its smooth normal gives (0.10.43): the depth's turned from texel to texel
    uint smoothC = SurfaceNormals[uint2(index)];
    if (smoothC != 0u)
        normal = UnpackNormal(smoothC);
    // 0.10.37: on a character three times as far off its plane: the depth's normal changes from texel to texel over a
    // body, the plane it gave turned away and the neighbours were left out; little was averaged and the light stayed in
    // grey and white patches (Free H's noon room, lit by its sunlit shoji). A character's light is soft; an arm in front
    // of the body is still kept apart by its depth
    float tolerance = max(0.01 * centre, 0.015) * (centreRoom ? 1.0 : 3.0);
    float sum = 0.0, weight = 0.0;
    float3 giSum = float3(0.0, 0.0, 0.0);
    float4 dirSum = float4(0.0, 0.0, 0.0, 0.0);
    [loop]
    for (int y = -2; y <= 2; y++)
    {
        [loop]
        for (int x = -2; x <= 2; x++)
        {
            int2 q = clamp(index + int2(x, y) * step, int2(0, 0), dims - 1);
            float d;
            float3 p = DepthWorld(min(HalfToFull(uint2(q)), depthLast), size, bottomUp, d);
            if (d < 0.0)
                continue;
            float4 qHistory = odd ? AOHistory1[q] : AOHistory0[q];
            if ((qHistory.w > 0.5) != centreRoom)
                continue;
            float w = AtrousWeights[abs(x)] * AtrousWeights[abs(y)] * exp(-abs(dot(normal, p - world)) / tolerance);
            float a;
            float3 g;
            float4 dv;
            uint2 qd = uint2(q + toRight);
            if (source == 0u)
            {
                a = qHistory.x;
                g = (odd ? GIHistory1[q] : GIHistory0[q]).rgb;
                dv = odd ? GIHistory1[qd] : GIHistory0[qd];
            }
            else if (source == 1u)
            {
                a = AOOut[q];
                g = GIOut[q].rgb;
                dv = GIOut[qd];
            }
            else
            {
                a = AORaw[q];
                g = GIRaw[q].rgb;
                dv = GIRaw[qd];
            }
            sum += a * w;
            giSum += g * w;
            dirSum += dv * w;
            weight += w;
        }
    }
    uint2 centreDir = uint2(index + toRight);
    if (weight > 1e-5)
    {
        ao = sum / weight;
        gi = giSum / weight;
        dir = dirSum / weight;
    }
    else if (source == 0u)
    {
        ao = centreHistory.x;
        gi = (odd ? GIHistory1[index] : GIHistory0[index]).rgb;
        dir = odd ? GIHistory1[centreDir] : GIHistory0[centreDir];
    }
    else if (source == 1u)
    {
        ao = AOOut[index];
        gi = GIOut[index].rgb;
        dir = GIOut[centreDir];
    }
    else
    {
        ao = AORaw[index];
        gi = GIRaw[index].rgb;
        dir = GIRaw[centreDir];
    }
    return true;
}

[shader("raygeneration")]
void AOBlurRayGen()
{
    int2 index = int2(DispatchRaysIndex().xy);
    uint2 right = uint2(index + int2(DispatchRaysDimensions().x, 0));
    float ao, roomState, frames;
    float3 gi;
    float4 dir;
    if (!AtrousFilter(index, 1, 0u, ao, gi, dir, roomState, frames))
    {
        AOOut[index] = 1.0;
        GIOut[index] = float4(0.0, 0.0, 0.0, 0.0);
        GIOut[right] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }
    AOOut[index] = ao;
    GIOut[index] = float4(gi, 1.0);
    GIOut[right] = dir;
}

[shader("raygeneration")]
void AOFilter2RayGen()
{
    int2 index = int2(DispatchRaysIndex().xy);
    uint2 right = uint2(index + int2(DispatchRaysDimensions().x, 0));
    float ao, roomState, frames;
    float3 gi;
    float4 dir;
    if (!AtrousFilter(index, 2, 1u, ao, gi, dir, roomState, frames))
    {
        AORaw[index] = 1.0;
        GIRaw[index] = float4(0.0, 0.0, 0.0, 0.0);
        GIRaw[right] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }
    AORaw[index] = frames >= 12.0 ? AOOut[index] : ao;
    GIRaw[index] = float4(gi, 1.0);
    GIRaw[right] = dir;
}

[shader("raygeneration")]
void AOFilter4RayGen()
{
    int2 index = int2(DispatchRaysIndex().xy);
    uint2 right = uint2(index + int2(DispatchRaysDimensions().x, 0));
    float ao, roomState, frames;
    float3 gi;
    float4 dir;
    if (!AtrousFilter(index, 4, 2u, ao, gi, dir, roomState, frames))
    {
        AOOut[index] = 1.0;
        RoomAO[index] = float2(1.0, 1.0);
        GIOut[index] = float4(0.0, 0.0, 0.0, 0.0);
        GIOut[right] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }
    // 0.10.39: sparse light (AOTemporalRayGen's measure, in the history's w): the indirect light also over a reach of 8
    // texels, blended in by it (the blotches a night room's few rays leave are wider than the three passes reach)
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float sparse = saturate((odd ? GIHistory1[index] : GIHistory0[index]).w);
    // 0.10.42: and where the history is young (a surface just uncovered: a character moved off it, the camera turned; one
    // frame of two rays a texel), until its frames add up: 1 frame all of the wide reach, 5 none (ReBLUR's history fix)
    float wide = max(sparse, saturate((5.0 - frames) / 4.0));
    if (wide > 0.01)
    {
        float ao8, room8, frames8;
        float3 gi8;
        float4 dir8;
        if (AtrousFilter(index, 8, 2u, ao8, gi8, dir8, room8, frames8))
        {
            gi = lerp(gi, gi8, wide);
            dir = lerp(dir, dir8, wide);
        }
    }
    // 0.10.47: the filter as wide as the indirect light is smooth here (Mehta, Wang, Ramamoorthi, Durand 2013, "Axis-Aligned
    // Filtering for Interactive Physically-Based Diffuse Indirect Lighting", from the frequency analysis of light transport,
    // Durand et al. 2005): diffuse indirect light changes over about the distance to the nearest geometry it comes from.
    // Where the occlusion is near 1 nothing is within its radius (0.35 m), so the light changes over no less than that: the
    // filter may reach a quarter of it. The three passes reach 14 texels; where that quarter spans more (open walls and floors
    // near the camera), a pass of 12 texels' step (30 in all, its taps 12 apart over the second pass's 6 each way: no gaps).
    // The room's texels (a character's light turns with its normal); a corner, a contact, a far wall keep the three passes
    if (roomState > 0.5)
    {
        float d0;
        uint2 texel0, depthDims0;
        HalfTexelWorld(uint2(index), d0, texel0, depthDims0);
        float open = smoothstep(0.85, 0.98, ao);
        if (open > 0.01 && d0 > 0.0)
        {
            bool bottomUp = ShadowParams.x > 0.5;
            float2 size = float2(depthDims0);
            float3 da = normalize(FromDepth(DepthNdc(texel0, size, bottomUp), 0.5) - CameraPos.xyz);
            float3 db = normalize(FromDepth(DepthNdc(min(texel0 + uint2(0u, HalfScale()), depthDims0 - 1u), size, bottomUp), 0.5) - CameraPos.xyz);
            float texelWorld = d0 * max(length(cross(da, db)), 1e-6);
            float reach = 0.25 * AOParams.x * open / max(texelWorld, 1e-5); // texels the light may be spread over
            float wider = saturate((reach - 14.0) / 16.0);
            if (wider > 0.01)
            {
                float ao12, room12, frames12;
                float3 gi12;
                float4 dir12;
                if (AtrousFilter(index, 12, 2u, ao12, gi12, dir12, room12, frames12))
                {
                    gi = lerp(gi, gi12, wider);
                    dir = lerp(dir, dir12, wider);
                }
            }
        }
    }
    // 0.10.63: a character seen close: its indirect light over about a centimetre too (as the lights after the first four,
    // 0.10.60). The three passes reach 14 texels: at 0.25 m some two millimetres of skin, and a grain stayed on the chest
    // near the straps and the breast's outline (renders\20261102_124557). Its depth plane keeps an arm and the body apart
    else if (roomState >= 0.0)
    {
        float d0;
        uint2 texel0, depthDims0;
        HalfTexelWorld(uint2(index), d0, texel0, depthDims0);
        if (d0 > 0.0)
        {
            bool bottomUp = ShadowParams.x > 0.5;
            float2 size = float2(depthDims0);
            float3 da = normalize(FromDepth(DepthNdc(texel0, size, bottomUp), 0.5) - CameraPos.xyz);
            float3 db = normalize(FromDepth(DepthNdc(min(texel0 + uint2(0u, HalfScale()), depthDims0 - 1u), size, bottomUp), 0.5) - CameraPos.xyz);
            float texelWorld = d0 * max(length(cross(da, db)), 1e-6);
            float wider = saturate((0.01 / max(texelWorld, 1e-5) - 14.0) / 16.0);
            if (wider > 0.01)
            {
                float ao12, room12, frames12;
                float3 gi12;
                float4 dir12;
                if (AtrousFilter(index, 12, 2u, ao12, gi12, dir12, room12, frames12))
                {
                    gi = lerp(gi, gi12, wider);
                    dir = lerp(dir, dir12, wider);
                }
            }
        }
    }
    float blurred = frames >= 6.0 ? AORaw[index] : ao;
    AOOut[index] = blurred;
    GIOut[index] = float4(gi, 1.0);
    GIOut[right] = dir;
    RoomAO[index] = roomState > 0.5 ? float2(blurred, saturate(roomState - 1.0)) : float2(1.0, 1.0);
    // 0.7.2: the room's average indirect light on screen (summed per wave, one atomic per wave)
    if (GIParams.x > 0.5)
    {
        bool roomTexel = roomState > 0.5;
        // rounded up or down at random, in proportion: the mean over the texels is kept however small each is. Rounded to the
        // nearest, all light below 1/128 was counted as none: a moonlit scene's average was 0, and so was the light a ray
        // brings back from a character there
        float countRound = float(HashTexel(index + uint2(uint(AOParams.w) * 7u, 31u)) & 0xFFFFu) / 65536.0;
        uint3 q = roomTexel ? uint3(min(max(gi, 0.0), 16.0) * 64.0 + countRound) : uint3(0u, 0u, 0u);
        uint3 waveSum = uint3(WaveActiveSum(q.x), WaveActiveSum(q.y), WaveActiveSum(q.z));
        uint waveTexels = WaveActiveCountBits(roomTexel);
        if (WaveIsFirstLane() && waveTexels > 0u)
        {
            Counters.InterlockedAdd(16u, waveSum.x);
            Counters.InterlockedAdd(20u, waveSum.y);
            Counters.InterlockedAdd(24u, waveSum.z);
            Counters.InterlockedAdd(28u, waveTexels);
        }
        // 2026-11-12: the characters' too (the other texels with a surface): the light that falls on them, for the white balance
        // (the room's average took a warm wooden room's bounce for the light of a girl by a daylit window: pushed blue)
        uint3 qc = roomTexel ? uint3(0u, 0u, 0u) : uint3(min(max(gi, 0.0), 16.0) * 64.0 + countRound);
        uint3 waveChara = uint3(WaveActiveSum(qc.x), WaveActiveSum(qc.y), WaveActiveSum(qc.z));
        uint charaTexels = WaveActiveCountBits(!roomTexel);
        if (WaveIsFirstLane() && charaTexels > 0u)
        {
            Counters.InterlockedAdd(128u, waveChara.x);
            Counters.InterlockedAdd(132u, waveChara.y);
            Counters.InterlockedAdd(136u, waveChara.z);
            Counters.InterlockedAdd(140u, charaTexels);
        }
    }
}

// ---- badge: a crystal pyramid, 2x2 supersampled, transparent around it with a soft glow

// must match the pyramid built in CreateStatic (RTBridge.cpp): a regular tetrahedron in a sphere of this radius
static const float PyramidRadius = 0.95;

[shader("raygeneration")]
void BadgeRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    float2 size = float2(DispatchRaysDimensions().xy);
    // a long lens from far away, close to orthographic: 0.3.0's 46 degrees from 3.4 units made the near corners ~30 %
    // larger than the far ones and the pyramid looked lopsided; same framing (1.43 units half-height at the pyramid)
    const float tanHalfFov = 0.159;
    float3 origin = BadgeCenter.xyz + float3(0.0, 0.0, -9.0);

    float3 colourSum = float3(0.0, 0.0, 0.0);
    float alphaSum = 0.0;
    [unroll]
    for (uint s = 0; s < 4; s++)
    {
        float2 jitter = float2(float(s & 1u), float(s >> 1)) * 0.5 + 0.25;
        float2 ndc = (float2(index) + jitter) / size * 2.0 - 1.0;
        ndc.y = -ndc.y;

        RayDesc ray;
        ray.Origin = origin;
        ray.Direction = normalize(float3(ndc * tanHalfFov, 1.0));
        ray.TMin = 0.001;
        ray.TMax = 20.0;
        Payload payload = NewPayload(-1.0);
        TraceRay(Scene, RAY_FLAG_NONE, MaskBadge, 0, 0, MissPrimary, ray, payload);

        float3 colour;
        float alpha;
        if (payload.T >= 0.0)
        {
            colour = UnpackColor(payload.Instance);
            alpha = 1.0;
        }
        else
        {
            // soft cyan-violet halo behind the pyramid
            float r = length(ndc);
            alpha = 0.40 * exp(-r * r * 2.6);
            colour = lerp(float3(0.40, 0.85, 1.00), float3(0.58, 0.40, 1.00), saturate(r * 1.3));
        }
        colourSum += colour * alpha;
        alphaSum += alpha;
    }
    float alphaOut = alphaSum * 0.25;
    float3 colourOut = alphaSum > 1e-5 ? colourSum / alphaSum : float3(0.0, 0.0, 0.0);
    Badge[index] = float4(ToLinear(colourOut), alphaOut);
}

[shader("closesthit")]
void BadgeHit(inout Payload payload, in BuiltInTriangleIntersectionAttributes attributes)
{
    // face normals of the tetrahedron by primitive (see CreateStatic): the base, then the face opposite each base
    // corner; for a regular tetrahedron a face's normal is minus the direction of the corner it does not touch
    static const float3 Normals[4] = {
        float3(0.0, -1.0, 0.0),
        float3(0.0, 0.3333333, -0.9428090),
        float3(0.8164966, 0.3333333, 0.4714045),
        float3(-0.8164966, 0.3333333, 0.4714045),
    };
    uint primitive = min(PrimitiveIndex(), 3u);
    float3 n = normalize(mul(ObjectToWorld3x4(), float4(Normals[primitive], 0.0)));
    float3 v = -WorldRayDirection();
    if (dot(n, v) < 0.0)
        n = -n;
    float3 key = normalize(float3(-0.45, 0.60, -0.65)); // front, upper left: lights the faces the viewer sees
    float3 rim = normalize(float3(0.60, 0.50, 0.60));   // behind, upper right: highlights near the silhouette

    // every face is one triangle: its barycentrics give the distance to its edges
    float3 bary = float3(1.0 - attributes.barycentrics.x - attributes.barycentrics.y, attributes.barycentrics);
    float glow = 1.0 - smoothstep(0.0, 0.05, min(bary.x, min(bary.y, bary.z)));

    // crystal: violet at the base, cyan towards the apex (in the pyramid's own space, so the gradient tumbles with it);
    // front key light, a highlight from behind near the silhouette, a reflected sky, a grazing rim, a glowing outline,
    // and a soft shoulder instead of clipping
    float3 p = ObjectRayOrigin() + ObjectRayDirection() * RayTCurrent();
    float heightT = saturate((p.y / PyramidRadius + 0.3333) / 1.3333);
    float3 baseColour = lerp(float3(0.55, 0.40, 1.00), float3(0.30, 0.86, 1.00), heightT);
    float3 reflected = reflect(-v, n);
    float3 sky = lerp(float3(0.16, 0.18, 0.34), float3(0.80, 0.94, 1.00), saturate(reflected.y * 0.6 + 0.45));
    float diffuse = 0.45 + 0.55 * saturate(dot(n, key));
    float specular = pow(saturate(dot(n, normalize(rim + v))), 60.0) * 0.5 + pow(saturate(dot(n, normalize(key + v))), 120.0) * 0.25;
    float fresnel = pow(1.0 - saturate(dot(n, v)), 4.0);
    float shimmer = 0.06 * sin(CameraPos.w * 1.7 + p.y * 6.0);
    float3 colour = baseColour * (diffuse + shimmer) + sky * (0.25 + 0.6 * fresnel) + specular + glow * float3(0.75, 0.95, 1.00) * 0.9;
    colour = 1.0 - exp(-colour * 1.4);

    payload.T = RayTCurrent();
    payload.Instance = PackColor(colour);
    payload.Bary = attributes.barycentrics;
}

// ---- 0.9.1: ray-traced reflections. Half the depth's size, the room's surfaces only (the characters keep their own
// shading). Each texel: the surface the camera sees there (a camera ray to the depth's point: its material, its triangle's
// normal), one ray about a microfacet normal drawn from GGX for its roughness, what that ray sees lit as the bounces see the
// world (the lights with one shadow ray, last frame's indirect light where it was on screen, the glow), the sky where it
// leaves. Then averaged over a few frames (fewer the smoother: a mirror must not lag) and filtered as rough as the surface.

float RoughnessOf(float smoothness)
{
    float r = 1.0 - smoothness;
    return max(r * r, 0.002);
}

// where a point was in the last traced frame's half-size textures (-1: off screen or no history)
int2 PreviousTexel(float3 position, uint2 dims)
{
    if (PrevCameraPos.w < 0.5)
        return int2(-1, -1);
    float4 p = float4(position, 1.0);
    float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
    if (clip.w <= 1e-4)
        return int2(-1, -1);
    float2 ndc = clip.xy / clip.w;
    bool bottomUp = ShadowParams.x > 0.5;
    float2 uv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
    int2 texel = int2(floor(uv * float2(dims)));
    if (any(texel < int2(0, 0)) || any(texel >= int2(dims)))
        return int2(-1, -1);
    return texel;
}

// stage 2 (the skin line): a character's smoothness at a depth texel, its surface len metres from the camera: the skin's own
// where last frame's pre-pass drew skin at about that distance (a character moving past leaves its pixels with it), else 0.
// On a camera cut no distance matches for that one frame and the whole picture takes the materials' smoothness: meant. The
// distance is a half float (about 1.6 cm steps beyond 20 m), inside the 1 cm + 1 % check
float CharacterSmoothnessAt(uint2 texel, uint2 depthDims, float len)
{
    uint width, height;
    CharacterSmoothness.GetDimensions(width, height);
    if (width == 0u || height == 0u || depthDims.x == 0u || depthDims.y == 0u)
        return 0.0;
    uint2 at = min(uint2((float2(texel) + 0.5) * float2(width, height) / float2(depthDims)), uint2(width - 1u, height - 1u));
    float2 v = CharacterSmoothness.Load(int3(at, 0)).xy;
    return v.y > 0.0 && abs(v.y - len) < 0.01 + 0.01 * len && all(isfinite(v)) ? saturate(v.x) : 0.0;
}

// 2026-11-12: the tissue there as the pre-pass found it (x the lips' or the vulva's cleft skin, y mucosa; 0 0: skin), with the same
// distance check
float2 CharacterTissueAt(uint2 texel, uint2 depthDims, float len)
{
    uint width, height;
    CharacterSmoothness.GetDimensions(width, height);
    if (width == 0u || height == 0u || depthDims.x == 0u || depthDims.y == 0u)
        return float2(0.0, 0.0);
    uint2 at = min(uint2((float2(texel) + 0.5) * float2(width, height) / float2(depthDims)), uint2(width - 1u, height - 1u));
    float4 v = CharacterSmoothness.Load(int3(at, 0));
    return v.y > 0.0 && abs(v.y - len) < 0.01 + 0.01 * len && all(isfinite(v)) ? saturate(v.zw) : float2(0.0, 0.0);
}

// the depth texel a half-size texel stands for, its world position and distance from the camera (< 0: nothing there)
float3 HalfTexelWorld(uint2 index, out float distance, out uint2 texel, out uint2 depthDims)
{
    uint depthWidth, depthHeight;
    SceneDepth.GetDimensions(depthWidth, depthHeight);
    depthDims = uint2(depthWidth, depthHeight);
    texel = min(HalfToFull(index), depthDims - 1u);
    return DepthWorld(texel, float2(depthDims), ShadowParams.x > 0.5, distance);
}

// ---- 0.10.13: the air's light. The light the haze and dust in the air scatter towards the camera along each view ray,
// and how much of what lies behind gets through. Marched in 8 steps (jittered per pixel and frame) to the surface or 150 m;
// at each step the sun's light reaches it only where a shadow ray says so (shafts through windows, trees and pillars by
// the scene's geometry, not a screen-space blur from the sun), one of the lamps besides (picked per step), and the open sky
// all round where the point is not inside the building (an indoor map's footprint under its roof). Henyey-Greenstein phase
// (forward scattering: the glow round the sun, the shafts brightest looking towards it). History by the surface's place in
// the last frame (as the reflections'), 1/8 new each frame
float FogPhase(float cosTheta, float g)
{
    float g2 = g * g;
    return (1.0 - g2) / (12.566371 * pow(max(1.0 + g2 - 2.0 * g * cosTheta, 1e-4), 1.5));
}

// 0.10.41: about what lamp i scatters into the view ray from the camera (direction view, length len), as luminance: its
// intensity (the light at the ray's point nearest it x that distance squared) x the angle the ray subtends seen from it /
// its distance from the ray (the integral of I / (h^2 + s^2) along the ray). 0 where it reaches no part of the ray
float LampAlongRay(uint i, float3 view, float len)
{
    float3 lampAt = Lights[i * 4u].xyz;
    float delta = dot(lampAt - CameraPos.xyz, view);
    float hRay = max(length(lampAt - (CameraPos.xyz + view * delta)), 0.01);
    float3 nearest = CameraPos.xyz + view * clamp(delta, 0.0, len);
    float3 toLight;
    float lightDistance;
    float3 c = RoomLight(i, nearest, normalize(lampAt - nearest), toLight, lightDistance);
    float angle = atan2(len - delta, hRay) - atan2(-delta, hRay);
    return dot(c, LumaWeights) * (lightDistance * lightDistance + 0.0025) * max(angle, 0.0) / hRay;
}

[shader("raygeneration")]
void FogRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float distance;
    uint2 texel, depthDims;
    float3 world = HalfTexelWorld(index, distance, texel, depthDims);
    float3 view;
    float len;
    if (distance > 0.0)
    {
        float3 d = world - CameraPos.xyz;
        len = length(d);
        view = d / max(len, 1e-4);
    }
    else
    {
        float3 along = FromDepth(DepthNdc(texel, float2(depthDims), ShadowParams.x > 0.5), 0.5);
        view = normalize(along - CameraPos.xyz);
        len = 150.0;
        world = CameraPos.xyz + view * 1000.0;
    }
    len = min(len, 150.0);
    float4 raw = float4(0.0, 0.0, 0.0, 1.0);
    uint lights = min(uint(RoomParams.x + 0.5), 16u);
    if (FogParams.x > 0.5 && Unified.x > 0.5 && all(isfinite(view)) && len > 0.01)
    {
        // 2026-11-12 (generality review): the air's sun is the scene's sun - the directional light that shines from where the
        // sky's sun stands (RTB_SetSkySun: RoomAmbient[2].w != 0 when the scene has one) - wherever it sits in the list; none,
        // no sunbeams. Light 0 (until now) was the studio's character light: the whole air lit white in front of the camera
        uint sunIndex = 0xFFFFFFFFu;
        if (RoomAmbient[2].w != 0.0)
        {
            float3 skySun = CloudSunToward();
            for (uint s = 0u; s < lights && sunIndex == 0xFFFFFFFFu; s++)
            {
                float4 as = Lights[s * 4u];
                if (as.w < 1.5 && dot(normalize(as.xyz), skySun) > 0.996)
                    sunIndex = s;
            }
        }
        float4 a0 = sunIndex != 0xFFFFFFFFu ? Lights[sunIndex * 4u] : float4(0.0, 1.0, 0.0, 1.0);
        float3 sunColor = sunIndex != 0xFFFFFFFFu ? Lights[sunIndex * 4u + 1u].rgb : float3(0.0, 0.0, 0.0);
        bool sun = sunIndex != 0xFFFFFFFFu && max(sunColor.r, max(sunColor.g, sunColor.b)) > 0.0;
        float3 toSun = normalize(a0.xyz);
        float sunPhase = FogPhase(dot(view, toSun), FogParams.w);
        // the open sky's light all round (isotropic: what the phase averages to over the sky)
        float3 skyAll = 0.5 * (SkyRadiance(float3(0.0, 1.0, 0.0)) + SkyRadiance(normalize(float3(0.7071, 0.05, 0.7071))));
        // 2026-11-12: every point and spot light of the list, light 0 too (it is not always the sun: the studio's own lamps)
        uint lamps = min(lights, 16u);
        // 0.10.18: 4 steps (8 before): each takes a shadow ray towards the sun and one to a lamp, through the canopies in
        // the forest (12 - 15 ms there); the jitter and the history (1/8 a frame) make up 32 steps over the frames
        const uint steps = 4u;
        uint h = HashTexel(index ^ uint2(HashTexel(uint2(uint(AOParams.w), 91u)), 0x5BD1E995u));
        // 0.10.26: the steps' offset from a sequence over the frames (the golden ratio) from the texel's own start: eight
        // frames spread the steps evenly along the ray. A new random offset each frame (0.10.13 - 0.10.25) clumped them, and
        // a sunbeam's edge through a window stayed as snow
        float jitter = frac(float(HashTexel(index ^ uint2(0x5BD1E995u, 0x27D4EB2Fu)) & 0xFFFFu) / 65536.0 +
                            0.618034 * float(uint(AOParams.w) & 1023u));
        float dt = len / float(steps);
        // 2026-12-13: the sky's light reaches a point of the air only through the directions it sees the sky in: one direction a
        // step over the upper hemisphere (even in solid angle), stratified by the golden ratios and turned every frame, the
        // history averaging them. The open air sees all of it (the sky's light as before); a closed room none. Before, every
        // step took the whole sky: the love hotel's closed room glowed with a sky it does not see, a white veil 8 stops over
        // its lamp-lit dark (against the rule that light arrives by the geometry alone)
        bool skySeen = FogParams.x < 1.5;
        // 2026-12-15: a studio scene without a sky of its own: its ambient colours are a fill its author set, not a sky dome over
        // the air. A camera standing outside a room's one-sided wall looked through 'open air' under them at the room's range:
        // the love hotel's room behind a white veil once the eye had adapted to its dark
        bool skyNone = FogParams.x > 2.5;
        float frameTurn = float(uint(AOParams.w) & 1023u);
        float skyU = frac(float(HashTexel(index ^ uint2(0x2C1B3C6Du, 0x297A2D39u)) & 0xFFFFu) / 65536.0 + 0.7548777 * frameTurn);
        float skyW = frac(float(HashTexel(index ^ uint2(0x165667B1u, 0x9E3779B9u)) & 0xFFFFu) / 65536.0 + 0.5698403 * frameTurn);
        const uint skyBlockers = MaskSeen & ~MaskRoomLit;
        float3 inscatter = float3(0.0, 0.0, 0.0);
        float transmit = 1.0;
        [loop]
        for (uint k = 0u; k < steps; k++)
        {
            float3 x = CameraPos.xyz + view * ((float(k) + jitter) * dt);
            // an indoor map is a building throughout (its outside is the void, no open sky: the camera in the corridor
            // outside the minshuku room's footprint got the sky's light scattered there, a grey veil over the room)
            bool inside = IndoorCap.z > 0.5;
            float sigma = inside ? FogParams.z : FogParams.y;
            if (sigma <= 0.0)
                continue;
            float3 source = float3(0.0, 0.0, 0.0);
            if (skyNone)
                source = float3(0.0, 0.0, 0.0);
            else if (!inside && !skySeen)
                source = skyAll;
            else if (!inside)
            {
                float az = 6.2831853 * frac(skyU + 0.618034 * float(k));
                float cz = frac(skyW + 0.381966 * float(k)); // cos of the zenith angle, even: even in solid angle
                float sz = sqrt(max(1.0 - cz * cz, 0.0));
                float3 skyDir = float3(cos(az) * sz, cz, sin(az) * sz);
                source = skyAll * Transmittance(x, skyDir, 0.01, 1e4, skyBlockers);
            }
            if (sun)
                source += sunColor * sunPhase * Transmittance(x, toSun, 0.01, 1e4, LightBlockers(sunIndex)) * CloudLight(x, toSun); // 0.10.16
            float segment = exp(-sigma * dt);
            inscatter += transmit * (1.0 - segment) * source;
            transmit *= segment;
        }
        // 0.10.41: the lamps by equiangular sampling (Kulla & Fajardo 2012, "Importance Sampling Techniques for Path Tracing in
        // Participating Media"). A lamp's light in the air grows as 1 / the distance squared towards it: its glow lies in the
        // short stretch of the view ray that passes it. 0.10.13 - 0.10.40 took a lamp at each of the four even steps (up to
        // 150 m long): they almost never fell in that stretch and a lamp at night had no glow in the air. Now one lamp a
        // texel, picked by what it scatters along the whole ray (its intensity x the angle the ray subtends seen from it /
        // its distance from the ray; a quarter of the picks even among the lamps, so a spot whose cone misses the ray's
        // closest point still gets picked), one point on the ray drawn evenly in that angle (dense where the lamp is near:
        // the 1 / distance squared cancels), its shadow ray. One shadow ray for the lamps instead of four
        float sigmaLamps = IndoorCap.z > 0.5 ? FogParams.z : FogParams.y;
        if (lamps > 0u && sigmaLamps > 0.0)
        {
            float total = 0.0, reaching = 0.0;
            [loop]
            for (uint i = 0u; i < lamps; i++)
            {
                if (Lights[i * 4u].w < 1.5)
                    continue; // a directional light: no place in the air
                reaching += 1.0;
                total += LampAlongRay(i, view, len);
            }
            if (reaching > 0.5)
            {
                float xi = float(HashTexel(uint2(h, 0x3A9Fu)) & 0xFFFFu) / 65536.0;
                bool byShare = total > 1e-8 && xi >= EvenPick;
                float u = byShare ? (xi - EvenPick) / (1.0 - EvenPick) : xi / EvenPick;
                float pick = byShare ? u * total : u * reaching, running = 0.0, chosenShare = 0.0;
                uint chosen = 0xFFFFFFFFu;
                [loop]
                for (uint j = 0u; j < lamps; j++)
                {
                    if (Lights[j * 4u].w < 1.5)
                        continue;
                    float share = LampAlongRay(j, view, len);
                    chosen = j;
                    chosenShare = share;
                    running += byShare ? share : 1.0;
                    if (pick <= running)
                        break;
                }
                float chance = (total > 1e-8 ? (1.0 - EvenPick) * chosenShare / total : 0.0) + (total > 1e-8 ? EvenPick : 1.0) / reaching;
                if (chosen != 0xFFFFFFFFu && chance > 1e-6)
                {
                    float3 lampAt = Lights[chosen * 4u].xyz;
                    float delta = dot(lampAt - CameraPos.xyz, view);
                    float hRay = max(length(lampAt - (CameraPos.xyz + view * delta)), 0.01);
                    float thetaA = atan2(-delta, hRay), thetaB = atan2(len - delta, hRay);
                    float v = frac(float(HashTexel(uint2(h, 0x5E11u)) & 0xFFFFu) / 65536.0 + 0.618034 * float(uint(AOParams.w) & 1023u));
                    float s = hRay * tan(lerp(thetaA, thetaB, v));
                    float t = clamp(delta + s, 0.0, len);
                    float pdf = hRay / (max(thetaB - thetaA, 1e-6) * (hRay * hRay + s * s));
                    float3 x = CameraPos.xyz + view * t;
                    float3 toLight;
                    float lightDistance;
                    float3 c = RoomLight(chosen, x, normalize(lampAt - x), toLight, lightDistance);
                    if (max(c.r, max(c.g, c.b)) > 0.0)
                    {
                        c *= FogPhase(dot(view, toLight), FogParams.w) *
                             Transmittance(x, toLight, 0.01, LightReach(chosen, lightDistance), LightBlockers(chosen));
                        inscatter += sigmaLamps * exp(-sigmaLamps * t) * c / (pdf * chance);
                    }
                }
            }
        }
        raw = all(isfinite(inscatter)) ? float4(min(inscatter, Unified.z), transmit) : float4(0.0, 0.0, 0.0, 1.0);
    }
    float4 result = raw;
    int2 previous = PreviousTexel(world, dims);
    if (previous.x >= 0 && (distance <= 0.0 || HistoryFrames(world, dims) > 0.5))
    {
        float4 prev = odd ? FogHistory0[previous] : FogHistory1[previous];
        HistoryTaps taps;
        if (HistoryBetween() && distance > 0.0 && FindHistory(world, dims, -1.0, taps))
        {
            if (odd)
                prev = BlendHistory(FogHistory0, taps, int2(0, 0), false);
            else
                prev = BlendHistory(FogHistory1, taps, int2(0, 0), false);
        }
        if (all(isfinite(prev)))
            result = lerp(float4(prev.rgb * HistoryScale(), prev.a), raw, 0.125);
    }
    if (odd)
        FogHistory1[index] = result;
    else
        FogHistory0[index] = result;
    // 0.10.26: FogFilterRayGen writes FogOut (filtered)
}

// 0.9.4: where a view ray meets one of the water surfaces before maxT (they are not in the depth: drawn after it, see-through),
// -1 when it meets none
float WaterHitWhich(float3 origin, float3 direction, float maxT, out uint which);

float WaterHit(float3 origin, float3 direction, float maxT)
{
    uint which;
    return WaterHitWhich(origin, direction, maxT, which);
}

// 2026-12-13 (the look line: all the water had gone backwards - the sea, the pool and the brook frosted, no clear mirror image,
// noisy): Cox and Munk's slope variance is the whole sea's, every wavelength's. Only the waves shorter than what one pixel covers
// are roughness; longer ones are the waves one sees. Slope spectrum about even per octave, from the wind's peak k0 = g / U^2
// (a short water - a pool, a brook - lets no long wave grow: k0 at least 2 pi / (0.1 x its short side), the variance cut by the
// octaves it loses) to capillaries at k1 = 1500 rad/m; the pixel's footprint w (along the view stretched by the grazing angle,
// geometric mean with across) unresolves those above pi / w. RoomWater does the same by its derivatives
// the water's slope spectrum: the wind's peak k0 (a short water lets no long wave grow) and the slope variance of all its waves
float WaterSpectrum(uint which, out float k0)
{
    float wind = max(WaterParams.z, 0.25);
    float4 r = WaterRects[min(which, 3u)];
    float fetch = max(min(r.z - r.x, r.w - r.y), 0.5);
    const float k1 = 1500.0;
    float kOpen = 9.81 / (wind * wind);
    k0 = min(max(kOpen, 6.2831853 / (0.1 * fetch)), k1 * 0.5);
    return (0.003 + 0.00512 * wind) * saturate(log(k1 / k0) / log(k1 / kOpen));
}

// the waves one pixel cannot show: pi / its footprint and up
float WaterFootprintK(float distance, float3 view, float texelAngle)
{
    float w = distance * texelAngle / sqrt(max(abs(view.y), 0.02));
    return 3.14159265 / max(w, 1e-5);
}

float WaterAlphaAt(float distance, float3 view, float texelAngle, uint which)
{
    if (!(WaterParams.z > 0.0))
        return RoughnessOf(WaterParams.y);
    const float k1 = 1500.0;
    float k0;
    float sigma2 = WaterSpectrum(which, k0);
    float kw = WaterFootprintK(distance, view, texelAngle);
    float unresolved = saturate(log(k1 / kw) / log(k1 / k0));
    return max(sqrt(unresolved * sigma2), 0.015);
}

// 2026-12-13 (the look line's second step: the waves real, not the mirror's bias accepted): the waves one sees, the
// same twelve here and in RoomWater. Log-spaced from the peak k0 to 1500 rad/m, each carrying an even share of the slope variance
// (Cox and Munk's, the spectrum's even per octave), about the wind's direction (within 70 degrees), each at its own gravity-capillary
// speed. Those above what the pixel shows fade out: their share is the pixel's roughness (WaterAlphaAt). Returns dh/dx, dh/dz
float2 WaterWaveSlope(float2 xz, float k0, float sigma2, float kw, out float2 coarse)
{
    const float k1 = 1500.0;
    const int count = 12;
    float span = log(k1 / k0);
    float step = span / count;
    float share = sqrt(2.0 * sigma2 * step / max(span, 1e-4)); // each wave's slope amplitude (its variance a half of it squared)
    float2 wind = WaterWave.yz;
    float2 slope = float2(0.0, 0.0);
    coarse = float2(0.0, 0.0);
    [loop]
    for (int i = 0; i < count; i++)
    {
        float lk = log(k0) + (i + 0.5) * step;
        float keep = saturate((log(kw) - lk) / step + 0.5);
        float keepCoarse = saturate((log(kw * 0.125) - lk) / step + 0.5); // 16 pixels a wave and longer
        if (keep <= 0.0)
            break;
        float k = exp(lk);
        float turn = (frac(i * 0.6180340) - 0.5) * 2.443461; // +-70 degrees
        float s, c;
        sincos(turn, s, c);
        float2 d = float2(wind.x * c - wind.y * s, wind.x * s + wind.y * c);
        float omega = sqrt(9.81 * k + 7.28e-5 * k * k * k);
        float phase = k * dot(d, xz) - omega * WaterWave.x + i * 2.3999632;
        slope += d * (share * keep * cos(phase));
        coarse += d * (share * keepCoarse * cos(phase));
    }
    return slope;
}

float WaterHitWhich(float3 origin, float3 direction, float maxT, out uint which)
{
    float best = -1.0;
    which = 0u;
    uint count = min(uint(WaterParams.x + 0.5), 4u);
    for (uint i = 0; i < count; i++)
    {
        if (abs(direction.y) < 1e-5)
            continue;
        float t = (WaterHeights[i] - origin.y) / direction.y;
        if (t <= 0.0 || t >= maxT || (best > 0.0 && t >= best))
            continue;
        float3 p = origin + direction * t;
        float4 r = WaterRects[i];
        if (p.x < r.x || p.x > r.z || p.z < r.y || p.z > r.w)
            continue;
        best = t;
        which = i;
    }
    return best;
}

// 0.9.4 (from 0.9.1's reflection rays): the light a surface at `hit` with normal n mirrors towards the camera: one ray about
// a microfacet normal drawn for its roughness (GGX), lit where it lands by the lights (one shadow ray) and by the light
// around (probes, else last frame's indirect light), or the sky where it leaves
// 0.10.21: a GGX microfacet normal from the normals the view can see (Heitz 2018, "Sampling the GGX Distribution of
// Visible Normals"): ve the view in the tangent frame (away from the surface). Sampling the whole distribution (0.9.1 -
// 0.10.20) sent part of the rays at grazing views into the surface (then taken as a mirror) and wasted them
float3 SampleGgxVisibleNormal(float3 ve, float alpha, float u1, float u2)
{
    float3 vh = normalize(float3(alpha * ve.x, alpha * ve.y, max(ve.z, 1e-4)));
    float lensq = vh.x * vh.x + vh.y * vh.y;
    float3 t1 = lensq > 1e-8 ? float3(-vh.y, vh.x, 0.0) * rsqrt(lensq) : float3(1.0, 0.0, 0.0);
    float3 t2 = cross(vh, t1);
    float r = sqrt(u1);
    float phi = 6.2831853 * u2;
    float p1 = r * cos(phi);
    float p2 = r * sin(phi);
    float s = 0.5 * (1.0 + vh.z);
    p2 = (1.0 - s) * sqrt(saturate(1.0 - p1 * p1)) + s * p2;
    float3 nh = p1 * t1 + p2 * t2 + sqrt(saturate(1.0 - p1 * p1 - p2 * p2)) * vh;
    return normalize(float3(alpha * nh.x, alpha * nh.y, max(nh.z, 1e-4)));
}

// 0.10.25: hitT how far the ray went (1000 m when it left: the sky)
float3 MirroredLight(float3 hit, float3 n, float3 view, float alpha, uint h, float len, out float hitT)
{
    float u1 = float(h & 0xFFFFu) / 65536.0, u2 = float(h >> 16) / 65536.0;
    float3 t = normalize(abs(n.y) < 0.99 ? cross(n, float3(0.0, 1.0, 0.0)) : cross(n, float3(1.0, 0.0, 0.0)));
    float3 bt = cross(n, t);
    float3 ve = float3(dot(-view, t), dot(-view, bt), dot(-view, n));
    float3 mt = SampleGgxVisibleNormal(ve, max(alpha, 1e-3), u1, u2);
    float3 m = normalize(t * mt.x + bt * mt.y + n * mt.z);
    float3 r = reflect(view, m);
    if (dot(r, n) <= 0.0)
        r = reflect(view, n);
    RayDesc ray;
    ray.Origin = hit + n * (0.002 + 0.0005 * len);
    ray.Direction = r;
    ray.TMin = 0.001;
    ray.TMax = 200.0;
    Payload q = NewPayload(-1.0);
    TraceRay(Scene, RAY_FLAG_NONE, MaskSeen, 0, 0, MissPrimary, ray, q);
    hitT = q.T < 0.0 ? 1000.0 : q.T;
    // 0.9.36: the sky it sees is the physical sky (the same as the visible sky and the sky light); 0.9.1 - 0.9.35 mirrored
    // the map's three colours: a grey, directionless sky in the water, the tiles and the paint
    if (q.T < 0.0)
        return EscapedSky(ray.Origin, r, n) * Reflection.z / max(dot(GIEnvironment.rgb, float3(0.2126, 0.7152, 0.0722)), 1e-4);
    float3 qPosition = ray.Origin + r * q.T;
    float3 qn = q.Normal != 0u ? UnpackNormal(q.Normal) : -r;
    GeometryRecord qg = Geometries[q.Record];
    float xi = float(HashTexel(uint2(h, 77u)) & 0xFFFFu) / 65536.0;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float3 around = ProbeParams.x > 0.5 ? ProbeIrradianceAt(qPosition, qn, r) : PreviousIndirect(qPosition, odd);
    return SurfaceAlbedo(q) * (RoomDirect(qPosition, qn, (qg.Kind >> 8) & 31u, xi) + around) + SurfaceEmission(q);
}

// The glossy reflections held steadier (ManyFilterParams.w bits 7 - 10, [Debug] Reflections steadier: parts): 1 three rays a texel on
// a character's glossy surfaces (metal, leather: one ray in a few finds the window), 2 a longer history, shortened by how far the
// camera has turned round the point against the lobe's width, 4 twice the filter's taps, their rays' lengths compared by the blur
// they give on the screen; 8 the reference for a converged still: no ray and no history limited by its neighbourhood (the mean of the
// rays as traced, what the others' brightness is checked against)
bool ReflSteady(uint part)
{
    return ((uint(ManyFilterParams.w + 0.5) >> 7) & part) != 0u;
}

[shader("raygeneration")]
void ReflectionRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    float4 result = float4(0.0, 0.0, 0.0, -1.0);
    float hitT = 0.0; // 0.10.25: how far the reflection's ray went
    bool skipped = false; // 0.10.27: a rough surface's texel left out this frame
    float distance;
    uint2 texel, depthDims;
    float3 world = HalfTexelWorld(index, distance, texel, depthDims);
    if (Reflection.x > 0.5 && Unified.x > 0.5)
    {
        float3 toSurface = world - CameraPos.xyz;
        float len = length(toSurface);
        float3 view = toSurface / max(len, 1e-4);
        // 0.9.5: the sky's texels hold no depth (their point is at infinity: no direction from it); any depth along the pixel
        // gives its view ray (0.9.4 traced NaN there: the sea came out white)
        if (!(distance > 0.0) || !all(isfinite(view)))
        {
            float3 along = FromDepth(DepthNdc(texel, float2(depthDims), ShadowParams.x > 0.5), 0.5);
            view = normalize(along - CameraPos.xyz);
            len = 1e5;
        }
        uint h = HashTexel(index ^ uint2(HashTexel(uint2(uint(AOParams.w), 31u)), HashTexel(uint2(57u, uint(AOParams.w)))));
        // 0.9.4: a water surface in front of what the depth holds (the sky's texels too: the sea up to the horizon)
        uint waterWhich = 0u;
        float tWater = WaterParams.x > 0.5 ? WaterHitWhich(CameraPos.xyz, view, distance > 0.0 ? len - 0.02 : 1e5, waterWhich) : -1.0;
        if (tWater > 0.0)
        {
            // (one pixel of the picture: the depth's texel, not this half-size one)
            float2 dsize = float2(depthDims);
            bool up = ShadowParams.x > 0.5;
            float3 da = normalize(FromDepth(DepthNdc(texel, dsize, up), 0.5) - CameraPos.xyz);
            float3 db = normalize(FromDepth(DepthNdc(min(texel + uint2(0u, 1u), depthDims - 1u), dsize, up), 0.5) - CameraPos.xyz);
            float texelAngle = max(length(cross(da, db)), 1e-6);
            float alpha = WaterAlphaAt(tWater, view, texelAngle, waterWhich);
            float3 hit = CameraPos.xyz + view * tWater;
            // 2026-12-13: the mirror's own ray about the waves one sees (WaterWaveSlope), the roughness of the ones one cannot only the
            // filter's width (ReflFilterRayGen, by the alpha written below). Drawn about the lobe, one ray a texel came back from anywhere
            // in a 0.6 m patch of a backdrop 16 m off: white specks over the studio's sea. Along a flat mirror, the evening sea mirrored
            // only the bright sky over the horizon, no wave bringing down the darker sky higher up: the beach a stop darker
            float3 waveNormal = float3(0.0, 1.0, 0.0);
            // [Debug] Water reference by total slope: no waves drawn, the rays drawn about the visible normals of all the water's slopes
            // (GGX, many frames): noisy, but its mean is what the sea mirrors by its whole slope spectrum - what the waves must match
            // (WaterWave.w: bit 0 the reference, bits 1 - 4 the surfaces with the spectrum's waves - a map's own water; a water
            // placed in the scene keeps its author's ripples, the mirror flat as before)
            uint waveBits = uint(max(WaterWave.w, 0.0) + 0.5);
            bool wavesHere = WaterParams.z > 0.0 && ((waveBits >> (1u + min(waterWhich, 3u))) & 1u) != 0u;
            bool reference = wavesHere && (waveBits & 1u) != 0u;
            if (reference)
            {
                float k0;
                alpha = sqrt(WaterSpectrum(waterWhich, k0));
            }
            else if (wavesHere)
            {
                float k0;
                float sigma2 = WaterSpectrum(waterWhich, k0);
                float2 coarse;
                float2 slope = WaterWaveSlope(hit.xz, k0, sigma2, WaterFootprintK(tWater, view, texelAngle), coarse);
                // a face turned away so far that its mirror points into the water is hidden behind the wave before it (masking,
                // Heitz 2014): what one sees there is a face turned toward one - the slope along the view turned round. As a
                // flat mirror instead, half the grazing sea mirrored the horizon's bright sky (a sky 0.67 of its horizon against
                // the visible-normal distribution's 0.48; turned round 0.53 - tools/materials/water_wave_check.py, the evening sea
                // from 1.6 m at 30 m). Told by the waves 16 pixels long and longer only: by all of them the turn flickered pixel by
                // pixel (a grain over the near sea); so it follows the crests, where one wave hides the next
                float2 fine = slope - coarse;
                float2 along = normalize(view.xz + float2(1e-6, 0.0));
                if (reflect(view, normalize(float3(-coarse.x, 1.0, -coarse.y))).y < 0.02)
                    slope = coarse - 2.0 * dot(coarse, along) * along + fine;
                waveNormal = normalize(float3(-slope.x, 1.0, -slope.y));
                // the finer waves still turning its mirror into the water: the mirror lifted to just over the horizon, the facet
                // between (continuous where a flat mirror instead jumped)
                float3 lifted = reflect(view, waveNormal);
                if (lifted.y < 0.02)
                {
                    lifted = normalize(float3(lifted.x, 0.0, lifted.z)) * 0.9998 + float3(0.0, 0.02, 0.0);
                    waveNormal = normalize(normalize(lifted) - view);
                }
            }
            float3 mirrored = MirroredLight(hit, waveNormal, view, WaterParams.z > 0.0 && !reference ? 1e-3 : alpha, h, tWater, hitT);
            // the reference's Fresnel each facet's own (the facet MirroredLight drew, the same numbers): the mean albedo times the
            // mean sky (split sum) came out up to a stop low at a grazing angle, the flat facets that mirror most also mirroring the
            // horizon's brightest sky (tools/materials/water_wave_check.py). RoomWater then mirrors it as it is
            if (reference)
            {
                float u1 = float(h & 0xFFFFu) / 65536.0, u2 = float(h >> 16) / 65536.0;
                float3 nUp = float3(0.0, 1.0, 0.0);
                float3 tx = normalize(cross(nUp, float3(1.0, 0.0, 0.0)));
                float3 bt = cross(nUp, tx);
                float3 ve = float3(dot(-view, tx), dot(-view, bt), dot(-view, nUp));
                float3 mt = SampleGgxVisibleNormal(ve, max(alpha, 1e-3), u1, u2);
                float3 m = normalize(tx * mt.x + bt * mt.y + nUp * mt.z);
                if (dot(reflect(view, m), nUp) <= 0.0)
                    m = nUp;
                mirrored *= 0.02 + 0.98 * pow(1.0 - saturate(dot(-view, m)), 5.0);
            }
            result = all(isfinite(mirrored)) ? float4(min(mirrored, Unified.z), alpha) : float4(0.0, 0.0, 0.0, -1.0);
        }
        else if (distance > 0.0)
        {
            RayDesc primary;
            primary.Origin = CameraPos.xyz;
            primary.Direction = view;
            primary.TMin = max(len - 0.3, 0.0);
            primary.TMax = len + 0.3;
            Payload p = NewPayload(-1.0);
            TraceRay(Scene, RAY_FLAG_NONE, MaskSeen, 0, 0, MissPrimary, primary, p);
            // 0.9.47: debug view 7: what the primary ray met (red its smoothness, green 0.3 the room's, blue how far from the
            // depth's point; magenta nothing)
            if (WaterParams.w > 6.5 && WaterParams.w < 7.5)
            {
                if (p.T < 0.0)
                    result = float4(1.0, 0.0, 1.0, 0.0);
                else
                {
                    GeometryRecord gd = Geometries[p.Record];
                    result = float4(gd.Smoothness, (gd.Kind & 1u) != 0u ? 0.3 : 0.0, saturate(abs(p.T - len) * 5.0), 0.0);
                }
            }
            // 0.9.54: debug view 13: the normal the hit carries (as a colour: x red, y green, z blue, from -1..1), magenta where
            // it has none (a mesh the rays see without normals: their reflections and bounces take a guessed one), black a
            // miss (missing normals must be found by a check, not by eye)
            else if (WaterParams.w > 12.5 && WaterParams.w < 13.5)
            {
                if (p.T < 0.0)
                    result = float4(0.0, 0.0, 0.0, 0.0);
                else if (p.Normal == 0u)
                    result = float4(1.0, 0.0, 1.0, 0.0);
                else
                    result = float4(UnpackNormal(p.Normal) * 0.5 + 0.5, 0.0);
            }
            // 8: what the mirror ray brings back (as traced, a mirror: smoothness 0.95), magenta where not finite; 9: what it
            // met: red its albedo, green the lights there, blue the light around (each x / (1 + x)), black a miss
            else if (WaterParams.w > 7.5 && WaterParams.w < 9.5 && p.T >= 0.0)
            {
                float3 dn = p.Normal != 0u ? UnpackNormal(p.Normal) : DepthNormal(texel, depthDims, float2(depthDims), ShadowParams.x > 0.5, world);
                if (dot(dn, view) > 0.0)
                    dn = -dn;
                float3 dhit = primary.Origin + view * p.T;
                if (WaterParams.w < 8.5)
                {
                    float3 m = MirroredLight(dhit, dn, view, RoughnessOf(0.95), h, len, hitT);
                    result = all(isfinite(m)) ? float4(m, 0.0) : float4(1.0, 0.0, 1.0, 0.0);
                }
                else
                {
                    RayDesc dr;
                    dr.Origin = dhit + dn * (0.002 + 0.0005 * len);
                    dr.Direction = reflect(view, dn);
                    dr.TMin = 0.001;
                    dr.TMax = 200.0;
                    Payload dq = NewPayload(-1.0);
                    TraceRay(Scene, RAY_FLAG_NONE, MaskSeen, 0, 0, MissPrimary, dr, dq);
                    if (dq.T < 0.0)
                        result = float4(0.0, 0.0, 0.0, 0.0);
                    else
                    {
                        float3 qp = dr.Origin + dr.Direction * dq.T;
                        float3 qn = dq.Normal != 0u ? UnpackNormal(dq.Normal) : -dr.Direction;
                        GeometryRecord dg = Geometries[dq.Record];
                        float la = dot(SurfaceAlbedo(dq), float3(0.2126, 0.7152, 0.0722));
                        float ld = dot(RoomDirect(qp, qn, (dg.Kind >> 8) & 31u, 0.5), float3(0.2126, 0.7152, 0.0722));
                        float lr = dot(ProbeParams.x > 0.5 ? ProbeIrradianceAt(qp, qn, dr.Direction) : float3(0.0, 0.0, 0.0), float3(0.2126, 0.7152, 0.0722));
                        result = float4(la, ld / (1.0 + ld), lr / (1.0 + lr), 0.0);
                        if (!all(isfinite(result)))
                            result = float4(1.0, 0.0, 1.0, 0.0);
                    }
                }
            }
            else if (p.T >= 0.0)
            {
                GeometryRecord g = Geometries[p.Record];
                // 0.9.45: the part of the material the camera sees (its side: frosted glass is smooth outside only)
                float3 n = p.Normal != 0u ? UnpackNormal(p.Normal) : DepthNormal(texel, depthDims, float2(depthDims), ShadowParams.x > 0.5, world);
                bool front = p.Normal == 0u || dot(n, view) <= 0.0;
                float smoothness = SurfaceSmoothness(g, p, front);
                // stage 2 (the skin line): on a character's skin the smoothness its own shader gives that pixel (the mucosa's
                // 0.85, the lips', a sweaty or wet film's), never below the material's: the reflection is traced, filtered
                // (ReflRaw.a, the lobe's width) and read back with the lobe the skin shades with
                smoothness = max(smoothness, CharacterSmoothnessAt(texel, depthDims, len));
                // 0.9.47: debug view 10: the reflection's gate (red the smoothness it uses, green the least traced, blue the
                // material's parts / 15)
                if (WaterParams.w > 9.5 && WaterParams.w < 10.5)
                {
                    ReflRaw[index] = float4(smoothness, Reflection.y, float((g.Flags >> 24) & 15u) / 15.0, 0.0);
                    return;
                }
                // 0.9.10: any surface smooth enough, the characters' leather, metal and gems too (their smoothness by class)
                if (smoothness >= Reflection.y)
                {
                    if (dot(n, view) > 0.0)
                        n = -n;
                    float3 hit = primary.Origin + view * p.T;
                    float alpha = RoughnessOf(smoothness);
                    // 0.10.27: rough reflections (roughness 0.36 and up: smoothness 0.4 and below; cloth, leaves, the marble)
                    // traced on half the texels a frame, a checkerboard turning every frame; the other half keep their
                    // history (ReflTemporalRayGen). Their history holds 12 frames and the filter spreads them over many
                    // texels: half the rays do not show. The threshold at 0.2 (0.10.24) put every leaf in the forest under
                    // a reflection ray: 2.4 ms. Marked as roughness -2 - alpha
                    skipped = alpha >= 0.36 && WaterParams.w < 6.5 && ((index.x + index.y + uint(AOParams.w)) & 1u) != 0u;
                    float3 mirrored = float3(0.0, 0.0, 0.0);
                    if (!skipped)
                        mirrored = MirroredLight(hit, n, view, alpha, h, len, hitT);
                    if (!skipped && ReflSteady(1u) && (g.Kind & 1u) == 0u && alpha >= 0.02 && alpha < 0.36)
                    {
                        float nearness = 1.0 / max(hitT, 1e-3);
                        mirrored = min(mirrored, Unified.z);
                        [loop]
                        for (uint more = 1u; more < 3u; more++)
                        {
                            float t;
                            mirrored += min(MirroredLight(hit, n, view, alpha, HashTexel(uint2(h, 101u + more)), len, t), Unified.z);
                            nearness += 1.0 / max(t, 1e-3);
                        }
                        mirrored /= 3.0;
                        hitT = 3.0 / nearness;
                    }
                    // 0.9.47: never a NaN into the history (it would stay there)
                    result = skipped ? float4(0.0, 0.0, 0.0, -2.0 - alpha) :
                             all(isfinite(mirrored)) ? float4(min(mirrored, Unified.z), alpha) : float4(0.0, 0.0, 0.0, -1.0);
                    // 0.9.49: debug views 11: this path's mirrored light as traced, past the history and filter (magenta: not
                    // finite); 12: its result with the history and filter skipped (black: rejected)
                    if (WaterParams.w > 10.5 && WaterParams.w < 11.5)
                        result = all(isfinite(mirrored)) ? float4(mirrored, 0.0) : float4(1.0, 0.0, 1.0, 0.0);
                    else if (WaterParams.w > 11.5 && WaterParams.w < 12.5)
                        result = float4(result.rgb, result.a >= 0.0 ? 0.0 : 0.0);
                }
            }
        }
    }
    ReflRaw[index] = result;
    if (!skipped) // a texel left out keeps its last ray's length
        ReflRaw[index + uint2(DispatchRaysDimensions().x, 0u)] = float4(hitT, 0.0, 0.0, 0.0);
}

// 0.10.27: a texel's roughness from the rays' texture (-2 - alpha: left out this frame)
float ReflRoughness(float a)
{
    return a <= -1.5 ? -a - 2.0 : a;
}

// 2026-12-12: the water's own point where a texel's view ray meets it in front of what the depth holds: what ReflectionRayGen
// mirrors there is the water's light, and it has to be gathered and filtered as the water's. Until then it went by the depth's
// point, the bottom: gathered by the bottom's place, filtered along its slopes - and where no bottom was drawn (a sea past the
// shore's mesh, up to the horizon) neither, one ray a texel: a band of black and white snow under the sky
bool WaterTexel(uint2 texel, uint2 depthDims, inout float3 world, inout float distance)
{
    if (WaterParams.x < 0.5)
        return false;
    float3 view = world - CameraPos.xyz;
    float len = length(view);
    view /= max(len, 1e-4);
    float reach = len - 0.02;
    if (!(distance > 0.0) || !all(isfinite(view)))
    {
        view = normalize(FromDepth(DepthNdc(texel, float2(depthDims), ShadowParams.x > 0.5), 0.5) - CameraPos.xyz);
        reach = 1e5;
    }
    float t = WaterHit(CameraPos.xyz, view, reach);
    if (!(t > 0.0))
        return false;
    world = CameraPos.xyz + view * t;
    distance = t;
    return true;
}

// the rays blended into the reflection's history where this surface was in the last frame, clamped to what the
// neighbourhood shows now; at most 2 frames for a mirror, up to Reflection.w for a rough surface
// 0.10.23: the neighbourhood as statistics over 5 x 5 (mean and spread), not 3 x 3 extremes. A glossy surface's highlight
// is made of rays that sometimes reach something bright (the piano's lacquer reflecting the sunlit room: one ray in ten):
// - 0.9.63's lucky-hit test (brighter than all eight round it) took most of those rays for flukes and dimmed them;
// - the history, clamped to the 3 x 3 extremes, lost its light whenever none of the nine rays round it reached the bright
//   part (a third of the frames), so it never gathered more than a frame or two.
// Both left a highlight of scattered dots. Now a ray is a fluke only beyond the 24 rays' mean + 4 spreads (and four times
// what the history holds there); the history is kept within the mean +- 1 - 2 spreads (variance clipping, Salvi 2016).
// 0.10.24: rough surfaces (0.2 and up) keep 0.9.63's stricter fluke rule
[shader("raygeneration")]
void ReflTemporalRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 raw = ReflRaw[index];
    float4 written = float4(0.0, 0.0, 0.0, 0.0);
    bool skipped = raw.a <= -1.5; // 0.10.27
    raw.a = ReflRoughness(raw.a);
    if (raw.a >= 0.0)
    {
        // the 24 rays round it (5 x 5 without the centre) on reflecting surfaces
        float3 m1 = float3(0.0, 0.0, 0.0), m2 = float3(0.0, 0.0, 0.0);
        float3 around = float3(-1.0, -1.0, -1.0); // the brightest of the eight next to it
        float count = 0.0;
        for (int dy = -2; dy <= 2; dy++)
            for (int dx = -2; dx <= 2; dx++)
            {
                if (dx == 0 && dy == 0)
                    continue;
                int2 q = clamp(int2(index) + int2(dx, dy), int2(0, 0), int2(dims) - 1);
                float4 v = ReflRaw[q];
                if (v.a < 0.0)
                    continue;
                m1 += v.rgb;
                m2 += v.rgb * v.rgb;
                count += 1.0;
                if (abs(dx) <= 1 && abs(dy) <= 1)
                    around = max(around, v.rgb);
            }
        float3 mean = count > 0.5 ? m1 / count : raw.rgb;
        float3 spread = count > 0.5 ? sqrt(max(m2 / count - mean * mean, 0.0)) : float3(0.0, 0.0, 0.0);
        float distance;
        uint2 texel, depthDims;
        float3 world = HalfTexelWorld(index, distance, texel, depthDims);
        float frames = 0.0;
        float3 history = raw.rgb;
        bool water = WaterTexel(texel, depthDims, world, distance);
        float3 then = water ? world : world + Motion[index].xyz; // 0.10.42: where this surface was last frame
        HistoryTaps taps;
        if (HistoryBetween() && !water)
        {
            if (distance > 0.0 && FindHistory(then, dims, -1.0, taps))
            {
                float4 prev;
                if (odd)
                    prev = BlendHistory(ReflHistory0, taps, int2(0, 0), true);
                else
                    prev = BlendHistory(ReflHistory1, taps, int2(0, 0), true);
                if (prev.a > 0.5)
                {
                    frames = min(prev.a, taps.most);
                    history = prev.rgb * HistoryScale();
                }
            }
        }
        else if (distance > 0.0 && (water || HistoryFrames(then, dims) > 0.5))
        {
            int2 previous = PreviousTexel(then, dims);
            if (water && previous.x >= 0)
            {
                // (the last frame's depth there: nothing stood in front of the water)
                float4 was = odd ? AOHistory0[previous] : AOHistory1[previous];
                float expected = length(PrevCameraPos.xyz - then);
                if (was.z > 0.5 && was.y < 0.98 * expected - 0.02)
                    previous.x = -1;
            }
            if (previous.x >= 0)
            {
                float4 prev = odd ? ReflHistory0[previous] : ReflHistory1[previous];
                if (prev.a > 0.5)
                {
                    frames = prev.a;
                    history = prev.rgb * HistoryScale();
                }
            }
        }
        // 0.10.27: left out this frame: the history carried over (kept within what the traced neighbours show), else
        // their mean
        if (skipped)
        {
            float3 lo = mean - 2.0 * spread, hi = mean + 2.0 * spread;
            written = frames > 0.5 ? float4(count > 0.5 ? clamp(history, lo, hi) : history, frames) :
                      count > 0.5 ? float4(mean, 1.0) : float4(0.0, 0.0, 0.0, 0.0);
            if (odd)
                ReflHistory1[index] = written;
            else
                ReflHistory0[index] = written;
            return;
        }
        // 0.9.63: a ray brighter than its neighbourhood on a rough surface is one ray's lucky hit of something small and
        // bright (a lamp's glass): kept to what the neighbourhood and the history allow (seen: white dots on 忍冬's gold,
        // a grid of soft dots over the skin after the rough filter). A mirror keeps it (a lamp seen in a mirror is that small)
        // 0.10.24: on a rough surface (roughness 0.2 and up: the lobby's marble, cloth, skin once the threshold went to 0.2)
        // 0.9.63's rule again: no brighter than the brightest of the eight next to it. A rough reflection is soft; a ray that
        // found a small bright thing there (a sconce's glowing shade) stood as a square smudge after the filter
        // 2026-12-13: and on water, whatever its roughness: by the pixel's footprint it is near a mirror up close, so hardly filtered,
        // and the sky its rays reach is marched through jittered clouds - one ray in a few came back a white speck, all over the
        // studio's sea (its sun's glint is the raster's, RoomWater: nothing small and bright is lost here)
        bool reference = ReflSteady(8u) && !water;
        if (reference)
            ;
        else if ((raw.a >= 0.2 || water) && around.x >= 0.0)
            raw.rgb = min(raw.rgb, around);
        else if (raw.a >= 0.004 && count > 0.5)
            raw.rgb = min(raw.rgb, max(mean + 4.0 * spread, (frames > 0.5 ? history : mean) * 4.0));
        // the history within the neighbourhood's mean +- 1 (mirror) .. 2 (rough) spreads, and never further than this ray
        float gamma = lerp(1.0, 2.0, saturate(raw.a * 10.0));
        float3 lo = min(mean - gamma * spread, raw.rgb), hi = max(mean + gamma * spread, raw.rgb);
        if (frames > 0.5 && !reference)
            history = clamp(history, lo, hi);
        // frames kept: 2 for a mirror up to Reflection.w from roughness 0.04 (0.9.1 - 0.10.22: from 0.25; 0.10.23 - 0.10.71: from
        // 0.1, the piano's lacquer, 0.05, kept four; a gold swimsuit at 0.25 m kept 5 - 7 and its highlight's rim stayed a stipple:
        // the rays left out it went to 0.011 of its brightness, 32 frames for rough reflections took 0.055 to 0.038, metal_grain5)
        float most = lerp(2.0, max(Reflection.w, 2.0), saturate(raw.a * 25.0));
        if (ReflSteady(2u) && !water)
        {
            // what the surface mirrors turns with the view: the history counts while the turn since the last frame, summed over the
            // frames it holds, stays within the lobe
            float3 now = normalize(world - CameraPos.xyz), before = normalize(then - PrevCameraPos.xyz);
            float turn = length(cross(now, before));
            float longest = lerp(2.0, 2.0 * max(Reflection.w, 2.0), saturate(raw.a * 25.0));
            most = max(most, min(longest, raw.a / max(turn, 1e-5)));
        }
        frames = min(frames, most);
        written = float4(lerp(history, raw.rgb, 1.0 / (frames + 1.0)), frames + 1.0);
    }
    if (odd)
        ReflHistory1[index] = written;
    else
        ReflHistory0[index] = written;
}

// 0.10.25: the filter as wide as the reflection is blurred on the screen: the lobe's spread (about the roughness, in
// radians) at the distance the ray went, seen from the camera past the surface, over the angle one texel spans. 0.9.1 -
// 0.10.24 filtered by roughness alone (none below 0.02, 2 or 4 texels): a lacquered piano under a narrow lens (23 degrees)
// reflecting a window a few metres off is blurred over tens of texels, and its one ray per texel stayed as snow. Twelve
// taps on a disc (Poisson), turned per texel (no grid of copies), over texels of the same plane, roughness and ray length
static const float2 ReflDisk[12] = {float2(-0.326, -0.406), float2(-0.840, -0.074), float2(-0.696, 0.457), float2(-0.203, 0.621),
                                    float2(0.962, -0.195), float2(0.473, -0.480), float2(0.519, 0.767), float2(0.185, -0.893),
                                    float2(0.507, 0.064), float2(0.896, 0.412), float2(-0.322, -0.933), float2(-0.792, -0.598)};

[shader("raygeneration")]
void ReflFilterRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    uint2 toRight = uint2(dims.x, 0u);
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 centre = odd ? ReflHistory1[index] : ReflHistory0[index];
    float roughness = ReflRoughness(ReflRaw[index].a);
    if (centre.a < 0.5 || roughness < 0.0)
    {
        ReflOut[index] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }
    float d0;
    uint2 texel, depthDims;
    float3 p0 = HalfTexelWorld(index, d0, texel, depthDims);
    bool water = WaterTexel(texel, depthDims, p0, d0);
    float hit = ReflRaw[index + toRight].x;
    if (roughness < 0.01 || !(d0 > 0.0) || !(hit > 0.0))
    {
        ReflOut[index] = float4(centre.rgb, 1.0);
        return;
    }
    bool bottomUp = ShadowParams.x > 0.5;
    float2 size = float2(depthDims);
    float3 da = normalize(FromDepth(DepthNdc(texel, size, bottomUp), 0.5) - CameraPos.xyz);
    float3 db = normalize(FromDepth(DepthNdc(min(texel + uint2(0u, HalfScale()), depthDims - 1u), size, bottomUp), 0.5) - CameraPos.xyz);
    float texelAngle = max(length(cross(da, db)), 1e-6);
    // 0.10.39: on a rough surface (from roughness 0.1, fully from 0.3) one ray's length says little: the texel's ray
    // left for the sky (1000 m), its neighbour's met the wall behind (3 m). The length weight below kept each texel with
    // its own kind and the radius jumped with it; a rough reflection (skin, cloth) stayed as salt-and-pepper grain, new
    // every frame (the skin line's minshuku close-up; two frames averaged: -26 %). There the reflection is filtered as
    // if far (the widest the roughness gives) and over taps of any length
    float hitSharp = 1.0 - saturate((roughness - 0.1) / 0.2);
    float hitRadius = lerp(1000.0, hit, hitSharp);
    float radius = min(0.7 * roughness * hitRadius / ((d0 + hitRadius) * texelAngle), 16.0);
    if (radius < 1.0)
    {
        ReflOut[index] = float4(centre.rgb, 1.0);
        return;
    }
    float3 n0 = water ? float3(0.0, 1.0, 0.0) : DepthNormal(texel, depthDims, size, bottomUp, p0);
    float spin = float(HashTexel(index) & 0xFFFFu) / 65536.0 * 6.2831853;
    float cs = cos(spin), sn = sin(spin);
    float3 sum = centre.rgb;
    float weights = 1.0;
    // 0.10.38: on a character three times as far off the plane, and its own side only (as the indirect light's filters,
    // 0.10.37): the depth's normals change from texel to texel over a body, the plane weight left a rough reflection
    // (cloth, leather, skin at alpha 0.2 - 0.5) unfiltered, as sandpaper grain (the skin line's minshuku close-up)
    float4 roomHistory = odd ? AOHistory1[index] : AOHistory0[index];
    bool character = roomHistory.w < 0.5;
    float planeTolerance = (0.01 + 0.004 * d0) * (character ? 3.0 : 1.0);
    bool steady = ReflSteady(4u) && !water;
    float blur = hit / (d0 + hit);
    [loop]
    for (uint k = 0u; k < (steady ? 24u : 12u); k++)
    {
        // (the second dozen: the same disc a quarter turn on, drawn in)
        float2 o = k < 12u ? ReflDisk[k] : float2(-ReflDisk[k - 12u].y, ReflDisk[k - 12u].x) * 0.6;
        o = float2(o.x * cs - o.y * sn, o.x * sn + o.y * cs) * radius;
        int2 q = int2(index) + int2(round(o));
        if (any(q < int2(0, 0)) || any(q >= int2(dims)) || all(q == int2(index)))
            continue;
        float4 v = odd ? ReflHistory1[q] : ReflHistory0[q];
        float r = ReflRoughness(ReflRaw[q].a);
        if (v.a < 0.5 || r < 0.0)
            continue;
        float dq;
        uint2 tq, dd;
        float3 pq = HalfTexelWorld(uint2(q), dq, tq, dd);
        if (WaterTexel(tq, dd, pq, dq) != water || dq < 0.0)
            continue;
        float hq = ReflRaw[uint2(q) + toRight].x;
        float4 qRoom = odd ? AOHistory1[q] : AOHistory0[q];
        if (!water && (qRoom.w < 0.5) != character)
            continue;
        float w = exp(-abs(dot(n0, pq - p0)) / planeTolerance) * exp(-abs(r - roughness) * 8.0) *
                  lerp(1.0, steady ? exp(-6.0 * abs(hq / (d0 + hq) - blur)) : exp(-abs(hq - hit) / (0.25 * hit + 0.1)), hitSharp) * exp(-1.5 * dot(o, o) / (radius * radius));
        sum += v.rgb * w;
        weights += w;
    }
    ReflOut[index] = float4(sum / weights, 1.0);
}

// 0.10.26: the air's light filtered after its history: twelve taps on a disc of 3 texels (the reflections' Poisson disc,
// turned per texel), over texels whose view rays are about as long (the light gathered along a ray grows with its length:
// a pillar in front of the room is an edge in the air's light too). Four steps a frame and the history left a sunbeam's
// edge through the music room's window as snow
[shader("raygeneration")]
void FogFilterRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 centre = odd ? FogHistory1[index] : FogHistory0[index];
    if (!all(isfinite(centre)))
    {
        FogOut[index] = float4(0.0, 0.0, 0.0, 1.0);
        return;
    }
    float d0;
    uint2 texel, depthDims;
    HalfTexelWorld(index, d0, texel, depthDims);
    float l0 = d0 > 0.0 ? min(d0, 150.0) : 150.0;
    float spin = float(HashTexel(index ^ uint2(0x3C6EF372u, 0x9E3779B9u)) & 0xFFFFu) / 65536.0 * 6.2831853;
    float cs = cos(spin), sn = sin(spin);
    const float radius = 3.0;
    float4 sum = centre;
    float weights = 1.0;
    [loop]
    for (uint k = 0u; k < 12u; k++)
    {
        float2 o = ReflDisk[k];
        o = float2(o.x * cs - o.y * sn, o.x * sn + o.y * cs) * radius;
        int2 q = int2(index) + int2(round(o));
        if (any(q < int2(0, 0)) || any(q >= int2(dims)) || all(q == int2(index)))
            continue;
        float4 v = odd ? FogHistory1[q] : FogHistory0[q];
        if (!all(isfinite(v)))
            continue;
        float dq;
        uint2 tq, dd;
        HalfTexelWorld(uint2(q), dq, tq, dd);
        float lq = dq > 0.0 ? min(dq, 150.0) : 150.0;
        float w = exp(-abs(lq - l0) / (0.05 * l0 + 0.05)) * exp(-1.5 * dot(o, o) / (radius * radius));
        sum += v * w;
        weights += w;
    }
    FogOut[index] = sum / weights;
}

// ---- 0.10.28: the reference: a path tracer over the same scene the hybrid draws (its geometry, the rays' materials, the
// lights, the sky), to see where the hybrid's approximations stand. Per half-size texel a camera ray (jittered over the
// texel's four pixels), up to five bounces: at each hit the surface's glow, one light picked evenly with its shadow ray
// (diffuse + GGX specular as Unity's BRDF draws the lights), then the next direction by the material (GGX visible normals
// for the specular lobe, cosine for the diffuse; Russian roulette after the second bounce); the sky where a ray leaves.
// Averaged over the frames while the camera stays (PerfParams.w frames so far; a moved camera starts again) into
// FogHistory0, the result in FogOut with alpha 0: the film curve pass then draws it in place of the picture (exposure,
// glare and the look as for the hybrid). What it lacks: Unity's own material detail (normal maps, the characters' toon
// shading, sheen, clear coat), the water. PerfParams.z 1: on
// 0.10.31: PerfParams.z 1 + the bounces kept (1 - 6): 1 the lights at the first hit only (the direct light, to set against
// the hybrid with its indirect light and reflections off), 6 the full five bounces
float RefRandom(inout uint state)
{
    state = HashTexel(uint2(state, 0x9E3779B9u));
    return float(state & 0xFFFFFFu) / 16777216.0;
}

float RefSmithG1(float nx, float alpha)
{
    float a2 = alpha * alpha;
    return 2.0 * nx / (nx + sqrt(a2 + (1.0 - a2) * nx * nx));
}

// the surface's response to light from l (Unity's convention: times the light's colour x n.l, which RoomLight returns)
float3 RefBrdf(float3 n, float3 v, float3 l, float3 diffColor, float3 f0, float alpha)
{
    float nl = saturate(dot(n, l)), nv = saturate(dot(n, v));
    if (nl <= 0.0 || nv <= 0.0)
        return float3(0.0, 0.0, 0.0);
    float3 h = normalize(l + v);
    float nh = saturate(dot(n, h)), vh = saturate(dot(v, h));
    float a2 = alpha * alpha;
    float d = a2 / (3.14159265 * pow(nh * nh * (a2 - 1.0) + 1.0, 2.0) + 1e-7);
    float vis = 0.5 / (nl * sqrt(nv * nv * (1.0 - a2) + a2) + nv * sqrt(nl * nl * (1.0 - a2) + a2) + 1e-5);
    float3 f = f0 + (1.0 - f0) * pow(1.0 - vh, 5.0);
    return diffColor + min(d * vis * 3.14159265, 50.0) * f;
}

[shader("raygeneration")]
void ReferenceRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint depthWidth, depthHeight;
    SceneDepth.GetDimensions(depthWidth, depthHeight);
    float2 size = float2(depthWidth, depthHeight);
    bool bottomUp = ShadowParams.x > 0.5;
    float n0 = PerfParams.w;
    uint state = HashTexel(index ^ uint2(HashTexel(uint2(uint(n0), 0x51EDu)), 0xA341316Cu));
    float2 pixel = float2(index * HalfScale()) + float2(RefRandom(state), RefRandom(state)) * float(HalfScale());
    float2 uv = pixel / size;
    float2 ndc = float2(uv.x * 2.0 - 1.0, bottomUp ? uv.y * 2.0 - 1.0 : 1.0 - uv.y * 2.0);
    float3 dir = normalize(FromDepth(ndc, 0.5) - CameraPos.xyz);
    float3 origin = CameraPos.xyz;
    float3 throughput = float3(1.0, 1.0, 1.0), radiance = float3(0.0, 0.0, 0.0);
    uint lights = min(uint(RoomParams.x + 0.5), 16u);
    // 0.10.31: the low three bits 1 + the bounces kept; 0.10.33: the bits above what is left out after the first hit (1 the
    // glossy bounces: every later hit diffuse, as the hybrid's indirect light takes them; 2 the glow of the surfaces met)
    uint refCode = uint(max(PerfParams.z, 1.0) + 0.5);
    uint lastBounce = min(max(refCode & 7u, 1u), 6u) - 1u;
    uint leaveOut = refCode >> 3;
    bool viaMirror = false; // 0.10.34: the last bounce was a specular one (it sees a lamp's glass glow, as reflections do)
    [loop]
    for (uint bounce = 0u; bounce <= lastBounce; bounce++)
    {
        RayDesc ray;
        ray.Origin = origin;
        ray.Direction = dir;
        ray.TMin = bounce == 0u ? 0.01 : 0.001;
        ray.TMax = 1e4;
        Payload p = NewPayload(-1.0);
        TraceRay(Scene, RAY_FLAG_NONE, MaskSeen, 0, 0, MissPrimary, ray, p);
        if (p.T < 0.0)
        {
            radiance += throughput * (bounce == 0u ? SkyRadiance(dir) : EscapedSky(origin, dir, float3(0.0, 0.0, 0.0)));
            break;
        }
        GeometryRecord g = Geometries[p.Record];
        float3 x = origin + dir * p.T;
        float3 n = p.Normal != 0u ? UnpackNormal(p.Normal) : -dir;
        bool front = dot(n, dir) <= 0.0;
        if (!front)
            n = -n;
        float3 glow = throughput * (bounce == 0u || viaMirror ? SurfaceEmission(p) : BounceGlow(p, x));
        radiance += bounce == 0u ? glow : ((leaveOut & 2u) != 0u ? float3(0.0, 0.0, 0.0) : min(glow, Unified.z));
        // a surface that lets light through (glass, leaves): passed by its share
        // 0.10.56: clear glass (0.85 on) straight on; a translucent sheet (leaves 0.25, paper 0.15, canvas) scatters what it
        // lets through: a cosine direction on its far side, tinted by its colour, as the hybrid takes it (the room shader's
        // light from behind, HitRadiance's other side). Passed straight (0.10.28 - 0.10.55), a leaf was a quarter
        // see-through: the camera saw the sunlit ground behind the flowerbed's leaves, which came out lighter than the hybrid's
        if (g.Transmission > 0.0 && RefRandom(state) < g.Transmission)
        {
            if (g.Transmission >= 0.85)
            {
                origin = x + dir * 0.002;
                continue;
            }
            float tu = RefRandom(state), tv = RefRandom(state) * 6.2831853;
            float3 back = -n;
            float3 tb = normalize(abs(back.y) < 0.99 ? cross(back, float3(0.0, 1.0, 0.0)) : cross(back, float3(1.0, 0.0, 0.0)));
            float3 tc = cross(back, tb);
            float tr = sqrt(tu);
            dir = normalize(tb * (tr * cos(tv)) + tc * (tr * sin(tv)) + back * sqrt(max(0.0, 1.0 - tu)));
            origin = x - n * 0.002;
            throughput *= saturate(SurfaceAlbedo(p));
            viaMirror = false;
            continue;
        }
        float3 albedo = saturate(SurfaceAlbedo(p));
        bool noGloss = bounce > 0u && (leaveOut & 1u) != 0u; // 0.10.33
        float metallic = noGloss ? 0.0 : saturate(g.Metallic);
        float alpha = RoughnessOf(SurfaceSmoothness(g, p, front));
        float3 diffColor = albedo * (1.0 - metallic);
        float3 f0 = lerp(float3(0.04, 0.04, 0.04), albedo, metallic);
        float3 v = -dir;
        float3 xo = x + n * 0.002;
        uint layer = (g.Kind >> 8) & 31u;
        // one light with its shadow ray, picked as RoomDirect picks (by the light it brings here, a quarter evenly among
        // those that reach)
        float total = 0.0, reaching = 0.0;
        [loop]
        for (uint i = 0u; i < lights; i++)
        {
            if (((asuint(Lights[i * 4u + 3u].x) >> layer) & 1u) == 0u)
                continue;
            float3 toI;
            float distanceI;
            float share = dot(RoomLight(i, xo, n, toI, distanceI) * LightShare(i), float3(0.299, 0.587, 0.114));
            total += share;
            reaching += share > 0.0 ? 1.0 : 0.0;
        }
        if (total > 1e-6)
        {
            float xi = RefRandom(state);
            bool byShare = xi >= EvenPick;
            float u = byShare ? (xi - EvenPick) / (1.0 - EvenPick) : xi / EvenPick;
            float pick = byShare ? u * total : u * reaching, running = 0.0, chosenShare = 0.0;
            uint chosen = 0u;
            [loop]
            for (uint j = 0u; j < lights; j++)
            {
                if (((asuint(Lights[j * 4u + 3u].x) >> layer) & 1u) == 0u)
                    continue;
                float3 toJ;
                float distanceJ;
                float share = dot(RoomLight(j, xo, n, toJ, distanceJ) * LightShare(j), float3(0.299, 0.587, 0.114));
                if (share <= 0.0)
                    continue;
                chosen = j;
                chosenShare = share;
                running += byShare ? share : 1.0;
                if (pick <= running)
                    break;
            }
            float3 toLight;
            float lightDistance;
            float3 e = RoomLight(chosen, xo, n, toLight, lightDistance) * LightShare(chosen);
            float chance = (1.0 - EvenPick) * chosenShare / total + EvenPick / max(reaching, 1.0);
            float seen = Lights[chosen * 4u + 3u].y > 0.5 ? Transmittance(xo, toLight, 0.001, LightReach(chosen, lightDistance), LightBlockers(chosen)) : 1.0;
            float3 brdf = noGloss ? diffColor : RefBrdf(n, v, toLight, diffColor, f0, alpha);
            float3 lit = throughput * brdf * e * seen / max(chance, 1e-5);
            // the bounces after the first within the hybrid's cap on traced light (Unified.z), as its indirect light is
            radiance += bounce == 0u ? lit : min(lit, Unified.z);
        }
        // the next direction
        float nv = saturate(dot(n, v));
        float3 fv = f0 + (1.0 - f0) * pow(1.0 - nv, 5.0);
        float pSpec = noGloss ? 0.0 : metallic > 0.5 ? 1.0 : clamp(dot(fv, float3(0.3333, 0.3333, 0.3333)) * 2.0 + 0.1 * (1.0 - alpha), 0.05, 0.9);
        float3 t = normalize(abs(n.y) < 0.99 ? cross(n, float3(0.0, 1.0, 0.0)) : cross(n, float3(1.0, 0.0, 0.0)));
        float3 b = cross(n, t);
        float u1 = RefRandom(state), u2 = RefRandom(state);
        if (RefRandom(state) < pSpec)
        {
            float3 ve = float3(dot(v, t), dot(v, b), dot(v, n));
            float3 mt = SampleGgxVisibleNormal(ve, max(alpha, 1e-3), u1, u2);
            float3 m = normalize(t * mt.x + b * mt.y + n * mt.z);
            float3 l = reflect(-v, m);
            float nl = dot(n, l);
            if (nl <= 0.0)
                break;
            float3 f = f0 + (1.0 - f0) * pow(1.0 - saturate(dot(v, m)), 5.0);
            throughput *= f * RefSmithG1(nl, alpha) / pSpec;
            dir = l;
            viaMirror = true;
        }
        else
        {
            float r = sqrt(u1), phi = u2 * 6.2831853;
            dir = normalize(t * (r * cos(phi)) + b * (r * sin(phi)) + n * sqrt(max(0.0, 1.0 - u1)));
            throughput *= diffColor / (1.0 - pSpec);
            viaMirror = false;
        }
        origin = xo;
        if (bounce >= 2u)
        {
            float q = clamp(max(throughput.r, max(throughput.g, throughput.b)), 0.05, 0.95);
            if (RefRandom(state) >= q)
                break;
            throughput /= q;
        }
    }
    radiance = all(isfinite(radiance)) ? min(max(radiance, 0.0), Unified.z * 16.0) : float3(0.0, 0.0, 0.0);
    // the frames' mean (the count in alpha; at most 1024 frames weigh alike, then a slow running mean)
    float4 sum = FogHistory0[index];
    float count = n0 < 0.5 || !all(isfinite(sum)) ? 0.0 : min(sum.a, 1023.0);
    float3 mean = count > 0.5 ? lerp(sum.rgb, radiance, 1.0 / (count + 1.0)) : radiance;
    FogHistory0[index] = float4(mean, count + 1.0);
    FogOut[index] = float4(mean, 0.0);
}

// ---- 0.10.29: the lights beyond the shaders' four, direct (ManyLightRayGen). Lights 4 - 15 (the hotel lobby's ceiling
// lights and the lamp heads the plugin adds: sconces, floor lamps a few cm from the wall) came with the indirect light
// (SecondaryDirect in GIRayGen): its 3 x 3 hold and three a-trous passes, made for soft bounced light, flattened a sconce's
// bright pool on the wall beside it (0.10.28's reference: the pools, the sign's slanting shadow; the hybrid: a flat wall).
// Per half-size texel: one of them picked by the light it brings here (exactly: at most twelve; the pick stratified over
// the frames by the golden ratio), its shadow ray, the estimate of all of them (that light over its chance) into a history
// of its own (12 frames, by the surface's place in the last frame), no filter. The texture twice as wide as the indirect
// light's: the left half the light arriving (colour x falloff x n.l x shadow, summed), the right the direction it comes
// from (the lights' directions by their luminance; w: along the depth's normal). The unified shaders draw it as one more
// light (RoomStandard: diffuse and GGX specular; the characters and the foliage: with their indirect light).
// EmitterParams.w 1: on (GIRayGen then leaves lights 4 - 15 out)
RWTexture2D<float4> ManyHistory0 : register(u0, space9);
RWTexture2D<float4> ManyHistory1 : register(u1, space9);
RWTexture2D<float4> ManyOut : register(u2, space9);

// ---- 0.10.53: ReSTIR DI (Bitterli, Wyman, Pharr, Shirley, Lefohn, Jarosz 2020) for lights 4 - 15 and the listed glowing
// pieces. 0.10.29 - 0.10.52 drew two (four on a character) samples a texel a frame, each with its shadow ray, and averaged
// them in a history: a large glowing piece (the noon room's sunlit shoji) left its noise on the skin in blotches that more
// picks and longer histories hardly moved. Now each half-size texel keeps a reservoir: one light sample (a lamp and a point on
// its disc, or a point on a glowing piece) chosen among this frame's candidates (lamps by the light each brings here, pieces
// by power, a triangle, a point: as EmitterDirect) by what it would bring unshadowed (resampled importance), its shadow ray
// traced (an occluded one lends nothing: visibility reuse, §4.3); merged with last frame's reservoir where this surface was
// (temporal reuse, M held to DIParams.y); then (ManySpatialRayGen) with a few neighbours' on the same surface (spatial
// reuse), the one kept traced again and lit, into the history and the filter as before. Candidates of the two kinds are
// weighed by the generalized RIS weights (Lin, Kettunen, Bitterli, Pantaleoni, Yuksel, Wyman 2022): a lamp's 1/M_lamps x
// target / its chance, a piece's 1/M_pieces x target / its density over area (the two kinds never make the same sample)
struct DIReservoir
{
    uint Sample;        // 0 none; bit 31 a lamp (bits 0 - 4 its index); else a glowing piece: bits 0 - 9 its place in the list,
                        // 10 - 30 the triangle
    uint Key;           // a piece: its geometry record (the list changes from frame to frame: a sample whose place now holds
                        // another piece is dropped)
    float2 Point;       // a lamp: the disc point (radius fraction squared, angle 0..1); a piece: the triangle's (u3, u4)
    float W;            // the unbiased contribution weight
    float M;            // the candidates it stands for
    float3 Receiver;    // the surface point it was made for
    uint ReceiverNormal;
    uint Spread;        // this frame's candidates' mean direction weighted by their light (unshadowed; 3 x 10 bits, PackSpread):
                        // its length how much of the light comes from one direction (1: one lamp), for the highlight
};
RWStructuredBuffer<DIReservoir> DIReservoirs0 : register(u32);
RWStructuredBuffer<DIReservoir> DIReservoirs1 : register(u33);

DIReservoir DINone()
{
    DIReservoir r;
    r.Sample = 0u;
    r.Key = 0u;
    r.Point = float2(0.0, 0.0);
    r.W = 0.0;
    r.M = 0.0;
    r.Receiver = float3(0.0, 0.0, 0.0);
    r.ReceiverNormal = 0u;
    r.Spread = 0u;
    return r;
}

// a vector of length <= 1 in 3 x 10 bits
uint PackSpread(float3 s)
{
    uint3 q = uint3(round(saturate(s * 0.5 + 0.5) * 1023.0));
    return q.x | (q.y << 10) | (q.z << 20);
}

float3 UnpackSpread(uint v)
{
    return float3(float(v & 1023u), float((v >> 10) & 1023u), float((v >> 20) & 1023u)) / 1023.0 * 2.0 - 1.0;
}

DIReservoir DICurrent(uint i, bool odd)
{
    if (odd)
        return DIReservoirs1[i];
    return DIReservoirs0[i];
}

DIReservoir DIPrevious(uint i, bool odd)
{
    if (odd)
        return DIReservoirs0[i];
    return DIReservoirs1[i];
}

void DIStore(uint i, DIReservoir r, bool odd)
{
    if (odd)
        DIReservoirs1[i] = r;
    else
        DIReservoirs0[i] = r;
}

// a point on glowing piece e's triangle t (pt: its two random numbers, as EmitterDirect draws them): what it sends to x with
// normal n per unit of the piece's area (the indirect light's units: glow x cos there x cos here / d^2 / pi), unshadowed; the
// direction and distance to it and the triangle's area. The lamp-glass rule as everywhere (0.10.34, 0.10.50)
float3 DIPiecePoint(uint e, uint t, float2 pt, float3 x, float3 n, out float3 dir, out float dist, out float area)
{
    dir = n;
    dist = -1.0;
    area = 0.0;
    EmitterRange r = Emitters[e];
    if (t >= r.Triangles)
        return float3(0.0, 0.0, 0.0);
    float3 a, b, c;
    EmitterTriangle(r, t, a, b, c);
    float3 cr = cross(b - a, c - a);
    float twice = length(cr);
    if (!(twice > 2e-8))
        return float3(0.0, 0.0, 0.0);
    area = 0.5 * twice;
    float su = sqrt(pt.x);
    float2 bary = float2(su * (1.0 - pt.y), su * pt.y);
    float3 q = a * (1.0 - su) + b * bary.x + c * bary.y;
    float3 d = q - x;
    float distance2 = max(dot(d, d), 0.01);
    dist = sqrt(distance2);
    dir = d / dist;
    float cosHere = dot(n, dir);
    float cosThere = abs(dot(cr / twice, dir));
    if (cosHere <= 0.0 || cosThere <= 0.0)
        return float3(0.0, 0.0, 0.0);
    if (EmissionParams.z > 0.5 && NearListedLamp(q))
        return float3(0.0, 0.0, 0.0);
    return EmitterGlow(r, t, bary) * (cosHere * cosThere / distance2) / 3.14159265;
}

// what a reservoir's sample sends to x with normal n, unshadowed (a lamp: as RoomLight towards its centre; a piece: per
// unit area, see DIPiecePoint); 0 when the sample is gone (its lamp past the list's end, its piece's place taken by another)
float3 DISampleLight(DIReservoir r, float3 x, float3 n, out float3 dir, out float dist)
{
    dir = n;
    dist = -1.0;
    if (r.Sample == 0u)
        return float3(0.0, 0.0, 0.0);
    if ((r.Sample & 0x80000000u) != 0u)
    {
        uint i = r.Sample & 31u;
        if (i < 4u || i >= min(uint(RoomParams.x + 0.5), 16u))
            return float3(0.0, 0.0, 0.0);
        return RoomLight(i, x, n, dir, dist) * LightShare(i);
    }
    uint e = r.Sample & 1023u;
    if (EmitterParams.y < 0.5 || e >= uint(EmitterParams.x + 0.5) || Emitters[e].Record != r.Key)
        return float3(0.0, 0.0, 0.0);
    float area;
    return DIPiecePoint(e, (r.Sample >> 10) & 0x1FFFFFu, r.Point, x, n, dir, dist, area);
}

// how much of the sample's light reaches x (a lamp: towards its disc point, 0.10.44's disc; a piece: VisibleIndirect)
float DIVisible(DIReservoir r, float3 x, float3 n, float3 dir, float dist)
{
    if (r.Sample == 0u || dist <= 0.0)
        return 0.0;
    if ((r.Sample & 0x80000000u) != 0u)
    {
        uint i = r.Sample & 31u;
        if (Lights[i * 4u + 3u].y < 0.5)
            return 1.0; // casts no shadow
        if (Lights[i * 4u].w < 1.5)
            return Transmittance(x, dir, 0.001, LightReach(i, dist), LightBlockers(i));
        float lampRadius = clamp(Lights[i * 4u + 3u].w * 0.5, 0.06, 0.15) * LightSizeFactor();
        float3 lA = normalize(abs(dir.y) < 0.99 ? cross(dir, float3(0.0, 1.0, 0.0)) : cross(dir, float3(1.0, 0.0, 0.0)));
        float3 lB = cross(dir, lA);
        float lr = sqrt(r.Point.x) * lampRadius, la = r.Point.y * 6.2831853;
        float3 dl = Lights[i * 4u].xyz + (lA * cos(la) + lB * sin(la)) * lr - x;
        float ll = length(dl);
        return Transmittance(x, dl / max(ll, 1e-4), 0.001, max(LightReach(i, ll), 0.002), LightBlockers(i));
    }
    float tMax = dist * 0.99 - 0.01;
    return tMax > 0.002 && VisibleIndirect(x + n * 0.01, dir, 0.001, tMax, MaskSeen) ? 1.0 : 0.0;
}

// ManyLightRayGen's part with DIParams on: this frame's candidates, their shadow ray, last frame's reservoir; stored
void DIInitial(uint2 index, bool surface, float3 origin, float3 normal, uint hash, bool odd)
{
    DIReservoir r = DINone();
    if (!surface)
    {
        DIStore(ReservoirIndex(index), r, odd);
        return;
    }
    r.Receiver = origin;
    r.ReceiverNormal = PackNormal(normal);
    float wSum = 0.0, chosenTarget = 0.0;
    uint h = HashTexel(uint2(hash, 0x5A17D1u ^ uint(AOParams.w)));
    // the lamps 4 - 15, by the light each brings here (exactly, unshadowed): the target over the chance is their sum
    uint count = min(uint(RoomParams.x + 0.5), 16u);
    float total = 0.0;
    // the spread (DIReservoir.Spread): the lamps' directions by their light, exactly; the pieces' by the candidates' weights
    float3 spread = float3(0.0, 0.0, 0.0);
    float spreadWeight = 0.0;
    [loop]
    for (uint i = 4u; i < count; i++)
    {
        float3 toI;
        float distanceI;
        float shareI = dot(RoomLight(i, origin, normal, toI, distanceI) * LightShare(i), LumaWeights);
        total += shareI;
        spread += toI * shareI;
    }
    spreadWeight = total;
    const uint lampCandidates = 4u;
    if (count > 4u && total > 1e-7)
    {
        [loop]
        for (uint k = 0u; k < lampCandidates; k++)
        {
            h = HashTexel(uint2(h, k + 0x1234u));
            float pick = (float(h & 0xFFFFu) / 65536.0) * total, running = 0.0, share = 0.0;
            uint chosen = 4u;
            [loop]
            for (uint j = 4u; j < count; j++)
            {
                float3 toJ;
                float distanceJ;
                float s = dot(RoomLight(j, origin, normal, toJ, distanceJ) * LightShare(j), LumaWeights);
                if (s <= 0.0)
                    continue;
                chosen = j;
                share = s;
                running += s;
                if (pick <= running)
                    break;
            }
            if (share <= 0.0)
                continue;
            float w = total / float(lampCandidates);
            wSum += w;
            uint h3 = HashTexel(uint2(h, 0x99u));
            if (float(h3 & 0xFFFFu) / 65536.0 * wSum < w)
            {
                r.Sample = 0x80000000u | chosen;
                r.Key = 0u;
                r.Point = float2(float(h >> 16) / 65536.0, float(h3 >> 16) / 65536.0);
                chosenTarget = share;
            }
        }
    }
    // the glowing pieces, by power, a triangle of the piece, a point on it (as EmitterDirect)
    uint pieces = uint(EmitterParams.x + 0.5);
    if (EmitterParams.y > 0.5 && ReSTIRParams.x > 0.5 && pieces > 0u && EmitterPower[2u * pieces] > 0.0)
    {
        uint candidates = clamp(uint(EmitterParams.z + 0.5), 1u, 32u);
        [loop]
        for (uint k = 0u; k < candidates; k++)
        {
            h = HashTexel(uint2(h, k + 0x9E3779B9u));
            uint h2 = HashTexel(uint2(h, 0x85EBCA6Bu));
            float u1 = float(h & 0xFFFFu) / 65536.0, u2 = float(h >> 16) / 65536.0;
            float u3 = float(h2 & 0xFFFFu) / 65536.0, u4 = float(h2 >> 16) / 65536.0;
            float probability;
            uint e = PickEmitter(u1, pieces, probability);
            EmitterRange er = Emitters[e];
            if (er.Triangles == 0u || probability <= 0.0)
                continue;
            uint t = min(uint(u2 * float(er.Triangles)), er.Triangles - 1u);
            if (t > 0x1FFFFFu)
                continue;
            float3 dir;
            float dist, area;
            float target = dot(DIPiecePoint(e, t, float2(u3, u4), origin, normal, dir, dist, area), LumaWeights);
            if (!(target > 0.0) || !(area > 0.0))
                continue;
            float w = target * float(er.Triangles) * area / probability / float(candidates);
            if (!isfinite(w))
                continue;
            wSum += w;
            spread += dir * w;
            spreadWeight += w;
            if (float(HashTexel(uint2(h2, 0x27D4EB2Fu)) & 0xFFFFu) / 65536.0 * wSum < w)
            {
                r.Sample = e | (t << 10);
                r.Key = er.Record;
                r.Point = float2(u3, u4);
                chosenTarget = target;
            }
        }
    }
    r.M = 1.0;
    r.W = chosenTarget > 0.0 ? wSum / chosenTarget : 0.0;
    r.Spread = PackSpread(spreadWeight > 0.0 && all(isfinite(spread)) ? spread / spreadWeight : float3(0.0, 0.0, 0.0));
    // its shadow ray: an occluded choice keeps its count and no weight (neighbours do not borrow it)
    // 2026-11-13: occluded or not only; how much of it gets through (a leaf 0.25, glass 0.8) is taken once, where the light is
    // drawn (ManySpatialRayGen). Multiplied in here as well it came in squared: the night street's ground lit by the lamps
    // through the plants' leaves took 0.8 of the reference's direct light (the two samples' average without reuse: 0.97)
    if (r.W > 0.0)
    {
        float3 dir;
        float dist;
        DISampleLight(r, origin, normal, dir, dist);
        float seen = DIVisible(r, origin, normal, dir, dist);
        r.W *= (uint(ManyFilterParams.w + 0.5) & 1u) != 0u ? (seen > 0.0 ? 1.0 : 0.0) : seen;
    }
    // last frame's reservoir where this surface was (its receiver and normal agree), its sample's light as seen from here
    if (DIParams.x > 1.5 && PrevCameraPos.w > 0.5)
    {
        uint2 dims = DispatchRaysDimensions().xy;
        float3 then = origin + Motion[index].xyz;
        float4 p = float4(then, 1.0);
        float4 clip = float4(dot(PrevVP0, p), dot(PrevVP1, p), dot(PrevVP2, p), dot(PrevVP3, p));
        if (clip.w > 1e-4)
        {
            float2 ndc = clip.xy / clip.w;
            bool bottomUp = ShadowParams.x > 0.5;
            float2 uv = float2(ndc.x * 0.5 + 0.5, bottomUp ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
            int2 previous = int2(floor(uv * float2(dims)));
            if (all(previous >= int2(0, 0)) && all(previous < int2(dims)))
            {
                DIReservoir prev = DIPrevious(ReservoirIndex(uint2(previous)), odd);
                float distance = length(origin - CameraPos.xyz);
                // a reservoir whose choice was in shadow (W 0) or that found nothing still counts its candidates (the 1/M
                // weights, as the spatial step counts them). The first version took last frame's only when its sample was
                // lit: where part of a light is hidden (the noon room's wall beside the door posts, the beam) the lit choices
                // carried on and the shadowed frames never thinned them, 1.6 times the old two-sample estimate with one frame
                // kept, over twice with twenty (the reference agreeing with the old one)
                if (prev.ReceiverNormal != 0u && isfinite(prev.W) && prev.W >= 0.0 && isfinite(prev.M) && prev.M > 0.0 &&
                    length(prev.Receiver - then) < 0.02 + 0.02 * distance && dot(UnpackNormal(prev.ReceiverNormal), normal) > 0.9)
                {
                    float prevM = min(prev.M, max(DIParams.y, 1.0));
                    float3 pDir;
                    float pDist;
                    float pTarget = prev.Sample != 0u ? dot(DISampleLight(prev, origin, normal, pDir, pDist), LumaWeights) : 0.0;
                    float wCurrent = chosenTarget * r.W * r.M;
                    float wPrev = pTarget * prev.W * prevM;
                    float sum = wCurrent + wPrev;
                    if (wPrev > 0.0 && float(HashTexel(uint2(h, 0x3C6EF372u)) & 0xFFFFu) / 65536.0 * sum < wPrev)
                    {
                        r.Sample = prev.Sample;
                        r.Key = prev.Key;
                        r.Point = prev.Point;
                        chosenTarget = pTarget;
                    }
                    r.M += prevM;
                    r.W = chosenTarget > 0.0 && sum > 0.0 ? sum / (r.M * chosenTarget) : 0.0;
                }
            }
        }
    }
    if (!isfinite(r.W))
        r.W = 0.0;
    DIStore(ReservoirIndex(index), r, odd);
}

// 0.10.53: ReSTIR DI's spatial reuse and the light: a few neighbours' reservoirs (same surface: normal and plane agree) as
// seen from here, the one kept traced and lit, into the history (as ManyLightRayGen without DIParams) for ManyFilterRayGen.
// Temporal reuse reads the reservoirs before this step (each frame's own candidates and history, not the neighbours': less
// correlation from texel to texel)
// How many frames the direct light of the lights after the fourth and of the glowing pieces is averaged over: 24 on a character, 12 on
// the room. Held steadier (ManyFilterParams.w bit 11) 64 where the surface stands still: a reservoir keeps its sample for many frames,
// so a short average holds only a few independent ones and the light swells in patches. A surface that moves (a pixel's breadth a
// frame and more) falls back to the short one: this history is not limited by its neighbourhood, a shadow on a moving body would trail
float DirectFrames(uint2 index, float distance)
{
    float frames = Motion[index].w > 0.5 ? 24.0 : 12.0;
    if (((uint(ManyFilterParams.w + 0.5) >> 11) & 1u) == 0u)
        return frames;
    return lerp(64.0, frames, saturate(length(Motion[index].xyz) / max(0.001 * distance, 1e-4)));
}

// Surfaces with little history (ManyFilterParams.w bit 5: on): what a moving camera or an occluder has just uncovered starts from
// one frame's samples, and with the settled surfaces' sample count and filter it stays a band of specks that follows the outline.
// More draws with their own shadow rays while the history is short, and ManyFilterRayGen reaches farther and trusts the
// neighbours by the frames behind them. At the full history both are as without it
bool FreshHelp()
{
    return (uint(ManyFilterParams.w + 0.5) & 32u) != 0u;
}

// the frames of direct light this texel can take over from the last frame (0: none)
float ManyHistoryAge(uint2 index, uint2 dims, bool odd)
{
    float distance;
    uint2 texel, depthDims;
    float3 then = HalfTexelWorld(index, distance, texel, depthDims) + Motion[index].xyz;
    if (!(distance > 0.0) || HistoryFrames(then, dims) <= 0.5)
        return 0.0;
    int2 previous = PreviousTexel(then, dims);
    if (previous.x < 0)
        return 0.0;
    float age = odd ? ManyHistory0[previous].a : ManyHistory1[previous].a;
    return isfinite(age) ? age : 0.0;
}

[shader("raygeneration")]
void ManySpatialRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    uint2 toRight = uint2(dims.x, 0u);
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    DIReservoir r = DICurrent(ReservoirIndex(index), odd);
    bool surface = r.ReceiverNormal != 0u;
    float3 e = float3(0.0, 0.0, 0.0), toward = float3(0.0, 0.0, 0.0);
    float3 n = surface ? UnpackNormal(r.ReceiverNormal) : float3(0.0, 1.0, 0.0);
    if (surface)
    {
        float3 x = r.Receiver;
        float3 dir;
        float dist;
        float3 ownLight = DISampleLight(r, x, n, dir, dist);
        float3 ownDir = dir;
        float ownDist = dist;
        float distance = length(x - CameraPos.xyz);
        float tolerance = 0.02 + 0.01 * distance;
        uint h = HashTexel(index ^ uint2(HashTexel(uint2(uint(AOParams.w), 0x6D2Bu)), 0x51A7u));
        uint neighbours = min(uint(DIParams.z + 0.5), 8u);
        float reach = max(DIParams.w, 1.5);
        uint draws = 1u;
        if (FreshHelp())
        {
            float age = ManyHistoryAge(index, dims, odd);
            draws = age < 0.5 ? 8u : age < 2.5 ? 4u : age < 4.5 ? 2u : 1u;
            if (draws > 1u)
            {
                neighbours = max(neighbours, 6u);
                reach *= 1.5;
            }
        }
        [loop]
        for (uint draw = 0u; draw < draws; draw++)
        {
        float3 light = ownLight;
        dir = ownDir;
        dist = ownDist;
        float chosenTarget = dot(light, LumaWeights);
        float m = r.M;
        float wSum = isfinite(r.W) ? chosenTarget * r.W * m : 0.0;
        DIReservoir chosen = r;
        [loop]
        for (uint k = 0u; k < neighbours; k++)
        {
            h = HashTexel(uint2(h, k + 1u));
            float angle = float(h & 0xFFFFu) / 65536.0 * 6.2831853;
            float radius = max(sqrt(float(h >> 16) / 65536.0) * reach, 1.5);
            int2 q = int2(index) + int2(round(float2(cos(angle), sin(angle)) * radius));
            if (any(q < int2(0, 0)) || any(q >= int2(dims)))
                continue;
            DIReservoir nb = DICurrent(ReservoirIndex(uint2(q)), odd);
            if (nb.ReceiverNormal == 0u || !isfinite(nb.M))
                continue;
            if (dot(UnpackNormal(nb.ReceiverNormal), n) < 0.9 || abs(dot(n, nb.Receiver - x)) > tolerance)
                continue;
            // a neighbour whose choice was occluded or brings nothing here still counts (the 1/M weights)
            float3 nDir;
            float nDist;
            float3 nLight = DISampleLight(nb, x, n, nDir, nDist);
            float target = dot(nLight, LumaWeights);
            m += nb.M;
            if (!(target > 0.0) || !isfinite(nb.W) || nb.W <= 0.0)
                continue;
            float w = target * nb.W * nb.M;
            wSum += w;
            if (float(HashTexel(uint2(h, 0x77u)) & 0xFFFFu) / 65536.0 * wSum < w)
            {
                chosen = nb;
                chosenTarget = target;
                light = nLight;
                dir = nDir;
                dist = nDist;
            }
        }
        float W = chosenTarget > 0.0 && m > 0.0 ? wSum / (m * chosenTarget) : 0.0;
        if (W > 0.0)
        {
            float3 one = light * W * DIVisible(chosen, x, n, dir, dist);
            one = all(isfinite(one)) ? min(max(one, 0.0), Unified.z * 4.0) : float3(0.0, 0.0, 0.0);
            e += one / float(draws);
        }
        }
        if (any(e > 0.0))
        {
            // where it comes from: this frame's candidates' spread (DIInitial), not the one sample's direction. A reservoir
            // keeps its sample for many frames and its neighbours share it: the history of one direction made a sunlit
            // shoji 2 m wide read as one lamp (KKSU_ManyLightD's 'single' near 1), its full highlight on every glossy
            // surface (the noon room's wood: posts, frames, floor, up to twice as bright as with two fresh samples a frame)
            toward = UnpackSpread(r.Spread) * dot(e, LumaWeights);
        }
    }
    // the history, as ManyLightRayGen keeps it without DIParams (0.10.29, 0.10.42, 0.10.49)
    float4 result = surface ? float4(e, 1.0) : float4(0.0, 0.0, 0.0, 0.0);
    float3 resultToward = toward;
    if (surface)
    {
        float distance;
        uint2 texel, depthDims;
        float3 world = HalfTexelWorld(index, distance, texel, depthDims);
        float3 then = world + Motion[index].xyz;
        HistoryTaps taps;
        bool found = HistoryBetween() && distance > 0.0 && FindHistory(then, dims, -1.0, taps);
        if (HistoryBetween() ? found : distance > 0.0 && HistoryFrames(then, dims) > 0.5)
        {
            int2 previous = found ? clamp(taps.corner, int2(0, 0), int2(dims) - 1) : PreviousTexel(then, dims);
            if (previous.x >= 0)
            {
                float4 prev = odd ? ManyHistory0[previous] : ManyHistory1[previous];
                float4 prevToward = odd ? ManyHistory0[uint2(previous) + toRight] : ManyHistory1[uint2(previous) + toRight];
                if (found)
                {
                    if (odd)
                    {
                        prev = BlendHistory(ManyHistory0, taps, int2(0, 0), true);
                        prevToward = BlendHistory(ManyHistory0, taps, int2(toRight), false);
                    }
                    else
                    {
                        prev = BlendHistory(ManyHistory1, taps, int2(0, 0), true);
                        prevToward = BlendHistory(ManyHistory1, taps, int2(toRight), false);
                    }
                    prev.a = min(prev.a, taps.most);
                }
                if (prev.a > 0.5 && all(isfinite(prev)) && all(isfinite(prevToward)))
                {
                    float frames = min(prev.a + 1.0, DirectFrames(index, distance));
                    result = float4(lerp(prev.rgb * HistoryScale(), e, 1.0 / frames), frames);
                    resultToward = lerp(prevToward.xyz * HistoryScale(), toward, 1.0 / frames);
                }
            }
        }
    }
    float4 right = float4(resultToward, dot(resultToward, n));
    if (odd)
    {
        ManyHistory1[index] = result;
        ManyHistory1[index + toRight] = right;
    }
    else
    {
        ManyHistory0[index] = result;
        ManyHistory0[index + toRight] = right;
    }
}

[shader("raygeneration")]
void ManyLightRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    uint2 toRight = uint2(dims.x, 0u);
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float3 origin, normal, tangent, bitangent;
    uint hash;
    bool surface = HalfTexelSurface(index, origin, normal, tangent, bitangent, hash);
    // 0.10.53: ReSTIR DI: the reservoir here, the light (and the history) in ManySpatialRayGen
    if (DIParams.x > 0.5)
    {
        DIInitial(index, surface, origin, normal, hash, odd);
        return;
    }
    float3 e = float3(0.0, 0.0, 0.0), toward = float3(0.0, 0.0, 0.0);
    uint count = min(uint(RoomParams.x + 0.5), 16u);
    // 0.10.30: the glowing pieces listed as lights (0.10.21's EmitterDirect, moved here from the indirect light: a sign's or a
    // vending machine's glow on what is right beside it was flattened there as the sconces' pools were)
    if (surface && EmitterParams.y > 0.5 && ReSTIRParams.x > 0.5) // as before: with ReSTIR GI (it leaves their glow out of its rays)
    {
        // two picks a texel, each with its shadow ray (one left a neon sign's glow on the copper tanks behind it as grain)
        // 0.10.49: four on a character: a sunlit shoji lighting a body from the side (the skin line's noon swimsuit) left two
        // picks' noise as grey blotches on the skin that 24 frames and the filter did not settle; with the glowing pieces off
        // the skin was clean, and the reference's too. The characters cover a small part of the screen
        uint emitterPicks = Motion[index].w > 0.5 ? 4u : 2u;
        [loop]
        for (uint s = 0u; s < emitterPicks; s++)
        {
            float3 emitterDir;
            float3 glow = EmitterDirect(origin, normal, HashTexel(uint2(hash, (0xE3779B97u + s * 0x9E3779B9u) ^ uint(AOParams.w))), emitterDir) / float(emitterPicks);
            if (all(isfinite(glow)))
            {
                e += glow;
                toward += emitterDir * dot(glow, LumaWeights);
            }
        }
    }
    if (surface && count > 4u)
    {
        float total = 0.0;
        [loop]
        for (uint i = 4u; i < count; i++)
        {
            float3 toI;
            float distanceI;
            total += dot(RoomLight(i, origin, normal, toI, distanceI) * LightShare(i), LumaWeights);
        }
        if (total > 1e-7)
        {
            // two picks a texel, half the range apart (stratified), each with its shadow ray: where half the lamps are behind
            // their own housings one pick was all or nothing, grain on the lobby's floor
            float xi0 = frac(float(HashTexel(uint2(hash, 0x2C1B3C6Du)) & 0xFFFFu) / 65536.0 + 0.618034 * float(uint(AOParams.w) & 1023u));
            [loop]
            for (uint s = 0u; s < 2u; s++)
            {
                float pick = frac(xi0 + 0.5 * float(s)) * total, running = 0.0, chosenShare = 0.0;
                uint chosen = 4u;
                [loop]
                for (uint j = 4u; j < count; j++)
                {
                    float3 toJ;
                    float distanceJ;
                    float share = dot(RoomLight(j, origin, normal, toJ, distanceJ) * LightShare(j), LumaWeights);
                    if (share <= 0.0)
                        continue;
                    chosen = j;
                    chosenShare = share;
                    running += share;
                    if (pick <= running)
                        break;
                }
                float3 toLight;
                float lightDistance;
                float3 c = RoomLight(chosen, origin, normal, toLight, lightDistance) * LightShare(chosen);
                // 0.10.44: the shadow ray to a point of the lamp's disc as seen from here (lights 0 - 3 since 0.9.37: half the
                // fixture's size, 6 - 15 cm), a new point each frame and pick; the history and the filter average them into the
                // penumbra. To the lamp's centre (0.10.29 - 0.10.43) every sconce's and floor lamp's shadow was cut sharp
                float seen = 1.0;
                if (Lights[chosen * 4u + 3u].y > 0.5 && Lights[chosen * 4u].w < 1.5) // a directional light: its xyz a direction
                    seen = Transmittance(origin, toLight, 0.001, LightReach(chosen, lightDistance), LightBlockers(chosen));
                else if (Lights[chosen * 4u + 3u].y > 0.5)
                {
                    float lampRadius = clamp(Lights[chosen * 4u + 3u].w * 0.5, 0.06, 0.15) * LightSizeFactor();
                    float3 lA = normalize(abs(toLight.y) < 0.99 ? cross(toLight, float3(0.0, 1.0, 0.0)) : cross(toLight, float3(1.0, 0.0, 0.0)));
                    float3 lB = cross(toLight, lA);
                    uint lh = HashTexel(uint2(hash, 0x6A09E667u + s * 0xBB67AE85u + uint(AOParams.w)));
                    float lr = sqrt(float(lh & 0xFFFFu) / 65536.0) * lampRadius, la = float(lh >> 16) / 65536.0 * 6.2831853;
                    float3 dl = Lights[chosen * 4u].xyz + (lA * cos(la) + lB * sin(la)) * lr - origin;
                    float ll = length(dl);
                    seen = Transmittance(origin, dl / max(ll, 1e-4), 0.001, max(LightReach(chosen, ll), 0.002), LightBlockers(chosen));
                }
                float3 one = c * seen * (total / max(chosenShare, 1e-7)) * 0.5;
                e += one;
                toward += toLight * dot(one, LumaWeights);
            }
        }
    }
    if (!all(isfinite(e)) || !all(isfinite(toward)))
    {
        e = float3(0.0, 0.0, 0.0);
        toward = float3(0.0, 0.0, 0.0);
    }
    float4 result = surface ? float4(e, 1.0) : float4(0.0, 0.0, 0.0, 0.0);
    float3 resultToward = toward;
    if (surface)
    {
        float distance;
        uint2 texel, depthDims;
        float3 world = HalfTexelWorld(index, distance, texel, depthDims);
        float3 then = world + Motion[index].xyz; // 0.10.42: where this surface was last frame
        HistoryTaps taps;
        bool found = HistoryBetween() && distance > 0.0 && FindHistory(then, dims, -1.0, taps);
        if (HistoryBetween() ? found : distance > 0.0 && HistoryFrames(then, dims) > 0.5)
        {
            int2 previous = found ? clamp(taps.corner, int2(0, 0), int2(dims) - 1) : PreviousTexel(then, dims);
            if (previous.x >= 0)
            {
                float4 prev = odd ? ManyHistory0[previous] : ManyHistory1[previous];
                float4 prevToward = odd ? ManyHistory0[uint2(previous) + toRight] : ManyHistory1[uint2(previous) + toRight];
                if (found)
                {
                    if (odd)
                    {
                        prev = BlendHistory(ManyHistory0, taps, int2(0, 0), true);
                        prevToward = BlendHistory(ManyHistory0, taps, int2(toRight), false);
                    }
                    else
                    {
                        prev = BlendHistory(ManyHistory1, taps, int2(0, 0), true);
                        prevToward = BlendHistory(ManyHistory1, taps, int2(toRight), false);
                    }
                    prev.a = min(prev.a, taps.most);
                }
                if (prev.a > 0.5 && all(isfinite(prev)) && all(isfinite(prevToward)))
                {
                    // 0.10.49: on a character 24 (its motion carries the history along since 0.10.42; 12 left a sunlit shoji's
                    // glow on the skin in grey blotches, the skin line's noon swimsuit belly)
                    float frames = min(prev.a + 1.0, DirectFrames(index, distance));
                    result = float4(lerp(prev.rgb * HistoryScale(), e, 1.0 / frames), frames);
                    resultToward = lerp(prevToward.xyz * HistoryScale(), toward, 1.0 / frames);
                }
            }
        }
    }
    float4 right = float4(resultToward, dot(resultToward, normal));
    if (odd)
    {
        ManyHistory1[index] = result;
        ManyHistory1[index + toRight] = right;
    }
    else
    {
        ManyHistory0[index] = result;
        ManyHistory0[index + toRight] = right;
    }
    // ManyFilterRayGen writes ManyOut (filtered)
}

// 0.10.29: lights 4 - 15 filtered after their history: twelve taps on a disc of 2.5 texels (the reflections' Poisson disc,
// turned per texel), over texels on the same plane facing the same way; the pools and a sign's shadow keep their shape, the
// grain goes
[shader("raygeneration")]
void ManyFilterRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    uint2 dims = DispatchRaysDimensions().xy;
    uint2 toRight = uint2(dims.x, 0u);
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 centre = odd ? ManyHistory1[index] : ManyHistory0[index];
    float4 centreRight = odd ? ManyHistory1[index + toRight] : ManyHistory0[index + toRight];
    float d0;
    uint2 texel, depthDims;
    float3 p0 = HalfTexelWorld(index, d0, texel, depthDims);
    if (centre.a < 0.5 || !(d0 > 0.0))
    {
        ManyOut[index] = centre;
        ManyOut[index + toRight] = centreRight;
        return;
    }
    bool bottomUp = ShadowParams.x > 0.5;
    float3 n0 = DepthNormal(texel, depthDims, float2(depthDims), bottomUp, p0);
    // 0.10.49: on a character its smooth normals (0.10.43), not the depth's (they jump from texel to texel over a body:
    // the normal weight kept little and the glow's samples stayed in blotches)
    uint smooth0 = SurfaceNormals[index];
    if (smooth0 != 0u)
        n0 = UnpackNormal(smooth0);
    float spin = float(HashTexel(index ^ uint2(0x7F4A7C15u, 0x94D049BBu)) & 0xFFFFu) / 65536.0 * 6.2831853;
    float cs = cos(spin), sn = sin(spin);
    // 0.10.37: on a character (the occlusion's history says which texels are: a ray from the camera met one) wider, by the
    // normal far more loosely and three times as far off the plane: its depth normals change from texel to texel, the
    // weights left nearly nothing to average and a large glowing piece close by left the skin in white and grey patches
    float4 roomHistory = odd ? AOHistory1[index] : AOHistory0[index];
    bool character = roomHistory.w < 0.5;
    // 0.10.30: 2.5 before the glowing pieces came in; 0.10.57: set (ManyFilterParams), 3.5 / 6 when unset
    float radius = character ? (ManyFilterParams.y > 0.0 ? ManyFilterParams.y : 6.0) : (ManyFilterParams.x > 0.0 ? ManyFilterParams.x : 3.5);
    // 0.10.60: on a character at least a centimetre of its surface. The glows' light changes slowly over a body (large lights,
    // soft shadows); in a close-up (the mouth at 0.15 m) 6 texels were a millimetre of skin, and the blotches the reused
    // samples leave (20 - 40 pixels, still there seconds later: correlated, not unconverged) stayed on the face. Up to 40
    // texels, with a second ring of taps inside (24 in all) once the disc has grown; far off the 6 texels as before
    uint rings = 1u;
    if (character)
    {
        float3 rayA = normalize(Unproject(float2(0.0, 0.0), 0.0) - CameraPos.xyz);
        float3 rayB = normalize(Unproject(float2(0.0, 2.0 / float(dims.y)), 0.0) - CameraPos.xyz);
        float footprint = d0 * length(rayA - rayB); // one half-size texel on the surface (m), seen square on
        float grown = clamp(0.01 / max(footprint, 1e-6), radius, 40.0);
        rings = grown > radius * 1.5 ? 2u : 1u;
        radius = grown;
    }
    bool fresh = FreshHelp();
    if (fresh && centre.a < 11.5)
    {
        // the reach by the noise left: 12 frames' at the radius set, one frame's at 3.5 times it (as many samples under the disc)
        radius = max(radius, min(radius * sqrt(12.0 / max(centre.a, 1.0)), 24.0));
        rings = centre.a < 6.5 ? 3u : 2u;
    }
    float normalPower = character ? 2.0 : 8.0;
    float planeTolerance = (0.01 + 0.004 * d0) * (character ? 3.0 : 1.0);
    float4 sum = centre, sumRight = centreRight;
    float weights = 1.0;
    float4 taps[36]; // with FreshHelp: light and weight, for the outliers below
    uint tapCount = 0u;
    [loop]
    for (uint k = 0u; k < 12u * rings; k++)
    {
        float2 o = ReflDisk[k % 12u];
        if (k >= 24u)
            o = float2(-o.y, o.x) * 0.25; // the innermost (little history only)
        else if (k >= 12u)
            o = float2(o.x * 0.8660254 - o.y * 0.5, o.x * 0.5 + o.y * 0.8660254) * 0.5; // the inner ring: turned 30 degrees, half as far
        o = float2(o.x * cs - o.y * sn, o.x * sn + o.y * cs) * radius;
        int2 q = int2(index) + int2(round(o));
        if (any(q < int2(0, 0)) || any(q >= int2(dims)) || all(q == int2(index)))
            continue;
        float4 v = odd ? ManyHistory1[q] : ManyHistory0[q];
        if (v.a < 0.5)
            continue;
        // 0.10.37: one side of room / character only, as the indirect light's filter keeps it
        float4 qRoom = odd ? AOHistory1[q] : AOHistory0[q];
        if ((qRoom.w < 0.5) != character)
            continue;
        float dq;
        uint2 tq, dd;
        float3 pq = HalfTexelWorld(uint2(q), dq, tq, dd);
        if (dq <= 0.0)
            continue;
        float3 nq = DepthNormal(tq, depthDims, float2(depthDims), bottomUp, pq);
        uint smoothQ = SurfaceNormals[uint2(q)]; // 0.10.49
        if (smoothQ != 0u)
            nq = UnpackNormal(smoothQ);
        float w = exp(-abs(dot(n0, pq - p0)) / planeTolerance) * pow(saturate(dot(n0, nq)), normalPower) *
                  exp(-1.5 * dot(o, o) / (radius * radius));
        if (fresh)
            w *= clamp(min(v.a, 12.0) / min(max(centre.a, 1.0), 12.0), 1.0 / 12.0, 12.0); // by the frames behind each
        float4 vr = odd ? ManyHistory1[uint2(q) + toRight] : ManyHistory0[uint2(q) + toRight];
        sum += v * w;
        sumRight += vr * w;
        weights += w;
        if (fresh && tapCount < 36u)
            taps[tapCount++] = float4(v.rgb, w);
    }
    // one or two texels far brighter than all the others under the disc (a sample drawn with a small probability, shared by its
    // neighbours' reuse) show once in every disc that reaches them: a rosette of specks on a settled surface. Nothing under the
    // disc counts for more than a quarter above its third brightest. The lit side of a shadow's edge has more texels than two
    if (fresh && tapCount >= 6u)
    {
        float first = dot(centre.rgb, LumaWeights), second = 0.0, third = 0.0;
        [loop]
        for (uint a = 0u; a < tapCount; a++)
        {
            float lum = taps[a].w > 0.05 ? dot(taps[a].rgb, LumaWeights) : 0.0;
            if (lum > first)
            {
                third = second;
                second = first;
                first = lum;
            }
            else if (lum > second)
            {
                third = second;
                second = lum;
            }
            else
                third = max(third, lum);
        }
        float most = 1.25 * third;
        float3 over = float3(0.0, 0.0, 0.0);
        if (first > most)
        {
            [loop]
            for (uint c = 0u; c < tapCount; c++)
            {
                float lum = dot(taps[c].rgb, LumaWeights);
                if (lum > most && lum > 1e-6)
                    over += taps[c].rgb * taps[c].w * (1.0 - most / lum);
            }
            float own = dot(centre.rgb, LumaWeights);
            if (own > most && own > 1e-6)
            {
                centre.rgb *= most / own; // the limit below takes the centre's part by this value
                over += (odd ? ManyHistory1[index].rgb : ManyHistory0[index].rgb) - centre.rgb;
            }
            sum.rgb = max(sum.rgb - over, 0.0);
        }
    }
    // 0.10.63: a texel far brighter than its neighbours (a reservoir that drew an unshadowed glow in a penumbra) taken no
    // brighter than twice their mean: its weight of 1 among the taps' kept white specks along the shadows' edges (skin
    // close up, renders\20261102_125332). Only with neighbours enough to tell (their weights at least 2)
    float neighbourWeights = weights - 1.0;
    if (neighbourWeights >= 2.0)
    {
        float3 neighbourMean = (sum.rgb - centre.rgb) / neighbourWeights;
        float lumC = dot(centre.rgb, float3(0.2126, 0.7152, 0.0722));
        float lumN = dot(neighbourMean, float3(0.2126, 0.7152, 0.0722));
        if (lumC > 2.0 * lumN && lumC > 1e-6)
        {
            float keep = 2.0 * lumN / lumC;
            sum.rgb -= centre.rgb * (1.0 - keep); // the light only: the right half (its direction, facing) stays averaged
        }
    }
    ManyOut[index] = float4(sum.rgb / weights, centre.a);
    ManyOut[index + toRight] = sumRight / weights;
}



// ---- 0.9.2: the probe volume

static const int3 ProbeCounts = int3(16, 8, 16);
static const uint ProbeTotal = 2048u, ProbeRaysPer = 64u, ProbeTilesPerRow = 64u;
static const float ProbeRayLength = 40.0;

int3 PositiveMod(int3 a, int3 n)
{
    return ((a % n) + n) % n;
}

int3 ProbeSlotCoords(uint probe)
{
    return int3(int(probe % 16u), int((probe / 16u) % 8u), int(probe / 128u));
}

uint ProbeOfSlot(int3 slot)
{
    return uint(slot.x + 16 * (slot.y + 8 * slot.z));
}

// the probes sit on a world lattice; the volume scrolls with the characters, each slot holding the cell of the volume that
// falls on it (cell mod counts), so a move only resets the probes of the cells newly inside
int3 ProbeCellOfSlot(int3 slot)
{
    int3 base = int3(ProbeVolume.xyz);
    return base + PositiveMod(slot - PositiveMod(base, ProbeCounts), ProbeCounts);
}

float2 OctEncode(float3 n)
{
    n /= max(abs(n.x) + abs(n.y) + abs(n.z), 1e-6);
    float2 e = n.xy;
    if (n.z < 0.0)
        e = (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    return e;
}

float3 OctDecode(float2 e)
{
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return normalize(n);
}

// ray j of every probe this frame: a spherical Fibonacci point set, turned by the frame's random rotation
float3 ProbeRayDirection(uint j)
{
    float z = 1.0 - (2.0 * float(j) + 1.0) / float(ProbeRaysPer);
    float r = sqrt(saturate(1.0 - z * z));
    float phi = float(j) * 2.3999632;
    float3 d = float3(r * cos(phi), r * sin(phi), z);
    return normalize(float3(dot(ProbeRotation[0].xyz, d), dot(ProbeRotation[1].xyz, d), dot(ProbeRotation[2].xyz, d)));
}

// a tile's border texel copies an interior texel (octahedral wrap), so bilinear reads across the edge are right
uint2 BorderSource(uint2 l, uint size)
{
    uint last = size + 1u;
    bool edgeX = l.x == 0u || l.x == last, edgeY = l.y == 0u || l.y == last;
    if (edgeX && edgeY)
        return uint2(l.x == 0u ? size : 1u, l.y == 0u ? size : 1u);
    if (l.y == 0u)
        return uint2(size + 1u - l.x, 1u);
    if (l.y == last)
        return uint2(size + 1u - l.x, size);
    if (l.x == 0u)
        return uint2(1u, size + 1u - l.y);
    if (l.x == last)
        return uint2(size, size + 1u - l.y);
    return l;
}

[shader("raygeneration")]
void ProbeRayGen()
{
    uint2 index = DispatchRaysIndex().xy; // x the ray, y the probe
    int3 cell = ProbeCellOfSlot(ProbeSlotCoords(index.y));
    float3 origin = float3(cell) * ProbeVolume.w;
    float3 direction = ProbeRayDirection(index.x);
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = direction;
    ray.TMin = 0.0;
    ray.TMax = ProbeRayLength;
    Payload p = NewPayload(-1.0);
    // 0.9.3: see-through geometry met as solid (no any-hit calls) and characters left out: a probe in or by a character
    // ran an any-hit per hair card along each of its rays (a second Free H with a long-haired heroine hung the GPU here,
    // device removed). The probes hold the light of the surroundings; characters are small and move
    TraceThroughGaps(ray, RAY_FLAG_FORCE_OPAQUE, MaskSeen & ~MaskCharacters, p, 3u);
    float4 result = float4(EscapedSky(origin, direction, float3(0.0, 0.0, 0.0)), ProbeRayLength * 2.0);
    if (p.T >= 0.0)
    {
        GeometryRecord g = Geometries[p.Record];
        if ((p.Instance & 0x80000000u) != 0u && g.Texture == NoTexture && g.Transmission <= 0.0)
            result = float4(0.0, 0.0, 0.0, -p.T * 0.2); // a back face: inside something
        else
        {
            float3 hit = origin + direction * p.T;
            float3 n = p.Normal != 0u ? UnpackNormal(p.Normal) : -direction;
            float xi = float(HashTexel(uint2(index.x * 7919u + index.y, uint(AOParams.w))) & 0xFFFFu) / 65536.0;
            // 0.9.87: not the probes' own light on the frame they start afresh (the last map's light came back through it)
            float3 light = RoomDirect(hit, n, (g.Kind >> 8) & 31u, xi) + (ProbeParams.w > 0.5 ? float3(0.0, 0.0, 0.0) : ProbeIrradianceAtLive(hit, n, direction) * Bounce.w);
            result = float4(min(BounceAlbedo(p) * light + BounceGlow(p, hit), Unified.z), p.T); // 0.10.34: BounceGlow
        }
    }
    ProbeRays[index] = result;
}

// which cell each probe holds now, whether it is new there (its tiles start afresh) or inside geometry (left out)
[shader("raygeneration")]
void ProbeStateRayGen()
{
    uint probe = DispatchRaysIndex().x;
    int3 cell = ProbeCellOfSlot(ProbeSlotCoords(probe));
    uint4 state = ProbeState[uint2(probe, 0)];
    bool fresh = any(asint(state.xyz) != cell) || (state.w >> 8) != 0xA5C3E1u;
    uint backs = 0u, gone = 0u;
    for (uint j = 0; j < ProbeRaysPer; j++)
    {
        float a = ProbeRays[uint2(j, probe)].a;
        if (a < 0.0)
            backs++;
        else if (a > ProbeRayLength * 1.5)
            gone++;
    }
    bool inside = backs * 4u > ProbeRaysPer;
    // 0.9.86: on an indoor map a probe two fifths of whose rays leave the building is outside it (beyond its walls, or over
    // its ceiling where the roof is missing): left out as one inside geometry is. Such probes saw the sky (scaled with the
    // room's lights) and their light came through the thin walls and the ceiling: white bands along the tops of the walls
    // and down the pillars of the souvenir shop
    // and one outside the building's footprint or over its roof (dark there: nothing outside an indoor map is lit)
    float3 at = float3(cell) * ProbeVolume.w;
    if (IndoorCap.z > 0.5 && (gone * 10u > ProbeRaysPer * 3u || any(at.xz < IndoorRect.xy) || any(at.xz > IndoorRect.zw) ||
                              at.y > IndoorCap.x || at.y < IndoorCap.y))
        inside = true;
    ProbeState[uint2(probe, 0)] = uint4(asuint(cell), (inside ? 1u : 0u) | (fresh ? 2u : 0u) | (0xA5C3E1u << 8));
}

[shader("raygeneration")]
void ProbeIrradianceRayGen()
{
    uint2 texel = DispatchRaysIndex().xy;
    uint2 tile = texel / 10u;
    uint probe = tile.y * ProbeTilesPerRow + tile.x;
    uint2 source = BorderSource(texel - tile * 10u, 8u);
    float3 n = OctDecode((float2(source) - 0.5) / 8.0 * 2.0 - 1.0);
    float3 sum = float3(0.0, 0.0, 0.0);
    float total = 0.0;
    for (uint j = 0; j < ProbeRaysPer; j++)
    {
        float w = max(0.0, dot(n, ProbeRayDirection(j)));
        if (w <= 0.0)
            continue;
        sum += ProbeRays[uint2(j, probe)].rgb * w;
        total += w;
    }
    float3 value = total > 1e-4 ? sum / total : float3(0.0, 0.0, 0.0);
    bool fresh = (ProbeState[uint2(probe, 0)].w & 2u) != 0u || ProbeParams.w > 0.5;
    // 0.9.87: a big change followed fast, as RTXGI's DDGI does (its irradiance threshold): a map arriving, a lamp coming on,
    // stale light leaving. At 0.97 a frame the souvenir shop's light took ten seconds to settle after the map loaded (a
    // room's lamps seen coming up slowly); the noise of a frame's rays (well under a third) keeps the memory
    float3 previous = ProbeIrradiance[texel].rgb * HistoryScale();
    float lumNew = dot(value, LumaWeights), lumOld = dot(previous, LumaWeights);
    float change = abs(lumNew - lumOld) / max(max(lumNew, lumOld), 1e-6);
    float memory = lerp(ProbeParams.y, min(ProbeParams.y, 0.5), smoothstep(0.35, 0.75, change));
    ProbeIrradiance[texel] = float4(fresh ? value : lerp(value, previous, memory), 1.0);
}

[shader("raygeneration")]
void ProbeDistanceRayGen()
{
    uint2 texel = DispatchRaysIndex().xy;
    uint2 tile = texel / 18u;
    uint probe = tile.y * ProbeTilesPerRow + tile.x;
    uint2 source = BorderSource(texel - tile * 18u, 16u);
    float3 n = OctDecode((float2(source) - 0.5) / 16.0 * 2.0 - 1.0);
    float2 sum = float2(0.0, 0.0);
    float total = 0.0;
    for (uint j = 0; j < ProbeRaysPer; j++)
    {
        float w = pow(max(0.0, dot(n, ProbeRayDirection(j))), 50.0);
        if (w <= 1e-6)
            continue;
        float d = min(abs(ProbeRays[uint2(j, probe)].a), ProbeRayLength);
        sum += float2(d, d * d) * w;
        total += w;
    }
    bool fresh = (ProbeState[uint2(probe, 0)].w & 2u) != 0u || ProbeParams.w > 0.5;
    if (total <= 1e-6)
    {
        if (fresh)
            ProbeDistance[texel] = float2(ProbeRayLength, ProbeRayLength * ProbeRayLength);
        return;
    }
    float2 value = sum / total;
    ProbeDistance[texel] = fresh ? value : lerp(value, ProbeDistance[texel], ProbeParams.y);
}

// 0.10.18: copies of the probes' irradiance and distance made after this frame's update, read through the sampler
// (bilinear in hardware). The indirect light, the reflections and the air read the probes at every hit: 8 probes x 9 loads
// from the UAVs cost about 8 ms of the forest's indirect light. The probes' own rays (before the update) read the UAVs
Texture2D<float4> ProbeIrradianceView : register(t0, space8);
Texture2D<float2> ProbeDistanceView : register(t1, space8);

float3 ProbeTileIrradianceFiltered(uint probe, float3 d)
{
    float2 pos = float2(probe % ProbeTilesPerRow, probe / ProbeTilesPerRow) * 10.0 + 1.0 + (OctEncode(d) * 0.5 + 0.5) * 8.0;
    uint w, h;
    ProbeIrradianceView.GetDimensions(w, h);
    return ProbeIrradianceView.SampleLevel(AlphaSampler, pos / float2(w, h), 0.0).rgb;
}

float2 ProbeTileDistanceFiltered(uint probe, float3 d)
{
    float2 pos = float2(probe % ProbeTilesPerRow, probe / ProbeTilesPerRow) * 18.0 + 1.0 + (OctEncode(d) * 0.5 + 0.5) * 16.0;
    uint w, h;
    ProbeDistanceView.GetDimensions(w, h);
    return ProbeDistanceView.SampleLevel(AlphaSampler, pos / float2(w, h), 0.0);
}

// bilinear in a probe's tile (size interior texels plus borders), in direction d
float3 ProbeTileIrradiance(uint probe, float3 d)
{
    float2 pos = float2(probe % ProbeTilesPerRow, probe / ProbeTilesPerRow) * 10.0 + 1.0 + (OctEncode(d) * 0.5 + 0.5) * 8.0 - 0.5;
    int2 i0 = int2(floor(pos));
    float2 f = pos - float2(i0);
    float3 a = ProbeIrradiance[i0].rgb, b = ProbeIrradiance[i0 + int2(1, 0)].rgb;
    float3 c = ProbeIrradiance[i0 + int2(0, 1)].rgb, e = ProbeIrradiance[i0 + int2(1, 1)].rgb;
    return lerp(lerp(a, b, f.x), lerp(c, e, f.x), f.y);
}

float2 ProbeTileDistance(uint probe, float3 d)
{
    float2 pos = float2(probe % ProbeTilesPerRow, probe / ProbeTilesPerRow) * 18.0 + 1.0 + (OctEncode(d) * 0.5 + 0.5) * 16.0 - 0.5;
    int2 i0 = int2(floor(pos));
    float2 f = pos - float2(i0);
    float2 a = ProbeDistance[i0], b = ProbeDistance[i0 + int2(1, 0)];
    float2 c = ProbeDistance[i0 + int2(0, 1)], e = ProbeDistance[i0 + int2(1, 1)];
    return lerp(lerp(a, b, f.x), lerp(c, e, f.x), f.y);
}

// the light arriving at a surface point with normal n from everything around it (cosine-weighted mean, as the indirect
// light's rays measure it): the eight probes round it, weighted by distance, by facing the surface's side, and by whether
// they see the point (Chebyshev on their distance tiles, so light does not leak through walls)
float3 ProbeIrradianceAt(float3 position, float3 normal, float3 incoming)
{
    float covered;
    return ProbeIrradianceCover(position, normal, incoming, covered, true);
}

// the probes' own rays, before this frame's update: the live textures
float3 ProbeIrradianceAtLive(float3 position, float3 normal, float3 incoming)
{
    float covered;
    return ProbeIrradianceCover(position, normal, incoming, covered, false);
}

// 0.9.34: covered = 1 where valid probes answered, 0 outside the volume or where its probes are still new
// 0.10.51: incoming the direction of the ray that met the point (towards it)
float3 ProbeIrradianceCover(float3 position, float3 normal, float3 incoming, out float covered, bool filtered)
{
    covered = 0.0;
    if (ProbeParams.x < 0.5)
        return float3(0.0, 0.0, 0.0);
    float spacing = ProbeVolume.w;
    // 0.10.51: the point the probes are asked about moved off the surface along its normal and towards where it is seen
    // from (Majercik, Marrs, Spjut, McGuire 2021, "Scaling Probe-Based Real-Time Dynamic Global Illumination for
    // Production", JCGT 10(2): 0.2 normal + 0.8 view, here within 0.3 of the spacing as 0.9.2's normal-only offset). Along
    // the normal alone a point under the eaves or by a wall was judged from a cell that reaches through the wall, and
    // the probes on the far side, in the open, answered (the bedroom 0.22 stops, the minshuku's eaves a stop over the
    // reference). Seen from behind (a ray met its back): the normal alone, as before
    float3 toViewer = -incoming;
    float3 surfaceBias = dot(toViewer, normal) > 0.05 ? normal * 0.2 + toViewer * 0.8 : normal;
    float3 biased = position + surfaceBias * (0.3 * spacing);
    float3 g = biased / spacing;
    int3 c0 = int3(floor(g));
    float3 a = g - float3(c0);
    int3 base = int3(ProbeVolume.xyz);
    float3 sum = float3(0.0, 0.0, 0.0);
    float weights = 0.0;
    [unroll]
    for (int i = 0; i < 8; i++)
    {
        int3 offset = int3(i & 1, (i >> 1) & 1, (i >> 2) & 1);
        int3 cell = c0 + offset;
        if (any(cell < base) || any(cell >= base + ProbeCounts))
            continue;
        uint probe = ProbeOfSlot(PositiveMod(cell, ProbeCounts));
        uint4 state = ProbeState[uint2(probe, 0)];
        if (any(asint(state.xyz) != cell) || (state.w >> 8) != 0xA5C3E1u || (state.w & 1u) != 0u)
            continue;
        float3 probePosition = float3(cell) * spacing;
        float3 tri = lerp(1.0 - a, a, float3(offset));
        float w = tri.x * tri.y * tri.z;
        float3 toProbe = probePosition - biased;
        float len = length(toProbe);
        float3 dirToProbe = len > 1e-4 ? toProbe / len : normal;
        float wrap = (dot(dirToProbe, normal) + 1.0) * 0.5;
        w *= wrap * wrap + 0.2;
        float2 moments = filtered ? ProbeTileDistanceFiltered(probe, -dirToProbe) : ProbeTileDistance(probe, -dirToProbe);
        float mean = moments.x;
        float variance = abs(moments.y - mean * mean);
        if (len > mean)
        {
            float diff = len - mean;
            float chebyshev = variance / max(variance + diff * diff, 1e-6);
            w *= max(chebyshev * chebyshev * chebyshev, 0.0);
        }
        w = max(w, 1e-6);
        if (w < 0.2)
            w *= w * w / 0.04;
        sum += (filtered ? ProbeTileIrradianceFiltered(probe, normal) : ProbeTileIrradiance(probe, normal)) * w;
        weights += w;
    }
    if (weights > 1e-5)
    {
        covered = 1.0;
        return sum / weights;
    }
    // 0.9.34: no uniform light in place of the probes (0.9.33's sky-and-ground colour x 0.7 was an ambient term: flat shade,
    // blue-grey far off, and a bright flash each time the camera moved and new probes were not ready)
    return float3(0.0, 0.0, 0.0);
}

[shader("miss")]
void Miss(inout Payload payload)
{
    payload.T = -1.0;
}

[shader("miss")]
void ShadowMiss(inout Payload payload)
{
    payload.T = -1.0;
}

// 0.9.1: a surface that lets light through (glass, leaves): a shadow ray (it accepts its first hit) carries on with that
// part of the light; other rays see it, unless it is nearly clear (glass)
void PassesLight(inout Payload payload, GeometryRecord g, bool spent)
{
    if (g.Transmission <= 0.0 || spent || PerfParams.x < 0.5)
        return;
    if ((RayFlags() & RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH) != 0u)
    {
        payload.Bary.x *= g.Transmission;
        // 0.9.2: below a tenth it ends there (two leaves deep): each further layer is another any-hit call
        if (payload.Bary.x > 0.1)
            IgnoreHit();
    }
    else if (g.Transmission >= 0.85)
        IgnoreHit();
}

// cut-out geometry (see GeometryRecord): the texture alpha at the hit decides whether it blocks the ray; 0.9.1: and
// surfaces that let light through
[shader("anyhit")]
void SceneAnyHit(inout Payload payload, in BuiltInTriangleIntersectionAttributes attributes)
{
    GeometryRecord g = Geometries[InstanceID() + GeometryIndex()];
    // 0.9.23: at most 64 any-hit calls let a ray on (payload.Primitive counts them during the traversal; the closest-hit
    // shader writes it afterwards): beyond that the ray stops where it is. A sun shadow ray through a 100 m forest of
    // cut-out cards called any-hit for every card it crossed; a frame passed 2 s and the GPU was reset (map change to the
    // pool, 0.9.22 with the trees cut out again and the room traced to 100 m)
    payload.Primitive++;
    bool spent = payload.Primitive > 64u;
    if (g.Texture == NoTexture)
    {
        PassesLight(payload, g, spent);
        return;
    }
    uint3 corners = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + PrimitiveIndex() * 3u) * 4u);
    ByteAddressBuffer uvs = MeshUVs[NonUniformResourceIndex(g.MeshSlot)];
    float2 uv0 = asfloat(uvs.Load2(corners.x * 8u));
    float2 uv1 = asfloat(uvs.Load2(corners.y * 8u));
    float2 uv2 = asfloat(uvs.Load2(corners.z * 8u));
    float2 b = attributes.barycentrics;
    float2 uv = (uv0 * (1.0 - b.x - b.y) + uv1 * b.x + uv2 * b.y) * g.ST.xy + g.ST.zw;
    float alpha = AlphaTextures[NonUniformResourceIndex(g.Texture)].SampleLevel(AlphaSampler, uv, 0.0) * g.AlphaScale;
    if (alpha < g.Cutoff && !spent)
        IgnoreHit();
    PassesLight(payload, g, spent);
}

[shader("closesthit")]
void ClosestHit(inout Payload payload, in BuiltInTriangleIntersectionAttributes attributes)
{
    payload.T = RayTCurrent();
    // 0.9.2: bit 31 a back face (probes inside geometry see mostly back faces)
    payload.Instance = InstanceIndex() | (HitKind() == HIT_KIND_TRIANGLE_BACK_FACE ? 0x80000000u : 0u);
    payload.Bary = attributes.barycentrics;
    payload.Record = InstanceID() + GeometryIndex();
    payload.Primitive = PrimitiveIndex();
    // 0.7.1: on the room, the triangle's normal in the world, facing where the ray came from
    payload.Normal = 0;
    GeometryRecord g = Geometries[payload.Record];
    if ((g.Kind & 4u) != 0u && g.MeshSlot != NoTexture)
    {
        uint3 corners = MeshIndices[NonUniformResourceIndex(g.MeshSlot)].Load3((g.FirstIndex + PrimitiveIndex() * 3u) * 4u);
        ByteAddressBuffer positions = MeshPositions[NonUniformResourceIndex(g.MeshSlot)];
        float3x4 toWorld = ObjectToWorld3x4();
        float3 p0 = mul(toWorld, float4(asfloat(positions.Load3(corners.x * 12u)), 1.0));
        float3 p1 = mul(toWorld, float4(asfloat(positions.Load3(corners.y * 12u)), 1.0));
        float3 p2 = mul(toWorld, float4(asfloat(positions.Load3(corners.z * 12u)), 1.0));
        float3 n = cross(p1 - p0, p2 - p0);
        if (dot(n, n) > 1e-20)
        {
            n = normalize(n);
            // 0.9.63: which side the ray met is the triangle's to say (0.9.52 - 0.9.62 asked the smooth normal: at a
            // silhouette it leans past the ray, the flip turned it into the body, and the reflection rays left from inside
            // it: a white line round every character in the reflections)
            float3 rayDirection = WorldRayDirection();
            bool backFace = dot(n, rayDirection) > 0.0;
            if (backFace)
                n = -n;
            // 0.9.52: the smooth normal: the vertex normals the bridge made (after the positions in the same buffer),
            // interpolated, to the world by the inverse transpose; kept where it agrees with the triangle (a chrome ball
            // mirrored the world in facets)
            uint bytes;
            positions.GetDimensions(bytes);
            uint normalsAt = bytes / 2u;
            if (normalsAt >= (max(corners.x, max(corners.y, corners.z)) + 1u) * 12u)
            {
                float2 b = attributes.barycentrics;
                float3 ns = asfloat(positions.Load3(normalsAt + corners.x * 12u)) * (1.0 - b.x - b.y) +
                            asfloat(positions.Load3(normalsAt + corners.y * 12u)) * b.x +
                            asfloat(positions.Load3(normalsAt + corners.z * 12u)) * b.y;
                ns = mul(ns, (float3x3)WorldToObject3x4());
                if (dot(ns, ns) > 1e-12)
                {
                    ns = normalize(backFace ? -ns : ns);
                    if (dot(ns, n) > 0.25)
                    {
                        // a smooth normal still turned away from the ray (a silhouette): bent until it just faces it
                        float away = dot(ns, rayDirection);
                        if (away > -0.02)
                            ns = normalize(ns - rayDirection * (away + 0.02));
                        n = ns;
                    }
                }
            }
            payload.Normal = PackNormal(n);
        }
    }
}

// ---- stage 2 (the skin line, docs/skin/设计提案.md milestone 2): the light through thin skin. Against the light an ear, a
// finger, the wing of a nose glows red: the light entering on the far side crosses a few millimetres of skin and comes out on
// the side the camera sees. Per half-size texel, deterministic (no random numbers: the result is as steady as the geometry):
// the camera's ray to the surface (only a character goes on: Geometries[].Kind bit 0 clear), then for each of lights 0 - 3
// that lies behind that surface (n.l < 0.1) a ray inside the character towards the light (the characters' solid meshes) to
// where it leaves them, at most 6 cm on (a back face first: the skin's far side; a front face or nothing: no way through), and
// a shadow ray from there to the light. What gets through: the light on the far side (RoomLight, the normal there facing the
// light) x what reaches it x what diffuses through t mm of skin relative to what the skin reflects (the unified shader
// multiplies it by the skin's own colour, its diffuse reflectance): steady diffusion through a slab with extrapolated
// boundaries (the multipole model of Donner & Jensen 2005 under even light: the 1D Green's function), the transmitted over
// the reflected flux of the same source: T / R = sinh(k z0') e^(k z0') / sinh(k (t + 2 zb)), k = 1 / the diffuse mean free
// path (SkinParams.yzw), z0' = z0 + zb, z0 = 1 / sigma_t' the first scattering's depth (SkinSlab0), zb = 2 A D the
// extrapolated boundary (SkinSlab1); the entry Fresnel and the scattering albedo cancel. Jensen et al. 2001's measured skin1
// (sigma_a 0.032 / 0.17 / 0.48, sigma_s' 0.74 / 0.88 / 1.01 per mm, ior 1.4): through 4 mm of ear 0.61 / 0.21 / 0.02, 1 cm of
// finger 0.12 of the red, 2 cm of torso 0.008, 4 cm nothing. Before: e^(-t / l) alone (no boundaries, nothing to compare
// with); the first version took the reflectance profile's share beyond t (1/4 e^(-t/d) + 3/4 e^(-t/3d)): 2 cm of torso let
// 11 % of the red through, hard-edged orange patches on the shaded side of a body under a lamp (20261101_195138).
// One TraceRay call site (a loop over the three kinds of ray: every inlined call site splits the shader in the driver's
// compiler, 0.10.22). Out: rgb the light through (the lights' units, as lights 4 - 15), a 1 where a character was met.
RWTexture2D<float4> SkinTransOut : register(u1, space10); // u0 space10 is the motion (0.10.42)

// log(sinh(x)) without overflow (x > 0): sinh's own form up to 10, x - ln 2 beyond
float3 SkinLogSinh(float3 x)
{
    float3 big = step(10.0, x);
    return big * (x - 0.6931472) + (1.0 - big) * log(sinh(clamp(x, 1e-4, 10.0)));
}

// the slab's transmitted over reflected flux through t mm (see above). Diffusion holds from about two scattering depths on
// (t >= 2 z0); thinner, the light is blended from all of it (no slab) to the model's value at 2 z0, falling steadily (a
// clamp of the source's depth at half the slab instead made 2 mm let more red through than 1 mm)
// 2026-11-12 (the intimate line's finding: thin flaps of the mesh - the labia minora, an ear's rim, a finger's web - glowed
// nearly white against the light around): a part of the body has skin on both its faces, so nothing is thinner than two layers
// of it - the skin (epidermis and dermis) 1 - 2 mm over most of the body (实测), 1 mm a face here. A mesh thinner than that is
// the model's simplification, not tissue; measured across it, a few tenths of a millimetre let the light through untinted
static const float SkinThinnestMm = 2.0;
// a gap between two parts of the body narrower than this is a crease: the light around hardly gets in (the exit's openness rays
// reach 4 cm), so a chord through thin skin goes on through what lies across it (SkinTransmissionRayGen, phase 4); wider, the
// light around gets in from the sides and the exit's openness takes it
static const float SkinCreaseGap = 0.015;

float3 SkinSlabThroughOf(float t, float3 meanFreePath, float3 z0, float3 zb)
{
    t = max(t, SkinThinnestMm);
    float3 k = 1.0 / meanFreePath;
    z0 = max(z0, 1e-3);
    zb = max(zb, 1e-3);
    float3 thinnest = 2.0 * z0;
    float3 tt = max(float3(t, t, t), thinnest);
    float3 source = z0 + zb;
    float3 logRatio = SkinLogSinh(k * source) + k * source - SkinLogSinh(k * (tt + 2.0 * zb));
    float3 ratio = saturate(exp(min(logRatio, 0.0)));
    return lerp(float3(1.0, 1.0, 1.0), ratio, saturate(t / thinnest));
}

// skin's (SkinSlab0 / SkinSlab1); the tissue's own where the pre-pass says lips, cleft skin or mucosa: SkinTransmissionRayGen
float3 SkinSlabThrough(float t, float3 meanFreePath)
{
    return SkinSlabThroughOf(t, meanFreePath, SkinSlab0.xyz, SkinSlab1.xyz);
}

// the skin's diffuse albedo from the same coefficients as the slab (Jensen et al. 2001's R_d for a half-space): with s = z0 / l
// (l the diffuse mean free path, 1 / sigma_tr) the reduced albedo is 1 - s^2 / 3 and sqrt(3 (1 - albedo')) = s; A = 3 zb / (2 z0)
// from zb = 2 A D, D = z0 / 3. skin1: about 0.44 / 0.23 / 0.13
float3 SkinDiffuseAlbedoOf(float3 meanFreePath, float3 z0, float3 zb)
{
    z0 = max(z0, 1e-3);
    zb = max(zb, 1e-3);
    float3 sr = z0 / meanFreePath;
    float3 albedo = saturate(1.0 - sr * sr / 3.0);
    float3 A = 1.5 * zb / z0;
    return saturate(0.5 * albedo * (1.0 + exp(-4.0 / 3.0 * A * sr)) * exp(-sr));
}

[shader("raygeneration")]
void SkinTransmissionRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    float3 through = float3(0.0, 0.0, 0.0);
    float met = 0.0;
    float nearF = 0.0; // 2026-11-13: the crease's enclosure (phase 5 below)
    float3 origin, depthNormal, tangent, bitangent;
    uint hash;
    if (SkinParams.x > 0.5 && HalfTexelSurface(index, origin, depthNormal, tangent, bitangent, hash))
    {
        float distance;
        uint2 texel, depthDims;
        float3 world = HalfTexelWorld(index, distance, texel, depthDims);
        float3 toSurface = world - CameraPos.xyz;
        float len = length(toSurface);
        float3 view = toSurface / max(len, 1e-4);
        uint lights = min(uint(RoomParams.x + 0.5), 4u);
        float3 meanFreePath = max(SkinParams.yzw, 1e-3);
        float3 slabZ0 = SkinSlab0.xyz, slabZb = SkinSlab1.xyz; // the tissue's (set at the camera's hit)
        // 0 the camera's ray, 4 straight through (-n), 1 through the character towards a light, 2 from where it leaves to the
        // light, 3 how open a chord's exit is (the light around there, per chord since 2026-11-12)
        uint phase = 0u;
        uint light = 0u;
        float3 x = world, n = depthNormal, toLight = float3(0.0, 1.0, 0.0), exitPosition = world, exitNormal = depthNormal;
        float lightDistance = 1e4, crossed = 0.0;
        // 2026-11-11 the far side is the same mesh's (seen: on looks 2 and 3 the bikini's string on her back showed through
        // the front of her waist as a pale band, one arc with the string where it is seen). The ray inside took the first back
        // face of any character mesh as the skin's far side; a string or strap sunk a few millimetres into the body (as cards'
        // clothes are) is a back face too, seen from inside, so the light went "through" a few millimetres of skin at once. The
        // exit is now a back face of the mesh the camera's ray met; any other mesh on the way is passed (along: how far the ray
        // inside has got, at most 6 cm in all). Up to 4 more steps for such meshes over the 10 (1 + 2 per light + the light
        // around's 1)
        uint entry = 0u;
        float along = 0.0;
        // 2026-11-12 (the intimate line's finding: the labia minora glowed in the light around, the same anywhere a thin part's
        // far side lies in one of the body's own creases - the armpit, between the fingers, under a breast on the chest, the
        // groin): the probes' light is the room's at that place (their visibility stops at walls, not at the body's own folds),
        // and an exit tucked between thighs or labia was given the open room's light. Now 8 rays from the exit, 50 degrees off its
        // normal all round (the cosine-weighted hemisphere's mean angle; fixed directions: no grain), 4 cm: how open it is (a hit
        // at d counts d / 4 cm: no steps), and what is not open sends back the probes' light off the crease's walls - the body's
        // skin - per channel by its albedo, as GTAO's multi-bounce fit (Jimenez et al. 2016) does. 8 more steps
        uint gather = 0u;
        float open = 0.0;
        // 2026-11-13 (the intimate line on the merged build: the labia minora's inner sides chocolate brown, the chroma in the cleft
        // halved; skin debug view 1 all but black there): light that enters a crease bounces between its walls, each time once
        // more of the tissue's colour. The traced indirect light has the first bounce off the walls (by the card's drawn colour);
        // what it lacks of the series is the skin pre-pass's (Skin/KKPSkinIrradiance.cginc: the light around times
        // 1 / (1 - rho F) since r5 of 2026-11-14 against the reference, KKSUSkin.cginc KKSU_SkinCreaseSeries). F: the share of the
        // hemisphere that sees the same mesh close
        // by, a view factor - 4 rays at the cosine-weighted hemisphere's mean cosine (2/3: 48.2 degrees off the normal), each
        // the closest hit, one on this mesh within 2 cm counting 1, fading to 0 at 4 cm (a gap wider than that is lit from the
        // room on its own; other meshes - clothes, a bed - do not count, nor this mesh behind them). Handed over in the output's
        // alpha: 1 + F / 4 where the rays met a character - the Forward pass's own read of this texture weights its texels by
        // alpha as before (1 where there is no crease, at most 1.25 in one), the pre-pass decodes F. Only while SkinSlab1.w is
        // set (the anime-plus series reads it; off in the realistic styles): 4 more steps, else none. Skin debug view 28 shows F
        uint near = 0u;
        float nearSeen = 0.0;
        // 2026-11-12 (debug view 4 of a back-lit hand: a thin yellow-white rim along every finger's outline, red inside): the
        // light's way through was measured from 0.5 mm under the surface, and near an outline that chord only grazes the edge of
        // the finger - a millimetre or two, nearly untinted - while the light that diffuses to that point has come through far
        // more. The diffusion's source lies a scattering depth z0 under the surface (the dipole, Donner & Jensen 2005; Jimenez
        // et al. 2010 shrink the position along the normal before measuring the same way): the lights' chords now start there,
        // at most 0.4 of the part's own thickness straight through (-n, phase 4, first: a thin flap keeps its start inside it),
        // and the depth is added back to the slab's thickness. The light around then uses that same straight chord (no second
        // ray). Phase 4 is one step more (and the meshes it passes)
        float inset = 0.0005, straight = 0.0;
        // 2026-11-12 (skin debug views 22 / 23 of a back-lit hand: the rim along the fingers' outlines was all the light around's,
        // its one chord straight through running out at the outline - the normal there still faces the eye, -n goes along the
        // view and crosses a sliver): the light around arrives on the far side from every direction and diffuses through, so
        // what comes through is the slab's transmittance averaged over the ways in - the local thickness of translucency by
        // inverted ambient occlusion (Barre-Brisebois & Bouchard 2011): -n and four more chords 45 degrees round it, each
        // T(its length) (none out within 6 cm: nothing), averaged. A sliver at an outline is one thin way among thick ones. The
        // light that arrives is still the straight chord's exit's (its openness, below). 4 more steps and their meshes
        uint chord = 0u;
        // 2026-11-12 (the intimate line on the merged build, nine cards: the labia minora of two body meshes glowed amber;
        // the light through thin skin is bounded by the body round it, it does not come out of nothing): a chord stopped at the first
        // place it left the skin, and a labium's far side faces the other labium, the labia majora, across a few millimetres - the
        // light there would itself have had to come through that tissue. Now a chord that leaves the body and meets it again across
        // a gap narrower than SkinCreaseGap goes on through it, the tissue's lengths added, until it reaches the open (nothing within
        // the gap) or 6 cm; still inside at 6 cm, none comes through. The same for any crease: fingers pressed together, an arm
        // against the side, a breast on the chest. inside / tissue: where the chord is and the tissue it has crossed; chordExit: where
        // it last left the skin
        bool inside = true;
        float tissue = 0.0;
        float3 chordExit = world, chordNormal = depthNormal;
        // 2026-11-12 (the labia minora on the cards after the crease fix still amber; skin debug views 22 / 23: the
        // glow was all the light around's, and the straight chord had crossed 2 cm and more): the light around was taken at the
        // straight chord's exit alone (its probes' light, openness, facing) and multiplied by the five chords' mean transmittance.
        // Through a labium the straight chord goes on across the cleft into the other side and leaves 2 - 6 cm on, in the open
        // room's light; a chord 45 degrees round it leaves the 2 mm flap at once into the cleft, nearly untinted - and was given
        // that far exit's light: light from where it does not reach. Each chord that leaves now takes the light around at its
        // own exit: the probes' there, its openness (4 rays, 50 degrees off its normal, azimuths turned a quarter step per chord:
        // the five exits' 20 rays cover more ways than one exit's 8) and facing, times its own transmittance; a chord that lets
        // less than 0.2 % through skips its rays (a thick part's chords: no cost). chordT: the transmittance of the chord whose
        // exit is gathered; ambientWeight / ambientSeen: debug view 23
        float3 chordT = float3(0.0, 0.0, 0.0);
        // 2026-11-12 (the vulva still looked a little amber; what was left of the labia's glow was yellow-orange): what
        // comes out is the slab's transmitted over reflected flux, and the unified shader multiplied it by the card's paint, taking
        // the paint for the reflectance. Up to two scattering depths (the 2 mm floor) T / R is near 1 in every channel however
        // strongly it absorbs (at t = 2 z0 it is 1 / (1 + e^(-2 k (z0 + zb)))), so the light came through in the paint's hue: a
        // maroon labium or a peach ear lit from behind in its own colour, yellow to amber. Through tissue it is the tissue that
        // colours the light - its blood, its melanin: T is T / R times the tissue's own diffuse reflectance (its measured
        // optics, SkinDiffuseAlbedoOf; skin1 0.44 / 0.23 / 0.13, mucosa about 0.49 / 0.08 / 0.07: red). The light now carries
        // that reflectance's hue (over its luminance), and the shaders take only the paint's lightness (KKSU_ThroughHueOff): a
        // pale card's thin skin lets more through than a dark one's, in the hue of the tissue, not of the paint
        float3 throughHue = float3(1.0, 1.0, 1.0);
        float ambientSeen = 0.0, ambientWeight = 0.0;
        // 2026-11-12 (after the per-chord light around, the back-lit hand's neck and chest took orange patches, triangle by
        // triangle, with five chords and none with one, skin debug view 24; debug view 27: half the chords there "out into the
        // open"): a chord left the skin at the first back face of the mesh and called it the open when nothing of the body came
        // within the crease's width. A body mesh has surfaces inside it - seams, overlapping layers, the inner faces of folds -
        // and a millimetre under the skin such a face's back took the chord "out" into what is still the body, 2 mm through.
        // Before, the light around came only through the straight chord's exit, and it hid this. Whether the chord is out is
        // what it meets next of the same mesh, however far (up to 1 m): a front face - it is outside (within the crease's width
        // the body again: on through it; farther: the open); a back face - it never left, the way since is tissue and that face
        // is the exit to try next; nothing - the open. Skin debug view 26: as before (only as far as the crease's width, a back
        // face there taken for the open); 27: how the chords ended - r out into the open, b none through, g met such an inner
        // surface on the way, each a fifth
        bool parity = abs(SkinSlab0.w - 6.0) > 0.5;
        float creaseGap = abs(SkinSlab0.w - 5.0) < 0.5 ? 0.0 : SkinCreaseGap; // skin debug view 25: no going on across creases
        float exitAlong = 0.0;
        bool innerSurface = false;
        float3 chordEnds = float3(0.0, 0.0, 0.0);
        bool ambientOn = ProbeParams.x > 0.5 && abs(SkinSlab0.w - 1.0) > 0.5; // skin debug view 21: the lights' part only
        uint steps = SkinSlab1.w > 0.5 ? 68u : 64u; // 2026-11-13: 4 more only with the crease's enclosure (the realistic styles as before)
        [loop]
        for (uint step = 0u; step < steps; step++)
        {
            if (phase == 1u)
            {
                // the next light behind the surface
                bool found = false;
                [loop]
                for (; light < lights; light++)
                {
                    float4 a = Lights[light * 4u], b = Lights[light * 4u + 1u];
                    if (max(b.r, max(b.g, b.b)) <= 0.0)
                        continue;
                    if (a.w < 1.5)
                    {
                        toLight = normalize(a.xyz);
                        lightDistance = 1e4;
                    }
                    else
                    {
                        float3 dl = a.xyz - x;
                        lightDistance = length(dl);
                        toLight = dl / max(lightDistance, 1e-4);
                    }
                    // 光要真的在背后（n.l < 0；原来 < 0.1：明暗交界附近擦着表面的光也算了进来）
                    if (dot(n, toLight) < 0.0)
                    {
                        found = true;
                        break;
                    }
                }
                // 2026-11-11 the light around - the sky, the room's bounced light - through the skin (seen: fingers like a
                // cheap modelled cylinder, a shell of no thickness; under a soft light, an overcast sky or a large lamp, nearly all
                // the light is the light around, and only lights 0 - 3 came through): what arrives on the far side is the probes'
                // light there (their own visibility: nothing through walls), so no shadow ray. Since 2026-11-12 taken per chord,
                // at each chord's own exit, as the chords are traced (phase 4, then 3)
                if (!found)
                    break;
            }
            RayDesc ray;
            uint flags = RAY_FLAG_NONE;
            uint mask = MaskSeen;
            uint missIndex = MissPrimary;
            Payload p = NewPayload(-1.0);
            if (phase == 5u)
            {
                float3 t1 = normalize(abs(n.y) < 0.9 ? cross(n, float3(0.0, 1.0, 0.0)) : cross(n, float3(1.0, 0.0, 0.0)));
                float3 t2 = cross(n, t1);
                float azimuth = 6.2831853 * (float(near) + 0.5) / 4.0 + float(hash & 0xFFu) * (6.2831853 / 256.0); // turned per texel
                ray.Origin = x + n * 0.002;
                ray.Direction = n * 0.6666667 + (t1 * cos(azimuth) + t2 * sin(azimuth)) * 0.7453560; // cos 2/3: 48.2 degrees off
                ray.TMin = 0.0005;
                ray.TMax = 0.04;
                mask = MaskScene; // the closest hit (a view factor: what the direction sees first)
            }
            else if (phase == 3u)
            {
                float3 t1 = normalize(abs(exitNormal.y) < 0.9 ? cross(exitNormal, float3(0.0, 1.0, 0.0)) : cross(exitNormal, float3(1.0, 0.0, 0.0)));
                float3 t2 = cross(exitNormal, t1);
                float azimuth = 6.2831853 * (float(gather) + 0.5 + 0.25 * float(chord)) / 4.0;
                ray.Origin = exitPosition + exitNormal * 0.002;
                ray.Direction = exitNormal * 0.6427876 + (t1 * cos(azimuth) + t2 * sin(azimuth)) * 0.7660444; // 50 degrees off
                ray.TMin = 0.0005;
                // 2026-12-14: 1 m and the closest hit (was 20 cm, the first hit found): whether the ray ends inside a body is
                // read off the nearest face it meets, and a head's shell is open at the neck - the way down it meets the trunk's
                // inside only past 20 cm (below, phase 3). Characters only, and only where a chord lets light through
                ray.TMax = 1.0;
                mask = MaskScene;
            }
            else if (phase == 0u)
            {
                ray.Origin = CameraPos.xyz;
                ray.Direction = view;
                ray.TMin = 0.01;
                ray.TMax = len + 0.05;
            }
            else if (phase == 1u || phase == 4u)
            {
                if (phase == 4u)
                {
                    toLight = -n;
                    if (chord > 0u)
                    {
                        float3 t1 = normalize(abs(n.y) < 0.9 ? cross(n, float3(0.0, 1.0, 0.0)) : cross(n, float3(1.0, 0.0, 0.0)));
                        float3 t2 = cross(n, t1);
                        float azimuth = 1.5707963 * float(chord - 1u);
                        toLight = normalize(-n * 0.7071068 + (t1 * cos(azimuth) + t2 * sin(azimuth)) * 0.7071068);
                    }
                }
                float start = phase == 4u ? 0.0005 : inset;
                ray.Origin = x - n * start + toLight * along;
                ray.Direction = toLight;
                ray.TMin = 0.0;
                ray.TMax = max(phase == 4u && !inside ? (parity ? 1.0 - along : min(0.06 - along, creaseGap)) : 0.06 - along, 0.0005);
                mask = MaskScene;
            }
            else
            {
                ray.Origin = exitPosition + toLight * 0.002;
                ray.Direction = toLight;
                ray.TMin = 0.001;
                ray.TMax = LightReach(light, max(lightDistance - crossed, 0.004));
                flags = RAY_FLAG_ACCEPT_FIRST_HIT_AND_END_SEARCH | RAY_FLAG_SKIP_CLOSEST_HIT_SHADER;
                mask = LightBlockers(light);
                missIndex = MissShadow;
                p = NewPayload(1.0);
                p.Bary = float2(1.0, 0.0); // the light that is still going (SceneAnyHit multiplies what passes)
            }
            TraceRay(Scene, flags, mask, 0, 0, missIndex, ray, p);
            if (phase == 0u)
            {
                // a character's surface, the one the depth holds. 2026-11-12: within 8 mm + 0.4 % of the distance (was 3 cm + 1 %): at an
                // outline the ray to the depth's point grazes the near surface and may slip past it to what lies a few centimetres
                // behind - the thigh's edge before the vulva or the groin (the intimate line: a grainy white band along the thigh's
                // outline) - and that surface's light through it was given to the outline's pixels
                if (p.T < 0.0 || (Geometries[p.Record].Kind & 1u) != 0u || abs(p.T - len) > 0.008 + 0.004 * len)
                    break;
                met = 1.0;
                x = CameraPos.xyz + view * p.T;
                n = p.Normal != 0u ? UnpackNormal(p.Normal) : depthNormal;
                n = dot(n, view) > 0.0 ? -n : n; // the side the camera sees
                entry = p.Instance & 0x7FFFFFFFu;
                // 2026-11-12: the tissue here (the pre-pass's): the lips' or the vulva's cleft skin, mucosa - blood near the surface,
                // no melanin, less scattering: their measured optics (TissueFlush.SlabOptics) over skin's, by their shares. The
                // labia minora took skin's and, at the 2 mm floor, let the light through all but untinted - amber
                float2 tissue2 = CharacterTissueAt(texel, depthDims, len);
                float lipsShare = SkinTissues[0].w > 0.5 ? tissue2.x : 0.0, mucosaShare = SkinTissues[3].w > 0.5 ? tissue2.y : 0.0;
                float skinShare = saturate(1.0 - lipsShare - mucosaShare);
                meanFreePath = max(meanFreePath * skinShare + SkinTissues[0].xyz * lipsShare + SkinTissues[3].xyz * mucosaShare, 1e-3);
                slabZ0 = SkinSlab0.xyz * skinShare + SkinTissues[1].xyz * lipsShare + SkinTissues[4].xyz * mucosaShare;
                slabZb = SkinSlab1.xyz * skinShare + SkinTissues[2].xyz * lipsShare + SkinTissues[5].xyz * mucosaShare;
                float3 tissueAlbedo = SkinDiffuseAlbedoOf(meanFreePath, slabZ0, slabZb);
                throughHue = tissueAlbedo / max(dot(tissueAlbedo, float3(0.2126, 0.7152, 0.0722)), 1e-4);
                toLight = -n;
                along = 0.0;
                chord = 0u;
                near = 0u;
                nearSeen = 0.0;
                // the crease's enclosure first (below), then the chords (4); SkinSlab1.w: only when the anime-plus crease series reads it
                // ([Skin] Skin inter-reflection in creases on, not the realistic styles), else the 4 rays are skipped
                phase = SkinSlab1.w > 0.5 ? 5u : 4u;
            }
            else if (phase == 5u)
            {
                bool own = p.T >= 0.0 && (p.Instance & 0x7FFFFFFFu) == entry;
                nearSeen += own ? saturate((0.04 - p.T) / 0.02) : 0.0;
                near++;
                if (near >= 4u)
                {
                    nearF = nearSeen / 4.0;
                    phase = 4u;
                }
            }
            else if (phase == 4u)
            {
                bool own = p.T >= 0.0 && (p.Instance & 0x7FFFFFFFu) == entry;
                bool backFace = (p.Instance & 0x80000000u) != 0u;
                float sinceExit = along - exitAlong + max(p.T, 0.0); // out of the skin: how far from where it left
                bool done = false, none = false;
                if (p.T >= 0.0 && !own && along + p.T + 0.001 < (inside ? 0.06 : 1.0))
                {
                    tissue += inside ? p.T + 0.001 : 0.0; // another mesh on the way (clothes in the skin): on past it
                    along += p.T + 0.001;
                }
                else if (own && backFace && (inside ? along + p.T + 0.001 < 0.06 : parity))
                {
                    if (!inside && tissue + sinceExit >= 0.06)
                        none = true; // it had not left the body, and the body goes on past 6 cm
                    else
                    {
                        // out of the skin here: on through the air to see whether it is out (above). Out already and meeting the
                        // mesh from behind: it never left (an inner surface), the way since was tissue
                        innerSurface = innerSurface || !inside;
                        tissue += inside ? p.T : sinceExit;
                        chordExit = ray.Origin + toLight * p.T;
                        float3 inward = p.Normal != 0u ? UnpackNormal(p.Normal) : -toLight;
                        chordNormal = -inward;
                        along += p.T + 0.001;
                        exitAlong = along;
                        inside = false;
                    }
                }
                else if (own && !inside && !backFace && sinceExit <= creaseGap + 0.001)
                {
                    along += p.T + 0.001; // the body again across the gap: the light has to come through it too
                    inside = true;
                }
                else
                    done = true; // out: the open (nothing, or the body only past the crease's width); in: still inside or a face the wrong way (none)
                if (done || none)
                {
                    bool leaves = !inside && !none;
                    chordEnds += (leaves ? float3(0.2, 0.0, 0.0) : float3(0.0, 0.0, 0.2)) + (innerSurface ? float3(0.0, 0.2, 0.0) : float3(0.0, 0.0, 0.0));
                    chordT = leaves ? SkinSlabThroughOf(tissue * 1000.0, meanFreePath, slabZ0, slabZb) : float3(0.0, 0.0, 0.0);
                    if (chord == 0u)
                    {
                        float3 z0 = max(SkinSlab0.xyz, 1e-3);
                        inset = 0.001 * max(z0.x, max(z0.y, z0.z)); // nothing within 6 cm straight through: thick, the depth is inside
                        if (leaves)
                        {
                            straight = tissue;
                            inset = max(0.0005, min(inset, 0.4 * (straight + 0.0005)));
                        }
                    }
                    along = 0.0;
                    exitAlong = 0.0;
                    innerSurface = false;
                    inside = true;
                    tissue = 0.0;
                    chord++;
                    if (ambientOn && max(chordT.r, max(chordT.g, chordT.b)) > 0.002)
                    {
                        exitPosition = chordExit; // its own exit's light around (its rays: phase 3)
                        exitNormal = chordNormal;
                        gather = 0u;
                        open = 0.0;
                        phase = 3u;
                    }
                    else if (chord >= 5u || (SkinSlab0.w > 3.5 && SkinSlab0.w < 4.5)) // skin debug view 24: the straight chord alone
                    {
                        light = 0u;
                        phase = 1u;
                    }
                }
            }
            else if (phase == 1u)
            {
                bool own = p.T >= 0.0 && (p.Instance & 0x7FFFFFFFu) == entry;
                if (p.T >= 0.0 && !own && along + p.T + 0.001 < 0.06)
                    along += p.T + 0.001; // another mesh (clothes in the skin): on past it, the same light
                else if (own && (p.Instance & 0x80000000u) != 0u)
                {
                    crossed = along + p.T + inset; // from the surface: the depth the chord started at added back
                    exitPosition = ray.Origin + toLight * p.T;
                    float3 inward = p.Normal != 0u ? UnpackNormal(p.Normal) : -toLight; // faces where the ray came from: inside
                    exitNormal = -inward;
                    along = 0.0;
                    phase = 2u;
                }
                else
                {
                    along = 0.0;
                    light++;
                }
            }
            else if (phase == 3u)
            {
                // 2026-11-12 (黍 by day, renders 20261112_194606_author_cards_d1 / 201357_d2: an orange band round the jaw and the
                // cheeks' outline, skin debug view 4; view 23 green in a horseshoe round the mouth): the chords from the cheeks
                // left the skin into the mouth's cavity - walls 2 - 4 cm apart, more than the crease's gap, so "the open" - and
                // its exits' rays, hitting those walls at 2 - 4 cm, counted half open (d / 4 cm), and the multi-bounce fit below
                // then lit the walls with the room's probe light: a closed mouth full of daylight. A cavity that closes all round
                // within a few centimetres gets no light the probes know (their grid does not see inside it), nor do its walls. A
                // hit now counts open only past 4 cm, fully at 20 cm (the rays 20 cm long): the closed mouth, an eye's socket
                // behind the eyeball dark; a crease open to the room keeps the share of its rays that get out, and a wall 4 - 20 cm
                // off (the other thigh, the arm against the side) shades the light around in part, as the probes cannot
                // 2026-12-14 (the inn by day at playing distance: the mouth and chin of a card with its lips a little
                // apart a saturated orange, as if lit from inside; skin debug view 22 - all of it the light around's, 23 green round
                // the mouth and down the chin, 27 the chords there out into the open; counted per ray: most ended past 4 cm on a
                // mesh other than the face's, few on the face's own): a head is a shell. The exits behind the lips and the chin
                // look into it, and their rays ran 4 - 20 cm to the inside of the scalp, of the neck and the trunk below - other
                // meshes, seen from within - and counted up to fully open, in daylight's probe light. A ray that ends on a back
                // face is inside a body: closed, however far. Front faces as before (the other thigh, the arm against the side;
                // past 20 cm fully open, as a miss was)
                open += p.T < 0.0 ? 1.0 : (p.Instance & 0x80000000u) != 0u ? 0.0 : saturate((p.T - 0.04) / 0.16);
                gather++;
                if (gather >= 4u)
                {
                    float v = open / 4.0;
                    float3 a = SkinDiffuseAlbedoOf(meanFreePath, slabZ0, slabZb);
                    float3 seen = max(v.xxx, ((v * (2.0404 * a - 0.3324) + (-4.7951 * a + 0.6417)) * v + (2.7552 * a + 0.6903)) * v);
                    float3 around = ProbeIrradianceAt(exitPosition + exitNormal * 0.002, exitNormal, -exitNormal);
                    float facing = saturate((-dot(n, exitNormal) - 0.2) / 0.5); // as the lights' (below)
                    bool alone = SkinSlab0.w > 3.5 && SkinSlab0.w < 4.5; // skin debug view 24: the straight chord alone
                    if (all(isfinite(around)) && abs(SkinSlab0.w - 3.0) > 0.5)
                        through += max(around, 0.0) * seen * facing * chordT / (alone ? 1.0 : 5.0);
                    ambientSeen += v * facing * 0.2;
                    ambientWeight += chordT.r * 0.2;
                    if (chord >= 5u || alone)
                    {
                        light = 0u;
                        phase = 1u;
                    }
                    else
                        phase = 4u;
                }
            }
            else
            {
                float reaches = p.T < 0.0 ? saturate(p.Bary.x) : 0.0;
                if (reaches > 0.0)
                {
                    float3 unusedDirection;
                    float unusedDistance;
                    float3 arriving = RoomLight(light, exitPosition, exitNormal, unusedDirection, unusedDistance) * LightShare(light);
                    float t = crossed * 1000.0;
                    // 真正的透光（耳朵、手指）是光从对面那一面进来：出口面朝向和这一面大致相反。明暗交界附近，往灯的方向打的
                    // 光线只是斜着穿过同一面表面下的一薄片、在旁边就出来了（出口面朝向和这一面差不多），被当成“很薄”算出几乎
                    // 全透：泳装胸口在 2 号灯的交界处出现一条条硬边的橙色带（20261101_225334，皮肤调试 4）。那是同一面皮肤下的
                    // 浅层散射，次表面散射已经算了。按出口面的朝向打折：相反算满，垂直以内为零
                    float opposite = saturate((-dot(n, exitNormal) - 0.2) / 0.5);
                    if (abs(SkinSlab0.w - 2.0) > 0.5 && abs(SkinSlab0.w - 3.0) > 0.5) // skin debug views 22 / 23: the light around's part only
                        through += arriving * reaches * opposite * SkinSlabThroughOf(t, meanFreePath, slabZ0, slabZb);
                }
                light++;
                phase = 1u;
            }
        }
        through *= throughHue;
        if (met > 0.5 && abs(SkinSlab0.w - 3.0) < 0.5) // skin debug view 23: r the straight chord's tissue / 2 cm, g the exits' openness x facing, b the mean red transmittance
            through = float3(saturate(straight / 0.02), saturate(ambientSeen), saturate(ambientWeight));
        if (met > 0.5 && abs(SkinSlab0.w - 7.0) < 0.5) // skin debug view 27: how the five chords ended (above)
            through = saturate(chordEnds);
        if (met > 0.5 && abs(SkinSlab0.w - 8.0) < 0.5) // skin debug view 28: the crease's enclosure F (above), grey
            through = nearF.xxx;
    }
    float handed = met > 0.5 ? 1.0 + 0.25 * saturate(nearF) : 0.0; // 2026-11-13: 1 + F / 4 where the rays met a character (above)
    SkinTransOut[index] = all(isfinite(through)) ? float4(max(through, 0.0), handed) : float4(0.0, 0.0, 0.0, handed);
}

// 2026-12-13 (the skin line: true ray-traced subsurface scattering instead of the screen-space one, the cost in mind):
// the lights' irradiance as it comes back out of the skin at each half-size texel of skin. The screen-space pass (Unity's
// SkinDiffusion) spreads what the picture holds: light that enters where the camera does not see it (round a limb's edge, the
// far wall of a cleft, behind an arm in front) is not there, and across a step in depth it falls back on the centre's own.
// Here the points where the light entered are found on the mesh itself: a distance r from the Christensen-Burley profile
// (2015: r R(r) 2 pi = (e^(-r/d) + e^(-r/3d)) / (4 d), a mixture of two exponentials, sampled exactly), a direction in the
// tangent plane, and a short probe ray along the normal onto the character there (King et al. 2013, BSSRDF importance
// sampling: the disk projected along an axis). At that point the lights 0 - 3 as the skin's pre-pass takes them (RoomLight, a
// shadow ray each), no albedo. One of the three channels' distances is picked per sample and the others weighed by their own
// profile over the mixture's (the channels' multiple importance sampling: each channel's weights average 1, the energy stays).
// Two samples a texel a frame, then the history (reprojected by the surface's own motion, the same surface by its distance).
// rgb the irradiance (the lights' own values), a the distance from the camera (0: no skin)
RWTexture2D<float4> SkinScatterOut : register(u4, space10);
RWTexture2D<float4> SkinScatterHistory0 : register(u5, space10);
RWTexture2D<float4> SkinScatterHistory1 : register(u6, space10);

float SkinScatterPdf(float r, float d)
{
    return (exp(-r / d) + exp(-r / (3.0 * d))) / (4.0 * d);
}

[shader("raygeneration")]
void SkinScatterRayGen()
{
    uint2 index = DispatchRaysIndex().xy;
    bool odd = (uint(AOParams.w) & 1u) != 0u;
    float4 result = float4(0.0, 0.0, 0.0, 0.0);
    float3 origin, n, tangent, bitangent;
    uint hash;
    if (SkinScatter.x > 0.5 && HalfTexelSurface(index, origin, n, tangent, bitangent, hash))
    {
        float distance;
        uint2 texel, depthDims;
        float3 world = HalfTexelWorld(index, distance, texel, depthDims);
        // skin: where last frame's pre-pass drew skin at this distance (CharacterSmoothnessAt's check)
        uint sw, sh;
        CharacterSmoothness.GetDimensions(sw, sh);
        bool skin = false;
        if (sw > 0u && sh > 0u && depthDims.x > 0u && depthDims.y > 0u && distance > 0.0)
        {
            uint2 at = min(uint2((float2(texel) + 0.5) * float2(sw, sh) / float2(depthDims)), uint2(sw - 1u, sh - 1u));
            float seen = CharacterSmoothness.Load(int3(at, 0)).y;
            skin = seen > 0.0 && abs(seen - distance) < 0.01 + 0.01 * distance;
        }
        if (skin)
        {
            float3 d = max(SkinScatter.yzw, 1e-3) * 0.001; // metres
            // 2026-12-14: the texel stands for two by two of the picture's, and its light was always taken about the top-left one's
            // point: a shadow thinner than the texel (a strap's, in hard light) came out as beads along it, held still by the
            // history. Each sample starts somewhere in the texel's footprint on the surface instead (towards its neighbours)
            float nd;
            uint2 nt, ndims;
            float3 across = HalfTexelWorld(index + uint2(1u, 0u), nd, nt, ndims) - world;
            float3 down = HalfTexelWorld(index + uint2(0u, 1u), nd, nt, ndims) - world;
            float footprint = 0.004 * distance; // a neighbour off this surface (a silhouette): no more than the texel would be
            across = dot(across, across) < footprint * footprint ? across : float3(0.0, 0.0, 0.0);
            down = dot(down, down) < footprint * footprint ? down : float3(0.0, 0.0, 0.0);
            uint lights = min(uint(RoomParams.x + 0.5), 4u);
            float3 sum = float3(0.0, 0.0, 0.0);
            const uint Samples = 2u;
            for (uint k = 0u; k < Samples; k++)
            {
                uint h0 = HashTexel(uint2(hash, 101u + k)), h1 = HashTexel(uint2(hash, 211u + k)), h2 = HashTexel(uint2(hash, 307u + k));
                float u0 = (float(h0 & 0xFFFFu) + 0.5) / 65536.0, u1 = (float(h1 & 0xFFFFu) + 0.5) / 65536.0;
                float u2 = (float(h2 & 0xFFFFu) + 0.5) / 65536.0, u3 = (float((h2 >> 16) & 0xFFFFu) + 0.5) / 65536.0;
                // the channel whose profile gives the distance, then which of its two exponentials
                float dc = u0 < 0.3333333 ? d.x : (u0 < 0.6666667 ? d.y : d.z);
                float mean = u1 < 0.25 ? dc : 3.0 * dc;
                float r = min(-mean * log(u2), 0.03); // nothing of the profile is left past 3 cm (red d about 2 mm at most)
                float phi = 6.2831853 * u3;
                uint h3 = HashTexel(uint2(hash, 401u + k));
                float3 centre = world + across * ((float(h3 & 0xFFFFu) + 0.5) / 65536.0 - 0.25) + down * ((float((h3 >> 16) & 0xFFFFu) + 0.5) / 65536.0 - 0.25);
                float3 at = centre + (tangent * cos(phi) + bitangent * sin(phi)) * r;
                // the probe: from above the tangent plane down along the normal, as far each way as the distance itself (a surface
                // that curves away within r is found; a sphere of that radius is King et al.'s bound), at least 2 mm
                float reach = max(r, 0.002);
                RayDesc ray;
                ray.Origin = at + n * reach;
                ray.Direction = -n;
                ray.TMin = 0.0;
                ray.TMax = 2.0 * reach;
                Payload p = NewPayload(-1.0);
                TraceRay(Scene, RAY_FLAG_NONE, MaskCharacters, 0, 0, MissPrimary, ray, p);
                float3 x = centre, xn = n;
                float rr = 0.0;
                if (p.T >= 0.0 && (Geometries[p.Record].Kind & 1u) == 0u)
                {
                    x = ray.Origin + ray.Direction * p.T;
                    xn = p.Normal != 0u ? UnpackNormal(p.Normal) : n;
                    xn = dot(xn, n) < 0.0 ? -xn : xn; // the face towards this side of the skin
                    rr = r;
                }
                // found nothing (past the mesh's edge, another kind of surface): the light enters here instead - Jimenez's "follow
                // the surface", the energy stays
                float3 e = float3(0.0, 0.0, 0.0);
                for (uint light = 0u; light < lights; light++)
                {
                    float3 toLight;
                    float lightDistance;
                    float3 arriving = RoomLight(light, x, xn, toLight, lightDistance) * LightShare(light);
                    if (max(arriving.r, max(arriving.g, arriving.b)) <= 0.0)
                        continue;
                    float reaches = Transmittance(x + xn * (ShadowParams.y * distance + 0.002), toLight, 0.001, LightReach(light, lightDistance),
                                                  LightBlockers(light));
                    e += arriving * reaches;
                }
                // the channels' weights: each one's profile at the distance sampled over the mixture that sampled it
                float3 pdf = float3(SkinScatterPdf(rr > 0.0 ? r : 0.0, d.x), SkinScatterPdf(rr > 0.0 ? r : 0.0, d.y), SkinScatterPdf(rr > 0.0 ? r : 0.0, d.z));
                float3 weight = rr > 0.0 ? pdf / max((pdf.x + pdf.y + pdf.z) / 3.0, 1e-20) : float3(1.0, 1.0, 1.0);
                sum += e * weight;
            }
            float3 now = sum / float(Samples);
            now = all(isfinite(now)) ? max(now, 0.0) : float3(0.0, 0.0, 0.0);
            // the history: where this surface was, the same surface by its distance from the camera then (2 %), up to 24 frames
            float3 then = world + Motion[index].xyz;
            uint width, height;
            SkinScatterOut.GetDimensions(width, height);
            int2 was = PreviousTexel(then, uint2(width, height));
            float frames = 0.0;
            float3 held = float3(0.0, 0.0, 0.0);
            if (was.x >= 0)
            {
                float4 history = odd ? SkinScatterHistory0[was] : SkinScatterHistory1[was];
                float thenDistance = length(PrevCameraPos.xyz - then);
                // no count of frames is kept (a holds the distance): a matching history weighs 23 of 24, a new surface starts over
                if (history.a > 0.0 && abs(history.a - thenDistance) < 0.02 * thenDistance + 0.005 && all(isfinite(history.rgb)))
                {
                    held = history.rgb * HistoryScale();
                    frames = 23.0;
                }
            }
            float3 mixed = frames > 0.0 ? lerp(held, now, 1.0 / (frames + 1.0)) : now;
            result = float4(mixed, distance);
        }
    }
    if (odd)
        SkinScatterHistory1[index] = result;
    else
        SkinScatterHistory0[index] = result;
    SkinScatterOut[index] = result;
}
