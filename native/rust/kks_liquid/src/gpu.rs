//! What the host shares with native/Liquid.hlsl (keep in step: the tests read the shader's constants back), the VRAM
//! tiers' caps and the memory ledger's categories.

use windows::Win32::Graphics::Dxgi::Common::{DXGI_FORMAT, DXGI_FORMAT_R16G16B16A16_FLOAT, DXGI_FORMAT_R8G8B8A8_UNORM};

// ---- shared with Liquid.hlsl
pub const HASH_SIZE: u32 = 131072;
pub const SCAN_BLOCK: u32 = 2048;
pub const SCAN_BLOCKS: u32 = HASH_SIZE / SCAN_BLOCK;
pub const MESH_TABLE_SIZE: u32 = 4096;
pub const MAX_TYPES: usize = 16;
pub const MAX_PROFILES: usize = 32;
pub const MAX_BOXES: usize = 8;
pub const MAX_EMITTERS: usize = 16; // per substep
pub const MAX_SUBSTEPS: u32 = 32; // a layer's most a frame: the fine layer's 960 Hz down to 30 frames a second
pub const SLOTS: usize = 3; // the bridge's frame slots (FrameSlots)
pub const GROUP: u32 = 64;
/// (design section 68) a team kernel's threads a particle and a group (Liquid.hlsl TEAM, TEAM_GROUP)
pub const TEAM: u32 = 32;
pub const TEAM_GROUP: u32 = 256;
pub const COUNTER_BYTES: u64 = 200;
pub const NO_SLOT: u32 = 0xFFFF_FFFF;
/// timestamps per frame: begin, after the frame start, per coarse substep (sort, solve, collisions, viscosity), the fine
/// layer's start and end, after the wetness atlas, after the debug points
/// the fine layer's stages, timed as the coarse layer's are (after its frame start, per substep: sort and the walls, the
/// solve, collisions, the rest): from here
pub const STAMP_FINE_STAGES: u32 = 2 + 4 * MAX_SUBSTEPS;
pub const STAMPS_PER_FRAME: u32 = 6 + 4 * MAX_SUBSTEPS + (2 + 4 * MAX_SUBSTEPS);
pub const STAMP_FINE: u32 = STAMPS_PER_FRAME - 4;
pub const STAMP_ATLAS: u32 = STAMPS_PER_FRAME - 2;
/// The particles' layers (docs/liquid, the design, section 16): 0 the scene's spacing (5 mm), 1 the fine one (1.5 mm by
/// default) for small amounts of thick liquid; each its own solve, the same kernels
pub const LAYERS: usize = 2;
pub const LAYER_COARSE: usize = 0;
pub const LAYER_FINE: usize = 1;
/// a liquid type or an emitter asking for this spacing or less goes into the fine layer
pub const FINE_SPACING_MOST: f32 = 0.0025;
// P1, the wetness atlas
pub const DEPOSIT_SIZE: u32 = 65536; // this frame's deposits
pub const DEPOSIT_STRIDE: u64 = 32; // bytes a deposit: texel + 1, clear, turbid, soak, the columns' footprint weights
pub const MAX_RECTS: u32 = 1024; // meshes with a rectangle
pub const REQUEST_BYTES: u64 = 256; // Requests: a count and 63 mesh ids
pub const RECT_TILE: u32 = 16; // rectangles start and end on 16-texel tiles (the update's tile map)
pub const RECT_UV_COVER: f32 = 0.7; // how much of its uv square a mesh's islands cover (for the texel density)
/// per geometry record of the frame, for the ray tracing's hits (heap slot liquid + 3): 2 float4 each, (uv scale xy,
/// offset zw) and (uv set, encoding, profile, 0)
pub const MAX_WET_RECORDS: u32 = 16384;

// P1b, the film flow: FilmTiles in Liquid.hlsl ([0] active tiles, [4] the indirect dispatch, per tile its wet flag and slot,
// then the active list) and the work buffer Film (3 float4 per active texel)
pub const FILM_MAX_TILES: u64 = 65536; // a 4096 atlas
pub const FILM_WET_AT: u64 = 16;
pub const FILM_SLOT_AT: u64 = FILM_WET_AT + FILM_MAX_TILES * 4;
pub const FILM_LIST_AT: u64 = FILM_SLOT_AT + FILM_MAX_TILES * 4;
pub const FILM_MAX_LIST: u64 = 4096; // the high tier's most flowing tiles
/// drops made from films: a count (16 bytes), then FILM_MAX_SPAWNS particles (64 bytes each)
pub const FILM_SPAWN_AT: u64 = FILM_LIST_AT + FILM_MAX_LIST * 4;
pub const FILM_MAX_SPAWNS: u32 = 256;
pub const FILM_TILES_BYTES: u64 = FILM_SPAWN_AT + 16 + FILM_MAX_SPAWNS as u64 * 64;
pub const FILM_TEXEL_BYTES: u64 = 48;
pub const FILM_WET_MICROMETRES: f32 = 0.5; // a tile with more film than this flows
pub const FILM_SUBSTEP: f64 = 0.004; // s: the film's explicit substep aimed at (at most 16 an update)

/// Counters in Liquid.hlsl (4 bytes each)
pub mod counter {
    pub const ALIVE: usize = 0;
    pub const EMITTED: usize = 1;
    pub const FREE: usize = 2;
    pub const ATTACHED: usize = 3;
    pub const PUSHED: usize = 4;
    pub const INSIDE: usize = 5;
    pub const FLOATING: usize = 6;
    pub const HITS: usize = 7;
    pub const ATTACHED_NEW: usize = 8;
    pub const DETACHED: usize = 9;
    pub const DIED: usize = 10;
    pub const MAX_CELL: usize = 11;
    pub const DROPPED: usize = 12;
    pub const CROSSINGS: usize = 13;
    pub const FASTEST: usize = 14; // mm/s
    pub const SOURCE: usize = 15;
    // why attached particles let go (together DETACHED), the films they left
    pub const DETACH_EDGE: usize = 16; // the surface fell away under it (an edge)
    pub const DETACH_PULLED: usize = 17; // pulled off (the surface's acceleration, gravity, past the adhesion)
    pub const DETACH_INSIDE: usize = 18; // let go inside a closed mesh
    pub const TRAIL_COLUMNS: usize = 19; // columns that left film this frame
    pub const TRAIL_NL: usize = 20; // that film, nanolitres
    pub const FILM_GONE: usize = 21; // columns that became film entirely
    pub const HANDED_OVER: usize = 22; // a coarse liquid's particles that landed in the fine layer, to the coarse one
    pub const FREE_TOUCHING: usize = 23; // free particles with free ones round them: a body of liquid in the air (a stream, a splash)
    // the deposits' columns this frame (the film behind them): placed on the atlas, receding at their back, leaving the
    // yield residue; their heights (um) and speeds (mm/s) summed; the trail before the strip (nanolitres)
    pub const DEPOSIT_COLUMNS: usize = 24;
    pub const DEPOSIT_RECEDES: usize = 25;
    pub const DEPOSIT_RESIDUE: usize = 26;
    pub const DEPOSIT_HEIGHT_UM: usize = 27;
    pub const DEPOSIT_SPEED_MM: usize = 28;
    pub const DEPOSIT_TRAIL_NL: usize = 29;
    pub const DEPOSIT_UNPLACED: usize = 30; // attached columns the atlas has no place for (no rectangle, no uv there)
    // the volume ledger, nanolitres (design section 41): the living particles, what died this frame; on an atlas update the
    // films, what the materials soaked up, the dry residue, what evaporated since the last update
    pub const VOLUME_NL: usize = 31;
    pub const DIED_NL: usize = 32;
    pub const FILM_NL: usize = 33;
    pub const SOAKED_NL: usize = 34;
    pub const RESIDUE_NL: usize = 35;
    pub const EVAPORATED_NL: usize = 36;
    pub const LAND_BODY: usize = 37; // columns landed this frame on a closed mesh (a character's body, face)
    pub const LAND_PARTS: usize = 38; // on a character's other parts (hair, clothes, accessories)
    pub const LAND_ROOM: usize = 39; // on the room
    pub const SURFACE_FASTEST: usize = 40; // GPU: dm/s << 23 | record; published: the speed in mm/s (STAT_SURFACE_MESH: whose)
    pub const LAND_PASSED: usize = 41; // landed on a record flagged passed through (a hidden character's)
    pub const LAND_UNKNOWN: usize = 42; // on a record the tables do not know
    pub const LAND_ROOM_MESH: usize = 43; // an example mesh (renderer id, raw bits) landed on in the room
    pub const LAND_PARTS_MESH: usize = 44; // an example mesh landed on among characters' other parts
    pub const SOLID_UNSEEN: usize = 45; // closed meshes taken as solid that the liquid's rays do not meet (section 55)
    pub const SOLID_UNSEEN_MESH: usize = 46; // one of them (renderer id, raw bits)
    pub const DETACH_LOST: usize = 47; // let go: its contact's surface not found again (section 60)
    pub const CARRIED: usize = 48; // columns on a character's surface whose last positions are known: carried with it
    pub const UNCARRIED: usize = 49; // on one whose last positions are not known: left where they were
    pub const COUNT: usize = 50;
}
const _: () = assert!(counter::COUNT as u64 * 4 == COUNTER_BYTES);

// FrameTime.w flags
pub const FLAG_CLEAR: u32 = 1;
pub const FLAG_VISCOUS: u32 = 2;
pub const FLAG_BOUNDARY: u32 = 4; // the solid surfaces count in the density (LiquidWalls)
pub const FLAG_PASS_THROUGH: u32 = 8; // some record is not a solid for the liquid (a hidden character's): the rays skip it
pub const FLAG_DEBUG_BY_TYPE: u32 = 16; // the debug points in their liquid's debug colour
pub const FLAG_DEBUG_THROUGH: u32 = 32; // the debug points a solid hides drawn too (dimmed)

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct ParticleGpu {
    pub x: [f32; 3],
    pub info: u32,
    pub v: [f32; 3],
    pub layer: f32, // attached: the layer's height over it the last substep (m); else 0
    pub surface_v: [f32; 3],
    pub mass: f32,
    pub mesh: u32,
    pub corner: u32,
    pub bary: u32,
    pub normal: u32,
}
const _: () = assert!(std::mem::size_of::<ParticleGpu>() == 64);

#[repr(C)]
#[derive(Clone, Copy, Default, Debug, PartialEq)]
pub struct EmitterGpu {
    pub pos: [f32; 3],
    pub kind: u32,
    pub dir: [f32; 3],
    pub speed: f32,
    pub vel: [f32; 3],
    pub radius: f32,
    pub cos_spread: f32,
    pub first: u32,
    pub count: u32,
    pub seed: u32,
    pub emitted: u32,  // particles this emitter made before this substep (their places in the jet's layers)
    pub slots: u32,    // particles in one layer of the jet (its cross-section at the rest spacing)
    pub age: f32,      // this substep's first particle's age at the substep's end (s)
    pub interval: f32, // the time between two particles (s)
}
const _: () = assert!(std::mem::size_of::<EmitterGpu>() == 80);

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct TypeGpu {
    pub a: [f32; 4],
    pub b: [f32; 4],
    pub c: [f32; 4],
    pub d: [f32; 4],
    pub e: [f32; 4], // x yield stress (Pa; 0 none); section 62: y shear modulus (Pa), z 1 / relaxation time (1/s; 0 none), w breaking stress (Pa; 0 none)
    pub f: [f32; 4], // section 72: x 1 / the network's coagulation time (1/s; 0: at once), yzw unused
}

/// cbuffer LiquidFrame
#[repr(C)]
#[derive(Clone, Copy)]
pub struct FrameGpu {
    pub gravity: [f32; 4],
    pub kernel: [f32; 4],
    pub step: [f32; 4],
    pub frame_time: [f32; 4],
    pub solver: [f32; 4],
    pub center: [f32; 4],
    pub collide: [f32; 4],
    pub debug: [f32; 4],
    pub debug_extra: [f32; 4],
    pub view_proj: [f32; 16],
    pub inv_gpu: [f32; 16],
    pub box_count: [f32; 4],
    pub boxes: [[f32; 4]; MAX_BOXES * 2],
    pub types: [TypeGpu; MAX_TYPES],
    pub wetting: [[f32; 4]; MAX_PROFILES],
    pub wetting_more: [[f32; 4]; MAX_PROFILES], // P1: dry rate, porosity, spread anisotropy; slip length (m)
    pub atlas_params: [f32; 4],                 // width, height, encoding, rectangles
    pub atlas_time: [f32; 4],                   // deposit time, update time step, clear / turbid evaporation
    pub atlas_more: [f32; 4],                   // residue per micrometre of turbid film
    pub film_params: [f32; 4],                  // P1b: substeps this update (0 none), the substep (s), most active tiles, wet above (um)
    pub film_fluid: [f32; 4],                   // P1b: clear / turbid film viscosity (Pa s), density (kg/m3), surface tension (N/m)
    pub surface: [f32; 4],                      // P2: width, height (0: none), depth texels per surface texel, the fine spacing (m)
    pub surface_more: [f32; 4],                 // P2: lights (0 - 4), the coarse spacing (m)
    pub lights: [[f32; 4]; 12],                 // P2: lights 0 - 3 as Unity's shaders have them (position, colour, spot)
    pub film: [[[f32; 4]; crate::film::FILM_ROWS]; MAX_TYPES], // section 59: each liquid's steady film (film.rs)
    pub layer: [f32; 4],                       // section 18: the attached layer's kernel radius h_L (m), 1 / h_L, cells it reaches,
                                                // w LAYOUT_SENTINEL
}
const _: () = assert!(std::mem::size_of::<FrameGpu>() == (214 + MAX_TYPES * crate::film::FILM_ROWS) * 16);
pub const FRAME_BYTES: u64 = (std::mem::size_of::<FrameGpu>() as u64).div_ceil(256) * 256;
/// The constants' last value: LiquidFrameBegin checks it is where the shaders expect it (a build whose shaders and host
/// disagree about the layout, a stale compiled shader, read every field after the first difference wrongly: in the game,
/// liquid that would not stay on the body); a mismatch is flagged in the requests' count (bit 31) and turns the liquid off
pub const LAYOUT_SENTINEL: f32 = 4242.5;

impl FrameGpu {
    pub fn zeroed() -> FrameGpu {
        // SAFETY: plain floats
        unsafe { std::mem::zeroed() }
    }
}

/// The bytes of a plain value (the GPU structs above, arrays of u32 / f32)
pub fn bytes_of<T: Copy>(v: &T) -> &[u8] {
    // SAFETY: T is Copy plain data without padding that matters (only ever uploaded)
    unsafe { std::slice::from_raw_parts((v as *const T).cast::<u8>(), std::mem::size_of::<T>()) }
}

pub fn bytes_of_slice<T: Copy>(v: &[T]) -> &[u8] {
    // SAFETY: as bytes_of
    unsafe { std::slice::from_raw_parts(v.as_ptr().cast::<u8>(), std::mem::size_of_val(v)) }
}

pub fn pcg(v: u32) -> u32 {
    let state = v.wrapping_mul(747796405).wrapping_add(2891336453);
    let word = ((state >> ((state >> 28) + 4)) ^ state).wrapping_mul(277803737);
    (word >> 22) ^ word
}

/// What each VRAM tier allows the liquid (docs/liquid, the design: memory tiers): the most particles, substeps a frame,
/// solver and viscosity iterations, and how much smaller than the depth the debug points are drawn. The low tier (8 GB)
/// keeps the liquid within 128 MB; the settings are the high tier's, each tier caps them. The substep is never made longer
/// (a longer one lets the liquid sink into itself): a tier that allows fewer substeps than a frame needs at 480 Hz runs the
/// liquid slower than the game (8 keep up with 60 frames a second, 16 with 30). Lower tiers give up solver iterations
/// first: more, shorter substeps help a resting liquid far more than iterations (Macklin et al. 2019). The solver backend
/// experiment (RTX 4090, 8 substeps with the boundary): 1 iteration does not hold a resting column (pressure slope 0.19 of
/// rho0 g), 2 do (0.80), 3 better (0.92); a column 0.8 m deep needs more than 3. Video memory is not what limits the
/// liquid, time is: 8 x 3 cost 6 ms a frame for 48 thousand particles, 15 ms for 190 thousand (the 8 and 12 GB cards are
/// not measured yet; docs/liquid, the design, sections 9 and 10).
/// The fine layer (section 16): its own particle cap (1.5 mm: 220 / 110 / 55 mL: the game pours tens of millilitres;
/// 268 bytes a particle, 18 / 9 / 4 MB), substeps a frame (it runs
/// ceil(sqrt(coarse spacing / fine spacing)) substeps per coarse one: 960 Hz at 1.5 mm) and viscosity iterations a substep
/// (warm-started from the last substep).
#[derive(Clone, Copy)]
pub struct TierLimit {
    pub capacity: u32,
    pub substeps: u32,
    pub iterations: u32,
    pub viscosity_iterations: u32,
    pub debug_divisor: u32,
    pub fine_capacity: u32,
    pub fine_substeps: u32,
    pub fine_viscosity_iterations: u32,
}

pub const TIER_LIMITS: [TierLimit; 3] = [
    TierLimit {
        capacity: 262144,
        substeps: 16,
        iterations: 10,
        viscosity_iterations: 32,
        debug_divisor: 2,
        fine_capacity: 65536,
        fine_substeps: 32,
        fine_viscosity_iterations: 16,
    },
    TierLimit {
        capacity: 131072,
        substeps: 12,
        iterations: 3,
        viscosity_iterations: 8,
        debug_divisor: 2,
        fine_capacity: 32768,
        fine_substeps: 24,
        fine_viscosity_iterations: 8,
    },
    TierLimit {
        capacity: 65536,
        substeps: 8,
        iterations: 2,
        viscosity_iterations: 4,
        debug_divisor: 4,
        fine_capacity: 16384,
        fine_substeps: 16,
        fine_viscosity_iterations: 4,
    },
];

/// P1: the wetness atlas per tier: its size, format (encoding 0: float micrometres; 1: 8 bits, films log2-encoded up to
/// about 1 mm), the texel density aimed at on the surfaces and the largest rectangle
/// P1b: and the film flow's most active 16 x 16 tiles (its work buffer: 48 bytes a texel; 48 / 24 / 6 MB)
#[derive(Clone, Copy)]
pub struct AtlasTier {
    pub size: u32,
    pub format: DXGI_FORMAT,
    pub encoding: f32,
    pub texels_per_metre: f32,
    pub max_side: u32,
    pub film_tiles: u32,
}

pub const ATLAS_TIERS: [AtlasTier; 3] = [
    AtlasTier { size: 4096, format: DXGI_FORMAT_R16G16B16A16_FLOAT, encoding: 0.0, texels_per_metre: 1000.0, max_side: 1024, film_tiles: 4096 },
    AtlasTier { size: 4096, format: DXGI_FORMAT_R8G8B8A8_UNORM, encoding: 1.0, texels_per_metre: 1000.0, max_side: 1024, film_tiles: 2048 },
    AtlasTier { size: 2048, format: DXGI_FORMAT_R8G8B8A8_UNORM, encoding: 1.0, texels_per_metre: 500.0, max_side: 512, film_tiles: 512 },
];

/// the bridge's memory ledger (RTBridge.cpp LedgerCategory, RTB_TrackMemory): the liquid's video memory, and its upload /
/// readback buffers (system memory)
pub const LEDGER_LIQUID: i32 = 11;
pub const LEDGER_SYSTEM: i32 = 12;

#[cfg(test)]
mod tests {
    use super::*;

    /// `static const uint Name = 123u;` in Liquid.hlsl
    fn shader_constant(source: &str, name: &str) -> u32 {
        let key = format!("static const uint {name} = ");
        let at = source.find(&key).unwrap_or_else(|| panic!("{name} not in Liquid.hlsl"));
        let rest = &source[at + key.len()..];
        let end = rest.find(|c: char| !c.is_ascii_digit()).unwrap();
        rest[..end].parse().unwrap()
    }

    #[test]
    fn constants_match_the_shader() {
        let source = include_str!("../../../Liquid.hlsl");
        assert_eq!(shader_constant(source, "HashSize"), HASH_SIZE);
        assert_eq!(shader_constant(source, "ScanBlock"), SCAN_BLOCK);
        assert_eq!(shader_constant(source, "MeshTableSize"), MESH_TABLE_SIZE);
        assert_eq!(shader_constant(source, "MaxTypes") as usize, MAX_TYPES);
        assert_eq!(shader_constant(source, "MaxProfiles") as usize, MAX_PROFILES);
        assert_eq!(shader_constant(source, "FilmEntries") as usize, crate::film::FILM_ENTRIES);
        assert!(source.contains(&format!("static const float YieldRegularisation = {:.1};", crate::film::YIELD_REGULARISATION)));
        assert!(source.contains(&format!("static const float FilmFirst = {:.1};", crate::film::FILM_FIRST)));
        assert_eq!(shader_constant(source, "FilmPerDecade") as usize, crate::film::FILM_PER_DECADE);
        assert!(source.contains(&format!("float4 FilmTable[{}];", crate::gpu::MAX_TYPES * crate::film::FILM_ROWS)));
        assert_eq!(shader_constant(source, "FlagClear"), FLAG_CLEAR);
        assert_eq!(shader_constant(source, "FlagViscous"), FLAG_VISCOUS);
        assert_eq!(shader_constant(source, "FlagBoundary"), FLAG_BOUNDARY);
        assert_eq!(shader_constant(source, "FlagDebugByType"), FLAG_DEBUG_BY_TYPE);
        assert_eq!(shader_constant(source, "FlagDebugThrough"), FLAG_DEBUG_THROUGH);
        assert_eq!(shader_constant(source, "CAlive") as usize, counter::ALIVE * 4);
        assert_eq!(shader_constant(source, "CFastest") as usize, counter::FASTEST * 4);
        assert_eq!(shader_constant(source, "CSource") as usize, counter::SOURCE * 4);
        assert_eq!(shader_constant(source, "CDetachEdge") as usize, counter::DETACH_EDGE * 4);
        assert_eq!(shader_constant(source, "CFilmGone") as usize, counter::FILM_GONE * 4);
        assert_eq!(shader_constant(source, "CHandedOver") as usize, counter::HANDED_OVER * 4);
        assert_eq!(shader_constant(source, "CFreeTouching") as usize, counter::FREE_TOUCHING * 4);
        assert_eq!(shader_constant(source, "CDepositColumns") as usize, counter::DEPOSIT_COLUMNS * 4);
        assert_eq!(shader_constant(source, "CDepositTrailNl") as usize, counter::DEPOSIT_TRAIL_NL * 4);
        assert_eq!(shader_constant(source, "CDepositUnplaced") as usize, counter::DEPOSIT_UNPLACED * 4);
        assert_eq!(shader_constant(source, "CVolumeNl") as usize, counter::VOLUME_NL * 4);
        assert_eq!(shader_constant(source, "CEvaporatedNl") as usize, counter::EVAPORATED_NL * 4);
        assert_eq!(shader_constant(source, "CLandBody") as usize, counter::LAND_BODY * 4);
        assert_eq!(shader_constant(source, "CSurfaceFastest") as usize, counter::SURFACE_FASTEST * 4);
        assert_eq!(shader_constant(source, "CLandPartsMesh") as usize, counter::LAND_PARTS_MESH * 4);
        assert_eq!(shader_constant(source, "CDetachLost") as usize, counter::DETACH_LOST * 4);
        assert_eq!(shader_constant(source, "CCarried") as usize, counter::CARRIED * 4);
        assert_eq!(shader_constant(source, "CUncarried") as usize, counter::UNCARRIED * 4);
        assert_eq!(shader_constant(source, "CSolidUnseenMesh") as usize, counter::SOLID_UNSEEN_MESH * 4);
        assert!((shader_constant(source, "CSolveFree") as u64) >= COUNTER_BYTES);
        assert_eq!(shader_constant(source, "DepositSize"), DEPOSIT_SIZE);
        assert_eq!(u64::from(shader_constant(source, "DepositStride")), DEPOSIT_STRIDE);
        assert_eq!(u64::from(shader_constant(source, "FilmMaxTiles")), FILM_MAX_TILES);
        assert_eq!(u64::from(shader_constant(source, "FilmWetAt")), FILM_WET_AT);
        assert_eq!(u64::from(shader_constant(source, "FilmMaxList")), FILM_MAX_LIST);
        assert_eq!(shader_constant(source, "FilmMaxSpawns"), FILM_MAX_SPAWNS);
        // the constants' layout check compares against the same value
        assert!(source.contains(&format!("LayerParams.w == {LAYOUT_SENTINEL}")), "LiquidFrameBegin's sentinel is not {LAYOUT_SENTINEL}");
        assert!(ATLAS_TIERS.iter().all(|t| u64::from(t.film_tiles) <= FILM_MAX_LIST));
    }

    #[test]
    fn pcg_matches_the_shader() {
        // the C++ host's Pcg (the same function as Liquid.hlsl's), computed independently
        assert_eq!(pcg(0), 129708002);
        assert_eq!(pcg(1), 2831084092);
        assert_eq!(pcg(12345), 4099845390);
    }
}
