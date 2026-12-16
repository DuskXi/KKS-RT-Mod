// KKS RT Bridge, the liquid line: AMPM's part in the bridge's frame (design section 85). AMPM itself runs on a compute
// queue of its own (native/LiquidAmpm.hlsl, ampm_rt.rs); a chunk ends with a snapshot (its particles in the world, the
// tiles that want solid bricks). Here, with the frame's acceleration structure: the solid bricks those tiles ask for
// (AMPM's next chunk reads them), and the snapshot's particles on the liquid's surface.
// The host binds the last finished snapshot at u17 (Mpm, raw) and the bricks being built at u16 (Elastic: float4 words,
// the same bytes as AMPM's raw view); for the leftovers (the end) the bridge's own mark at u7 (Counters). StepConstants: SubstepIndex the bricks' reach (float bits), EmitTotal / EmitterCount
// the contact layer's calibration (young_scale, young_offset as float bits).

// (diagnostics, 2026-11-17) the last brick build's fastest surface velocity (cm/s << 20 | record) and its points over 1.5 m/s
static const uint AlBrickFastest = 288u, AlBrickFast = 292u;
// the snapshot's header (AmpmSnapshotHeader)
uint AmpmSnapParticles() { return Mpm.Load(0); }
uint AmpmSnapRequests() { return Mpm.Load(4); }
uint AmpmSnapMaxRequests() { return Mpm.Load(8); }
float3 AmpmSnapOrigin() { return asfloat(Mpm.Load3(16)); }
float AmpmSnapH0() { return asfloat(Mpm.Load(28)); }
uint3 AmpmSnapTiles() { return Mpm.Load3(32); }
uint AmpmSnapParticlesAt() { return (256u + AmpmSnapMaxRequests() * 4u + 15u) / 16u * 16u; }
// the bricks' buffer: the tile -> brick + 1 map (words, in float4 quads), then 128 float4 a brick
uint AmpmMapQuads()
{
    uint3 nt = AmpmSnapTiles();
    return (nt.x * nt.y * nt.z * 4u + 15u) / 16u;
}

void AmpmMapStore(uint t, uint v)
{
    float f = asfloat(v);
    uint q = t >> 2;
    switch (t & 3u)
    {
    case 0u: Elastic[q].x = f; break;
    case 1u: Elastic[q].y = f; break;
    case 2u: Elastic[q].z = f; break;
    default: Elastic[q].w = f; break;
    }
}

// the map back to empty (one thread a quad of tiles)
[numthreads(GROUP, 1, 1)]
void LiquidAmpmBrickClear(uint3 id : SV_DispatchThreadID)
{
    if (id.x < AmpmMapQuads())
        Elastic[id.x] = float4(0.0, 0.0, 0.0, 0.0);
    // (diagnostics, 2026-11-17) this build's fastest surface (u7: the bridge's mark buffer, AlBrickFastest)
    if (id.x == 0u)
    {
        Counters.Store(AlBrickFastest, 0u);
        Counters.Store(AlBrickFast, 0u);
    }
}

groupshared uint AmpmNearest; // (distance bits & ~31) | profile: the nearest surface the brick's points found
groupshared float AmpmMiddle; // the brick's middle point's signed distance (point 62: the corner lattice's (2, 2, 2))
// how far down a brick's drop looks (m): what the liquid falls in AMPM's longest brick lag, 0.5 g (0.3 s)^2 = 0.44 m
static const float AmpmDropReach = 0.5;

// one group a requested tile: its 5^3 corner points (spacing h0), their distance to the nearest solid within the reach
// (the 14 rays of MpmSolid; inside a closed part the way out, negative), that surface's velocity; the nearest surface's
// profile gives the brick its calibrated contact cosine (word 500)
[numthreads(128, 1, 1)]
void LiquidAmpmBricks(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint r = gid.x;
    if (r >= AmpmSnapRequests())
        return; // the whole group: uniform
    uint3 nt = AmpmSnapTiles();
    // a block of AMPM's level k (bits 28 - 31): its first tile, (2^k)^3 tiles, its points 2^k h0 apart (AmpmBlockOrigin)
    uint word = Mpm.Load(256u + r * 4u);
    uint t = word & 0x0FFFFFFFu;
    uint k = min(word >> 28, 3u);
    uint span = 1u << k;
    int3 tz = int3(int(t / (nt.y * nt.z)), int((t / nt.z) % nt.y), int(t % nt.z));
    uint brickBase = AmpmMapQuads() + r * 128u;
    if (tid.x == 0u)
        AmpmNearest = 0xFFFFFFFFu;
    // every tile of the block to this brick
    for (uint m = tid.x; m < span * span * span; m += 128u)
    {
        int3 d = int3(int(m / (span * span)), int((m / span) % span), int(m % span));
        int3 q = tz + d;
        if (all(q < int3(nt)))
            AmpmMapStore(uint((q.x * int(nt.y) + q.y) * int(nt.z) + q.z), r + 1u);
    }
    GroupMemoryBarrierWithGroupSync();
    float reach = asfloat(SubstepIndex);
    if (tid.x < 125u)
    {
        int3 c = int3(int(tid.x / 25u), int((tid.x / 5u) % 5u), int(tid.x % 5u));
        float h0 = AmpmSnapH0();
        float3 p = AmpmSnapOrigin() + float3(tz * 4 + c * int(span)) * h0;
        // Each kind of solid signed on its own, the union the smaller of the two (the solid wherever either is). Signed
        // across both from the nearest face, a point under the tatami beside her back (pressed into it, design section 57)
        // had her side nearer than the floor, read as free space, and the liquid that ran down her side to the floor went
        // through it to the AMPM box's bottom (the game, 2026-11-13).
        //  - the room (open sheets: a floor, a bed, drawn from the side their triangles face): no inside test; behind its
        //    nearest sheet p is under it, inside (the liquid that slipped under it in a step - the advection's Q1 velocity is
        //    the solve's, before the walls - goes back to its front instead of on through it, as through a ceiling)
        //  - the characters (closed parts): outside, the distance to the nearest; inside, the way out (InsideSolid)
        float room = reach, body = reach;
        bool under = false, roomFound = false, bodyFound = false;
        float3 roomN = float3(0.0, 1.0, 0.0), bodyN = roomN, roomV = float3(0.0, 0.0, 0.0), bodyV = roomV;
        uint roomProfile = 0u, bodyProfile = 0u;
        uint roomRec = 0xFFFFFu, bodyRec = 0xFFFFFu; // (diagnostics: whose velocity)
        [loop] for (uint k = 0u; k < 14u; k++)
        {
            float3 dir = k < 6u ? float3(k == 0u ? 1 : (k == 1u ? -1 : 0), k == 2u ? 1 : (k == 3u ? -1 : 0), k == 4u ? 1 : (k == 5u ? -1 : 0))
                                : normalize(float3((k - 6u) & 1u ? 1 : -1, (k - 6u) & 2u ? 1 : -1, (k - 6u) & 4u ? 1 : -1));
            Hit h = TraceSegment(p, dir, reach, MaskSolid);
            if (!h.Valid)
                continue;
            bool character = h.Record < RecordCount() && (RecordInfo[h.Record].y & 0x200u) != 0u;
            if (h.T >= (character ? body : room))
                continue;
            Contact ct = MakeContact(h, p, dir);
            if (character)
            {
                body = h.T;
                bodyN = ct.N;
                bodyV = ct.SurfaceV;
                bodyProfile = ct.Profile;
                bodyFound = true;
                bodyRec = h.Record;
            }
            else
            {
                room = h.T;
                under = ct.Back;
                roomN = ct.N;
                roomV = ct.SurfaceV;
                roomProfile = ct.Profile;
                roomFound = true;
                roomRec = h.Record;
            }
        }
        // The room's own look up, past the characters (they do not stop this ray): under a sheet is a question of the room
        // alone. Her back pressed into the floor leaves under her, below the floor, points whose every ray met her first: read
        // as free space, and the liquid that crept into the floor beside her found that pocket and fell through it (ampm_ledge,
        // 2026-11-13: it lay on the floor 2.5 s, sank 8 mm at the junction, then fell). (Src 1: without it, LIQUID_AMPM_UNDER_RAY=0,
        // diagnostics)
        if (Src == 0u)
        {
            Hit up = TraceSegment(p, float3(0.0, 1.0, 0.0), reach, MaskSolid & ~MaskCharacter);
            if (up.Valid && up.T < room)
            {
                Contact ct = MakeContact(up, p, float3(0.0, 1.0, 0.0));
                room = up.T;
                under = ct.Back;
                roomN = ct.N;
                roomV = ct.SurfaceV;
                roomProfile = ct.Profile;
                roomFound = true;
                roomRec = up.Record;
            }
        }
        float phiRoom = under ? -room : room;
        float phiBody = body;
        float3 exitPoint, exitNormal, exitV;
        // (the inside test's hint: the nearest character face's, else the nearest face's, as before)
        float3 hint = bodyFound ? bodyN : roomN;
        if (InBox(p) && InsideSolid(p, -hint, exitPoint, exitNormal, exitV))
        {
            phiBody = -max(length(exitPoint - p) - Radius(), 0.5 * h0); // (its way out never crosses the room)
            bodyV = exitV;
            bodyFound = true;
        }
        // Under a room's sheet (within its band) the room has the last word, whatever the body there says: her hips sunk
        // through the floor in the thrusting loop leave body under it, whose way out - never across the room - points on
        // down; taken as the union's (the deeper), a drop there was pushed down step by step through the floor's band and fell
        // to the box's bottom (2026-11-14, the game's finish with the thrusting loop: from 1.3 cm under the floor 2 cm further
        // in a step at -0.004 m/s, 4 cm inside). Pushed up instead, it meets the body over the floor and goes out at the side
        bool fromRoom = phiRoom < phiBody || under;
        float phi = fromRoom ? phiRoom : phiBody;
        float3 vel = fromRoom ? roomV : bodyV;
        uint profile = fromRoom ? roomProfile : bodyProfile;
        bool found = fromRoom ? roomFound : bodyFound;
        Elastic[brickBase + tid.x] = float4(phi, vel);
        // (diagnostics, 2026-11-17: the solid surface speed's spikes as the thrusting starts) the fastest velocity this build
        // gives AMPM, cm/s << 20 | its record, and how many points take over 1.5 m/s
        if (found)
        {
            float sp = length(vel);
            if (sp > 1.5)
                Counters.InterlockedAdd(AlBrickFast, 1u);
            Counters.InterlockedMax(AlBrickFastest, (min(uint(sp * 100.0), 4095u) << 20) | min(fromRoom ? roomRec : bodyRec, 0xFFFFFu));
        }
        if (tid.x == 62u)
            AmpmMiddle = phi;
        if (found)
        {
            uint key = (asuint(max(abs(phi), 0.0)) & ~31u) | min(profile, 31u);
            InterlockedMin(AmpmNearest, key);
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (tid.x == 0u)
    {
        uint key = AmpmNearest;
        uint profile = key == 0xFFFFFFFFu ? 2u : (key & 31u); // none near: skin's profile (only far points: unused)
        float4 w = Wetting[min(profile, MaxProfiles - 1u)];
        float cosE = clamp(0.5 * (w.x + w.y), -1.0, 1.0); // between advancing and receding (AMPM has one contact angle)
        float cosIn = asfloat(EmitTotal) * (cosE + asfloat(EmitterCount));
        Elastic[brickBase + 125u] = float4(cosIn, 0.0, 0.0, 0.0);
    }
    // the drop (word 504): from the brick's middle, if in free space, straight down to the first surface seen from above
    // (-1: none within AmpmDropReach, or the middle inside a solid). Where liquid that leaves its support here lands: AMPM
    // asks for bricks there before anything runs over an edge (AmpmReqMark), as a drop off it falls faster than bricks come
    if (tid.x == 1u)
    {
        float drop = -1.0;
        if (AmpmMiddle > 0.0)
        {
            float3 middle = AmpmSnapOrigin() + float3(tz * 4 + 2 * int(span)) * AmpmSnapH0();
            Hit h = TraceSegment(middle, float3(0.0, -1.0, 0.0), AmpmDropReach, MaskSolid);
            if (h.Valid && h.Front)
                drop = h.T;
        }
        // (words 504 the drop, 505 the level, 506 the block's first tile: AMPM's SolidPhiV and its landings read them)
        Elastic[brickBase + 126u] = float4(drop, asfloat(k), asfloat(t), 0.0);
    }
}

// The snapshot's particles on the liquid's surface (2026-11-13, a live test: everything was particles, nothing
// joined into a surface, turning the camera changed the rendering completely, particles floated). Drawn as spheres of
// their volume - the liquid's outline their union, its depth and normals filtered at the fine layer's 0.93 mm - MPM's
// particles, 2 - 8 mm across, stayed separate balls: thick ones opaque white eggs, thin ones grey discs; a sparse sheet on
// the floor read as dots from above and as a band of discs standing over the floor edge-on.
// Now each particle is a smooth kernel, w = (1 - r^2 / R^2)^3 over its distance r from the view ray (at its depth), R its
// own volume radius a over AmpmFull: at full density (8 a cell) its cell, and per particle and frame from its volume as it
// is now - AMPM splits, merges and moves particles between levels as it goes; its particles are dynamic,
// they change, and the drawing adapts - so a split particle's eight have eight kernels of half the radius over the same
// place. The liquid is where the kernels' sum reaches what a lone particle's reaches at its own volume radius, the same
// fraction (1 - AmpmFull^2)^3 for every size: a particle alone is drawn its own size, neighbours within about a kernel join
// into one surface from any side, and particles of different sizes add into one sum (no seam where fine meets coarse).
// (2026-11-18: the kernels' sum no longer decides where the liquid is - its thickness does, see below; the threshold is
// left as what tells a particle's own disc, plane 0, from its kernel's tail, plane 4.)
// Two passes (EmitTotal): 0 the front - each texel's nearest particle front within its kernel (plane 0: the key, the class
// of its cell in bits 2 - 3; plane 4 the kernels' tails); 1 every particle's thickness there into plane 1 (1e-8 m: its volume
// as a normalised kernel), and of the particles at the front (four to eight cells behind it) the same into plane 2 and
// thickness x distance behind the front into plane 3 (1e-12 m2): the body's thickness and middle there (LiquidSurfaceResolve).
// A front behind the scene by more than the particle's own radius is hidden (a fixed 2 mm hid and showed particles near the
// skin as the view turned).
// Positions moved on to the frame's time (SubstepIndex: seconds, float bits) by the velocity the snapshot gives them - the
// solid's they lie on, none in flight (AmpmSnapshot; not their own: 2026-11-18, the fans of dots) -: the snapshot is one or two
// frames old, and liquid on a moving body lagged off it
[numthreads(GROUP, 1, 1)]
void LiquidAmpmSplat(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= AmpmSnapParticles() || SurfaceW() == 0u)
        return;
    uint at = AmpmSnapParticlesAt() + id.x * 32u;
    float4 xa = asfloat(Mpm.Load4(at));
    float4 vb = asfloat(Mpm.Load4(at + 16u));
    if (!Finite3(xa.xyz) || !(xa.w > 0.0) || !Finite3(vb.xyz))
        return;
    uint kind = asuint(vb.w);
    uint type = kind & 15u;
    float3 c = xa.xyz + vb.xyz * clamp(asfloat(SubstepIndex), 0.0, 0.1);
    // ours (2026-11-18, item 4 "flour", B): drawn at the resolution the simulation has it at. A particle finer
    // than its tile's leaf level (kept fine in a coarser tile: an under-resolved film's, a jet's, ~1 uL in 8 - 16 mm cells
    // when 30 mL sets the game's levels 2 - 3) has no place inside its cell the solver knows - the grid moves its cell as
    // one, and its particles drift apart within it. Drawn as spheres of their own volume they were dust, hundreds of opaque
    // 0.6 mm dots (the game's "flour"). Now at least the sphere of a full particle of that level (8 a cell: radius 0.31 of
    // the cell, the kernel the cell itself) and as thin as its own volume over that sphere (its chord times (a / drawn)^3):
    // the same volume drawn (the thickness sums to it), larger and thinner where the solver is coarse, joined with its
    // neighbours at the cell's scale; a particle as coarse as its level (the 2 mm cases) as before
    float a = xa.w;
    float hLevel = SurfaceMore.z * float(1u << min((kind >> 8) & 15u, 3u));
    float ad = max(a, AmpmFull * hLevel); // drawn radius (across)
    float thin = (a / ad) * (a / ad) * (a / ad); // its volume over the drawn sphere's
    // and as high as that volume over the drawn disc: a lens ad across, hd high (its front's dome, its outline's rounding).
    // Drawn as a sphere ad high the 20 um of a sparse sheet stood as a 5 mm dome off the skin - a haze over it with dark
    // rims where it ended (the game's first look, 2026-11-18 07:03); a particle as coarse as its level: hd = a, as before
    float hd = ad * thin;
    float cell = ad / AmpmFull; // its kernel's radius (the name: a full-density particle's cell)
    // (a particle finer than its level comes on the solid it lies against: AMPM's snapshot draws it there, AmpmSnapshot)
    // the class of its size for the filter and the normals (key bits 2 - 3; SurfaceRadiusOf): the nearest of AMPM's cells
    // of 4, 8 and 16 mm to its kernel
    float finest = SurfaceMore.z;
    uint klass = cell < 3.0 * finest ? 1u : (cell < 6.0 * finest ? 2u : 3u);
    float volume = 4.0 / 3.0 * Pi * a * a * a;
    bool sum = EmitTotal != 0u;
    float width = SurfaceParams.x, height = SurfaceParams.y;
    float focal = length(ViewProj0.xyz) * 0.5 * width;
    float4 clip = float4(dot(ViewProj0, float4(c, 1.0)), dot(ViewProj1, float4(c, 1.0)), dot(ViewProj2, float4(c, 1.0)), dot(ViewProj3, float4(c, 1.0)));
    if (!(clip.w > 0.01))
        return;
    float2 ndc = clip.xy / clip.w;
    float2 px = float2(ndc.x * 0.5 + 0.5, DebugParams.z > 0.5 ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5) * float2(width, height);
    float rpx = cell * focal / clip.w;
    if (rpx > 4096.0 || !(rpx >= 0.0))
        return;
    // (2026-11-18: no knife edge, no milk; it gave no feeling of thickness) Liquid lying on a surface is a layer over it,
    // and its picture the layer's height: the volume over the surface, smooth, running out to nothing where the liquid ends.
    // Its particles' own chords cut at the kernels' threshold gave a white sheet ending at full thickness in a notched line
    // (each notch a particle's disc), pinholes where the sum dipped. A particle spreads its volume over 1.5 of its kernel
    // instead, as a normalised kernel of that radius (4 V / (pi R^2) (1 - r^2 / R^2)^3: its integral over the plane across
    // the ray is V) - the sum is the liquid's thickness along the ray, exact in volume, and falls to nothing with no slope
    // at the liquid's end; the ring past its own kernel takes the tail's front (plane 4) so that the liquid is drawn there.
    // (Over its own cell alone a jet in the air showed its particles' bunches as a row of knobs, renders 20261118_221410.)
    // In the air (the same day: the part in the air looked flat, no 3D) the liquid's shape is that thickness
    // too: a body in the air is as thick along the ray as its two sides are apart, so its
    // front is its middle less half its thickness there - a jet's round section, a drop's dome, with no outline cut (the
    // thickness runs out). The middle: the thickness-weighted mean distance of the particles within four to eight cells
    // behind the texel's front (plane 3: thickness x distance behind it, 1e-12 m2; plane 2 their thickness, as plane 1's) - what
    // lies further behind is another body (a jet over a pool), in the thickness the light crosses (plane 1) but not in
    // the shape. Before: the front the kernel-weighted mean of the particles' fronts, smoothed over three radii four times -
    // a 3 mm jet came out a flat tape, its outline cut at the kernels' threshold
    float alongC = length(c - Center.xyz);
    // (2026-11-18, the body in the air: its edges looked feathered) in the air over its own kernel alone:
    // the less it is spread, the nearer its thickness ends to where the liquid does (LiquidSurfaceResolve gives it its
    // edge); within 2.5 cells of the scene behind it (the resolve's reach for liquid on a surface) over 1.5 of it
    float sceneC = SurfaceSceneDistance(uint2(clamp(int2(floor(px)), int2(0, 0), int2(width, height) - 1)));
    // (and not behind that scene by more than its kernel: liquid on the far side of a limb is not this surface's)
    // (within five cells, not 2.5: the neural MPM rests its liquid some 10 mm over a surface - v2_impact_check.py, 12-13 -,
    // right on the 11 mm line; half of a pool's particles were laid on the skin and half drawn as spheres over them, their
    // thicknesses in two units in one texel: grey pits and knobs all over it)
    bool lying = sceneC < 1e8 && sceneC - alongC < 5.0 * cell + a && alongC - sceneC < cell + a;
    // (lying: over 1.5 cells - with one, drops 5 mm apart and more stood apart as grains, the "particles" look; with 1.5
    // they join from 7.5 mm, the spacing of a layer one particle to a cell and a half)
    float wide = lying ? 1.5 * cell : cell;
    // (2026-12-13, the neural MPM's drops on her belly: each particle drawn as a half moon - it is not
    // transformed by the solid it lies on; near a solid it should lie on the surface as a drop, a dome; drawn as a sphere it
    // goes through the skin. And drops near each other join) Liquid lying on a surface is laid out ON that
    // surface: its kernel over the surface's own points (each texel's scene point, its distance from the particle within the
    // surface's plane there), not over the plane across the ray through its centre - a particle whose centre is at the skin
    // had the half of that disc behind the skin cut away, and one inside the skin was not drawn. The sum of the kernels is the
    // drops' field; the resolve makes the drop of it (LiquidSurfaceResolve: a sessile cap where one lies alone, joined necks
    // where two are near, the layer's height where many are). The surface's normal at the particle, from the depth copy
    float3 nC = float3(0.0, 0.0, 0.0);
    float2 pxFoot = px;
    if (lying)
    {
        uint2 pc = uint2(clamp(int2(floor(px)), int2(0, 0), int2(width, height) - 2));
        float dX = SurfaceSceneDistance(pc + uint2(1u, 0u)), dY = SurfaceSceneDistance(pc + uint2(0u, 1u)), d0 = SurfaceSceneDistance(pc);
        float3 r0 = SurfaceRay(float2(pc) + 0.5);
        nC = -r0;
        if (d0 < 1e8 && abs(dX - d0) < 2.0 * cell && abs(dY - d0) < 2.0 * cell)
        {
            float3 p0 = r0 * d0;
            float3 n = cross(SurfaceRay(float2(pc) + float2(1.5, 0.5)) * dX - p0, SurfaceRay(float2(pc) + float2(0.5, 1.5)) * dY - p0);
            float l2 = dot(n, n);
            if (l2 > 1e-24)
            {
                n *= rsqrt(l2);
                nC = dot(n, r0) > 0.0 ? -n : n;
            }
        }
        // (2026-12-13: many lone drops were still half circles) where it lies is under it along the surface's
        // normal, not behind it along the ray: seen at a slant, a particle some millimetres over the skin has its place on
        // the skin that far to the side of where it shows, and the texels walked - round where it shows - held half of
        // its drop. The walk round its foot on the surface (twice: the surface under the foot, not under the particle)
        float3 at = r0 * d0 + Center.xyz;
        for (int it = 0; it < 2; it++)
        {
            float3 foot = c - nC * dot(c - at, nC);
            float4 fc = float4(dot(ViewProj0, float4(foot, 1.0)), dot(ViewProj1, float4(foot, 1.0)), dot(ViewProj2, float4(foot, 1.0)), dot(ViewProj3, float4(foot, 1.0)));
            if (!(fc.w > 1e-4))
                break;
            float2 fn = fc.xy / fc.w;
            float2 fp = float2(fn.x * 0.5 + 0.5, DebugParams.z > 0.5 ? fn.y * 0.5 + 0.5 : 0.5 - fn.y * 0.5) * float2(width, height);
            if (fp.x < 0.0 || fp.y < 0.0 || fp.x >= float(width) || fp.y >= float(height))
                break;
            float df = SurfaceSceneDistance(uint2(fp));
            if (!(df < 1e8) || abs(dot(SurfaceRay(floor(fp) + 0.5) * df + Center.xyz - c, nC)) > 5.5 * cell)
                break;
            pxFoot = fp;
            at = SurfaceRay(floor(fp) + 0.5) * df + Center.xyz;
        }
    }
    // its own visible disc (radius a, AmpmFull of the kernel) under a texel: that texel, its volume over the texel. On the
    // kernel's radius the kernel path took particles whose visible disc held no texel centre about two times in three
    // (rpx about 1): whole particles vanished and flickered as they moved by a fraction of a texel (the review, 2026-11-14)
    if (ad * focal / clip.w < 0.75)
    {
        // its visible disc within a texel: that texel, its volume over the texel
        int2 q = int2(floor(px));
        if (q.x < 0 || q.y < 0 || q.x >= int(width) || q.y >= int(height))
            return;
        float front = max(alongC - hd, 0.0);
        if (front > SurfaceSceneDistance(uint2(q)) + a)
            return;
        float texel = clip.w / focal;
        if (!sum)
        {
            SurfaceWork.InterlockedMin(SurfaceAt(uint2(q), 0u), SurfaceKey(front, type, false, false) | (klass << 2));
            return;
        }
        uint key = SurfaceWork.Load(SurfaceAt(uint2(q), 0u));
        float t0 = (float(key >> 8) + 0.5) / 16777215.0 * SurfaceFar;
        float over = min(volume / (texel * texel), 1.0);
        float part = key != SurfaceNone ? over * saturate((t0 + 8.0 * cell - alongC) / (4.0 * cell)) : 0.0;
        if (part > 0.0)
        {
            SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 2u), uint(part * SurfaceThicknessUnit));
            SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 3u), uint(min(part * max(alongC - t0, 0.0), 4e-3) * 1e12 + 0.5));
        }
        SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 1u), uint(over * SurfaceThicknessUnit));
        return;
    }
    int r = min(int(ceil(wide * focal / clip.w)) + 1, 64);
    int2 base = int2(floor(pxFoot));
    [loop]
    for (int dy = -r; dy <= r; dy++)
    {
        [loop]
        for (int dx = -r; dx <= r; dx++)
        {
            int2 q = base + int2(dx, dy);
            if (q.x < 0 || q.y < 0 || q.x >= int(width) || q.y >= int(height))
                continue;
            float3 ray = SurfaceRay(float2(q) + 0.5);
            if (lying)
            {
                float sceneQ = SurfaceSceneDistance(uint2(q));
                if (!(sceneQ < 1e8))
                    continue;
                float3 d = Center.xyz + ray * sceneQ - c;
                float dn = dot(d, nC);
                if (abs(dn) > 5.5 * cell) // (another surface under this texel: a limb in front, the seat behind)
                    continue;
                float qs = (dot(d, d) - dn * dn) / (wide * wide);
                if (qs >= 1.0)
                    continue;
                float ks = 1.0 - qs;
                if (!sum)
                {
                    SurfaceWork.InterlockedMin(SurfaceAt(uint2(q), 0u), SurfaceKey(max(sceneQ - 1e-4, 0.0), type, false, false) | (klass << 2));
                    continue;
                }
                uint field = uint(volume * 4.0 / (Pi * wide * wide) * ks * ks * ks * SurfaceThicknessUnit + 0.5);
                SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 2u), field);
                SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 1u), field);
                continue;
            }
            float along = dot(c - Center.xyz, ray);
            if (!(along > 0.0))
                continue;
            float3 off = Center.xyz + ray * along - c;
            float qw = dot(off, off) / (wide * wide);
            if (qw >= 1.0)
                continue;
            float kw = 1.0 - qw;
            float layer = min(volume * 4.0 / (Pi * wide * wide) * kw * kw * kw, 1.0); // its thickness there, m along the ray
            // its own kernel (the ring past it: none)
            float k = max(1.0 - dot(off, off) / (cell * cell), 0.0);
            float w = k * k * k;
            // its front there: a dome of its drawn height over the kernel
            float front = max(along - hd * k, 0.0);
            // its front only where it is not behind the scene (past its own radius); its thickness unless something stands a
            // whole kernel in front of it (2026-11-18): a particle lying on the skin is its radius off it, and over its drawn
            // disc the skin under the near half of it is nearer than its centre along those rays - that half's thickness was
            // cut away
            float scene = SurfaceSceneDistance(uint2(q));
            bool shown = front <= scene + a;
            if (!shown && along > scene + cell)
                continue;
            // The front: its own visible disc (w at least the threshold: r <= a) into plane 0, the rest of its kernel into plane 4
            // (the tail's front), taken only where no particle's own disc lies (the joins between particles). The whole kernel
            // into plane 0 put a particle a cell or more in front of a glob as the front over 3.2 a; the glob's kernels behind
            // it fell out of the sum there and a ring some 2.2 a wide was cut out of it round every drop in front - holes, dots
            // beside the glob, narrow necks (the review, 2026-11-14)
            if (!sum)
            {
                bool own = w >= AmpmThreshold();
                if (shown)
                    SurfaceWork.InterlockedMin(SurfaceAt(uint2(q), own ? 0u : 4u), SurfaceKey(front, type, false, false) | (klass << 2));
                continue;
            }
            uint key = SurfaceWork.Load(SurfaceAt(uint2(q), 0u));
            if (key == SurfaceNone)
                key = SurfaceWork.Load(SurfaceAt(uint2(q), 4u));
            float t0 = (float(key >> 8) + 0.5) / 16777215.0 * SurfaceFar;
            uint counts = uint(layer * SurfaceThicknessUnit + 0.5);
            // the body at the front: whole within four cells behind the texel's front, none past eight. (Cut at four: the
            // front is the nearest particle's, a millimetre nearer or further from texel to texel, and in a body thicker
            // than that the cut took a different share of its far side in each - its middle and its thickness, so its
            // front, in knobs all along a thick jet's axis: renders 20261118_222240 normals)
            // And where the front is in the air, not the liquid lying on the surface behind it: a jet coming down on a pool
            // within those cells of it took the pool into its body by the window's weight, a different share in each
            // texel - where it landed its end was a crumpled patch (renders 20261118_230233 at 9 - 10 s)
            bool frontLying = scene < 1e8 && scene - t0 < 2.5 * cell + a;
            float part = shown && key != SurfaceNone && (frontLying || !lying) ? layer * saturate((t0 + 8.0 * cell - along) / (4.0 * cell)) : 0.0;
            if (part > 0.0)
            {
                SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 2u), uint(part * SurfaceThicknessUnit + 0.5));
                SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 3u), uint(min(part * max(along - t0, 0.0), 4e-3) * 1e12 + 0.5));
            }
            SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 1u), counts);
        }
    }
}

// ---- (2026-11-17) the liquid that left AMPM's box on a surface, slow - a film's spreading edge (LiquidAmpm.hlsl C_LEFT) - goes
// on as that surface's film where it was. AMPM keeps them in a ring (LEFT_CAP entries; the snapshot header's byte 48 the
// entries so far, byte 52 where the ring's copy starts); the bridge takes those past its own mark (a buffer of its own bound
// at u7 in place of the layer's counters, bytes 256 on: the counters' places below that are left to any helper that counts)
// from whichever snapshot it draws, so one it skipped loses nothing while the ring holds it. Each goes into the deposits as
// the MPM solver's film (section 81): on a surface a ray into the solid along the normal it had there; off one (bit 15 of its
// kind: a heap's upper part, a slow drop) its path under gravity from its velocity (Gravity.xyz, the frame's), 0.05 s a piece,
// 1.5 s at most - where it lands; then the mesh's rectangle and uv, spread
// over a footprint as thick as the liquid it stood for (its volume's cube side: a particle stands for a layer about that
// thick); the films then flow on the atlas as any. A mesh with no rectangle yet asks for one and the entry waits in a retry
// list (AlRetryFrames frames at most); one that meets no surface there (a seam, a miss) is counted as failed
static const uint AlMark = 256u;        // the entries taken so far (AMPM's count when last taken)
static const uint AlLaid = 260u;        // the volume laid as film so far (1e-12 m3)
static const uint AlFailed = 264u;      // the volume that found no place (1e-12 m3)
static const uint AlOverwritten = 268u; // entries the ring overwrote before the bridge took them
static const uint AlWaiting = 272u;     // entries waiting for a rectangle (after the last frame)
static const uint AlParity = 276u;      // which retry list is read this frame
static const uint AlCount = 280u;       // the retry lists' counts (two words)
static const uint AlList = 1024u;       // the retry lists, AlRetryCap entries each (32 bytes: as AMPM's, the kind's bits 16 on the age)
static const uint AlRetryCap = 512u;    // ampm_rt::LEFT_RETRY_CAP
static const uint AlRetryFrames = 240u; // a rectangle comes in a few frames: one that has not after this many, failed
static const uint AmpmLeftCap = 4096u;  // LiquidAmpmCommon.hlsli LEFT_CAP

uint AmpmSnapLeft() { return Mpm.Load(48); }
uint AmpmSnapLeftAt() { return Mpm.Load(52); }

// 0 laid, 1 wait (its mesh has no rectangle yet: asked for), 2 no place for it. nv: the solid's normal on a surface, its
// velocity when it falls (kind bit 15)
uint AmpmLeftPlace(float3 x, float vol, float3 nv, uint kind)
{
    Hit h = (Hit)0;
    float3 from = x, dir = float3(0.0, -1.0, 0.0);
    if ((kind & 0x8000u) == 0u)
    {
        // from 4 mm off the surface into it: the entry within a cell (16 mm at most) of the solid
        dir = -normalize(nv);
        from = x - dir * 0.004;
        h = TraceSegment(from, dir, 0.024, MaskSolid);
    }
    else
    {
        float3 v = nv;
        [loop] for (uint k = 0u; k < 30u && !h.Valid; k++)
        {
            float3 q = from + v * 0.05 + Gravity.xyz * (0.5 * 0.05 * 0.05);
            float len = length(q - from);
            if (len > 1e-6)
            {
                dir = (q - from) / len;
                h = TraceSegment(from, dir, len, MaskSolid);
            }
            if (!h.Valid)
            {
                v += Gravity.xyz * 0.05;
                from = q;
            }
        }
    }
    if (!h.Valid)
        return 2u;
    Contact ct = MakeContact(h, from, dir);
    if (ct.MeshId == 0u)
        return 2u;
    ColumnPlace c = (ColumnPlace)0;
    c.Slot = FindMeshRect(ct.MeshId, c.Record, c.Rect);
    if (c.Slot == NoTexture)
        return 2u;
    if (c.Rect == 0u)
    {
        uint r;
        Requests.InterlockedAdd(0u, 1u, r);
        if (r < 63u)
            Requests.Store(4u + r * 4u, ct.MeshId);
        return 1u;
    }
    c.R0 = Rects[(c.Rect - 1u) * 2u];
    c.R1 = Rects[(c.Rect - 1u) * 2u + 1u];
    float2 uv;
    if (!ContactUV(c.Slot, ct.Corner, UnpackBary(ct.Bary), uint(c.R1.y + 0.5), uv))
        return 2u;
    LiquidType type = Types[min(kind & 15u, MaxTypes - 1u)];
    c.TexelF = c.R0.xy + frac(uv) * c.R0.zw;
    c.TexelsPerMetre = max(c.R1.x, 1.0);
    c.Volume = vol;
    c.Column = max(pow(vol, 1.0 / 3.0), 1e-6);
    // (2026-12-14) the network's particles handed on as film (neural_rt.rs) say how thick the layer was where they lay
    // (the kind's bits 4 - 11, steps of 20 um): the film as thick, over as wide a footprint - a cube's side of each
    // (2 mm over a 1 mm disc) laid a sheet of 0.3 mm as dots
    uint layer = (kind >> 4) & 255u;
    if (layer != 0u)
        c.Column = float(layer) * 2.0e-5;
    c.Footprint = sqrt(c.Volume / (Pi * c.Column));
    float texelArea = 1.0 / (c.TexelsPerMetre * c.TexelsPerMetre);
    int2 center = int2(c.TexelF);
    int reach = int(ceil(FootprintRadius(c) + 0.5));
    float sum = 0.0;
    [loop] for (int sy = -reach; sy <= reach; sy++)
        [loop] for (int sx = -reach; sx <= reach; sx++)
        {
            int2 q = center + int2(sx, sy);
            if (Surfaced(c, q))
                sum += FootprintWeight(c, q);
        }
    if (!(sum > 0.0))
        return 2u;
    // (2026-12-14: the dry traces after the H were scattered dots - the thick liquid still the network's left
    // none) kind bit 12: not handed on - the network's own liquid lying here, reported; its layer's thickness marked on
    // the texels under it (AtlasTypes' b), no film laid
    if ((kind & 0x1000u) != 0u)
    {
        [loop] for (int my = -reach; my <= reach; my++)
            [loop] for (int mx = -reach; mx <= reach; mx++)
            {
                int2 q = center + int2(mx, my);
                if (Surfaced(c, q) && FootprintWeight(c, q) > 0.0)
                    DepositLain(uint(q.y) * AtlasWidth() + uint(q.x), max(layer, 1u));
            }
        return 0u;
    }
    bool turbid = type.D.w > 0.5;
    [loop] for (int ty = -reach; ty <= reach; ty++)
        [loop] for (int tx = -reach; tx <= reach; tx++)
        {
            int2 q = center + int2(tx, ty);
            if (!Surfaced(c, q))
                continue;
            float wq = FootprintWeight(c, q) / sum;
            uint fixedFilm = uint(min(c.Volume * wq / texelArea * 1e6 * 256.0, 4.0e9));
            DepositAdd(uint(q.y) * AtlasWidth() + uint(q.x), turbid ? 0u : fixedFilm, turbid ? fixedFilm : 0u, 0u, kind & 15u);
        }
    return 0u;
}

// threads 0 - 4095 the ring's entries past the mark, 4096 on the retry list read this frame
[numthreads(GROUP, 1, 1)]
void LiquidAmpmLeftovers(uint3 id : SV_DispatchThreadID)
{
    if (AtlasParams.w < 0.5)
        return;
    uint w = AmpmSnapLeft();
    uint p = Counters.Load(AlParity) & 1u;
    float4 a = 0.0;
    uint4 b = 0u;
    uint age = 0u;
    if (id.x < AmpmLeftCap)
    {
        uint mark = Counters.Load(AlMark);
        uint idx = max(mark, w > AmpmLeftCap ? w - AmpmLeftCap : 0u) + id.x;
        if (idx >= w)
            return;
        uint at = AmpmSnapLeftAt() + (idx % AmpmLeftCap) * 32u;
        a = asfloat(Mpm.Load4(at));
        b = Mpm.Load4(at + 16u);
    }
    else
    {
        uint r = id.x - AmpmLeftCap;
        if (r >= min(Counters.Load(AlCount + p * 4u), AlRetryCap))
            return;
        uint at = AlList + (p * AlRetryCap + r) * 32u;
        a = asfloat(Counters.Load4(at));
        b = Counters.Load4(at + 16u);
        age = (b.w >> 16) + 1u;
    }
    float3 n = asfloat(b.xyz);
    uint kind = b.w & 0xffffu;
    uint nl = uint(min(max(a.w, 0.0) * 1e12 + 0.5, 4.0e9));
    // (a falling one's velocity may be any, zero too: only on a surface the normal must be one)
    if (!Finite3(a.xyz) || !(a.w > 0.0) || !Finite3(n) || ((kind & 0x8000u) == 0u && dot(n, n) < 0.25))
    {
        Counters.InterlockedAdd(AlFailed, nl);
        return;
    }
    uint r = AmpmLeftPlace(a.xyz, a.w, n, kind);
    if ((kind & 0x1000u) != 0u)
        return; // (a report, no liquid handed on: not counted, not tried again)
    if (r == 0u)
    {
        Counters.InterlockedAdd(AlLaid, nl);
        return;
    }
    if (r == 1u && age < AlRetryFrames)
    {
        uint q;
        Counters.InterlockedAdd(AlCount + (1u - p) * 4u, 1u, q);
        if (q < AlRetryCap)
        {
            uint at = AlList + ((1u - p) * AlRetryCap + q) * 32u;
            Counters.Store4(at, asuint(a));
            Counters.Store4(at + 16u, uint4(asuint(n), kind | (age << 16)));
            return;
        }
    }
    Counters.InterlockedAdd(AlFailed, nl);
}

// after them (one thread): the mark on to AMPM's count (the entries the ring overwrote before they were taken counted), the
// retry lists swapped
[numthreads(1, 1, 1)]
void LiquidAmpmLeftoversDone(uint3 id : SV_DispatchThreadID)
{
    if (AtlasParams.w < 0.5)
        return;
    uint w = AmpmSnapLeft();
    uint mark = Counters.Load(AlMark);
    if (w > mark)
    {
        uint from = max(mark, w > AmpmLeftCap ? w - AmpmLeftCap : 0u);
        Counters.Store(AlOverwritten, Counters.Load(AlOverwritten) + (from - mark));
        Counters.Store(AlMark, w);
    }
    uint p = Counters.Load(AlParity) & 1u;
    Counters.Store(AlCount + p * 4u, 0u);
    Counters.Store(AlParity, 1u - p);
    Counters.Store(AlWaiting, min(Counters.Load(AlCount + (1u - p) * 4u), AlRetryCap));
}

// ---- (diagnostics, 2026-11-17: the solid surface speed's spikes as the thrusting starts; LIQUID_AMPM_MOTION_PROBE=1) every
// frame, how far the moving records' surfaces moved since the last frame: one group a record, 64 of its triangles' first
// corners; the record that moved most (its largest and its mean displacement, mm) into the bridge's mark buffer at u7.
// StepConstants [1]: 0 clears, 1 probes
static const uint AlProbe = 296u, AlProbeRecords = 300u;
groupshared uint ProbeMax, ProbeSum, ProbeCount;

[numthreads(64, 1, 1)]
void LiquidAmpmMotionProbe(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    if (EmitTotal == 0u)
    {
        if (gid.x == 0u && tid.x == 0u)
        {
            Counters.Store(AlProbe, 0u);
            Counters.Store(AlProbeRecords, 0u);
        }
        return;
    }
    uint record = gid.x;
    if (record >= RecordCount() || (RecordInfo[record].y & 0x200u) == 0u)
        return; // the whole group: uniform
    if (tid.x == 0u)
    {
        ProbeMax = 0u;
        ProbeSum = 0u;
        ProbeCount = 0u;
    }
    GroupMemoryBarrierWithGroupSync();
    GeometryRecord g = Geometries[record];
    uint mm = 0u;
    bool got = false;
    if ((g.Kind & 4u) != 0u && g.MeshSlot < 1024u)
    {
        ByteAddressBuffer indices = MeshIndices[NonUniformResourceIndex(MeshTableIndex(g.MeshSlot))];
        uint indexBytes;
        indices.GetDimensions(indexBytes);
        uint triangles = indexBytes / 12u;
        if (triangles > 0u)
        {
            Triangle t;
            uint corner = (tid.x * max(triangles / 64u, 1u)) % triangles * 3u;
            if (LoadTriangle(record, corner, t) && t.HasPrev)
            {
                float3 d = t.V0 - t.P0;
                if (Finite3(d))
                {
                    mm = min(uint(length(d) * 1000.0 + 0.5), 4095u);
                    got = true;
                }
            }
        }
    }
    if (got)
    {
        InterlockedMax(ProbeMax, mm);
        InterlockedAdd(ProbeSum, mm);
        InterlockedAdd(ProbeCount, 1u);
    }
    GroupMemoryBarrierWithGroupSync();
    if (tid.x == 0u && ProbeCount > 0u)
    {
        uint mean = min(ProbeSum / ProbeCount, 1023u);
        Counters.InterlockedMax(AlProbe, (ProbeMax << 20) | (mean << 10) | min(record, 1023u));
        if (ProbeMax > 50u)
            Counters.InterlockedAdd(AlProbeRecords, 1u);
    }
}
