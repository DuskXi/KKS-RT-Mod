// KKS RT Bridge, the liquid line: AMPM, the spatially adaptive MLS-MPM on a composite multi-level grid (design section 85;
// the project's port kit "ampm_d3d12", 2026-11-13: its reference mucus/fused/ampm.py is the truth this file follows pass by
// pass, its docs 02 / 03 / 07 the data layout and the D3D12 mapping).
//
// Levels k = 0..K (0 finest), spacing h_k = h0 2^k, level-k node i at o_k + i h_k, o_k = -1.5 h0 (2^k - 1); storage index
// I = i + PAD. One sparse field set for all levels: blocks of 4^3 nodes from a pool, slot = the block's place in the block
// list gbl (the winner of a block's bit takes the next list entry and writes it to gMap as slot + 1; 0 = empty). Every
// grid field is a plane of the pool (SoA, plane p of slot s at ((p * CAP + s) * 64 + c) * 4 bytes); every particle field
// a plane of the particle buffer. A free slot is all zero (cleared when the lists are rebuilt), so a new block reads zero
// as in the reference (Taichi's pointer semantics).
//
// Every pass is ONE grid-stride loop over a constant number of threads (GST, whole 64-thread groups), its bound read from
// the counters: no read-back between the passes of a frame. Block sums (_bsum): a wave sum and one float atomic per wave
// (every thread of the group calls it: no early exit before). Float atomics: compare-and-swap loops (HLSL has no float
// add); the P2G and the J-bar deposit sum runs of equal (level, base node) inside a wave first (the reference's warp P2G).
//
// What is not ported: multirate and free flight (off in the reference's production configuration).
// Ours on top: solids (the bodies) as a signed distance in bricks per tile (AMPM_SOLIDS): walls, no-slip, contact layer
// and the colour's evidence as at the reference's box faces, with the distance's normal for the face's.

#define PAD 2
#define EMPTY 0u

// flags (s_flags.x)
#define F_SEMI (1u << 0)
#define F_MAT (1u << 1)
#define F_CSS (1u << 2)
#define F_CONTACT (1u << 3)
#define F_WALLDRAG (1u << 4)
#define F_WALLS (1u << 5)
#define F_RESPIN (1u << 6)
#define F_JBAR (1u << 7)
#define F_JD (1u << 8)
#define F_Q1 (1u << 9)
#define F_GZONE (1u << 10)
#define F_PFORCE (1u << 11)
#define F_GELR (1u << 12)
#define F_GELN (1u << 13)
#define F_LAMN (1u << 14)
#define F_SOLIDS (1u << 15)
#define F_PIPE (1u << 16)
#define F_FENE (1u << 17) // ours (2026-11-17): a FENE-P polymer stress beside the solvent and the gel (FeneStep)
#define F_SLAVEGRAD (1u << 19) // ours (2026-11-17, the polymer under B): a slave's velocity its master's carried on by the
                               // master's gradient - a linear prolongation over the master and its true neighbours (SlaveParents)
#define F_CSSG (1u << 24) // ours (2026-11-18, the flattening): the surface tension and the Young layer on the grid (CssNode)
#define F_PRESS (1u << 26) // ours (2026-11-18, A): the pressure projection apart from the viscous solve (AmpmPInit ...)
#define F_ADHERE (1u << 23) // ours (2026-11-18, strings and hanging drops): a wetted solid holds its liquid back from leaving
                           // it, up to the liquid's own tension scaled by Dupre's W_a / W_c (WallHold)
#define F_SLAVENOPAR (1u << 21) // ours (2026-11-17, the start-of-job blow-up): a hanging node's parent stays a degree of
                               // freedom, never a slave (AmpmSlaveMark / Tree: HangParent)
#define F_SLAVEFL (1u << 20) // ours (2026-11-17, the polymer under B, experiment): a slave keeps the particles' own forces (X_F):
                             // its velocity its master's + dt F_s / m_s, the forces not moved to the master
#define F_MOMSHARE (1u << 18) // ours (2026-11-17, item D): the finish takes the solve's x, the momentum it misses shared
                              // by mass (AmpmMomSum, AmpmMomFix, Vfin)


// float grid planes (71 a node)
#define G_V 0
#define G_G 3
#define G_ACT 12
#define G_VS 13
#define G_X 16
#define G_R 19
#define G_Z 22
#define G_P 25
#define G_AP 28
#define G_DGF 31
#define G_FREE 34
#define G_C 37
#define G_S 38
#define G_JR 41
#define G_JQ 42
#define G_PHI 43
#define G_NRM 44
#define G_CF 47
#define G_VW 71
#define G_CW 74 // ours (2026-11-18, F_ADHERE): the solid surface's contact cosine at the node
// ours (2026-11-18, F_PRESS): the pressure projection's cell scalars (at the cell's lower corner node) and node velocity
#define G_PP 75  // the cell's pressure (times dt over its liquid: what the solve finds)
#define G_PR 76  // its residual
#define G_PD 77  // the search direction
#define G_PSD 78 // S d
#define G_PDG 79 // S's diagonal (the Jacobi preconditioner)
#define G_PU 80  // a node's diag(fr / m) B^T d (3)
#define GRID_PLANES 83

// fixed-point grid planes (64-bit integers, 38 a node, after the float planes): every sum of a scatter pass. HLSL has no
// float atomic add; a compare-and-swap loop waits for every round trip and retries under contention (P2G 2 ms at 97k
// particles). InterlockedAdd64 returns nothing and never retries; each field has a scale of its own per level (its
// magnitude a million times over fits; one count is 1e-13 of that magnitude: finer than float32's rounding)
#define X_M 0
#define X_Q 1
#define X_B 4
#define X_F 13
#define X_MM 16
#define X_CW 25
#define X_CV0 26
#define X_CP 27
#define X_CMU 28
#define X_FP 29
#define X_DG 32
#define X_JV 35
#define X_J0 36
#define X_JF 37
#define FIX_PLANES 38

// particle planes
#define P_X 0
#define P_V 3
#define P_C 6
#define P_JM1 15
#define P_V0 16
#define P_MASS 17
#define P_D 18
#define P_W 27
#define P_LEV 30
#define P_LAM 31
#define P_M2 32
#define P_ACTIVE 41
#define P_FLAT 42
#define P_CSV 43
#define P_XI 44
#define P_ER 45
#define P_EN 54
#define P_JDT 63
#define P_KIND 64
#define P_AGE 65
#define P_PUSH 66   // ours: steps in a row the advection pushed it out of a solid (C_PUSH*)
#define P_CPOL 67   // ours (2026-11-17): the polymer's conformation (FENE-P), symmetric: xx yy zz xy xz yz (identity at rest)
#define PART_PLANES 73

// counters (uints at s_meta0.x)
#define C_NALL 0
#define C_NHALL 1
#define C_POOLOVF 2
#define C_BADWRITE 3
#define C_NPART 4
#define C_NPAD 5
#define C_VMAX 6
#define C_CHUNK 7   // the snapshots so far (the request's chunk: Request stamps the tiles it leaves out with it)
#define C_NBLK 8
#define C_BLKOVF 16
#define C_REQ1 24   // tiles with particles this chunk (the request's seeds)
#define C_REQ 25    // tiles asked for solid bricks
#define C_SNAP 26   // particles in the snapshot
#define C_KILLED 27 // particles gone (out of the box's margin, under the kill height): total
#define C_LOWEST 28 // the snapshot's lowest particle: its height in the box along -gravity (float bits; >= 0)
#define C_MISPLACED 29 // tile statistics: particles whose level differs from their leaf's (keep_fine spares the finer)
#define C_VOLUME 30    // the snapshot's liquid volume (64-bit fixed point, words 30 - 31: TileVolumeScale)
#define C_PUSHED 32    // ours, totals: advection steps that pushed a particle out of a solid
#define C_SQUEEZED 33  // of them: the way out along the normal ended in another solid or unknown space
#define C_PUSHRUN 34   // the longest run of steps in a row one particle was pushed
#define C_PUSHLONG 35  // particles whose run passed PUSH_RUN_LONG steps (each run once)
#define PUSH_RUN_LONG 16
#define C_GONE_MARGIN 38 // particles gone past the box's margin, under the kill height (39): totals
#define C_GONE_LOW 39
#define C_GONE_FIRST 40 // diagnostics: the first gone - its chunk, where (41 - 43, world), its velocity (44 - 46), the solid's distance where it was (47)
// (8 - 15 and 16 - 23 are C_NBLK's and C_BLKOVF's eight levels, cleared at every rebuild of the block lists: nothing else there)
#define C_LEAK 48      // diagnostics (LIQUID_AMPM_LEAK_Y): the first particle to cross it - its chunk, heights before and after (49, 50), where
                       // (51, 52: x, z), its vertical velocity (53), the solid's distance where it ended (54), its level (55), the solid's
                       // distance where it was (56)
#define C_HELD 57      // particle steps held for want of solid data (the fail-safe in the advection: a tile without a brick): total
#define C_WALLV 58     // diagnostics (2026-11-17): the fastest solid surface a node within a cell of it took (|vw|, float bits): the most so far
#define C_WALLV_CHUNK 59 // diagnostics: the chunk a node first took a solid surface faster than 3 m/s (0: none so far)
#define C_FENE_C2 60   // the polymer's tangent wave speed squared (m^2/s^2), the most over the particles (AmpmMaxSpeed)
#define C_FAST_FIRST 64 // diagnostics (2026-11-17, the blow-ups at a job's start): the first particle G2P gave a speed over 15 m/s
                        // or a non-finite one - its chunk (64), the substep in its command list (65), where (66 - 68, world),
                        // the grid's velocity (69 - 71), its own before (72 - 74), its level (75), J - 1 (76), |C| (77), the
                        // solid's distance (78), its age (79), tr D / h^2 (80), flat (81)
#define C_FAST_NODE 82  // diagnostics (2026-11-17): the first active grid node the solve finished over 15 m/s or non-finite - its
                        // chunk (82), substep (83), level (84), where (85 - 87, world), its velocity after (88 - 90), before the
                        // solve (G_VS, 91 - 93), its mass (94), the particles' held count so far (95)
#define C_GONE_VOL 103  // (2026-11-17) the liquid gone past the box's faces so far (in 1e-12 m^3): flung (not handed over below)
#define C_LEFT 104      // (2026-11-17) the liquid past the faces, slow, handed to the bridge's films: entries so far (never
                        // cleared; the stash at s_meta2.z a ring of LEFT_CAP, 32 bytes each: world position, volume; on a surface
                        // the solid's normal, the liquid's kind; off one its velocity, the kind with bit 15 (it falls); the bridge
                        // keeps its own mark, LiquidAmpmLeftovers)
#define C_GONE_FILM 105 // (2026-11-17) the volume handed to the bridge as film so far (in 1e-12 m^3)
#define C_GONE_WHY 109  // (2026-11-17) the volume gone past the faces (1e-12 m^3): flung (0.5 m/s and more: lost, 109); slow but
                        // off a surface, handed on to fall (part of C_GONE_FILM, 110); 111 -
#define C_LEFT_FIRST 106 // (2026-11-17, diagnostics) where the first of them was (106 - 108, world)
#define LEFT_CAP 4096u  // the ring's entries (one the bridge missed by a whole ring: counted there as overwritten)
#define C_SLAVES 100    // (2026-11-17) the nodes made slaves (AmpmSlaveMark): node-substeps so far (100); of them isolated ones
                        // hung on a local maximum (AmpmSlaveTree, 101); isolated ones left their own (no root within reach, 102)
#define C_SPARSE 96     // (2026-11-17, diagnostics) the true nodes the solve finished with under 1 % of a full node's mass (rho
                        // h^3): node-substeps so far (96), the largest |x| the solve gave them (97), |v*| (98) and |v| after
                        // the finish (99) (float bits, m/s) - where a sparse state turns up (a jet thinner than its cells, a
                        // splash or a film come into coarse tiles before the next relayout)
#define COUNTER_WORDS 128
#define C_FAST_X 112    // (2026-11-17, diagnostics) the first fast node (C_FAST_NODE): the solve's x there (112 - 114), A x / m
                        // (115 - 117), dt F / m (118 - 120), its 26 neighbours' largest |x| (121): whether x itself went bad or
                        // the finish's residual over a light node's mass did (Vfin = v* + (dt F - A x) / m = x + r / m)
#define C_SLAVEGRAD 126 // (2026-11-17) the slaves' gradient terms (axis-steps): kept (126), dropped to keep a neighbour's mass
                        // positive (127)
#define C_LIGHT 122     // (2026-11-17, diagnostics) true nodes of 1 - 5 % of a full node's mass: node-steps (122), their |x| at most
                        // (123), |Vfin - x| at most (124: the residual over the mass); heavier ones' |Vfin - x| at most (125)
// scalars (floats at s_meta0.y)
#define S_RZ 0
#define S_PAP 64
#define S_DC 128
#define S_AL 192
#define S_JB 256
#define S_WALL 258
#define S_MOM 264 // (2026-11-17, D) the solve's missing momentum over the true nodes (264 - 266), their mass (267); per substep
#define S_FIX 268 // (2026-11-17, D) that momentum over that mass (268 - 270, slot 0 of each): what every node's x is given
#define S_PRZ 272 // ours (2026-11-18, F_PRESS): the pressure CG's r.z after each iteration (64)
#define S_PDS 336 // and d.Sd of each (64)
#define SCALAR_WORDS 400
// every reduced scalar has SUB slots: the waves add to slot (wave index & (SUB - 1)), the readers sum them (ScalarSum):
// one hot address took hundreds of compare-and-swap rounds a pass
#define SUB 32

cbuffer AmpmScene : register(b0)
{
    float4 s_geo;   // h0, -1.5 h0, 1e-6 h0, 1 / h0
    float4 s_hi;    // hi.xyz
    int4 s_ncell;   // ncell.xyz, K
    int4 s_ntiles;  // ntiles.xyz, nbt
    int4 s_nb;      // nb.xyz, n_words
    uint4 s_cap;    // CAP (pool slots = list entries), BLK_CAP (per level), GST, N (particle capacity)
    float4 s_grav;  // g.xyz, g_zmax
    float4 s_phys;  // K_bulk, mu, p_min, rho
    float4 s_jbar;  // jbar_alpha, jd_beta, jd_fill, -
    float4 s_mat0;  // mu0, mu_inf, cross_K, cross_n
    float4 s_mat1;  // tau_y_dyn, G_r, eta_p, tau_y_gel
    float4 s_mat2;  // G_gel, m_xi, J_m, k_b
    float4 s_mat3;  // lambda_N, csv0, xi0, t_coag (ours: the network's formation time, s; 0 none)
    float4 s_st;    // gamma_phys, gamma_css (gamma st_calib), gate_lo, gate_hi
    float4 s_wall;  // cos_in, young_h, slip factor b / (b + 1/2), -
    uint4 s_flags;  // flags, cg_iters, -, -
    uint4 s_meta0;  // byte offsets in the meta buffer: counters, scalars, gMap, bmask
    uint4 s_meta1;  // hmask, gbl, hgl, lev_tile
    uint4 s_meta2;  // tile_flat, byte offset of the fixed-point planes in the grid buffer, the leftovers' stash (meta), their
                    // place in a snapshot
    float4 s_solid; // solids: brick spacing (= h0), the bricks' age at this chunk's middle (s); (diagnostics) the first-fast
                    // speed squared (C_FAST_FIRST / C_FAST_NODE; 0: 15 m/s), -
    uint4 s_solid1; // solids: byte offset of the tile -> brick map, of the bricks, -, -
    uint4 s_sort;   // the sort's buffer: byte offsets of the group sums, the keys, the ranks; the bins
    float4 s_world; // the domain's origin in the world, the kill height (world, along -gravity; -1e30: none)
    float4 s_req;   // requests: the most tiles, the box's margin (m; 0: none), -, -
    uint4 s_req1;   // byte offsets in the meta buffer: the tiles' request flags, the seeds, the requests, keep_fine
    float4 s_fene;  // ours: FENE-P relaxation time lambda (s), polymer viscosity eta_p (Pa s), extensibility L^2, -
    float4 s_num;   // ours: numerics - the slave floor (a fraction of a full node's mass rho h^3; AmpmSlaveMark), the slaves'
                    // velocity for the particles (0 the master's, its gradient as a hanging node's; 1 the master's, no gradient
                    // term; 2 the master's carried on by its gradient to the slave; AmpmFinish), -, -
    float4 s_press; // ours (F_PRESS): the share of a cell's volume drift (J_c - 1) the projection takes back in a step, the
                    // fill under which a cell is the free surface's (p 0), the pressure-jump stabilisation's delta, -
};

cbuffer AmpmPass : register(b1)
{
    float p_dt;
    uint p_dojb;
    uint p_fresh;
    uint p_it;   // PCG iteration
    uint p_red;  // the operator adds src . ops(src) to cg_dc[p_idx]
    uint p_idx;
    uint p_src;  // the operator's / pull's / push's field (plane)
    uint p_n;    // a count (adds, exports)
};

RWByteAddressBuffer g_grid : register(u0);
RWByteAddressBuffer g_part : register(u1);
RWByteAddressBuffer g_meta : register(u2);
RWByteAddressBuffer g_io : register(u3);    // uploads (new particles) and read-backs (exports)
RWByteAddressBuffer g_solid : register(u4); // the solids' bricks (written in the bridge's frame)
RWByteAddressBuffer g_sort : register(u5);  // the particle sort's histogram, group sums, keys, ranks
RWByteAddressBuffer g_part2 : register(u6); // the sort's destination (the two particle buffers swap after it)
RWByteAddressBuffer g_snap : register(u7);  // the render snapshot (the bridge's frame reads it: splat, solid bricks)

static const float SQRT2 = 1.41421356f;
static const float VISC_DIAG = 5.0f / 27.0f;
static const float GP0 = 0.21132487f; // 0.5 - 0.5 / sqrt(3)
static const float GP1 = 0.78867513f; // 0.5 + 0.5 / sqrt(3)

bool Flag(uint f) { return (s_flags.x & f) != 0; }
float H0() { return s_geo.x; }
int KMAX() { return s_ncell.w; }
uint CAP() { return s_cap.x; }
uint GST() { return s_cap.z; }

// ---------------------------------------------------------------- integer helpers (Python semantics where it matters)
int floordiv(int a, int b)
{
    int q = a / b;
    return (q * b != a && ((a < 0) != (b < 0))) ? q - 1 : q;
}

// ---------------------------------------------------------------- meta buffer
uint CounterAddr(uint i) { return s_meta0.x + i * 4; }
uint ScalarAddr(uint i, uint sub) { return s_meta0.y + (i * SUB + sub) * 4; }
uint Counter(uint i) { return g_meta.Load(CounterAddr(i)); }
float ScalarOne(uint i) { return asfloat(g_meta.Load(ScalarAddr(i, 0))); }

// a reduced scalar: the sum of its slots (every lane of the wave calls it, in uniform control flow: the same sum on
// every wave of the pass)
float ScalarSum(uint i)
{
    uint l = WaveGetLaneIndex();
    float v = l < SUB ? asfloat(g_meta.Load(ScalarAddr(i, l))) : 0.0f;
    return WaveActiveSum(v);
}

void AtomicAddMetaF(uint addr, float v)
{
    if (v == 0.0f)
        return;
    uint old = g_meta.Load(addr);
    [allow_uav_condition] while (true)
    {
        uint prev;
        g_meta.InterlockedCompareExchange(addr, old, asuint(asfloat(old) + v), prev);
        if (prev == old)
            break;
        old = prev;
    }
}

// dst[idx] += c over the wave (the reference's block sum), into the slot of the wave of item `salt` (its loop index)
void BSum(float c, uint idx, uint salt)
{
    float s = WaveActiveSum(c);
    if (WaveIsFirstLane() && s != 0.0f)
        AtomicAddMetaF(ScalarAddr(idx, (salt >> 5) & (SUB - 1)), s);
}

int TileIndex(int3 t) { return (t.x * s_ntiles.y + t.y) * s_ntiles.z + t.z; }
int LevTile(int3 t) { return asint(g_meta.Load(s_meta1.w + TileIndex(t) * 4)); }
// (section 85) the solid bricks by the level that reads them (2026-11-13): a tile of level k lies in the aligned block of
// (2^k)^3 tiles its level's tile covers, and one brick covers that block at that level's cell (5^3 points, h0 2^k apart).
// A request is the block's first tile with k in bits 28 - 31. Bricks per finest tile asked for 512 bricks where one 16 mm
// cell's worth is read: the game's own finish, 24 mL spread over her and the floor, asked for far more than the room
uint AmpmBlockLevel(int3 t) { return (uint)clamp(LevTile(t), 0, KMAX()); }
int3 AmpmBlockOrigin(int3 t, uint k) { return (t >> k) << k; }
int TileFlat(int3 t) { return asint(g_meta.Load(s_meta2.x + TileIndex(t) * 4)); }

// ---------------------------------------------------------------- lattice
float Hk(int k) { return H0() * (float)((int)(1u << k)); }
float Ok(int k) { return s_geo.y * (float)(((int)(1u << k)) - 1); }
float3 NodeX(int k, int3 I) { return Ok(k) + (float3)(I - PAD) * Hk(k); }

int3 TileOf(float3 xp)
{
    int3 t;
    [unroll] for (int a = 0; a < 3; a++)
    {
        int c = clamp((int)floor(xp[a] / H0()), 0, s_ncell[a] - 1);
        t[a] = c / 4;
    }
    return t;
}

void BSpline(float3 xs, out int3 base, out float3 fx, out float3 w[3])
{
    base = (int3)floor(xs - 0.5f);
    fx = xs - (float3)base;
    w[0] = 0.5f * (1.5f - fx) * (1.5f - fx);
    w[1] = 0.75f - (fx - 1.0f) * (fx - 1.0f);
    w[2] = 0.5f * (fx - 0.5f) * (fx - 0.5f);
}

int3 Off27(int o) { return int3(o / 9, (o / 3) % 3, o % 3); }
// ours (2026-11-17): a slave node (G_ACT 2 + the code of its master's offset, AmpmSlaveMark) and its master; Eff: the node
// that holds I's degree of freedom - its master for a slave, I itself otherwise (hanging nodes' parents can be slaves)
// (the offset within +-2 on each axis: 125 codes; an isolated sparse node's master can be two nodes away)
int3 MasterOff(int act)
{
    int c = act - 2;
    return int3(c / 25, (c / 5) % 5, c % 5) - 2;
}
int OffCode(int3 o) { return (o.x + 2) * 25 + (o.y + 2) * 5 + (o.z + 2); }
float W27(float3 w[3], int3 o) { return w[o.x].x * w[o.y].y * w[o.z].z; }

// two-scale parent c (0..7, x the highest bit) of storage node I on level k: its storage index on level k + 1, weight,
// offset x_J - x_j
void Parent(int k, int3 I, int c, out int3 P, out float w, out float3 d)
{
    float h = Hk(k);
    w = 1.0f;
    [unroll] for (int a = 0; a < 3; a++)
    {
        int i = I[a] - PAD;
        int p0 = floordiv(i + 1, 2);
        float w0 = (i % 2 != 0) ? 0.75f : 0.25f;
        int ca = (c >> (2 - a)) & 1;
        int Pa = p0 + ca;
        float wa = ca == 1 ? 1.0f - w0 : w0;
        P[a] = Pa + PAD;
        w *= wa;
        d[a] = h * (2.0f * (float)Pa - (float)i - 1.5f);
    }
}

// ---------------------------------------------------------------- grid storage
uint BlockLinear(int3 B) { return (uint)((B.x * s_nb.y + B.y) * s_nb.z + B.z); }
bool InStorage(int3 I) { return all(I >= 0) && all(I < 4 * s_nb.xyz); }

// slot of the level-k block holding storage node I; EMPTY (0) when not listed. Slots here are list index + 1.
uint SlotOf(int k, int3 I)
{
    if (!InStorage(I))
        return EMPTY;
    return g_meta.Load(s_meta0.z + ((uint)k * (uint)s_ntiles.w + BlockLinear(I >> 2)) * 4);
}
uint LocalOf(int3 I)
{
    int3 l = I & 3;
    return (uint)(l.x * 16 + l.y * 4 + l.z);
}
uint GAddr(uint slot1, uint c, uint plane) { return (((plane * CAP()) + (slot1 - 1)) * 64 + c) * 4; }

struct NodeRef
{
    uint slot1; // slot + 1, 0: not listed
    uint c;
    int k;      // level (the fixed-point scales)
};

NodeRef Ref(int k, int3 I)
{
    NodeRef r;
    r.slot1 = SlotOf(k, I);
    r.c = LocalOf(I);
    r.k = k;
    return r;
}

float GL(NodeRef n, uint plane) { return n.slot1 == EMPTY ? 0.0f : asfloat(g_grid.Load(GAddr(n.slot1, n.c, plane))); }
float3 GL3(NodeRef n, uint plane) { return float3(GL(n, plane), GL(n, plane + 1), GL(n, plane + 2)); }
float3x3 GL9(NodeRef n, uint plane)
{
    float3x3 m;
    [unroll] for (int i = 0; i < 3; i++)
        [unroll] for (int j = 0; j < 3; j++)
            m[i][j] = GL(n, plane + 3 * i + j);
    return m;
}
int GLI(NodeRef n, uint plane) { return n.slot1 == EMPTY ? 0 : asint(g_grid.Load(GAddr(n.slot1, n.c, plane))); }
// (Eff: see MasterOff)
int3 Eff(int k, int3 I)
{
    int a = GLI(Ref(k, I), G_ACT);
    return a >= 2 ? I + MasterOff(a) : I;
}

void BadWrite()
{
    uint o;
    g_meta.InterlockedAdd(CounterAddr(C_BADWRITE), 1, o);
}

void GS(NodeRef n, uint plane, float v)
{
    if (n.slot1 == EMPTY)
    {
        BadWrite();
        return;
    }
    g_grid.Store(GAddr(n.slot1, n.c, plane), asuint(v));
}
void GS3(NodeRef n, uint plane, float3 v)
{
    if (n.slot1 == EMPTY)
    {
        BadWrite();
        return;
    }
    [unroll] for (int a = 0; a < 3; a++)
        g_grid.Store(GAddr(n.slot1, n.c, plane + a), asuint(v[a]));
}
void GS9(NodeRef n, uint plane, float3x3 m)
{
    if (n.slot1 == EMPTY)
    {
        BadWrite();
        return;
    }
    [unroll] for (int i = 0; i < 3; i++)
        [unroll] for (int j = 0; j < 3; j++)
            g_grid.Store(GAddr(n.slot1, n.c, plane + 3 * i + j), asuint(m[i][j]));
}
void GSI(NodeRef n, uint plane, int v)
{
    if (n.slot1 == EMPTY)
    {
        BadWrite();
        return;
    }
    g_grid.Store(GAddr(n.slot1, n.c, plane), asuint(v));
}

// ---- fixed-point planes
uint XAddr(NodeRef n, uint xp) { return s_meta2.y + (((xp * CAP()) + (n.slot1 - 1)) * 64 + n.c) * 8; }

// the field's magnitude on level k (crude: a million times it fits)
float XBase(uint xp, int k)
{
    float h = Hk(k);
    float h3 = h * h * h;
    float rho = s_phys.w;
    if (xp == X_M)
        return rho * h3;
    if (xp < X_B)
        return 10.0f * rho * h3; // momentum
    if (xp < X_F)
        return 10.0f * rho * h * h; // momentum packet sum N m C
    if (xp < X_MM)
        return 1.0e6f * h * h; // MLS force
    if (xp < X_CW)
        return 1.0e6f * h; // force packet
    if (xp <= X_CV0)
        return h3; // volumes
    if (xp == X_CP)
        return 1.0e6f * h3; // V p
    if (xp == X_CMU)
        return 100.0f * h3; // V mu
    if (xp < X_DG)
        return 1.0e6f * h * h; // cell pressure force
    if (xp < X_JV)
        return 1.0e4f * h; // Jacobi diagonal
    return h3; // the J-bar volumes
}
float XScale(uint xp, int k) { return 9.2e12f / XBase(xp, k); }

float GLX(NodeRef n, uint xp)
{
    if (n.slot1 == EMPTY)
        return 0.0f;
    return (float)g_grid.Load<int64_t>(XAddr(n, xp)) / XScale(xp, n.k);
}
float3 GLX3(NodeRef n, uint xp) { return float3(GLX(n, xp), GLX(n, xp + 1), GLX(n, xp + 2)); }
float3x3 GLX9(NodeRef n, uint xp)
{
    float3x3 m;
    [unroll] for (int i = 0; i < 3; i++)
        [unroll] for (int j = 0; j < 3; j++)
            m[i][j] = GLX(n, xp + 3 * i + j);
    return m;
}

// ours (2026-11-17, the polymer under B, F_SLAVEGRAD): a slave's degrees of freedom - v_s = v_m + (grad v)_m (x_s - x_m), the
// gradient along each axis the slave is off its master by: central over the master's true neighbours on both sides, or
// one-sided over the one beyond it (G_G + 1: 2 bits an axis, 2 central, 1 one-sided, 0 none: AmpmSlaveClaim / Decide).
// The weights sum to 1 and reproduce position (sum W x_j = x_s): a uniform motion gives the slave no gradient, a linear one
// its own value, and the pushes with the same weights (P^T) keep the momentum. A slave equal to its master (one weight 1)
// had the whole region it hangs on move as one: a stretching thread's velocity in steps, the polymer stretched only at the
// steps (the 0.5 mm spurt with lambda 50 ms: 21 % of its volume torn off, 1.6 % without slaves)
int SlaveParents(int k, int3 I, int act, out int3 P[7], out float W[7])
{
    int3 off = MasterOff(act);
    int3 m = I + off;
    [unroll] for (int i = 0; i < 7; i++)
    {
        P[i] = m;
        W[i] = 0.0f;
    }
    W[0] = 1.0f;
    if (!Flag(F_SLAVEGRAD))
        return 1;
    uint code = (uint)GL(Ref(k, I), G_G + 1);
    int c = 1;
    [unroll] for (int a = 0; a < 3; a++)
    {
        uint ca = (code >> (2 * a)) & 3u;
        if (off[a] == 0 || ca == 0u)
            continue;
        int3 e = int3(0, 0, 0);
        e[a] = off[a] > 0 ? 1 : -1;
        float t = (float)abs(off[a]);
        if (ca == 2u)
        {
            // v_m - |off| / 2 (v_far - v_near)
            P[c] = m + e;
            W[c] = -0.5f * t;
            c++;
            P[c] = m - e;
            W[c] = 0.5f * t;
            c++;
        }
        else
        {
            // v_m - |off| (v_far - v_m)
            P[c] = m + e;
            W[c] = -t;
            c++;
            W[0] += t;
        }
    }
    return c;
}

// the degrees of freedom behind node P of level k as a hanging node's parent: a slave's (SlaveParents), else P itself. The
// hanging nodes' pushes land on P before the slaves are known and go on with the slave's move by its weights: their pulls
// take the same weights (with the master alone the pull and the push of a node hanging on a slave parted - the budget's
// momentum off by 2e-4 to 0.28, 2026-11-17's first try)
int ExpandEff(int k, int3 P, out int3 Q[7], out float W[7])
{
    int a = GLI(Ref(k, P), G_ACT);
    if (a >= 2)
        return SlaveParents(k, P, a, Q, W);
    [unroll] for (int i = 0; i < 7; i++)
    {
        Q[i] = P;
        W[i] = 0.0f;
    }
    W[0] = 1.0f;
    return 1;
}

int64_t ToFixed(float v, uint xp, int k) { return (int64_t)round(clamp(v * XScale(xp, k), -9.0e18f, 9.0e18f)); }

void GAX(NodeRef n, uint xp, float v)
{
    if (v == 0.0f)
        return;
    if (n.slot1 == EMPTY)
    {
        BadWrite();
        return;
    }
    g_grid.InterlockedAdd64(XAddr(n, xp), ToFixed(v, xp, n.k));
}
void GAX3(NodeRef n, uint xp, float3 v)
{
    [unroll] for (int a = 0; a < 3; a++)
        GAX(n, xp + a, v[a]);
}
void GAX9(NodeRef n, uint xp, float3x3 m)
{
    [unroll] for (int i = 0; i < 3; i++)
        [unroll] for (int j = 0; j < 3; j++)
            GAX(n, xp + 3 * i + j, m[i][j]);
}
void GSX(NodeRef n, uint xp, float v)
{
    if (n.slot1 == EMPTY)
    {
        BadWrite();
        return;
    }
    g_grid.Store<int64_t>(XAddr(n, xp), ToFixed(v, xp, n.k));
}
void GSX3(NodeRef n, uint xp, float3 v)
{
    [unroll] for (int a = 0; a < 3; a++)
        GSX(n, xp + a, v[a]);
}

// ---- float compare-and-swap add (only the hanging nodes' operator pushes: few, rarely contended)
void GAddAt(uint addr, float v)
{
    if (v == 0.0f)
        return;
    uint old = g_grid.Load(addr);
    [allow_uav_condition] while (true)
    {
        uint prev;
        g_grid.InterlockedCompareExchange(addr, old, asuint(asfloat(old) + v), prev);
        if (prev == old)
            break;
        old = prev;
    }
}
void GA(NodeRef n, uint plane, float v)
{
    if (v == 0.0f)
        return;
    if (n.slot1 == EMPTY)
    {
        BadWrite();
        return;
    }
    GAddAt(GAddr(n.slot1, n.c, plane), v);
}
void GA3(NodeRef n, uint plane, float3 v)
{
    [unroll] for (int a = 0; a < 3; a++)
        GA(n, plane + a, v[a]);
}
void GA9(NodeRef n, uint plane, float3x3 m)
{
    [unroll] for (int i = 0; i < 3; i++)
        [unroll] for (int j = 0; j < 3; j++)
            GA(n, plane + 3 * i + j, m[i][j]);
}

// the block list: (level, block) of entry g
int4 Gbl(uint g) { return asint(g_meta.Load4(s_meta1.y + g * 16)); }
int4 Hgl(uint g) { return asint(g_meta.Load4(s_meta1.z + g * 16)); }
uint NAll() { return min(Counter(C_NALL), CAP()); }
uint NHall() { return min(Counter(C_NHALL), CAP()); }

void NodeOf(int4 e, uint c, out int k, out int3 I)
{
    k = e.x;
    I = e.yzw * 4 + int3((int)(c >> 4), (int)((c >> 2) & 3), (int)(c & 3));
}

// node q & 63 of list entry q >> 6 (its slot)
NodeRef ListNode(uint q, out int k, out int3 I)
{
    NodeOf(Gbl(q >> 6), q & 63, k, I);
    NodeRef n;
    n.slot1 = (q >> 6) + 1;
    n.c = q & 63;
    n.k = k;
    return n;
}

// ---------------------------------------------------------------- particles
uint PAddr(uint plane, uint p) { return (plane * s_cap.w + p) * 4; }
float PL(uint plane, uint p) { return asfloat(g_part.Load(PAddr(plane, p))); }
int PLI(uint plane, uint p) { return asint(g_part.Load(PAddr(plane, p))); }
float3 PL3(uint plane, uint p) { return float3(PL(plane, p), PL(plane + 1, p), PL(plane + 2, p)); }
float3x3 PL9(uint plane, uint p)
{
    float3x3 m;
    [unroll] for (int i = 0; i < 3; i++)
        [unroll] for (int j = 0; j < 3; j++)
            m[i][j] = PL(plane + 3 * i + j, p);
    return m;
}
void PS(uint plane, uint p, float v) { g_part.Store(PAddr(plane, p), asuint(v)); }
void PSI(uint plane, uint p, int v) { g_part.Store(PAddr(plane, p), asuint(v)); }
void PS3(uint plane, uint p, float3 v)
{
    [unroll] for (int a = 0; a < 3; a++)
        PS(plane + a, p, v[a]);
}
void PS9(uint plane, uint p, float3x3 m)
{
    [unroll] for (int i = 0; i < 3; i++)
        [unroll] for (int j = 0; j < 3; j++)
            PS(plane + 3 * i + j, p, m[i][j]);
}
// a symmetric tensor in six planes: xx yy zz xy xz yz
float3x3 PL6(uint plane, uint p)
{
    float xx = PL(plane, p), yy = PL(plane + 1, p), zz = PL(plane + 2, p);
    float xy = PL(plane + 3, p), xz = PL(plane + 4, p), yz = PL(plane + 5, p);
    return float3x3(xx, xy, xz, xy, yy, yz, xz, yz, zz);
}
void PS6(uint plane, uint p, float3x3 m)
{
    PS(plane, p, m[0][0]);
    PS(plane + 1, p, m[1][1]);
    PS(plane + 2, p, m[2][2]);
    PS(plane + 3, p, 0.5f * (m[0][1] + m[1][0]));
    PS(plane + 4, p, 0.5f * (m[0][2] + m[2][0]));
    PS(plane + 5, p, 0.5f * (m[1][2] + m[2][1]));
}

// ---------------------------------------------------------------- small linear algebra
float3x3 Ident() { return float3x3(1, 0, 0, 0, 1, 0, 0, 0, 1); }
float Trace(float3x3 m) { return m[0][0] + m[1][1] + m[2][2]; }
float FrobSq(float3x3 m) { return dot(m[0], m[0]) + dot(m[1], m[1]) + dot(m[2], m[2]); }
float3x3 Outer(float3 a, float3 b) { return float3x3(a.x * b, a.y * b, a.z * b); }
float3x3 Inverse(float3x3 m)
{
    // adjugate / determinant (Taichi's inverse)
    float3x3 a;
    a[0][0] = m[1][1] * m[2][2] - m[2][1] * m[1][2];
    a[0][1] = m[2][1] * m[0][2] - m[0][1] * m[2][2];
    a[0][2] = m[0][1] * m[1][2] - m[1][1] * m[0][2];
    a[1][0] = m[2][0] * m[1][2] - m[1][0] * m[2][2];
    a[1][1] = m[0][0] * m[2][2] - m[2][0] * m[0][2];
    a[1][2] = m[1][0] * m[0][2] - m[0][0] * m[1][2];
    a[2][0] = m[1][0] * m[2][1] - m[2][0] * m[1][1];
    a[2][1] = m[2][0] * m[0][1] - m[0][0] * m[2][1];
    a[2][2] = m[0][0] * m[1][1] - m[1][0] * m[0][1];
    float det = m[0][0] * a[0][0] + m[0][1] * a[1][0] + m[0][2] * a[2][0];
    return a * (1.0f / det);
}
float3 Spin(float3x3 C, float3x3 Q)
{
    float3x3 M = mul(C, Q);
    return float3(M[2][1] - M[1][2], M[0][2] - M[2][0], M[1][0] - M[0][1]);
}
float3x3 Skew(float3 w) { return float3x3(0.0f, -w.z, w.y, w.z, 0.0f, -w.x, -w.y, w.x, 0.0f); }
float3 Respin(float3x3 C, float3 W, float3x3 Dold, float3x3 Dnew)
{
    float3x3 A = Trace(Dnew) * Ident() - Dnew;
    float3 rhs = Spin(C + Skew(W), Dold) - Spin(C, Dnew);
    return mul(Inverse(A), rhs);
}

// ---------------------------------------------------------------- solids (ours): signed distance in bricks per tile
// A brick (512 words) holds at the tile's 5^3 level-0 corner lattice (spacing h0) the distance and the surface's velocity
// (4 words a point) and, at word 500, the surface profile's calibrated contact cosine; trilinear inside the tile. Tiles
// without a brick are free space (distance +large). The bridge's frame traces them (LiquidAmpmBricks).
static const float FAR = 1.0e3f;
#define BRICK_WORDS 512

float4 BrickPoint(uint brick, int3 c)
{
    return asfloat(g_solid.Load4(s_solid1.y + (brick * BRICK_WORDS + (uint)((c.x * 5 + c.y) * 5 + c.z) * 4) * 4));
}

// distance and its gradient at x (domain coordinates), the surface's velocity and contact cosine
float SolidPhiV(float3 x, out float3 n, out float cosw, out float3 vw)
{
    n = float3(0, 1, 0);
    cosw = s_wall.x;
    vw = 0;
    if (!Flag(F_SOLIDS))
        return FAR;
    float3 xs = x / H0();
    int3 cell = (int3)floor(xs);
    int3 t = clamp(cell >> 2, 0, s_ntiles.xyz - 1);
    uint b1 = g_solid.Load(s_solid1.x + TileIndex(t) * 4);
    if (b1 == 0)
        return FAR;
    uint brick = b1 - 1;
    // its lattice: its level's cell (word 505: the level; it spans the block of (2^k)^3 tiles the tile is in)
    uint k = min(g_solid.Load(s_solid1.y + (brick * BRICK_WORDS + 505) * 4), 3u);
    float3 xk = x / (H0() * (float)(1u << k));
    int3 tk = t >> k;
    int3 lc = clamp((int3)floor(xk) - tk * 4, 0, 3);
    float3 f = saturate(xk - (float3)(tk * 4 + lc));
    float v[8];
    float3 vv = 0;
    [unroll] for (int i = 0; i < 8; i++)
    {
        int3 o = int3(i >> 2, (i >> 1) & 1, i & 1);
        float4 bp = BrickPoint(brick, lc + o);
        v[i] = bp.x;
        float wt = (o.x ? f.x : 1.0f - f.x) * (o.y ? f.y : 1.0f - f.y) * (o.z ? f.z : 1.0f - f.z);
        vv += wt * bp.yzw;
    }
    vw = vv;
    float x00 = lerp(v[0], v[4], f.x), x01 = lerp(v[1], v[5], f.x), x10 = lerp(v[2], v[6], f.x), x11 = lerp(v[3], v[7], f.x);
    float y0 = lerp(x00, x10, f.y), y1 = lerp(x01, x11, f.y);
    float phi = lerp(y0, y1, f.z);
    float3 g;
    g.x = lerp(lerp(v[4] - v[0], v[6] - v[2], f.y), lerp(v[5] - v[1], v[7] - v[3], f.y), f.z);
    g.y = lerp(lerp(v[2] - v[0], v[6] - v[4], f.x), lerp(v[3] - v[1], v[7] - v[5], f.x), f.z);
    g.z = lerp(lerp(v[1] - v[0], v[5] - v[4], f.x), lerp(v[3] - v[2], v[7] - v[6], f.x), f.y);
    float gl = length(g);
    n = gl > 1e-12f ? g / gl : float3(0, 1, 0);
    cosw = asfloat(g_solid.Load(s_solid1.y + (brick * BRICK_WORDS + 500) * 4));
    // ours (2026-11-17): the solid where it is at this chunk's time, not where it was when the bridge's frame traced it -
    // moved on by its own velocity over the bricks' age (s_solid.y), to first order: a surface moving towards x by vw.n
    // over that time is that much nearer. The bricks come from a frame one to three frames before the chunk (they wait
    // for the frame that built them to finish); her hips in the thrusting loop move at some 0.3 - 0.4 m/s, so the liquid
    // lay on her body where it had been 2 - 4 cm before - dragged along after her (a live test, 2026-11-14)
    phi -= dot(n, vw) * s_solid.y;
    return phi;
}

float SolidPhi(float3 x, out float3 n, out float cosw)
{
    float3 vw;
    return SolidPhiV(x, n, cosw, vw);
}

// the box faces' wall band test, per component (the reference's walls)
bool BoxLow(float3 xn, float hk, int a) { return xn[a] < hk; }
bool BoxHigh(float3 xn, float hk, int a) { return xn[a] > s_hi[a] - hk; }

// ours (2026-11-18, strings and hanging drops, F_ADHERE): the most a wetted solid's band node can be pulled back from
// leaving the surface in a step, as a velocity (m/s). Without it the walls only stopped liquid coming in: a plate drawn
// away left its liquid behind at once (the bridge case, 2026-11-17: every polymer setting "broke" at a 6 mm gap, the
// liquid on the lower plate, none on the upper), and nothing held a drop under a nipple. A wetted surface does not let go
// of its liquid as a whole; separating them takes Dupre's work of adhesion W_a = gamma (1 + cos theta) against the
// liquid's own W_c = 2 gamma, so the surface holds the liquid by the liquid's own tension (the solver's p_min, the bulk's
// limit) times W_a / W_c = (1 + cos theta) / 2 over the node's share of the surface, h^2 times its filling: a drop then
// thins and pinches off within itself, as a real one does, and a fully non-wetting surface (theta 180) holds nothing as
// before. The impulse is the wall's (the walls' sum)
float WallHold(NodeRef nr, float hk, float m, float dt)
{
    if (!Flag(F_ADHERE) || nr.slot1 == EMPTY || m <= 0.0f || s_phys.z >= 0.0f)
        return 0.0f;
    float wr = saturate(0.5f * (1.0f + GL(nr, G_CW)));
    float fill = min(m / max(s_phys.w * hk * hk * hk, 1e-30f), 1.0f);
    return (-s_phys.z) * wr * hk * hk * fill * dt / m;
}

// the walls on a node's velocity after the solve (or the explicit update): box faces as the reference, then a solid's band
float3 WallVelocity(float3 xn, float hk, float3 vn, NodeRef nr, float m, float dt)
{
    float3 vb = vn;
    [unroll] for (int a = 0; a < 3; a++)
    {
        if (BoxLow(xn, hk, a) && vb[a] < 0.0f)
            vb[a] = 0.0f;
        if (BoxHigh(xn, hk, a) && vb[a] > 0.0f)
            vb[a] = 0.0f;
    }
    if (Flag(F_WALLDRAG))
    {
        float s_ = s_wall.z;
        float3 o = vb;
        [unroll] for (int a = 0; a < 3; a++)
        {
            if (xn[a] < hk || xn[a] > s_hi[a] - hk)
            {
                [unroll] for (int b = 0; b < 3; b++)
                    if (b != a)
                        o[b] = o[b] * s_;
            }
        }
        vb = o;
    }
    if (Flag(F_SOLIDS) && nr.slot1 != EMPTY)
    {
        float phi = GL(nr, G_PHI);
        if (phi < hk)
        {
            // relative to the surface (a moving body takes its liquid along)
            float3 n = GL3(nr, G_NRM);
            float3 vw = GL3(nr, G_VW);
            float3 vr = vb - vw;
            float vnn = dot(vr, n);
            float3 vt = vr - vnn * n;
            if (vnn < 0.0f)
                vnn = 0.0f;
            // (F_ADHERE) a wetted surface holds back as much of the leaving as its hold allows
            vnn = max(vnn - WallHold(nr, hk, m, dt), 0.0f);
            if (Flag(F_WALLDRAG))
                vt *= s_wall.z;
            vb = vw + vt + vnn * n;
        }
    }
    return vb;
}

// ---------------------------------------------------------------- block lists
void Touch(int k, int3 I)
{
    int3 B = I >> 2;
    if (any(B < 0) || any(B >= s_nb.xyz))
    {
        BadWrite();
        return;
    }
    uint L = BlockLinear(B);
    uint wa = s_meta0.w + ((uint)k * (uint)s_nb.w + (L >> 5)) * 4;
    uint bit = 1u << (L & 31);
    if ((g_meta.Load(wa) & bit) == 0)
    {
        uint old;
        g_meta.InterlockedOr(wa, bit, old);
        if ((old & bit) == 0)
        {
            uint kb;
            g_meta.InterlockedAdd(CounterAddr(C_NBLK + k), 1, kb);
            if (kb < s_cap.y)
            {
                uint g;
                g_meta.InterlockedAdd(CounterAddr(C_NALL), 1, g);
                if (g < CAP())
                {
                    g_meta.Store4(s_meta1.y + g * 16, asuint(int4(k, B)));
                    g_meta.Store(s_meta0.z + ((uint)k * (uint)s_ntiles.w + L) * 4, g + 1);
                }
                else
                {
                    uint o;
                    g_meta.InterlockedMax(CounterAddr(C_POOLOVF), g + 1, o);
                }
            }
            else
            {
                uint o;
                g_meta.InterlockedMax(CounterAddr(C_BLKOVF + k), kb + 1, o);
            }
        }
    }
}

bool Listed(int k, int3 I)
{
    int3 B = I >> 2;
    if (any(B < 0) || any(B >= s_nb.xyz))
        return false;
    uint L = BlockLinear(B);
    return ((g_meta.Load(s_meta0.w + ((uint)k * (uint)s_nb.w + (L >> 5)) * 4) >> (L & 31)) & 1) != 0;
}

void Hang(int k, int3 I)
{
    int3 B = I >> 2;
    uint L = BlockLinear(B);
    uint wa = s_meta1.x + ((uint)k * (uint)s_nb.w + (L >> 5)) * 4;
    uint bit = 1u << (L & 31);
    if ((g_meta.Load(wa) & bit) == 0)
    {
        uint old;
        g_meta.InterlockedOr(wa, bit, old);
        if ((old & bit) == 0)
        {
            uint g;
            g_meta.InterlockedAdd(CounterAddr(C_NHALL), 1, g);
            if (g < CAP())
                g_meta.Store4(s_meta1.z + g * 16, asuint(int4(k, B)));
        }
    }
}

void TouchRange(int k, int3 lo, int3 hi)
{
    int3 B0 = lo >> 2, B1 = hi >> 2;
    [unroll] for (int o = 0; o < 8; o++)
    {
        int3 B = B0 + int3(o >> 2, (o >> 1) & 1, o & 1);
        if (all(B <= B1))
            Touch(k, B * 4);
    }
}

// ---------------------------------------------------------------- wave segments (the reference's warp P2G)
// lanes whose particles share (level, base node) and are contiguous form a run; the head lane gets the run's sums
struct Seg
{
    uint lane, head, last;
};

Seg WaveSeg(int e, int3 b)
{
    Seg s;
    uint lane = WaveGetLaneIndex();
    uint nl = WaveGetLaneCount();
    int pe = WaveReadLaneAt(e, lane == 0 ? 0 : lane - 1);
    int p0 = WaveReadLaneAt(b.x, lane == 0 ? 0 : lane - 1);
    int p1 = WaveReadLaneAt(b.y, lane == 0 ? 0 : lane - 1);
    int p2 = WaveReadLaneAt(b.z, lane == 0 ? 0 : lane - 1);
    uint head = (lane == 0 || pe != e || p0 != b.x || p1 != b.y || p2 != b.z) ? 1u : 0u;
    uint4 hm = WaveActiveBallot(head != 0);
    // the next head above this lane (lanes up to 64: two words)
    uint last = nl - 1;
    uint lo = hm.x, hi = hm.y;
    uint n1 = lane + 1;
    uint found = 0xFFFFFFFFu;
    if (n1 < 32)
    {
        uint a = lo >> n1;
        if (n1 < 32 && a != 0)
            found = n1 + firstbitlow(a);
        else if (hi != 0)
            found = 32 + firstbitlow(hi);
    }
    else if (n1 < 64)
    {
        uint a = hi >> (n1 - 32);
        if (a != 0)
            found = n1 + firstbitlow(a);
    }
    if (found != 0xFFFFFFFFu && found < nl)
        last = found - 1;
    s.lane = lane;
    s.head = head;
    s.last = last;
    return s;
}

float WaveSuffix(float v, Seg s)
{
    // segmented suffix sum over [lane, last]: the head ends with the run's total
    [unroll] for (uint k = 0; k < 6; k++)
    {
        uint off = 1u << k;
        float t = WaveReadLaneAt(v, min(s.lane + off, WaveGetLaneCount() - 1));
        if (s.lane + off <= s.last)
            v += t;
    }
    return v;
}
