// The liquid's MPM solver (design section 75): MLS-MPM (Hu et al. 2018) with APIC (Jiang et al. 2015), quadratic B-splines,
// on a sparse grid of 4^3-node blocks found through a hash of their coordinates. For the liquids that ask for it (a type's
// F.y: the semen's coagulum and its thin first spurt): Saramito's elastoviscoplastic solvent (its stress past the yield
// stress relaxing at the Cross viscosity), the upper-convected Maxwell network of section 62 (it breaks past its stress,
// fades over lambda, forms over the coagulation time), weakly compressible, the continuum surface force with the wall's
// contact angle hysteresis; a particle within half a cell of a solid is held, and the nodes it reaches are still. The
// method and its numbers are the offline coach's (section 73), checked there against the analytic benches.
// Included at the end of Liquid.hlsl (its ray queries, wetting profiles and types); MIT.
//
// All of it in one buffer (u17), laid out from its header (the host writes it): the header, the counters, the particles,
// the hash's keys, its block indices and its flags, the blocks' coordinates, three block lists, then each node's data.

RWByteAddressBuffer Mpm : register(u17, space12);

// the step constants, as the MPM passes use them (the host sets them so)
#define MpmStep SubstepIndex          // the step within its ten-step block
#define MpmDt asfloat(EmitTotal)      // s
#define MpmKappa asfloat(EmitterCount) // the bulk modulus, Pa (rho c^2)
#define MpmGv asfloat(Src)            // the solvent mode's modulus, Pa
#define MpmEmitCount Parity           // particles laid this block (MpmEmit)
#define MpmDiscs LastSubstep          // discs this block (MpmEmit)

static const uint MpmHeader = 0u;
static const uint MpmCounters = 256u;
static const uint MpmParticlesAt = 512u;
static const uint MpmParticleBytes = 160u;
static const uint MpmNodeBytes = 96u;
// counters
static const uint McAlive = 0u, McBlocks = 4u, McWork = 8u, McClear = 12u, McNew = 16u, McFastest = 20u, McDied = 24u;
static const uint McLost = 28u;
// particle states (Info bits 4-5, as the other solver's)
static const uint MpmFree = 1u, MpmHeld = 3u;

// ---- the header
float3 MpmOrigin() { return asfloat(Mpm.Load3(MpmHeader)); }
float MpmDx() { return asfloat(Mpm.Load(MpmHeader + 12u)); }
uint MpmCapacity() { return Mpm.Load(MpmHeader + 16u); }
uint MpmBlockCapacity() { return Mpm.Load(MpmHeader + 20u); }
uint MpmHashSize() { return Mpm.Load(MpmHeader + 24u); }
float MpmVp() { return asfloat(Mpm.Load(MpmHeader + 28u)); } // a particle's volume, m3
float MpmPpc() { return asfloat(Mpm.Load(MpmHeader + 32u)); } // the particles' spacing, m
float MpmRho() { return asfloat(Mpm.Load(MpmHeader + 36u)); } // the density the liquid fraction is measured against
float MpmGamma() { return asfloat(Mpm.Load(MpmHeader + 40u)); } // its surface tension, N/m
float MpmKillY() { return asfloat(Mpm.Load(MpmHeader + 44u)); } // under this height a particle is gone

// ---- the layout
uint MpmHashKeysAt() { return MpmParticlesAt + MpmCapacity() * MpmParticleBytes; }
uint MpmHashBlocksAt() { return MpmHashKeysAt() + MpmHashSize() * 4u; }
uint MpmHashFlagsAt() { return MpmHashBlocksAt() + MpmHashSize() * 4u; }
uint MpmBlockCoordsAt() { return MpmHashFlagsAt() + MpmHashSize() * 4u; }
uint MpmWorkAt() { return MpmBlockCoordsAt() + MpmBlockCapacity() * 16u; }
uint MpmClearAt() { return MpmWorkAt() + MpmBlockCapacity() * 4u; }
uint MpmNewAt() { return MpmClearAt() + MpmBlockCapacity() * 4u; }
uint MpmNodesAt() { return MpmNewAt() + MpmBlockCapacity() * 4u; }
// a node's six float4s: 0 the momentum and mass (fixed point, atomic), 1 its velocity and mass, 2 the liquid fraction, its
// continuation into the solid, the still flag, 3 the fraction's gradient, 4 the interface normal, 5 the solid (distance,
// normal, wetting profile, ready)
uint MpmNodeAt(uint node, uint field) { return MpmNodesAt() + (node * 6u + field) * 16u; }

// fixed point for the atomic sums (HLSL has no float atomic add): mass in 1e-11 kg, momentum in 1e-13 kg m/s (a 2 mm node
// holds 8 mg: 8e5 units; at 5 m/s, 4e8 of the 2.1e9)
static const float MpmMassScale = 1e11;
static const float MpmMomScale = 1e13;
// the mass-weighted viscosity's sum at the nodes by a wall (the wall's shear), in 1e-12 kg Pa s (a 2 mm node of the coagulum
// at 30 Pa s: 2.5e8)
static const float MpmMuScale = 1e12;

// ---- the hash: block coordinates (10 bits each, 512 off: +-4 m round the origin at 2 mm) to a slot
uint MpmKey(int3 b) { uint3 u = uint3(clamp(b + 512, 0, 1023)); return 0x80000000u | u.x | (u.y << 10) | (u.z << 20); }
uint MpmSlot(uint key) { uint h = key * 2654435761u; h ^= h >> 15; return h & (MpmHashSize() - 1u); }
int3 MpmBlockOf(int3 node) { return int3(floor(float3(node) / 4.0)); }

// the slot holding this key, or ~0u (none): probed from its hash until an empty slot
uint MpmFind(uint key)
{
    uint size = MpmHashSize();
    uint slot = MpmSlot(key);
    [loop] for (uint probe = 0u; probe < 64u; probe++)
    {
        uint k = Mpm.Load(MpmHashKeysAt() + slot * 4u);
        if (k == key)
            return slot;
        if (k == 0u)
            return ~0u;
        slot = (slot + 1u) & (size - 1u);
    }
    return ~0u;
}

// its slot, put in if new (a compare-exchange: two threads putting in one key take one slot)
uint MpmInsert(uint key)
{
    uint size = MpmHashSize();
    uint slot = MpmSlot(key);
    [loop] for (uint probe = 0u; probe < 64u; probe++)
    {
        uint prev;
        Mpm.InterlockedCompareExchange(MpmHashKeysAt() + slot * 4u, 0u, key, prev);
        if (prev == 0u || prev == key)
            return slot;
        slot = (slot + 1u) & (size - 1u);
    }
    return ~0u;
}

// a node's index (block * 64 + its place in the block), or ~0u where no block is
uint MpmNode(int3 node)
{
    int3 b = MpmBlockOf(node);
    uint slot = MpmFind(MpmKey(b));
    if (slot == ~0u)
        return ~0u;
    uint block = Mpm.Load(MpmHashBlocksAt() + slot * 4u);
    if (block >= MpmBlockCapacity())
        return ~0u;
    int3 l = node - b * 4;
    return block * 64u + uint(l.x + 4 * (l.y + 4 * l.z));
}

// a node near a grid kernel's own one (home: its index and coordinates): in the same block without the hash
uint MpmNodeNear(uint home, int3 homeCoord, int3 c)
{
    uint l = home & 63u;
    int3 base = homeCoord - int3(l & 3u, (l >> 2) & 3u, l >> 4);
    int3 d = c - base;
    if (all(d >= 0) && all(d <= 3))
        return (home & ~63u) + uint(d.x + 4 * (d.y + 4 * d.z));
    return MpmNode(c);
}

// a particle's 27 nodes (base .. base + 2) lie in at most 2 x 2 x 2 blocks: those found once
struct MpmNeighbourhood
{
    int3 B0;
    uint Block[8];
};

MpmNeighbourhood MpmBlocksRound(int3 base)
{
    MpmNeighbourhood n;
    n.B0 = MpmBlockOf(base);
    [unroll] for (uint o = 0u; o < 8u; o++)
    {
        uint slot = MpmFind(MpmKey(n.B0 + int3(o & 1u, (o >> 1) & 1u, o >> 2)));
        uint block = slot == ~0u ? ~0u : Mpm.Load(MpmHashBlocksAt() + slot * 4u);
        n.Block[o] = block < MpmBlockCapacity() ? block : ~0u;
    }
    return n;
}

uint MpmNodeIn(MpmNeighbourhood n, int3 c)
{
    int3 b = MpmBlockOf(c);
    int3 d = b - n.B0;
    if (any(d < 0) || any(d > 1))
        return MpmNode(c);
    uint block = n.Block[d.x + 2 * d.y + 4 * d.z];
    if (block == ~0u)
        return ~0u;
    int3 l = c - b * 4;
    return block * 64u + uint(l.x + 4 * (l.y + 4 * l.z));
}

// the t-th node of a block list: its index and its grid coordinates
uint MpmListNode(uint listAt, uint t, out int3 coord)
{
    uint block = Mpm.Load(listAt + (t >> 6) * 4u);
    uint l = t & 63u;
    int3 b = asint(Mpm.Load3(MpmBlockCoordsAt() + block * 16u));
    coord = b * 4 + int3(l & 3u, (l >> 2) & 3u, l >> 4);
    return block * 64u + l;
}

float3 MpmNodeWorld(int3 node) { return MpmOrigin() + float3(node) * MpmDx(); }

// ---- the particles: 40 words (position, info, velocity, mass, C, the solvent's and the network's F, J, age)
struct MpmParticle
{
    float3 X;
    uint Info;
    float3 V;
    float Mass;
    float3x3 C;
    float3x3 FA;
    float3x3 FB;
    float J;
    float Age;
};

float3x3 MpmLoad33(uint at)
{
    float3 a = asfloat(Mpm.Load3(at)), b = asfloat(Mpm.Load3(at + 12u)), c = asfloat(Mpm.Load3(at + 24u));
    return float3x3(a, b, c);
}

void MpmStore33(uint at, float3x3 m)
{
    Mpm.Store3(at, asuint(m[0]));
    Mpm.Store3(at + 12u, asuint(m[1]));
    Mpm.Store3(at + 24u, asuint(m[2]));
}

MpmParticle MpmLoad(uint i)
{
    uint at = MpmParticlesAt + i * MpmParticleBytes;
    MpmParticle p;
    uint4 a = Mpm.Load4(at), b = Mpm.Load4(at + 16u);
    p.X = asfloat(a.xyz);
    p.Info = a.w;
    p.V = asfloat(b.xyz);
    p.Mass = asfloat(b.w);
    p.C = MpmLoad33(at + 32u);
    p.FA = MpmLoad33(at + 68u);
    p.FB = MpmLoad33(at + 104u);
    p.J = asfloat(Mpm.Load(at + 140u));
    p.Age = asfloat(Mpm.Load(at + 144u));
    return p;
}

void MpmStoreParticle(uint i, MpmParticle p)
{
    uint at = MpmParticlesAt + i * MpmParticleBytes;
    Mpm.Store4(at, uint4(asuint(p.X), p.Info));
    Mpm.Store4(at + 16u, uint4(asuint(p.V), asuint(p.Mass)));
    MpmStore33(at + 32u, p.C);
    MpmStore33(at + 68u, p.FA);
    MpmStore33(at + 104u, p.FB);
    Mpm.Store(at + 140u, asuint(p.J));
    Mpm.Store(at + 144u, asuint(p.Age));
}

// the quadratic B-spline's weights round a particle at grid coordinates g: its base node and the three weights per axis
void MpmWeights(float3 g, out int3 base, out float3 fx, out float3 w0, out float3 w1, out float3 w2)
{
    base = int3(floor(g - 0.5));
    fx = g - float3(base);
    w0 = 0.5 * (1.5 - fx) * (1.5 - fx);
    w1 = 0.75 - (fx - 1.0) * (fx - 1.0);
    w2 = 0.5 * (fx - 0.5) * (fx - 0.5);
}

float MpmW(float3 w0, float3 w1, float3 w2, uint3 o)
{
    float x = o.x == 0u ? w0.x : (o.x == 1u ? w1.x : w2.x);
    float y = o.y == 0u ? w0.y : (o.y == 1u ? w1.y : w2.y);
    float z = o.z == 0u ? w0.z : (o.z == 1u ? w1.z : w2.z);
    return x * y * z;
}

float3x3 MpmDiag(float3 d) { return float3x3(d.x, 0, 0, 0, d.y, 0, 0, 0, d.z); }

// ---- the symmetric eigen-decomposition (Jacobi rotations), for the SVD F = U S V^T from F^T F = V S^2 V^T
void MpmEigen(float3x3 A, out float3x3 V, out float3 e)
{
    V = float3x3(1, 0, 0, 0, 1, 0, 0, 0, 1);
    [loop] for (uint sweep = 0u; sweep < 8u; sweep++)
    {
        // converged: the off-diagonal part under float precision of the diagonal (Jacobi converges quadratically: 3 - 5 sweeps)
        float off = A[0][1] * A[0][1] + A[0][2] * A[0][2] + A[1][2] * A[1][2];
        float on = A[0][0] * A[0][0] + A[1][1] * A[1][1] + A[2][2] * A[2][2];
        if (off <= 1e-14 * on)
            break;
        [unroll] for (uint pq = 0u; pq < 3u; pq++)
        {
            uint p = pq == 2u ? 1u : 0u;
            uint q = pq == 0u ? 1u : 2u;
            float apq = A[p][q];
            if (abs(apq) < 1e-20)
                continue;
            float theta = (A[q][q] - A[p][p]) / (2.0 * apq);
            float t = sign(theta) / (abs(theta) + sqrt(theta * theta + 1.0));
            if (theta == 0.0)
                t = 1.0;
            float c = rsqrt(t * t + 1.0);
            float sn = t * c;
            float3x3 R = float3x3(1, 0, 0, 0, 1, 0, 0, 0, 1);
            R[p][p] = c;
            R[q][q] = c;
            R[p][q] = sn;
            R[q][p] = -sn;
            A = mul(transpose(R), mul(A, R));
            V = mul(V, R);
        }
    }
    e = float3(A[0][0], A[1][1], A[2][2]);
}

void MpmSvd(float3x3 F, out float3x3 U, out float3 s, out float3x3 V)
{
    float3 e;
    MpmEigen(mul(transpose(F), F), V, e);
    s = sqrt(max(e, 1e-12));
    // U's columns F v_i / s_i
    float3x3 FV = mul(F, V);
    float3 u0 = FV._m00_m10_m20 / s.x, u1 = FV._m01_m11_m21 / s.y, u2 = FV._m02_m12_m22 / s.z;
    U = transpose(float3x3(u0, u1, u2));
}

// the solvent's mode with a yield stress (Saramito): its deviatoric Hencky strain; only the stress past ty relaxes, by relax
float3x3 MpmSolvent(float3x3 F, float G, float relax, float ty, out float3x3 tau)
{
    float3x3 U, V;
    float3 s;
    MpmSvd(F, U, s, V);
    float3 e = log(max(s, 1e-4));
    e -= (e.x + e.y + e.z) / 3.0;
    float tauEq = G * sqrt(2.0 * dot(e, e));
    if (tauEq > ty && tauEq > 0.0)
        e *= (ty + (tauEq - ty) * relax) / tauEq;
    tau = mul(U, mul(MpmDiag(2.0 * G * e), transpose(U)));
    return mul(U, mul(MpmDiag(exp(e)), transpose(V)));
}

// the network's stress as section 62's: an upper-convected Maxwell conformation b = F F^T, tau = G (b - I)
float3x3 MpmNetworkStress(float3x3 F, float G)
{
    float3x3 b = mul(F, transpose(F));
    b[0][0] -= 1.0;
    b[1][1] -= 1.0;
    b[2][2] -= 1.0;
    return G * b;
}

// its conformation relaxed towards I (b - I by relax) and capped past the breaking stress (the deviator's sqrt J2)
float3x3 MpmNetworkUpdate(float3x3 F, float G, float relax, float cap)
{
    float3x3 U, V;
    float3 s;
    MpmSvd(F, U, s, V);
    float3 e = (s * s - 1.0) * relax;
    float3 d = G * (e - (e.x + e.y + e.z) / 3.0);
    float j2 = sqrt(0.5 * dot(d, d));
    if (cap > 0.0 && j2 > cap)
        e *= cap / j2;
    float3 a = max(e + 1.0, 1e-4);
    return mul(U, MpmDiag(sqrt(a)));
}

// ---- 0. a clear start (the hash empty, no particles); with MpmEmitCount 1 the grid alone made anew (the particles kept: the
// blocks the liquid left behind given back, their solid found again where it is now). Each ten-step block's lists started over
[numthreads(GROUP, 1, 1)]
void MpmReset(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    if (MpmEmitCount == 0u)
    {
        if (slot < 64u)
            Mpm.Store(MpmCounters + slot * 4u, 0u);
    }
    else if (slot == 0u)
        Mpm.Store(MpmCounters + McBlocks, 0u);
    if (slot >= MpmHashSize())
        return;
    Mpm.Store(MpmHashKeysAt() + slot * 4u, 0u);
    Mpm.Store(MpmHashBlocksAt() + slot * 4u, ~0u);
    Mpm.Store(MpmHashFlagsAt() + slot * 4u, 0u);
}

[numthreads(1, 1, 1)]
void MpmEpoch(uint3 id : SV_DispatchThreadID)
{
    Mpm.Store(MpmCounters + McWork, 0u);
    Mpm.Store(MpmCounters + McClear, 0u);
    Mpm.Store(MpmCounters + McNew, 0u);
    Mpm.Store(MpmCounters + McFastest, 0u); // the block's fastest particle (the host's next speed of sound)
}

// ---- 1. the blocks: the live particles' blocks (core) into the hash
[numthreads(GROUP, 1, 1)]
void MpmMark(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Mpm.Load(MpmCounters + McAlive), MpmCapacity()))
        return;
    uint at = MpmParticlesAt + i * MpmParticleBytes;
    uint info = Mpm.Load(at + 12u);
    if (StateOf(info) == StateDead)
        return;
    float3 x = asfloat(Mpm.Load3(at));
    int3 b = MpmBlockOf(int3(floor((x - MpmOrigin()) / MpmDx())));
    uint slot = MpmInsert(MpmKey(b));
    if (slot != ~0u)
        Mpm.InterlockedOr(MpmHashFlagsAt() + slot * 4u, 1u); // core
}

// ---- 2. each core block's neighbours, one block round (4 cells at least past any particle: its B-spline's 1.5; the surface
// tension's stencils and the wall's mirror reach further only into the liquid, whose blocks are core ones; a node no block
// holds reads as no liquid)
[numthreads(GROUP, 1, 1)]
void MpmDilate(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    if (slot >= MpmHashSize() || (Mpm.Load(MpmHashFlagsAt() + slot * 4u) & 1u) == 0u)
        return;
    uint key = Mpm.Load(MpmHashKeysAt() + slot * 4u);
    int3 b = int3(key & 1023u, (key >> 10) & 1023u, (key >> 20) & 1023u) - 512;
    [loop] for (int dz = -1; dz <= 1; dz++)
        [loop] for (int dy = -1; dy <= 1; dy++)
            [loop] for (int dx_ = -1; dx_ <= 1; dx_++)
            {
                uint s = MpmInsert(MpmKey(b + int3(dx_, dy, dz)));
                if (s != ~0u)
                    Mpm.InterlockedOr(MpmHashFlagsAt() + s * 4u, 2u); // worked this block
            }
}

// ---- 3. a block for each new key (one thread a slot: no race), on the new list (its solid to find)
[numthreads(GROUP, 1, 1)]
void MpmAlloc(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    if (slot >= MpmHashSize())
        return;
    uint key = Mpm.Load(MpmHashKeysAt() + slot * 4u);
    if (key == 0u || Mpm.Load(MpmHashBlocksAt() + slot * 4u) != ~0u)
        return;
    uint block;
    Mpm.InterlockedAdd(MpmCounters + McBlocks, 1u, block);
    if (block >= MpmBlockCapacity())
    {
        Mpm.Store(MpmHashBlocksAt() + slot * 4u, 0xFFFFFFFEu); // full: no block (its nodes found as none)
        return;
    }
    Mpm.Store(MpmHashBlocksAt() + slot * 4u, block);
    int3 b = int3(key & 1023u, (key >> 10) & 1023u, (key >> 20) & 1023u) - 512;
    Mpm.Store4(MpmBlockCoordsAt() + block * 16u, uint4(asuint(b), 0u));
    uint n;
    Mpm.InterlockedAdd(MpmCounters + McNew, 1u, n);
    Mpm.Store(MpmNewAt() + n * 4u, block);
    // its nodes start clear
    [loop] for (uint l = 0u; l < 64u; l++)
        [unroll] for (uint f = 0u; f < 6u; f++)
            Mpm.Store4(MpmNodeAt(block * 64u + l, f), uint4(0u, 0u, 0u, 0u));
}

// ---- 4. the lists: worked this block, and cleared (worked now or last time); this block's flags become the last's
[numthreads(GROUP, 1, 1)]
void MpmLists(uint3 id : SV_DispatchThreadID)
{
    uint slot = id.x;
    if (slot >= MpmHashSize())
        return;
    uint flags = Mpm.Load(MpmHashFlagsAt() + slot * 4u);
    uint block = Mpm.Load(MpmHashBlocksAt() + slot * 4u);
    if (block >= MpmBlockCapacity())
        return;
    bool now = (flags & 2u) != 0u, before = (flags & 4u) != 0u;
    uint n;
    if (now)
    {
        Mpm.InterlockedAdd(MpmCounters + McWork, 1u, n);
        Mpm.Store(MpmWorkAt() + n * 4u, block);
    }
    if (now || before)
    {
        Mpm.InterlockedAdd(MpmCounters + McClear, 1u, n);
        Mpm.Store(MpmClearAt() + n * 4u, block);
    }
    Mpm.Store(MpmHashFlagsAt() + slot * 4u, now ? 4u : 0u);
}

// ---- 4b. the lists' sizes as indirect dispatch arguments (one group a block): worked, cleared, new; the host copies them out
static const uint MpmArgsAt = MpmCounters + 64u;
[numthreads(1, 1, 1)]
void MpmArgs(uint3 id : SV_DispatchThreadID)
{
    uint cap = MpmBlockCapacity();
    Mpm.Store3(MpmArgsAt, uint3(min(Mpm.Load(MpmCounters + McWork), cap), 1u, 1u));
    Mpm.Store3(MpmArgsAt + 12u, uint3(min(Mpm.Load(MpmCounters + McClear), cap), 1u, 1u));
    Mpm.Store3(MpmArgsAt + 24u, uint3(min(Mpm.Load(MpmCounters + McNew), cap), 1u, 1u));
}

// ---- 5. a new block's nodes: the nearest solid surface (rays: a distance field the scene has not), its normal (out of the
// solid) and wetting profile; inside a closed solid the distance negative. Done once a block (the scene stands still; a
// moving body is the next stage's)
[numthreads(64, 1, 1)]
void MpmSolid(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    if (gid.x >= Mpm.Load(MpmCounters + McNew))
        return;
    int3 coord;
    uint node = MpmListNode(MpmNewAt(), gid.x * 64u + tid.x, coord);
    float3 p = MpmNodeWorld(coord);
    float dx = MpmDx();
    float reach = 4.0 * dx;
    float best = reach;
    float3 normal = float3(0.0, 1.0, 0.0);
    uint profile = 0u;
    bool found = false;
    // 6 axes and 8 diagonals
    [loop] for (uint r = 0u; r < 14u; r++)
    {
        float3 dir = r < 6u ? float3(r == 0u ? 1 : (r == 1u ? -1 : 0), r == 2u ? 1 : (r == 3u ? -1 : 0), r == 4u ? 1 : (r == 5u ? -1 : 0))
                            : normalize(float3((r - 6u) & 1u ? 1 : -1, (r - 6u) & 2u ? 1 : -1, (r - 6u) & 4u ? 1 : -1));
        Hit h = TraceSegment(p, dir, reach, MaskSolid);
        if (h.Valid && h.T < best)
        {
            Contact c = MakeContact(h, p, dir);
            best = h.T;
            normal = c.N; // towards p
            profile = c.Profile;
            found = true;
        }
    }
    float phi = best;
    float3 exitPoint, exitNormal, exitV;
    if (InBox(p) && InsideSolid(p, -normal, exitPoint, exitNormal, exitV))
    {
        // inside a closed part: its way out, the depth negative
        phi = -max(length(exitPoint - p) - Radius(), 0.5 * dx);
        normal = exitNormal;
    }
    else if (found && dot(normal, normal) < 0.5)
        normal = float3(0.0, 1.0, 0.0);
    Mpm.Store4(MpmNodeAt(node, 5u), uint4(asuint(phi), PackNormal(normal), profile, 1u));
}

// ---- 6. the grid cleared. At a ten-step block's start (MpmDiscs 1) the cleared list (worked now or the last block), every
// field: a block the liquid left holds nothing old, and nothing writes it this block. Each step (MpmDiscs 0) the worked
// list's sums and still flags only: the step's passes write its other fields anew at every worked node before they are read
[numthreads(64, 1, 1)]
void MpmClear(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    bool all = MpmDiscs != 0u;
    if (gid.x >= Mpm.Load(MpmCounters + (all ? McClear : McWork)))
        return;
    int3 coord;
    uint node = MpmListNode(all ? MpmClearAt() : MpmWorkAt(), gid.x * 64u + tid.x, coord);
    if (all)
    {
        [unroll] for (uint f = 0u; f < 5u; f++)
            Mpm.Store4(MpmNodeAt(node, f), uint4(0u, 0u, 0u, 0u));
    }
    else
    {
        Mpm.Store4(MpmNodeAt(node, 0u), uint4(0u, 0u, 0u, 0u));
        Mpm.Store2(MpmNodeAt(node, 2u) + 8u, uint2(0u, 0u));
    }
}

// ---- 7. particles to the grid: mass, momentum (APIC) and the stress' impulse, in fixed point; a held particle's nodes still
[numthreads(GROUP, 1, 1)]
void MpmP2G(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Mpm.Load(MpmCounters + McAlive), MpmCapacity()))
        return;
    MpmParticle p = MpmLoad(i);
    if (StateOf(p.Info) == StateDead)
        return;
    LiquidType t = TypeData(p.Info);
    float dx = MpmDx();
    float vp = MpmVp();
    float3 g = (p.X - MpmOrigin()) / dx;
    int3 base;
    float3 fx, w0, w1, w2;
    MpmWeights(g, base, fx, w0, w1, w2);
    float3x3 tauA, tauB = (float3x3)0;
    MpmSolvent(p.FA, MpmGv, 1.0, 0.0, tauA);
    float gel = t.F.x > 0.0 ? 1.0 - exp(-p.Age * t.F.x) : 1.0;
    if (t.E.y > 0.0)
        tauB = MpmNetworkStress(p.FB, t.E.y * gel);
    float pressure = MpmKappa * (1.0 - p.J);
    float3x3 tau = tauA + tauB;
    tau[0][0] -= pressure * p.J;
    tau[1][1] -= pressure * p.J;
    tau[2][2] -= pressure * p.J;
    float3x3 affine = -MpmDt * vp * 4.0 / (dx * dx) * tau + p.Mass * p.C;
    bool held = StateOf(p.Info) == MpmHeld;
    // a held particle of a liquid with static strength (a yield stress or a network) makes all its nodes still: its static
    // traction reaches the wall through them (with the wall band alone a gel glob tore off the held layer); one without it
    // only the wall band's (the liquid above shears: with all 27 still a Newtonian film drained 1.5 x too thick against
    // Jeffreys' solution)
    bool holdsAll = t.E.x > 0.0 || t.E.y > 0.0;
    // a particle that may reach a node by a wall (its last distance under 4 cells: the band is a cell, its B-spline 1.5
    // cells round) adds w m mu there (the wall's shear, MpmGridForce); its viscosity at its last step's shear rate
    uint at0 = MpmParticlesAt + i * MpmParticleBytes;
    bool nearWall = asfloat(Mpm.Load(at0 + 148u)) < 4.0 * dx;
    float massMu = p.Mass * asfloat(Mpm.Load(at0 + 152u));
    MpmNeighbourhood nb = MpmBlocksRound(base);
    [loop] for (uint o = 0u; o < 27u; o++)
    {
        uint3 off = uint3(o % 3u, (o / 3u) % 3u, o / 9u);
        int3 at = base + int3(off);
        uint node = MpmNodeIn(nb, at);
        if (node == ~0u)
            continue;
        float3 dpos = (float3(off) - fx) * dx;
        float w = MpmW(w0, w1, w2, off);
        float3 mom = w * (p.Mass * p.V + mul(affine, dpos));
        uint a = MpmNodeAt(node, 0u);
        Mpm.InterlockedAdd(a + 0u, uint(int(round(mom.x * MpmMomScale))));
        Mpm.InterlockedAdd(a + 4u, uint(int(round(mom.y * MpmMomScale))));
        Mpm.InterlockedAdd(a + 8u, uint(int(round(mom.z * MpmMomScale))));
        Mpm.InterlockedAdd(a + 12u, uint(int(round(w * p.Mass * MpmMassScale))));
        if (nearWall)
            Mpm.InterlockedAdd(MpmNodeAt(node, 2u) + 12u, uint(int(round(min(w * massMu * MpmMuScale, 1e9)))));
        if (held && (holdsAll || asfloat(Mpm.Load(MpmNodeAt(node, 5u))) < dx))
            Mpm.Store(MpmNodeAt(node, 2u) + 8u, 1u); // still
    }
}

// ---- 8. the nodes' velocity (momentum over mass, gravity) and the liquid fraction
[numthreads(64, 1, 1)]
void MpmGridVelocity(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    if (gid.x >= Mpm.Load(MpmCounters + McWork))
        return;
    int3 coord;
    uint node = MpmListNode(MpmWorkAt(), gid.x * 64u + tid.x, coord);
    int4 a = asint(Mpm.Load4(MpmNodeAt(node, 0u)));
    float m = float(a.w) / MpmMassScale;
    float3 v = m > 0.0 ? float3(a.xyz) / MpmMomScale / m : float3(0.0, 0.0, 0.0);
    if (m > 0.0)
        v += MpmDt * Gravity.xyz;
    Mpm.Store4(MpmNodeAt(node, 1u), uint4(asuint(v), asuint(m)));
    float dx = MpmDx();
    Mpm.Store(MpmNodeAt(node, 2u), asuint(min(m / (MpmRho() * dx * dx * dx), 1.0)));
}

float MpmFraction(uint home, int3 hc, int3 c)
{
    uint n = MpmNodeNear(home, hc, c);
    return n == ~0u ? 0.0 : asfloat(Mpm.Load(MpmNodeAt(n, 2u)));
}

float MpmFractionLerp(uint home, int3 hc, float3 q)
{
    int3 b = int3(floor(q));
    float3 f = q - float3(b);
    float r = 0.0;
    [unroll] for (uint o = 0u; o < 8u; o++)
    {
        uint3 d = uint3(o & 1u, (o >> 1) & 1u, o >> 2);
        float w = (d.x ? f.x : 1.0 - f.x) * (d.y ? f.y : 1.0 - f.y) * (d.z ? f.z : 1.0 - f.z);
        r += w * MpmFraction(home, hc, b + int3(d));
    }
    return r;
}

// ---- 9. the fraction continued into the solid (its value at the mirror point across the wall: a wetted wall is no interface)
[numthreads(64, 1, 1)]
void MpmFractionExtend(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    if (gid.x >= Mpm.Load(MpmCounters + McWork))
        return;
    int3 coord;
    uint node = MpmListNode(MpmWorkAt(), gid.x * 64u + tid.x, coord);
    uint4 solid = Mpm.Load4(MpmNodeAt(node, 5u));
    float phi = asfloat(solid.x);
    float c = asfloat(Mpm.Load(MpmNodeAt(node, 2u)));
    float dx = MpmDx();
    if (phi < 0.0)
    {
        c = 0.0;
        if (phi > -3.0 * dx)
            c = MpmFractionLerp(node, coord, float3(coord) + UnpackNormal(solid.y) * (-2.0 * phi / dx));
    }
    Mpm.Store(MpmNodeAt(node, 2u) + 4u, asuint(c));
}

float MpmExtended(uint home, int3 hc, int3 c)
{
    uint n = MpmNodeNear(home, hc, c);
    return n == ~0u ? 0.0 : asfloat(Mpm.Load(MpmNodeAt(n, 2u) + 4u));
}

// ---- 10. its gradient (towards the liquid)
[numthreads(64, 1, 1)]
void MpmFractionGradient(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    if (gid.x >= Mpm.Load(MpmCounters + McWork))
        return;
    int3 c;
    uint node = MpmListNode(MpmWorkAt(), gid.x * 64u + tid.x, c);
    float3 gr = float3(MpmExtended(node, c, c + int3(1, 0, 0)) - MpmExtended(node, c, c - int3(1, 0, 0)),
                       MpmExtended(node, c, c + int3(0, 1, 0)) - MpmExtended(node, c, c - int3(0, 1, 0)),
                       MpmExtended(node, c, c + int3(0, 0, 1)) - MpmExtended(node, c, c - int3(0, 0, 1))) / (2.0 * MpmDx());
    Mpm.Store4(MpmNodeAt(node, 3u), uint4(asuint(gr), 0u));
}

float3 MpmUnit(float3 q) { float l = length(q); return l * MpmDx() > 0.05 ? q / l : float3(0.0, 0.0, 0.0); }

float3 MpmGradientLerp(uint home, int3 hc, float3 q)
{
    int3 b = int3(floor(q));
    float3 f = q - float3(b);
    float3 r = float3(0.0, 0.0, 0.0);
    [unroll] for (uint o = 0u; o < 8u; o++)
    {
        uint3 d = uint3(o & 1u, (o >> 1) & 1u, o >> 2);
        float w = (d.x ? f.x : 1.0 - f.x) * (d.y ? f.y : 1.0 - f.y) * (d.z ? f.z : 1.0 - f.z);
        uint n = MpmNodeNear(home, hc, b + int3(d));
        if (n != ~0u)
            r += w * asfloat(Mpm.Load3(MpmNodeAt(n, 3u)));
    }
    return r;
}

// ---- 11. the interface's normals; at a wall the liquid's own two cells out, its angle with the wall held between the
// surface's receding and advancing angles (inside that window the contact line is pinned, outside pulled back into it)
[numthreads(64, 1, 1)]
void MpmNormals(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    if (gid.x >= Mpm.Load(MpmCounters + McWork))
        return;
    int3 c;
    uint node = MpmListNode(MpmWorkAt(), gid.x * 64u + tid.x, c);
    float3 s = MpmUnit(asfloat(Mpm.Load3(MpmNodeAt(node, 3u))));
    uint4 solid = Mpm.Load4(MpmNodeAt(node, 5u));
    float phi = asfloat(solid.x);
    float dx = MpmDx();
    if (phi < 0.0 && phi > -3.0 * dx)
    {
        float3 nw = UnpackNormal(solid.y);
        float3 sm = MpmUnit(MpmGradientLerp(node, c, float3(c) + nw * (2.0 - phi / dx)));
        if (dot(sm, sm) > 0.25)
        {
            s = sm;
            float3 tin = sm - nw * dot(sm, nw);
            if (dot(tin, tin) > 1e-6)
            {
                tin = normalize(tin);
                float4 w = Wetting[min(solid.z, MaxProfiles - 1u)];
                float cosNow = -dot(sm, nw);
                float cosSet = clamp(cosNow, w.x, w.y); // cos(advancing) <= cos <= cos(receding)
                s = -nw * cosSet + tin * sqrt(max(1.0 - cosSet * cosSet, 0.0));
            }
        }
    }
    Mpm.Store4(MpmNodeAt(node, 4u), uint4(asuint(s), 0u));
}

float3 MpmNormalAt(uint home, int3 hc, int3 c)
{
    uint n = MpmNodeNear(home, hc, c);
    return n == ~0u ? float3(0.0, 0.0, 0.0) : asfloat(Mpm.Load3(MpmNodeAt(n, 4u)));
}

// ---- 12. the surface tension's force (gamma kappa grad c, kappa = -div n), then the walls: still in a solid and under a held
// particle, no motion into a solid within a cell of it
[numthreads(64, 1, 1)]
void MpmGridForce(uint3 gid : SV_GroupID, uint3 tid : SV_GroupThreadID)
{
    if (gid.x >= Mpm.Load(MpmCounters + McWork))
        return;
    int3 c;
    uint node = MpmListNode(MpmWorkAt(), gid.x * 64u + tid.x, c);
    float4 vm = asfloat(Mpm.Load4(MpmNodeAt(node, 1u)));
    float m = vm.w;
    if (!(m > 0.0))
        return;
    float3 v = vm.xyz;
    float dx = MpmDx();
    float3 gc = asfloat(Mpm.Load3(MpmNodeAt(node, 3u)));
    if (length(gc) * dx > 0.05)
    {
        float div = (MpmNormalAt(node, c, c + int3(1, 0, 0)).x - MpmNormalAt(node, c, c - int3(1, 0, 0)).x +
                     MpmNormalAt(node, c, c + int3(0, 1, 0)).y - MpmNormalAt(node, c, c - int3(0, 1, 0)).y +
                     MpmNormalAt(node, c, c + int3(0, 0, 1)).z - MpmNormalAt(node, c, c - int3(0, 0, 1)).z) / (2.0 * dx);
        float curv = clamp(-div, -2.0 / dx, 2.0 / dx);
        v += MpmDt * MpmGamma() * curv * gc * dx * dx * dx / m;
    }
    uint4 solid = Mpm.Load4(MpmNodeAt(node, 5u));
    float phi = asfloat(solid.x);
    bool still = Mpm.Load(MpmNodeAt(node, 2u) + 8u) != 0u;
    if (phi < 0.0 || still)
        v = float3(0.0, 0.0, 0.0);
    else if (phi < dx)
    {
        float3 n = UnpackNormal(solid.y);
        float vn = dot(v, n);
        if (vn < 0.0)
            v -= vn * n;
        // the wall's viscous shear on this node's wall-facing face (dx^2): tau = mu u_t / (phi + b), the liquid's own
        // viscosity (mass-weighted over the particles here), the profile's Navier slip length b; implicit in u_t. Without it
        // the liquid a cell off the wall (where the band stops what comes from the air, short of the grip's half cell) slid
        // on it freely: drops ran a metre over the floor
        float muNode = float(asint(Mpm.Load(MpmNodeAt(node, 2u) + 12u))) / MpmMuScale / m;
        float b = max(WettingMore[min(solid.z, MaxProfiles - 1u)].w, 0.0);
        float3 un = n * dot(v, n);
        float3 ut = v - un;
        ut *= (phi + b) / (phi + b + MpmDt * muNode * dx * dx / m);
        v = un + ut;
    }
    Mpm.Store3(MpmNodeAt(node, 1u), asuint(v));
}

float MpmPhiLerp(MpmNeighbourhood nb, float3 q)
{
    int3 b = int3(floor(q));
    float3 f = q - float3(b);
    float r = 0.0;
    [unroll] for (uint o = 0u; o < 8u; o++)
    {
        uint3 d = uint3(o & 1u, (o >> 1) & 1u, o >> 2);
        float w = (d.x ? f.x : 1.0 - f.x) * (d.y ? f.y : 1.0 - f.y) * (d.z ? f.z : 1.0 - f.z);
        uint n = MpmNodeIn(nb, b + int3(d));
        r += w * (n == ~0u ? 1.0 : asfloat(Mpm.Load(MpmNodeAt(n, 5u))));
    }
    return r;
}

// ---- 13. the grid to the particles: velocity and its gradient (APIC), held at a wall, the deformation's update (the solvent's
// yield and relaxation, the network's), the volume ratio, the age
[numthreads(GROUP, 1, 1)]
void MpmG2P(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Mpm.Load(MpmCounters + McAlive), MpmCapacity()))
        return;
    MpmParticle p = MpmLoad(i);
    if (StateOf(p.Info) == StateDead)
        return;
    LiquidType t = TypeData(p.Info);
    float dx = MpmDx();
    float dt = MpmDt;
    float3 g = (p.X - MpmOrigin()) / dx;
    int3 base;
    float3 fx, w0, w1, w2;
    MpmWeights(g, base, fx, w0, w1, w2);
    float3 nv = float3(0.0, 0.0, 0.0);
    float3x3 nC = (float3x3)0;
    MpmNeighbourhood nb = MpmBlocksRound(base);
    [loop] for (uint o = 0u; o < 27u; o++)
    {
        uint3 off = uint3(o % 3u, (o / 3u) % 3u, o / 9u);
        uint node = MpmNodeIn(nb, base + int3(off));
        if (node == ~0u)
            continue;
        float3 gv = asfloat(Mpm.Load3(MpmNodeAt(node, 1u)));
        float3 dpos = (float3(off) - fx) * dx;
        float w = MpmW(w0, w1, w2, off);
        nv += w * gv;
        nC += 4.0 * w * float3x3(gv.x * dpos, gv.y * dpos, gv.z * dpos) / (dx * dx);
    }
    // held: a particle within half a cell of a solid (no slip, no lift; its nodes still the next step)
    float phiHere = MpmPhiLerp(nb, g);
    bool held = phiHere < 0.5 * dx;
    // (diagnostics, the dump's [15]) its distance to the solid as the grid sees it
    Mpm.Store(MpmParticlesAt + i * MpmParticleBytes + 148u, asuint(phiHere));
    p.Info = WithState(p.Info, held ? MpmHeld : MpmFree);
    if (held)
    {
        nv = float3(0.0, 0.0, 0.0);
        nC = (float3x3)0;
    }
    p.V = nv;
    p.C = nC;
    p.X += dt * nv;
    if (!Finite3(p.X) || p.X.y < MpmKillY() || any(abs(p.X - MpmOrigin()) > 500.0 * 4.0 * dx))
    {
        p.Info = WithState(p.Info, StateDead);
        MpmStoreParticle(i, p);
        Mpm.InterlockedAdd(MpmCounters + McDied, 1u);
        return;
    }
    float3x3 Fup = float3x3(1, 0, 0, 0, 1, 0, 0, 0, 1) + dt * nC;
    p.J = clamp(p.J * (1.0 + dt * (nC[0][0] + nC[1][1] + nC[2][2])), 0.6, 1.02);
    float3x3 D = 0.5 * (nC + transpose(nC));
    float rate = sqrt(2.0 * (dot(D[0], D[0]) + dot(D[1], D[1]) + dot(D[2], D[2])));
    float mu = CrossViscosity(t, rate);
    Mpm.Store(MpmParticlesAt + i * MpmParticleBytes + 152u, asuint(mu));
    float3x3 tau;
    p.FA = MpmSolvent(mul(Fup, p.FA), MpmGv, exp(-dt * MpmGv / max(mu, 1e-6)), t.E.x, tau);
    if (t.E.y > 0.0)
    {
        float gel = t.F.x > 0.0 ? 1.0 - exp(-p.Age * t.F.x) : 1.0;
        p.FB = MpmNetworkUpdate(mul(Fup, p.FB), t.E.y * gel, exp(-dt * t.E.z), t.E.w * gel);
    }
    p.Age += dt;
    MpmStoreParticle(i, p);
    Mpm.InterlockedMax(MpmCounters + McFastest, asuint(length(nv))); // a positive float's bits order as it does
}

// ---- 14. the streams' discs (the host lays one each time a stream has moved a particle spacing from its last): the disc's
// particles on a sunflower spiral (spaced as the rest), moving with the stream. The discs come as Emitter records (Pos the
// disc's centre, Dir and Speed its motion, Radius, Type, First and Count its particles)
[numthreads(GROUP, 1, 1)]
void MpmEmit(uint3 id : SV_DispatchThreadID)
{
    uint t = id.x;
    if (t >= MpmEmitCount)
        return;
    uint d = 0u;
    [loop] for (; d < MpmDiscs; d++)
        if (t >= Emitters[d].First && t < Emitters[d].First + Emitters[d].Count)
            break;
    if (d >= MpmDiscs)
        return;
    Emitter e = Emitters[d];
    uint k = t - e.First;
    float n = float(max(e.Count, 1u));
    float r = e.Radius * sqrt((float(k) + 0.5) / n);
    float a = float(k) * 2.39996323;
    float3 t1, t2;
    TangentBasis(e.Dir, t1, t2);
    uint alive;
    Mpm.InterlockedAdd(MpmCounters + McAlive, 1u, alive);
    if (alive >= MpmCapacity())
    {
        Mpm.InterlockedAdd(MpmCounters + McLost, 1u);
        return;
    }
    MpmParticle p;
    p.X = e.Pos + (t1 * cos(a) + t2 * sin(a)) * r;
    uint kind = min(e.Type, MaxTypes - 1u);
    p.Info = kind | (MpmFree << 4);
    p.V = e.Dir * e.Speed + e.Vel;
    p.Mass = Types[kind].A.x * MpmVp();
    p.C = (float3x3)0;
    p.FA = float3x3(1, 0, 0, 0, 1, 0, 0, 0, 1);
    p.FB = p.FA;
    p.J = 1.0;
    p.Age = 0.0;
    MpmStoreParticle(alive, p);
    Mpm.Store2(MpmParticlesAt + alive * MpmParticleBytes + 148u, uint2(asuint(0.0), asuint(Types[kind].B.x)));
}


// ---- 16. (design section 81) liquid lying on a surface thinner than a particle becomes the wetness atlas' film: no rate, the
// geometry decides. A particle within a cell of a solid (on the wall's band, where what lands comes to rest) whose column
// of liquid there (the grid's fraction integrated out from the wall along its normal) holds less than one particle layer
// (the particles' spacing) cannot be a particle any longer: its volume goes into the film table (LiquidDepositApply adds it
// to the atlas) at the place a ray from it into the wall meets, spread over a footprint of the column's thickness, and it is
// gone. A viscous liquid with a yield stress thins slowly and turns to film slowly; water spreads at once and does at once.
static const uint McFilmed = 32u, McFilmNl = 36u;

float MpmFractionAt(float3 q)
{
    int3 b = int3(floor(q));
    float3 f = q - float3(b);
    float r = 0.0;
    [unroll] for (uint o = 0u; o < 8u; o++)
    {
        uint3 d = uint3(o & 1u, (o >> 1) & 1u, o >> 2);
        float w = (d.x ? f.x : 1.0 - f.x) * (d.y ? f.y : 1.0 - f.y) * (d.z ? f.z : 1.0 - f.z);
        uint n = MpmNode(b + int3(d));
        if (n != ~0u)
            r += w * asfloat(Mpm.Load(MpmNodeAt(n, 2u)));
    }
    return r;
}

[numthreads(GROUP, 1, 1)]
void MpmFilm(uint3 id : SV_DispatchThreadID)
{
    uint i = id.x;
    if (i >= min(Mpm.Load(MpmCounters + McAlive), MpmCapacity()) || AtlasParams.w < 0.5)
        return;
    uint at = MpmParticlesAt + i * MpmParticleBytes;
    uint info = Mpm.Load(at + 12u);
    if (StateOf(info) == StateDead)
        return;
    float dx = MpmDx();
    float phi = asfloat(Mpm.Load(at + 148u));
    if (!(phi < dx))
        return; // not on the wall's band
    float3 x = asfloat(Mpm.Load3(at));
    float3 g = (x - MpmOrigin()) / dx;
    uint near = MpmNode(int3(round(g)));
    if (near == ~0u)
        return;
    uint4 solid = Mpm.Load4(MpmNodeAt(near, 5u));
    float3 n = UnpackNormal(solid.y);
    if (solid.w == 0u || dot(n, n) < 0.5)
        return;
    // the column over the wall here: from the wall's surface below it out along the normal, half-cell steps, four cells
    float3 wall = g - n * (max(phi, 0.0) / dx);
    float column = 0.0;
    uint empty = 0u;
    [loop] for (uint k = 0u; k < 8u; k++)
    {
        float c = MpmFractionAt(wall + n * (0.5 * (float(k) + 0.5)));
        column += c * 0.5 * dx;
        empty = c < 0.02 ? empty + 1u : 0u;
        if (empty >= 2u)
            break;
    }
    if (column >= MpmPpc())
        return; // a particle's layer or more: it stays a particle
    // its place on the surface
    Hit h = TraceSegment(x, -n, 2.0 * dx, MaskSolid);
    if (!h.Valid)
        return;
    Contact ct = MakeContact(h, x, -n);
    if (ct.MeshId == 0u)
        return;
    ColumnPlace c = (ColumnPlace)0;
    c.Slot = FindMeshRect(ct.MeshId, c.Record, c.Rect);
    if (c.Slot == NoTexture)
        return;
    if (c.Rect == 0u)
    {
        // no rectangle yet (a room mesh the liquid reached): asked for, made by the CPU in a few frames
        uint r;
        Requests.InterlockedAdd(0u, 1u, r);
        if (r < 63u)
            Requests.Store(4u + r * 4u, ct.MeshId);
        return;
    }
    c.R0 = Rects[(c.Rect - 1u) * 2u];
    c.R1 = Rects[(c.Rect - 1u) * 2u + 1u];
    float2 uv;
    if (!ContactUV(c.Slot, ct.Corner, UnpackBary(ct.Bary), uint(c.R1.y + 0.5), uv))
        return;
    uint kind = TypeOf(info);
    LiquidType type = Types[min(kind, MaxTypes - 1u)];
    c.TexelF = c.R0.xy + frac(uv) * c.R0.zw;
    c.TexelsPerMetre = max(c.R1.x, 1.0);
    c.Volume = max(asfloat(Mpm.Load(at + 28u)), 0.0) / max(type.A.x, 1.0);
    c.Column = max(column, 1e-6);
    c.Footprint = sqrt(c.Volume / (Pi * c.Column)); // the film as thick as the liquid was here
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
        return; // over no surface texel (a seam, off its rectangle): it stays a particle
    bool turbid = type.D.w > 0.5;
    [loop] for (int ty = -reach; ty <= reach; ty++)
        [loop] for (int tx = -reach; tx <= reach; tx++)
        {
            int2 q = center + int2(tx, ty);
            if (!Surfaced(c, q))
                continue;
            float wq = FootprintWeight(c, q) / sum;
            uint fixedFilm = uint(min(c.Volume * wq / texelArea * 1e6 * 256.0, 4.0e9));
            DepositAdd(uint(q.y) * AtlasWidth() + uint(q.x), turbid ? 0u : fixedFilm, turbid ? fixedFilm : 0u, 0u, kind);
        }
    Mpm.Store(at + 12u, WithState(info, StateDead));
    Mpm.InterlockedAdd(MpmCounters + McFilmed, 1u);
    Mpm.InterlockedAdd(MpmCounters + McFilmNl, uint(min(c.Volume * 1e12 + 0.5, 4.0e9)));
}
