// KKS RT Bridge, the liquid line (docs/liquid, the design): a GPU particle liquid on the bridge's D3D12 device.
//
// Compute shaders (cs_6_5) with inline ray queries against the bridge's own top-level acceleration structure: the skinned
// characters and the room exactly as the rays see them this frame, not stand-in capsules.
//   * Position Based Fluids (Macklin & Mueller 2013) with a one-sided density constraint (it only pushes apart; the liquid
//     holds together by surface tension instead), masses per particle so liquids of different densities mix;
//   * surface tension: Akinci, Akinci & Teschner 2013's cohesion (symmetrised), its strength from the liquid's own surface
//     tension (N/m) by the surface energy of a pair potential (Kirkwood & Buff 1949: gamma = (pi / 8) n^2 int r^4 phi' dr);
//   * viscosity: XSPH for thin liquids; for thick ones an implicit (backward Euler) solve of Weiler, Koschier, Brand &
//     Bender 2018's viscosity Laplacian, by block Jacobi; the Cross model makes the viscosity follow the shear rate;
//   * surfaces: a particle meeting one either splashes (Weber number) or stays on it, stored as (mesh id, triangle,
//     barycentrics) so it follows the skinning; on the surface it is pinned below the contact-angle hysteresis' hold and
//     slides at a thin film's viscous speed above it; it leaves when gravity or the surface's acceleration beats the
//     adhesion (Young-Dupre: work of adhesion gamma (1 + cos theta)).
// P1, the wetness atlas: a liquid on a surface also wets it. One atlas texture, every participating mesh one rectangle of it
// (its uv0, or uv1 for the room's lightmapped meshes): a sliding drop leaves a film behind (Landau-Levich-Derjaguin
// thickness, less on surfaces it does not wet), a porous material soaks it up (Lucas-Washburn), films evaporate, turbid
// films leave a residue, soaked materials dry. The ray-traced hits and the Unity shaders read the same texture.
// Every kernel is its own entry point (build.ps1: dxc -T cs_6_5 -E <name>), all under the root signature in Liquid.h.
// Nothing here may hang or fault the GPU: every buffer access is range-checked, loops are bounded, non-finite particles die.

#define GROUP 64

// ---- shared with Liquid.h (keep in step)
static const uint HashSize = 131072u;               // LiquidHashSize
static const uint ScanBlock = 2048u;                // cells per scan group (1024 threads x 2)
static const uint ScanBlocks = HashSize / ScanBlock; // 64
static const uint CellStartsAt = HashSize * 4u;      // bytes into Cells: [0, H) counts, [H, 2H] starts, then block sums
static const uint BlockSumsAt = (HashSize * 2u + 1u) * 4u;
static const uint MaxPerCell = 96u;                 // a cell's particles visited at most (a crushed cell holds ~ 20)
static const uint MeshTableSize = 4096u;            // LiquidMeshTableSize
static const uint MaxTypes = 16u;
static const uint MaxProfiles = 32u;
static const uint NoTexture = 0xFFFFFFFFu;
static const float Pi = 3.14159265;
// P1b, the film flow (FilmTiles' layout; gpu.rs FILM_*)
static const uint FilmTexels = 256u;     // one 16 x 16 tile per group
static const uint FilmMaxTiles = 65536u; // a 4096 atlas
static const uint FilmWetAt = 16u;
static const uint FilmSlotAt = FilmWetAt + FilmMaxTiles * 4u;
static const uint FilmListAt = FilmSlotAt + FilmMaxTiles * 4u;
static const uint FilmMaxList = 4096u;                         // the high tier's most flowing tiles
static const uint FilmSpawnAt = FilmListAt + FilmMaxList * 4u; // drops made from films: a count, then particles (64 bytes each)
static const uint FilmMaxSpawns = 256u;

// particle states (Info bits 4-5)
static const uint StateDead = 0u;
static const uint StateFree = 1u;
static const uint StateAttached = 2u;

// Counters (bytes): LiquidCounter* in Liquid.h
static const uint CAlive = 0u;
static const uint CEmitted = 4u;
static const uint CFree = 8u;
static const uint CAttached = 12u;
static const uint CPushed = 16u;
static const uint CInside = 20u;
static const uint CFloating = 24u;
static const uint CHits = 28u;
static const uint CAttachedNew = 32u;
static const uint CDetached = 36u;
static const uint CDied = 40u;
static const uint CMaxCell = 44u;
static const uint CDropped = 48u;
static const uint CCrossings = 52u;
static const uint CFastest = 56u; // mm/s
static const uint CSource = 60u;
// why attached particles let go (together CDetached), and the films the attached ones left (the statistics line)
static const uint CDetachEdge = 64u;   // the surface fell away under it: the ray back onto it found nothing (an edge)
static const uint CDetachPulled = 68u; // pulled off: the surface's acceleration and gravity past the adhesion
static const uint CDetachInside = 72u; // let go inside a closed mesh (none since design section 53: liquid finds a body's outside)
static const uint CTrailColumns = 76u; // columns that left film this frame (behind a receding line, or all of themselves)
static const uint CTrailNl = 80u;      // the film they left, nanolitres
static const uint CFilmGone = 84u;     // columns that became film entirely
static const uint CHandedOver = 88u;   // a coarse liquid's particles that landed in the fine layer, handed to the coarse one
static const uint CFreeTouching = 92u; // free particles with free ones round them: the 3D solve's (the fine layer's rate)
// the deposits' columns this frame, for the film behind them (what of trail = film x rear x speed dt is zero where none is
// left): how many were placed on the atlas, how many recede at their back, how many leave the yield residue (it is under
// their height), their heights summed (um) and speeds along the surface (mm/s), the trail before the strip (nanolitres)
static const uint CDepositColumns = 96u;
static const uint CDepositRecedes = 100u;
static const uint CDepositResidue = 104u;
static const uint CDepositHeightUm = 108u;
static const uint CDepositSpeedMm = 112u;
static const uint CDepositTrailNl = 116u;
static const uint CDepositUnplaced = 120u; // columns on a surface the atlas has no place for (no rectangle, no uv there)
// the volume ledger (design section 41), nanolitres (stochastically rounded): the living particles' volume (the last
// substep), what died this frame (out of bounds, not finite); on an atlas update, the films (clear + turbid), what the
// materials soaked up, the dry residue, and what evaporated since the last update
static const uint CVolumeNl = 124u;
static const uint CDiedNl = 128u;
static const uint CFilmNl = 132u;
static const uint CSoakedNl = 136u;
static const uint CResidueNl = 140u;
static const uint CEvaporatedNl = 144u;
// (design section 48) where columns landed this frame: on a closed mesh (a character's body, face), on a character's other
// parts (hair, clothes, accessories), on the room; the fastest surface under an attached column at the frame's start, raw
// (before the most surface speed): its speed in dm/s (8 bits) over its record (23 bits)
static const uint CLandBody = 148u;
static const uint CLandParts = 152u;
static const uint CLandRoom = 156u;
static const uint CSurfaceFastest = 160u;
// (design section 48) landings split further: on a record flagged passed through (a hidden character's: none should be), on a
// record the tables do not know (no mesh); one mesh each landing on the room and on characters' other parts was on (the
// largest id: an example to name)
static const uint CLandPassed = 164u;
static const uint CLandUnknown = 168u;
static const uint CLandRoomMesh = 172u;
static const uint CLandPartsMesh = 176u;
// (design section 55) closed meshes the liquid takes as solid that its own rays do not meet (an instance mask it leaves out:
// a body the bridge filed as a see-through card), and one of them (the largest mesh id)
static const uint CSolidUnseen = 180u;
static const uint CSolidUnseenMesh = 184u;
// (design section 60) attached columns that lost their surface (its contact not found again at the frame's start), and the
// columns on a character's surface: carried with it (its last positions known) or not (unknown: left where they were)
static const uint CDetachLost = 188u;
static const uint CCarried = 192u;
static const uint CUncarried = 196u;
// (past the statistics, the counters' last word) whether a free particle takes part in this substep (LiquidPredict sets
// it, LiquidClearCells clears it): with none, the density constraint has nothing to do (an attached layer's columns are not
// in it among themselves) and LiquidLambda / LiquidDelta pass straight through
static const uint CSolveFree = 252u;  // the source half's particles this substep (living + new), for the scatter

// instance masks (RTBridge.cpp): characters 0x01, their see-through cards (hair) 0x10, the room 0x04 0x08 0x20 0x40 0x80
static const uint MaskCharacter = 0x01u;
static const uint MaskSolid = 0xEDu; // everything but hair cards (0x10) and the badge (0x02)

// the bridge's geometry records (RtShaders.hlsl GeometryRecord, 224 bytes since 2026-12-13; only some fields are read here, but
// the stride is this struct's size: it must match the bridge's, field for field)
struct GeometryRecord
{
    uint Texture;
    uint MeshSlot;
    uint FirstIndex;
    float Cutoff;
    float AlphaScale;
    uint ColorTexture;
    uint Lightmap;
    uint Kind; // bit 2: MeshPositions holds its positions (then its normals); bit 4: MeshPrevPositions its last frame's
    float4 ST;
    float4 Tint;
    float4 LightmapST;
    uint EmissionTexture;
    float3 Emission;
    float Smoothness;
    float Metallic;
    float Transmission;
    uint Flags;
    float4 PrevRow0;
    float4 PrevRow1;
    float4 PrevRow2;
    float4 NowRow0;
    float4 NowRow1;
    float4 NowRow2;
    float GlowLightShare; // 2026-12-13 (RtShaders.hlsl): the share of its glow that lights the scene (not read here)
    float3 GlowPad;
};

// 64 bytes (LiquidParticle in Liquid.h)
struct Particle
{
    float3 X;        // position (world, m)
    uint Info;       // bits 0-3 liquid type, 4-5 state, 6 on the back side of its contact triangle, 7 has a contact,
                     // 8-12 the contact's wetting profile, 13 pushed out this frame, 16-21 neighbours last step,
                     // 22-25 frames since the contact, 26-31 detach progress (/63)
    float3 V;        // velocity (world, m/s)
    float Layer;     // attached: the layer's height over it the last substep (m; its smoothing length from it); else 0
    float3 SurfaceV; // the contact surface's velocity (m/s)
    float Mass;      // kg
    uint MeshId;     // the contact's mesh (Unity renderer instance id; 0: none, or a surface that does not move)
    uint Corner;     // where the contact triangle's three indices start in that mesh's index buffer
    uint Bary;       // the contact's barycentrics of corners 1 and 2 (unorm16 each)
    uint Normal;     // the contact's geometric normal, towards the particle (octahedral, 2 x 16 bits)
};

// 64 bytes (LiquidEmitter in Liquid.h)
struct Emitter
{
    float3 Pos;
    uint Type;
    float3 Dir;      // unit
    float Speed;     // m/s along Dir
    float3 Vel;      // the emitter's own velocity (a bone moving)
    float Radius;    // nozzle radius (m)
    float CosSpread; // cos of the cone's half angle
    uint First;      // its particles' range in this substep's new particles
    uint Count;
    uint Seed;
    uint Emitted;    // particles it made before this substep
    uint Slots;      // particles in one layer of the jet
    float Age;       // this substep's first particle's age at the substep's end (s)
    float Interval;  // the time between two particles (s)
};

struct LiquidType
{
    float4 A; // x rest density (kg/m3), y particle mass (kg), z surface tension (N/m), w its solids (volume fraction: what a film leaves dry)
    float4 B; // Cross model: x mu0 (Pa s), y mu-infinity (Pa s), z K (s; 0 Newtonian), w n
    float4 C; // x 1 if it asks for the fine layer itself (its spacing), yz unused, w surface tension scale (gamma / (rho d^2), m/s2)
    float4 D; // debug colour (rgb), w the wetness atlas' film channel (0 clear, 1 turbid)
    float4 E; // x yield stress (Pa; Bingham, 0 none); section 62: y the elastic network's shear modulus G (Pa; 0 none), z 1 / its
              // relaxation time (1/s; 0: it does not fade), w its breaking stress (Pa; 0: it never breaks)
    float4 F; // section 72: x 1 / the network's coagulation time (1/s; 0: formed at once), yzw unused
};

cbuffer LiquidFrame : register(b0, space12)
{
    float4 Gravity;         // xyz m/s2, w particle spacing d (m)
    float4 KernelParams;    // x h, y 1 / h, z poly6 315 / (64 pi h^9), w spiky gradient 45 / (pi h^6)
    float4 Step;            // x dt (substep), y 1 / dt, z capacity, w records this frame
    float4 FrameTime;       // x game time since the last simulated frame (s), y 1 / that (0: the surfaces' motion unknown), z frame number, w flags
    float4 Solver;          // x constraint relaxation (fraction), y Jacobi omega, z cohesion kernel 32 / (pi h^9), w 0.01 h^2
    float4 Center;          // xyz the camera, w the kill radius round it (m)
    float4 Collide;         // x inside test length (m), y frames a contact is kept, z most surface speed (m/s), w kill height (y)
    float4 DebugParams;     // x width, y height, z rows bottom-up, w point radius (m)
    float4 DebugExtra;      // x depth readable, y depth width, z depth height, w depth texels per debug texel
    float4 ViewProj0;       // rows of the GPU projection * worldToCamera (D3D clip space)
    float4 ViewProj1;
    float4 ViewProj2;
    float4 ViewProj3;
    float4 InvGpu0;         // rows of its inverse (depth texture values -> world)
    float4 InvGpu1;
    float4 InvGpu2;
    float4 InvGpu3;
    float4 BoxCount;        // x the characters' boxes
    float4 Boxes[16];       // 8 boxes: min (xyz), max (xyz)
    LiquidType Types[16];
    float4 Wetting[32];     // per wetting profile: x cos(advancing angle), y cos(receding angle), z capacity (L/m2), w sorptivity (mm/sqrt s)
    float4 WettingMore[32]; // per wetting profile: x dry rate (um/s), y porosity, z spread anisotropy, w slip length (m)
    float4 AtlasParams;     // x width, y height (texels; 0: no atlas), z encoding (0 float um, 1 log2 in 8 bits), w rectangles
    float4 AtlasTime;       // x the time simulated this frame (deposits), y the atlas update's time step (0: not this frame),
                            // z clear film evaporation (um/s), w how fast the turbid film thins (um/s: its liquid's evaporation
                            // over its volatile fraction 1 - solids; the solids part of what goes becomes residue, AtlasMore.x)
    float4 AtlasMore;       // x the turbid liquid's solids (um of dry residue a micrometre of its film leaves), y the liquid type a turbid
                            // film's drops become (P1b), z their volume (m3: a particle's of that liquid's layer), w 1 if that is the
                            // fine layer
    float4 FilmParams;      // P1b: x substeps this update (0: no film flow), y the substep (s), z most active tiles, w wet above (um)
    float4 FilmFluid;       // P1b: x the clear film's viscosity (Pa s), y the turbid film's, z density (kg/m3), w surface tension (N/m)
    float4 SurfaceParams;   // P2: x width, y height (texels; 0: no surface), z depth copy texels per surface texel, w the fine layer's spacing (m)
    float4 SurfaceMore;     // P2: x lights in Lights (0 - 4), y the coarse layer's spacing (m), z AMPM's finest cell (m, ampm_rt::H0), w unused
    float4 Lights[12];      // P2: lights 0 - 3 as Unity's shaders have them (_KKSU_LightPos, _KKSU_LightColor, _KKSU_LightSpot)
    float4 FilmTable[1248]; // section 59: per liquid type FilmEntries / 2 rows of two (wall stress, F) entries (film.rs, FilmSteady)
    float4 LayerParams;    // section 18: x the attached layer's smallest smoothing length h (m), y 1 / h, z the grid cells it reaches (2),
                            // w 4242.5 (gpu.rs LAYOUT_SENTINEL: the layout check, LiquidFrameBegin)
};

// FrameTime.w flags (LiquidFlag* in Liquid.h)
static const uint FlagClear = 1u;
static const uint FlagViscous = 2u;
static const uint FlagBoundary = 4u; // the solid surfaces count in the density (LiquidWalls, BoundaryDensity)
static const uint FlagPassThrough = 8u; // a record (RecordInfo.y bit 0x400) is no solid for the liquid: a hidden character's
static const uint FlagDebugByType = 16u; // the debug points in their liquid's debug colour (else by state)
static const uint FlagDebugThrough = 32u; // the debug points a solid hides drawn too (dimmed, every other texel)

cbuffer StepConstants : register(b1, space12)
{
    uint SubstepIndex;
    uint EmitTotal;     // new particles this substep
    uint EmitterCount;  // entries in Emitters for this substep
    uint Src;           // which half of Particles is the source (0 / 1)
    uint Parity;        // which half of Pred / Vel is read
    uint LastSubstep;   // 1 on the frame's last substep (statistics)
    uint Seed;
    uint Verify;        // 1: count particles still inside a body after the step
};

RaytracingAccelerationStructure Scene : register(t0, space12);
StructuredBuffer<GeometryRecord> Geometries : register(t1, space12);
StructuredBuffer<uint2> RecordInfo : register(t2, space12); // per record: x mesh id, y bits 0-4 wetting profile, 8 solid, 9 moves, 10 no solid for the liquid (a hidden character)
StructuredBuffer<uint4> MeshTable : register(t3, space12);  // x mesh id (0 empty), y mesh slot, z one of its records, w unused
StructuredBuffer<Emitter> Emitters : register(t4, space12);

RWStructuredBuffer<Particle> Particles : register(u0, space12); // two halves of the capacity: source / sorted
RWStructuredBuffer<float4> Pred : register(u1, space12);        // two halves: predicted positions (xyz) in turn
RWStructuredBuffer<float4> Vel : register(u2, space12);         // two halves: velocities (xyz), kinematic viscosity (w)
RWStructuredBuffer<float> Lambda : register(u3, space12);       // the density constraint's multiplier; later the neighbour count
RWStructuredBuffer<uint2> SortCell : register(u4, space12);     // per sorted particle its cell (packed), for the hash's collisions
RWStructuredBuffer<uint4> Keys : register(u5, space12);         // per source particle: hash entry, rank in it, packed cell
RWByteAddressBuffer Cells : register(u6, space12);
RWByteAddressBuffer Counters : register(u7, space12);
RWStructuredBuffer<float4> Scratch : register(u8, space12);     // per sorted particle: surface normal (xyz), density (w)
RWByteAddressBuffer DebugDepth : register(u9, space12);         // per debug texel: distance (20 bits) | colour (12 bits)
// (design section 54) the world picture's texels, bound in DebugDepth's place for its two dispatches
#define World DebugDepth
// P1, the wetness atlas
StructuredBuffer<float4> Rects : register(t5, space12);         // 2 per rectangle: (x0, y0, w, h) texels; (texels per metre, uv set,
                                                                // profile, asfloat(the mesh's id))
RWByteAddressBuffer Deposits : register(u10, space12);          // this frame's deposits, a hash table of 32-byte entries
                                                                // (DepositStride): texel + 1, clear film (um x 256), turbid film
                                                                // (um x 256), soak (x 65536), the columns' footprint weights (x 4096)
RWStructuredBuffer<uint> TileMap : register(u11, space12);      // per 16 x 16 tile of the atlas: its rectangle + 1 (0: none)
RWByteAddressBuffer Requests : register(u12, space12);          // [0] count, then up to 63 mesh ids that want a rectangle
RWStructuredBuffer<uint4> Walls : register(u13, space12);       // two halves like Particles, per particle: up to 2 solid surfaces
                                                                // next to it as planes, (packed normal towards it,
                                                                // asuint(normal . point)) twice; normal 0: none (PackNormal never
                                                                // gives 0). The sorted half holds this substep's; the scatter
                                                                // carries the last substep's along with the particle

// the bridge's descriptor heap, same ranges and spaces as RtShaders.hlsl
ByteAddressBuffer MeshIndices[4096] : register(t0, space2);
ByteAddressBuffer MeshUVs[4096] : register(t0, space3);
ByteAddressBuffer MeshPositions[4096] : register(t0, space7);
ByteAddressBuffer MeshPrevPositions[4096] : register(t0, space10);
ByteAddressBuffer MeshUV1s[4096] : register(t0, space6); // the room's lightmap coordinates (unique: its wetness rectangle's uv set 1)

// a mesh slot as an index into those tables: callers check slot < 1024 first; min() keeps it in the table in the lanes the
// code skips too. WARP (10.0.26100.9711) fetches the descriptors of inactive lanes as well: an index left over in one of
// them made its generated code read outside the descriptor heap (an access violation, then the device lost; a drop from a
// film was the first place it showed). A null descriptor faults there the same way: the WARP checks give the tables' free
// slots views of a small buffer
uint MeshTableIndex(uint slot) { return min(slot, 1023u); }
Texture2D<float> SceneDepth : register(t0, space13);
RWTexture2D<float4> DebugOut : register(u0, space13);
RWTexture2D<float4> Atlas : register(u1, space13); // P1: the wetness atlas (rgba: clear film, turbid film, soaked, residue)
// the liquid of each texel's films (design section 50; R8G8_UNORM x 255): the clear film's liquid type + 1, the turbid film's,
// 0 none. A null view where the GPU cannot have it: reads 0, writes dropped
// (2026-12-14, R8G8B8A8 now) b: the network's liquid lying there, its layer's thickness in steps of 20 um (the sidecar
// reports its resting particles in turn: LiquidAmpmBridge.hlsli, kind bit 12) - what a dry trace kept on leaving counts
// beside the films (LiquidTraces.cs); a: how fresh that is (255 when reported, to 0 in 8 s unreported: b gone)
RWTexture2D<float4> AtlasTypes : register(u5, space13);
// P1b: the geometry map (per atlas texel: (triangle + 1) << 12 | barycentrics 6 + 6 bits; 0 no surface), rasterized by
// LiquidGeomVS / LiquidGeomPS
Texture2D<uint> GeomMap : register(t1, space13);
// P2, the liquid's surface (section 15 of the design): per texel the front key, the thickness (um), the front distance
// twice and the thickness twice (the smoothing's ping-pong), six planes; and the two textures Unity composites (both
// devices share them)
RWByteAddressBuffer SurfaceWork : register(u2, space13);
RWTexture2D<float4> SurfaceA : register(u3, space13); // the normal (octahedral, -1..1), the front distance (m), the thickness (mm)
RWTexture2D<float4> SurfaceB : register(u4, space13); // r: lights 0 - 3 reach (bits 0 - 3), bits 4 - 7 the mirrored glow's red share; g: the glow's level; b: type (bits 0 - 3), bits 4 - 7 the glow's green share; a: flags (/ 255)
// P1b, the film flow: [0] active tiles, [4] the indirect dispatch (x y z), then per atlas tile (65536 at most) its wet flag, its
// slot in the active list (NoTexture: not active), then the active tiles
RWByteAddressBuffer FilmTiles : register(u14, space12);
// P1b: per active texel (slot * 256 + texel in the tile) 3 float4: the films (clear, turbid) in two halves; (pressure Pa, bead
// height um, flux over the +x and +y faces); (gravity along the texel axes x y m/s2, the outflow limiter, asfloat(mask))
RWStructuredBuffer<float4> Film : register(u15, space12);
// (design section 62) per particle its elastic network's stress, deviatoric and symmetric, two float4s (xx yy zz xy | xz yz):
// two halves like Particles, then this substep's new values (LiquidForces writes them, LiquidApply takes them)
RWStructuredBuffer<float4> Elastic : register(u16, space12);

// ---- small helpers

uint Capacity() { return uint(Step.z); }
uint RecordCount() { return uint(Step.w); }

uint TypeOf(uint info) { return info & 15u; }
uint StateOf(uint info) { return (info >> 4) & 3u; }
uint WithState(uint info, uint state) { return (info & ~0x30u) | (state << 4); }
uint ProfileOf(uint info) { return (info >> 8) & 31u; }
uint WithProfile(uint info, uint profile) { return (info & ~0x1F00u) | ((profile & 31u) << 8); }
uint NeighboursOf(uint info) { return (info >> 16) & 63u; }
uint WithNeighbours(uint info, uint n) { return (info & ~0x3F0000u) | (min(n, 63u) << 16); }
uint ContactAge(uint info) { return (info >> 22) & 15u; }
uint WithContactAge(uint info, uint age) { return (info & ~0x3C00000u) | (min(age, 15u) << 22); }
float DetachProgress(uint info) { return float(info >> 26) / 63.0; }
uint WithDetachProgress(uint info, float p) { return (info & 0x03FFFFFFu) | (uint(saturate(p) * 63.0 + 0.5) << 26); }

bool Finite3(float3 v) { return all(isfinite(v)); }

// a volume (m3) added to a ledger counter in nanolitres, rounded up or down at random (its expectation exact: many small
// amounts, the evaporation of a micrometre over a texel, do not round to nothing); one atomic a wave
void LedgerAdd(uint at, float volume, uint salt);

uint Pcg(uint v)
{
    uint state = v * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    return (word >> 22u) ^ word;
}

float Random(inout uint s)
{
    s = Pcg(s);
    return float(s >> 8) * (1.0 / 16777216.0);
}

uint PackNormal(float3 n)
{
    n /= max(abs(n.x) + abs(n.y) + abs(n.z), 1e-20);
    float2 e = n.xy;
    if (n.z < 0.0)
        e = (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    uint2 q = uint2(saturate(e * 0.5 + 0.5) * 65535.0 + 0.5);
    return q.x | (q.y << 16);
}

float3 UnpackNormal(uint p)
{
    float2 e = float2(float(p & 0xFFFFu), float(p >> 16)) / 65535.0 * 2.0 - 1.0;
    float3 n = float3(e, 1.0 - abs(e.x) - abs(e.y));
    float t = saturate(-n.z);
    n.x += n.x >= 0.0 ? -t : t;
    n.y += n.y >= 0.0 ? -t : t;
    return normalize(n);
}

uint PackBary(float2 b) { uint2 q = uint2(saturate(b) * 65535.0 + 0.5); return q.x | (q.y << 16); }
float2 UnpackBary(uint p) { return float2(float(p & 0xFFFFu), float(p >> 16)) / 65535.0; }

// ---- kernels (SPH)

float Poly6(float r2)
{
    float h2 = KernelParams.x * KernelParams.x;
    if (r2 >= h2)
        return 0.0;
    float d = h2 - r2;
    return KernelParams.z * d * d * d;
}

// the spiky kernel's gradient for x_ij = x_i - x_j at distance r (points from j to i, magnitude 45/(pi h^6) (h - r)^2)
float3 SpikyGrad(float3 xij, float r)
{
    float h = KernelParams.x;
    if (r >= h || r < 1e-9)
        return float3(0.0, 0.0, 0.0);
    float d = h - r;
    return -KernelParams.w * d * d * (xij / r);
}

// SpikyGrad, and for (nearly) coincident particles its r -> 0 limit along a direction hashed from the pair, antisymmetric
// (i and j swapped: the opposite direction). SpikyGrad is 0 there, so particles a corner had stacked on one point were never
// pushed apart again (found by the solver backend experiment: docs/physics, its report's section 0, item 3).
// i, j: this substep's sorted indices, the same in the multiplier and the correction
float3 PairGrad(float3 xij, float r, uint i, uint j)
{
    float h = KernelParams.x;
    if (r >= 1e-6 * h)
        return SpikyGrad(xij, r);
    uint s = Pcg(min(i, j) * 2654435769u ^ max(i, j));
    uint t = Pcg(s);
    float z = float(s >> 8) * (2.0 / 16777216.0) - 1.0;
    float a = float(t >> 8) * (6.2831853 / 16777216.0);
    float rr = sqrt(max(1.0 - z * z, 0.0));
    float3 u = float3(rr * cos(a), rr * sin(a), z);
    return -KernelParams.w * h * h * (i > j ? -u : u);
}

// (design section 64) the surface tension, Brackbill, Kothe & Zemach 1992's continuum surface force gamma kappa grad c, kappa
// = -div n, on this kernel (h = 2 d, the colour gradient smoothed as in LiquidForces): what it sums to on a drop over its
// Laplace pressure 2 gamma / R, 4 - 14 spacings across, is 0.58 - 0.65 ordered, 0.59 - 0.72 disordered by 5 % of a spacing,
// 0.61 on the engine's own particles (worked out on the CPU, the kernel's constant as Akinci's J was): the colour field,
// carried by the liquid's particles alone (no air outside), is cut short at the last of them, and the curvature over a
// kernel a third of a 1 cm drop's radius comes out high. Divided out here
static const float CsfCalibration = 0.60;
// the normals: where the smoothed colour gradient stands out of the particles' disorder, |grad c| h past this (about 1 at
// the surface, some 0.01 inside a relaxed drop smoothed)
static const float CsfNormal = 0.1;

// (design section 64) the jet's layers as they leave the nozzle, their spacing across the jet over the nominal one. At the
// nominal spacing the sunflower's densest spot (its slots 3 - 8, round the centre) has an SPH density 1.045 rho_0 on this
// kernel (any nozzle of more than 30 particles a layer; its middle 1.009, the kernel's own sum over a cubic lattice): the
// one-sided density solve pushed it apart in a substep as each layer came out, and the push became speed (a 0.3 m/s slug
// left with 60 mm/s of stirring and a spray off its back). Loosened by sqrt(1.045) across, its densest spot is at rest
// density and the rest some 3 % under it, which the surface tension takes up gently (with no surface tension, the slug's
// stirring 1.5 mm/s); a liquid laid down too dense is thrown apart, one laid down a little loose is not
static const float EmitLoosen = 1.0222;

// (design section 64) the free parcels' excluded volume (section 40), its diameter in spacings. At d it was hard spheres at
// a packing fraction of pi / 6 = 0.52 at the liquid's number density 1 / d^3, past hard spheres' freezing at 0.494 (Hoover &
// Ree 1968): a liquid whose every pair must keep d apart can only be a crystal, and the nozzle's sunflower layers (nearest
// neighbours 0.87 - 0.95 d) were pushed apart as they came out, 60 mm/s of stirring in a 0.3 m/s slug and a spray at up
// to 0.9 m/s off its back. It is what keeps a thin stream's parcels apart where the density constraint has too few
// neighbours to: at 0.8 d a plate swept through a falling stream left 9 - 13 of them behind it, pressed through it by those
// it struck. So as large as leaves the liquid as the nozzle lays it alone, just under its closest pair (0.891 d, the
// sunflower loosened by EmitLoosen): 0.88 d, a packing fraction of 0.36, a fluid's
static const float ExcludedDiameter = 0.88;

// Akinci 2013's cohesion spline: since design section 64 only between a column of the attached layer and the 3D liquid
// beside it that is not its own layer (free particles, a crease's other face), along the column's surface (LiquidForces)
float Cohesion(float r)
{
    float h = KernelParams.x;
    if (r >= h || r <= 0.0)
        return 0.0;
    float a = (h - r) * (h - r) * (h - r) * r * r * r;
    float h6 = h * h * h * h * h * h;
    return Solver.z * (2.0 * r > h ? a : 2.0 * a - h6 / 64.0);
}

// ---- the hash grid

int3 CellOf(float3 p) { return int3(floor(p * KernelParams.y)); }

uint HashEntry(int3 c)
{
    uint3 u = asuint(c);
    return ((u.x * 73856093u) ^ (u.y * 19349663u) ^ (u.z * 83492791u)) & (HashSize - 1u);
}

uint2 PackCell(int3 c)
{
    uint3 u = uint3(c + 1048576) & 0x1FFFFFu; // 21 bits each: +-10 km at 1 cm cells
    return uint2(u.x | (u.y << 21), (u.y >> 11) | (u.z << 10));
}

uint CellStart(uint entry) { return Cells.Load(CellStartsAt + entry * 4u); }

// ---- the bridge's meshes (FindMesh: FindMeshRect without the rectangle, below)

uint FindMeshRect(uint meshId, out uint record, out uint rect)
{
    record = 0u;
    rect = 0u;
    if (meshId == 0u)
        return NoTexture;
    uint at = Pcg(meshId) & (MeshTableSize - 1u);
    [loop]
    for (uint probe = 0u; probe < 32u; probe++)
    {
        uint4 e = MeshTable[(at + probe) & (MeshTableSize - 1u)];
        if (e.x == 0u)
            return NoTexture;
        if (e.x == meshId)
        {
            record = e.z;
            rect = e.w; // its wetness rectangle + 1 (0: none)
            return e.y;
        }
    }
    return NoTexture;
}

uint FindMesh(uint meshId, out uint record)
{
    uint rect;
    return FindMeshRect(meshId, record, rect);
}

struct Triangle
{
    float3 V0, V1, V2; // world, this frame
    float3 P0, P1, P2; // world, the last traced frame (the same when not known)
    bool HasPrev;
    bool Jumped; // (2026-11-17) its pose this frame is no motion from the last (RecordInfo.y 0x800): where it was, not how fast
};

// a triangle of a mesh that has its positions in the bridge's tables (record kind bit 2), this frame and last
bool LoadTriangle(uint record, uint corner, out Triangle t)
{
    t = (Triangle)0;
    if (record >= RecordCount())
        return false;
    GeometryRecord g = Geometries[record];
    if ((g.Kind & 4u) == 0u || g.MeshSlot >= 1024u)
        return false;
    ByteAddressBuffer indices = MeshIndices[NonUniformResourceIndex(MeshTableIndex(g.MeshSlot))];
    uint indexBytes;
    indices.GetDimensions(indexBytes);
    if (corner >= indexBytes / 4u || corner * 4u + 12u > indexBytes)
        return false;
    uint3 c = indices.Load3(corner * 4u);
    ByteAddressBuffer positions = MeshPositions[NonUniformResourceIndex(MeshTableIndex(g.MeshSlot))];
    uint bytes;
    positions.GetDimensions(bytes);
    uint highest = max(c.x, max(c.y, c.z));
    if (highest >= 0x10000000u || (highest + 1u) * 12u > bytes / 2u) // positions then normals
        return false;
    float3x4 now = float3x4(g.NowRow0, g.NowRow1, g.NowRow2);
    t.V0 = mul(now, float4(asfloat(positions.Load3(c.x * 12u)), 1.0));
    t.V1 = mul(now, float4(asfloat(positions.Load3(c.y * 12u)), 1.0));
    t.V2 = mul(now, float4(asfloat(positions.Load3(c.z * 12u)), 1.0));
    t.P0 = t.V0;
    t.P1 = t.V1;
    t.P2 = t.V2;
    t.Jumped = (RecordInfo[record].y & 0x800u) != 0u;
    if ((g.Kind & 16u) != 0u)
    {
        ByteAddressBuffer then = MeshPrevPositions[NonUniformResourceIndex(MeshTableIndex(g.MeshSlot))];
        uint thenBytes;
        then.GetDimensions(thenBytes);
        if ((highest + 1u) * 12u <= thenBytes)
        {
            float3x4 prev = float3x4(g.PrevRow0, g.PrevRow1, g.PrevRow2);
            float3 p0 = mul(prev, float4(asfloat(then.Load3(c.x * 12u)), 1.0));
            float3 p1 = mul(prev, float4(asfloat(then.Load3(c.y * 12u)), 1.0));
            float3 p2 = mul(prev, float4(asfloat(then.Load3(c.z * 12u)), 1.0));
            if (Finite3(p0) && Finite3(p1) && Finite3(p2))
            {
                t.P0 = p0;
                t.P1 = p1;
                t.P2 = p2;
                t.HasPrev = true;
            }
        }
    }
    return Finite3(t.V0) && Finite3(t.V1) && Finite3(t.V2);
}

float3 TriPoint(float3 a, float3 b, float3 c, float2 bary) { return a * (1.0 - bary.x - bary.y) + b * bary.x + c * bary.y; }

// how far that point of the surface moved since the last frame (m), however long the frame was: a hitch (a load, a garbage
// collection, a screenshot) moves the body by its animation's whole jump in one frame; 0 where its last position is unknown
// or it moved more than a metre (a pose snapped, a new scene)
float3 SurfaceMoved(Triangle t, float2 bary)
{
    if (!t.HasPrev)
        return float3(0.0, 0.0, 0.0);
    float3 d = TriPoint(t.V0, t.V1, t.V2, bary) - TriPoint(t.P0, t.P1, t.P2, bary);
    return Finite3(d) && dot(d, d) <= 1.0 ? d : float3(0.0, 0.0, 0.0);
}

// how fast that point of the surface moves (m/s); 0 where its last position is unknown or it jumped (a pose snapped). A
// record whose character's animator switched pose this frame with no blend (the game's H scenes at every change of motion:
// up to half a metre in one frame, 2 - 10 m/s read as velocity, the liquid flung off; 2026-11-17) is the same: its motion
// this frame is a jump, not a speed. Where the surface went is still known (SurfaceMoved: what lies on it goes with it)
float3 SurfaceVelocity(Triangle t, float2 bary)
{
    if (!t.HasPrev || t.Jumped || FrameTime.y <= 0.0)
        return float3(0.0, 0.0, 0.0);
    float3 d = TriPoint(t.V0, t.V1, t.V2, bary) - TriPoint(t.P0, t.P1, t.P2, bary);
    if (!Finite3(d) || dot(d, d) > 1.0)
        return float3(0.0, 0.0, 0.0);
    float3 v = d * FrameTime.y;
    float speed = length(v);
    return speed > Collide.z ? v * (Collide.z / speed) : v;
}

// (design section 48) the fastest surface this frame and its record, raw: a surface far faster than a body moves is one whose
// last positions do not match its present ones
void NoteSurfaceSpeed(Triangle t, float2 bary, uint record)
{
    if (!t.HasPrev || t.Jumped || FrameTime.y <= 0.0)
        return;
    float3 d = TriPoint(t.V0, t.V1, t.V2, bary) - TriPoint(t.P0, t.P1, t.P2, bary);
    if (!Finite3(d) || dot(d, d) > 1.0)
        return;
    uint speed = uint(min(length(d) * FrameTime.y * 10.0, 255.0));
    if (speed > 0u)
        Counters.InterlockedMax(CSurfaceFastest, (speed << 23) | min(record, 0x7FFFFFu));
}

struct Hit
{
    bool Valid;
    float T;
    uint Record;
    uint Corner;
    float2 Bary;
    bool Front;
};

Hit TraceSegment(float3 origin, float3 dir, float length, uint mask)
{
    Hit h = (Hit)0;
    if (!(length > 0.0) || !Finite3(origin) || !Finite3(dir))
        return h;
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = 0.0;
    ray.TMax = length;
    if ((asuint(FrameTime.w) & FlagPassThrough) != 0u)
    {
        // a character the user hid is no solid for the liquid (design section 46): its triangles are candidates that are
        // not committed (only while there is one: the opaque traversal below is cheaper)
        RayQuery<RAY_FLAG_FORCE_NON_OPAQUE> c;
        c.TraceRayInline(Scene, RAY_FLAG_NONE, mask, ray);
        [loop]
        for (uint guard = 0u; guard < 64u && c.Proceed(); guard++)
        {
            if (c.CandidateType() != CANDIDATE_NON_OPAQUE_TRIANGLE)
                continue;
            uint record = c.CandidateInstanceID() + c.CandidateGeometryIndex();
            if (record < RecordCount() && (RecordInfo[record].y & 0x400u) != 0u)
                continue;
            c.CommitNonOpaqueTriangleHit();
        }
        if (c.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
        {
            h.Valid = true;
            h.T = c.CommittedRayT();
            h.Record = c.CommittedInstanceID() + c.CommittedGeometryIndex();
            h.Bary = c.CommittedTriangleBarycentrics();
            h.Front = c.CommittedTriangleFrontFace();
            h.Corner = 0u;
            if (h.Record < RecordCount())
                h.Corner = Geometries[h.Record].FirstIndex + c.CommittedPrimitiveIndex() * 3u;
        }
        return h;
    }
    RayQuery<RAY_FLAG_FORCE_OPAQUE> q;
    q.TraceRayInline(Scene, RAY_FLAG_NONE, mask, ray);
    // every candidate is opaque: traversal finishes in the first Proceed (the bound is only a guard)
    [loop]
    for (uint guard = 0u; guard < 8u && q.Proceed(); guard++)
    {
    }
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        h.Valid = true;
        h.T = q.CommittedRayT();
        h.Record = q.CommittedInstanceID() + q.CommittedGeometryIndex();
        h.Bary = q.CommittedTriangleBarycentrics();
        h.Front = q.CommittedTriangleFrontFace();
        h.Corner = 0u;
        if (h.Record < RecordCount())
            h.Corner = Geometries[h.Record].FirstIndex + q.CommittedPrimitiveIndex() * 3u;
    }
    return h;
}

// a surface liquid can lie on, along a segment (design section 53): the first hit that is not a closed mesh's face seen from
// behind. Liquid is on a body's outside only, and a game body's mesh runs into itself (a thigh pressed into the torso, the
// crotch, the armpits): there one part's outside lies inside another part, and seen from it the other part's faces are back
// faces. Taken for the body's wall, they made columns lying on the outside "inside the body": pushed through it into the
// next part and let go to fall through the body (the bot, the crotch in an H pose: hundreds a second, liquid on the floor
// under her, 25 - 32 m/s). Each part's outside is a surface; what is really inside a body the frame start's inside test
// moves out (it sees the back faces: TraceSegment)
Hit TraceFaces(float3 origin, float3 dir, float length, uint mask, uint mode)
{
    // marched with first hits (a hit to pass by: on from just past it). Which side of a triangle a ray meets is the committed
    // hit's (TraceSegment's): a candidate's own (CandidateTriangleFrontFace) read as the back on WARP, and every closed mesh
    // was passed by
    Hit none = (Hit)0;
    float travelled = 0.0;
    [loop]
    for (uint step = 0u; step < 8u; step++)
    {
        Hit h = TraceSegment(origin + dir * travelled, dir, length - travelled, mask);
        if (!h.Valid)
            return none;
        uint flags = h.Record < RecordCount() ? RecordInfo[h.Record].y : 0u;
        bool closed = (flags & 0x100u) != 0u;
        bool closedBack = closed && !h.Front;
        // 0 outside: not a closed mesh seen from inside; 1 leaving: only that; 2 the first closed face either way; 3 the first
        // face of the room (not a character's)
        if (mode == 0u ? !closedBack : mode == 1u ? closedBack : mode == 2u ? closed : (flags & 0x200u) == 0u)
        {
            h.T += travelled;
            return h;
        }
        travelled += h.T + 1e-5;
        if (travelled >= length)
            return none;
    }
    return none;
}
Hit TraceOutside(float3 origin, float3 dir, float length, uint mask) { return TraceFaces(origin, dir, length, mask, 0u); }
// the first face along a segment through which it leaves a closed mesh (one seen from behind; section 53): the way out of a
// body for liquid inside it (InsideSolid), past another part's faces it meets from outside on the way
Hit TraceLeaving(float3 origin, float3 dir, float length, uint mask) { return TraceFaces(origin, dir, length, mask, 1u); }

// what a hit means for the liquid: the point, the normal facing where the ray came from, the surface's motion and wetting
struct Contact
{
    float3 P;
    float3 N;        // geometric normal, towards the ray's origin
    float3 SurfaceV;
    uint MeshId;     // 0: not followable (no positions in the bridge's tables, or the room: it does not move)
    uint Corner;
    uint Bary;
    uint Profile;
    bool Back;       // the ray's origin is on the back side of the triangle's own normal
    bool Solid;
    bool Character;
};

// a surface whose triangles are not in the bridge's tables (no geometry record): its plane from two more rays beside the
// first, a quarter of a particle spacing off to each side (-dir if either misses: an edge). An attached particle on it
// needs the real normal: along -dir, gravity had a part along a tilted plane and slid the drops off a level floor
float3 PlaneFromRays(float3 origin, float3 dir, float t)
{
    float3 side = abs(dir.y) < 0.9 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
    float3 u = normalize(cross(dir, side));
    float3 v = cross(dir, u);
    float off = 0.25 * Gravity.w;
    Hit a = TraceSegment(origin + u * off, dir, t + 4.0 * off, MaskSolid);
    Hit b = TraceSegment(origin + v * off, dir, t + 4.0 * off, MaskSolid);
    if (!a.Valid || !b.Valid)
        return -dir;
    float3 p0 = origin + dir * t;
    float3 n = cross(origin + u * off + dir * a.T - p0, origin + v * off + dir * b.T - p0);
    float len2 = dot(n, n);
    if (!(len2 > 1e-24))
        return -dir;
    n *= rsqrt(len2);
    return dot(n, dir) > 0.0 ? -n : n;
}

Contact MakeContact(Hit h, float3 origin, float3 dir)
{
    Contact c = (Contact)0;
    c.P = origin + dir * h.T;
    c.N = -dir;
    c.Back = !h.Front;
    if (h.Record >= RecordCount())
        c.N = PlaneFromRays(origin, dir, h.T);
    if (h.Record < RecordCount())
    {
        uint2 info = RecordInfo[h.Record];
        c.Profile = info.y & 31u;
        c.Solid = (info.y & 0x100u) != 0u;
        c.Character = (info.y & 0x200u) != 0u;
        Triangle t;
        if (LoadTriangle(h.Record, h.Corner, t))
        {
            float3 n = cross(t.V1 - t.V0, t.V2 - t.V0);
            float len2 = dot(n, n);
            if (len2 > 1e-24)
            {
                n *= rsqrt(len2);
                c.N = dot(n, dir) > 0.0 ? -n : n;
            }
            c.SurfaceV = SurfaceVelocity(t, h.Bary);
            // P1: the room's meshes too (where the liquid wets them); following a mesh that does not move is a no-op
            c.MeshId = info.x;
            c.Corner = h.Corner;
            c.Bary = PackBary(h.Bary);
        }
    }
    return c;
}

// (design section 48) where a column landed: a closed mesh (a character's body, face), a character's other part, the room
void NoteLanding(uint record)
{
    uint2 info = record < RecordCount() ? RecordInfo[record] : uint2(0u, 0u);
    if (info.x == 0u)
        Counters.InterlockedAdd(CLandUnknown, 1u);
    else if ((info.y & 0x400u) != 0u)
        Counters.InterlockedAdd(CLandPassed, 1u);
    else if ((info.y & 0x100u) != 0u)
        Counters.InterlockedAdd(CLandBody, 1u);
    else if ((info.y & 0x200u) != 0u)
    {
        Counters.InterlockedAdd(CLandParts, 1u);
        Counters.InterlockedMax(CLandPartsMesh, info.x);
    }
    else
    {
        Counters.InterlockedAdd(CLandRoom, 1u);
        Counters.InterlockedMax(CLandRoomMesh, info.x);
    }
}

// the attached / anchored particle's surface point again, from (mesh, corner, barycentrics), this frame's pose; whether
// that surface's last positions are known (it can be followed) and whether it is a character's
bool FollowContact(Particle p, out float3 position, out float3 normal, out float3 surfaceV, out float3 moved, out bool prevKnown,
                   out bool character)
{
    position = p.X;
    normal = UnpackNormal(p.Normal);
    surfaceV = float3(0.0, 0.0, 0.0);
    moved = float3(0.0, 0.0, 0.0);
    prevKnown = false;
    character = false;
    uint record;
    uint slot = FindMesh(p.MeshId, record);
    if (slot == NoTexture || record >= RecordCount() || Geometries[record].MeshSlot != slot)
        return false;
    Triangle t;
    if (!LoadTriangle(record, p.Corner, t))
        return false;
    float2 bary = UnpackBary(p.Bary);
    float3 n = cross(t.V1 - t.V0, t.V2 - t.V0);
    float len2 = dot(n, n);
    if (!(len2 > 1e-24))
        return false;
    n *= rsqrt(len2);
    bool back = ((p.Info >> 6) & 1u) != 0u;
    normal = back ? -n : n;
    position = TriPoint(t.V0, t.V1, t.V2, bary);
    surfaceV = SurfaceVelocity(t, bary);
    moved = SurfaceMoved(t, bary);
    prevKnown = t.HasPrev;
    character = (RecordInfo[record].y & 0x200u) != 0u;
    NoteSurfaceSpeed(t, bary, record);
    return Finite3(position);
}

bool FollowContact(Particle p, out float3 position, out float3 normal, out float3 surfaceV, out float3 moved)
{
    bool prevKnown, character;
    return FollowContact(p, position, normal, surfaceV, moved, prevKnown, character);
}

void StoreContact(inout Particle p, Contact c)
{
    p.MeshId = c.MeshId;
    p.Corner = c.Corner;
    p.Bary = c.Bary;
    p.Normal = PackNormal(c.N);
    p.SurfaceV = c.SurfaceV;
    uint info = WithProfile(p.Info, c.Profile) | 0x80u; // has a contact
    info = c.Back ? (info | 0x40u) : (info & ~0x40u);
    p.Info = WithContactAge(info, 0u);
}

float Radius() { return 0.5 * Gravity.w; }

// whether a point on a body's surface lies inside another part of it (design section 53): the first closed face out along the
// surface's outward normal is one it leaves a part through. A part's outside there is hidden in the other part: no surface
bool HiddenInBody(float3 surface, float3 outward)
{
    Hit h = TraceFaces(surface + outward * (0.5 * Radius()), outward, 0.3, MaskCharacter, 2u);
    return h.Valid && !h.Front;
}

LiquidType TypeData(uint info) { return Types[min(TypeOf(info), MaxTypes - 1u)]; }

// (design section 62) a particle's elastic stress: where it is (a half, or this substep's new values), loaded, stored, cleared
// (design section 71) five float4s a particle: the first two a free particle's stress tensor or a column's elastic offset
// (section 67); the next two a column's network stress in the layer's plane (MembraneLoad / MembraneStore); the fifth's x
// the particle's age, s since it was made (section 72: its network forms over its coagulation time)
static const uint ElasticStride = 5u;
uint ElasticAt(uint side, uint i) { return (side * Capacity() + i) * ElasticStride; }
uint ElasticNewAt(uint i) { return (2u * Capacity() + i) * ElasticStride; }
// (design section 67) a column of the attached layer keeps its network's elastic offset in the same slots: the offset in
// the first float4's xyz, this substep's step of it in the second's, ColumnNetwork in the second's w (a free particle's
// stress tensor has 0 there). Each side reads the other's as a fresh network: a particle that joins the layer, or leaves
// it, starts unstrained
static const float ColumnNetwork = 1.0;
float3x3 StressLoad(uint at)
{
    float4 a = Elastic[at], b = Elastic[at + 1u];
    if (b.w == ColumnNetwork)
        return (float3x3)0;
    return float3x3(a.x, a.w, b.x, a.w, a.y, b.y, b.x, b.y, a.z);
}
void StressStore(uint at, float3x3 s)
{
    Elastic[at] = float4(s[0][0], s[1][1], s[2][2], s[0][1]);
    Elastic[at + 1u] = float4(s[0][2], s[1][2], 0.0, 0.0);
}
void StressClear(uint at)
{
    Elastic[at] = float4(0.0, 0.0, 0.0, 0.0);
    Elastic[at + 1u] = float4(0.0, 0.0, 0.0, 0.0);
}
// all of a particle's slots: a new particle's network is unstrained
void ElasticClear(uint at)
{
    [unroll]
    for (uint k = 0u; k < ElasticStride; k++)
        Elastic[at + k] = float4(0.0, 0.0, 0.0, 0.0);
}
void ElasticCopy(uint from, uint to)
{
    [unroll]
    for (uint k = 0u; k < ElasticStride; k++)
        Elastic[to + k] = Elastic[from + k];
}
// (design section 71) a column's network stress in the layer's plane, world axes, kept tangent to its surface: loaded onto
// the plane of normal n (the column moves over a curved surface), MembraneMark in the second float4's w (else none yet: a
// column new to the layer starts unstrained)
static const float MembraneMark = 2.0;
float3x3 MembraneLoad(uint at, float3 n)
{
    float4 a = Elastic[at + 2u], b = Elastic[at + 3u];
    if (b.w != MembraneMark || !Finite3(a.xyz) || !isfinite(a.w) || !Finite3(b.xyz))
        return (float3x3)0;
    float3x3 sigma = float3x3(a.x, a.w, b.x, a.w, a.y, b.y, b.x, b.y, a.z);
    float3x3 tangent = float3x3(1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0) - float3x3(n.x * n, n.y * n, n.z * n);
    return mul(tangent, mul(sigma, tangent));
}
void MembraneStore(uint at, float3x3 sigma)
{
    Elastic[at + 2u] = float4(sigma[0][0], sigma[1][1], sigma[2][2], sigma[0][1]);
    Elastic[at + 3u] = float4(sigma[0][2], sigma[1][2], 0.0, MembraneMark);
}

// how fast a liquid soaks into a porous material against water, whose sorptivity the wetting profiles give (Lucas-Washburn:
// S ~ sqrt(r gamma cos(theta) / (2 mu)) in the same pores; the contact angle taken as water's, design section 58): sqrt(gamma
// / gamma_water x mu_water / mu0), mu0 the liquid's viscosity at rest (wicking shears it at a few per second: a Cross model's
// zero-shear viscosity). Every liquid soaked at water's rate: semen's 30 Pa s gel, 170 times slower than water, vanished into
// cotton in a few hundredths of a second instead of standing on it for minutes
float SorptivityScale(uint type)
{
    LiquidType t = Types[min(type, MaxTypes - 1u)];
    return sqrt(max(t.A.z, 1e-4) / 0.0728 * 1.0e-3 / max(t.B.x, 1e-6));
}

// a particle's mass in the 3D solve (density, its constraint, forces, viscosity): one particle's at most, however much has
// coalesced into it. A column of the attached layer holds the rest over its base up to the layer's height (as one heavy point
// it held other liquid millimetres off, so that a heap could not join it); one that has left the surface, a drop of that
// volume, holds it round itself (as 30 particles on one point beside a floor the constraint pushed it off by up to half a
// kernel a substep, and the push became its speed: heavy drops off a body skimmed metres across the floor at 3 m/s)
float Mass3D(Particle p) { return min(p.Mass, TypeData(p.Info).A.y); }

// ---- the attached layer (the design, sections 18, 22): liquid lying on a surface is a thin layer, depth-averaged (the
// thin-film / shallow-water equations in SPH form). Each attached particle is a column of it; the layer's height H is the 2D
// SPH sum of the columns' volumes over the surface, at each column's own smoothing length h_i = 1.6 sqrt(V / H) (between h
// and 2 h, about 8 neighbours): as a layer spreads and thins its columns keep their neighbours and it stays one continuum.
// (With one fixed length a spreading layer lost its neighbours: an impact threw the columns apart like a granular gas, and
// past the kernel's radius nothing ever drew them back: 30 mL on a floor lay as thousands of separate dots.) Its forces:
//   * the pressure, depth-averaged: hydrostatic -g_n grad H (energy form, from the sum V rho g_n H / 2; g_n gravity into the
//     surface) and the capillary pressure's -(1 / rho) grad p, p = -gamma lap H (the thin film's surface energy gamma |grad H|^2
//     / 2; Brookshaw's Laplacian, LiquidLayerCurvature);
//   * artificial viscosity between columns closing in (Monaghan 1992, at the layer's fastest wave speed): an impact's
//     compression is damped, not flung out;
//   * at the contact line only (16 directions round each column's footprint, open where no neighbour's covers the rim) the
//     wetting force sigma = gamma (1 - cos theta_e) per length pulling the edge in (the spreading coefficient, -S; de Gennes
//     2004): against the hydrostatic push rho g H^2 / 2 a puddle's height 2 l_c sin(theta_e / 2).
// Inside the layer no attraction: a film thins and recedes from its edges, it does not tear inside. (Tried before and dropped:
// sigma / H as every column's energy, the tensile instability; Akinci's cohesion between columns, attractive inside the layer
// too, pulled it into separate dots.)
// The surface's friction: the viscous shear across the layer (Nusselt profile, Navier slip); at the contact line the
// hysteresis as Coulomb friction (gamma (cos theta_r - cos theta_a) / 2 per length; a whole drop: Furmidge 1962) and the
// wedge's viscous dissipation (de Gennes 1985, Cox 1986: 3 mu ln(L / lambda) / theta per length and speed).
//
// Keys after the scatter (free until the next prediction), per sorted particle:
//   x  attached: the layer's height H (m, asfloat); free: the attached particle it merges into + 1 (0: none)
//   y  the layer's acceleration x, y (f16 pairs, m/s2);  z  its z (low half), the open contact line (16 direction bits, high)
//   w  attached: other columns coalesce into it this substep (LiquidForces sets it, LiquidApply gathers them)
// Scratch.x of an attached particle, after LiquidForces: the capillary pressure -gamma lap H (Pa)

static const uint LayerBins = 16u;
// Info bit: attached this substep by hitting the solid (LiquidFinish): it neither coalesces nor takes another column's mass
// this substep (its layer data are not there yet); cleared in LiquidApply
static const uint FreshAttach = 0x8000u;
static const float LayerLog = 12.0; // ln(L / lambda): drop size (mm) over the molecular cut-off (nm), ~ ln(1e6)

// the layer's kernel: Wendland C2 in 2D over the surface (no pairing instability; Dehnen & Aly 2012), radius h, and dW/dr
float LayerWh(float r, float h)
{
    float q = r / h;
    if (q >= 1.0)
        return 0.0;
    float a = 1.0 - q;
    return 7.0 / (Pi * h * h) * a * a * a * a * (1.0 + 4.0 * q);
}

float LayerWSlopeh(float r, float h)
{
    float q = r / h;
    if (q >= 1.0)
        return 0.0;
    float a = 1.0 - q;
    return -140.0 / (Pi * h * h * h) * q * a * a * a;
}

// at the smallest smoothing length h (a column's height before its neighbours are known)
float LayerW(float r) { return LayerWh(r, LayerParams.x); }

// a column's smoothing length: 1.6 times its share of the layer's area sqrt(V / H), about 8 neighbours (Springel &
// Hernquist 2002's adaptive length, in 2D), between h and 2 h (the grid cells FOR_LAYER reaches)
float LayerSmoothing(float volume, float height)
{
    return clamp(1.6 * sqrt(volume / max(height, 1e-7)), LayerParams.x, 2.0 * LayerParams.x);
}

// the artificial viscosity's strength (Monaghan 1992's alpha)
static const float LayerAlpha = 0.5;
// the most a column of the layer holds when columns coalesce (LiquidForces): rho H d^2, the liquid over one particle's
// spacing squared: at most one column per d^2 where the layer is thick, more lighter ones where it is not. (Liquid going
// straight into the mass of the column it landed on, 8 particles' worth at most, made heavy columns where the layer was
// only 1.4 mm high: their own smoothing length reaches 2 h at a height of 2.56 V / (2 h)^2, 2 mm for 8 particles at 1.5
// mm, and where such columns spread thinner they lost their neighbours: two drops on a floor lay as 11 pieces)
float ColumnMost(LiquidType t, float height) { return max(t.A.x * height * Gravity.w * Gravity.w, t.A.y); }

// two particles of one layer: both attached, on the same side of the same sheet (not across a fold or a thin plate)
bool LayerPair(float3 ni, float3 xij, Particle pk)
{
    float3 nk = UnpackNormal(pk.Normal);
    return StateOf(pk.Info) == StateAttached && dot(ni, nk) > 0.5 && abs(dot(ni + nk, xij)) < 2.0 * Gravity.w; // symmetric
}

// the hydrostatic energy's derivative per volume d(rho g_n H / 2) / dH; g_n gravity into the surface (< 0 under a ceiling:
// the layer draws together into hanging drops)
float LayerHydrostatic(LiquidType t, float3 n) { return 0.5 * t.A.x * -dot(Gravity.xyz, n); }

// the wetting force per contact line length, gamma (1 - cos theta_e)
float LayerWetting(LiquidType t, uint profile)
{
    float4 w = Wetting[min(profile, MaxProfiles - 1u)];
    return t.A.z * (1.0 - clamp(0.5 * (w.x + w.y), -1.0, 1.0));
}

// an orthonormal basis of the surface (Duff et al. 2017)
void TangentBasis(float3 n, out float3 t1, out float3 t2)
{
    float s = n.z >= 0.0 ? 1.0 : -1.0;
    float a = -1.0 / (s + n.z);
    float b = n.x * n.y * a;
    t1 = float3(1.0 + s * n.x * n.x * a, s * b, -s * n.x);
    t2 = float3(b, s + n.y * n.y * a, -n.y);
}

// the open contact line's length projected across direction u (m): a column's footprint (radius sqrt(V / (pi H))) over its
// uncovered directions, sum |cos| d phi (a lone drop: 4 a, twice its width, front and back)
float ContactLineAcross(float3 u, float3 n, uint open, float volume, float height)
{
    if (open == 0u)
        return 0.0;
    float3 t1, t2;
    TangentBasis(n, t1, t2);
    float phi = atan2(dot(u, t2), dot(u, t1));
    float sum = 0.0;
    [unroll]
    for (uint b = 0u; b < LayerBins; b++)
        if ((open >> b) & 1u)
            sum += abs(cos((float(b) + 0.5) * (2.0 * Pi / float(LayerBins)) - phi));
    return sqrt(volume / (Pi * max(height, 1e-6))) * sum * (2.0 * Pi / float(LayerBins));
}

// Young-Dupre: the work of adhesion gamma (1 + cos theta), as an acceleration of one particle-sized drop (force per contact
// line length gamma x the contact line pi d, over the mass rho d^3): what holds it against a pull off the surface
float AdhesionAccel(LiquidType t, uint profile)
{
    float4 w = Wetting[min(profile, MaxProfiles - 1u)];
    return Pi * t.C.w * (1.0 + 0.5 * (w.x + w.y));
}

// viscosity (Pa s) by the Cross model at shear rate g (1/s)
float CrossViscosity(LiquidType t, float g)
{
    if (t.B.z <= 0.0)
        return t.B.x;
    return t.B.y + (t.B.x - t.B.y) / (1.0 + pow(max(t.B.z * g, 0.0), max(t.B.w, 1e-3)));
}

// the contact line's wedge: integral of mu(r) dr / r from the molecular cut-off out to L (de Gennes 1985, Cox 1986: the
// viscous dissipation per length and speed is 3 / theta times it). The wedge's shear rate u / (theta r) grows without bound
// towards the line, so a shear-thinning liquid is at its high-shear viscosity over most of the ln(L / lambda) = 12
// e-folds; one sample of the Cross viscosity per e-fold (r = L e^-(j + 1/2)). (Taken at the layer's own shear rate 3 u / H
// it was the liquid at rest, 30 Pa s for the gel where most of the wedge has 0.05: its contact lines held 100 x too firmly)
float WedgeViscosity(LiquidType t, float speed, float theta, float L)
{
    if (t.B.z <= 0.0)
        return t.B.x * LayerLog;
    float sum = 0.0;
    [unroll]
    for (uint j = 0u; j < 12u; j++)
    {
        float r = L * exp(-(float(j) + 0.5));
        sum += CrossViscosity(t, speed / (max(theta, 0.2) * r));
    }
    return sum * (LayerLog / 12.0);
}

// a particle as a drop: the sphere of its volume d^3, diameter D = (6 / pi)^(1/3) d
float DropDiameter() { return 1.2407 * Gravity.w; }

// a drop's Ohnesorge number mu / sqrt(rho gamma D), mu at the impact's shear rate speed / D (a shear-thinning liquid is thin
// as it lands)
float DropOhnesorge(LiquidType t, float speed)
{
    float D = DropDiameter();
    return CrossViscosity(t, speed / D) / sqrt(max(t.A.x * t.A.z * D, 1e-12));
}

// a drop's Weber number rho v^2 D / gamma at normal speed v
float DropWeber(LiquidType t, float speed) { return t.A.x * speed * speed * DropDiameter() / max(t.A.z, 1e-4); }

// the Weber number past which a drop hitting a dry surface (or the layer) at normal `speed` splashes instead of sticking:
// Mundo, Sommerfeld & Tropea 1995's measured limit K = We^(5/8) Oh^(-1/4) = 57.7, We = 657 Oh^0.4 (a viscous drop spends its
// energy in its own flow). From the liquid's own density, viscosity and surface tension; nothing per liquid to set
float SplashWeber(LiquidType t, float speed) { return 657.0 * pow(max(DropOhnesorge(t, speed), 1e-6), 0.4); }

// how much of a drop's speed into a surface comes back out when it bounces (off a surface it does not wet): the drop as a
// capillary oscillator
// (Rayleigh 1879: omega^2 = 8 gamma / (rho R^3) for its l = 2 mode) damped by its viscosity (Lamb 1932: 5 nu / R^2), damping
// ratio zeta = 1.77 Oh_R (Oh_R = mu / sqrt(rho gamma R)): over its contact, half an oscillation, its rebound keeps
// exp(-pi zeta / sqrt(1 - zeta^2)) of the speed; at zeta >= 1 (a viscous drop) none. A splash first spends the kinetic energy
// that breaking it up took (the splash limit's), the rest rebounds so: sqrt(1 - We_c / We) of it
float Restitution(LiquidType t, float speed)
{
    float zeta = 1.768 * DropOhnesorge(t, speed) * 1.4142; // Oh_R = Oh_D sqrt(2)
    if (zeta >= 1.0)
        return 0.0;
    float rebound = exp(-Pi * zeta / sqrt(1.0 - zeta * zeta));
    float weber = DropWeber(t, speed), limit = SplashWeber(t, speed);
    return weber > limit ? rebound * sqrt(1.0 - limit / weber) : rebound;
}

// XSPH velocity smoothing (Schechter & Bridson 2012's form; Macklin & Mueller 2013 take 0.01): a numerical method setting,
// the same for every liquid (a liquid's viscosity is its own measured one). A share a substep, so a viscosity that grows
// with the substeps (design section 66: the fine layer's 960 Hz smooths twice as hard as the coarse 480, at 1 mm three
// times; a water drop's ringing there dies at 1.8 1/s, Lamb's 0.04). As a rate it let the attached layer's capillary waves
// in a tall heap (H 2 - 3 cm at an ooze's outlet, its thin-film dispersion gamma k^4 H / rho past the substep's stability)
// throw columns off at 3.5 m/s: kept until the layer's capillary term holds there on its own
static const float XsphFactor = 0.01;

// with a yield stress (design section 17): Papanastasiou 1987's regularised Bingham viscosity, mu + tau_y (1 - e^(-m g)) / g,
// m = 100 s (at rest 100 tau_y: 10 Pa holds like 1000 Pa s); the liquid in the air and in a heap, and (through its film
// table, section 59) the attached layer's columns. film.rs has the same law (YIELD_REGULARISATION)
static const float YieldRegularisation = 100.0;
float YieldViscosity(LiquidType t, float g)
{
    float mu = CrossViscosity(t, g);
    float tau = t.E.x;
    if (!(tau > 0.0))
        return mu;
    const float m = YieldRegularisation;
    float plastic = g * m > 1e-3 ? tau * (1.0 - exp(-m * g)) / g : tau * m;
    return mu + plastic;
}

// ---- section 59: a liquid's steady film on a wall (film.rs). Across a steady film H high the shear stress falls linearly from
// tau_w at the wall to 0 at its surface; its liquid's own law (YieldViscosity) sets the shear rate at each height, so the
// film's mean speed is u = b g_w + H F(g_w) (Rabinowitsch-Mooney; g_w the wall's shear rate, b the slip length). The host
// tabulates per liquid FilmEntries wall shear rates 10^(FilmFirst + k / FilmPerDecade) with their wall stress and F (F depends on
// the law only); between two entries u follows a power law of tau_w
static const uint FilmEntries = 156u;
static const uint FilmPerDecade = 12u;
static const float FilmFirst = -7.0;

float2 FilmEntry(uint type, uint k)
{
    float4 r = FilmTable[min(type, MaxTypes - 1u) * (FilmEntries / 2u) + (k >> 1)];
    return (k & 1u) != 0u ? r.zw : r.xy;
}

// entry k as (wall stress, mean speed) for a film H high with slip length b
float2 FilmPoint(uint type, uint k, float height, float slip)
{
    float2 e = FilmEntry(type, k);
    float rate = exp2((FilmFirst + float(k) / float(FilmPerDecade)) * 3.3219281);
    return float2(e.x, slip * rate + height * e.y);
}

// the steady film's mean speed (m/s) at wall stress tau_w (Pa), and dSpeed its growth with the stress (m/s per Pa)
float FilmSteady(uint type, float height, float slip, float tauW, out float dSpeed)
{
    float2 a = FilmPoint(type, 0u, height, slip);
    if (tauW <= a.x)
    {
        // under the table the liquid is Newtonian at rest (its viscosity there)
        dSpeed = a.y / max(a.x, 1e-30);
        return dSpeed * max(tauW, 0.0);
    }
    uint lo = 0u, hi = FilmEntries - 1u;
    if (tauW >= FilmEntry(type, hi).x)
        lo = hi - 1u;
    else
    {
        [loop]
        while (hi - lo > 1u)
        {
            uint mid = (lo + hi) >> 1;
            if (FilmEntry(type, mid).x <= tauW)
                lo = mid;
            else
                hi = mid;
        }
    }
    a = FilmPoint(type, lo, height, slip);
    float2 b = FilmPoint(type, hi, height, slip);
    float s = log(max(b.y, 1e-30) / max(a.y, 1e-30)) / max(log(max(b.x, 1e-30) / max(a.x, 1e-30)), 1e-12);
    float speed = a.y * pow(tauW / a.x, s);
    dSpeed = s * speed / tauW;
    return speed;
}

bool InBox(float3 p)
{
    uint n = min(uint(BoxCount.x), 8u);
    [loop]
    for (uint i = 0u; i < n; i++)
    {
        float3 lo = Boxes[i * 2u].xyz, hi = Boxes[i * 2u + 1u].xyz;
        if (all(p >= lo) && all(p <= hi))
            return true;
    }
    return false;
}

// how many closed parts hold x, along one ray out to 1 m (design section 53): the closed meshes' faces it leaves (seen from
// behind) less those it enters (seen from the front), each triangle once. A game body's mesh is closed parts that run into
// each other (a thigh into the torso): x inside the torso, the first face out may be the thigh's, met from outside; the first
// hit alone said "outside" there. -1: no closed face on the way
static const uint WindingMost = 24u;
int Winding(float3 x, float3 dir)
{
    // marched with first hits, each crossing once (the committed hit's side: see TraceFaces)
    int winding = 0;
    uint n = 0u;
    float travelled = 0.0;
    [loop]
    for (uint step = 0u; step < WindingMost; step++)
    {
        Hit h = TraceSegment(x + dir * travelled, dir, 1.0 - travelled, MaskCharacter);
        if (!h.Valid)
            break;
        if (h.Record < RecordCount() && (RecordInfo[h.Record].y & 0x100u) != 0u)
        {
            winding += h.Front ? -1 : 1;
            n++;
        }
        travelled += h.T + 1e-5;
        if (travelled >= 1.0)
            break;
    }
    return n == 0u ? -1 : winding;
}

// the way out of every closed part that holds x, along one ray out to 1 m (design sections 53, 56): marched twice, first to
// count the parts holding x along it (Winding), then to the face after which none holds it. False: none holds x along it
bool UnionExit(float3 x, float3 dir, out Hit exitHit)
{
    exitHit = (Hit)0;
    int held = Winding(x, dir);
    if (held <= 0)
        return false;
    float travelled = 0.0;
    [loop]
    for (uint step = 0u; step < WindingMost; step++)
    {
        Hit h = TraceSegment(x + dir * travelled, dir, 1.0 - travelled, MaskCharacter);
        if (!h.Valid)
            return false;
        if (h.Record < RecordCount() && (RecordInfo[h.Record].y & 0x100u) != 0u)
        {
            held -= h.Front ? -1 : 1;
            if (held <= 0)
            {
                h.T += travelled;
                exitHit = h;
                return true;
            }
        }
        travelled += h.T + 1e-5;
        if (travelled >= 1.0)
            return false;
    }
    return false;
}

// inside a closed (solid) character mesh, and its way out: the nearest exit along a few rays. The rays: up, down, along the
// hint and against it (a jet's source: its outlet, ahead along the jet, is the way out of the nozzle; without it a jet born
// in a glans came out of its side, 1.5 cm off the axis: design section 56). The exit is where every closed part holding x is
// left (UnionExit: a glans pressed into her belly, a thigh into the torso: the nearest face out of one part led into the
// other)
bool InsideSolid(float3 x, float3 hint, out float3 exitPoint, out float3 exitNormal, out float3 exitV)
{
    exitPoint = x;
    exitNormal = float3(0.0, 1.0, 0.0);
    exitV = float3(0.0, 0.0, 0.0);
    float3 along = dot(hint, hint) > 1e-6 ? normalize(hint) : float3(1.0, 0.0, 0.0);
    float3 dirs[4];
    dirs[0] = float3(0.0, 1.0, 0.0);
    dirs[1] = along;
    dirs[2] = float3(0.0, -1.0, 0.0);
    dirs[3] = -along;
    // first the cheap look: a ray whose first closed face meets x from behind (x may be in a part); none: x is outside
    bool maybe = false;
    [unroll]
    for (uint k = 0u; k < 4u; k++)
    {
        Hit first = TraceFaces(x, dirs[k], Collide.x, MaskCharacter, 2u);
        maybe = maybe || (first.Valid && !first.Front);
    }
    if (!maybe)
        return false;
    float best = 1e30;
    bool inside = false;
    [unroll]
    for (uint i = 0u; i < 4u; i++)
    {
        Hit e;
        if (!UnionExit(x, dirs[i], e) || e.T >= best || e.Record >= RecordCount())
            continue;
        // the way out must not cross the room: liquid cannot be inside any solid, the floor neither. Her back pressed into
        // the tatami, the nearest way out of her body ran under it, and the particle fell for good with nothing below it
        // (design section 57)
        if (TraceFaces(x, dirs[i], e.T + Radius(), MaskSolid, 3u).Valid)
            continue;
        Contact c = MakeContact(e, x, dirs[i]);
        best = e.T;
        inside = true;
        // the outside of that face: c.N faces the particle (inside), so out is -c.N
        exitNormal = -c.N;
        exitPoint = c.P + exitNormal * Radius();
        exitV = c.SurfaceV;
    }
    return inside;
}

// a ray met the back of a closed mesh's triangle: is x really inside the body, or is that one triangle wound the other way (a
// mirrored part, a seam), or is x in one part's outside that lies inside another? Four rays out to 1 m (along dir, against
// it, up, down), each its winding (Winding): held by a part a vote for inside, no part against, no closed face none; inside by
// two votes or more (a hole in the mesh fools one ray)
bool InsideClosed(float3 x, float3 dir)
{
    float3 dirs[4] = {dir, -dir, float3(0.0, 1.0, 0.0), float3(0.0, -1.0, 0.0)};
    int votes = 0;
    [unroll]
    for (uint k = 0u; k < 4u; k++)
    {
        int w = Winding(x, dirs[k]);
        votes += w > 0 ? 1 : w == 0 ? -1 : 0;
    }
    return votes >= 2;
}

// (design section 51) a free particle and the surfaces round it that moved since the last frame: the nearest along each axis
// within the inside test length. For each that moved, from where the particle would be had that point of the surface carried
// it, back to where it is: that surface between the two (the same record: another surface on the way is not the one that
// moved) passed over it, and it lies on that surface's face it was in front of, its motion into it stopped. True: moved there
bool SweepMovedSurfaces(inout Particle p)
{
    float3 dirs[6] = {float3(1.0, 0.0, 0.0), float3(-1.0, 0.0, 0.0), float3(0.0, 1.0, 0.0), float3(0.0, -1.0, 0.0), float3(0.0, 0.0, 1.0),
                      float3(0.0, 0.0, -1.0)};
    float r = Radius();
    [loop]
    for (uint k = 0u; k < 6u; k++)
    {
        Hit h = TraceSegment(p.X, dirs[k], Collide.x, MaskSolid);
        Triangle t;
        if (!h.Valid || h.Record >= RecordCount() || !LoadTriangle(h.Record, h.Corner, t))
            continue;
        float3 moved = SurfaceMoved(t, h.Bary);
        float len = length(moved);
        if (!(len > 1e-4) || !isfinite(len))
            continue;
        float3 from = p.X + moved;
        float3 dir = -moved / len;
        Hit s = TraceOutside(from, dir, len + r, MaskSolid);
        if (!s.Valid || s.Record != h.Record)
            continue;
        Contact c = MakeContact(s, from, dir);
        p.X = c.P + c.N * r;
        float3 relative = p.V - c.SurfaceV;
        p.V = c.SurfaceV + relative - c.N * min(dot(relative, c.N), 0.0);
        StoreContact(p, c);
        p.Info |= 0x2000u;
        Counters.InterlockedAdd(CCrossings, 1u);
        Counters.InterlockedAdd(CPushed, 1u);
        return true;
    }
    return false;
}

// ---- 1. frame begin (one thread): statistics zeroed; everything dropped on a clear

[numthreads(1, 1, 1)]
void LiquidFrameBegin(uint3 id : SV_DispatchThreadID)
{
    uint flags = asuint(FrameTime.w);
    if ((flags & FlagClear) != 0u)
        Counters.Store(CAlive, 0u);
    [unroll]
    for (uint at = CEmitted; at <= CUncarried; at += 4u)
        Counters.Store(at, 0u);
    // the constants' last value where this shader expects it (gpu.rs LAYOUT_SENTINEL): else bit 31 of the requests' count
    // tells the host that shader and host disagree about the layout
    Requests.Store(0u, LayerParams.w == 4242.5 ? 0u : 0x80000000u);
}

// ---- 2. frame start: the surfaces moved since the last frame (the characters' new pose)
//   * attached particles follow their triangle (the skinning) and may be thrown off by its acceleration;
//   * a particle with a recent contact: from that contact's new place (outside by definition) to the particle, a surface in
//     between means it was crossed (a sleeve, a hand swept over it): back to the contact's side;
//   * a particle in a character's box: inside a closed mesh (the body) is pushed out at the nearest exit.

[numthreads(GROUP, 1, 1)]
void LiquidFrameStart(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()))
        return;
    uint at = Src * Capacity() + i;
    Particle p = Particles[at];
    uint state = StateOf(p.Info);
    if (state == StateDead)
        return;
    p.Info &= ~0x2000u; // pushed flag: this frame's only
    LiquidType type = TypeData(p.Info);
    bool hasContact = (p.Info & 0x80u) != 0u;
    if (state == StateAttached)
    {
        float3 surface, normal, surfaceV, moved;
        if (p.MeshId != 0u)
        {
            bool prevKnown, character;
            if (FollowContact(p, surface, normal, surfaceV, moved, prevKnown, character))
            {
                if (character)
                    Counters.InterlockedAdd(prevKnown ? CCarried : CUncarried, 1u);
                // the drop must be pulled along: the surface's acceleration away from it against the adhesion
                float3 accel = (surfaceV - p.SurfaceV) * FrameTime.y;
                float pull = max(-dot(accel, normal), 0.0) + max(dot(Gravity.xyz, normal), 0.0);
                float hold = AdhesionAccel(type, ProfileOf(p.Info));
                float3 relative = p.V - p.SurfaceV;
                if (pull > hold && FrameTime.y > 0.0)
                {
                    // a viscous liquid lets go over its necking time mu / (rho d (pull - hold))
                    float tau = max(type.B.x / (type.A.x * Gravity.w * (pull - hold)), 1e-4);
                    float progress = DetachProgress(p.Info) + FrameTime.x / tau;
                    if (progress >= 1.0)
                    {
                        p.Info = WithDetachProgress(WithState(p.Info, StateFree), 0.0);
                        p.V = p.SurfaceV + relative; // keeps going as it was: the surface leaves it
                        Counters.InterlockedAdd(CDetached, 1u);
                        Counters.InterlockedAdd(CDetachPulled, 1u);
                        Particles[at] = p;
                        return;
                    }
                    p.Info = WithDetachProgress(p.Info, progress);
                }
                // with the surface: where it was plus what that point of the surface moved since the last frame, set onto
                // the surface's plane there at its own place along it (design section 40). Not onto the contact point: its
                // barycentric coordinates are 16 bits, on a 10 m floor quad a step of 0.15 mm, and set back onto it every
                // frame, a column that crept slower than half a step a frame (4.6 mm/s at 60 frames a second) never moved:
                // a 1 mL heap of a 10 Pa s syrup stood 10 mm high for good, its edge's every frame's 40 um undone. (Within
                // the frame the contact follows it: LiquidFinish stores each substep's hit, so it is on the contact's
                // triangle, a step at most from that point)
                float3 x = p.X + moved;
                p.X = x - normal * (dot(x - surface, normal) - Radius());
                p.SurfaceV = surfaceV;
                p.V = surfaceV + (relative - normal * dot(relative, normal));
                p.Normal = PackNormal(normal);
            }
            else
            {
                // its mesh is gone or changed: it falls from where it is
                p.Info = WithState(p.Info, StateFree) & ~0x80u;
                p.MeshId = 0u;
                Counters.InterlockedAdd(CDetached, 1u);
                Counters.InterlockedAdd(CDetachLost, 1u);
            }
        }
        Particles[at] = p;
        return;
    }
    // free
    if (hasContact)
    {
        uint age = ContactAge(p.Info) + 1u;
        if (age > uint(Collide.y) || p.MeshId == 0u)
            p.Info &= ~0x80u; // too long ago, or a surface that does not move: nothing to check
        else
        {
            p.Info = WithContactAge(p.Info, age);
            float3 surface, normal, surfaceV, moved;
            if (FollowContact(p, surface, normal, surfaceV, moved) && dot(p.X - (surface - moved), p.X - (surface - moved)) < 0.01)
            {
                // the particle's motion relative to that part of the surface since the last frame: carried with it, the
                // particle would be at X + D (D: the contact point's own displacement, also over a hitch, when the surface's
                // speed is not known); it is at X. A surface between the two passed over it. Nothing to check where the surface
                // stood still (the particle's own motion was swept)
                float3 d = -moved;
                float len = length(d);
                if (len > 1e-4 && isfinite(len))
                {
                    float3 from = p.X - d;
                    float3 dir = d / len;
                    Hit h = TraceOutside(from, dir, len + Radius(), MaskSolid);
                    if (h.Valid)
                    {
                        Contact c = MakeContact(h, from, dir);
                        p.X = c.P + c.N * Radius();
                        float3 relative = p.V - c.SurfaceV;
                        p.V = c.SurfaceV + relative - c.N * min(dot(relative, c.N), 0.0);
                        StoreContact(p, c);
                        p.Info |= 0x2000u;
                        Counters.InterlockedAdd(CCrossings, 1u);
                        Counters.InterlockedAdd(CPushed, 1u);
                    }
                }
            }
        }
    }
    // (design section 51) liquid cannot pass through a solid: what is swept is its motion relative to the surfaces round it.
    // The contact's surface (above) is one; any other near a character that moved since the last frame may have passed over
    // it as well (a jet's particles have touched nothing yet: a body's part moving more than its own thickness in a frame left
    // them behind itself, and the inside test put them out on its far side, or nothing did)
    if ((p.Info & 0x2000u) == 0u && InBox(p.X))
        SweepMovedSurfaces(p);
    if (InBox(p.X))
    {
        float3 exitPoint, exitNormal, exitV;
        float3 hint = hasContact ? UnpackNormal(p.Normal) : -p.V;
        if (InsideSolid(p.X, hint, exitPoint, exitNormal, exitV) && InsideClosed(p.X, -exitNormal))
        {
            p.X = exitPoint;
            float3 relative = p.V - exitV;
            p.V = exitV + relative - exitNormal * min(dot(relative, exitNormal), 0.0);
            p.Info |= 0x2000u;
            Counters.InterlockedAdd(CPushed, 1u);
        }
    }
    Particles[at] = p;
}

// ---- 3. the hash grid's counts cleared

[numthreads(GROUP, 1, 1)]
void LiquidClearCells(uint3 id : SV_DispatchThreadID)
{
    if (id.x < HashSize)
        Cells.Store(id.x * 4u, 0u);
    if (id.x == 0u)
        Counters.Store(CSolveFree, 0u);
}

// ---- 4. emission: new particles after the living ones (the source half)

[numthreads(GROUP, 1, 1)]
void LiquidEmit(uint3 id : SV_DispatchThreadID)
{
    uint k = id.x;
    uint alive = min(Counters.Load(CAlive), Capacity());
    uint room = Capacity() - alive;
    if (k == 0u)
    {
        Counters.Store(CEmitted, min(EmitTotal, room));
        if (EmitTotal > room)
            Counters.InterlockedAdd(CDropped, EmitTotal - room);
    }
    if (k >= EmitTotal || k >= room)
        return;
    uint e = 0u;
    [loop]
    for (uint j = 0u; j < min(EmitterCount, 16u); j++)
        if (k >= Emitters[j].First && k < Emitters[j].First + Emitters[j].Count)
        {
            e = j;
            break;
        }
    Emitter em = Emitters[e];
    uint seed = Pcg(k * 9781u + Seed * 6271u + em.Seed);
    // the jet leaves the nozzle as liquid at rest density: layers of its cross-section, the particles of one on a sunflower
    // (Vogel 1979: even spacing over the disc), a layer's particles each one layer behind the last's. Particle n of the
    // emitter takes slot n mod Slots; it is as far down the jet as the jet moved since it was due (its age). (At random places
    // on the disc and along the substep's 0.2 - 2 mm of jet, particles came out as close as they happened to fall: the solve
    // pushed them apart by up to half a kernel in a substep, and the push became their speed. A slow jet left the nozzle as
    // a spray at 0.6 m/s, and a puddle's liquid landed spread over half a metre.)
    float3 dir = normalize(em.Dir);
    float3 side = abs(dir.y) < 0.9 ? normalize(cross(dir, float3(0.0, 1.0, 0.0))) : normalize(cross(dir, float3(1.0, 0.0, 0.0)));
    float3 up = cross(side, dir);
    uint local = k - em.First;
    uint slot = (em.Emitted + local) % max(em.Slots, 1u);
    float r = EmitLoosen * em.Radius * sqrt((float(slot) + 0.5) / float(max(em.Slots, 1u)));
    float a = 2.39996323 * float(slot); // the golden angle
    float along = max(em.Age - float(local) * em.Interval, 0.0) * em.Speed;
    // the jet's direction within its cone
    float cosT = lerp(1.0, em.CosSpread, Random(seed));
    float sinT = sqrt(saturate(1.0 - cosT * cosT));
    float b = 2.0 * Pi * Random(seed);
    float3 jet = dir * cosT + (side * cos(b) + up * sin(b)) * sinT;
    Particle p = (Particle)0;
    p.X = em.Pos + (side * cos(a) + up * sin(a)) * r + jet * along;
    p.V = em.Vel + jet * em.Speed;
    // born inside a body (the nozzle under the skin: an animation's clip, a tip pressed into the belly): liquid cannot be
    // inside a solid, it leaves the nozzle where the skin is. It starts on the nearest outside surface (design section 43),
    // with the jet's velocity: going into that surface, the next substep's collision lands it there, and a jet pressed
    // against the skin spreads along it. (Started inside, the particles were pushed out only on crossing a surface: they
    // went through the body and out of its back, and the liquid lay on the floor under her, none on her)
    // Liquid leaves its source through the outlet: the exit's search takes the jet's own direction too (InsideSolid). An exit
    // inside another body (the tip pressed into her belly) is left the same way again, at most three times in all: her
    // nearest surface then (design section 56)
    if (InBox(p.X))
    {
        bool moved = false;
        float3 exitN = -dir;
        [loop]
        for (uint pass = 0u; pass < 3u; pass++)
        {
            float3 exitPoint, exitNormal, exitV;
            if (!InsideSolid(p.X, -jet, exitPoint, exitNormal, exitV) || !InsideClosed(p.X, jet))
                break;
            p.X = exitPoint; // the face's outside, a particle radius off it
            exitN = exitNormal;
            moved = true;
            Counters.InterlockedAdd(CPushed, 1u);
        }
        // (design section 60) a slow source drips, it does not jet: at an outlet of diameter D the jet's momentum flux
        // rho v^2 pi D^2 / 4 holds out against the surface tension round it, gamma pi D, only past We = rho v^2 D / gamma = 4.
        // Under that the liquid wets the outlet's rim and gathers on the surface there (an ooze from the body: mucus at
        // 25 mm/s, We 0.06), where it is a column of the attached layer from its start. Started free a radius off the skin
        // with its slow velocity along it, it never touched it again and fell: mucus that barely sticks and, standing,
        // drips away, at 4 m/s on the floor
        bool attached = false;
        if (moved)
        {
            uint kind = min(em.Type, MaxTypes - 1u);
            float rhoJet = Types[kind].A.x;
            float weber = rhoJet * em.Speed * em.Speed * (2.0 * max(em.Radius, Radius())) / max(Types[kind].A.z, 1e-4);
            if (weber < 4.0)
            {
                float3 from = p.X + exitN * (2.0 * Radius());
                Hit h = TraceOutside(from, -exitN, 4.0 * Radius(), MaskSolid);
                if (h.Valid)
                {
                    Contact c = MakeContact(h, from, -exitN);
                    float4 w = Wetting[c.Profile];
                    if (0.5 * (w.x + w.y) > -0.5) // a surface it wets (one it does not, it beads off: LiquidFinish)
                    {
                        // over the outlet's area (its place on the jet's disc, along the surface), on the surface
                        float3 spot = c.P + (side * cos(a) + up * sin(a)) * r;
                        spot -= c.N * dot(spot - c.P, c.N);
                        float3 velocity = p.V - c.SurfaceV;
                        velocity -= c.N * dot(velocity, c.N);
                        StoreContact(p, c);
                        p.X = spot + c.N * Radius();
                        p.V = c.SurfaceV + velocity;
                        attached = true;
                        Counters.InterlockedAdd(CAttachedNew, 1u);
                    }
                }
            }
        }
        // its place along the jet kept past the exit (the particles a substep lets out lie one after another along it: all
        // set onto the exit they were one point, and the solve threw them apart sideways)
        if (moved && !attached)
            p.X += jet * along;
        uint type = min(em.Type, MaxTypes - 1u);
        p.Info |= type | ((attached ? StateAttached : StateFree) << 4);
        p.Mass = Types[type].A.y;
        if (!attached)
            p.Normal = PackNormal(-dir);
        Particles[Src * Capacity() + alive + k] = p;
        Walls[Src * Capacity() + alive + k] = uint4(0u, 0u, 0u, 0u);
        ElasticClear(ElasticAt(Src, alive + k));
        return;
    }
    uint type = min(em.Type, MaxTypes - 1u);
    p.Info = type | (StateFree << 4);
    p.Mass = Types[type].A.y;
    p.Normal = PackNormal(-dir);
    Particles[Src * Capacity() + alive + k] = p;
    Walls[Src * Capacity() + alive + k] = uint4(0u, 0u, 0u, 0u); // no surfaces remembered yet
    ElasticClear(ElasticAt(Src, alive + k)); // a gel's network leaves the nozzle unstressed
}

// ---- 4b. drops the films made (LiquidFilmDrops, at the last atlas update) join the particles after the emitters' new ones
// (the frame's first substep); LiquidSpawnDone counts them in and empties the queue. Run only while there is an atlas

Particle SpawnLoad(uint k)
{
    uint at = FilmSpawnAt + 16u + k * 64u;
    uint4 a = FilmTiles.Load4(at), b = FilmTiles.Load4(at + 16u), c = FilmTiles.Load4(at + 32u), d = FilmTiles.Load4(at + 48u);
    Particle p;
    p.X = asfloat(a.xyz);
    p.Info = a.w;
    p.V = asfloat(b.xyz);
    p.Layer = asfloat(b.w);
    p.SurfaceV = asfloat(c.xyz);
    p.Mass = asfloat(c.w);
    p.MeshId = d.x;
    p.Corner = d.y;
    p.Bary = d.z;
    p.Normal = d.w;
    return p;
}

void SpawnStore(uint k, Particle p)
{
    uint at = FilmSpawnAt + 16u + k * 64u;
    FilmTiles.Store4(at, uint4(asuint(p.X), p.Info));
    FilmTiles.Store4(at + 16u, uint4(asuint(p.V), asuint(p.Layer)));
    FilmTiles.Store4(at + 32u, uint4(asuint(p.SurfaceV), asuint(p.Mass)));
    FilmTiles.Store4(at + 48u, uint4(p.MeshId, p.Corner, p.Bary, p.Normal));
}

// where the drops go: after the living and this substep's emitted particles; how many fit
uint SpawnRoom(out uint first)
{
    first = min(Counters.Load(CAlive), Capacity()) + Counters.Load(CEmitted);
    return first < Capacity() ? Capacity() - first : 0u;
}

// which layer runs this substep (the host puts it in Seed's top bits): 0 coarse, 1 fine
uint LayerIndex() { return (Seed >> 30) & 1u; }

// the drops queue (FilmSpawnAt): [0] how many, [4 + 4 layer] how many each layer took this frame; per drop its particle,
// bit 0x4000 of its Info marking a fine layer's drop (a fine liquid's turbid film); a taken drop's Info is all ones. Each
// layer takes its own on its first substep; the next film update starts the queue anew once every drop is taken
static const uint SpawnTaken = 0xFFFFFFFFu;

[numthreads(GROUP, 1, 1)]
void LiquidSpawn(uint3 id : SV_DispatchThreadID)
{
    uint n = min(FilmTiles.Load(FilmSpawnAt), FilmMaxSpawns);
    uint k = id.x;
    if (k >= n)
        return;
    uint at = FilmSpawnAt + 16u + k * 64u;
    uint info = FilmTiles.Load(at + 12u);
    uint layer = LayerIndex();
    if (info == SpawnTaken || ((info & 0x4000u) != 0u ? 1u : 0u) != layer)
        return;
    uint first;
    uint room = SpawnRoom(first);
    uint slot;
    FilmTiles.InterlockedAdd(FilmSpawnAt + 4u + 4u * layer, 1u, slot);
    FilmTiles.Store(at + 12u, SpawnTaken);
    if (slot >= room)
    {
        Counters.InterlockedAdd(CDropped, 1u);
        return;
    }
    Particle p = SpawnLoad(k);
    p.Info = info & ~0x4000u;
    Particles[Src * Capacity() + first + slot] = p;
    Walls[Src * Capacity() + first + slot] = uint4(0u, 0u, 0u, 0u);
    ElasticClear(ElasticAt(Src, first + slot));
}

[numthreads(1, 1, 1)]
void LiquidSpawnDone(uint3 id : SV_DispatchThreadID)
{
    uint layer = LayerIndex();
    uint first;
    uint made = min(FilmTiles.Load(FilmSpawnAt + 4u + 4u * layer), SpawnRoom(first));
    Counters.Store(CEmitted, Counters.Load(CEmitted) + made);
    FilmTiles.Store(FilmSpawnAt + 4u + 4u * layer, 0u);
    // every drop taken (the other layer's too): the queue starts anew (its count is what keeps the layers running)
    uint n = min(FilmTiles.Load(FilmSpawnAt), FilmMaxSpawns);
    bool all = true;
    [loop]
    for (uint k = 0u; k < n && all; k++)
        all = FilmTiles.Load(FilmSpawnAt + 16u + k * 64u + 12u) == SpawnTaken;
    if (all)
        FilmTiles.Store(FilmSpawnAt, 0u);
}

// ---- 5. prediction: external forces; attached particles move along their surface; the hash grid's counts

[numthreads(GROUP, 1, 1)]
void LiquidPredict(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    uint n = min(Counters.Load(CAlive) + Counters.Load(CEmitted), Capacity());
    if (i >= n)
        return;
    uint at = Src * Capacity() + i;
    Particle p = Particles[at];
    uint state = StateOf(p.Info);
    float dt = Step.x;
    bool dead = state == StateDead || !Finite3(p.X) || !Finite3(p.V) || p.X.y < Collide.w ||
                dot(p.X - Center.xyz, p.X - Center.xyz) > Center.w * Center.w;
    LiquidType type = TypeData(p.Info);
    if (dead)
    {
        if (state != StateDead)
        {
            p.Info = WithState(p.Info, StateDead);
            Particles[at] = p;
            Counters.InterlockedAdd(CDied, 1u);
            LedgerAdd(CDiedNl, isfinite(p.Mass) ? max(p.Mass, 0.0) / max(type.A.x, 1.0) : 0.0, i);
        }
        Keys[i] = uint4(NoTexture, 0u, 0u, 0u);
        return;
    }
    float3 predicted;
    if (state == StateAttached)
    {
        // a column of the attached layer (section 18): its height and the layer's forces from the last substep (a particle
        // new this substep: a lone column, its contact line open all round)
        float3 normal = UnpackNormal(p.Normal);
        float3 relative = p.V - p.SurfaceV;
        relative -= normal * dot(relative, normal);
        float rho = max(type.A.x, 1.0);
        float volume = max(p.Mass, 1e-12) / rho;
        float height = volume * LayerWh(0.0, 2.0 * LayerParams.x); // a lone column's (LiquidDensity)
        float3 accel = float3(0.0, 0.0, 0.0);
        uint open = 0xFFFFu;
        if (i < min(Counters.Load(CAlive), Capacity()))
        {
            uint4 layer = Keys[i];
            // the layer's height as LiquidDensity found it, also where the layer is thin: a sheet thrown out by an impact
            // drags on the surface as the thin sheet it is (with a column's own height as the least, 0.84 mm for 1.5 mm
            // water, the sheet ran 40 cm before the surface stopped it)
            height = asfloat(layer.x) > 0.0 ? asfloat(layer.x) : height;
            accel = float3(f16tof32(layer.y), f16tof32(layer.y >> 16), f16tof32(layer.z));
            open = layer.z >> 16;
            if (!Finite3(accel) || !isfinite(height))
            {
                accel = float3(0.0, 0.0, 0.0);
                height = volume * LayerWh(0.0, 2.0 * LayerParams.x);
            }
        }
        volume = max(p.Mass, 1e-12) / rho; // with what coalesced into it
        accel += Gravity.xyz;
        accel -= normal * dot(accel, normal);
        uint profile = ProfileOf(p.Info);
        float4 w = Wetting[min(profile, MaxProfiles - 1u)];
        // the surface's viscous shear across the layer (section 59): the column is a steady film of its own liquid, H high with
        // Navier slip b. What drives it (gravity and the layer's forces along the surface) puts a stress rho H |a| on the wall,
        // at which its liquid's film runs at u_s (FilmSteady: for a Newtonian liquid the Nusselt film, tau_w (H + 3 b) /
        // (3 mu); a yield-stress liquid's has its plug riding on a sheared layer, and stands still where the stress stays
        // under its yield stress). The velocity relaxes to it in tau = rho H du_s / dtau_w (rho H (H + 3 b) / (3 mu) for a
        // Newtonian one). (Before: Nusselt at the Cross viscosity of 3 u / H, the yield stress a Coulomb friction on the
        // mean speed: a yield-stress film ran up to 4 times too fast)
        // (design section 67) a gel's network in the column, as a Maxwell element is: its flow (viscous, and plastic past its
        // breaking stress) the film law's (the table has the network's steady stress, min(G lambda gamma-dot, tau_b): a Bingham
        // film with tau_b its yield stress, creeping H tau / (3 G lambda) under it), and its elastic strain on top, which the
        // film law has not: the column stands off its anchor by the network's sag, H sigma / (2 G) (the gel sheared evenly
        // through its height, sigma what the network holds of its weight along the surface, rho H g_t, at most its breaking
        // stress: the layer's own pressure is the liquid's inside, and taken in, thick columns sagged further, crowded the thin
        // ones ahead, and the steeper layer sagged them further still, a gel at 5 degrees ran at 9 mm/s), and
        // follows it through the liquid's own viscosity (2 G / (3 mu0)); when the drive lets go it springs back. This is
        // where G shows on a body: a millimetre of sag and recoil at G 5 Pa, a tenth at 50. (Before: only the steady state:
        // G made no difference to a column.) The step goes into the prediction (LiquidScatter), and out of the film's own
        // velocity the next substep (LiquidFinish took it for one)
        float3 elasticShift = float3(0.0, 0.0, 0.0);
        if (type.E.y > 0.0)
        {
            uint netAt = ElasticAt(Src, i);
            float4 na = Elastic[netAt], nb = Elastic[netAt + 1u];
            bool known = nb.w == ColumnNetwork && Finite3(na.xyz) && Finite3(nb.xyz);
            float3 offset = known ? na.xyz : float3(0.0, 0.0, 0.0);
            offset -= normal * dot(offset, normal);
            if (known)
            {
                relative -= nb.xyz / dt;
                relative -= normal * dot(relative, normal);
            }
            float3 held = rho * height * (Gravity.xyz - normal * dot(Gravity.xyz, normal));
            float load = length(held);
            if (type.E.w > 0.0 && load > type.E.w)
                held *= type.E.w / load;
            float3 sag = height * held / (2.0 * type.E.y);
            float3 next = sag + (offset - sag) * exp(-dt * 2.0 * type.E.y / (3.0 * max(type.B.x, 1e-4)));
            if (!Finite3(next))
                next = float3(0.0, 0.0, 0.0);
            elasticShift = next - offset;
            Elastic[netAt] = float4(next, 0.0);
            Elastic[netAt + 1u] = float4(elasticShift, ColumnNetwork);
        }
        float speed = length(relative);
        float slip = max(WettingMore[min(profile, MaxProfiles - 1u)].w, 0.0);
        float drive = length(accel);
        float dSpeed;
        float steady = FilmSteady(TypeOf(p.Info), height, slip, rho * height * drive, dSpeed);
        float tau = max(rho * height * dSpeed, 1e-9);
        // the contact line, where the column has one (the projected length across its motion, or across the drive when it
        // rests): what it resists with, a further drag zeta L / (rho V). (Design section 65) its force per length is gamma (cos
        // theta_e - cos theta_d) (Cox 1986), the dynamic angle theta_d by Cox-Voinov, theta_d^3 = theta_e^3 + 9 Ca ln(L /
        // lambda) (the wedge's viscosity shear-thinned, section 29): slow, the wedge's viscous friction zeta = 3 mu ln(L /
        // lambda) / theta_e (de Gennes 1985); driven hard, never more than gamma (1 + cos theta_e). The friction alone at
        // theta_e, linear however fast, held a 10 Pa s current's edge with 70 x that (8 N/m against 0.12): 30 mL on a floor it
        // wets stopped at 22 mm in a second, where Huppert's current is 37 mm and still spreading as t^(1/8)
        float3 along = speed > 1e-6 ? relative / speed : (dot(accel, accel) > 1e-12 ? normalize(accel) : float3(0.0, 0.0, 0.0));
        float contactLine = ContactLineAcross(along, normal, open, volume, height);
        float thetaE = acos(clamp(0.5 * (w.x + w.y), -1.0, 1.0));
        float wedgeMu = WedgeViscosity(type, speed, thetaE, sqrt(volume / (Pi * height))); // mu ln(L / lambda)
        float zetaSlow = 3.0 * wedgeMu / max(thetaE, 0.2);
        float gammaLiquid = max(type.A.z, 1e-4);
        float thetaD = min(pow(thetaE * thetaE * thetaE + 9.0 * wedgeMu * speed / gammaLiquid, 1.0 / 3.0), Pi);
        float zeta = speed > 1e-6 ? min(gammaLiquid * (cos(thetaE) - cos(thetaD)) / speed, zetaSlow) : zetaSlow;
        float wedge = zeta * contactLine / (rho * volume);
        float rate = 1.0 / tau + wedge;
        // dv/dt = (v_s - v) / tau - wedge v over the substep, exactly: v relaxes to the film's steady velocity (along the
        // drive), slowed by the wedge; then the hysteresis' Coulomb friction (half the advancing and receding wetting
        // energies' difference per length) takes off what it can, at most the speed (it holds, it does not push)
        float decay = exp(-dt * rate);
        float span = rate * dt > 1e-4 ? (1.0 - decay) / rate : dt; // the drag-weighted time the forces act
        float3 target = drive > 1e-9 ? accel * (steady / (tau * drive * rate)) : float3(0.0, 0.0, 0.0);
        relative = target + (relative - target) * decay;
        float hold = 0.5 * type.A.z * max(w.y - w.x, 0.0) * contactLine / (rho * volume) * span;
        float moving = length(relative);
        relative = moving > hold ? relative * (1.0 - hold / moving) : float3(0.0, 0.0, 0.0);
        p.V = p.SurfaceV + relative;
        predicted = p.X + relative * dt + elasticShift; // the surface itself stands still within the frame
    }
    else
    {
        Counters.Store(CSolveFree, 1u);
        p.V += Gravity.xyz * dt;
        float speed = length(p.V);
        if (speed > 50.0)
            p.V *= 50.0 / speed;
        predicted = p.X + p.V * dt;
    }
    Particles[at] = p;
    int3 c = CellOf(predicted);
    uint entry = HashEntry(c);
    uint rank;
    Cells.InterlockedAdd(entry * 4u, 1u, rank);
    uint2 packed = PackCell(c);
    Keys[i] = uint4(entry, rank, packed.x, packed.y);
}

// ---- 6 - 8. the cells' starts: an exclusive prefix sum over the counts (block, block sums, add back)

// one entry per wave: 1024 threads in waves of 4 lanes at the least (D3D12's minimum; WARP runs 4, real GPUs 8 - 64; with
// 128 entries a 4-lane device lost the group's second half, found by the Rust host's WARP test)
groupshared uint ScanWaves[256];
groupshared uint ScanTotal;

// exclusive prefix sum of v over the group (1024 threads, waves of consecutive threads); the group's total returned too
uint GroupExclusiveScan(uint v, uint thread, out uint total)
{
    uint lanes = WaveGetLaneCount();
    uint wave = thread / lanes;
    uint inWave = WavePrefixSum(v);
    if (WaveGetLaneIndex() == lanes - 1u && wave < 256u)
        ScanWaves[wave] = inWave + v;
    GroupMemoryBarrierWithGroupSync();
    if (thread == 0u)
    {
        uint waves = min((1024u + lanes - 1u) / lanes, 256u);
        uint running = 0u;
        for (uint w = 0u; w < waves; w++)
        {
            uint sum = ScanWaves[w];
            ScanWaves[w] = running;
            running += sum;
        }
        ScanTotal = running;
    }
    GroupMemoryBarrierWithGroupSync();
    total = ScanTotal;
    return ScanWaves[min(wave, 255u)] + inWave;
}

[numthreads(1024, 1, 1)]
void LiquidScanBlocks(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint base = gid.x * ScanBlock + tid.x * 2u;
    uint a = Cells.Load(base * 4u), b = Cells.Load(base * 4u + 4u);
    uint total;
    uint before = GroupExclusiveScan(a + b, tid.x, total);
    Cells.Store(CellStartsAt + base * 4u, before);
    Cells.Store(CellStartsAt + base * 4u + 4u, before + a);
    if (tid.x == 0u)
    {
        Cells.Store(BlockSumsAt + gid.x * 4u, total);
        // the source half's particles this substep, before the block sums replace the living count
        if (gid.x == 0u)
            Counters.Store(CSource, min(Counters.Load(CAlive) + Counters.Load(CEmitted), Capacity()));
    }
}

[numthreads(1024, 1, 1)]
void LiquidScanSums(uint3 tid : SV_GroupThreadID)
{
    uint v = tid.x < ScanBlocks ? Cells.Load(BlockSumsAt + tid.x * 4u) : 0u;
    uint total;
    uint before = GroupExclusiveScan(v, tid.x, total);
    if (tid.x < ScanBlocks)
        Cells.Store(BlockSumsAt + tid.x * 4u, before);
    if (tid.x == 0u)
    {
        Cells.Store(CellStartsAt + HashSize * 4u, total); // the end of the last cell
        Counters.Store(CAlive, min(total, Capacity()));   // the living particles, compacted by the scatter
        Counters.Store(CEmitted, 0u);
    }
}

[numthreads(GROUP, 1, 1)]
void LiquidScanAdd(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= HashSize)
        return;
    uint add = Cells.Load(BlockSumsAt + (i / ScanBlock) * 4u);
    Cells.Store(CellStartsAt + i * 4u, Cells.Load(CellStartsAt + i * 4u) + add);
    uint count = Cells.Load(i * 4u);
    if (count > 0u)
        Counters.InterlockedMax(CMaxCell, count);
}

// ---- 9. scatter: the source half into the other half in cell order (the dead left out), the predicted positions with it

[numthreads(GROUP, 1, 1)]
void LiquidScatter(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CSource), Capacity()))
        return;
    uint4 key = Keys[i];
    if (key.x >= HashSize) // died in the prediction
        return;
    uint j = Cells.Load(CellStartsAt + key.x * 4u) + key.y;
    if (j >= Capacity())
        return;
    Particle p = Particles[Src * Capacity() + i];
    if (StateOf(p.Info) == StateDead)
        return;
    float3 predicted = StateOf(p.Info) == StateAttached ? p.X + (p.V - p.SurfaceV) * Step.x : p.X + p.V * Step.x;
    // (design section 67) a column's network's elastic step this substep (LiquidPredict)
    float4 networkStep = Elastic[ElasticAt(Src, i) + 1u];
    if (StateOf(p.Info) == StateAttached && networkStep.w == ColumnNetwork && Finite3(networkStep.xyz))
        predicted += networkStep.xyz;
    Particles[(1u - Src) * Capacity() + j] = p;
    Pred[Parity * Capacity() + j] = float4(predicted, 0.0);
    SortCell[j] = key.zw;
    // its elastic network's stress goes with it (design section 62)
    ElasticCopy(ElasticAt(Src, i), ElasticAt(1u - Src, j));
    // the surfaces found last substep go with the particle (LiquidWalls looks for them again)
    if ((asuint(FrameTime.w) & FlagBoundary) != 0u)
        Walls[(1u - Src) * Capacity() + j] = Walls[Src * Capacity() + i];
}

// ---- 9b. the solid surfaces next to each particle (the boundary's share of the density)
//
// A particle against a floor or a wall misses the neighbours a liquid would have beyond it: its density reads low and the
// one-sided constraint lets the liquid pack against the surface (the solver backend experiment: docs/physics, its report's
// section 0, item 4). Each surface near the particle counts as a solid half-space filled at rest density: the poly6 kernel
// integrated over it, analytically, as a function of the distance (the idea of Koschier & Bender 2017's density maps, here
// for a plane, its distance from rays instead of a precomputed field).

// (rho_b / rho0, d/d dist) of a solid half-space at distance dist: 315/256 int_{dist/h}^1 (1 - s^2)^4 ds (0.5 at the surface)
float WallDensity(float dist, out float slope)
{
    float h = KernelParams.x;
    float s = clamp(dist / h, 0.0, 1.0);
    float s2 = s * s;
    float f = s * (1.0 - s2 * (4.0 / 3.0 - s2 * (6.0 / 5.0 - s2 * (4.0 / 7.0 - s2 / 9.0))));
    float q = 1.0 - s2;
    slope = dist < h ? -315.0 / 256.0 * q * q * q * q / h : 0.0;
    return 315.0 / 256.0 * (0.40634920634920635 - f);
}

// the solid surfaces' share of the density over rho0 at x (particle i's planes in Walls) and its gradient
float BoundaryDensity(uint i, float3 x, out float3 grad)
{
    grad = float3(0.0, 0.0, 0.0);
    if ((asuint(FrameTime.w) & FlagBoundary) == 0u)
        return 0.0;
    uint4 w = Walls[(1u - Src) * Capacity() + i];
    float total = 0.0;
    [unroll]
    for (uint k = 0u; k < 2u; k++)
    {
        uint packed = k == 0u ? w.x : w.z;
        if (packed == 0u)
            continue;
        float3 n = UnpackNormal(packed);
        float dist = dot(n, x) - asfloat(k == 0u ? w.y : w.w);
        if (!(dist < KernelParams.x))
            continue;
        float slope;
        total += WallDensity(dist, slope);
        grad += slope * n;
    }
    return total;
}

// the plane of the triangle a ray met: its geometric normal towards the ray's origin (as packed, so that the solve sees
// the same plane) and normal . the hit point
void HitPlane(Hit h, float3 origin, float3 dir, out float3 n, out float offset)
{
    n = h.Record < RecordCount() ? -dir : PlaneFromRays(origin, dir, h.T);
    Triangle t;
    if (h.Record < RecordCount() && LoadTriangle(h.Record, h.Corner, t))
    {
        float3 g = cross(t.V1 - t.V0, t.V2 - t.V0);
        float len2 = dot(g, g);
        if (len2 > 1e-24)
        {
            g *= rsqrt(len2);
            n = dot(g, dir) > 0.0 ? -g : g;
        }
    }
    n = UnpackNormal(PackNormal(n));
    offset = dot(n, origin + dir * h.T);
}

// per sorted particle, before the solve: short rays from where the substep starts (outside every surface) towards the
// surfaces it had last substep, its last contact, along gravity and along its motion, as far as the solve could carry it
// within the kernel's reach. Kept: the nearest surface, and the nearest other one at an angle to it (a corner, a crease);
// the same flat surface is not counted twice. The last substep's surfaces matter most: the boundary's density holds a
// particle off a wall, so it stops touching it and need not be moving towards it (the solver backend experiment, Quick run:
// a dam break's resting column lost its back wall, column height RMS 0.035 -> 0.32 with only the three other rays)
static const uint WallRays = 5u;

[numthreads(GROUP, 1, 1)]
void LiquidWalls(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()))
        return;
    uint at = (1u - Src) * Capacity() + i;
    Particle p = Particles[at];
    uint4 before = Walls[at]; // the last substep's (the scatter brought them), or zeros for a new particle
    float3 x0 = p.X;
    float3 x1 = Pred[Parity * Capacity() + i].xyz;
    float h = KernelParams.x;
    float3 motion = Finite3(x1) ? x1 - x0 : float3(0.0, 0.0, 0.0);
    float moved = length(motion);
    float reach = h + min(moved, 2.0 * h);
    float g = length(Gravity.xyz);
    float3 down = g > 0.0 ? Gravity.xyz / g : float3(0.0, -1.0, 0.0);
    bool contact = (p.Info & 0x80u) != 0u && ContactAge(p.Info) <= uint(Collide.y);
    float3 along = moved > 1e-3 * h ? motion / moved : down;
    float3 dirs[WallRays] = {-UnpackNormal(before.x), -UnpackNormal(before.z), -UnpackNormal(p.Normal), down, along};
    bool use[WallRays] = {before.x != 0u, before.z != 0u, contact, true, true};
    // a direction close to one already taken adds nothing
    [unroll]
    for (uint k0 = 1u; k0 < WallRays; k0++)
        [unroll]
        for (uint k1 = 0u; k1 < k0; k1++)
            if (use[k1] && dot(dirs[k0], dirs[k1]) >= 0.95)
                use[k0] = false;
    float3 normals[WallRays];
    float offsets[WallRays];
    float dists[WallRays];
    uint a = WallRays;
    [unroll]
    for (uint k = 0u; k < WallRays; k++)
    {
        normals[k] = float3(0.0, 1.0, 0.0);
        offsets[k] = 0.0;
        dists[k] = 1e30;
        if (!use[k])
            continue;
        Hit hit = TraceSegment(x0, dirs[k], reach, MaskSolid);
        if (!hit.Valid)
            continue;
        HitPlane(hit, x0, dirs[k], normals[k], offsets[k]);
        float dist = dot(normals[k], x0) - offsets[k]; // perpendicular (the plane faces x0)
        if (dist < reach && isfinite(dist))
        {
            dists[k] = max(dist, 0.0);
            if (a == WallRays)
                a = k;
            else if (dists[k] < dists[a])
                a = k;
        }
    }
    uint4 w = uint4(0u, 0u, 0u, 0u);
    if (a < WallRays)
    {
        w.xy = uint2(PackNormal(normals[a]), asuint(offsets[a]));
        float second = 1e30;
        uint b = WallRays;
        [unroll]
        for (uint k2 = 0u; k2 < WallRays; k2++)
            if (k2 != a && dists[k2] < second && dot(normals[k2], normals[a]) < 0.7)
            {
                second = dists[k2];
                b = k2;
            }
        if (b < WallRays)
            w.zw = uint2(PackNormal(normals[b]), asuint(offsets[b]));
    }
    Walls[at] = w;
}

// ---- neighbour loop

#define FOR_NEIGHBOURS(POS)                                                                                  \
    int3 cell0_ = CellOf(POS);                                                                               \
    [loop] for (int dz_ = -1; dz_ <= 1; dz_++)                                                               \
    [loop] for (int dy_ = -1; dy_ <= 1; dy_++)                                                               \
    [loop] for (int dx_ = -1; dx_ <= 1; dx_++)                                                               \
    {                                                                                                        \
        int3 cell_ = cell0_ + int3(dx_, dy_, dz_);                                                           \
        uint entry_ = HashEntry(cell_);                                                                      \
        uint2 packed_ = PackCell(cell_);                                                                     \
        uint begin_ = CellStart(entry_);                                                                     \
        uint end_ = min(min(Cells.Load(CellStartsAt + entry_ * 4u + 4u), begin_ + MaxPerCell), alive_);       \
        [loop] for (uint k = begin_; k < end_; k++)                                                          \
        {                                                                                                    \
            if (any(SortCell[k] != packed_))                                                                 \
                continue;

#define END_NEIGHBOURS \
        }              \
    }

// (design section 68) a particle's neighbours walked by a team of TEAM threads, each taking one of the 27 cells round it:
// a thread walks one cell's particles, not the 27 cells' one after another. At the game's few thousand particles a
// dispatch waited on that chain of dependent loads (some 240 a particle; the GPU mostly idle, a few groups in flight).
// The team's sums are added up in group-shared memory (TeamAdd), whatever the hardware's wave size. A team kernel runs
// TEAM_GROUP threads a group (TEAM_GROUP / TEAM particles), and returns early only for a whole group past the living
#define TEAM 32u
#define TEAM_GROUP 256
#define FOR_NEIGHBOURS_TEAM(POS, LANE)                                                                       \
    if ((LANE) < 27u)                                                                                        \
    {                                                                                                        \
        int3 cell_ = CellOf(POS) + int3(int((LANE) % 3u) - 1, int(((LANE) / 3u) % 3u) - 1, int((LANE) / 9u) - 1); \
        uint entry_ = HashEntry(cell_);                                                                      \
        uint2 packed_ = PackCell(cell_);                                                                     \
        uint begin_ = CellStart(entry_);                                                                     \
        uint end_ = min(min(Cells.Load(CellStartsAt + entry_ * 4u + 4u), begin_ + MaxPerCell), alive_);       \
        [loop] for (uint k = begin_; k < end_; k++)                                                          \
        {                                                                                                    \
            if (any(SortCell[k] != packed_))                                                                 \
                continue;

#define END_NEIGHBOURS_TEAM \
        }                   \
    }

// the attached layer's neighbours (FOR_LAYER) by a team: its threads take the cells round in turn
#define FOR_LAYER_TEAM(POS, NRM, RADIUS, LANE)                                                               \
    int3 lcell0_ = CellOf(POS);                                                                              \
    float lrad_ = (RADIUS);                                                                                  \
    int lreach_ = clamp(int(ceil(lrad_ * KernelParams.y)), 1, int(LayerParams.z + 0.5));                     \
    uint lside_ = uint(2 * lreach_ + 1);                                                                     \
    [loop] for (uint lc_ = (LANE); lc_ < lside_ * lside_ * lside_; lc_ += TEAM)                              \
    {                                                                                                        \
        int3 lcell_ = lcell0_ + int3(int(lc_ % lside_), int((lc_ / lside_) % lside_), int(lc_ / (lside_ * lside_))) - lreach_; \
        float3 llow_ = float3(lcell_) * KernelParams.x - (POS);                                              \
        float3 lgap_ = max(max(llow_, -(llow_ + KernelParams.x)), 0.0);                                      \
        if (dot(lgap_, lgap_) >= lrad_ * lrad_ ||                                                            \
            abs(dot(llow_ + 0.5 * KernelParams.x, (NRM))) > 0.87 * KernelParams.x + 1.5 * Gravity.w)         \
            continue;                                                                                        \
        uint lentry_ = HashEntry(lcell_);                                                                    \
        uint2 lpacked_ = PackCell(lcell_);                                                                   \
        uint lbegin_ = CellStart(lentry_);                                                                   \
        uint lend_ = min(min(Cells.Load(CellStartsAt + lentry_ * 4u + 4u), lbegin_ + MaxPerCell), alive_);    \
        [loop] for (uint k = lbegin_; k < lend_; k++)                                                        \
        {                                                                                                    \
            if (any(SortCell[k] != lpacked_))                                                                \
                continue;

// a team kernel's start: its particle i (active: one of the living; the others' threads take part in the team's sums with
// nothing), its thread's lane in the team; a group wholly past the living returns at once
#define TEAM_ARGS uint3 id : SV_DispatchThreadID, uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID
#define TEAM_BEGIN                                                                                           \
    uint alive_ = min(Counters.Load(CAlive), Capacity());                                                    \
    if (gid.x * (TEAM_GROUP / TEAM) >= alive_)                                                               \
        return;                                                                                              \
    uint lane = tid.x % TEAM;                                                                                \
    bool active = id.x / TEAM < alive_;                                                                      \
    uint i = active ? id.x / TEAM : 0u;
#define TEAM_LANE (active ? lane : TEAM)

groupshared float4 TeamSum[4][TEAM_GROUP];
groupshared uint2 TeamPick[TEAM_GROUP];

// the sums of a, b, c, d over the thread's team, to each of its threads (every thread of the group calls it alike)
void TeamAdd4(inout float4 a, inout float4 b, inout float4 c, inout float4 d, uint thread)
{
    TeamSum[0][thread] = a;
    TeamSum[1][thread] = b;
    TeamSum[2][thread] = c;
    TeamSum[3][thread] = d;
    GroupMemoryBarrierWithGroupSync();
    uint lane = thread % TEAM;
    [unroll] for (uint s = TEAM / 2u; s > 0u; s >>= 1u)
    {
        if (lane < s)
        {
            TeamSum[0][thread] += TeamSum[0][thread + s];
            TeamSum[1][thread] += TeamSum[1][thread + s];
            TeamSum[2][thread] += TeamSum[2][thread + s];
            TeamSum[3][thread] += TeamSum[3][thread + s];
        }
        GroupMemoryBarrierWithGroupSync();
    }
    uint first = thread - lane;
    a = TeamSum[0][first];
    b = TeamSum[1][first];
    c = TeamSum[2][first];
    d = TeamSum[3][first];
    GroupMemoryBarrierWithGroupSync(); // read before a next call writes
}

float4 TeamAdd(float4 v, uint thread)
{
    float4 z = float4(0.0, 0.0, 0.0, 0.0);
    TeamAdd4(v, z, z, z, thread);
    return v;
}

// over the thread's team: the value whose key (a distance, not negative) is the smallest (the first lane's on a tie)
uint TeamNearest(float key, uint value, uint thread)
{
    TeamPick[thread] = uint2(asuint(max(key, 0.0)), value); // non-negative floats order as their bits
    GroupMemoryBarrierWithGroupSync();
    uint lane = thread % TEAM;
    [unroll] for (uint s = TEAM / 2u; s > 0u; s >>= 1u)
    {
        if (lane < s)
        {
            uint2 other = TeamPick[thread + s];
            if (other.x < TeamPick[thread].x)
                TeamPick[thread] = other;
        }
        GroupMemoryBarrierWithGroupSync();
    }
    uint picked = TeamPick[thread - lane].y;
    GroupMemoryBarrierWithGroupSync();
    return picked;
}

// over the thread's team: its bits or-ed together
uint TeamOr(uint bits, uint thread)
{
    TeamPick[thread] = uint2(bits, 0u);
    GroupMemoryBarrierWithGroupSync();
    uint lane = thread % TEAM;
    [unroll] for (uint s = TEAM / 2u; s > 0u; s >>= 1u)
    {
        if (lane < s)
            TeamPick[thread].x |= TeamPick[thread + s].x;
        GroupMemoryBarrierWithGroupSync();
    }
    uint all = TeamPick[thread - lane].x;
    GroupMemoryBarrierWithGroupSync();
    return all;
}

// the attached layer's neighbours (section 18) within RADIUS of POS (up to 2 h: two grid cells round, LayerParams.z),
// skipping the cells wholly beyond it and those off the layer's plane (normal NRM; of the 125 cells two round about 30)
#define FOR_LAYER(POS, NRM, RADIUS)                                                                          \
    int3 lcell0_ = CellOf(POS);                                                                              \
    float lrad_ = (RADIUS);                                                                                  \
    int lreach_ = clamp(int(ceil(lrad_ * KernelParams.y)), 1, int(LayerParams.z + 0.5));                     \
    [loop] for (int lz_ = -lreach_; lz_ <= lreach_; lz_++)                                                   \
    [loop] for (int ly_ = -lreach_; ly_ <= lreach_; ly_++)                                                   \
    [loop] for (int lx_ = -lreach_; lx_ <= lreach_; lx_++)                                                   \
    {                                                                                                        \
        int3 lcell_ = lcell0_ + int3(lx_, ly_, lz_);                                                         \
        float3 llow_ = float3(lcell_) * KernelParams.x - (POS);                                              \
        float3 lgap_ = max(max(llow_, -(llow_ + KernelParams.x)), 0.0);                                      \
        if (dot(lgap_, lgap_) >= lrad_ * lrad_ ||                                                            \
            abs(dot(llow_ + 0.5 * KernelParams.x, (NRM))) > 0.87 * KernelParams.x + 1.5 * Gravity.w)         \
            continue;                                                                                        \
        uint lentry_ = HashEntry(lcell_);                                                                    \
        uint2 lpacked_ = PackCell(lcell_);                                                                   \
        uint lbegin_ = CellStart(lentry_);                                                                   \
        uint lend_ = min(min(Cells.Load(CellStartsAt + lentry_ * 4u + 4u), lbegin_ + MaxPerCell), alive_);    \
        [loop] for (uint k = lbegin_; k < lend_; k++)                                                        \
        {                                                                                                    \
            if (any(SortCell[k] != lpacked_))                                                                \
                continue;

// ---- 10. the density constraint's multiplier

[numthreads(TEAM_GROUP, 1, 1)]
void LiquidLambda(TEAM_ARGS)
{
    TEAM_BEGIN // a team a particle (section 68)
    if (Counters.Load(CSolveFree) == 0u)
    {
        if (active && lane == 0u)
            Lambda[i] = 0.0; // no free particle this substep: nothing to solve
        return;
    }
    uint dst = (1u - Src) * Capacity();
    float3 xi = Pred[Parity * Capacity() + i].xyz;
    Particle pi = Particles[dst + i];
    float rho0 = TypeData(pi.Info).A.x;
    float mi = max(Mass3D(pi), 1e-12);
    float density = lane == 0u ? mi * Poly6(0.0) : 0.0;
    float3 gradI = float3(0.0, 0.0, 0.0);
    float sumGrad2 = 0.0;
    bool attached = StateOf(pi.Info) == StateAttached;
    float3 ni = UnpackNormal(pi.Normal);
    FOR_NEIGHBOURS_TEAM(xi, TEAM_LANE)
        if (k == i)
            continue;
        float3 xij = xi - Pred[Parity * Capacity() + k].xyz;
        float r2 = dot(xij, xij);
        if (r2 >= KernelParams.x * KernelParams.x)
            continue;
        Particle pk = Particles[dst + k];
        if (attached && LayerPair(ni, xij, pk))
            continue; // one layer: its own pressure (section 18), not the 3D constraint
        float mj = max(Mass3D(pk), 1e-12);
        float r = sqrt(r2);
        density += mj * Poly6(r2);
        float3 g = (mj / rho0) * PairGrad(xij, r, i, k);
        gradI += g;
        sumGrad2 += dot(g, g) / mj;
    END_NEIGHBOURS
    {
        float4 a = float4(gradI, density), b = float4(sumGrad2, 0.0, 0.0, 0.0), z = float4(0.0, 0.0, 0.0, 0.0);
        TeamAdd4(a, b, z, z, tid.x);
        if (!active || lane != 0u)
            return;
        gradI = a.xyz;
        density = a.w;
        sumGrad2 = b.x;
    }
    // the solid surfaces: their share of the density, and its gradient for i alone (they do not move)
    float3 wallGrad;
    density += rho0 * BoundaryDensity(i, xi, wallGrad);
    gradI += wallGrad;
    sumGrad2 += dot(gradI, gradI) / mi;
    float constraint = max(density / rho0 - 1.0, 0.0); // one-sided: only pushes apart
    Lambda[i] = sumGrad2 > 0.0 ? -constraint / (sumGrad2 * (1.0 + Solver.x)) : 0.0;
    Scratch[i] = float4(0.0, 0.0, 0.0, density);
}

// ---- 11. the position correction (Jacobi: from one half of Pred into the other)

[numthreads(TEAM_GROUP, 1, 1)]
void LiquidDelta(TEAM_ARGS)
{
    TEAM_BEGIN // a team a particle (section 68)
    if (Counters.Load(CSolveFree) == 0u)
    {
        if (active && lane == 0u)
            Pred[(1u - Parity) * Capacity() + i] = Pred[Parity * Capacity() + i]; // no free particle: the positions as they were
        return;
    }
    uint dst = (1u - Src) * Capacity();
    float3 xi = Pred[Parity * Capacity() + i].xyz;
    Particle pi = Particles[dst + i];
    float rho0i = TypeData(pi.Info).A.x;
    float mi = max(Mass3D(pi), 1e-12);
    float li = Lambda[i];
    float3 delta = float3(0.0, 0.0, 0.0);
    bool attached = StateOf(pi.Info) == StateAttached;
    float3 ni = UnpackNormal(pi.Normal);
    FOR_NEIGHBOURS_TEAM(xi, TEAM_LANE)
        if (k == i)
            continue;
        float3 xij = xi - Pred[Parity * Capacity() + k].xyz;
        float r2 = dot(xij, xij);
        if (r2 >= KernelParams.x * KernelParams.x)
            continue;
        Particle pk = Particles[dst + k];
        if (attached && LayerPair(ni, xij, pk))
            continue;
        float mj = max(Mass3D(pk), 1e-12);
        float rho0j = TypeData(pk.Info).A.x;
        delta += (li * mj / rho0i + Lambda[k] * mi / rho0j) * PairGrad(xij, sqrt(r2), i, k);
        // the parcels' excluded volume (section 40): two parcels of the liquid are never closer than their spacing d (they
        // would overlap, the liquid compressed), which the density above sees only with a full neighbourhood. A jet or a drop
        // of a few parcels has few: their kernels add up to rho_0 only at half the spacing, and the cohesion pulled such a
        // drop to 12 x the liquid's density. A free pair closer than d: apart along its line, equal and opposite (half of
        // the overlap a pass: a particle's several pairs together do not overshoot)
        if (!attached && StateOf(pk.Info) == StateFree)
        {
            float r = sqrt(r2);
            float sigma = ExcludedDiameter * Gravity.w;
            if (r < sigma && r > 1e-9)
                delta += (mi * mj / (mi + mj)) * 0.5 * (sigma - r) * (xij / r);
        }
    END_NEIGHBOURS
    delta = TeamAdd(float4(delta, 0.0), tid.x).xyz;
    if (!active || lane != 0u)
        return;
    float3 wallGrad;
    BoundaryDensity(i, xi, wallGrad);
    delta += li * wallGrad;
    delta /= mi;
    float len = length(delta);
    float most = 0.5 * KernelParams.x;
    if (!(len <= most))
        delta = len > 0.0 && isfinite(len) ? delta * (most / len) : float3(0.0, 0.0, 0.0);
    Pred[(1u - Parity) * Capacity() + i] = float4(xi + delta, 0.0);
}

// ---- 12. collisions, velocities, contacts: from where the substep started to where the solver put the particle

[numthreads(GROUP, 1, 1)]
void LiquidFinish(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()))
        return;
    uint at = (1u - Src) * Capacity() + i;
    Particle p = Particles[at];
    float3 x0 = p.X;
    float3 x1 = Pred[Parity * Capacity() + i].xyz;
    if (!Finite3(x1))
        x1 = x0;
    LiquidType type = TypeData(p.Info);
    float r = Radius();
    float dt = Step.x;
    if (StateOf(p.Info) == StateAttached)
    {
        // back onto the surface: a short ray down the last normal from just above the moved point. Only its motion along
        // the surface counts: the solve pushes it into the surface by up to half a kernel (1.5 mm in the fine layer, 2 r),
        // and from there the ray started under the surface, found nothing and let it go free inside the body. The surface
        // is a body's outside (TraceOutside, design section 53: where the body's mesh runs into itself, the other part's
        // faces seen from behind are not the surface it lies on; taken for it, columns there were let go "inside the body"
        // and fell through it)
        float3 normal = UnpackNormal(p.Normal);
        x1 -= normal * dot(x1 - x0, normal);
        float3 from = x1 + normal * (2.0 * r);
        Hit h = TraceOutside(from, -normal, 4.0 * r, MaskSolid);
        float3 x;
        if (h.Valid)
        {
            Contact c = MakeContact(h, from, -normal);
            x = c.P + c.N * r;
            // the way there must be free too (sliding into a crease, under a strap): any face crossed on it stops it there.
            // (Only one met a quarter radius before its end did: a column creeping a tenth of a millimetre a substep, a gel's,
            // never met one, and went on through the torso's face down the thigh's side hidden in it: design section 53)
            float3 d = x - x0;
            float len = length(d);
            Hit block = (Hit)0;
            if (len > 1e-5)
                block = TraceOutside(x0, d / len, len, MaskSolid);
            if (block.Valid && block.T < len)
            {
                Contact b = MakeContact(block, x0, d / len);
                x = b.P + b.N * r;
                c = b;
            }
            StoreContact(p, c);
            float3 relative = (x - x0) / dt;
            relative -= c.N * dot(relative, c.N);
            p.V = c.SurfaceV + relative;
            p.SurfaceV = c.SurfaceV;
        }
        else
        {
            // the surface ends between where it was and where it was going: an edge. The contact line stays on it (Gibbs'
            // inequality: at a convex edge the line holds while the liquid's angle opens by the edge's own) and the liquid
            // hangs there, unless it goes over: its inertia past the capillary pressure that holds it, rho U^2 > gamma (1 +
            // cos theta_r) / H, or its weight over the edge past what the line holds, M g > gamma (1 + cos theta_r) w (w its
            // width). Let go every time (free, and back onto the face the next substep), a column at an edge left and landed
            // again some 50 times a frame and its layer, contact and film went with it
            float3 move = x1 - x0;
            float moved = length(move);
            float3 over = moved > 1e-9 ? move / moved : float3(0.0, 0.0, 0.0);
            // its velocity relative to the surface: the prediction moved it by that alone (design section 47; the surface's
            // own velocity was taken off a second time: on a moving body every edge column saw the body's speed as inertia
            // over the edge and let go, and a pinned one lost the surface's velocity, fell behind it, came back to the edge:
            // speeds grew to 29 m/s in the game while columns left and landed again by the hundred a frame)
            float3 velocity = move / dt;
            float uOver = max(dot(velocity, over), 0.0);
            float rho = max(type.A.x, 1.0);
            float height = max(p.Layer, 2.0 * r);
            float volume = max(p.Mass, 0.0) / rho;
            float width = 2.0 * sqrt(volume / (Pi * height));
            float holds = max(type.A.z, 0.0) * (1.0 + Wetting[min(ProfileOf(p.Info), MaxProfiles - 1u)].y);
            bool goes = rho * uOver * uOver * height > holds || p.Mass * max(dot(Gravity.xyz, over), 0.0) > holds * width;
            float3 back = x0 + normal * (2.0 * r);
            Hit pinned = (Hit)0;
            if (!goes)
                pinned = TraceOutside(back, -normal, 4.0 * r, MaskSolid);
            if (pinned.Valid)
            {
                Contact c = MakeContact(pinned, back, -normal);
                x = c.P + c.N * r;
                StoreContact(p, c);
                float3 along = velocity - c.N * dot(velocity, c.N);
                along -= over * max(dot(along, over), 0.0); // its motion over the edge stops there
                p.V = c.SurfaceV + along;
                p.SurfaceV = c.SurfaceV;
            }
            else
            {
                x = x1;
                p.Info = WithState(p.Info, StateFree);
                Counters.InterlockedAdd(CDetached, 1u);
                Counters.InterlockedAdd(CDetachEdge, 1u);
            }
        }
        p.X = x;
        Particles[at] = p;
        return;
    }
    float3 d = x1 - x0;
    float len = length(d);
    float3 v = d / dt;
    float3 x = x1;
    if (len > 1e-6)
    {
        float3 dir = d / len;
        // a body's outside only (TraceOutside, design section 53): from inside a closed mesh it goes on out through its wall
        // (the frame start's inside test moves what is inside out before the substeps)
        Hit h = TraceOutside(x0, dir, len + r, MaskSolid);
        if (h.Valid)
        {
            Contact c = MakeContact(h, x0, dir);
            Counters.InterlockedAdd(CHits, 1u);
            x = c.P + c.N * r;
            float3 relative = v - c.SurfaceV;
            float vn = dot(relative, c.N); // < 0: into the surface
            float3 tangent = relative - c.N * vn;
            // a surface it wets keeps the drop's liquid: past the splash limit (SplashWeber) a drop throws off a crown of
            // droplets an order of magnitude smaller than itself (Mundo et al. 1995), far below a particle, and the rest of it
            // spreads there. One it does not wet (contact angle over ~120 degrees) it bounces off (Restitution)
            float4 w = Wetting[c.Profile];
            bool wets = 0.5 * (w.x + w.y) > -0.5;
            StoreContact(p, c);
            if (wets)
            {
                p.Info = WithDetachProgress(WithState(p.Info, StateAttached), 0.0) | FreshAttach;
                p.V = c.SurfaceV + tangent;
                Counters.InterlockedAdd(CAttachedNew, 1u);
                NoteLanding(h.Record);
            }
            else
                p.V = c.SurfaceV + tangent - c.N * min(vn, 0.0) * Restitution(type, abs(vn));
            p.X = x;
            Particles[at] = p;
            return;
        }
    }
    p.X = x;
    p.V = v;
    Particles[at] = p;
}

// ---- 13. density and surface normal (Akinci 2013: n_i = h sum m_j / rho_j grad W_ij), from the final positions

[numthreads(TEAM_GROUP, 1, 1)]
void LiquidDensity(TEAM_ARGS)
{
    TEAM_BEGIN // a team a particle (section 68)
    uint dst = (1u - Src) * Capacity();
    Particle pi = Particles[dst + i];
    float3 xi = pi.X;
    float density = lane == 0u ? max(Mass3D(pi), 1e-12) * Poly6(0.0) : 0.0;
    // an attached particle: the layer's height over it (section 18), its own column included
    bool attached = StateOf(pi.Info) == StateAttached;
    float3 ni = UnpackNormal(pi.Normal);
    float volumeI = max(pi.Mass, 1e-12) / TypeData(pi.Info).A.x;
    float height = 0.0;
    // (design section 64) the colour field's gradient, grad c = sum m_j / rho0_j grad W_ij (c 1 in the liquid, 0 outside):
    // towards the liquid, about 1 / h through its surface and 0 inside; the surface tension's normal and its delta function
    float3 gradC = float3(0.0, 0.0, 0.0);
    FOR_NEIGHBOURS_TEAM(xi, TEAM_LANE)
        if (k == i)
            continue;
        Particle pk = Particles[dst + k];
        float3 xij = xi - pk.X;
        float r2 = dot(xij, xij);
        if (r2 >= KernelParams.x * KernelParams.x)
            continue;
        density += Mass3D(pk) * Poly6(r2);
        gradC += (Mass3D(pk) / TypeData(pk.Info).A.x) * SpikyGrad(xij, sqrt(r2));
    END_NEIGHBOURS
    if (attached)
    {
        // at the column's own smoothing length h_i = 1.6 sqrt(V / H), H the height the last substep found (kept in the
        // particle; a new column's: none, 2 h): the smoothing length follows the density a substep behind, as in Springel &
        // Hernquist 2002's scheme, and the sum reaches only out to it (a dense layer's columns look h around, not 2 h)
        float hI = LayerSmoothing(volumeI, pi.Layer);
        height = lane == 0u ? volumeI * LayerWh(0.0, hI) : 0.0;
        FOR_LAYER_TEAM(xi, ni, hI, TEAM_LANE)
            if (k == i)
                continue;
            Particle pk = Particles[dst + k];
            float3 xij = xi - pk.X;
            float r2 = dot(xij, xij);
            if (r2 >= hI * hI || !LayerPair(ni, xij, pk))
                continue;
            height += pk.Mass / TypeData(pk.Info).A.x * LayerWh(sqrt(r2), hI);
        END_NEIGHBOURS
    }
    {
        float4 a = float4(gradC, density), b = float4(height, 0.0, 0.0, 0.0), z = float4(0.0, 0.0, 0.0, 0.0);
        TeamAdd4(a, b, z, z, tid.x);
        if (!active || lane != 0u)
            return;
        gradC = a.xyz;
        density = a.w;
        height = b.x;
    }
    // the solid surfaces count in the density as in the solve, and in the colour field: where the liquid meets a solid it
    // has no free surface (its contact there is the layer's and the wetting's, not this surface tension's)
    float3 wallGrad;
    density += TypeData(pi.Info).A.x * BoundaryDensity(i, xi, wallGrad);
    gradC += wallGrad;
    Scratch[i] = float4(Finite3(gradC) ? gradC : float3(0.0, 0.0, 0.0), density);
    Keys[i] = uint4(asuint(height), 0u, 0u, 0u); // free: 0, no layer to merge into (yet)
}

// ---- 14. forces on the velocities: XSPH, the colour field's smoothed gradient (for 14a), the shear rate and the viscosity
// it gives

[numthreads(TEAM_GROUP, 1, 1)]
void LiquidForces(TEAM_ARGS)
{
    TEAM_BEGIN // a team a particle (section 68)
    uint dst = (1u - Src) * Capacity();
    Particle pi = Particles[dst + i];
    LiquidType ti = TypeData(pi.Info);
    float4 si = Scratch[i];
    float rhoi = max(si.w, 1e-6);
    float3 xi = pi.X, vi = pi.V;
    float3 xsph = float3(0.0, 0.0, 0.0);
    float3 tension = float3(0.0, 0.0, 0.0);
    // (design section 64) the colour field's gradient (LiquidDensity) smoothed over the neighbours, Shepard-weighted with the
    // particle itself: the particles' disorder inside the liquid averages out (|grad c| h some 0.09 inside a relaxed drop,
    // 0.01 smoothed; unsmoothed it made a tension inside that grew with the drop, 2.6 x its Laplace pressure 14 spacings
    // across), the surface's own gradient stays. For the surface tension (LiquidSurfaceTension): its normals, and the
    // delta function its force is spread over
    float smoothW = lane == 0u ? Mass3D(pi) / rhoi * Poly6(0.0) : 0.0;
    float3 smoothC = smoothW * si.xyz;
    float3x3 gradV = (float3x3)0;
    uint neighbours = 0u, freeNeighbours = 0u;
    // the attached layer (section 18): an attached particle, the layer's capillary pressure over it; a free one, the layer
    // particle under it that it touches gently enough to coalesce with
    bool attached = StateOf(pi.Info) == StateAttached;
    float3 ni = UnpackNormal(pi.Normal);
    float heightI = max(asfloat(Keys[i].x), 1e-6);
    uint merge = 0u;
    float mergeDistance = 1.2 * Gravity.w; // touching
    // (design section 62) a gel's elastic network, in the air: its stress (an upper-convected Maxwell one, capped at its breaking
    // stress) and the force of its divergence, sum m_j (sigma_i / rho_i^2 + sigma_j / rho_j^2) . grad_i W_ij (the momentum-
    // conserving pair form, as the pressure's). A column of the layer carries none: its film law has the network's steady state
    bool elastic = !attached && ti.E.y > 0.0;
    float ageI = Elastic[ElasticAt(1u - Src, i) + 4u].x; // (section 72) s since it was made
    ageI = isfinite(ageI) ? max(ageI, 0.0) : 0.0;
    float3x3 sigmaI = elastic ? StressLoad(ElasticAt(1u - Src, i)) : (float3x3)0;
    float3 elasticAccel = float3(0.0, 0.0, 0.0);
    FOR_NEIGHBOURS_TEAM(xi, TEAM_LANE)
        if (k == i)
            continue;
        Particle pk = Particles[dst + k];
        float3 xij = xi - pk.X;
        float r2 = dot(xij, xij);
        if (r2 >= KernelParams.x * KernelParams.x)
            continue;
        neighbours++;
        freeNeighbours += StateOf(pk.Info) == StateFree ? 1u : 0u;
        LiquidType tk = TypeData(pk.Info);
        float4 sk = Scratch[k];
        float rhok = max(sk.w, 1e-6);
        float volume = Mass3D(pk) / rhok;
        float r = sqrt(r2);
        float3 vji = pk.V - vi;
        // XSPH as an exchange between the pair, equal and opposite (Monaghan 1989: m_j / rho_bar, rho_bar the pair's mean
        // density): with m_j / rho_j alone, a particle pair of unequal densities (a jet's surface and its core, a drop
        // coming off it) exchanged momentum unequally and the pair gained some (section 40)
        xsph += XsphFactor * (2.0 * Mass3D(pk) / (rhoi + rhok)) * vji * Poly6(r2);
        float3 g = SpikyGrad(xij, r);
        gradV += float3x3(vji.x * g, vji.y * g, vji.z * g) * volume;
        if (elastic && StateOf(pk.Info) == StateFree)
        {
            float3x3 sigmaK = tk.E.y > 0.0 ? StressLoad(ElasticAt(1u - Src, k)) : (float3x3)0;
            elasticAccel += Mass3D(pk) * mul(sigmaI / (rhoi * rhoi) + sigmaK / (rhok * rhok), g);
        }
        float smooth = volume * Poly6(r2);
        smoothC += smooth * sk.xyz;
        smoothW += smooth;
        if (attached && LayerPair(ni, xij, pk))
            continue; // one layer: its energy's force (LiquidLayer), not the 3D surface tension
        // (design section 64) a column and the liquid beside it that is not its layer (a free particle, a crease's other
        // face): the pair cohesion that was the 3D surface tension until then, along the column's surface. The layer has
        // no meniscus of its own across a corner, and this one stands in for it: without it a column on a steep face by
        // a crease was held by nothing of the liquid on the other face, slid down it and, 10 x as often, past the other
        // part's face into the side hidden in it (design section 53's crease: 30 - 40 of 2400 hidden, 0 - 4 with it)
        if (attached)
        {
            float gamma = sqrt(ti.C.w * tk.C.w) * Gravity.w * Gravity.w / (4.0 * 7.4574e-4 * KernelParams.x * KernelParams.x);
            float correction = 2.0 * ti.A.x / (rhoi + rhok);
            if (r > 1e-9)
                tension -= gamma * correction * (Mass3D(pk) / tk.A.x) * Cohesion(r) * (xij / r);
        }
        if (!attached && StateOf(pk.Info) == StateAttached && r < mergeDistance)
        {
            // coalescence with the layer: touching it from its side, not leaving, it becomes a
            // column of the layer with its own motion along the surface (as 3D particles on top they were held to the surface
            // only through the viscosity solve, which couples a pair along its own line: a gel heap fell off). Not its mass
            // into the column it touches: that lost its momentum, and a jet onto a wall piled up where it hit instead of
            // spreading out along it (30 mL of a gel in a 2 cm heap). Columns on one spot coalesce later (below)
            float3 nk = UnpackNormal(pk.Normal);
            float vn = dot(vi - pk.V, nk);
            if (dot(xij, nk) > -0.25 * Gravity.w && vn < 0.05)
            {
                mergeDistance = r;
                merge = k + 1u;
            }
        }
    END_NEIGHBOURS
    {
        float4 a = float4(xsph, smoothW), b = float4(tension, float(neighbours)), c = float4(elasticAccel, float(freeNeighbours));
        float4 d = float4(smoothC, 0.0);
        TeamAdd4(a, b, c, d, tid.x);
        float4 g0 = float4(gradV[0], 0.0), g1 = float4(gradV[1], 0.0), g2 = float4(gradV[2], 0.0), z = float4(0.0, 0.0, 0.0, 0.0);
        TeamAdd4(g0, g1, g2, z, tid.x);
        xsph = a.xyz;
        smoothW = a.w;
        tension = b.xyz;
        neighbours = uint(b.w + 0.5);
        elasticAccel = c.xyz;
        freeNeighbours = uint(c.w + 0.5);
        smoothC = d.xyz;
        gradV = float3x3(g0.xyz, g1.xyz, g2.xyz);
        merge = TeamNearest(mergeDistance, merge, tid.x);
    }
    // coalescence (Vacondio et al. 2013's particle merging): a column of the layer within d / 2 of a heavier one of the same
    // liquid (or one as heavy, earlier in the order) goes into it, mass and momentum (LiquidApply: that column gathers what
    // comes to it), where the two fit in one (ColumnMost: more than one column per d^2 there). (Kept to columns moving
    // together within 2 cm/s while the merge kept only the mass, the columns of a jet's impact did not merge: 30 to a cell.)
    // Nothing in the layer's forces keeps columns apart below its kernel's scale where gravity does not press the layer (a
    // wall): there they drew together, up to a hundred to a grid cell (30 mL on a body took 50 ms a frame, 7 x as long).
    // Columns on one spot are one column
    uint into = 0u;
    float nearest = 0.5 * Gravity.w;
    if (attached && (pi.Info & FreshAttach) == 0u)
    {
        FOR_LAYER_TEAM(xi, ni, nearest, TEAM_LANE)
            if (k == i)
                continue;
            Particle pk = Particles[dst + k];
            float3 xij = xi - pk.X;
            float r = length(xij);
            if (r >= nearest || (pk.Info & FreshAttach) != 0u || (pk.Info & 0xFu) != (pi.Info & 0xFu) || !LayerPair(ni, xij, pk))
                continue;
            if ((pk.Mass > pi.Mass || (pk.Mass == pi.Mass && k < i)) && pk.Mass + pi.Mass <= ColumnMost(TypeData(pk.Info), asfloat(Keys[k].x)))
            {
                nearest = r;
                into = k + 1u;
            }
        END_NEIGHBOURS
    }
    into = TeamNearest(nearest, into, tid.x);
    if (!active || lane != 0u)
        return;
    if (attached && into != 0u)
        InterlockedOr(Keys[into - 1u].w, 1u);
    if (!attached)
        Keys[i].x = merge;
    if (attached)
        tension -= ni * dot(tension, ni); // along the surface (the contact holds it in the other direction)
    // the smoothed gradient into Pred's second half (free from the solve's end to the next prediction)
    float3 gradC = smoothC / max(smoothW, 1e-12);
    Pred[Capacity() + i] = float4(Finite3(gradC) ? gradC : float3(0.0, 0.0, 0.0), 0.0);
    float3 v = vi + xsph + tension * Step.x;
    if (elastic)
    {
        // (design section 72) the network grows after the liquid is shot, 1 - e^(-age / t_c): a liquid at the nozzle (a jet with
        // the coagulum's full network from its first millimetre, unbreakable at 40 Pa, pulled back on the nozzle and packed it
        // to the rest density: the emitter gave 1.1 of 2 mL), a gel seconds later
        float gel = ti.F.x > 0.0 ? 1.0 - exp(-ageI * ti.F.x) : 1.0;
        float modulus = ti.E.y * gel;
        float breaks = ti.E.w * gel;
        // the stress over the substep: d sigma / dt = L sigma + sigma L^T + 2 G D - sigma / lambda (L the velocity gradient, D
        // its symmetric part): stored deformation follows the liquid's stretching and turning; it fades over lambda (exactly,
        // e^(-dt / lambda)); deviatoric only (the solve's pressure is the isotropic part); past the breaking stress (von Mises
        // as a shear stress, sqrt(J2)) the network yields and stores no more
        float dt = Step.x;
        float3x3 L = gradV;
        float3x3 s = sigmaI + dt * (mul(L, sigmaI) + mul(sigmaI, transpose(L)) + modulus * (L + transpose(L)));
        s *= exp(-dt * ti.E.z);
        float third = (s[0][0] + s[1][1] + s[2][2]) / 3.0;
        s[0][0] -= third;
        s[1][1] -= third;
        s[2][2] -= third;
        float tauEq = sqrt(max(0.5 * (dot(s[0], s[0]) + dot(s[1], s[1]) + dot(s[2], s[2])), 0.0));
        if (breaks > 0.0 && tauEq > breaks)
            s *= breaks / tauEq;
        bool fine = isfinite(tauEq) && Finite3(elasticAccel);
        StressStore(ElasticNewAt(i), fine ? s : (float3x3)0);
        Elastic[ElasticNewAt(i) + 2u] = float4(0.0, 0.0, 0.0, 0.0); // no network in a layer's plane in the air
        Elastic[ElasticNewAt(i) + 3u] = float4(0.0, 0.0, 0.0, 0.0);
        if (fine)
            v += elasticAccel * Step.x;
    }
    else if (attached && ti.E.y > 0.0)
    {
        // (design sections 67, 71) a column's network goes on as it is (LiquidPredict steps its offset, LiquidLayer its stress
        // in the layer's plane)
        ElasticCopy(ElasticAt(1u - Src, i), ElasticNewAt(i));
    }
    else
        ElasticClear(ElasticNewAt(i));
    // (design section 72) its age on
    Elastic[ElasticNewAt(i) + 4u] = float4(ageI + Step.x, 0.0, 0.0, 0.0);
    float3x3 strain = 0.5 * (gradV + transpose(gradV));
    float shear = sqrt(2.0 * (dot(strain[0], strain[0]) + dot(strain[1], strain[1]) + dot(strain[2], strain[2])));
    float nu = YieldViscosity(ti, isfinite(shear) ? shear : 0.0) / ti.A.x;
    if (!Finite3(v))
        v = vi;
    Vel[Parity * Capacity() + i] = float4(v, nu);
    // the implicit solve's right-hand side (Pred's first half is free after the solve); w: the column a fresh attached particle
    // gives its mass to + 1 (the solve reads xyz only)
    Pred[i] = float4(v, asfloat(into));
    Lambda[i] = float(min(neighbours, 63u) | (min(freeNeighbours, 63u) << 6)); // the neighbours; the free ones of them
}

// ---- 14a. (design section 64) the surface tension: the continuum surface force (Brackbill, Kothe & Zemach 1992; in SPH
// Morris 2000), gamma kappa grad c per volume, kappa = -div n by Morris' divergence corrected for the kernel cut off at the
// surface, both from the colour gradient smoothed over the neighbours (LiquidForces), its normal where it stands out of
// the noise. On a free particle, from all its neighbours (a column of the attached layer has its own capillary pressure,
// 14b, and the pair cohesion with the 3D liquid beside it, LiquidForces; its colour gradient has the wall's part, where the
// liquid has no free surface). What it replaced, and what else was
// tried: Akinci 2013's cohesion pulled every pair of particles together, inside the liquid too (some 160 Pa against a
// 1 cm drop's 12 Pa of capillary pressure), a lattice that held shear like a solid (section 63: a weightless drop never
// rang). The same force from the unsmoothed gradient: its normals' disorder biased the curvature (a neighbour's normal is
// never as aligned as the particle's own), 3.6 x the drop's on the engine's particles, its pull twice the Laplace
// pressure. Its stress form (Lafaurie et al. 1994: T = gamma (|grad c| I - grad c grad c / |grad c|), the momentum-
// conserving pair divergence, no curvature): exact on a still drop, but its pair forces along the surface (as large as the
// normal ones on a ragged one) stirred a water drop to 0.15 m/s and it boiled away, any substep. The curvature form's
// force is along the normal alone

[numthreads(TEAM_GROUP, 1, 1)]
void LiquidSurfaceTension(TEAM_ARGS)
{
    TEAM_BEGIN // a team a particle (section 68)
    uint dst = (1u - Src) * Capacity();
    Particle pi = Particles[dst + i];
    float3 gradCI = Pred[Capacity() + i].xyz;
    float lenI = length(gradCI);
    active = active && StateOf(pi.Info) == StateFree && lenI * KernelParams.x > CsfNormal; // free, with a normal
    float3 normalI = gradCI / max(lenI, 1e-12);
    float3 xi = pi.X;
    // kappa = -d sum V_j (n_j - n_i) . grad W / sum V_j (x_j - x_i) . grad W over the neighbours with a normal (Morris 2000:
    // the moment is d with a full kernel, less at the surface)
    float divergence = 0.0, moment = 0.0;
    FOR_NEIGHBOURS_TEAM(xi, TEAM_LANE)
        if (k == i)
            continue;
        Particle pk = Particles[dst + k];
        float3 xij = xi - pk.X;
        float r2 = dot(xij, xij);
        if (r2 >= KernelParams.x * KernelParams.x || r2 < 1e-12)
            continue;
        float3 gradCK = Pred[Capacity() + k].xyz;
        float lenK = length(gradCK);
        if (!(lenK * KernelParams.x > CsfNormal))
            continue;
        float volume = Mass3D(pk) / max(Scratch[k].w, 1e-6);
        float3 g = SpikyGrad(xij, sqrt(r2));
        divergence += volume * dot(gradCK / lenK - normalI, g);
        moment += volume * dot(-xij, g);
    END_NEIGHBOURS
    float2 sums = TeamAdd(float4(divergence, moment, 0.0, 0.0), tid.x).xy;
    if (!active || lane != 0u)
        return;
    divergence = sums.x;
    moment = sums.y;
    if (!(moment > 1e-6))
        return;
    // at most what a particle can bend round (4 / d)
    float kappa = clamp(-3.0 * divergence / moment, -4.0 / Gravity.w, 4.0 / Gravity.w);
    LiquidType ti = TypeData(pi.Info);
    float3 dv = (ti.A.z / (CsfCalibration * ti.A.x)) * kappa * gradCI * Step.x;
    if (!Finite3(dv))
        return;
    Vel[Parity * Capacity() + i].xyz += dv;
    Pred[i].xyz += dv;
}

// ---- 14b. the attached layer's capillary pressure p = -gamma lap H (sections 18, 22): Brookshaw 1985's Laplacian, 2 sum A_k
// (H_i - H_k) (x_ik . grad W) / r^2 (A_k = V_k / H_k the column's area), into Scratch.x (free after LiquidForces)

[numthreads(TEAM_GROUP, 1, 1)]
void LiquidLayerCurvature(TEAM_ARGS)
{
    TEAM_BEGIN // a team a particle (section 68)
    uint dst = (1u - Src) * Capacity();
    Particle pi = Particles[dst + i];
    active = active && StateOf(pi.Info) == StateAttached;
    LiquidType ti = TypeData(pi.Info);
    float3 xi = pi.X;
    float3 ni = UnpackNormal(pi.Normal);
    float heightI = max(asfloat(Keys[i].x), 1e-6);
    float hI = LayerSmoothing(max(pi.Mass, 1e-12) / ti.A.x, heightI);
    float reach = 0.5 * hI + LayerParams.x; // the pair's mean smoothing length at most (a neighbour's is 2 h at most)
    float laplacian = 0.0;
    FOR_LAYER_TEAM(xi, ni, reach, TEAM_LANE)
        if (k == i)
            continue;
        Particle pk = Particles[dst + k];
        float3 xij = xi - pk.X;
        float r2 = dot(xij, xij);
        if (r2 >= reach * reach || !LayerPair(ni, xij, pk))
            continue;
        float heightK = max(asfloat(Keys[k].x), 1e-6);
        float volumeK = max(pk.Mass, 1e-12) / TypeData(pk.Info).A.x;
        float hij = 0.5 * (hI + LayerSmoothing(volumeK, heightK));
        float r = sqrt(r2);
        if (r < hij)
            laplacian += 2.0 * (volumeK / heightK) * (heightI - heightK) * r * LayerWSlopeh(r, hij) / (r2 + 0.01 * hij * hij);
    END_NEIGHBOURS
    laplacian = TeamAdd(float4(laplacian, 0.0, 0.0, 0.0), tid.x).x;
    if (!active || lane != 0u)
        return;
    float pressure = -ti.A.z * laplacian;
    Scratch[i].x = isfinite(pressure) ? pressure : 0.0;
}

// ---- 14c. the attached layer's forces (sections 18, 22), for the next prediction to integrate with the surface's friction:
// the pressure (hydrostatic, energy form: -(1 / rho) sum V_k (e'_i + e'_k) grad W; capillary: -(H_i / rho) sum V_k (p_i / H_i^2
// + p_k / H_k^2) grad W), at the pair's mean smoothing length; artificial viscosity; and where the column's footprint is not
// covered by its neighbours' (the contact line, 16 directions) the wetting force pulling that edge in

[numthreads(TEAM_GROUP, 1, 1)]
void LiquidLayer(TEAM_ARGS)
{
    TEAM_BEGIN // a team a particle (section 68)
    uint dst = (1u - Src) * Capacity();
    Particle pi = Particles[dst + i];
    active = active && StateOf(pi.Info) == StateAttached;
    LiquidType ti = TypeData(pi.Info);
    float3 xi = pi.X;
    float3 ni = UnpackNormal(pi.Normal);
    uint4 own = Keys[i];
    float heightI = max(asfloat(own.x), 1e-6);
    float volumeI = max(pi.Mass, 1e-12) / ti.A.x;
    float hI = LayerSmoothing(volumeI, heightI);
    float hydroI = LayerHydrostatic(ti, ni);
    float capillaryI = Scratch[i].x / (heightI * heightI);
    float3 vi = pi.V - pi.SurfaceV;
    float gravityI = max(-dot(Gravity.xyz, ni), 0.0);
    float footI = sqrt(volumeI / (Pi * heightI)); // the column's footprint radius (its area V / H)
    float reachI = 1.6 * footI;                     // discs of the area V / H leave gaps between neighbours (a hex lattice
                                                    // needs 1.1 x to be covered; an irregular one more: at 1.3 x most of a
                                                    // heap's inside columns kept a gap, and the contact line's hysteresis held
                                                    // the heap far too firmly); a real edge stays open (its neighbours lie
                                                    // inwards, two radii and more from its outer rim)
    float3 t1, t2;
    TangentBasis(ni, t1, t2);
    float3 accel = float3(0.0, 0.0, 0.0);
    uint covered = 0u;
    // (design section 71) a gel's network in the layer's plane, an upper-convected Maxwell stress as in the air (section 62),
    // in the plane of the surface: its velocity gradient there, L = sum A_k (v_k - v_i) (x) grad W, and the force of its
    // stress resultant H sigma, sum V_k (sigma_i / (rho H_i) + sigma_k / (rho H_k)) . grad W (the momentum-conserving pair
    // form, the surface density rho H for the density). What a splat stretched by its impact pulls back with, and what holds a
    // glob of it together; past its breaking stress the network yields
    bool net = ti.E.y > 0.0;
    float3x3 sigmaI = net ? MembraneLoad(ElasticAt(1u - Src, i), ni) : (float3x3)0;
    float3x3 netL = (float3x3)0;
    float3 netAccel = float3(0.0, 0.0, 0.0);
    // whether the column is inside the layer: the smallest eigenvalue of sum A_k (x_k - x_i) (x) grad W_ik over the surface (A_k
    // = V_k / H_k), 1 inside the layer however irregular the columns, about 1/2 at its edge, 0 alone (Marrone et al. 2010's
    // free-surface detection)
    float3 moment = float3(0.0, 0.0, 0.0); // xx, xy, yy in t1, t2
    float reach = max(0.5 * hI + LayerParams.x, 2.0 * reachI + 0.1 * LayerParams.x); // the pair's mean smoothing length at
                                                                                       // most; the footprints' rims
    FOR_LAYER_TEAM(xi, ni, reach, TEAM_LANE)
        if (k == i)
            continue;
        Particle pk = Particles[dst + k];
        float3 xij = xi - pk.X;
        float r2 = dot(xij, xij);
        if (r2 >= reach * reach || !LayerPair(ni, xij, pk))
            continue;
        LiquidType tk = TypeData(pk.Info);
        float r = sqrt(r2);
        float heightK = max(asfloat(Keys[k].x), 1e-6);
        float volumeK = max(pk.Mass, 1e-12) / tk.A.x;
        float hij = 0.5 * (hI + LayerSmoothing(volumeK, heightK));
        if (r < hij)
        {
            // the kernel's gradient vanishes as r -> 0: two columns (nearly) on one spot would never part. Closer than 0.15 h
            // the gradient there, along the pair (or a direction hashed from it, antisymmetric, along the surface)
            float3 along = xij / max(r, 1e-12);
            if (r < 1e-4 * hij)
            {
                float a = float(Pcg(min(i, k) * 2654435769u ^ max(i, k)) >> 8) * (6.2831853 / 16777216.0);
                along = (cos(a) * t1 + sin(a) * t2) * (i > k ? -1.0 : 1.0);
            }
            float3 grad = LayerWSlopeh(max(r, 0.15 * hij), hij) * along;
            float3 nk = UnpackNormal(pk.Normal);
            if (net && tk.E.y > 0.0)
            {
                float3 dv = (pk.V - pk.SurfaceV) - vi;
                netL += float3x3(dv.x * grad, dv.y * grad, dv.z * grad) * (volumeK / heightK);
                float3x3 sigmaK = MembraneLoad(ElasticAt(1u - Src, k), nk);
                netAccel += volumeK * mul(sigmaI / (ti.A.x * heightI) + sigmaK / (tk.A.x * heightK), grad);
            }
            float pressure = hydroI + LayerHydrostatic(tk, nk) + heightI * (capillaryI + Scratch[k].x / (heightK * heightK));
            accel -= volumeK * pressure * grad / ti.A.x;
            float2 u = float2(dot(-xij, t1), dot(-xij, t2));
            float2 gu = float2(dot(grad, t1), dot(grad, t2));
            moment += (volumeK / heightK) * float3(u.x * gu.x, 0.5 * (u.x * gu.y + u.y * gu.x), u.y * gu.y);
            // artificial viscosity (Monaghan 1992) between columns closing in: alpha c mu / H over the pair, mu = h v_ik . x_ik /
            // (r^2 + 0.01 h^2), c the layer's fastest wave at this resolution: gravity's sqrt(g_n H) and the capillary wave's
            // (pi / h) sqrt(gamma H / rho) (the thin film's dispersion, omega^2 = gamma k^4 H / rho)
            float3 vik = vi - (pk.V - pk.SurfaceV);
            float approach = dot(vik, xij);
            if (approach < 0.0)
            {
                float meanH = 0.5 * (heightI + heightK);
                float c = sqrt((gravityI + 9.87 * 0.5 * (ti.A.z + tk.A.z) / (ti.A.x * hij * hij)) * meanH);
                float mu = hij * approach / (r2 + 0.01 * hij * hij);
                accel += (volumeK / meanH) * LayerAlpha * c * mu * grad;
            }
        }
        // the contact line: which points round the rim of i's footprint (16 directions) lie under k's footprint
        float reachK = 1.6 * sqrt(volumeK / (Pi * heightK));
        if (r < reachI + reachK)
        {
            float3 toK = -xij; // from i to k
            [unroll]
            for (uint b = 0u; b < LayerBins; b++)
            {
                float c = (float(b) + 0.5) * (2.0 * Pi / float(LayerBins));
                float3 rim = (cos(c) * t1 + sin(c) * t2) * reachI;
                float3 d = rim - toK;
                if (dot(d, d) < reachK * reachK)
                    covered |= 1u << b;
            }
        }
    END_NEIGHBOURS
    {
        float4 a = float4(accel, 0.0), b = float4(moment, 0.0), c = float4(netAccel, 0.0), d = float4(netL[0], 0.0);
        TeamAdd4(a, b, c, d, tid.x);
        accel = a.xyz;
        moment = b.xyz;
        netAccel = c.xyz;
        float4 l1 = float4(netL[1], 0.0), l2 = float4(netL[2], 0.0), z = float4(0.0, 0.0, 0.0, 0.0);
        TeamAdd4(l1, l2, z, z, tid.x);
        netL = float3x3(d.xyz, l1.xyz, l2.xyz);
        covered = TeamOr(covered, tid.x);
    }
    if (!active || lane != 0u)
        return;
    if (net)
    {
        // the stress over the substep (section 62's: d sigma / dt = L sigma + sigma L^T + 2 G D - sigma / lambda), in the
        // surface's plane, capped at the breaking stress (sqrt(J2))
        float dt = Step.x;
        float3x3 sNew = sigmaI + dt * (mul(netL, sigmaI) + mul(sigmaI, transpose(netL)) + ti.E.y * (netL + transpose(netL)));
        sNew *= exp(-dt * ti.E.z);
        float3x3 tangent = float3x3(1.0, 0.0, 0.0, 0.0, 1.0, 0.0, 0.0, 0.0, 1.0) - float3x3(ni.x * ni, ni.y * ni, ni.z * ni);
        sNew = mul(tangent, mul(sNew, tangent));
        float tauEq = sqrt(max(0.5 * (dot(sNew[0], sNew[0]) + dot(sNew[1], sNew[1]) + dot(sNew[2], sNew[2])), 0.0));
        if (ti.E.w > 0.0 && tauEq > ti.E.w)
            sNew *= ti.E.w / tauEq;
        bool fine = isfinite(tauEq) && Finite3(netAccel);
        MembraneStore(ElasticNewAt(i), fine ? sNew : (float3x3)0);
        if (fine)
            accel += netAccel;
    }
    // the contact line: the wetting force per length on each open direction's arc of the footprint, pulling the edge in (and
    // the open contact line for the hysteresis and the wedge's friction, LiquidPredict)
    // open: uncovered, on a column at the layer's edge (the moment's smallest eigenvalue under 3/4). Inside the layer none,
    // whatever gaps its columns leave between their footprints: by coverage alone 9 in 10 of an irregular gel heap's columns
    // had some contact line open, and the wedge's friction on all of them held it on a wall at a seventh of the speed its
    // own contact line allows
    float half = 0.5 * (moment.x + moment.z);
    float smallest = half - sqrt(max(0.25 * (moment.x - moment.z) * (moment.x - moment.z) + moment.y * moment.y, 0.0));
    uint open = smallest > 0.75 ? 0u : ~covered & 0xFFFFu;
    float3 outward = float3(0.0, 0.0, 0.0);
    [unroll]
    for (uint b = 0u; b < LayerBins; b++)
        if ((open >> b) & 1u)
        {
            float c = (float(b) + 0.5) * (2.0 * Pi / float(LayerBins));
            outward += cos(c) * t1 + sin(c) * t2;
        }
    accel -= LayerWetting(ti, ProfileOf(pi.Info)) * footI * (2.0 * Pi / float(LayerBins)) * outward / (ti.A.x * volumeI);
    accel -= ni * dot(accel, ni);
    if (!Finite3(accel))
        accel = float3(0.0, 0.0, 0.0);
    accel = clamp(accel, -60000.0, 60000.0);
    Keys[i].yz = uint2(f32tof16(accel.x) | (f32tof16(accel.y) << 16), f32tof16(accel.z) | (open << 16));
}

// ---- 15. viscosity, every substep: Weiler et al. 2018's Laplacian, 2 (d + 2) sum m_j / rho_j (v_ij . x_ij) / (|x_ij|^2 +
// 0.01 h^2) grad W_ij, as each pair's exchange of momentum along its line (section 40). A pass moves the pair's relative
// velocity along e_ij toward zero by its share of s_ij = dt nu beta_ij (the pair's coefficient over the substep, split over
// the passes), equal and opposite (m_i a_ij = m_k a_ki: the liquid's momentum and angular momentum kept exactly, however
// many passes), and by no more than 2 / max(n_i, n_k) of it (n the neighbours: the pairs of a particle together never
// overshoot, so a pass only takes energy out). A thin liquid gets Weiler's operator over the substep; a stiff one (a gel at
// 1.5 mm: s_ij ~ 30, its viscous time d^2 / nu 75 us against a 1 ms substep) relaxes toward a common motion, as the
// converged implicit solve does.
// It was one block-Jacobi iteration of (I + dt sum nu beta P) v = v*, 8 of them every 4th substep (240 Hz). Not converged,
// the iterates did not keep momentum (each particle's update divided by its own diagonal): a falling drop of a 30 Pa s
// liquid drifted sideways at up to 0.5 m/s, and the solve barely touched its slow modes. Every 4th substep, three
// substeps in four left the liquid without viscosity under the cohesion and the density constraint: even solved to
// convergence (4096 iterations) the drop came apart. Solved every substep it holds together (the disc test of
// LIQUID_PUDDLE_DRIP with LIQUID_DRIP_FRAMES=2)

[numthreads(TEAM_GROUP, 1, 1)]
void LiquidViscosity(TEAM_ARGS)
{
    TEAM_BEGIN // a team a particle (section 68)
    uint dst = (1u - Src) * Capacity();
    // Parity: bit 0 the half of Vel read; above bit 8 the passes this substep
    uint parity = Parity & 1u;
    float passes = float(max(Parity >> 8, 1u));
    Particle pi = Particles[dst + i];
    float3 xi = pi.X;
    float rhoi = max(Scratch[i].w, 1e-6);
    float mi = max(Mass3D(pi), 1e-12);
    float ni = max(float(uint(Lambda[i]) & 63u), 1.0); // its neighbours (LiquidForces)
    float4 vi = Vel[parity * Capacity() + i];
    bool attached = StateOf(pi.Info) == StateAttached;
    float3 ni3 = UnpackNormal(pi.Normal);
    float3 dv = float3(0.0, 0.0, 0.0);
    FOR_NEIGHBOURS_TEAM(xi, TEAM_LANE)
        if (k == i)
            continue;
        Particle pk = Particles[dst + k];
        float3 xij = xi - pk.X;
        float r2 = dot(xij, xij);
        if (r2 >= KernelParams.x * KernelParams.x || r2 < 1e-12)
            continue;
        // two columns of one layer: its own viscosity, the shear across it to the surface (LiquidPredict's Nusselt profile),
        // as its own pressure and surface energy stand for the 3D constraint and cohesion between them. As 3D parcels a
        // spacing apart they held a 10 Pa s heap of 1 mL 14 mm high once the viscosity was solved every substep (Huppert's
        // viscous gravity current: about 1 cm across and 3 - 4 mm high in half a second)
        if (attached && LayerPair(ni3, xij, pk))
            continue;
        float r = sqrt(r2);
        float4 vk = Vel[parity * Capacity() + k];
        float rhok = max(Scratch[k].w, 1e-6);
        float mk = max(Mass3D(pk), 1e-12);
        float nk = max(float(uint(Lambda[k]) & 63u), 1.0);
        // the pair's coefficient, symmetric: (m_i + m_k) / (rho_i + rho_k) for Weiler's m_k / rho_k (the pair's mean density,
        // as in Monaghan's SPH viscosity; m_k / rho_k each side's differed where the densities do, a thinning jet's 0.3 -
        // 1 rho_0, and the pair's forces were not equal and opposite)
        float s = Step.x * 0.5 * (vi.w + vk.w) * 10.0 * ((mi + mk) / (rhoi + rhok)) * length(SpikyGrad(xij, r)) * r / (r2 + Solver.w);
        float a = min(2.0 * s / passes, 2.0 / max(ni, nk)) * (mk / (mi + mk));
        float3 e = xij / r;
        dv += a * e * dot(e, vk.xyz - vi.xyz);
    END_NEIGHBOURS_TEAM
    dv = TeamAdd(float4(dv, 0.0), tid.x).xyz;
    if (!active || lane != 0u)
        return;
    float3 v = vi.xyz + dv;
    if (!Finite3(v))
        v = vi.xyz;
    Vel[(1u - parity) * Capacity() + i] = float4(v, vi.w);
}

// ---- 16. the velocities back into the particles; ages; statistics on the last substep

[numthreads(GROUP, 1, 1)]
void LiquidApply(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()))
        return;
    uint at = (1u - Src) * Capacity() + i;
    Particle p = Particles[at];
    float3 v = Vel[Parity * Capacity() + i].xyz;
    // (design section 62) this substep's elastic stress (LiquidForces: none on a column of the layer)
    {
        ElasticCopy(ElasticNewAt(i), ElasticAt(1u - Src, i));
    }
    if (!Finite3(v))
        v = p.V;
    uint state = StateOf(p.Info);
    // a column coalescing: it goes into the column LiquidForces chose for it, which gathers it below (not counted as died),
    // unless that column goes into another itself this substep
    uint alive_ = min(Counters.Load(CAlive), Capacity());
    uint column = asuint(Pred[i].w);
    if (state == StateAttached && column != 0u && column - 1u < alive_ && asuint(Pred[column - 1u].w) == 0u)
    {
        p.Info = WithState(p.Info, StateDead);
        Particles[at] = p;
        return;
    }
    if (state == StateAttached && column == 0u && Keys[i].w != 0u)
    {
        // the columns coalescing into this one: their mass, and their momentum along the surface (a perfectly inelastic
        // merge of two neighbouring parcels of the liquid). The grid's cells round it hold them (they lie within d / 2)
        float3 momentum = p.Mass * (v - p.SurfaceV);
        float mass = p.Mass;
        FOR_NEIGHBOURS(p.X)
            if (k == i || asuint(Pred[k].w) != i + 1u)
                continue;
            Particle pk = Particles[(1u - Src) * Capacity() + k];
            float3 vk = Vel[Parity * Capacity() + k].xyz;
            momentum += pk.Mass * ((Finite3(vk) ? vk : pk.V) - pk.SurfaceV);
            mass += pk.Mass;
        END_NEIGHBOURS
        v = p.SurfaceV + momentum / max(mass, 1e-12);
        p.Mass = mass;
    }
    p.Info &= ~FreshAttach;
    uint merge = Keys[i].x; // a free particle: the layer particle it coalesces with + 1 (LiquidForces)
    if (state == StateFree && merge != 0u && merge - 1u < min(Counters.Load(CAlive), Capacity()))
    {
        // it joins the layer as a column of it: on the surface beside that particle, its motion along the surface kept, into
        // it absorbed (section 18)
        Particle pk = Particles[(1u - Src) * Capacity() + merge - 1u];
        if (StateOf(pk.Info) == StateAttached)
        {
            float3 nk = UnpackNormal(pk.Normal);
            // beside that column, not on it (resting on top of it, it would land on the same spot: two columns in one place,
            // and the layer's kernel has no gradient there to part them): at least half a particle spacing away along the
            // surface, in the direction it lay off it (or one hashed from the pair)
            float3 off = p.X - pk.X;
            off -= nk * dot(off, nk);
            float len = length(off);
            if (len < 1e-4 * Gravity.w)
            {
                float3 t1, t2;
                TangentBasis(nk, t1, t2);
                float a = float(Pcg(i * 2654435769u ^ (merge - 1u)) >> 8) * (6.2831853 / 16777216.0);
                off = cos(a) * t1 + sin(a) * t2;
                len = 1.0;
            }
            float3 place = pk.X + off / len * max(len, 0.5 * Gravity.w);
            // a column of the layer stands on a surface (design section 47): there must be one under that place, and the
            // column's contact is its own. Past an edge there is none: liquid there hangs from the liquid on the surface, held
            // by the liquid's cohesion (the solve), not by the solid, and stays free. (Set there on the plane of that column's
            // face, the next substep's ray found no surface under it, let it go, and it joined again: at a lump hanging on an
            // edge columns left and joined every substep, on a still plate too)
            float r = Radius();
            float3 from = place + nk * (2.0 * r);
            Hit h = TraceOutside(from, -nk, 4.0 * r, MaskSolid);
            if (h.Valid)
            {
                Contact c = MakeContact(h, from, -nk);
                float3 x = c.P + c.N * r;
                // the way there from the column it joins must be free too, as for a column's own motion (LiquidFinish): past
                // a crease the plane runs on into the other part, whose face is in the way (design section 53: set there, it
                // lay on a part's outside hidden inside the other, flowed on along it and dripped off inside the body)
                float3 d = x - pk.X;
                float len = length(d);
                if (len > 1e-5)
                {
                    Hit block = TraceOutside(pk.X, d / len, len, MaskSolid);
                    if (block.Valid && block.T < len)
                    {
                        c = MakeContact(block, pk.X, d / len);
                        x = c.P + c.N * r;
                    }
                }
                StoreContact(p, c);
                p.X = x;
                p.Info = WithDetachProgress(WithState(p.Info, StateAttached), 0.0);
                state = StateAttached;
                Counters.InterlockedAdd(CAttachedNew, 1u);
                NoteLanding(h.Record);
                // its layer data until the next substep's: a lone column, its contact line open all round
                // (.w left alone: other particles may be coalescing into it already)
                Keys[i].xyz = uint3(asuint(max(p.Mass, 1e-12) / max(TypeData(p.Info).A.x, 1.0) * LayerW(0.0)), 0u, 0xFFFFu << 16);
            }
        }
    }
    if (state == StateAttached)
    {
        float3 n = UnpackNormal(p.Normal);
        float3 relative = v - p.SurfaceV;
        v = p.SurfaceV + relative - n * dot(relative, n);
    }
    p.V = v;
    p.Layer = state == StateAttached ? asfloat(Keys[i].x) : 0.0; // (the next substep's smoothing length)
    uint counted = uint(Lambda[i]);
    p.Info = WithNeighbours(p.Info, counted & 63u);
    Particles[at] = p;
    if (LastSubstep != 0u)
    {
        Counters.InterlockedAdd(state == StateAttached ? CAttached : CFree, 1u);
        LedgerAdd(CVolumeNl, max(p.Mass, 0.0) / max(TypeData(p.Info).A.x, 1.0), i);
        if (state == StateFree && (counted >> 6) != 0u)
            Counters.InterlockedAdd(CFreeTouching, 1u); // free among free (attached columns hold it as a wall would)
        Counters.InterlockedMax(CFastest, uint(min(length(v), 1000.0) * 1000.0));
        if (Verify != 0u && state != StateDead && InBox(p.X))
        {
            float3 e, n, s;
            if (InsideSolid(p.X, -p.V, e, n, s) && InsideClosed(p.X, -n))
                Counters.InterlockedAdd(CInside, 1u);
        }
        if (state == StateAttached && p.MeshId != 0u)
        {
            float3 surface, normal, surfaceV, moved;
            if (FollowContact(p, surface, normal, surfaceV, moved) && dot(p.X - surface, normal) > 3.0 * Radius())
                Counters.InterlockedAdd(CFloating, 1u);
        }
    }
}

// ---- 17 - 19. debug points: the particles splatted at half the depth's size, nearest first, hidden behind the scene

[numthreads(8, 8, 1)]
void LiquidDebugClear(uint3 id : SV_DispatchThreadID)
{
    uint w = uint(DebugParams.x), h = uint(DebugParams.y);
    if (id.x < w && id.y < h)
        DebugDepth.Store((id.y * w + id.x) * 4u, 0xFFFFFFFFu);
}

[numthreads(GROUP, 1, 1)]
void LiquidDebugSplat(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()))
        return;
    Particle p = Particles[Src * Capacity() + i];
    if (StateOf(p.Info) == StateDead)
        return;
    float4 clip = float4(dot(ViewProj0, float4(p.X, 1.0)), dot(ViewProj1, float4(p.X, 1.0)), dot(ViewProj2, float4(p.X, 1.0)),
                         dot(ViewProj3, float4(p.X, 1.0)));
    if (!(clip.w > 0.01))
        return;
    float2 ndc = clip.xy / clip.w;
    float w = DebugParams.x, h = DebugParams.y;
    float2 uv = float2(ndc.x * 0.5 + 0.5, DebugParams.z > 0.5 ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5);
    float2 px = uv * float2(w, h);
    float distance = length(p.X - Center.xyz);
    // the point's size on screen: its radius at its distance (ViewProj's x scale is the focal length over the aspect)
    float focal = length(ViewProj0.xyz) * 0.5 * w;
    int radius = clamp(int(DebugParams.w * focal / max(clip.w, 0.01)), 0, 3);
    uint state = StateOf(p.Info);
    uint colour = (p.Info & 0x2000u) != 0u ? 2u : state == StateAttached ? 1u : 0u;
    uint speed = min(uint(length(p.V) * 4.0), 15u);
    uint key = (min(uint(saturate(distance / 200.0) * 1048575.0), 1048575u) << 12) | (colour << 8) | (speed << 4) | TypeOf(p.Info);
    [loop]
    for (int dy = -radius; dy <= radius; dy++)
        [loop]
        for (int dx = -radius; dx <= radius; dx++)
        {
            if (dx * dx + dy * dy > radius * radius + radius)
                continue;
            int2 q = int2(px) + int2(dx, dy);
            if (q.x < 0 || q.y < 0 || q.x >= int(w) || q.y >= int(h))
                continue;
            DebugDepth.InterlockedMin((uint(q.y) * uint(w) + uint(q.x)) * 4u, key);
        }
}

[numthreads(8, 8, 1)]
void LiquidDebugResolve(uint3 id : SV_DispatchThreadID)
{
    uint w = uint(DebugParams.x), h = uint(DebugParams.y);
    if (id.x >= w || id.y >= h)
        return;
    uint key = DebugDepth.Load((id.y * w + id.x) * 4u);
    if (key == 0xFFFFFFFFu)
    {
        DebugOut[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }
    float distance = float(key >> 12) / 1048575.0 * 200.0;
    uint flags = asuint(FrameTime.w);
    bool hidden = false;
    if (DebugExtra.x > 0.5)
    {
        // the scene in front of it (the depth copy, full size: this texel's top-left)
        uint2 dpx = min(uint2(float2(id.xy) * max(DebugExtra.w, 1.0)), uint2(DebugExtra.yz) - 1u);
        float depth = SceneDepth[dpx];
        float2 uv = (float2(dpx) + 0.5) / DebugExtra.yz;
        float2 ndc = float2(uv.x * 2.0 - 1.0, DebugParams.z > 0.5 ? uv.y * 2.0 - 1.0 : 1.0 - uv.y * 2.0);
        float4 world = float4(dot(InvGpu0, float4(ndc, depth, 1.0)), dot(InvGpu1, float4(ndc, depth, 1.0)), dot(InvGpu2, float4(ndc, depth, 1.0)),
                              dot(InvGpu3, float4(ndc, depth, 1.0)));
        if (abs(world.w) > 1e-12)
        {
            float sceneDistance = length(world.xyz / world.w - Center.xyz);
            hidden = depth > 0.0 && distance > sceneDistance + 0.02;
            // behind what the picture shows: hidden, or (FlagDebugThrough) dimmed on every other texel, so that liquid inside
            // a body or behind it shows through it
            if (hidden && ((flags & FlagDebugThrough) == 0u || ((id.x + id.y) & 1u) != 0u))
            {
                DebugOut[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
                return;
            }
        }
    }
    uint colour = (key >> 8) & 15u;
    float speed = float((key >> 4) & 15u) / 15.0;
    float3 rgb = colour == 2u ? float3(1.0, 0.25, 0.2) : colour == 1u ? float3(0.25, 1.0, 0.35) : float3(0.25, 0.55, 1.0);
    if ((flags & FlagDebugByType) != 0u)
        rgb = saturate(Types[min(key & 15u, MaxTypes - 1u)].D.rgb); // its liquid's debug colour (the rule pack's debugColor)
    rgb = lerp(rgb * 0.6, min(rgb * 1.6, 1.0), speed);
    if (hidden)
        rgb *= 0.45;
    DebugOut[id.xy] = float4(rgb, 0.85);
}

// ==== P1: the wetness atlas

static const uint DepositSize = 65536u; // gpu.rs DEPOSIT_SIZE (DepositStride bytes each)

float FilmDecode(float v) { return AtlasParams.z > 0.5 ? exp2(v * 10.0) - 1.0 : v; }
float FilmEncode(float um) { return AtlasParams.z > 0.5 ? saturate(log2(1.0 + max(um, 0.0)) / 10.0) : min(max(um, 0.0), 60000.0); }

// the atlas is state that stays: a value that is not finite (an inf, a NaN) would stay in it for good, every update and
// rounding passing it on, and the materials that draw it lost the whole film round such a texel. It is no liquid: none
float4 Finite4(float4 v) { return float4(isfinite(v.x) ? v.x : 0.0, isfinite(v.y) ? v.y : 0.0, isfinite(v.z) ? v.z : 0.0, isfinite(v.w) ? v.w : 0.0); }

float4 AtlasLoad(uint2 t)
{
    float4 a = Atlas[t];
    return Finite4(float4(FilmDecode(a.r), FilmDecode(a.g), a.b, FilmDecode(a.a)));
}

// Stochastic rounding (design section 30; Croci and Giles 2023, Connolly, Higham and Mary 2021): a value is stored as one
// of the two neighbours the atlas' format has round it, the upper one with probability (x - lower) / (upper - lower), so
// the stored amount is exact in expectation. Rounding to the nearest drops every change below half a step: an update's
// evaporation (0.002 - 0.13 um) on a film of 400 um, where the 8-bit code's step is 11 um and half precision's 0.25 um,
// was rounded away every time, and the film never dried nor left a residue (the stagnation of the heat equation in low
// precision, Croci and Giles). The 8-bit codes are chosen here, so that the GPU's own conversion only stores them:
// Direct3D lets that conversion be 0.6 ULP off (an RTX 4090 stored code 220.51 as 220 where WARP stored 221)

// x >= 0 in half precision: one of the two halves round it (a positive half's bits order as its value does)
void LedgerAdd(uint at, float volume, uint salt)
{
    float sum = WaveActiveSum(isfinite(volume) ? max(volume, 0.0) * 1e12 : 0.0);
    if (WaveIsFirstLane() && sum > 0.0)
    {
        float u = float(Pcg(salt * 2654435769u ^ uint(FrameTime.z) ^ at) >> 8) / 16777216.0;
        Counters.InterlockedAdd(at, uint(min(floor(sum + u), 4.0e9)));
    }
}

float StochasticHalf(float x, float u)
{
    uint h = f32tof16(x);
    uint lo = f16tof32(h) > x ? h - 1u : h;
    float below = f16tof32(lo), above = f16tof32(lo + 1u);
    return u * (above - below) < x - below ? above : below;
}

// an 8-bit code's value (0 - 1): one of the two codes round it, so that the micrometres (or the soaked fraction) it
// decodes to are exact in expectation
float StochasticCode(float x, float u, bool film)
{
    float c = (film ? FilmEncode(x) : saturate(x)) * 255.0;
    float lo = min(floor(c), 254.0);
    float below = film ? FilmDecode(lo / 255.0) : lo / 255.0;
    float above = film ? FilmDecode((lo + 1.0) / 255.0) : (lo + 1.0) / 255.0;
    float value = film ? min(max(x, 0.0), FilmDecode(1.0)) : saturate(x);
    return (u * (above - below) < value - below ? lo + 1.0 : lo) / 255.0;
}

// salt: which store this is in the frame (a kernel's own number), so that two stores of a texel in a frame round apart
void AtlasStore(uint2 t, float4 w, uint salt)
{
    w = Finite4(w);
    uint s = Pcg(Pcg(t.x * 73856093u ^ t.y * 19349663u) ^ (uint(FrameTime.z) * 2654435769u) ^ (salt * 2246822519u) ^ asuint(Gravity.w));
    float4 u = float4(Random(s), Random(s), Random(s), Random(s));
    if (AtlasParams.z > 0.5)
        Atlas[t] = float4(StochasticCode(w.r, u.x, true), StochasticCode(w.g, u.y, true), StochasticCode(w.b, u.z, false),
                          StochasticCode(w.a, u.w, true));
    else
        Atlas[t] = float4(StochasticHalf(FilmEncode(w.r), u.x), StochasticHalf(FilmEncode(w.g), u.y), StochasticHalf(saturate(w.b), u.z),
                          StochasticHalf(FilmEncode(w.a), u.w));
}

uint AtlasWidth() { return uint(AtlasParams.x); }
uint AtlasHeight() { return uint(AtlasParams.y); }

// a triangle's texture coordinates (uv set 0 or 1; corner: where its indices start; slot: its mesh slot)
bool TriangleUVs(uint slot, uint corner, uint uvSet, out float2 a, out float2 b, out float2 d)
{
    a = float2(0.0, 0.0);
    b = a;
    d = a;
    if (slot >= 1024u)
        return false;
    ByteAddressBuffer indices = MeshIndices[NonUniformResourceIndex(MeshTableIndex(slot))];
    uint indexBytes;
    indices.GetDimensions(indexBytes);
    if (corner >= indexBytes / 4u || corner * 4u + 12u > indexBytes)
        return false;
    uint3 c = indices.Load3(corner * 4u);
    uint highest = max(c.x, max(c.y, c.z));
    if (highest >= 0x10000000u)
        return false;
    uint bytes;
    if (uvSet == 1u)
    {
        ByteAddressBuffer uvs = MeshUV1s[NonUniformResourceIndex(MeshTableIndex(slot))];
        uvs.GetDimensions(bytes);
        if ((highest + 1u) * 8u > bytes)
            return false;
        a = asfloat(uvs.Load2(c.x * 8u));
        b = asfloat(uvs.Load2(c.y * 8u));
        d = asfloat(uvs.Load2(c.z * 8u));
    }
    else
    {
        ByteAddressBuffer uvs = MeshUVs[NonUniformResourceIndex(MeshTableIndex(slot))];
        uvs.GetDimensions(bytes);
        if ((highest + 1u) * 8u > bytes)
            return false;
        a = asfloat(uvs.Load2(c.x * 8u));
        b = asfloat(uvs.Load2(c.y * 8u));
        d = asfloat(uvs.Load2(c.z * 8u));
    }
    return all(isfinite(a)) && all(isfinite(b)) && all(isfinite(d));
}

// the texture coordinates (uv set 0 or 1) at a contact: (corner: where its triangle's indices start; slot: its mesh slot)
bool ContactUV(uint slot, uint corner, float2 bary, uint uvSet, out float2 uv)
{
    float2 a, b, d;
    bool ok = TriangleUVs(slot, corner, uvSet, a, b, d);
    uv = a * (1.0 - bary.x - bary.y) + b * bary.x + d * bary.y;
    return ok && all(isfinite(uv));
}

// the deposits' table: 32 bytes an entry (texel index + 1 as the key; amounts in fixed point), open addressing: +4 clear film
// (um x 256), +8 turbid film (um x 256), +12 soaked (x 65536), +16 the footprint weights of the columns over it (x 4096),
// +20 / +24 the liquid that left the most clear / turbid film there (its amount / 16 above, its type in the low 4 bits)
static const uint DepositStride = 32u;

// the liquids of a texel's films (design section 50): the clear film's and the turbid film's type + 1, 0 none
uint2 TypesLoad(uint2 t) { return uint2(round(saturate(AtlasTypes[t].rg) * 255.0)); }
void TypesStore(uint2 t, uint2 v) { float4 c = AtlasTypes[t]; c.rg = float2(min(v, uint2(255u, 255u))) / 255.0; AtlasTypes[t] = c; }
// a film's liquid after more of it came: the liquid that came, where it brings more than was there (or there was none)
uint FilmType(uint was, float there, float came, uint type) { return came > 0.0 && (was == 0u || came >= there) ? type + 1u : was; }

uint DepositSlot(uint texel, bool insert)
{
    uint key = texel + 1u;
    uint at = Pcg(key) & (DepositSize - 1u);
    [loop]
    for (uint probe = 0u; probe < 16u; probe++)
    {
        uint slot = (at + probe) & (DepositSize - 1u);
        uint previous;
        if (insert)
            Deposits.InterlockedCompareExchange(slot * DepositStride, 0u, key, previous);
        else
            previous = Deposits.Load(slot * DepositStride);
        if (previous == key || (insert && previous == 0u))
            return slot;
        if (previous == 0u)
            return 0xFFFFFFFFu;
    }
    return 0xFFFFFFFFu; // the table is full here: this deposit is lost (rare: 65536 texels touched in one frame)
}

void DepositAdd(uint texel, uint clear, uint turbid, uint soak, uint type)
{
    uint slot = DepositSlot(texel, true);
    if (slot == 0xFFFFFFFFu)
        return;
    if (clear != 0u)
    {
        Deposits.InterlockedAdd(slot * DepositStride + 4u, clear);
        Deposits.InterlockedMax(slot * DepositStride + 20u, (min(clear >> 4, 0x0FFFFFFFu) << 4) | (type & 15u));
    }
    if (turbid != 0u)
    {
        Deposits.InterlockedAdd(slot * DepositStride + 8u, turbid);
        Deposits.InterlockedMax(slot * DepositStride + 24u, (min(turbid >> 4, 0x0FFFFFFFu) << 4) | (type & 15u));
    }
    if (soak != 0u)
        Deposits.InterlockedAdd(slot * DepositStride + 12u, soak);
}

// the network's liquid lying on a texel (a deposit's last word: the most of this frame's reports)
void DepositLain(uint texel, uint steps)
{
    uint slot = DepositSlot(texel, true);
    if (slot != 0xFFFFFFFFu)
        Deposits.InterlockedMax(slot * DepositStride + 28u, min(steps, 255u));
}

// ---- 20. the deposits' table cleared

[numthreads(GROUP, 1, 1)]
void LiquidDepositClear(uint3 id : SV_DispatchThreadID)
{
    if (id.x < DepositSize)
    {
        Deposits.Store4(id.x * DepositStride, uint4(0u, 0u, 0u, 0u));
        Deposits.Store4(id.x * DepositStride + 16u, uint4(0u, 0u, 0u, 0u));
    }
}

// an attached column's place in its rectangle: the texel it is over (fractional), its footprint's radius sqrt(V / (pi H)) (m),
// the rectangle's mean density. False: none this frame (want: it has no rectangle yet, asked for by LiquidDeposit)
struct ColumnPlace
{
    uint Record, Slot, Rect;
    float4 R0, R1;
    float2 TexelF;
    float Column, Volume, Footprint, TexelsPerMetre;
};

bool PlaceColumn(uint i, Particle p, out ColumnPlace c, out bool want)
{
    c = (ColumnPlace)0;
    want = false;
    if (StateOf(p.Info) != StateAttached || p.MeshId == 0u)
        return false;
    c.Slot = FindMeshRect(p.MeshId, c.Record, c.Rect);
    if (c.Slot == NoTexture)
        return false;
    if (c.Rect == 0u)
    {
        want = true;
        return false;
    }
    c.R0 = Rects[(c.Rect - 1u) * 2u];
    c.R1 = Rects[(c.Rect - 1u) * 2u + 1u];
    float2 uv;
    if (!ContactUV(c.Slot, p.Corner, UnpackBary(p.Bary), uint(c.R1.y + 0.5), uv))
        return false;
    c.TexelF = c.R0.xy + frac(uv) * c.R0.zw;
    float column = asfloat(Keys[i].x);
    c.Column = column > 1e-6 && isfinite(column) ? column : Gravity.w;
    c.Volume = max(p.Mass, 0.0) / max(TypeData(p.Info).A.x, 1.0);
    c.Footprint = sqrt(c.Volume / (Pi * c.Column));
    c.TexelsPerMetre = max(c.R1.x, 1.0);
    return true;
}

// the column's footprint over the texels (the liquid there is the column's own): a tent of its radius, at least half a texel
float FootprintRadius(ColumnPlace c) { return clamp(c.Footprint * c.TexelsPerMetre, 0.5, 8.0); }
// a tent over the texels whose centres the footprint covers (the texel it is in always): not past its radius (half a texel
// beyond it, it was over the start of its own strip: the trail lost a texel's row behind every column, dots and lanes, and
// the column took up the texel behind it every frame where its strip had laid a sliver). A footprint under half a texel
// is over its own texel only
float FootprintWeight(ColumnPlace c, int2 q)
{
    float d = length(float2(q) + 0.5 - c.TexelF);
    bool own = all(q == int2(c.TexelF));
    return own || d <= FootprintRadius(c) ? max(1.0 - d / (FootprintRadius(c) + 0.5), 1e-3) : 0.0;
}
uint FootprintFixed(ColumnPlace c, int2 q) { return uint(FootprintWeight(c, q) * 4096.0 + 0.5); }
bool InRect(ColumnPlace c, int2 q) { return q.x >= int(c.R0.x) && q.y >= int(c.R0.y) && q.x < int(c.R0.x + c.R0.z) && q.y < int(c.R0.y + c.R0.w); }
// a texel of the rectangle with a surface under it (the geometry map: a triangle drawn there). The rest of the rectangle,
// round its uv islands and between them, is no surface and holds no liquid: LiquidAtlasGutter fills it with its nearest
// surface texel's values for the shaders' filtering only (design section 49)
bool Surfaced(ColumnPlace c, int2 q) { return InRect(c, q) && GeomMap[uint2(q)] != 0u; }

// ---- 21a. the columns' footprints in the table first: a film under liquid is that liquid's (it merges with what flows over
// it); the columns over a texel share its film in proportion to their footprints' weights there (LiquidDeposit takes each
// one's share, LiquidDepositApply clears the film), so no film is counted twice

[numthreads(GROUP, 1, 1)]
void LiquidDepositWeights(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()) || AtlasParams.w < 0.5 || !(AtlasTime.x > 0.0))
        return;
    ColumnPlace c;
    bool want;
    if (!PlaceColumn(i, Particles[Src * Capacity() + i], c, want))
        return;
    int2 center = int2(c.TexelF);
    int reach = int(ceil(FootprintRadius(c) + 0.5));
    [loop]
    for (int dy = -reach; dy <= reach; dy++)
        [loop]
        for (int dx = -reach; dx <= reach; dx++)
        {
            int2 q = center + int2(dx, dy);
            uint w = FootprintFixed(c, q);
            if (w == 0u || !Surfaced(c, q))
                continue;
            uint slot = DepositSlot(uint(q.y) * AtlasWidth() + uint(q.x), true);
            if (slot != 0xFFFFFFFFu)
                Deposits.InterlockedAdd(slot * DepositStride + 16u, w);
        }
}

// a tangent vector (m) in the rectangle's texels, through the column's triangle (its positions this frame, its uv); false where
// the triangle is degenerate
bool TangentTexels(ColumnPlace c, uint corner, float3 v, out float2 texels)
{
    texels = float2(0.0, 0.0);
    Triangle tr;
    float2 ua, ub, ud;
    if (!LoadTriangle(c.Record, corner, tr) || !TriangleUVs(c.Slot, corner, uint(c.R1.y + 0.5), ua, ub, ud))
        return false;
    float3 e1 = tr.V1 - tr.V0, e2 = tr.V2 - tr.V0;
    float d11 = dot(e1, e1), d12 = dot(e1, e2), d22 = dot(e2, e2);
    float det = d11 * d22 - d12 * d12;
    if (!(det > 1e-12 * d11 * d22))
        return false;
    float b1 = dot(v, e1), b2 = dot(v, e2);
    float alpha = (b1 * d22 - b2 * d12) / det, beta = (b2 * d11 - b1 * d12) / det;
    texels = (alpha * (ub - ua) + beta * (ud - ua)) * c.R0.zw;
    return all(isfinite(texels));
}

// the part of [x - h, x + h] in [lo, hi], of 2h
float Covered(float x, float h, float lo, float hi) { return saturate((min(x + h, hi) - max(x - h, lo)) / (2.0 * h)); }

// ---- 21. what the attached particles leave on their surface this frame, and what they take up:
//   * the film under a column is the column's (its share where columns overlap, LiquidDepositWeights): taken into it;
//   * behind a receding contact line, the film it leaves over the strip its rear swept this frame (its open directions at
//     the back, across the motion; as long as the column moved): Landau-Levich-Derjaguin h = 1.34 l_c Ca^(2/3) (l_c =
//     sqrt(gamma / (rho g)), Ca = mu U / gamma), times cos(receding angle)^2 (a surface the liquid does not wet keeps almost
//     none), or a yield-stress liquid's residue tau_y / (rho g_t). The strip lies behind the footprint, where the column no
//     longer is: the film there is what stays (strip after strip, h over the way; laid over the footprint it was taken up
//     again the next frame and stacked up where it stayed, millimetres where columns crossed: design section 32);
//   * on a porous material, what it soaks up: Lucas-Washburn V = S sqrt(t) per area, from what it already holds, up to its
//     capacity, over the footprint.
// The particle gains and loses that volume (its mass); a particle almost gone leaves the rest as film over its footprint and dies.

[numthreads(GROUP, 1, 1)]
void LiquidDeposit(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()) || AtlasParams.w < 0.5 || !(AtlasTime.x > 0.0))
        return;
    uint at = Src * Capacity() + i;
    Particle p = Particles[at];
    ColumnPlace c;
    bool want;
    if (!PlaceColumn(i, p, c, want))
    {
        if (StateOf(p.Info) == StateAttached && p.MeshId != 0u)
            Counters.InterlockedAdd(CDepositUnplaced, 1u);
        if (want)
        {
            // no rectangle yet (a room mesh the liquid reached): asked for, made by the CPU in a few frames
            uint n;
            Requests.InterlockedAdd(0u, 1u, n);
            if (n < 63u)
                Requests.Store(4u + n * 4u, p.MeshId);
        }
        return;
    }
    LiquidType type = TypeData(p.Info);
    uint profile = ProfileOf(p.Info);
    float4 w = Wetting[min(profile, MaxProfiles - 1u)];
    float dt = AtlasTime.x;
    float rho = max(type.A.x, 1.0);
    float texelArea = 1.0 / (c.TexelsPerMetre * c.TexelsPerMetre);
    int2 center = int2(c.TexelF);
    int reach = int(ceil(FootprintRadius(c) + 0.5));
    // the film under its footprint: its share of it
    float taken = 0.0;
    [loop]
    for (int ty = -reach; ty <= reach; ty++)
        [loop]
        for (int tx = -reach; tx <= reach; tx++)
        {
            int2 q = center + int2(tx, ty);
            uint wq = FootprintFixed(c, q);
            if (wq == 0u || !Surfaced(c, q))
                continue;
            uint slot = DepositSlot(uint(q.y) * AtlasWidth() + uint(q.x), false);
            uint sum = slot != 0xFFFFFFFFu ? Deposits.Load(slot * DepositStride + 16u) : 0u;
            if (sum == 0u)
                continue;
            float4 a = AtlasLoad(uint2(q));
            taken += (a.r + a.g) * 1e-6 * texelArea * float(wq) / float(sum);
        }
    float volume = c.Volume + taken;
    // the film behind a sliding drop
    float3 n = UnpackNormal(p.Normal);
    float3 relative = p.V - p.SurfaceV;
    float speed = length(relative - n * dot(relative, n));
    float gamma = max(type.A.z, 1e-4);
    float capillaryLength = sqrt(gamma / (rho * 9.81));
    float ca = type.B.x * speed / gamma;
    float wets = saturate(w.y);
    float column = c.Column;
    // no more than a twentieth of the column's own height (the layer's H, Keys from the last substep): past Ca ~ 0.1 the
    // Landau-Levich film grows to the drop's own size, and the drop is then a smear of itself (still the particles' to
    // show), not a residue for the atlas (a shear-thinned gel sliding off its impact left 70 % of itself as film a frame)
    float filmThickness = min(min(1.34 * capillaryLength * pow(max(ca, 0.0), 2.0 / 3.0) * wets * wets, 1e-4), 0.05 * column); // m
    // a liquid with a yield stress leaves what gravity cannot shear behind it: draining down a surface, a Bingham layer thins to
    // tau_y / (rho g_t) and stays (Balmforth & Craster 1999), 0.4 mm of a 3.9 Pa gel on a vertical surface. Where that is
    // more than the column itself, gravity does not move it (its motion is an impact's or the surface's), and only the
    // Landau-Levich film is left
    // (design section 70) what holds the layer is its yield stress and, a gel's, its network's breaking stress (section 67: the
    // column runs as a Bingham film with both): a column the gravity does not shear past them is held, and leaves no residue
    // (with the yield stress alone, a coagulum's held columns left 0.39 mm behind them wherever they moved, and 2 mL on a belly
    // was 1.3 mL of film in 3 s). A network that never breaks holds any column
    float3 gt = Gravity.xyz - n * dot(Gravity.xyz, n);
    float holds = type.E.x + (type.E.y > 0.0 ? (type.E.w > 0.0 ? type.E.w : 1e9) : 0.0);
    float residue = holds / (rho * max(length(gt), 1e-3));
    if (residue < column)
        filmThickness = max(filmThickness, residue);
    // left only where the contact line recedes: the open directions of the column's footprint at its back (the layer's 16,
    // Keys.z), projected across the motion. Inside the layer there is no contact line and nothing is left (the liquid over
    // it is the layer itself); at the front it advances over the dry surface. A lone drop's back: its width, 2 x its radius
    uint open = Keys[i].z >> 16;
    float3 t1, t2;
    TangentBasis(n, t1, t2);
    float3 along = speed > 1e-6 ? (relative - n * dot(relative, n)) / speed : float3(0.0, 0.0, 0.0);
    // It recedes where its footprint is open straight behind it: an open direction within 30 degrees of its back (the top of
    // a draining layer, a lone drop's back; not an advancing front, nor a rivulet's side with its liquid upstream behind it).
    // Its strip then is as wide as its footprint: its share of the receding line, which runs on unbroken from column to
    // column (as wide as its open directions at the back, 1 - 4 of 16 at a layer's edge, the strips left dry lanes between
    // them and the trail came out in stripes along the flow: design section 36)
    bool recedes = false;
    [unroll]
    for (uint b = 0u; b < LayerBins; b++)
    {
        float a = (float(b) + 0.5) * (2.0 * Pi / float(LayerBins));
        recedes = recedes || (((open >> b) & 1u) != 0u && dot(cos(a) * t1 + sin(a) * t2, along) < -0.866);
    }
    float footprint = sqrt(volume / (Pi * column));
    float rear = recedes ? 2.0 * footprint : 0.0;
    float swept = speed * dt;
    float trail = filmThickness * rear * swept; // m3
    // its footprint's texels with a surface under them: what soaks into the material and the last of a column gone go there;
    // over none (a column at an island's edge, its footprint in the gutter) nothing soaks in and nothing is left
    float footWeights = 0.0;
    [loop]
    for (int wy = -reach; wy <= reach; wy++)
        [loop]
        for (int wx = -reach; wx <= reach; wx++)
            footWeights += Surfaced(c, center + int2(wx, wy)) ? FootprintWeight(c, center + int2(wx, wy)) : 0.0;
    // soaked up by a porous material
    float capacity = max(w.z, 0.0) * 1e-3;  // L/m2 -> m of liquid
    float sorptivity = max(w.w, 0.0) * 1e-3 * SorptivityScale(TypeOf(p.Info)); // mm/sqrt(s) -> m/sqrt(s), this liquid's
    float absorbed = 0.0;
    if (capacity > 0.0 && sorptivity > 0.0 && footWeights > 0.0)
    {
        float held = AtlasLoad(uint2(c.TexelF)).b * capacity;
        float tEquivalent = (held / sorptivity) * (held / sorptivity);
        float perArea = sorptivity * (sqrt(tEquivalent + dt) - sqrt(tEquivalent));
        perArea = clamp(perArea, 0.0, max(capacity - held, 0.0));
        absorbed = perArea * Pi * 0.25 * Gravity.w * Gravity.w;
    }
    if (trail + absorbed > volume && trail + absorbed > 0.0)
    {
        float scale = volume / (trail + absorbed);
        trail *= scale;
        absorbed *= scale;
    }
    Counters.InterlockedAdd(CDepositColumns, 1u);
    Counters.InterlockedAdd(CDepositRecedes, recedes && swept > 0.0 ? 1u : 0u);
    Counters.InterlockedAdd(CDepositResidue, residue < column ? 1u : 0u);
    Counters.InterlockedAdd(CDepositHeightUm, uint(min(column * 1e6 + 0.5, 1e6)));
    Counters.InterlockedAdd(CDepositSpeedMm, uint(min(speed * 1e3 + 0.5, 1e5)));
    Counters.InterlockedAdd(CDepositTrailNl, uint(min(trail * 1e12 + 0.5, 4.0e9)));
    bool turbid = type.D.w > 0.5;
    // the trail over the strip its rear swept: behind the footprint, from its edge back the way it moved, as wide as its open
    // back; each texel's share by how much of it the strip covers (a texel's half width each way), so strip after strip
    // tiles the way at the film's thickness. Only where the strip is dry: where another column is over it the surface is
    // still under liquid (the line has not uncovered it), and that part stays in the column
    float2 alongTexels, acrossTexels;
    float3 across = cross(n, along);
    bool strip = trail > 0.0 && rear > 0.0 && swept > 0.0 && TangentTexels(c, p.Corner, along, alongTexels) &&
                 TangentTexels(c, p.Corner, across, acrossTexels);
    float2x2 toStrip = float2x2(1.0, 0.0, 0.0, 1.0);
    if (strip)
    {
        // texel offsets -> (along, across) metres: the inverse of [alongTexels acrossTexels]
        float det = alongTexels.x * acrossTexels.y - alongTexels.y * acrossTexels.x;
        strip = abs(det) > 1e-6;
        toStrip = float2x2(acrossTexels.y, -acrossTexels.x, -alongTexels.y, alongTexels.x) / (strip ? det : 1.0);
    }
    float half = 0.5 / c.TexelsPerMetre;
    float back0 = -(footprint + swept), back1 = -footprint, side = 0.5 * rear;
    float stripWeights = 0.0, dryWeights = 0.0;
    int2 lo = center, hi = center;
    if (strip)
    {
        // the strip's box in texels (at most 12 texels from the column each way)
        float2 corners[4] = { alongTexels * back0 - acrossTexels * side, alongTexels * back0 + acrossTexels * side,
                              alongTexels * back1 - acrossTexels * side, alongTexels * back1 + acrossTexels * side };
        float2 mn = corners[0], mx = corners[0];
        [unroll]
        for (uint k = 1u; k < 4u; k++)
        {
            mn = min(mn, corners[k]);
            mx = max(mx, corners[k]);
        }
        lo = int2(floor(c.TexelF + max(mn, -12.0) - 1.0));
        hi = int2(floor(c.TexelF + min(mx, 12.0) + 1.0));
        [loop]
        for (int sy = lo.y; sy <= hi.y; sy++)
            [loop]
            for (int sx = lo.x; sx <= hi.x; sx++)
            {
                int2 q = int2(sx, sy);
                float2 s = mul(toStrip, float2(q) + 0.5 - c.TexelF);
                float wq = Covered(s.x, half, back0, back1) * Covered(s.y, half, -side, side);
                if (!(wq > 0.0))
                    continue;
                stripWeights += wq; // the strip's whole area, a surface under it or not
                if (!Surfaced(c, q))
                    continue;
                uint slot = DepositSlot(uint(q.y) * AtlasWidth() + uint(q.x), false);
                if (slot == 0xFFFFFFFFu || Deposits.Load(slot * DepositStride + 16u) == 0u)
                    dryWeights += wq;
            }
        strip = stripWeights > 1e-6 && dryWeights > 0.0;
    }
    // what it leaves there, at the film's thickness over the strip's dry surface texels (no strip to put it in: a degenerate
    // triangle, a seam, all of it under liquid, outside the rectangle or over no surface: it keeps that part)
    float left = strip ? trail * dryWeights / stripWeights : 0.0;
    if (strip)
    {
        [loop]
        for (int sy = lo.y; sy <= hi.y; sy++)
            [loop]
            for (int sx = lo.x; sx <= hi.x; sx++)
            {
                int2 q = int2(sx, sy);
                if (!Surfaced(c, q))
                    continue;
                float2 s = mul(toStrip, float2(q) + 0.5 - c.TexelF);
                float wq = Covered(s.x, half, back0, back1) * Covered(s.y, half, -side, side) / stripWeights;
                if (!(wq > 0.0))
                    continue;
                uint texel = uint(q.y) * AtlasWidth() + uint(q.x);
                uint slot = DepositSlot(texel, false);
                if (slot != 0xFFFFFFFFu && Deposits.Load(slot * DepositStride + 16u) != 0u)
                    continue;
                uint fixedFilm = uint(min(trail * wq / texelArea * 1e6 * 256.0, 4.0e9));
                DepositAdd(texel, turbid ? 0u : fixedFilm, turbid ? fixedFilm : 0u, 0u, TypeOf(p.Info));
            }
    }
    // what is left of it; a column almost gone leaves that last of it as film over its footprint and dies
    float remaining = max(volume - absorbed - left, 0.0);
    bool gone = remaining * rho < 0.05 * type.A.y && footWeights > 0.0;
    float last = gone ? remaining : 0.0;
    // the footprint: what it soaks into the material, the last of a column gone
    if (absorbed > 0.0 || last > 0.0)
    {
        [loop]
        for (int fy2 = -reach; fy2 <= reach; fy2++)
            [loop]
            for (int fx2 = -reach; fx2 <= reach; fx2++)
            {
                int2 q = center + int2(fx2, fy2);
                float wq = FootprintWeight(c, q) / footWeights;
                if (!(wq > 0.0) || !Surfaced(c, q))
                    continue;
                uint fixedFilm = uint(min(last * wq / texelArea * 1e6 * 256.0, 4.0e9));
                uint soak = capacity > 0.0 ? uint(min(absorbed * wq / (texelArea * capacity) * 65536.0, 4.0e9)) : 0u;
                DepositAdd(uint(q.y) * AtlasWidth() + uint(q.x), turbid ? 0u : fixedFilm, turbid ? fixedFilm : 0u, soak, TypeOf(p.Info));
            }
    }
    p.Mass = gone ? 0.0 : remaining * rho;
    if (left > 0.0)
    {
        Counters.InterlockedAdd(CTrailColumns, 1u);
        Counters.InterlockedAdd(CTrailNl, uint(min(left * 1e12 + 0.5, 4.0e9)));
    }
    if (gone)
    {
        p.Info = WithState(p.Info, StateDead); // not counted as died: its liquid is the film now
        Counters.InterlockedAdd(CFilmGone, 1u);
    }
    Particles[at] = p;
}

// ---- 21b. a stream thinner than the coarse layer's spacing flies in the fine layer (the host puts its emitter there: a
// 2 mm jet of 10 mL/s at 3 m/s was a file of 5 mm balls 37.5 mm apart); once its liquid lands it is a layer on a surface,
// which the coarse layer holds as it holds any. A liquid that does not ask for the fine layer itself (Types C.x) goes there
// when it lands: through the drops' queue (LiquidSpawn takes it in at the coarse layer's next frame) as an attached column,
// and the coarse layer's coalescence takes it into its columns (momentum kept). Dispatched for the fine layer only

[numthreads(GROUP, 1, 1)]
void LiquidHandover(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()))
        return;
    uint at = Src * Capacity() + i;
    Particle p = Particles[at];
    if (StateOf(p.Info) != StateAttached || TypeData(p.Info).C.x > 0.5)
        return;
    uint k;
    FilmTiles.InterlockedAdd(FilmSpawnAt, 1u, k);
    if (k >= FilmMaxSpawns)
        return; // the queue is full: it stays in the fine layer this frame
    Particle q = p;
    q.Info = p.Info & ~0x4000u; // to the coarse layer
    SpawnStore(k, q);
    p.Info = WithState(p.Info, StateDead);
    Particles[at] = p;
    Counters.InterlockedAdd(CHandedOver, 1u);
}

// ---- 22. the deposits into the atlas (each touched texel once): the film under the columns cleared first (theirs now), then
// what they left

[numthreads(GROUP, 1, 1)]
void LiquidDepositApply(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= DepositSize)
        return;
    uint4 e = Deposits.Load4(id.x * DepositStride);
    if (e.x == 0u)
        return;
    uint texel = e.x - 1u;
    uint width = AtlasWidth();
    if (width == 0u || texel >= width * AtlasHeight())
        return;
    uint2 t = uint2(texel % width, texel / width);
    float4 a = AtlasLoad(t);
    uint2 types = TypesLoad(t);
    if (Deposits.Load(id.x * DepositStride + 16u) != 0u)
    {
        a.rg = float2(0.0, 0.0); // the columns over it took it up: theirs now
        types = uint2(0u, 0u);
    }
    float clear = float(e.y) / 256.0, turbid = float(e.z) / 256.0;
    types.x = FilmType(types.x, a.r, clear, Deposits.Load(id.x * DepositStride + 20u) & 15u);
    types.y = FilmType(types.y, a.g, turbid, Deposits.Load(id.x * DepositStride + 24u) & 15u);
    a.r += clear;
    a.g += turbid;
    a.b += float(e.w) / 65536.0;
    AtlasStore(t, a, 1u);
    TypesStore(t, types);
    uint lain = Deposits.Load(id.x * DepositStride + 28u);
    if (lain != 0u)
    {
        float4 c = AtlasTypes[t];
        c.b = float(min(lain, 255u)) / 255.0;
        c.a = 1.0;
        AtlasTypes[t] = c;
    }
}

// ---- 23. liquid put straight onto a surface (LiquidApi.DepositSurface): one request, its texels (the step constants carry it:
// x0, y0, width, height in texels, then the clear and turbid films in micrometres)

[numthreads(8, 8, 1)]
void LiquidSurfaceDeposit(uint3 id : SV_DispatchThreadID)
{
    uint x0 = SubstepIndex, y0 = EmitTotal, width = EmitterCount, height = Src;
    if (id.x >= width || id.y >= height)
        return;
    uint2 t = uint2(x0 + id.x, y0 + id.y);
    if (t.x >= AtlasWidth() || t.y >= AtlasHeight() || GeomMap[t] == 0u)
        return; // no surface there (design section 49)
    float4 a = AtlasLoad(t);
    uint2 types = TypesLoad(t);
    float clear = max(asfloat(Parity), 0.0), turbid = max(asfloat(LastSubstep), 0.0);
    // (2026-12-14) a kept dry trace written back (Seed all ones): the turbid value is residue, nothing else changes. No
    // less than that, not added: written twice (the bridge restarts twice on the way into an H scene) it is the same
    if (Seed == 0xFFFFFFFFu)
    {
        a.a = max(a.a, turbid);
        AtlasStore(t, a, Pcg(x0 ^ (y0 << 16)) | 8u);
        return;
    }
    // the films' liquids (+ 1) in the last two words (Seed, Verify): 0 unknown
    types.x = Seed != 0u ? FilmType(types.x, a.r, clear, Seed - 1u) : types.x;
    types.y = Verify != 0u ? FilmType(types.y, a.g, turbid, Verify - 1u) : types.y;
    a.r += clear;
    a.g += turbid;
    AtlasStore(t, a, Pcg(x0 ^ (y0 << 16)) | 8u);
    TypesStore(t, types);
}

// ---- 24. the films and the soaked materials over time (every few frames, AtlasTime.y the time since): a porous material
// soaks the film up (Lucas-Washburn), films evaporate (a turbid one leaves a residue), what was soaked up dries

[numthreads(8, 8, 1)]
void LiquidAtlasUpdate(uint3 id : SV_DispatchThreadID)
{
    uint width = AtlasWidth(), height = AtlasHeight();
    if (id.x >= width || id.y >= height || !(AtlasTime.y > 0.0))
        return;
    uint rect = TileMap[(id.y / 16u) * (width / 16u) + id.x / 16u];
    if (rect == 0u || rect > uint(AtlasParams.w) || GeomMap[id.xy] == 0u)
        return; // (no surface there: the gutter's values are copies for the shaders, not liquid: design section 49)
    float4 r1 = Rects[(rect - 1u) * 2u + 1u];
    uint profile = min(uint(r1.z + 0.5), MaxProfiles - 1u);
    float4 w = Wetting[profile], more = WettingMore[profile];
    // the network's liquid reported lying here: unreported for 8 s, gone (a step of 1/255 at random for the part of one)
    {
        float4 lain = AtlasTypes[id.xy];
        if (lain.a > 0.0 || lain.b > 0.0)
        {
            float steps = AtlasTime.y * 255.0 / 8.0;
            float chance = float(Pcg(id.x + id.y * width + asuint(AtlasTime.x) * 7919u) & 0xFFFFu) / 65536.0;
            float fresh = max(round(lain.a * 255.0) - floor(steps) - (frac(steps) > chance ? 1.0 : 0.0), 0.0);
            lain.a = fresh / 255.0;
            if (fresh <= 0.0)
                lain.b = 0.0;
            AtlasTypes[id.xy] = lain;
        }
    }
    float4 a = AtlasLoad(id.xy);
    float area = 1.0 / max(r1.x * r1.x, 1e-6); // a texel's area on the surface, m2 (as the deposits count it)
    uint salt = id.y * width + id.x;
    if (a.r <= 0.0 && a.g <= 0.0 && a.b <= 0.0)
    {
        LedgerAdd(CResidueNl, a.a * 1e-6 * area, salt); // dry: nothing to do (the residue stays)
        return;
    }
    float dt = AtlasTime.y;
    float capacity = max(w.z, 0.0) * 1000.0;  // L/m2 -> micrometres of liquid
    float water = max(w.w, 0.0) * 1000.0; // mm/sqrt(s) -> um/sqrt(s): water's
    float film = a.r + a.g;
    // each film's own liquid's (design section 58; the texel's liquids, else water's and the turbid liquid let out last):
    // the volume grows as S sqrt(t), the two films together by their mean square S, each its share of it
    uint2 kinds = TypesLoad(id.xy);
    float sClear = water * SorptivityScale(kinds.x != 0u ? kinds.x - 1u : 0u);
    float sTurbid = water * SorptivityScale(kinds.y != 0u ? kinds.y - 1u : uint(AtlasMore.y + 0.5));
    float square = film > 0.0 ? (a.r * sClear * sClear + a.g * sTurbid * sTurbid) / film : 0.0;
    float sorptivity = sqrt(square);
    if (capacity > 0.0 && sorptivity > 0.0 && film > 0.0)
    {
        float held = a.b * capacity;
        float tEquivalent = (held / sorptivity) * (held / sorptivity);
        float soaked = sorptivity * (sqrt(tEquivalent + dt) - sqrt(tEquivalent));
        soaked = clamp(soaked, 0.0, min(max(capacity - held, 0.0), film));
        float fromTurbid = soaked * a.g * sTurbid * sTurbid / max(film * square, 1e-12);
        a.r -= soaked - fromTurbid;
        a.g -= fromTurbid;
        // the material takes the liquid in, its solids with it: they are dissolved (semen's proteins and sugars; its cells
        // 0.15 % of it), not grains a fabric filters out. (Until 2026-12-14 all of them stayed on the surface as residue:
        // with the films' own that was a white crust of 100 - 225 um on her belt and top, renders 20261214_100854:
        // what the cloth takes in goes into the cloth.) What dries inside the fabric has no channel of its own yet: the
        // stain it leaves in the cloth is not drawn
        a.b += soaked / capacity;
    }
    float clearGone = min(a.r, AtlasTime.z * dt);
    float turbidGone = min(a.g, AtlasTime.w * dt);
    a.r -= clearGone;
    a.g -= turbidGone;
    a.a += turbidGone * AtlasMore.x; // what does not evaporate stays: the liquid's solids (film + residue lose the evaporation)
    // the clear film's too, its own liquid's (2026-12-14: water marks by what is dissolved in the water, not pure
    // water's none): tap water's 4.5e-5, sea water's 0.016, urine's 0.006 ... (the rule packs). Water where the texel names none
    a.a += clearGone * Types[min(kinds.x != 0u ? kinds.x - 1u : 0u, MaxTypes - 1u)].A.w;
    float dried = 0.0;
    if (capacity > 0.0)
    {
        float before = a.b;
        a.b = max(a.b - more.x * dt / capacity, 0.0);
        dried = (before - a.b) * capacity;
    }
    AtlasStore(id.xy, a, 3u);
    // a film gone (soaked in, evaporated) has no liquid any more
    if (a.r <= 0.0 || a.g <= 0.0)
    {
        uint2 types = TypesLoad(id.xy);
        TypesStore(id.xy, uint2(a.r > 0.0 ? types.x : 0u, a.g > 0.0 ? types.y : 0u));
    }
    // the volume ledger (design section 41): what is here now, what evaporated (micrometres over the texel)
    LedgerAdd(CFilmNl, (a.r + a.g) * 1e-6 * area, salt);
    LedgerAdd(CSoakedNl, a.b * capacity * 1e-6 * area, salt);
    LedgerAdd(CResidueNl, a.a * 1e-6 * area, salt);
    LedgerAdd(CEvaporatedNl, (clearGone + turbidGone * (1.0 - AtlasMore.x) + dried) * 1e-6 * area, salt);
    // P1b: a tile with film (it flows this update, and keeps the atlas running without particles: LiquidTileList)
    // (2026-12-14) or with a material damp enough to wick on (LiquidFilmSeams)
    if (FilmParams.w > 0.0 && (a.r + a.g > FilmParams.w || a.b > 0.05))
        FilmTiles.Store(FilmWetAt + ((id.y / 16u) * (width / 16u) + id.x / 16u) * 4u, 1u);
}

// ---- 25. the atlas cleared (a new atlas, a new packing)

[numthreads(8, 8, 1)]
void LiquidAtlasClear(uint3 id : SV_DispatchThreadID)
{
    if (id.x < AtlasWidth() && id.y < AtlasHeight())
    {
        Atlas[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
        AtlasTypes[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
    }
}

// ---- 25b. the gutter (design section 49): a rectangle's texels with no surface under them (round its uv islands, between
// them) take the values of the nearest texel of the same rectangle with one, two texels out at most; further out none. Only
// for the shaders that filter the atlas: bilinear, an island's edge texel was blended with "dry" from outside the island, a
// dry line along every uv seam (the neck's). No liquid is there: the deposits, the update with its ledger and the film flow
// skip these texels. After every write of the atlas in a frame
[numthreads(8, 8, 1)]
void LiquidAtlasGutter(uint3 id : SV_DispatchThreadID)
{
    uint width = AtlasWidth(), height = AtlasHeight();
    if (id.x >= width || id.y >= height || GeomMap[id.xy] != 0u)
        return;
    uint tiles = width / 16u;
    uint rect = TileMap[(id.y / 16u) * tiles + id.x / 16u];
    if (rect == 0u || rect > uint(AtlasParams.w))
        return;
    int2 best = int2(-1, -1);
    int bestD = 9;
    [unroll]
    for (int dy = -2; dy <= 2; dy++)
        [unroll]
        for (int dx = -2; dx <= 2; dx++)
        {
            int2 q = int2(id.xy) + int2(dx, dy);
            int d = dx * dx + dy * dy;
            if (d >= bestD || q.x < 0 || q.y < 0 || q.x >= int(width) || q.y >= int(height))
                continue;
            if (TileMap[(uint(q.y) / 16u) * tiles + uint(q.x) / 16u] != rect || GeomMap[uint2(q)] == 0u)
                continue;
            bestD = d;
            best = q;
        }
    if (best.x >= 0)
    {
        Atlas[id.xy] = Atlas[uint2(best)]; // as stored (the same encoding)
        AtlasTypes[id.xy] = AtlasTypes[uint2(best)];
    }
    else if (any(Atlas[id.xy] != float4(0.0, 0.0, 0.0, 0.0)))
    {
        Atlas[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
        AtlasTypes[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
    }
}

// ==== P1b: the geometry map and the film flow (docs/liquid, the design, section 12b)

// ---- 26. the geometry map: a mesh's triangles drawn into its rectangle by their texture coordinates (the hardware
// rasterizer; each texel: the triangle it lies in and where). Every triangle is moved by the integer part of its own
// smallest coordinates, so a texel is where frac(uv) puts it (P1's addressing); what falls outside is clipped to the
// rectangle (the scissor). Step constants: SubstepIndex the mesh's slot, EmitTotal its uv set, EmitterCount / Src the
// rectangle's x0 / y0, Parity / LastSubstep its width / height (texels). Drawn as triangles x 3 vertices, no index buffer.

struct GeomVertex
{
    float4 Position : SV_Position;
    noperspective float2 Bary : TEXCOORD0;
    nointerpolation uint Triangle : TEXCOORD1;
};

GeomVertex LiquidGeomVS(uint vertex : SV_VertexID)
{
    GeomVertex o;
    o.Position = float4(-2.0, -2.0, 0.0, 1.0); // a triangle that cannot be read: all three corners off the target
    uint tri = vertex / 3u, k = vertex % 3u;
    o.Triangle = tri;
    o.Bary = k == 1u ? float2(1.0, 0.0) : (k == 2u ? float2(0.0, 1.0) : float2(0.0, 0.0));
    float2 a, b, d;
    if (tri >= 0xFFFFEu || !TriangleUVs(SubstepIndex, tri * 3u, EmitTotal, a, b, d))
        return o;
    float2 base = floor(min(a, min(b, d)));
    float2 uv = (k == 0u ? a : (k == 1u ? b : d)) - base;
    float2 texel = float2(float(EmitterCount), float(Src)) + uv * float2(float(Parity), float(LastSubstep));
    float2 ndc = texel / max(AtlasParams.xy, 1.0) * 2.0 - 1.0;
    o.Position = float4(ndc.x, -ndc.y, 0.0, 1.0);
    return o;
}

uint LiquidGeomPS(GeomVertex v) : SV_Target
{
    uint2 b = uint2(round(saturate(v.Bary) * 63.0));
    return ((v.Triangle + 1u) << 12) | (b.x << 6) | b.y;
}

// ---- the film flow's helpers

uint FilmTilesX() { return AtlasWidth() / 16u; }
uint FilmTileCount() { return FilmTilesX() * (AtlasHeight() / 16u); }

// a texel's place in the film's work buffer (NoTexture: its tile does not flow this update)
uint FilmIndex(int2 t)
{
    if (t.x < 0 || t.y < 0 || uint(t.x) >= AtlasWidth() || uint(t.y) >= AtlasHeight())
        return NoTexture;
    uint tile = (uint(t.y) / 16u) * FilmTilesX() + uint(t.x) / 16u;
    uint slot = FilmTiles.Load(FilmSlotAt + tile * 4u);
    return slot == NoTexture ? NoTexture : slot * FilmTexels + (uint(t.y) % 16u) * 16u + uint(t.x) % 16u;
}

// the group's tile (the active list) and this thread's texel in it
int2 FilmTexel(uint group, uint thread, out uint index, out uint tile)
{
    tile = FilmTiles.Load(FilmListAt + group * 4u);
    index = group * FilmTexels + thread;
    return int2((tile % FilmTilesX()) * 16u + thread % 16u, (tile / FilmTilesX()) * 16u + thread / 16u);
}

// mask bits: 1 a surface here, 2 +x neighbour, 4 -x, 8 +y, 16 -y (the same rectangle, a surface, its tile flowing)
static const int2 FilmSteps[4] = {int2(1, 0), int2(-1, 0), int2(0, 1), int2(0, -1)};

uint FilmMask(uint index) { return asuint(Film[index * 3u + 2u].w); }
float2 FilmPair(uint index, uint side) { float4 s = Film[index * 3u]; return side == 0u ? s.xy : s.zw; }

// the texel's rectangle: (x0, y0, w, h); (texels per metre, uv set, profile, mesh id bits)
bool FilmRect(uint tile, out float4 r0, out float4 r1)
{
    uint rect = TileMap[tile];
    r0 = float4(0.0, 0.0, 0.0, 0.0);
    r1 = r0;
    if (rect == 0u || rect > uint(AtlasParams.w))
        return false;
    r0 = Rects[(rect - 1u) * 2u];
    r1 = Rects[(rect - 1u) * 2u + 1u];
    return true;
}

// the surface's wetting: cos of the equilibrium angle (the mean of advancing and receding), tan of its side, and the
// hysteresis cos(receding) - cos(advancing)
void FilmWetting(float4 r1, out float cosE, out float tanHalf, out float hysteresis)
{
    float4 w = Wetting[min(uint(r1.z + 0.5), MaxProfiles - 1u)];
    cosE = clamp(0.5 * (w.x + w.y), -0.999, 1.0);
    tanHalf = sqrt(max(1.0 - cosE, 0.0) / (1.0 + cosE));
    hysteresis = max(w.y - w.x, 0.0);
}

// the precursor film h* (m): the disjoining pressure's length scale. Set so that the film's most unstable wavelength is
// about four texels for a 20 um film (the real precursor is nanometres: the atlas could not show the drops it makes), and
// never above 1 um
float FilmPrecursor(float s, float cosE)
{
    float k = Pi / (2.0 * s);
    float href = 20e-6;
    return clamp(k * k * href * href * href / (2.0 * max(1.0 - cosE, 1e-3)), 1e-10, 1e-6);
}

// Schwartz & Eley 1998 (n = 3, m = 2): zero at h*, wetting energy gamma (1 - cos theta_e) between h* and a thick film
float FilmDisjoining(float h, float cosE, float hStar, float gamma)
{
    if (1.0 - cosE < 1e-3)
        return 0.0; // wets completely: the film never beads
    float b = 2.0 * gamma * (1.0 - cosE) / hStar;
    float r = hStar / max(h, hStar);
    return b * (r * r * r - r * r);
}

// a film's yield stress (Pa): its channels' liquids', by volume (clear: water's, type 0; turbid: the turbid type's)
float FilmYield(float2 film)
{
    float h = film.x + film.y;
    return h > 0.0 ? (film.x * Types[0].E.x + film.y * Types[min(uint(AtlasMore.y), MaxTypes - 1u)].E.x) / h : 0.0;
}

float FilmViscosity(float2 film)
{
    float h = film.x + film.y;
    return h > 0.0 ? (film.x * FilmFluid.x + film.y * FilmFluid.y) / h : FilmFluid.x;
}

// the thickest a film gets on this surface (m): a puddle's height 2 l_c sin(theta_e / 2) (Young-Laplace; l_c = sqrt(gamma /
// (rho g)) the capillary length; at least 0.3 mm, for a surface the liquid wets completely), or what the atlas can hold (8 bits:
// about 1 mm). More is a drop: LiquidFilmDrops makes it a particle
float FilmFull(float4 r1)
{
    float cosE, tanHalf, hysteresis;
    FilmWetting(r1, cosE, tanHalf, hysteresis);
    float capillary = sqrt(FilmFluid.w / (FilmFluid.z * max(length(Gravity.xyz), 1e-3)));
    float puddle = max(2.0 * capillary * sqrt(max(0.5 * (1.0 - cosE), 0.0)), 3e-4);
    return min(puddle, (AtlasParams.z > 0.5 ? 800.0 : 48000.0) * 1e-6);
}

// a drop's volume (m3): a particle's of the layer it goes to (a turbid film's: the turbid liquid's layer, AtlasMore.z; a
// clear one's: water's, this coarse layer's rho d^3 / rho)
float FilmDropVolume(bool turbid) { return turbid && AtlasMore.z > 0.0 ? AtlasMore.z : Types[0].A.y / max(Types[0].A.x, 1.0); }

// the disc a drop gathers its volume from (texels): room for two particles' volume in film this full
int FilmDropRadius(float full, float s, bool turbid)
{
    return clamp(int(ceil(sqrt(2.0 * FilmDropVolume(turbid) / (Pi * full * s * s)))), 1, 8);
}

// ---- 27. the flowing tiles: wet flags cleared (before LiquidAtlasUpdate sets them)

[numthreads(GROUP, 1, 1)]
void LiquidTileWetClear(uint3 id : SV_DispatchThreadID)
{
    if (id.x == 0u)
        FilmTiles.Store(0u, 0u);
    if (id.x < FilmTileCount())
        FilmTiles.Store(FilmWetAt + id.x * 4u, 0u);
}

// ---- 28. the flowing tiles: the wet ones and their four neighbours, in a list (up to FilmParams.z of them)

[numthreads(GROUP, 1, 1)]
void LiquidTileList(uint3 id : SV_DispatchThreadID)
{
    uint tile = id.x;
    if (tile >= FilmTileCount())
        return;
    uint slot = NoTexture;
    if (TileMap[tile] != 0u)
    {
        uint tx = tile % FilmTilesX(), ty = tile / FilmTilesX(), tilesY = AtlasHeight() / 16u;
        bool wet = FilmTiles.Load(FilmWetAt + tile * 4u) != 0u;
        wet = wet || (tx > 0u && FilmTiles.Load(FilmWetAt + (tile - 1u) * 4u) != 0u);
        wet = wet || (tx + 1u < FilmTilesX() && FilmTiles.Load(FilmWetAt + (tile + 1u) * 4u) != 0u);
        wet = wet || (ty > 0u && FilmTiles.Load(FilmWetAt + (tile - FilmTilesX()) * 4u) != 0u);
        wet = wet || (ty + 1u < tilesY && FilmTiles.Load(FilmWetAt + (tile + FilmTilesX()) * 4u) != 0u);
        if (wet)
        {
            uint n;
            FilmTiles.InterlockedAdd(0u, 1u, n);
            if (n < uint(FilmParams.z))
            {
                FilmTiles.Store(FilmListAt + n * 4u, tile);
                slot = n;
            }
        }
    }
    FilmTiles.Store(FilmSlotAt + tile * 4u, slot);
}

// ---- 29. the indirect dispatch: one group per flowing tile

[numthreads(1, 1, 1)]
void LiquidFilmArgs(uint3 id : SV_DispatchThreadID)
{
    FilmTiles.Store3(4u, uint3(min(FilmTiles.Load(0u), uint(FilmParams.z)), 1u, 1u));
}

// ---- 30. the films into the work buffer (decoded to floats), with each texel's surface: gravity along the texel axes,
// from the geometry map's triangle (this frame's pose) and its texture coordinates

[numthreads(256, 1, 1)]
void LiquidFilmLoad(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    uint geom = GeomMap[uint2(t)];
    // no surface there: no film (the gutter's values are copies for the shaders: design section 49)
    float4 a = geom != 0u ? AtlasLoad(uint2(t)) : float4(0.0, 0.0, 0.0, 0.0);
    Film[index * 3u] = float4(a.r, a.g, a.r, a.g);
    Film[index * 3u + 1u] = float4(0.0, 0.0, 0.0, 0.0);
    float2 g = float2(0.0, 0.0);
    uint mask = 0u;
    float4 r0, r1;
    if (geom != 0u && FilmRect(tile, r0, r1))
    {
        uint record;
        uint slot = FindMesh(asuint(r1.w), record);
        uint tri = (geom >> 12) - 1u;
        Triangle tr;
        float2 u0, u1, u2;
        if (slot != NoTexture && record < RecordCount() && Geometries[record].MeshSlot == slot && LoadTriangle(record, tri * 3u, tr) &&
            TriangleUVs(slot, tri * 3u, uint(r1.y + 0.5), u0, u1, u2))
        {
            // world per unit of u and v (the triangle's own map), then per texel of this rectangle
            float3 e1 = tr.V1 - tr.V0, e2 = tr.V2 - tr.V0;
            float2 d1 = u1 - u0, d2 = u2 - u0;
            float det = d1.x * d2.y - d2.x * d1.y;
            if (abs(det) > 1e-12)
            {
                float3 du = (e1 * d2.y - e2 * d1.y) / det, dv = (e2 * d1.x - e1 * d2.x) / det;
                float3 ex = du / max(r0.z, 1.0), ey = dv / max(r0.w, 1.0);
                float lx = length(ex), ly = length(ey);
                if (lx > 1e-9 && ly > 1e-9)
                {
                    g = float2(dot(Gravity.xyz, ex / lx), dot(Gravity.xyz, ey / ly));
                    mask = 1u;
                }
            }
        }
        if (mask != 0u)
        {
            [unroll]
            for (uint k = 0u; k < 4u; k++)
            {
                int2 q = t + FilmSteps[k];
                // the same rectangle, a surface there, its tile flowing
                if (q.x >= int(r0.x) && q.y >= int(r0.y) && q.x < int(r0.x + r0.z) && q.y < int(r0.y + r0.w) && GeomMap[uint2(q)] != 0u &&
                    FilmIndex(q) != NoTexture)
                    mask |= 2u << k;
            }
        }
    }
    Film[index * 3u + 2u] = float4(g, 1.0, asfloat(mask));
}

// ---- 31. pressure: p = -gamma laplacian(h) - disjoining(h) (surface tension levels the film, the disjoining pressure beads it
// on a surface it only partly wets), and the bead height round each texel (for the pinning)

[numthreads(256, 1, 1)]
void LiquidFilmPressure(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    uint mask = FilmMask(index);
    uint side = SubstepIndex & 1u;
    float4 work = Film[index * 3u + 1u];
    float4 r0, r1;
    if ((mask & 1u) == 0u || !FilmRect(tile, r0, r1))
    {
        Film[index * 3u + 1u] = float4(0.0, 0.0, work.zw);
        return;
    }
    float2 own = FilmPair(index, side);
    float h = (own.x + own.y) * 1e-6;
    float s = 1.0 / max(r1.x, 1.0);
    float sum = 0.0, bead = h;
    [unroll]
    for (uint k = 0u; k < 4u; k++)
    {
        float hk = h; // no neighbour: mirrored
        if ((mask & (2u << k)) != 0u)
        {
            float2 f = FilmPair(FilmIndex(t + FilmSteps[k]), side);
            hk = (f.x + f.y) * 1e-6;
        }
        sum += hk;
        bead = max(bead, hk);
    }
    float laplacian = (sum - 4.0 * h) / (s * s);
    float cosE, tanHalf, hysteresis;
    FilmWetting(r1, cosE, tanHalf, hysteresis);
    float gamma = FilmFluid.w;
    float p = -gamma * laplacian - FilmDisjoining(h, cosE, FilmPrecursor(s, cosE), gamma);
    Film[index * 3u + 1u] = float4(p, bead * 1e6, work.zw);
}

// ---- 32. the flux over each texel's +x and +y faces (m2/s, positive towards +): gravity from the upwind texel, its speed
// capped at half a texel a substep; the pressure gradient with the mean film's mobility h^3 / (3 mu), capped where it would
// not be stable. Where the film would run onto (almost) dry surface, a contact line, it is held back by contact angle
// hysteresis (Furmidge 1962: a drop of height h_b and diameter 2 h_b / tan(theta_e / 2) is pinned while what drives it,
// rho g_t - grad p, stays below gamma (cos theta_r - cos theta_a) tan(theta_e / 2) / (2 h_b^2)): inside a film it drains
// freely and gathers at its front, which runs once it is high enough

float FilmFaceFlux(uint i, uint j, uint axis, float s, float4 r1, uint side)
{
    float2 fi = FilmPair(i, side), fj = FilmPair(j, side);
    float hi = (fi.x + fi.y) * 1e-6, hj = (fj.x + fj.y) * 1e-6;
    float4 wi = Film[i * 3u + 1u], wj = Film[j * 3u + 1u];
    float gf = 0.5 * (Film[i * 3u + 2u][axis] + Film[j * 3u + 2u][axis]);
    float mu = max(0.5 * (FilmViscosity(fi) + FilmViscosity(fj)), 1e-6);
    float rho = FilmFluid.z, gamma = FilmFluid.w, dt = max(FilmParams.y, 1e-6);
    float grad = (wj.x - wi.x) / s;
    // gravity
    float up = gf >= 0.0 ? hi : hj;
    float gravity = 0.0;
    if (up > 0.0 && abs(gf) > 0.0)
    {
        float mobility = up * up * up / (3.0 * mu);
        float speed = mobility * rho * abs(gf) / up;
        float most = 0.5 * s / dt;
        if (speed > most)
            mobility *= most / speed;
        gravity = rho * gf * mobility;
    }
    // pressure
    float mean = 0.5 * (hi + hj);
    float capillary = min(mean * mean * mean / (3.0 * mu), 0.8 * s * s * s * s / (64.0 * gamma * dt));
    float q = gravity - capillary * grad;
    // a yield stress (a Bingham film, Balmforth & Craster 1999): the yield surface lies h0 = tau_y / |G| over the wall (G the
    // driving stress gradient, gravity and pressure); a film no thicker stays put, a thicker one moves
    // (h - h0)^2 (2 h + h0) / (2 h^3) of a Newtonian film's flux (its plug rides on the sheared layer under it)
    float2 fu = q >= 0.0 ? fi : fj;
    float tauY = FilmYield(fu);
    if (tauY > 0.0 && q != 0.0)
    {
        float hu = (fu.x + fu.y) * 1e-6;
        float drive = abs(rho * gf - grad);
        float h0 = drive > 0.0 ? tauY / drive : 1e30;
        q *= hu > h0 ? (hu - h0) * (hu - h0) * (2.0 * hu + h0) / (2.0 * hu * hu * hu) : 0.0;
    }
    // the contact line
    float source = q >= 0.0 ? hi : hj, target = q >= 0.0 ? hj : hi;
    if (q != 0.0 && target < 0.1 * source)
    {
        float cosE, tanHalf, hysteresis;
        FilmWetting(r1, cosE, tanHalf, hysteresis);
        float bead = max(max(wi.y, wj.y) * 1e-6, 1e-9);
        float pin = gamma * hysteresis * tanHalf / (2.0 * bead * bead);
        float drive = abs(rho * gf - grad);
        q *= drive > pin ? 1.0 - pin / drive : 0.0;
    }
    // a full texel takes no more (FilmFull: a puddle's height, or what the atlas holds): the rest stays upstream, where it
    // gathers into a drop (LiquidFilmDrops)
    float full = FilmFull(r1);
    if ((q > 0.0 && hj >= full) || (q < 0.0 && hi >= full))
        q = 0.0;
    return q;
}

[numthreads(256, 1, 1)]
void LiquidFilmFaces(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    uint mask = FilmMask(index);
    uint side = SubstepIndex & 1u;
    float4 work = Film[index * 3u + 1u];
    float4 r0, r1;
    float2 q = float2(0.0, 0.0);
    if ((mask & 1u) != 0u && FilmRect(tile, r0, r1))
    {
        float s = 1.0 / max(r1.x, 1.0);
        if ((mask & 2u) != 0u)
            q.x = FilmFaceFlux(index, FilmIndex(t + int2(1, 0)), 0u, s, r1, side);
        if ((mask & 8u) != 0u)
            q.y = FilmFaceFlux(index, FilmIndex(t + int2(0, 1)), 1u, s, r1, side);
    }
    Film[index * 3u + 1u] = float4(work.xy, q);
}

// ---- 33. the outflow limiter: what leaves a texel in a substep is at most what it holds

[numthreads(256, 1, 1)]
void LiquidFilmLimit(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    uint mask = FilmMask(index);
    float4 frame = Film[index * 3u + 2u];
    float4 r0, r1;
    float limit = 1.0;
    if ((mask & 1u) != 0u && FilmRect(tile, r0, r1))
    {
        float s = 1.0 / max(r1.x, 1.0);
        float4 w = Film[index * 3u + 1u];
        float outflow = max(w.z, 0.0) + max(w.w, 0.0);
        if ((mask & 4u) != 0u)
            outflow += max(-Film[FilmIndex(t + int2(-1, 0)) * 3u + 1u].z, 0.0);
        if ((mask & 16u) != 0u)
            outflow += max(-Film[FilmIndex(t + int2(0, -1)) * 3u + 1u].w, 0.0);
        float2 own = FilmPair(index, SubstepIndex & 1u);
        float h = (own.x + own.y) * 1e-6;
        float leaving = outflow * FilmParams.y / s;
        limit = leaving > h ? h / leaving : 1.0;
    }
    Film[index * 3u + 2u] = float4(frame.xy, limit, frame.w);
}

// ---- 34. the films moved: each face's volume, limited by its source, carries the source's clear / turbid share

[numthreads(256, 1, 1)]
void LiquidFilmApply(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    uint mask = FilmMask(index);
    uint side = SubstepIndex & 1u;
    float2 own = FilmPair(index, side);
    float2 next = own;
    float4 r0, r1;
    if ((mask & 1u) != 0u && FilmRect(tile, r0, r1))
    {
        float scale = FilmParams.y / (1.0 / max(r1.x, 1.0)) * 1e6; // m2/s over a substep -> um of film
        float ownLimit = Film[index * 3u + 2u].z;
        float ownH = own.x + own.y;
        float2 ownShare = ownH > 0.0 ? own / ownH : float2(1.0, 0.0);
        float4 w = Film[index * 3u + 1u];
        // the faces: +x, -x, +y, -y as (flux out of this texel, the neighbour)
        float qs[4];
        qs[0] = (mask & 2u) != 0u ? w.z : 0.0;
        qs[1] = (mask & 4u) != 0u ? -Film[FilmIndex(t + int2(-1, 0)) * 3u + 1u].z : 0.0;
        qs[2] = (mask & 8u) != 0u ? w.w : 0.0;
        qs[3] = (mask & 16u) != 0u ? -Film[FilmIndex(t + int2(0, -1)) * 3u + 1u].w : 0.0;
        [unroll]
        for (uint k = 0u; k < 4u; k++)
        {
            float q = qs[k];
            if (q > 0.0)
                next -= ownShare * q * ownLimit * scale;
            else if (q < 0.0)
            {
                uint j = FilmIndex(t + FilmSteps[k]);
                float2 f = FilmPair(j, side);
                float fh = f.x + f.y;
                float2 share = fh > 0.0 ? f / fh : float2(1.0, 0.0);
                next += share * (-q) * Film[j * 3u + 2u].z * scale;
            }
        }
        next = max(next, 0.0);
    }
    float4 state = Film[index * 3u];
    Film[index * 3u] = side == 0u ? float4(state.xy, next) : float4(next, state.zw);
}

// ---- 34b. drops from films (after the substeps; SubstepIndex: the side they ended in). A texel at least 90 % full is a
// candidate: the film in the disc round it (FilmDropRadius) is its drop's volume, kept in the work buffer (where the bead
// height was). A candidate whose drop holds a particle's volume and is the biggest within twice the radius (so the discs of
// two drops never overlap) takes that volume from its disc, in proportion, and becomes an attached particle on its texel's
// triangle; LiquidSpawn adds it to the particles next frame

[numthreads(256, 1, 1)]
void LiquidFilmDropSum(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    uint side = SubstepIndex & 1u;
    float4 work = Film[index * 3u + 1u];
    float volume = 0.0;
    float4 r0, r1;
    if ((FilmMask(index) & 1u) != 0u && FilmRect(tile, r0, r1))
    {
        float full = FilmFull(r1);
        float2 own = FilmPair(index, side);
        if ((own.x + own.y) * 1e-6 >= 0.9 * full)
        {
            float s = 1.0 / max(r1.x, 1.0);
            int radius = FilmDropRadius(full, s, own.y > own.x);
            float sum = 0.0;
            [loop]
            for (int dy = -radius; dy <= radius; dy++)
                [loop]
                for (int dx = -radius; dx <= radius; dx++)
                {
                    int2 q = t + int2(dx, dy);
                    if (dx * dx + dy * dy > radius * radius || q.x < int(r0.x) || q.y < int(r0.y) || q.x >= int(r0.x + r0.z) || q.y >= int(r0.y + r0.w))
                        continue;
                    uint j = FilmIndex(q);
                    if (j == NoTexture || (FilmMask(j) & 1u) == 0u)
                        continue;
                    float2 f = FilmPair(j, side);
                    sum += f.x + f.y;
                }
            volume = sum * 1e-6 * s * s;
        }
    }
    Film[index * 3u + 1u] = float4(work.x, volume, work.zw);
}

[numthreads(256, 1, 1)]
void LiquidFilmDrops(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    uint side = SubstepIndex & 1u;
    float volume = Film[index * 3u + 1u].y;
    float2 own = FilmPair(index, side);
    bool turbid = own.y > own.x; // what the drop is made of: as its centre texel (FilmDropSum gathered by the same)
    float drop = FilmDropVolume(turbid);
    float4 r0, r1;
    if (!(volume >= drop) || !(drop > 0.0) || !FilmRect(tile, r0, r1))
        return;
    float s = 1.0 / max(r1.x, 1.0);
    int radius = FilmDropRadius(FilmFull(r1), s, turbid);
    // the biggest drop within twice the radius (ties: the lower index)
    [loop]
    for (int dy = -2 * radius; dy <= 2 * radius; dy++)
        [loop]
        for (int dx = -2 * radius; dx <= 2 * radius; dx++)
        {
            int2 q = t + int2(dx, dy);
            uint j = FilmIndex(q);
            if ((dx == 0 && dy == 0) || j == NoTexture)
                continue;
            float other = Film[j * 3u + 1u].y;
            if (other > volume || (other == volume && j < index))
                return;
        }
    // its surface point (this frame's pose)
    uint geom = GeomMap[uint2(t)];
    uint record;
    uint slot = FindMesh(asuint(r1.w), record);
    Triangle tr;
    if (geom == 0u || slot == NoTexture || record >= RecordCount() || Geometries[record].MeshSlot != slot)
        return;
    uint tri = (geom >> 12) - 1u;
    if (!LoadTriangle(record, tri * 3u, tr))
        return;
    float2 bary = float2(float((geom >> 6) & 63u), float(geom & 63u)) / 63.0;
    float3 n = cross(tr.V1 - tr.V0, tr.V2 - tr.V0);
    float len2 = dot(n, n);
    if (!(len2 > 1e-24))
        return;
    n *= rsqrt(len2);
    // the side the film is on: the triangle's front (a short ray back onto it from the spawn point must meet its front;
    // a mesh wound the other way would put the drop inside the body)
    float3 surface = TriPoint(tr.V0, tr.V1, tr.V2, bary);
    Hit side0 = TraceSegment(surface + n * (3.0 * Radius()), -n, 4.0 * Radius(), MaskSolid);
    if (side0.Valid && !side0.Front)
        n = -n;
    // not where that side lies inside another part of the body (design section 53: film that crept past a crease into the
    // part of a thigh's side hidden in the torso came up there as drops inside the body, and they fell through it): the film
    // stays
    if (HiddenInBody(surface, n))
        return;
    uint k;
    FilmTiles.InterlockedAdd(FilmSpawnAt, 1u, k);
    if (k >= FilmMaxSpawns)
        return; // the queue is full: the film stays (another update)
    // the drop's volume taken from its disc, in proportion
    float take = drop / volume;
    float2 taken = float2(0.0, 0.0);
    [loop]
    for (int ey = -radius; ey <= radius; ey++)
        [loop]
        for (int ex = -radius; ex <= radius; ex++)
        {
            int2 q = t + int2(ex, ey);
            if (ex * ex + ey * ey > radius * radius || q.x < int(r0.x) || q.y < int(r0.y) || q.x >= int(r0.x + r0.z) || q.y >= int(r0.y + r0.w))
                continue;
            uint j = FilmIndex(q);
            if (j == NoTexture || (FilmMask(j) & 1u) == 0u)
                continue;
            float4 state = Film[j * 3u];
            float2 f = side == 0u ? state.xy : state.zw;
            taken += f * take;
            f *= 1.0 - take;
            Film[j * 3u] = side == 0u ? float4(f, state.zw) : float4(state.xy, f);
        }
    uint type = turbid ? min(uint(AtlasMore.y), MaxTypes - 1u) : 0u;
    bool fine = turbid && AtlasMore.w > 0.5;
    Particle p = (Particle)0;
    p.X = surface + n * (fine ? 0.5 * pow(drop, 1.0 / 3.0) : Radius()); // its layer's particle radius over the surface
    p.SurfaceV = SurfaceVelocity(tr, bary);
    p.V = p.SurfaceV;
    p.Mass = Types[type].A.x * drop;
    p.Info = WithContactAge(WithProfile(type | (StateAttached << 4), uint(r1.z + 0.5)) | 0x80u, 0u) | (fine ? 0x4000u : 0u);
    p.MeshId = asuint(r1.w);
    p.Corner = tri * 3u;
    p.Bary = PackBary(bary);
    p.Normal = PackNormal(n);
    SpawnStore(k, p);
}

// ---- 35. the films back into the atlas (SubstepIndex: the substeps run, so the side they ended in)

[numthreads(256, 1, 1)]
void LiquidFilmStore(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    if ((FilmMask(index) & 1u) == 0u)
        return;
    float2 film = FilmPair(index, SubstepIndex & 1u);
    float4 a = AtlasLoad(uint2(t));
    AtlasStore(uint2(t), float4(film, a.b, a.a), 4u);
    // the films' liquids (design section 50): none where a film is gone; where a film flowed onto a texel without one, the
    // liquid of its wettest neighbour's film (where it came from)
    uint2 types = TypesLoad(uint2(t));
    float2 best = float2(0.0, 0.0);
    uint2 came = types;
    [unroll]
    for (uint k = 0u; k < 4u; k++)
    {
        int2 q = t + FilmSteps[k];
        uint j = FilmIndex(q);
        if (j == NoTexture)
            continue;
        float2 there = FilmPair(j, SubstepIndex & 1u);
        uint2 tq = TypesLoad(uint2(q));
        if (tq.x != 0u && there.x > best.x)
        {
            best.x = there.x;
            came.x = tq.x;
        }
        if (tq.y != 0u && there.y > best.y)
        {
            best.y = there.y;
            came.y = tq.y;
        }
    }
    types.x = film.x > 0.0 ? (types.x != 0u ? types.x : came.x) : 0u;
    types.y = film.y > 0.0 ? (types.y != 0u ? types.y : came.y) : 0u;
    TypesStore(uint2(t), types);
}

// ---- 35b. over the seams (2026-12-14). The flow's neighbours are the rectangle's own texels with a surface, so every uv
// island was a closed basin: water run down her top stood 1.2 mm deep along the lower edge of a 14 x 16 texel island and
// soaked it edge to edge, a dark square on the cloth (renders 20261214_150648; the atlas as read, KKS_LIQUID_ATLAS_DUMP).
// A film at an island's edge that gravity drives off it goes on where the surface goes on: a texel and a half out along
// the surface from its own point, a short ray down onto the mesh there, and that point's texel (the same mesh's or
// another's with a rectangle: cloth over cloth, a hem on the skin under it) takes what a film of its thickness carries
// over the edge in the time (rho g h^2 / (3 mu); a yield-stress liquid only what stands over tau_y / (rho g)), half the
// film at most. No surface there (a hem in the air): the film stays, and drips as before once it is a drop's.
// Through the deposits' table (cleared before, applied after: system.rs record_film), after the films are back.
// And what a porous material holds wicks on along it, over the seams too (none did: a soaked island kept its straight
// edges, renders 20261214_184830): capillary diffusion of the saturation, D = S^2 theta (S the material's sorptivity for
// the liquid: Lucas-Washburn's front S sqrt(t) is this equation's; D falling with theta keeps a front), each texel
// giving its drier neighbours their share (an eighth of the difference a pass at most)

[numthreads(256, 1, 1)]
void LiquidFilmSeams(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    uint index, tile;
    int2 t = FilmTexel(gid.x, tid.x, index, tile);
    uint mask = FilmMask(index);
    if ((mask & 1u) == 0u)
        return; // no surface
    uint geom = GeomMap[uint2(t)];
    float4 r0, r1;
    if (geom == 0u || !FilmRect(tile, r0, r1))
        return;
    float4 a = AtlasLoad(uint2(t));
    float h = (a.r + a.g) * 1e-6;
    float4 wetting = Wetting[min(uint(r1.z + 0.5), MaxProfiles - 1u)];
    float capacity = max(wetting.z, 0.0) * 1e-3; // m of liquid
    bool wicks = capacity > 0.0 && wetting.w > 0.0 && a.b > 0.02;
    bool flows = h > 2e-6 && (mask & 0x1Eu) != 0x1Eu;
    if (!wicks && !flows)
        return;
    uint record;
    uint slot = FindMesh(asuint(r1.w), record);
    uint tri = (geom >> 12) - 1u;
    Triangle tr;
    float2 u0, u1, u2;
    if (slot == NoTexture || record >= RecordCount() || Geometries[record].MeshSlot != slot || !LoadTriangle(record, tri * 3u, tr) ||
        !TriangleUVs(slot, tri * 3u, uint(r1.y + 0.5), u0, u1, u2))
        return;
    float3 e1 = tr.V1 - tr.V0, e2 = tr.V2 - tr.V0;
    float2 d1 = u1 - u0, d2 = u2 - u0;
    float det = d1.x * d2.y - d2.x * d1.y;
    float3 n = cross(e1, e2);
    float len2 = dot(n, n);
    if (!(abs(det) > 1e-12) || !(len2 > 1e-24))
        return;
    n *= rsqrt(len2);
    float3 du = (e1 * d2.y - e2 * d1.y) / det, dv = (e2 * d1.x - e1 * d2.x) / det;
    float3 ex = du / max(r0.z, 1.0), ey = dv / max(r0.w, 1.0); // metres a texel
    float2 bary = float2(float((geom >> 6) & 63u), float(geom & 63u)) / 63.0;
    float3 surface = TriPoint(tr.V0, tr.V1, tr.V2, bary);
    // the side the film is on (as LiquidFilmDrops)
    Hit side0 = TraceSegment(surface + n * (3.0 * Radius()), -n, 4.0 * Radius(), MaskSolid);
    if (side0.Valid && !side0.Front)
        n = -n;
    uint2 types = TypesLoad(uint2(t));
    float rho = max(FilmFluid.z, 1.0), mu = max(FilmViscosity(a.rg), 1e-6), yield = FilmYield(a.rg);
    float time = FilmParams.x * FilmParams.y;
    float2 left = a.rg;
    // the liquid in the material: its film's while there is one (the soaked part keeps no type), else water
    float sorptivity = wetting.w * 1e-3 * SorptivityScale(types.y != 0u ? types.y - 1u : (types.x != 0u ? types.x - 1u : 0u));
    float diffusivity = sorptivity * sorptivity * a.b; // m2/s
    float soakedLeft = a.b;
    [loop]
    for (uint k = 0u; k < 4u; k++)
    {
        float3 step = (k < 2u ? ex : ey) * (k == 0u || k == 2u ? 1.0 : -1.0);
        float s = length(step);
        if (!(s > 1e-6))
            continue;
        if ((mask & (2u << k)) != 0u)
        {
            // the island goes on: only the wicking is this pass's
            int2 qn = t + FilmSteps[k];
            float there = wicks ? AtlasLoad(uint2(qn)).b : 1.0;
            if (wicks && a.b > there)
            {
                uint gives = uint(min(diffusivity * time / (s * s), 0.125) * (a.b - there) * 65536.0);
                if (gives != 0u && float(gives) / 65536.0 < soakedLeft)
                {
                    DepositAdd(uint(qn.y) * AtlasWidth() + uint(qn.x), 0u, 0u, gives, 0u);
                    soakedLeft -= float(gives) / 65536.0;
                }
            }
            continue;
        }
        float gk = dot(Gravity.xyz, step / s);
        float moves = gk > 0.05 * length(Gravity.xyz) ? h - yield / (rho * gk) : 0.0;
        bool runs = flows && moves > 1e-6;
        if (!runs && !wicks)
            continue;
        float part = runs ? min(rho * gk * moves * moves / (3.0 * mu) * time / s, 0.5) * moves / h : 0.0;
        float reach = max(2.0 * s, 3e-3);
        float3 from = surface + step * 1.5 + n * reach;
        Hit hit = TraceSegment(from, -n, 2.0 * reach, MaskSolid);
        if (!hit.Valid)
            continue;
        Contact ct = MakeContact(hit, from, -n);
        if (ct.MeshId == 0u)
            continue;
        uint record2, rect2;
        uint slot2 = FindMeshRect(ct.MeshId, record2, rect2);
        if (slot2 == NoTexture || rect2 == 0u || rect2 > uint(AtlasParams.w))
            continue;
        float4 q0 = Rects[(rect2 - 1u) * 2u], q1 = Rects[(rect2 - 1u) * 2u + 1u];
        float2 uv;
        if (!ContactUV(slot2, ct.Corner, UnpackBary(ct.Bary), uint(q1.y + 0.5), uv))
            continue;
        int2 q = int2(q0.xy + frac(uv) * q0.zw);
        if (q.x < int(q0.x) || q.y < int(q0.y) || q.x >= int(q0.x + q0.z) || q.y >= int(q0.y + q0.w) || GeomMap[uint2(q)] == 0u)
            continue;
        if (abs(q.x - t.x) <= 1 && abs(q.y - t.y) <= 1)
            continue; // its own island after all (the flow's)
        uint to = uint(q.y) * AtlasWidth() + uint(q.x);
        float capacity2 = max(Wetting[min(uint(q1.z + 0.5), MaxProfiles - 1u)].z, 0.0) * 1e-3;
        if (wicks && capacity2 > 0.0)
        {
            float there = AtlasLoad(uint2(q)).b;
            float gives = a.b > there ? min(diffusivity * time / (s * s), 0.125) * (a.b - there) : 0.0;
            uint taken = uint(gives * 65536.0), given = uint(gives * capacity / capacity2 * 65536.0);
            if (taken != 0u && given != 0u && float(taken) / 65536.0 < soakedLeft)
            {
                DepositAdd(to, 0u, 0u, given, 0u);
                soakedLeft -= float(taken) / 65536.0;
            }
        }
        uint2 fixedFilm = uint2(min(left * part * 256.0, 4.0e9));
        if (fixedFilm.x == 0u && fixedFilm.y == 0u)
            continue;
        if (fixedFilm.x != 0u)
            DepositAdd(to, fixedFilm.x, 0u, 0u, types.x != 0u ? types.x - 1u : 0u);
        if (fixedFilm.y != 0u)
            DepositAdd(to, 0u, fixedFilm.y, 0u, types.y != 0u ? types.y - 1u : uint(AtlasMore.y));
        left -= float2(fixedFilm) / 256.0;
    }
    if (any(left != a.rg) || soakedLeft != a.b)
        AtlasStore(uint2(t), float4(max(left, 0.0), max(soakedLeft, 0.0), a.a), 4u);
}

// ==== P2: the liquid's surface (docs/liquid, the design, section 15). After the solve, in the liquid's own section of the
// bridge's list (this frame's depth copy and top level are ready). Every particle is splatted at the surface's size as its
// own shape: a free one a sphere of its volume, an attached one a half ellipsoid on its surface, as high over its base
// radius as a sessile drop of that surface's contact angle (tan(theta_e / 2)). Per texel the chords through the shapes are
// summed: their integral over the screen is the shapes' volume, so the thickness keeps the liquid's volume. The nearest
// front is kept from the same shapes widened (a sphere of 0.8 d, a cap at least d across its base): spheres of the
// particles' own volume (0.62 d) leave gaps between neighbours d apart, and the rays through them made holes in the front
// (a heap of particles looked like gravel); drops side by side on a surface touch and read as one sheet. What lies behind
// the scene is left out. The front distance is smoothed with a narrow depth range
// (after Truong & Yuksel 2018). The particles sample a continuous liquid: a real one has no bumps the size of a particle
// (surface tension levels a 1.5 mm bump of water at once, of honey in about 0.3 s: viscosity x size / surface tension),
// so the front is smoothed over about two particle spacings. A neighbour within six particle radii is the same liquid and
// counts, clamped to three radii of this texel's depth (a step that wide is not dragged); one further away is what lies
// behind a silhouette or another sheet, left out. In two dimensions, three radii wide on screen (up to 17 x 17 taps, at
// most 2 texels apart), four times. Narrower and with a tighter clamp it left a heap as a ball-and-stick model of its
// particles; done along the rows and then the columns it left streaks; taps further apart aliased into a weave. Then the
// normals, and
// whether lights 0 - 3 reach the liquid: where it lies on the surface behind it (within 1 cm) Unity takes the bridge's
// light mask of that surface; away from it a shadow ray from the liquid. Unity composites it (KKSUnified/LiquidSurface).

static const uint SurfaceNone = 0xFFFFFFFFu;
static const float SurfaceFar = 50.0; // m: the front key's range (24 bits: 3 um steps)

uint SurfaceW() { return uint(SurfaceParams.x); }
uint SurfaceH() { return uint(SurfaceParams.y); }

// six planes per texel: 0 the front key, 1 the thickness (um, summed), 2 and 3 the front distance (m), 4 and 5 the
// thickness (mm, smoothed)
uint SurfaceAt(uint2 p, uint plane) { return ((plane * SurfaceH() + p.y) * SurfaceW() + p.x) * 4u; }

// clip space x y of a point of the surface (texel units), its rows as the depth copy's
float2 SurfaceNdc(float2 at)
{
    float2 uv = at / float2(SurfaceW(), SurfaceH());
    return float2(uv.x * 2.0 - 1.0, DebugParams.z > 0.5 ? uv.y * 2.0 - 1.0 : 1.0 - uv.y * 2.0);
}

float3 GpuToWorld(float2 ndc, float depth)
{
    float4 h = float4(ndc, depth, 1.0);
    float4 w = float4(dot(InvGpu0, h), dot(InvGpu1, h), dot(InvGpu2, h), dot(InvGpu3, h));
    return w.xyz / (abs(w.w) > 1e-12 ? w.w : 1e-12);
}

// the view ray through a point of the surface (texel units): from the camera through the near plane (reversed Z: 1)
float3 SurfaceRay(float2 at)
{
    float3 d = GpuToWorld(SurfaceNdc(at), 1.0) - Center.xyz;
    float len2 = dot(d, d);
    return len2 > 1e-20 ? d * rsqrt(len2) : float3(0.0, 0.0, 1.0);
}

// how far the scene (the depth copy) is from the camera at a surface texel: very far where there is no copy or it holds nothing
float SurfaceSceneDistance(uint2 t)
{
    uint2 size = uint2(DebugExtra.yz);
    if (DebugExtra.x < 0.5 || size.x == 0u || size.y == 0u)
        return 1e9;
    uint2 dpx = min(uint2((float2(t) + 0.5) * SurfaceParams.z), size - 1u);
    float depth = SceneDepth[dpx];
    if (!(depth > 0.0))
        return 1e9;
    float2 uv = (float2(dpx) + 0.5) / float2(size);
    float2 ndc = float2(uv.x * 2.0 - 1.0, DebugParams.z > 0.5 ? uv.y * 2.0 - 1.0 : 1.0 - uv.y * 2.0);
    return length(GpuToWorld(ndc, depth) - Center.xyz);
}

// where a ray (from o, unit d) enters and leaves a particle's shape: a sphere of radius a round c; or (cap) the half above
// the plane through c with normal n of an ellipsoid a across and h along n
bool ShapeHit(float3 o, float3 d, float3 c, float3 n, float a, float h, bool cap, out float tIn, out float tOut)
{
    tIn = 0.0;
    tOut = 0.0;
    float3 oc = o - c;
    float on = cap ? dot(oc, n) : 0.0;
    float dn = cap ? dot(d, n) : 0.0;
    // the ellipsoid scaled along n into a sphere of radius a (the ray's parameter is the same)
    float k = cap ? a / max(h, 1e-6) - 1.0 : 0.0;
    float3 os = oc + n * (on * k);
    float3 ds = d + n * (dn * k);
    float A = dot(ds, ds), B = dot(os, ds), C = dot(os, os) - a * a;
    float disc = B * B - A * C;
    if (!(disc > 0.0) || !(A > 1e-20))
        return false;
    float root = sqrt(disc);
    tIn = (-B - root) / A;
    tOut = (-B + root) / A;
    if (cap)
    {
        // only on n's side of the surface
        if (abs(dn) < 1e-8)
        {
            if (on < 0.0)
                return false;
        }
        else
        {
            float tp = -on / dn;
            if (dn > 0.0)
                tIn = max(tIn, tp);
            else
                tOut = min(tOut, tp);
        }
    }
    tIn = max(tIn, 0.0);
    return tOut > tIn;
}

// the front key: the distance (24 bits over SurfaceFar), the liquid type, 2 an attached particle, 1 the fine layer
uint SurfaceKey(float t, uint type, bool attached, bool fine)
{
    uint dist = min(uint(saturate(t / SurfaceFar) * 16777215.0), 16777215u);
    return (dist << 8) | ((type & 15u) << 4) | (attached ? 2u : 0u) | (fine ? 1u : 0u);
}

// (section 85) AMPM's particles: each the smooth kernel of its level's cell (LiquidAmpmSplat). A lone particle's radius
// over its cell at full density, 8 particles a cell: (3 / (4 pi 8))^(1/3)
static const float AmpmFull = 0.310;
// plane 1's thickness (summed along the ray by the splats): counts of 0.01 um (2026-11-18: AMPM's particles finer than their
// level now spread theirs over the whole cell, 1 - 3 um a particle at its middle; whole micrometres lost or doubled a large
// part of it to rounding). 42 m at most
static const float SurfaceThicknessUnit = 1e8;
// the kernels' sum where the liquid ends: what a lone particle's kernel reaches at that radius, (1 - 0.31^2)^3
float AmpmThreshold()
{
    float q = 1.0 - AmpmFull * AmpmFull;
    return q * q * q;
}

// the particle radius of the front's layer (a sphere of the particle's volume: 0.62 d); an AMPM front (key bits 2 - 3, the
// class of its level's cell: 1 up to 4 mm, 2 8 mm, 3 16 mm; SurfaceMore.z AMPM's finest cell) a full cell's particle
float SurfaceRadiusOf(uint key)
{
    uint klass = (key >> 2) & 3u;
    if (klass != 0u)
        return AmpmFull * SurfaceMore.z * float(1u << klass);
    return 0.62 * ((key & 1u) != 0u ? SurfaceParams.w : SurfaceMore.y);
}

[numthreads(8, 8, 1)]
void LiquidSurfaceClear(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= SurfaceW() || id.y >= SurfaceH())
        return;
    SurfaceWork.Store(SurfaceAt(id.xy, 0u), SurfaceNone);
    SurfaceWork.Store(SurfaceAt(id.xy, 1u), 0u);
    // AMPM's kernels sum into these before the resolve writes them (LiquidAmpmSplat)
    SurfaceWork.Store(SurfaceAt(id.xy, 2u), 0u);
    SurfaceWork.Store(SurfaceAt(id.xy, 3u), 0u);
    SurfaceWork.Store(SurfaceAt(id.xy, 5u), 0u);
    // AMPM's kernels' tail front (LiquidAmpmSplat: where no particle's own disc lies)
    SurfaceWork.Store(SurfaceAt(id.xy, 4u), SurfaceNone);
}

// the front's shape (LiquidSurfaceResolve: plane 1 after it; 2026-11-18): x how far AMPM's liquid here is a layer on the
// surface behind it (1) or a body in the air (0), y how far its front stands before what the filter smooths (m): half the
// body's thickness in the air (planes 2 - 3 hold its middle), nothing for a layer (they hold its top) and for the others
float2 SurfaceRim(uint2 q)
{
    uint v = SurfaceWork.Load(SurfaceAt(q, 1u));
    return float2(float(v & 0xFFFFu) / 65535.0, float(v >> 16) * 1e-6);
}

// the front at q: what the filter smoothed (t) less that
float SurfaceRimT(uint2 q, float t, float2 rim)
{
    return max(t - rim.y, 1e-4);
}

// (2026-11-18: the film looked like flour) AMPM's liquid lying on what is behind it at a resolution its level does
// not have: the front its particles make stands where they drifted within their cells - up to a cell over the skin, 16 mm at
// level 3 - and a sheet the solver cannot resolve came out as a bumpy front a centimetre or more off the skin, half of it taken
// for liquid in the air (the LiesOn view of renders 20261118_145109: red over the upper belly) and lit by its own estimate,
// its normals rippling with the cells (no coherent highlight). The solver knows a cell's volume, not where in the cell it is;
// liquid within reach of a surface is on it (the wall's cells hold it). So within 1.5 of its level's cells (a quadratic
// B-spline's reach) of the layer's top over the surface behind (the scene's distance less its thickness, along the ray), its
// front is that top, fading back to its particles' own over one more cell; liquid farther out (a stream, a falling drop),
// level with its column or under something keeps its own front. At the finest level the reach is a few millimetres.
// Taken in the resolve, before the filter smooths the front over three particle radii
// (2026-11-18: no knife edge, no milk) And its thickness there is the layer's (LiquidAmpmSplat: each particle's
// volume as a smooth kernel over the surface), its front the layer's top whether its particles stand over it or under it:
// how far it is such a layer, 1 on the surface behind, 0 in the air (lies), and that layer's top
float SurfaceLies(uint2 q, float t, uint key, float thicknessMm, out float layerT)
{
    layerT = t;
    float scene = SurfaceSceneDistance(q);
    // (a front at the scene or behind it - liquid under something, within its own radius - stays as it is)
    if (!(scene < 1e8) || !(t < scene))
        return 0.0;
    float cell = SurfaceRadiusOf(key) / AmpmFull; // its level's cell
    float gap = scene - thicknessMm * 1e-3 - t;    // how far the front stands over the layer's top
    layerT = max(scene - thicknessMm * 1e-3, 1e-4);
    return saturate((2.5 * cell - gap) / cell);
}

[numthreads(GROUP, 1, 1)]
void LiquidSurfaceSplat(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()) || SurfaceW() == 0u)
        return;
    Particle p = Particles[Src * Capacity() + i];
    uint state = StateOf(p.Info);
    if (state == StateDead || !Finite3(p.X))
        return;
    float spacing = Gravity.w;
    float volume = max(p.Mass, 0.0) / max(TypeData(p.Info).A.x, 1.0); // its own (a column grows when drops coalesce into it)
    bool cap = state == StateAttached;
    uint type = TypeOf(p.Info);
    bool fine = spacing < 0.75 * SurfaceMore.y;
    float width = SurfaceParams.x, height = SurfaceParams.y;
    float focal = length(ViewProj0.xyz) * 0.5 * width; // texels per metre at a view depth of 1 m
    if (cap)
    {
        // a column of the attached layer (sections 18, 22): the layer's surface is its height field, the same SPH sum the
        // simulation uses, H(x) = sum V_k W(|x - x_k|, h_k) over the surface under the texel, so its columns are one
        // continuous sheet with the slope of H (drawn as a cap each, the sheet was a field of domes, each edge a ring of
        // little arcs). Plane 0 keeps the surface under the liquid (the nearest column's plane), plane 1 adds H (um)
        float3 nk = UnpackNormal(p.Normal);
        float3 base = p.X - nk * Radius(); // its base on the surface
        // drawn over its smoothing length where neighbours share it; a column on its own (a lone drop, a sparse edge) over its
        // sessile cap's base instead (its smoothing length runs to 2 h there, 6 mm: a 3 uL drop drawn as a 12 mm disc a
        // fifth of a millimetre high): 1.5 R, R the cap of its volume at the contact angle, V = pi R^3 t (3 + t^2) / 6,
        // t = tan(theta_e / 2). The volume drawn is its own either way
        float4 w = Wetting[min(ProfileOf(p.Info), MaxProfiles - 1u)];
        float cosE = clamp(0.5 * (w.x + w.y), -0.99, 0.99);
        float tanHalf = clamp(sqrt((1.0 - cosE) / (1.0 + cosE)), 0.15, 1.0);
        float capBase = pow(6.0 * volume / (Pi * tanHalf * (3.0 + tanHalf * tanHalf)), 1.0 / 3.0);
        float hK = min(LayerSmoothing(volume, p.Layer), 1.5 * capBase);
        // its shape: inside the layer (its footprint covered all round) the kernel's, the sheet continuous; on its own (its
        // contact line open all round) a sessile drop's, the spherical cap of its volume at the contact angle (a small drop,
        // Bond number below 1: thickest in the middle, steepest at the contact line); at the layer's edge between the two by
        // how much of its contact line is open (the edge's meniscus). (The kernel's bell for a lone drop was steepest half
        // way out, thin in the middle: drawn as a ring, its dark Fresnel band inside, like a bubble)
        float open = float(countbits(Keys[i].z >> 16)) / float(LayerBins);
        float capHeight = capBase * tanHalf;
        float capSphere = (capBase * capBase + capHeight * capHeight) / (2.0 * capHeight);
        float reachK = open > 0.0 ? max(hK, capBase) : hK;
        float4 clipB = float4(dot(ViewProj0, float4(base, 1.0)), dot(ViewProj1, float4(base, 1.0)), dot(ViewProj2, float4(base, 1.0)),
                              dot(ViewProj3, float4(base, 1.0)));
        if (!(clipB.w > 0.01))
            return;
        float2 ndcB = clipB.xy / clipB.w;
        float2 pxB = float2(ndcB.x * 0.5 + 0.5, DebugParams.z > 0.5 ? ndcB.y * 0.5 + 0.5 : 0.5 - ndcB.y * 0.5) * float2(width, height);
        float rpxB = reachK * focal / clipB.w;
        if (rpxB > 4096.0 || !(rpxB >= 0.0))
            return;
        if (rpxB < 0.75)
        {
            // its whole footprint within a texel: its volume over the texel
            int2 q = int2(floor(pxB));
            if (q.x < 0 || q.y < 0 || q.x >= int(width) || q.y >= int(height))
                return;
            float dist = length(base - Center.xyz);
            if (dist > SurfaceSceneDistance(uint2(q)) + 0.002)
                return;
            float texel = clipB.w / focal;
            SurfaceWork.InterlockedMin(SurfaceAt(uint2(q), 0u), SurfaceKey(dist, type, true, fine));
            SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 1u), uint(min(volume / (texel * texel), 1.0) * SurfaceThicknessUnit));
            return;
        }
        int rB = min(int(ceil(rpxB)) + 1, 64);
        int2 atB = int2(floor(pxB));
        [loop]
        for (int dyB = -rB; dyB <= rB; dyB++)
        {
            [loop]
            for (int dxB = -rB; dxB <= rB; dxB++)
            {
                int2 q = atB + int2(dxB, dyB);
                if (q.x < 0 || q.y < 0 || q.x >= int(width) || q.y >= int(height))
                    continue;
                float3 ray = SurfaceRay(float2(q) + 0.5);
                float scene = SurfaceSceneDistance(uint2(q));
                float tb, rr;
                if (scene < 1e8)
                {
                    // the surface under the texel as the scene's depth has it (the skin itself): every column agrees on it, and
                    // the kernel is over the distance on it (each column's own tangent plane left steps between texels where the
                    // planes of two columns met on a curved body, and lost texels where a plane ran under the skin: thin dark
                    // cracks and a ragged edge)
                    tb = scene;
                    rr = length(Center.xyz + ray * scene - base);
                }
                else
                {
                    // no scene depth: the column's tangent plane
                    float dn = dot(ray, nk);
                    if (!(dn < -1e-3))
                        continue; // the surface seen from behind or edge-on
                    tb = dot(base - Center.xyz, nk) / dn;
                    rr = length(Center.xyz + ray * tb - base);
                }
                if (!(tb > 0.0) || rr >= reachK)
                    continue;
                float sheet = volume * LayerWh(rr, hK);
                float drop = rr < capBase ? sqrt(max(capSphere * capSphere - rr * rr, 0.0)) - (capSphere - capHeight) : 0.0;
                float hereH = lerp(sheet, drop, open);
                if (!(hereH > 0.0))
                    continue;
                SurfaceWork.InterlockedMin(SurfaceAt(uint2(q), 0u), SurfaceKey(tb, type, true, fine));
                SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 1u), uint(min(hereH, 1.0) * SurfaceThicknessUnit));
            }
        }
        return;
    }
    // a particle in the air: a sphere of its volume; its front as wide as closes the gaps between neighbours (0.8 d)
    float3 n = float3(0.0, 1.0, 0.0);
    float3 c = p.X;
    float a = pow(3.0 * volume / (4.0 * Pi), 1.0 / 3.0);
    float h = a;
    float wide = max(a, 0.8 * spacing);
    float3 centre = c;
    float4 clip = float4(dot(ViewProj0, float4(centre, 1.0)), dot(ViewProj1, float4(centre, 1.0)), dot(ViewProj2, float4(centre, 1.0)),
                         dot(ViewProj3, float4(centre, 1.0)));
    if (!(clip.w > 0.01))
        return;
    float2 ndc = clip.xy / clip.w;
    float2 px = float2(ndc.x * 0.5 + 0.5, DebugParams.z > 0.5 ? ndc.y * 0.5 + 0.5 : 0.5 - ndc.y * 0.5) * float2(width, height);
    float rpx = max(wide, h) * focal / clip.w;
    if (rpx > 4096.0 || !(rpx >= 0.0))
        return;
    if (rpx < 0.75)
    {
        // smaller than a texel: its whole volume in the texel it falls in
        int2 q = int2(floor(px));
        if (q.x < 0 || q.y < 0 || q.x >= int(width) || q.y >= int(height))
            return;
        float dist = length(centre - Center.xyz);
        if (dist - a > SurfaceSceneDistance(uint2(q)) + 0.002)
            return;
        float texel = clip.w / focal; // a texel's size there (m)
        SurfaceWork.InterlockedMin(SurfaceAt(uint2(q), 0u), SurfaceKey(max(dist - a, 0.0), type, false, fine));
        SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 1u), uint(min(volume / (texel * texel), 1.0) * SurfaceThicknessUnit));
        return;
    }
    int r = min(int(ceil(rpx)) + 1, 64);
    int2 at = int2(floor(px));
    [loop]
    for (int dy = -r; dy <= r; dy++)
    {
        [loop]
        for (int dx = -r; dx <= r; dx++)
        {
            int2 q = at + int2(dx, dy);
            if (q.x < 0 || q.y < 0 || q.x >= int(width) || q.y >= int(height))
                continue;
            float3 ray = SurfaceRay(float2(q) + 0.5);
            float fIn, fOut;
            if (!ShapeHit(Center.xyz, ray, c, n, wide, wide, false, fIn, fOut))
                continue;
            float scene = SurfaceSceneDistance(uint2(q));
            if (fIn > scene + 0.002)
                continue; // behind the scene
            SurfaceWork.InterlockedMin(SurfaceAt(uint2(q), 0u), SurfaceKey(fIn, type, false, fine));
            float tIn, tOut;
            if (!ShapeHit(Center.xyz, ray, c, n, a, h, false, tIn, tOut))
                continue;
            tOut = min(tOut, scene); // a drop half in the skin: only what is outside it
            if (tOut > tIn)
                SurfaceWork.InterlockedAdd(SurfaceAt(uint2(q), 1u), uint(min(tOut - tIn, 1.0) * SurfaceThicknessUnit));
        }
    }
}

// the thickness at which AMPM's body in the air ends (m; LiquidSurfaceResolve): 0.2 of its cell, none for a layer on a surface
float SurfaceEnd(uint key, float lies)
{
    uint klass = (key >> 2) & 3u;
    return klass == 0u ? 0.0 : 0.2 * SurfaceMore.z * float(1u << (klass - 1u)) * (1.0 - lies);
}

[numthreads(8, 8, 1)]
void LiquidSurfaceResolve(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= SurfaceW() || id.y >= SurfaceH())
        return;
    uint key = SurfaceWork.Load(SurfaceAt(id.xy, 0u));
    // no particle's own disc here: AMPM's kernels' tail front (the joins between particles; LiquidAmpmSplat), as the key from
    // here on where the kernels' sum reaches the threshold
    uint tail = SurfaceWork.Load(SurfaceAt(id.xy, 4u));
    if (key == SurfaceNone && tail != SurfaceNone)
    {
        key = tail;
        SurfaceWork.Store(SurfaceAt(id.xy, 0u), key);
    }
    float t = key == SurfaceNone ? 0.0 : (float(key >> 8) + 0.5) / 16777215.0 * SurfaceFar;
    float thickness = float(SurfaceWork.Load(SurfaceAt(id.xy, 1u))) * (1e3 / SurfaceThicknessUnit); // mm
    // the attached layer: plane 0 holds the surface under it, its front is the layer's height H over it (along the ray: the
    // slope of H, not its exact angle, shapes the normals)
    if (key != SurfaceNone && (key & 2u) != 0u)
        t = max(t - thickness * 1e-3, 1e-4);
    // AMPM's liquid (2026-11-18, LiquidAmpmSplat): wherever its particles' thickness reaches a micrometre. Its shape as a body
    // in the air - its middle (the thickness-weighted mean distance of the particles at the front: plane 3 over plane 2, behind
    // the key's front) less half that thickness - or as a layer on the surface behind (SurfaceLies: the surface less the whole
    // thickness), between the two as it nears the surface. The filter smooths the middle and the layer's top (before it: taken
    // after it, the layer's top followed the depth copy's triangles and every facet of the body showed in the highlights,
    // renders 20261118_145913); the body's half thickness, smooth from the splat's kernels, stays as it is (plane 1 after
    // this: SurfaceRim) - smoothed with the front, a jet's round section went flat
    float lies = 1.0, before = 0.0;
    if (key != SurfaceNone && ((key >> 2) & 3u) != 0u)
    {
        if (!(thickness > 1e-3))
        {
            t = 0.0;
            thickness = 0.0;
        }
        else
        {
            float shape = float(SurfaceWork.Load(SurfaceAt(id.xy, 2u))) / SurfaceThicknessUnit; // m
            float middle = shape > 0.0 ? t + float(SurfaceWork.Load(SurfaceAt(id.xy, 3u))) * 1e-12 / shape : t;
            float layerT;
            lies = SurfaceLies(id.xy, max(middle - 0.5 * shape, 1e-4), key, thickness, layerT);
            // the thin end of a body in front of liquid lying on the surface behind (a jet's side over a pool: under a quarter
            // of the thickness here its own) is that liquid's: the body's side runs into the layer instead of standing over
            // it as a ledge at its middle's depth, with a cliff round it (dark rings round a jet's end over a pool, renders
            // 20261118_221410)
            if (SurfaceSceneDistance(id.xy) < 1e8)
                lies = max(lies, saturate(1.0 - 4.0 * shape * 1e3 / thickness));
            // A body in the air ends (its edges looked feathered): the kernels' thickness runs out over a
            // kernel past its side, a soft skirt a real jet does not have - its chord falls to nothing at its side as a
            // square root, steeply. The body ends where the thickness falls to a level c, and inside it is
            // sqrt(T^2 - c^2): T where it is thick, a round body's steep end at its side. c: 0.2 of its cell - over a lone
            // particle's own kernel peak (cell / (2 pi): a lone particle in flight is not drawn, there are a hundred among
            // ten thousand), under a single row's (0.29 of the cell: a thread one particle wide shows, 0.6 of a cell
            // across). On a surface none of this (c fades with lies): a layer does run out.
            // Here the body's shape; the thickness the light crosses goes on as it is, with c beside it (SurfaceEnd, the
            // shade's flags): Unity takes the end at the picture's own size, between this surface's texels - taken here, at
            // half size, the end was two texels of half-clear liquid, a pale band round every jet
            float end = SurfaceEnd(key, lies);
            shape = sqrt(max(shape * shape - end * end, 0.0));
            // (2026-12-13: liquid near a solid lies on it as a drop - a dome -, and drops near each other join) The
            // layer's height from the kernels' sum as the drops' field F (1 at a lone full particle's centre): where one
            // lies alone, the sessile cap of its volume at the skin's contact angle (65 deg, wetting.yaml's receding angle
            // of skin: a sphere's cap, its contact line where the field falls to the cap's foot - a finite slope there, the
            // meniscus, not a layer running out to nothing as a haze); where two are near, their fields add and the cap's
            // foot runs round both (a neck); past F = 1 (liquid on liquid) the kernels' own height on top. Along the ray:
            // over the cosine between the ray and the surface (the depth copy's own slope here)
            if (lies > 0.0)
            {
                float aK = SurfaceRadiusOf(key), cellK = aK / AmpmFull;
                float wideK = 1.5 * cellK; // LiquidAmpmSplat's kernel of liquid lying on a surface
                float unit = 16.0 / 3.0 * aK * aK * aK / (wideK * wideK);
                float F = thickness * 1e-3 / unit;
                const float cosTheta = 0.4226;
                float Rs = aK * pow(4.0 / (2.0 - 3.0 * cosTheta + cosTheta * cosTheta * cosTheta), 1.0 / 3.0);
                float rho2 = wideK * wideK * (1.0 - pow(saturate(F), 1.0 / 3.0));
                float h = max(sqrt(max(Rs * Rs - rho2, 0.0)) - Rs * cosTheta, 0.0) + max(F - 1.0, 0.0) * unit;
                float cosv = 1.0;
                uint2 qx = uint2(min(id.x + 1u, SurfaceW() - 1u), id.y), qy = uint2(id.x, min(id.y + 1u, SurfaceH() - 1u));
                float d0 = SurfaceSceneDistance(id.xy), dX = SurfaceSceneDistance(qx), dY = SurfaceSceneDistance(qy);
                if (d0 < 1e8 && abs(dX - d0) < 2.0 * cellK && abs(dY - d0) < 2.0 * cellK)
                {
                    float3 r0 = SurfaceRay(float2(id.xy) + 0.5);
                    float3 n = cross(SurfaceRay(float2(qx) + 0.5) * dX - r0 * d0, SurfaceRay(float2(qy) + 0.5) * dY - r0 * d0);
                    float l2 = dot(n, n);
                    if (l2 > 1e-24)
                        cosv = max(abs(dot(n * rsqrt(l2), r0)), 0.3);
                }
                float lying = h / cosv * 1e3; // mm along the ray
                thickness = lerp(thickness, lying, lies);
                layerT = max(d0 < 1e8 ? d0 - thickness * 1e-3 : layerT, 1e-4);
            }
            t = lerp(middle, layerT, lies);
            before = 0.5 * shape * (1.0 - lies);
            if (!(thickness > 1e-3))
            {
                t = 0.0;
                thickness = 0.0;
                before = 0.0;
            }
        }
    }
    SurfaceWork.Store(SurfaceAt(id.xy, 1u), uint(saturate(lies) * 65535.0 + 0.5) | (uint(min(before * 1e6, 65535.0)) << 16));
    SurfaceWork.Store(SurfaceAt(id.xy, 2u), asuint(t));
    SurfaceWork.Store(SurfaceAt(id.xy, 4u), asuint(thickness));
}

// SubstepIndex 0: planes 2, 4 -> 3, 5; 1: back. The thickness is averaged over the same taps, the liquid's texels only
// (a heap of separate spheres has a chord per sphere; the liquid they stand for is one body)
[numthreads(8, 8, 1)]
void LiquidSurfaceFilter(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= SurfaceW() || id.y >= SurfaceH())
        return;
    uint pass = SubstepIndex & 1u;
    uint from = 2u + pass, to = 3u - pass;
    float t = asfloat(SurfaceWork.Load(SurfaceAt(id.xy, from)));
    if (!(t > 0.0))
    {
        SurfaceWork.Store(SurfaceAt(id.xy, to), asuint(0.0));
        SurfaceWork.Store(SurfaceAt(id.xy, to + 2u), asuint(0.0));
        return;
    }
    uint key = SurfaceWork.Load(SurfaceAt(id.xy, 0u));
    float radius = SurfaceRadiusOf(key);
    float focal = length(ViewProj0.xyz) * 0.5 * SurfaceParams.x;
    // three particle radii on screen, Gaussian (sigma 0.6 of that), in up to 8 taps a side
    // (2026-12-13: a layer on a surface over one radius - over three, four times, a drop's dome of 2 mm was levelled into
    // the skin, its normals the skin's: no highlight of its own)
    bool ampmHere = ((key >> 2) & 3u) != 0u;
    // (2026-12-14: from further off, at awkward angles - a pool's top like curd, every particle
    // a lump) a lone drop's dome over one radius; a pool (thicker than a drop's cap, 1.2 mm) over three again: its top is
    // level, the particles' sum under it is not
    float pool = ampmHere ? SurfaceRim(id.xy).x * saturate((asfloat(SurfaceWork.Load(SurfaceAt(id.xy, from + 2u))) - 1.3) / 1.2) : 0.0;
    float reach = clamp((ampmHere ? lerp(3.0, 1.0, SurfaceRim(id.xy).x) + 2.0 * pool : 3.0) * radius * focal / t, 1.0, 16.0);
    int n = min(int(ceil(reach)), 8);
    float stride = reach / float(n);
    float sigma = 0.6 * reach;
    float inv = 1.0 / (2.0 * sigma * sigma);
    float near = 3.0 * radius, far = 6.0 * radius;
    float sum = 0.0, weights = 0.0, thickness = 0.0;
    // The thickness averaged over the same taps, its own kind only (AMPM's texels or the fine layer's).
    // (AMPM's, before 2026-11-18: its particles' chords, scattered and gathered within the liquid's outline so that the volume
    // stayed in it, the outline thinned by the rim; the history in the hand-over notes of 2026-11-18)
    // (2026-11-18) AMPM's thickness is smooth from the splat's kernels and runs out to nothing at the liquid's end: a layer's
    // (SurfaceRim.x: on a surface) averaged once more over the same taps, plainly - past its end too, where it finds
    // nothing (the first two passes; its particles bunch by cells, and the light it scatters back showed every bunch: a sheet
    // like salt, renders 20261118_220743) -, a body's in the air as it is (it is its shape)
    bool ampm = ((key >> 2) & 3u) != 0u;
    float lies = SurfaceRim(id.xy).x;
    float kindWeights = 0.0, allWeights = 0.0;
    [loop]
    for (int y = -n; y <= n; y++)
    {
        [loop]
        for (int x = -n; x <= n; x++)
        {
            float2 offset = float2(x, y) * stride;
            int2 q = int2(id.xy) + int2(round(offset));
            if (q.x < 0 || q.y < 0 || q.x >= int(SurfaceW()) || q.y >= int(SurfaceH()))
                continue;
            float tk = asfloat(SurfaceWork.Load(SurfaceAt(uint2(q), from)));
            bool liquid = tk > 0.0 && abs(tk - t) <= far;
            float w = exp(-dot(offset, offset) * inv);
            if (liquid || !(tk > 0.0))
                allWeights += w; // (not another sheet's)
            if (!liquid)
                continue;
            float th = asfloat(SurfaceWork.Load(SurfaceAt(uint2(q), from + 2u)));
            tk = clamp(tk, t - near, t + near);
            sum += w * tk;
            weights += w;
            bool ampmThere = ((SurfaceWork.Load(SurfaceAt(uint2(q), 0u)) >> 2) & 3u) != 0u;
            if (ampmThere == ampm)
            {
                thickness += w * th;
                kindWeights += w;
            }
        }
    }
    SurfaceWork.Store(SurfaceAt(id.xy, to), asuint(weights > 0.0 ? sum / weights : t));
    float own = asfloat(SurfaceWork.Load(SurfaceAt(id.xy, from + 2u)));
    float spread = own;
    if (!ampm)
        spread = kindWeights > 0.0 ? thickness / kindWeights : own;
    else if (pool > 0.0 && kindWeights > 0.0) // (a pool's thickness with its top: among the liquid's own texels, not past its end)
        spread = lerp(own, thickness / kindWeights, pool);
    // (2026-12-13: a layer's thickness is the drops' own shape now, LiquidSurfaceResolve - averaged past its end, the cap's
    // foot ran out as a haze again)
    SurfaceWork.Store(SurfaceAt(id.xy, to + 2u), asuint(spread));
}

float2 OctEncode(float3 n)
{
    n /= max(abs(n.x) + abs(n.y) + abs(n.z), 1e-20);
    float2 e = n.xy;
    if (n.z < 0.0)
        e = (1.0 - abs(n.yx)) * float2(n.x >= 0.0 ? 1.0 : -1.0, n.y >= 0.0 ? 1.0 : -1.0);
    return e;
}

// whether light i (0 - 3, as the shaders list it) reaches a point: nothing solid in between (the bulb, 5 cm across, left out)
bool SurfaceLightReaches(float3 p, uint i, uint mask)
{
    float4 a = Lights[i * 3u];
    if (a.w < 0.5)
        return true;
    float3 dir;
    float len;
    if (a.w < 1.5)
    {
        dir = normalize(a.xyz);
        len = 100.0;
    }
    else
    {
        float3 d = a.xyz - p;
        float l = length(d);
        if (!(l > 0.06))
            return true;
        dir = d / l;
        len = l - 0.05;
    }
    return !TraceSegment(p, dir, len, mask).Valid;
}

[numthreads(8, 8, 1)]
void LiquidSurfaceShade(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= SurfaceW() || id.y >= SurfaceH())
        return;
    float t = asfloat(SurfaceWork.Load(SurfaceAt(id.xy, 2u)));
    uint key = SurfaceWork.Load(SurfaceAt(id.xy, 0u));
    if (!(t > 0.0) || key == SurfaceNone)
    {
        SurfaceA[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
        SurfaceB[id.xy] = float4(0.0, 0.0, 0.0, 0.0);
        return;
    }
    // the front: what the filter smoothed (AMPM's body in the air: its middle) less what the resolve left to stand before
    // it (SurfaceRim, SurfaceRimT)
    float2 rim = SurfaceRim(id.xy);
    t = SurfaceRimT(id.xy, t, rim);
    float3 ray = SurfaceRay(float2(id.xy) + 0.5);
    float3 p = Center.xyz + ray * t;
    // (AMPM's bodies in the air are round: their fronts fall away faster towards the outline)
    float range = (((key >> 2) & 3u) != 0u ? 6.0 : 2.0) * SurfaceRadiusOf(key);
    // the normal from the neighbours on each axis: both sides (a central difference) where both are this liquid, one side
    // where the other is across an edge, none where neither is
    float3 tangents[2] = { float3(0.0, 0.0, 0.0), float3(0.0, 0.0, 0.0) };
    bool found[2] = { false, false };
    float texels[2] = { 1.0, 1.0 };
    float heights[2][2] = { { 0.0, 0.0 }, { 0.0, 0.0 } }; // mm along the ray
    [unroll]
    for (uint k = 0u; k < 2u; k++)
    {
        int2 axis = k == 0u ? int2(1, 0) : int2(0, 1);
        float3 side[2] = { p, p };
        bool valid[2] = { false, false };
        [unroll]
        for (uint e = 0u; e < 2u; e++)
        {
            int2 q = int2(id.xy) + axis * (e == 0u ? -1 : 1);
            if (q.x < 0 || q.y < 0 || q.x >= int(SurfaceW()) || q.y >= int(SurfaceH()))
                continue;
            float tq = asfloat(SurfaceWork.Load(SurfaceAt(uint2(q), 2u)));
            if (!(tq > 0.0))
                continue;
            tq = SurfaceRimT(uint2(q), tq, SurfaceRim(uint2(q)));
            if (abs(tq - t) > range)
                continue;
            side[e] = Center.xyz + SurfaceRay(float2(q) + 0.5) * tq;
            valid[e] = true;
        }
        if (valid[0] || valid[1])
        {
            tangents[k] = side[1] - side[0]; // the missing side stands at p
            found[k] = true;
            texels[k] = valid[0] && valid[1] ? 2.0 : 1.0;
        }
        // (the layer's height either side, for its own surface below: none where there is no liquid)
        [unroll]
        for (uint e2 = 0u; e2 < 2u; e2++)
        {
            int2 q2 = int2(id.xy) + axis * (e2 == 0u ? -1 : 1);
            if (valid[e2])
                heights[k][e2] = max(asfloat(SurfaceWork.Load(SurfaceAt(uint2(q2), 4u))), 0.0);
        }
    }
    float3 nrm = -ray;
    if (found[0] && found[1])
    {
        float3 c = cross(tangents[0], tangents[1]);
        if (dot(c, c) > 1e-24)
            nrm = normalize(c);
        if (dot(nrm, ray) > 0.0)
            nrm = -nrm;
    }
    float column = asfloat(SurfaceWork.Load(SurfaceAt(id.xy, 4u))); // mm, smoothed
    float thickness = column; // (it runs out to nothing at the liquid's end by itself)
    // lights 0 - 3: on the surface behind it, as that surface (Unity multiplies by the light mask); away from it, its own rays.
    // On it: the surface behind within a centimetre past the liquid's own depth along the ray. A centimetre alone cut every
    // glob thicker than that seen aslant: its far part taken for liquid in the air, lit by its own estimate, far below the
    // skin's light the part on the skin takes - a dark grey cap over each white glob, its edge stepped along the texels
    // (2026-11-14, the game's finish with the thrusting loop)
    bool onSurface = SurfaceSceneDistance(id.xy) - t < 0.01 + column * 1e-3;
    uint reach = 0xFFFFu;
    if (!onSurface)
    {
        float3 from = p + nrm * 0.002;
        uint count = min(uint(SurfaceMore.x), 4u);
        [loop]
        for (uint i = 0u; i < count; i++)
        {
            // (2026-12-14, liquid hanging between her thighs: its light plainly wrong, as if lit on its
            // own) With a surface behind it within half a metre Unity took that surface's visibility alone - the lit
            // floor's or the thigh's outer side, for liquid in the shadow between her legs. A body in its way shadows it
            // where it is, whatever lies behind: its own ray against the characters, always; against the room only with
            // nothing behind it (there Unity multiplies by the surface's own answer: the bridge's rules for the room)
            bool lit = SurfaceLightReaches(from, i, MaskCharacter);
            if (lit && !(SurfaceSceneDistance(id.xy) - t < 0.5))
                lit = SurfaceLightReaches(from, i, MaskSolid);
            if (!lit)
                reach &= ~(15u << (i * 4u));
        }
    }
    SurfaceA[id.xy] = float4(OctEncode(nrm), t, thickness);
    uint type = (key >> 4) & 15u;
    // (bits 3 - 7: the thickness at which the body ends, steps of 0.05 mm - SurfaceEnd; Unity ends it there)
    uint flags = 1u | (onSurface ? 2u : 0u) | ((key & 2u) != 0u ? 4u : 0u) | (min(uint(SurfaceEnd(key, rim.x) * 2e4 + 0.5), 31u) << 3);
    // (2026-12-13: the liquid's picture far from real; its highlights-only view next to black) What the liquid's
    // surface mirrors: the glowing surface its mirror ray meets, if any - a lamp's shade, a lit paper door, a window, a screen
    // (GeometryRecord.Emission, the colour Unity draws it with; its emission map is not read: its mean). The room here is lit
    // by a paper lamp half a metre across, sent to the shaders as a bulb 5 cm across: the liquid's highlight of it was a dot
    // here and there, where a wet surface under that lamp shows the shade's whole picture - the broad white patches of every
    // photograph of a liquid. Its level over 16 stops in 8 bits, its colour as two shares of 4 bits
    // (2026-12-15: the semen's look; a window in the liquid's mirror came out as ragged pure-white patches stepping
    // along the texels) One ray a texel by the depth's normal: the ground's facet under a lying layer, not the layer's own
    // surface, and a window met or missed whole from one texel to the next. Its own surface as Unity's side makes it
    // (LiquidSurface.shader): the ground's raised by the layer's height across, no steeper than the contact angle's side,
    // levelled past the capillary length. And the mirror as a pixel sees it: the surface turns within a texel (a dome a few
    // texels across; the slope's change over it), so the texel mirrors a cone of directions, not one - eight rays over it, a
    // fixed pattern turned per texel (no change from frame to frame), their mean
    float3 mirrorN = nrm;
    float slopeLength = 0.0;
    if (onSurface && found[0] && found[1])
    {
        float across = clamp(dot(nrm, -ray), 0.3, 1.0) * 0.001; // (mm along the ray -> m across the layer)
        float3 slope = float3(0.0, 0.0, 0.0);
        [unroll]
        for (uint sk = 0u; sk < 2u; sk++)
        {
            float span = length(tangents[sk]) / texels[sk]; // one texel along the surface
            if (span > 1e-7)
                slope += normalize(tangents[sk]) * (0.5 * (heights[sk][1] - heights[sk][0]) * across / span);
        }
        slope -= nrm * dot(slope, nrm);
        slopeLength = length(slope);
        slope *= min(slopeLength, 2.14) / max(slopeLength, 1e-6);
        slope *= saturate(2.0 - column * across * 1000.0 / 2.7);
        slopeLength = length(slope);
        mirrorN = normalize(nrm - slope);
        if (dot(mirrorN, -ray) < 0.05)
            mirrorN = normalize(mirrorN + (0.05 - dot(mirrorN, -ray)) * -ray);
    }
    float3 glow = float3(0.0, 0.0, 0.0);
    {
        float3 mirror = reflect(ray, mirrorN);
        float3 side0 = normalize(abs(mirror.y) < 0.9 ? cross(mirror, float3(0.0, 1.0, 0.0)) : cross(mirror, float3(1.0, 0.0, 0.0)));
        float3 side1 = cross(mirror, side0);
        // the cone's half-width (the mirrored ray turns twice the normal): the smooth surface's own 0.03 and half the slope
        float cone = 2.0 * (0.03 + 0.5 * min(slopeLength, 1.0));
        float turn = frac(sin(dot(float2(id.xy), float2(12.9898, 78.233))) * 43758.5453) * 6.2831853;
        [loop]
        for (uint g = 0u; g < 8u; g++)
        {
            // (a sunflower disc: equal areas)
            float radius = sqrt((float(g) + 0.5) / 8.0) * cone, angle = turn + float(g) * 2.3999632;
            float3 direction = normalize(mirror + (cos(angle) * side0 + sin(angle) * side1) * radius);
            Hit seen = TraceSegment(p + mirrorN * 0.002, direction, 30.0, MaskSolid);
            if (seen.Valid && seen.Record < RecordCount())
                glow += max(Geometries[seen.Record].Emission, 0.0) / 8.0;
        }
    }
    float glowSum = glow.r + glow.g + glow.b;
    uint glowLevel = 0u, shareR = 0u, shareG = 0u;
    if (glowSum > 1.0 / 256.0 && glowSum < 1e6)
    {
        glowLevel = uint(clamp(1.0 + 254.0 * (log2(glowSum) + 8.0) / 16.0 + 0.5, 1.0, 255.0));
        shareR = uint(glow.r / glowSum * 15.0 + 0.5);
        shareG = min(uint(glow.g / glowSum * 15.0 + 0.5), 15u - shareR);
    }
    uint reachBits = ((reach & 15u) != 0u ? 1u : 0u) | (((reach >> 4) & 15u) != 0u ? 2u : 0u) | (((reach >> 8) & 15u) != 0u ? 4u : 0u) |
                     (((reach >> 12) & 15u) != 0u ? 8u : 0u);
    SurfaceB[id.xy] = float4(float(reachBits | (shareR << 4)), float(glowLevel), float(type | (shareG << 4)), float(flags)) / 255.0;
}

// ==== the liquid's world as a picture (design section 54: every entity the liquid computes with,
// that surely affects its physics, exported at one go as a picture from several directions): what the liquid's rays meet, as they meet it
// this frame (the same top level, masks and pass-through), from nine directions (3 x 3 cells of WorldCell() texels), twice:
// coloured by record (top three rows of cells) and by uv (bottom three); the particles over it (LiquidWorldSplat). Into a
// byte buffer bound at u9 for these two dispatches, RGBA8 per texel. The step constants: [0] a cell's size (texels), [1 2 4]
// the centre (m), [3] the particles' half (the splat), [5] the characters' half extent (m), [6] the room's
static const uint WorldCells = 3u;
uint WorldCell() { return max(SubstepIndex, 16u); }
float3 WorldCentre() { return float3(asfloat(EmitTotal), asfloat(EmitterCount), asfloat(Parity)); }

// a cell's view: where it looks (dir), its up and right, its half extent (m)
void WorldView(uint cell, out float3 dir, out float3 up, out float3 right, out float extent)
{
    float3 dirs[9] = {float3(0.0, 0.0, 1.0), float3(0.0, 0.0, -1.0), float3(1.0, 0.0, 0.0), float3(-1.0, 0.0, 0.0), float3(0.0, -1.0, 0.0),
                      float3(0.0, 1.0, 0.0), normalize(float3(0.5, -0.70710678, 0.5)), float3(0.0, 0.0, 1.0), float3(0.0, -1.0, 0.0)};
    dir = dirs[min(cell, 8u)];
    float3 y = float3(0.0, 1.0, 0.0);
    up = abs(dir.y) > 0.99 ? float3(0.0, 0.0, 1.0) : normalize(y - dir * dot(y, dir));
    right = normalize(cross(up, dir));
    extent = cell >= 7u ? asfloat(Seed) : asfloat(LastSubstep);
}

uint PackRgba(float3 c) { uint3 b = uint3(saturate(c) * 255.0 + 0.5); return b.x | (b.y << 8) | (b.z << 16) | 0xFF000000u; }

float3 Hue(uint h)
{
    float x = float(h & 1023u) / 1024.0 * 6.0;
    return saturate(float3(abs(x - 3.0) - 1.0, 2.0 - abs(x - 2.0), 2.0 - abs(x - 4.0)));
}

// the first hit as the bridge's top level has it, pass-through or not (what the liquid passes by shows as itself)
Hit TraceEverything(float3 origin, float3 dir, float length, uint mask)
{
    Hit h = (Hit)0;
    RayDesc ray;
    ray.Origin = origin;
    ray.Direction = dir;
    ray.TMin = 0.0;
    ray.TMax = length;
    RayQuery<RAY_FLAG_FORCE_OPAQUE> q;
    q.TraceRayInline(Scene, RAY_FLAG_NONE, mask, ray);
    [loop]
    for (uint guard = 0u; guard < 8u && q.Proceed(); guard++)
    {
    }
    if (q.CommittedStatus() == COMMITTED_TRIANGLE_HIT)
    {
        h.Valid = true;
        h.T = q.CommittedRayT();
        h.Record = q.CommittedInstanceID() + q.CommittedGeometryIndex();
        h.Bary = q.CommittedTriangleBarycentrics();
        h.Front = q.CommittedTriangleFrontFace();
        if (h.Record < RecordCount())
            h.Corner = Geometries[h.Record].FirstIndex + q.CommittedPrimitiveIndex() * 3u;
    }
    return h;
}

[numthreads(8, 8, 1)]
void LiquidWorldView(uint3 id : SV_DispatchThreadID)
{
    uint size = WorldCell();
    uint width = size * WorldCells, height = size * WorldCells * 2u;
    if (id.x >= width || id.y >= height)
        return;
    bool byUv = id.y >= size * WorldCells;
    uint y = id.y % (size * WorldCells);
    uint cell = (y / size) * WorldCells + id.x / size;
    float2 uv = (float2(id.x % size, y % size) + 0.5) / float(size) * 2.0 - 1.0;
    float3 dir, up, right;
    float extent;
    WorldView(cell, dir, up, right, extent);
    float depth = 4.0 * extent;
    float3 origin = WorldCentre() - dir * (0.5 * depth) + right * (uv.x * extent) + up * (-uv.y * extent);
    float3 colour = float3(0.06, 0.06, 0.07);
    Hit h = TraceSegment(origin, dir, depth, MaskSolid);
    if (h.Valid && h.Record < RecordCount())
    {
        uint2 info = RecordInfo[h.Record];
        Triangle t;
        float shade = 0.7;
        if (LoadTriangle(h.Record, h.Corner, t))
        {
            float3 n = cross(t.V1 - t.V0, t.V2 - t.V0);
            shade = dot(n, n) > 1e-24 ? 0.35 + 0.65 * abs(dot(normalize(n), dir)) : 0.7;
        }
        if (byUv)
        {
            float2 a, b, d;
            uint slot = Geometries[h.Record].MeshSlot;
            colour = float3(0.15, 0.15, 0.22) * shade;
            if (TriangleUVs(slot, h.Corner, 0u, a, b, d))
            {
                float2 m = frac(a * (1.0 - h.Bary.x - h.Bary.y) + b * h.Bary.x + d * h.Bary.y);
                colour = float3(m.x, m.y, 0.15) * (0.55 + 0.45 * shade);
            }
        }
        else
        {
            // each mesh its own hue; a body's or face's (closed) full, a character's other parts paler, the room greyish
            float3 hue = Hue(Pcg(info.x));
            bool closed = (info.y & 0x100u) != 0u, character = (info.y & 0x200u) != 0u;
            float3 c = closed ? hue : character ? lerp(hue, float3(1.0, 1.0, 1.0), 0.45) : lerp(hue, float3(0.55, 0.55, 0.55), 0.8);
            colour = c * shade;
            // a material that soaks liquid up: white dots
            if (Wetting[min(info.y & 31u, MaxProfiles - 1u)].z > 0.0 && (id.x & 7u) == 0u && (id.y & 7u) == 0u)
                colour = float3(1.0, 1.0, 1.0);
        }
    }
    // what the liquid passes by (a character hidden or drawn as a silhouette) in front: hatched over it
    Hit all = TraceEverything(origin, dir, depth, MaskSolid);
    if (all.Valid && all.Record < RecordCount() && (RecordInfo[all.Record].y & 0x400u) != 0u && (!h.Valid || all.T < h.T - 1e-4))
        colour = ((id.x + id.y) & 3u) == 0u ? float3(0.75, 0.25, 0.95) : colour * 0.55;
    // the cells' borders
    if (id.x % size == 0u || y % size == 0u)
        colour = float3(0.35, 0.35, 0.35);
    World.Store((id.y * width + id.x) * 4u, PackRgba(colour));
}

// the particles over the picture: in front of what is there cyan (free) or yellow (on a surface), red where pushed out of a
// body this frame; behind a surface (inside a body, or behind one) dim red on every other texel
[numthreads(GROUP, 1, 1)]
void LiquidWorldSplat(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Counters.Load(CAlive), Capacity()))
        return;
    Particle p = Particles[Src * Capacity() + i];
    uint state = StateOf(p.Info);
    if (state == StateDead)
        return;
    uint size = WorldCell();
    uint width = size * WorldCells;
    float3 c = (p.Info & 0x2000u) != 0u ? float3(1.0, 0.2, 0.2) : state == StateAttached ? float3(1.0, 0.95, 0.2) : float3(0.2, 1.0, 1.0);
    [loop]
    for (uint cell = 0u; cell < 9u; cell++)
    {
        float3 dir, up, right;
        float extent;
        WorldView(cell, dir, up, right, extent);
        float3 rel = p.X - WorldCentre();
        float2 uv = float2(dot(rel, right), -dot(rel, up)) / extent;
        if (any(abs(uv) >= 1.0))
            continue;
        float depth = 4.0 * extent;
        float along = dot(rel, dir) + 0.5 * depth;
        float3 origin = p.X - dir * along;
        Hit h = TraceSegment(origin, dir, max(along - 2.0 * Radius(), 0.0), MaskSolid);
        bool hidden = h.Valid;
        int2 px = int2((uv * 0.5 + 0.5) * float(size)) + int2((cell % WorldCells) * size, (cell / WorldCells) * size);
        uint packed = PackRgba(hidden ? c * float3(0.6, 0.15, 0.15) + float3(0.35, 0.0, 0.0) : c);
        int r = max(int(Radius() / extent * 0.5 * float(size) + 0.5), 1);
        [loop]
        for (int dy = -r; dy <= r; dy++)
            [loop]
            for (int dx = -r; dx <= r; dx++)
            {
                int2 q = px + int2(dx, dy);
                if (q.x < 0 || q.y < 0 || q.x >= int(width) || q.y >= int(width) || (hidden && ((q.x + q.y) & 1) != 0))
                    continue;
                // both pictures (by record, by uv)
                World.Store((uint(q.y) * width + uint(q.x)) * 4u, packed);
                World.Store((uint(q.y + int(width)) * width + uint(q.x)) * 4u, packed);
            }
    }
}

// ==== (design section 55) the liquid's own check of its solids: each closed mesh it takes as solid (a body, a face; not one
// the user hid), probed with its own rays where its triangles are (five spread over its indices, from a millimetre off each
// side). A mesh none of them meets is not in what the liquid traces: the bridge filed it under an instance mask the liquid
// leaves out (a body with a clothes mask filed as a see-through card), and liquid passed through her as through air while
// every log said she was solid. Counted, one named (the statistics line warns)
[numthreads(GROUP, 1, 1)]
void LiquidSolidProbe(uint3 id : SV_DispatchThreadID)
{
    uint record = id.x;
    if (record >= RecordCount())
        return;
    uint2 info = RecordInfo[record];
    if ((info.y & 0x500u) != 0x100u || info.x == 0u)
        return; // not a closed mesh, or one the user hid
    GeometryRecord g = Geometries[record];
    if ((g.Kind & 4u) == 0u || g.MeshSlot >= 1024u)
        return;
    ByteAddressBuffer indices = MeshIndices[NonUniformResourceIndex(MeshTableIndex(g.MeshSlot))];
    uint bytes;
    indices.GetDimensions(bytes);
    uint total = bytes / 12u, first = g.FirstIndex / 3u;
    if (total <= first)
        return;
    uint seen = 0u, probed = 0u;
    [loop]
    for (uint k = 0u; k < 5u; k++)
    {
        Triangle t;
        if (!LoadTriangle(record, (first + (total - first) * k / 5u) * 3u, t))
            continue;
        float3 n = cross(t.V1 - t.V0, t.V2 - t.V0);
        float l2 = dot(n, n);
        if (!(l2 > 1e-24))
            continue;
        n *= rsqrt(l2);
        float3 c = (t.V0 + t.V1 + t.V2) / 3.0;
        probed++;
        [unroll]
        for (int side = -1; side <= 1; side += 2)
        {
            Hit h = TraceSegment(c + n * (0.001 * float(side)), n * float(-side), 0.002, MaskSolid);
            if (h.Valid && h.Record < RecordCount() && RecordInfo[h.Record].x == info.x)
                seen++;
        }
    }
    if (probed > 0u && seen == 0u)
    {
        Counters.InterlockedAdd(CSolidUnseen, 1u);
        Counters.InterlockedMax(CSolidUnseenMesh, info.x);
    }
}

// (design section 75) the MPM solver
#include "LiquidMpm.hlsli"
#include "LiquidAmpmBridge.hlsli"
